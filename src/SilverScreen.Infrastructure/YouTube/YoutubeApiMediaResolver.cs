using Serilog;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Common;
using SilverScreen.Infrastructure.Player.Live;
using YoutubeAPI;
using YoutubeAPI.Exceptions;
using YoutubeAPI.Models.Enums;
using YoutubeAPI.Models.Live;
using YoutubeAPI.Models.Streams;
using YoutubeAPI.Models.ValueTypes;
using YoutubeAPI.Models.Videos;

namespace SilverScreen.Infrastructure.YouTube;

/// <summary>
///     Resolves YouTube media streams, quality tracks, captions, and video details natively via
///     YoutubeAPI, caching manifests with URL-expiry awareness and bounded-concurrency queue preloading.
/// </summary>
public sealed class YoutubeApiMediaResolver : IYouTubeMediaResolver, IDisposable
{
    private const int MaxCachedEntries = 20;
    private const int MaxPreloadCount = 5;
    private const int MaxConcurrentPreloads = 2;
    private static readonly TimeSpan ExpirySafetyMargin = TimeSpan.FromSeconds(30);
    private static readonly ILogger Logger = Log.ForContext<YoutubeApiMediaResolver>();

    private readonly BoundedLruCache<ResolverKey, CachedVideoEntry> _cache;
    private readonly TimeSpan _cacheDuration;
    private readonly IYouTubeClientProvider? _clientProvider;
    private readonly SingleflightGroup<ResolverKey, YouTubeVideoDetailsResult> _detailsFlights = new();
    private readonly Func<VideoId, bool, CancellationToken, Task<StreamManifest>>? _fetchManifestAsync;
    private readonly Func<VideoId, CancellationToken, Task<Video>>? _fetchVideoAsync;

    private readonly SingleflightGroup<(ResolverKey Key, bool AllowExperimental), ManifestResult> _manifestFlights =
        new();

    private readonly IPreferencesService _preferencesService;
    private readonly Lock _preloadGate = new();
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _timeout;
    private LiveHlsDvrPlaylistServer? _activeDvrServer;
    private bool _disposed;
    private CancellationTokenSource? _preloadCts;

    public YoutubeApiMediaResolver(
        IPreferencesService preferencesService,
        IYouTubeClientProvider clientProvider,
        TimeSpan? timeout = null,
        TimeSpan? cacheDuration = null,
        TimeProvider? timeProvider = null)
        : this(preferencesService, null, null, timeout, cacheDuration, timeProvider,
            clientProvider ?? throw new ArgumentNullException(nameof(clientProvider)))
    {
    }

    internal YoutubeApiMediaResolver(
        IPreferencesService preferencesService,
        Func<VideoId, bool, CancellationToken, Task<StreamManifest>>? fetchManifestAsync,
        Func<VideoId, CancellationToken, Task<Video>>? fetchVideoAsync,
        TimeSpan? timeout = null,
        TimeSpan? cacheDuration = null,
        TimeProvider? timeProvider = null,
        IYouTubeClientProvider? clientProvider = null)
    {
        _preferencesService = preferencesService ?? throw new ArgumentNullException(nameof(preferencesService));
        _fetchManifestAsync = fetchManifestAsync;
        _fetchVideoAsync = fetchVideoAsync;
        _clientProvider = clientProvider;
        if (clientProvider is null && (fetchManifestAsync is null || fetchVideoAsync is null))
            throw new ArgumentException("Fetch delegates are required without a client provider.");
        _timeout = timeout ?? TimeSpan.FromSeconds(30);
        _cacheDuration = cacheDuration ?? TimeSpan.FromMinutes(15);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _cache = new BoundedLruCache<ResolverKey, CachedVideoEntry>(MaxCachedEntries, null, _timeProvider);
    }

