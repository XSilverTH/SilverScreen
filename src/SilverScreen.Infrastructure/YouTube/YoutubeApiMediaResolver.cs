using Serilog;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Common;
using YoutubeAPI;
using YoutubeAPI.Exceptions;
using YoutubeAPI.Models.Enums;
using YoutubeAPI.Models.Streams;
using YoutubeAPI.Models.ValueTypes;
using YoutubeAPI.Models.Videos;

namespace SilverScreen.Infrastructure.YouTube;

/// <summary>
///     Resolves YouTube media streams, quality tracks, captions, and video details natively via
///     YoutubeAPI without any external yt-dlp dependency, caching manifests with URL-expiry awareness
///     and bounded-concurrency queue preloading.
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
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Dictionary<ResolverKey, RefCountedLock> _fetchLocks = [];
    private readonly Lock _fetchLocksGate = new();
    private readonly Func<VideoId, bool, CancellationToken, Task<StreamManifest>>? _fetchManifestAsync;
    private readonly Func<VideoId, CancellationToken, Task<Video>>? _fetchVideoAsync;
    private readonly HashSet<ResolverKey> _inFlightPreloads = [];
    private readonly HashSet<ResolverKey> _latestPreloadTargets = [];
    private readonly IPreferencesService _preferencesService;
    private readonly SemaphoreSlim _preloadConcurrency = new(MaxConcurrentPreloads, MaxConcurrentPreloads);
    private readonly Lock _preloadGate = new();
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _timeout;
    private bool _disposed;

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
        lock (_preloadGate)
        {
            if (_disposed) return;
            _disposed = true;
            _latestPreloadTargets.Clear();
            _inFlightPreloads.Clear();
        }

        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _disposeCts.Dispose();
        _preloadConcurrency.Dispose();
        _cache.Clear();

        lock (_fetchLocksGate)
        {
            foreach (var entry in _fetchLocks.Values)
                entry.Semaphore.Dispose();
            _fetchLocks.Clear();
        }
    }

    public Task<YouTubeMediaResolutionResult> ResolveMediaAsync(
        string videoId,
        string? preferredQuality = null,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        return ResolveMediaCoreAsync(videoId, preferredQuality, forceRefresh, false, cancellationToken);
    }

    public Task<YouTubeMediaResolutionResult> ResolveStockMediaAsync(
        string videoId,
        string? preferredQuality = null,
        CancellationToken cancellationToken = default)
    {
        return ResolveMediaCoreAsync(videoId, preferredQuality, true, true, cancellationToken);
    }

    public async Task<YouTubeVideoDetailsResult> GetVideoDetailsAsync(
        string videoId,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoId) || !PlaybackRequest.LooksLikeYouTubeVideoId(videoId))
            return new YouTubeVideoDetailsResult(null, false, "Video details are unavailable for this video.");

        var key = CaptureKey(videoId);
        var cached = TryGetValidEntry(key, forceRefresh);
        if (cached?.Details is not null && IsCurrent(key))
            return new YouTubeVideoDetailsResult(cached.Details, true, "Video details loaded.");

        var fetchLock = AcquireFetchLock(key);
        var acquired = false;
        try
        {
            await fetchLock.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;
            if (!IsCurrent(key))
                return new YouTubeVideoDetailsResult(null, false, "YouTube account changed.");

            cached = TryGetValidEntry(key, forceRefresh);
            if (cached?.Details is not null)
                return new YouTubeVideoDetailsResult(cached.Details, true, "Video details loaded.");

            var details = await FetchVideoDetailsFromApiAsync(key, cancellationToken).ConfigureAwait(false);
            if (!IsCurrent(key))
                return new YouTubeVideoDetailsResult(null, false, "YouTube account changed.");
            if (!details.IsSuccess || details.Details is null)
                return new YouTubeVideoDetailsResult(null, false,
                    details.ErrorMessage ?? "Failed to load video details.");

            var entry = cached is not null
                ? cached with { Details = details.Details }
                : new CachedVideoEntry(null, details.Details, _timeProvider.GetUtcNow(), null, []);
            _cache.Set(key, entry);
            return new YouTubeVideoDetailsResult(details.Details, true, "Video details loaded.");
        }
        finally
        {
            ReleaseFetchLock(key, fetchLock, acquired);
        }
    }

    public async Task<IReadOnlyList<string>> GetQualityTracksAsync(
        string videoId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoId) || !PlaybackRequest.LooksLikeYouTubeVideoId(videoId))
            return [];

        var key = CaptureKey(videoId);
        var allowExperimental = !_preferencesService.GetPreferences().DisableExperimentalFastStartup;
        var cached = TryGetValidEntry(key, false, true, allowExperimental);
        if (cached?.Manifest is not null)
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

    public void PreloadUpcoming(IReadOnlyList<string> videoIds, int maxCount = 3)
    {
        if (videoIds is null || videoIds.Count == 0 || maxCount <= 0)
            return;

        CancellationToken disposeToken;
        lock (_preloadGate)
        {
            if (_disposed)
                return;
            disposeToken = _disposeCts.Token;
        }

        PreloadUpcomingAsync(videoIds, maxCount, disposeToken).FireAndForget(Logger);
    }

    public void Invalidate(string videoId)
    {
        if (!string.IsNullOrWhiteSpace(videoId))
            _cache.Remove(CaptureKey(videoId));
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
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(videoId) || !PlaybackRequest.LooksLikeYouTubeVideoId(videoId))
            return new YouTubeMediaResolutionResult.Failure("Media is unavailable for this video.");

        var key = CaptureKey(videoId);
        var prefs = _preferencesService.GetPreferences();
        var allowExperimental = !stockOnly && !prefs.DisableExperimentalFastStartup;
        var quality = string.IsNullOrWhiteSpace(preferredQuality)
            ? prefs.Quality.ToPersistedString()
            : preferredQuality;
        var preferredCodec = prefs.PreferredCodec;
        var cached = TryGetValidEntry(key, forceRefresh, true, allowExperimental);
        if (cached?.Manifest is not null)
        {
            var cachedMedia = TrySelectMedia(cached.Manifest, quality, preferredCodec, cached.Details, videoId);
            if (cachedMedia is not null && !IsMediaExpired(cachedMedia.ExpiresAt) && IsCurrent(key))
                return new YouTubeMediaResolutionResult.Success(cachedMedia);
        }

        var manifestResult = await EnsureManifestCachedAsync(key, forceRefresh, allowExperimental, cancellationToken)
            .ConfigureAwait(false);
        if (!IsCurrent(key) || !manifestResult.IsSuccess || manifestResult.Entry?.Manifest is null)
            return new YouTubeMediaResolutionResult.Failure(manifestResult.ErrorMessage ??
                                                            "Failed to extract video formats.");
        var selected = TrySelectMedia(manifestResult.Entry.Manifest, quality, preferredCodec,
            manifestResult.Entry.Details, videoId);
        if (selected is null) return new YouTubeMediaResolutionResult.Failure("No suitable media formats found.");
        if (!IsCurrent(key))
            return new YouTubeMediaResolutionResult.Failure("YouTube account changed.");
        return new YouTubeMediaResolutionResult.Success(selected);
    }

    internal async Task PreloadUpcomingAsync(
        IReadOnlyList<string> videoIds,
        int maxCount = 3,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || videoIds is null || videoIds.Count == 0 || maxCount <= 0)
            return;

        var client = _clientProvider?.GetClient();
        var limit = Math.Clamp(maxCount, 1, MaxPreloadCount);
        var targets = new List<ResolverKey>(limit);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawId in videoIds)
        {
            if (string.IsNullOrWhiteSpace(rawId))
                continue;
            var id = rawId.Trim();
            if (!PlaybackRequest.LooksLikeYouTubeVideoId(id) || !seen.Add(id))
                continue;
            targets.Add(new ResolverKey(id, client));
            if (targets.Count >= limit)
                break;
        }

        if (targets.Count == 0)
            return;

        lock (_preloadGate)
        {
            if (_disposed) return;
            _latestPreloadTargets.Clear();
            foreach (var target in targets)
                _latestPreloadTargets.Add(target);
        }

        var allowExperimental = !_preferencesService.GetPreferences().DisableExperimentalFastStartup;
        var tasks = new List<Task>(targets.Count);
        foreach (var key in targets)
        {
            if (_disposed || cancellationToken.IsCancellationRequested)
                break;
            if (TryGetValidEntry(key, false, true, allowExperimental) is not null)
                continue;
            lock (_preloadGate)
            {
                if (_disposed || !_inFlightPreloads.Add(key))
                    continue;
            }

            tasks.Add(PreloadSingleAsync(key, allowExperimental, cancellationToken));
        }

        if (tasks.Count > 0)
            await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task PreloadSingleAsync(ResolverKey key, bool allowExperimental, CancellationToken cancellationToken)
    {
        var acquiredConcurrency = false;
        try
        {
            if (_disposed || cancellationToken.IsCancellationRequested || !IsPreloadTargetRelevant(key))
                return;
            await _preloadConcurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquiredConcurrency = true;
            if (_disposed || cancellationToken.IsCancellationRequested ||
                !IsPreloadTargetRelevant(key) || !IsCurrent(key))
                return;
            if (TryGetValidEntry(key, false, true, allowExperimental) is not null)
                return;
            var result = await EnsureManifestCachedAsync(key, false, allowExperimental, cancellationToken)
                .ConfigureAwait(false);
            if (!result.IsSuccess)
                Logger.Debug("Queue preload skipped/failed for {VideoId}: {Reason}", key.VideoId,
                    DiagnosticSanitizer.Sanitize(result.ErrorMessage));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _disposed)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Queue preload failed for {VideoId}", key.VideoId);
        }
        finally
        {
            if (acquiredConcurrency)
                try
                {
                    _preloadConcurrency.Release();
                }
                catch (ObjectDisposedException)
                {
                }

            lock (_preloadGate)
            {
                _inFlightPreloads.Remove(key);
            }
        }
    }

    private bool IsPreloadTargetRelevant(ResolverKey key)
    {
        lock (_preloadGate)
        {
            return _latestPreloadTargets.Contains(key);
        }
    }

    private async Task<(bool IsSuccess, CachedVideoEntry? Entry, string? ErrorMessage)> EnsureManifestCachedAsync(
        ResolverKey key, bool forceRefresh, bool allowExperimental, CancellationToken cancellationToken)
    {
        var videoId = key.VideoId;
        var fetchLock = AcquireFetchLock(key);
        var acquired = false;
        try
        {
            await fetchLock.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;
            if (!IsCurrent(key)) return (false, null, "YouTube account changed.");
            YouTubeVideoDetails? existingDetails = null;
            if (!forceRefresh && _cache.TryGetValue(key, out var rawEntry) &&
                _timeProvider.GetUtcNow() - rawEntry.CachedAt <= _cacheDuration)
                existingDetails = rawEntry.Details;
            var cached = TryGetValidEntry(key, forceRefresh, true, allowExperimental);
            if (cached?.Manifest is not null) return (true, cached, null);
            var fetchResult = await FetchStreamManifestAsync(key, allowExperimental, cancellationToken)
                .ConfigureAwait(false);
            if (!IsCurrent(key)) return (false, null, "YouTube account changed.");
            if (!fetchResult.IsSuccess || fetchResult.Manifest is null)
                return (false, null, fetchResult.ErrorMessage ?? "Failed to extract video formats.");
            var manifest = fetchResult.Manifest;
            var newEntry = new CachedVideoEntry(manifest, existingDetails, _timeProvider.GetUtcNow(),
                ComputeManifestExpiry(manifest), YouTubeStreamSelector.GetAvailableQualityTracks(manifest));
            _cache.Set(key, newEntry);
            return (true, newEntry, null);
        }
        finally
        {
            ReleaseFetchLock(key, fetchLock, acquired);
        }
    }

    private async Task<(bool IsSuccess, StreamManifest? Manifest, string? ErrorMessage)> FetchStreamManifestAsync(
        ResolverKey key,
        bool allowExperimental,
        CancellationToken cancellationToken)
    {
        var videoId = key.VideoId;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_timeout);

        try
        {
            var id = VideoId.Parse(videoId);
            var manifest = await (_fetchManifestAsync is not null
                    ? _fetchManifestAsync(id, allowExperimental, timeoutCts.Token)
                    : key.Client!.Videos.GetStreamManifestAsync(id, allowExperimental, timeoutCts.Token))
                .ConfigureAwait(false);
            Logger.Debug(
                "Resolved manifest for {VideoId} with YouTube client {ClientProfile} (experimental fast startup: {UsedExperimentalFastStartup})",
                videoId, manifest.ClientProfile, manifest.UsedExperimentalFastStartup);
            return (true, manifest, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            Logger.Warning(ex, "Timed out resolving stream manifest for {VideoId}", videoId);
            return (false, null, "Timed out resolving video streams from YouTube.");
        }
        catch (TimeoutException ex)
        {
            Logger.Warning(ex, "Timed out resolving stream manifest for {VideoId}", videoId);
            return (false, null, "Timed out resolving video streams from YouTube.");
        }
        catch (AuthenticationRequiredException ex)
        {
            Logger.Warning(ex, "Sign-in required to resolve stream manifest for {VideoId}", videoId);
            return (false, null, $"Sign in to YouTube to play this video: {DiagnosticSanitizer.Sanitize(ex.Message)}");
        }
        catch (AuthenticationExpiredException ex)
        {
            Logger.Warning(ex, "Authentication expired while resolving stream manifest for {VideoId}", videoId);
            return (false, null,
                $"Your YouTube sign-in session expired; sign in again: {DiagnosticSanitizer.Sanitize(ex.Message)}");
        }
        catch (PermissionDeniedException ex)
        {
            Logger.Warning(ex, "Permission denied while resolving stream manifest for {VideoId}", videoId);
            return (false, null,
                $"Sign in with an authorized account to play this video: {DiagnosticSanitizer.Sanitize(ex.Message)}");
        }
        catch (ResourceNotFoundException ex)
        {
            Logger.Warning(ex, "Video not found while resolving stream manifest for {VideoId}", videoId);
            return (false, null, $"Video is unavailable: {DiagnosticSanitizer.Sanitize(ex.Message)}");
        }
        catch (ResourceUnavailableException ex)
        {
            Logger.Warning(ex, "Video unavailable while resolving stream manifest for {VideoId}", videoId);
            return (false, null, $"Video is unavailable: {DiagnosticSanitizer.Sanitize(ex.Message)}");
        }
        catch (HttpRequestException ex)
        {
            Logger.Warning(ex, "Network failure while resolving stream manifest for {VideoId}", videoId);
            return (false, null,
                $"Network error while resolving video streams: {DiagnosticSanitizer.Sanitize(ex.Message)}");
        }
        catch (YouTubeException ex)
        {
            Logger.Warning(ex, "YoutubeAPI stream extraction failed for {VideoId}", videoId);
            return (false, null, $"Failed to extract video formats: {DiagnosticSanitizer.Sanitize(ex.Message)}");
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Unexpected failure resolving stream manifest for {VideoId}", videoId);
            return (false, null, $"Failed to extract video formats: {DiagnosticSanitizer.Sanitize(ex.Message)}");
        }
    }

    private async Task<(bool IsSuccess, YouTubeVideoDetails? Details, string? ErrorMessage)>
        FetchVideoDetailsFromApiAsync(ResolverKey key, CancellationToken cancellationToken)
    {
        var videoId = key.VideoId;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_timeout);

        try
        {
            var video = await (_fetchVideoAsync is not null
                    ? _fetchVideoAsync(VideoId.Parse(videoId), timeoutCts.Token)
                    : key.Client!.Videos.GetAsync(VideoId.Parse(videoId), timeoutCts.Token))
                .ConfigureAwait(false);
            var structured = video.StructuredMetadata;
            var games = structured?.Games
                .Select(g => new YouTubeVideoAttribute(
                    g.Title,
                    g.Subtitle,
                    g.SecondarySubtitle,
                    g.ImageUrl?.ToString(),
                    g.TargetUrl?.ToString(),
                    g.IsPortrait))
                .ToArray() ?? [];
            var music = structured?.Music
                .Select(m => new YouTubeVideoAttribute(
                    m.Title,
                    m.Subtitle,
                    m.SecondarySubtitle,
                    m.ImageUrl?.ToString(),
                    m.TargetUrl?.ToString(),
                    m.IsPortrait))
                .ToArray() ?? [];

            var chapters = video.Chapters
                .Select(c => new YouTubeVideoChapter(c.Start, c.Title))
                .ToArray();

            var replayHeatmap = video.ReplayHeatmap?.Segments
                .Where(static s => s.NormalizedIntensity is >= 0.0 and <= 1.0 && s.Duration > TimeSpan.Zero)
                .Select(static s => new YouTubeReplayHeatmapSegment(s.Start, s.Duration, s.NormalizedIntensity!.Value))
                .ToArray();

            var thumbnailUrl = ThumbnailResolutionSelector.SelectCardThumbnail(video.Thumbnails);
            var channels = YoutubeApiFeedHelpers.MapChannels(video.Channels);

            return (true, new YouTubeVideoDetails(
                video.Description,
                video.Statistics.ViewCount,
                video.PublishedAt,
                video.Title,
                video.Channel.Title,
                video.Statistics.LikeCount,
                video.Statistics.CommentCount,
                structured?.Category,
                video.Duration,
                video.LiveState == LiveBroadcastState.Live,
                video.Keywords,
                structured?.Hashtags,
                games,
                music,
                video.Channel.Handle,
                video.Channel.Url.ToString(),
                video.Channel.SubscriberCount,
                video.Channel.IsVerified,
                chapters,
                string.IsNullOrWhiteSpace(thumbnailUrl) ? null : thumbnailUrl,
                channels.Count > 0 ? channels : (IReadOnlyList<VideoChannel>?)null,
                replayHeatmap is { Length: > 0 } ? replayHeatmap : null), null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException exception)
        {
            Logger.Warning(exception, "Timed out loading video details for {VideoId}", videoId);
            return (false, null, "Timed out loading video details from YouTube.");
        }
        catch (TimeoutException exception)
        {
            Logger.Warning(exception, "Timed out loading video details for {VideoId}", videoId);
            return (false, null, "Timed out loading video details from YouTube.");
        }
        catch (Exception exception)
        {
            Logger.Warning(exception, "YoutubeAPI failed to load details for {VideoId}", videoId);
            return (false, null,
                $"YoutubeAPI could not load video details: {DiagnosticSanitizer.Sanitize(exception.Message)}");
        }
    }

    private ResolvedMedia? TrySelectMedia(
        StreamManifest manifest,
        string quality,
        PreferredVideoCodec preferredCodec,
        YouTubeVideoDetails? details,
        string videoId)
    {
        try
        {
            return YouTubeStreamSelector.SelectMedia(manifest, quality, preferredCodec, details);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Logger.Warning(exception, "Ignoring unselectable stream manifest for {VideoId}", videoId);
            return null;
        }
    }

    private CachedVideoEntry? TryGetValidEntry(
        ResolverKey key, bool forceRefresh, bool requireManifest = false, bool allowExperimental = true)
    {
        if (forceRefresh)
        {
            _cache.Remove(key);
            return null;
        }

        if (!_cache.TryGetValue(key, out var entry))
            return null;
        var now = _timeProvider.GetUtcNow();
        if (now - entry.CachedAt > _cacheDuration)
        {
            _cache.Remove(key);
            return null;
        }

        if (entry.Manifest is not null && IsMediaExpired(entry.MediaExpiresAt))
        {
            if (entry.Details is not null)
            {
                var demoted = entry with { Manifest = null, MediaExpiresAt = null, AvailableQualityTracks = [] };
                _cache.Set(key, demoted);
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
        if (expiresAt is null) return false;
        return _timeProvider.GetUtcNow() >= expiresAt.Value - ExpirySafetyMargin;
    }

    private static DateTimeOffset? ComputeManifestExpiry(StreamManifest manifest)
    {
        var earliest = manifest.ExpiresAt;

        void ConsiderUrl(string? url)
        {
            var urlExpiry = YouTubeMediaExpiryParser.TryExtractExpiry(url);
            if (urlExpiry is null) return;
            if (earliest is null || urlExpiry < earliest)
                earliest = urlExpiry;
        }

        ConsiderUrl(manifest.HlsManifestUrl);
        ConsiderUrl(manifest.DashManifestUrl);
        foreach (var s in manifest.VideoOnlyStreams) ConsiderUrl(s.Url);
        foreach (var s in manifest.AudioOnlyStreams) ConsiderUrl(s.Url);
        foreach (var s in manifest.MuxedStreams) ConsiderUrl(s.Url);

        return earliest;
    }

    private RefCountedLock AcquireFetchLock(ResolverKey key)
    {
        lock (_fetchLocksGate)
        {
            if (!_fetchLocks.TryGetValue(key, out var entry))
            {
                entry = new RefCountedLock();
                _fetchLocks[key] = entry;
            }

            entry.RefCount++;
            return entry;
        }
    }

    private void ReleaseFetchLock(ResolverKey key, RefCountedLock entry, bool acquired)
    {
        if (acquired)
            entry.Semaphore.Release();
        lock (_fetchLocksGate)
        {
            if (--entry.RefCount == 0 &&
                _fetchLocks.TryGetValue(key, out var current) &&
                ReferenceEquals(current, entry))
            {
                _fetchLocks.Remove(key);
                entry.Semaphore.Dispose();
            }
        }
    }

    private readonly record struct ResolverKey(string VideoId, YouTubeClient? Client);

    private sealed class RefCountedLock
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int RefCount;
    }

    private sealed record CachedVideoEntry(
        StreamManifest? Manifest,
        YouTubeVideoDetails? Details,
        DateTimeOffset CachedAt,
        DateTimeOffset? MediaExpiresAt,
        IReadOnlyList<string> AvailableQualityTracks);
}