    public void Dispose()
    {
        CancellationTokenSource? preloadCts;
        lock (_preloadGate)
        {
            if (_disposed) return;
            _disposed = true;
            preloadCts = _preloadCts;
            _preloadCts = null;
        }

        if (preloadCts is not null)
        {
            try
            {
                preloadCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            preloadCts.Dispose();
        }

        ReplaceDvrServer(null);
        _cache.Clear();
    }

    public Task<YouTubeMediaResolutionResult> ResolveMediaAsync(
        string videoId, string? preferredQuality = null, bool forceRefresh = false,
        string? preferredAudioTrack = null, CancellationToken cancellationToken = default)
    {
        return ResolveMediaCoreAsync(videoId, preferredQuality, forceRefresh, false, preferredAudioTrack,
            cancellationToken);
    }

    public Task<YouTubeMediaResolutionResult> ResolveStockMediaAsync(
        string videoId, string? preferredQuality = null, string? preferredAudioTrack = null,
        CancellationToken cancellationToken = default)
    {
        return ResolveMediaCoreAsync(videoId, preferredQuality, true, true, preferredAudioTrack, cancellationToken);
    }

    public async Task<YouTubeVideoDetailsResult> GetVideoDetailsAsync(
        string videoId, bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoId) || !PlaybackRequest.LooksLikeYouTubeVideoId(videoId))
            return new YouTubeVideoDetailsResult(null, false, "Video details are unavailable for this video.");

        var key = CaptureKey(videoId);
        if (!forceRefresh && TryGetValidEntry(key) is { Details: { } cachedDetails } && IsCurrent(key))
            return new YouTubeVideoDetailsResult(cachedDetails, true, "Video details loaded.");

        if (forceRefresh)
            _cache.Remove(key);

        return await _detailsFlights.RunAsync(key, async () =>
        {
            if (!IsCurrent(key))
                return new YouTubeVideoDetailsResult(null, false, "YouTube account changed.");

            var existing = forceRefresh ? null : TryGetValidEntry(key);
            if (existing?.Details is not null)
                return new YouTubeVideoDetailsResult(existing.Details, true, "Video details loaded.");

            var details = await FetchVideoDetailsFromApiAsync(key, CancellationToken.None).ConfigureAwait(false);
            if (!IsCurrent(key))
                return new YouTubeVideoDetailsResult(null, false, "YouTube account changed.");
            if (!details.IsSuccess || details.Details is null)
                return new YouTubeVideoDetailsResult(null, false,
                    details.ErrorMessage ?? "Failed to load video details.");

            var updated = existing is not null
                ? existing with { Details = details.Details }
                : new CachedVideoEntry(null, details.Details, null, []);
            _cache.Set(key, updated, _cacheDuration);
            return new YouTubeVideoDetailsResult(details.Details, true, "Video details loaded.");
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> GetQualityTracksAsync(
        string videoId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoId) || !PlaybackRequest.LooksLikeYouTubeVideoId(videoId))
            return [];

        var key = CaptureKey(videoId);
        var allowExperimental = !_preferencesService.GetPreferences().DisableExperimentalFastStartup;
        if (TryGetValidEntry(key, true, allowExperimental) is { } cached)
            return IsCurrent(key) ? cached.AvailableQualityTracks : [];

        try
        {
            var result = await EnsureManifestCachedAsync(key, false, allowExperimental, cancellationToken)
                .ConfigureAwait(false);
            return IsCurrent(key) ? result.Entry?.AvailableQualityTracks ?? [] : [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Warning(ex, "Failed to load quality tracks for {VideoId}", videoId);
            return [];
        }
    }

    public async Task<AvailableVideoTracks?> GetAvailableTracksAsync(
        string videoId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoId) || !PlaybackRequest.LooksLikeYouTubeVideoId(videoId))
            return null;

        var key = CaptureKey(videoId);
        var allowExperimental = !_preferencesService.GetPreferences().DisableExperimentalFastStartup;
        if (TryGetValidEntry(key, true, allowExperimental) is
            { Manifest: { } cachedManifest })
            return IsCurrent(key) ? YouTubeStreamSelector.GetAvailableTracks(cachedManifest) : null;

        try
        {
            var result = await EnsureManifestCachedAsync(key, false, allowExperimental, cancellationToken)
                .ConfigureAwait(false);
            return IsCurrent(key) && result.Entry?.Manifest is { } manifest
                ? YouTubeStreamSelector.GetAvailableTracks(manifest)
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Warning(ex, "Failed to load available tracks for {VideoId}", videoId);
            return null;
        }
    }

    public void PreloadUpcoming(IReadOnlyList<string> videoIds, int maxCount = 3)
    {
        if (_disposed || videoIds is null || videoIds.Count == 0 || maxCount <= 0)
            return;
        PreloadUpcomingAsync(videoIds, maxCount).FireAndForget(Logger);
    }

    public void Invalidate(string videoId)
    {
        if (!string.IsNullOrWhiteSpace(videoId))
            _cache.Remove(CaptureKey(videoId));
    }

    private void ReplaceDvrServer(LiveHlsDvrPlaylistServer? next)
    {
        LiveHlsDvrPlaylistServer? previous;
        lock (_preloadGate)
        {
            previous = _activeDvrServer;
            _activeDvrServer = next;
        }

        previous?.Dispose();
    }

    private ResolverKey CaptureKey(string videoId)
    {
        return new ResolverKey(videoId, _clientProvider?.GetClient());
    }

    private bool IsCurrent(ResolverKey key)
    {
        return ReferenceEquals(key.Client, _clientProvider?.GetClient());
    }

    private async Task<YouTubeMediaResolutionResult> ResolveMediaCoreAsync(
        string videoId, string? preferredQuality, bool forceRefresh, bool stockOnly,
        string? preferredAudioTrack, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(videoId) || !PlaybackRequest.LooksLikeYouTubeVideoId(videoId))
            return new YouTubeMediaResolutionResult.Failure("Media is unavailable for this video.");

        var key = CaptureKey(videoId);
        var prefs = _preferencesService.GetPreferences();
        var allowExperimental = !stockOnly && !prefs.DisableExperimentalFastStartup;
        var quality = string.IsNullOrWhiteSpace(preferredQuality)
            ? prefs.Quality.ToPersistedString()
            : preferredQuality;
        var effectiveAudioTrack = !string.IsNullOrWhiteSpace(preferredAudioTrack)
            ? preferredAudioTrack
            : prefs.PreferredAudioLanguage;

        if (!forceRefresh &&
            TryGetValidEntry(key, true, allowExperimental) is { Manifest: { } cachedManifest } cached)
        {
            var cachedMedia = TrySelectMedia(cachedManifest, quality, prefs.PreferredCodec, cached.Details, videoId,
                effectiveAudioTrack);
            if (cachedMedia is not null && !IsMediaExpired(cachedMedia.ExpiresAt) && IsCurrent(key))
            {
                if (NeedsHlsManifestEnrichment(cachedMedia) && key.Client is not null)
                    cachedMedia = await TryEnrichLiveMediaAsync(key, cachedMedia, quality, cancellationToken)
                        .ConfigureAwait(false);
                return new YouTubeMediaResolutionResult.Success(cachedMedia);
            }
        }

        var manifestResult = await EnsureManifestCachedAsync(key, forceRefresh, allowExperimental, cancellationToken)
            .ConfigureAwait(false);
        if (!IsCurrent(key) || !manifestResult.IsSuccess || manifestResult.Entry?.Manifest is null)
            return new YouTubeMediaResolutionResult.Failure(manifestResult.ErrorMessage ??
                                                            "Failed to extract video formats.");

        var selected = TrySelectMedia(manifestResult.Entry.Manifest, quality, prefs.PreferredCodec,
            manifestResult.Entry.Details, videoId, effectiveAudioTrack);
        if (selected is null)
            return new YouTubeMediaResolutionResult.Failure("No suitable media formats found.");

        if (NeedsHlsManifestEnrichment(selected) && key.Client is not null)
            selected = await TryEnrichLiveMediaAsync(key, selected, quality, cancellationToken).ConfigureAwait(false);

        return IsCurrent(key)
            ? new YouTubeMediaResolutionResult.Success(selected)
            : new YouTubeMediaResolutionResult.Failure("YouTube account changed.");
    }

    private static bool NeedsHlsManifestEnrichment(ResolvedMedia media)
    {
        return media.IsLive ||
               media.VideoUrl.Contains("/api/manifest/hls_variant/", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<ResolvedMedia> TryEnrichLiveMediaAsync(
        ResolverKey key,
        ResolvedMedia fallback,
        string preferredQuality,
        CancellationToken cancellationToken)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(_timeout);
            var liveManifest = await key.Client!.Live
                .GetStreamManifestAsync(VideoId.Parse(key.VideoId), timeoutCts.Token)
                .ConfigureAwait(false);

            var maxHeight = VideoQualities.ParseTargetHeight(preferredQuality);
            var tracks = liveManifest.VideoVariants
                .Where(static v => v.Height is > 0)
                .GroupBy(static v => v.Height!.Value)
                .OrderByDescending(static g => g.Key)
                .Select(static g =>
                {
                    var fps = (int)Math.Round(g.Max(static v => v.Framerate ?? 0));
                    return fps > 30 ? $"{g.Key}p{fps}" : $"{g.Key}p";
                })
                .ToArray();

            var selectedVideo = liveManifest.GetBestVideoVariant(maxHeight, LiveStreamProtocol.Hls)
                                ?? liveManifest.GetBestVideoVariant(maxHeight);

            // Prefer a deciphered muxed HLS media playlist (contains both audio + video in one live
            // playlist and avoids undeciphered /n/ tokens in WEB master manifests). When DVR is
            // enabled, serve it through our loopback LiveHlsDvrPlaylistServer so mpv gets the full
            // historical DVR rewind window (hours) and starts ~15s behind live for zero-stall playback.
            string videoUrl;
            var usingDvrRelay = false;
            if (selectedVideo is { Protocol: LiveStreamProtocol.Hls, IsMuxed: true })
            {
                if (fallback.IsLive && liveManifest.IsDvrEnabled && _clientProvider is not null)
                {
                    var dvrWindow = liveManifest.DvrWindowDuration ?? fallback.Details?.MaxDvrDuration;
                    var server = new LiveHlsDvrPlaylistServer(
                        _clientProvider,
                        selectedVideo.Url,
                        liveManifest.UserAgent ?? fallback.UserAgent,
                        dvrWindow);
                    ReplaceDvrServer(server);
                    videoUrl = server.PlaylistUrl;
                    usingDvrRelay = true;
                }
                else
                {
                    ReplaceDvrServer(null);
                    videoUrl = selectedVideo.Url.ToString();
                }
            }
            else
            {
                ReplaceDvrServer(null);
                videoUrl = liveManifest.HlsManifestUrl?.ToString()
                           ?? liveManifest.DashManifestUrl?.ToString()
                           ?? fallback.VideoUrl;
            }

            Logger.Information(
                "Resolved HLS stream {VideoId}: IsLive={IsLive}, IsDvr={IsDvr}, DvrWindow={DvrWindow}, Variant={Variant}, Muxed={Muxed}, UsingDvrRelay={UsingRelay}",
                key.VideoId, fallback.IsLive, liveManifest.IsDvrEnabled, liveManifest.DvrWindowDuration,
                selectedVideo?.QualityLabel, selectedVideo?.IsMuxed, usingDvrRelay);
            var targetBitrate = selectedVideo is not { Protocol: LiveStreamProtocol.Hls, IsMuxed: true } &&
                                maxHeight.HasValue && selectedVideo?.Bitrate is > 0
                ? selectedVideo.Bitrate
                : null;

            var subtitles = liveManifest.ClosedCaptions.Count > 0
                ? [
                    .. liveManifest.ClosedCaptions
                        .Where(static c => !string.IsNullOrWhiteSpace(c.Url))
                        .Select(static c => new ResolvedSubtitleTrack(
                            c.Url,
                            c.LanguageCode,
                            string.IsNullOrWhiteSpace(c.DisplayName) ? c.LanguageCode : c.DisplayName,
                            c.IsAutoGenerated))
                ]
                : fallback.Subtitles;

            return new ResolvedMedia(
                videoUrl,
                null,
                fallback.Quality,
                liveManifest.ExpiresAt ?? fallback.ExpiresAt,
                fallback.Details,
                fallback.IsLive,
                liveManifest.UserAgent ?? fallback.UserAgent,
                subtitles,
                fallback.AvailableAt,
                fallback.AudioTracks,
                fallback.IsLive && liveManifest.IsDvrEnabled,
                liveManifest.DvrWindowDuration,
                fallback.IsLive && liveManifest.IsLowLatency)
            {
                ClientProfile = fallback.ClientProfile,
                UsedExperimentalFastStartup = fallback.UsedExperimentalFastStartup,
                LiveQualityTracks = tracks,
                LiveTargetBitrate = targetBitrate
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Live manifest enrichment fell back to standard manifest for {VideoId}", key.VideoId);
            return fallback;
        }
    }

    internal async Task PreloadUpcomingAsync(
        IReadOnlyList<string> videoIds, int maxCount = 3, CancellationToken cancellationToken = default)
    {
        if (_disposed || videoIds is null || videoIds.Count == 0 || maxCount <= 0)
            return;

        var client = _clientProvider?.GetClient();
        var limit = Math.Clamp(maxCount, 1, MaxPreloadCount);
        var targets = videoIds
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Select(static id => id.Trim())
            .Where(PlaybackRequest.LooksLikeYouTubeVideoId)
            .Distinct(StringComparer.Ordinal)
            .Take(limit)
            .Select(id => new ResolverKey(id, client))
            .ToList();
        if (targets.Count == 0)
            return;

        CancellationTokenSource batchCts;
        CancellationTokenSource? previous;
        lock (_preloadGate)
        {
            if (_disposed) return;
            previous = _preloadCts;
            batchCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _preloadCts = batchCts;
        }

        if (previous is not null)
        {
            try
            {
                await previous.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }

            previous.Dispose();
        }

        var allowExperimental = !_preferencesService.GetPreferences().DisableExperimentalFastStartup;
        try
        {
            await Parallel.ForEachAsync(
                targets,
                new ParallelOptions
                    { MaxDegreeOfParallelism = MaxConcurrentPreloads, CancellationToken = batchCts.Token },
                async (key, ct) =>
                {
                    if (_disposed || ct.IsCancellationRequested || !IsCurrent(key)) return;
                    if (TryGetValidEntry(key, true, allowExperimental) is not null)
                        return;
                    try
                    {
                        var result = await EnsureManifestCachedAsync(key, false, allowExperimental, ct)
                            .ConfigureAwait(false);
                        if (!result.IsSuccess)
                            Logger.Debug("Queue preload skipped/failed for {VideoId}: {Reason}", key.VideoId,
                                DiagnosticSanitizer.Sanitize(result.ErrorMessage));
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested || _disposed)
                    {
                    }
                    catch (Exception ex)
                    {
                        Logger.Debug(ex, "Queue preload failed for {VideoId}", key.VideoId);
                    }
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task<ManifestResult> EnsureManifestCachedAsync(
        ResolverKey key, bool forceRefresh, bool allowExperimental, CancellationToken cancellationToken)
    {
        if (forceRefresh)
            _cache.Remove(key);

        return await _manifestFlights.RunAsync((key, allowExperimental), async () =>
        {
            if (!IsCurrent(key))
                return new ManifestResult(false, null, "YouTube account changed.");

            var existing = forceRefresh ? null : TryGetValidEntry(key);
            if (existing?.Manifest is not null && (allowExperimental || !existing.Manifest.UsedExperimentalFastStartup))
                return new ManifestResult(true, existing, null);

            var (isSuccess, manifest, errorMessage) =
                await FetchStreamManifestAsync(key, allowExperimental, CancellationToken.None).ConfigureAwait(false);
            if (!IsCurrent(key))
                return new ManifestResult(false, null, "YouTube account changed.");
            if (!isSuccess || manifest is null)
                return new ManifestResult(false, null, errorMessage ?? "Failed to extract video formats.");

            var newEntry = new CachedVideoEntry(
                manifest,
                existing?.Details,
                ComputeManifestExpiry(manifest),
                YouTubeStreamSelector.GetAvailableQualityTracks(manifest));
            _cache.Set(key, newEntry, _cacheDuration);
            return new ManifestResult(true, newEntry, null);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(bool IsSuccess, StreamManifest? Manifest, string? ErrorMessage)> FetchStreamManifestAsync(
        ResolverKey key, bool allowExperimental, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_timeout);

        try
        {
            var id = VideoId.Parse(key.VideoId);
            var manifest = await (_fetchManifestAsync is not null
                    ? _fetchManifestAsync(id, allowExperimental, timeoutCts.Token)
                    : key.Client!.Videos.GetStreamManifestAsync(id, allowExperimental, timeoutCts.Token))
                .ConfigureAwait(false);
            Logger.Debug("Resolved manifest for {VideoId} with client {ClientProfile} (fastStartup={UsedFast})",
                key.VideoId, manifest.ClientProfile, manifest.UsedExperimentalFastStartup);
            return (true, manifest, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            Logger.Warning(ex, "Timed out resolving stream manifest for {VideoId}", key.VideoId);
            return (false, null, "Timed out resolving video streams from YouTube.");
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed resolving stream manifest for {VideoId}", key.VideoId);
            var prefix = ex switch
            {
                AuthenticationRequiredException => "Sign in to YouTube to play this video",
                AuthenticationExpiredException => "Your YouTube sign-in session expired; sign in again",
                PermissionDeniedException => "Sign in with an authorized account to play this video",
                ResourceNotFoundException or ResourceUnavailableException => "Video is unavailable",
                HttpRequestException => "Network error while resolving video streams",
                _ => "Failed to extract video formats"
            };
            return (false, null, $"{prefix}: {DiagnosticSanitizer.Sanitize(ex.Message)}");
        }
    }

    private async Task<(bool IsSuccess, YouTubeVideoDetails? Details, string? ErrorMessage)>
        FetchVideoDetailsFromApiAsync(ResolverKey key, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_timeout);

        try
        {
            var video = await (_fetchVideoAsync is not null
                    ? _fetchVideoAsync(VideoId.Parse(key.VideoId), timeoutCts.Token)
                    : key.Client!.Videos.GetAsync(VideoId.Parse(key.VideoId), timeoutCts.Token))
                .ConfigureAwait(false);
            var structured = video.StructuredMetadata;
            var chapters = video.Chapters.Select(static c => new YouTubeVideoChapter(c.Start, c.Title)).ToArray();
            var replayHeatmap = video.ReplayHeatmap?.Segments
                .Where(static s => s.NormalizedIntensity is >= 0.0 and <= 1.0 && s.Duration > TimeSpan.Zero)
                .Select(static s => new YouTubeReplayHeatmapSegment(s.Start, s.Duration, s.NormalizedIntensity!.Value))
                .ToArray();
            var thumbnailUrl = ThumbnailResolutionSelector.SelectCardThumbnail(video.Thumbnails);
            var channels = YoutubeApiFeedHelpers.MapChannels(video.Channels);

            var liveDetails = video.LiveDetails;
            var broadcastState = video.LiveState switch
            {
                LiveBroadcastState.Live => VideoBroadcastState.Live,
                LiveBroadcastState.Upcoming => VideoBroadcastState.Upcoming,
                LiveBroadcastState.Ended => VideoBroadcastState.Replay,
                _ => VideoBroadcastState.None
            };

            return (true, new YouTubeVideoDetails(
                video.Description, video.Statistics.ViewCount, video.PublishedAt, video.Title,
                video.Channel.Title, video.Statistics.LikeCount, video.Statistics.CommentCount,
                structured?.Category, video.Duration, video.LiveState == LiveBroadcastState.Live,
                video.Keywords, structured?.Hashtags, MapAttributes(structured?.Games),
                MapAttributes(structured?.Music),
                video.Channel.Handle, video.Channel.Url.ToString(), video.Channel.SubscriberCount,
                video.Channel.IsVerified,
                chapters, string.IsNullOrWhiteSpace(thumbnailUrl) ? null : thumbnailUrl,
                channels.Count > 0 ? channels : (IReadOnlyList<VideoChannel>?)null,
                replayHeatmap is { Length: > 0 } ? replayHeatmap : null,
                broadcastState,
                liveDetails?.IsPremiere ?? false,
                liveDetails?.ConcurrentViewers,
                liveDetails?.ScheduledStartTime,
                liveDetails?.StartedAt,
                liveDetails?.IsDvrEnabled ?? false,
                liveDetails?.MaxDvrDuration,
                liveDetails?.HasLiveChat ?? false,
                liveDetails?.HasLiveChatReplay ?? false,
                liveDetails?.OfflineMessage), null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            Logger.Warning(ex, "Timed out loading video details for {VideoId}", key.VideoId);
            return (false, null, "Timed out loading video details from YouTube.");
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "YoutubeAPI failed to load details for {VideoId}", key.VideoId);
            return (false, null,
                $"YoutubeAPI could not load video details: {DiagnosticSanitizer.Sanitize(ex.Message)}");
        }
    }

    private static YouTubeVideoAttribute[] MapAttributes(IReadOnlyList<VideoAttributeItem>? attributes)
    {
        return attributes?.Select(static a => new YouTubeVideoAttribute(
                a.Title, a.Subtitle, a.SecondarySubtitle, a.ImageUrl?.ToString(), a.TargetUrl?.ToString(),
                a.IsPortrait))
            .ToArray() ?? [];
    }

    private static ResolvedMedia? TrySelectMedia(
        StreamManifest manifest, string quality, PreferredVideoCodec preferredCodec,
        YouTubeVideoDetails? details, string videoId, string? preferredAudioTrack)
    {
        try
        {
            return YouTubeStreamSelector.SelectMedia(manifest, quality, preferredCodec, details, preferredAudioTrack);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Warning(ex, "Ignoring unselectable stream manifest for {VideoId}", videoId);
            return null;
        }
    }

    private CachedVideoEntry? TryGetValidEntry(
        ResolverKey key, bool requireManifest = false, bool allowExperimental = true)
    {
        if (!_cache.TryGetValue(key, out var entry))
            return null;

        if (entry.Manifest is not null && IsMediaExpired(entry.MediaExpiresAt))
        {
            if (entry.Details is not null)
            {
                var demoted = entry with { Manifest = null, MediaExpiresAt = null, AvailableQualityTracks = [] };
                _cache.Set(key, demoted, _cacheDuration);
                return requireManifest ? null : demoted;
            }

            _cache.Remove(key);
            return null;
        }

        if (requireManifest &&
            (entry.Manifest is null || (!allowExperimental && entry.Manifest.UsedExperimentalFastStartup)))
            return null;

        return entry;
    }

    private bool IsMediaExpired(DateTimeOffset? expiresAt)
    {
        return expiresAt is not null && _timeProvider.GetUtcNow() >= expiresAt.Value - ExpirySafetyMargin;
    }

    private static DateTimeOffset? ComputeManifestExpiry(StreamManifest manifest)
    {
        var earliest = manifest.ExpiresAt;
        ConsiderUrl(manifest.HlsManifestUrl);
        ConsiderUrl(manifest.DashManifestUrl);
        foreach (var s in manifest.VideoOnlyStreams) ConsiderUrl(s.Url);
        foreach (var s in manifest.AudioOnlyStreams) ConsiderUrl(s.Url);
        foreach (var s in manifest.MuxedStreams) ConsiderUrl(s.Url);
        return earliest;

        void ConsiderUrl(string? url)
        {
            if (YouTubeMediaExpiryParser.TryExtractExpiry(url) is { } urlExpiry &&
                (earliest is null || urlExpiry < earliest))
                earliest = urlExpiry;
        }
    }

    private readonly record struct ResolverKey(string VideoId, YouTubeClient? Client);

    private readonly record struct ManifestResult(bool IsSuccess, CachedVideoEntry? Entry, string? ErrorMessage);

    private sealed record CachedVideoEntry(
        StreamManifest? Manifest,
        YouTubeVideoDetails? Details,
        DateTimeOffset? MediaExpiresAt,
        IReadOnlyList<string> AvailableQualityTracks);
}