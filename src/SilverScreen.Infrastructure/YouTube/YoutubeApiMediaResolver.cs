using Serilog;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Common;
using YoutubeAPI.Exceptions;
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
    internal const int MaxCachedEntries = 50;
    private const int MaxPreloadCount = 5;
    private const int MaxConcurrentPreloads = 2;
    private static readonly TimeSpan ExpirySafetyMargin = TimeSpan.FromSeconds(30);

    private static readonly ILogger Logger = Log.ForContext<YoutubeApiMediaResolver>();

    private readonly BoundedLruCache<string, CachedVideoEntry> _cache;
    private readonly TimeSpan _cacheDuration;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Func<VideoId, CancellationToken, Task<StreamManifest>> _fetchManifestAsync;
    private readonly Func<VideoId, CancellationToken, Task<Video>> _fetchVideoAsync;
    private readonly Dictionary<string, RefCountedLock> _fetchLocks = new(StringComparer.Ordinal);
    private readonly Lock _fetchLocksGate = new();
    private readonly HashSet<string> _inFlightPreloads = new(StringComparer.Ordinal);
    private readonly HashSet<string> _latestPreloadTargets = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _preloadConcurrency = new(MaxConcurrentPreloads, MaxConcurrentPreloads);
    private readonly Lock _preloadGate = new();
    private readonly IPreferencesService _preferencesService;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _timeout;
    private bool _disposed;

    public YoutubeApiMediaResolver(
        IPreferencesService preferencesService,
        IYouTubeClientProvider clientProvider,
        TimeSpan? timeout = null,
        TimeSpan? cacheDuration = null,
        TimeProvider? timeProvider = null)
        : this(
            preferencesService,
            (videoId, ct) => (clientProvider ?? throw new ArgumentNullException(nameof(clientProvider)))
                .GetClient().Videos.GetStreamManifestAsync(videoId, ct),
            (videoId, ct) => (clientProvider ?? throw new ArgumentNullException(nameof(clientProvider)))
                .GetClient().Videos.GetAsync(videoId, ct),
            timeout,
            cacheDuration,
            timeProvider)
    {
    }

    internal YoutubeApiMediaResolver(
        IPreferencesService preferencesService,
        Func<VideoId, CancellationToken, Task<StreamManifest>> fetchManifestAsync,
        Func<VideoId, CancellationToken, Task<Video>> fetchVideoAsync,
        TimeSpan? timeout = null,
        TimeSpan? cacheDuration = null,
        TimeProvider? timeProvider = null)
    {
        _preferencesService = preferencesService ?? throw new ArgumentNullException(nameof(preferencesService));
        _fetchManifestAsync = fetchManifestAsync ?? throw new ArgumentNullException(nameof(fetchManifestAsync));
        _fetchVideoAsync = fetchVideoAsync ?? throw new ArgumentNullException(nameof(fetchVideoAsync));
        _timeout = timeout ?? TimeSpan.FromSeconds(30);
        _cacheDuration = cacheDuration ?? TimeSpan.FromMinutes(15);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _cache = new BoundedLruCache<string, CachedVideoEntry>(MaxCachedEntries, StringComparer.Ordinal, _timeProvider);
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

    public async Task<YouTubeMediaResolutionResult> ResolveMediaAsync(
        string videoId,
        string? preferredQuality = null,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoId) || !PlaybackRequest.LooksLikeYouTubeVideoId(videoId))
            return new YouTubeMediaResolutionResult.Failure("Media is unavailable for this video.");

        var prefs = _preferencesService.GetPreferences();
        var quality = string.IsNullOrWhiteSpace(preferredQuality)
            ? prefs.Quality.ToPersistedString()
            : preferredQuality;
        var preferredCodec = prefs.PreferredCodec;

        var cached = TryGetValidEntry(videoId, forceRefresh, requireManifest: true);
        if (cached?.Manifest is not null)
        {
            var cachedMedia = TrySelectMedia(cached.Manifest, quality, preferredCodec, cached.Details, videoId);
            if (cachedMedia is not null && !IsMediaExpired(cachedMedia.ExpiresAt))
                return new YouTubeMediaResolutionResult.Success(cachedMedia);
        }

        var manifestResult = await EnsureManifestCachedAsync(videoId, forceRefresh, cancellationToken)
            .ConfigureAwait(false);
        if (!manifestResult.IsSuccess || manifestResult.Entry?.Manifest is null)
            return new YouTubeMediaResolutionResult.Failure(
                manifestResult.ErrorMessage ?? "Failed to extract video formats.");

        var selected = TrySelectMedia(
            manifestResult.Entry.Manifest,
            quality,
            preferredCodec,
            manifestResult.Entry.Details,
            videoId);

        if (selected is null)
            return new YouTubeMediaResolutionResult.Failure("No suitable media formats found.");

        return new YouTubeMediaResolutionResult.Success(selected);
    }

    public async Task<YouTubeVideoDetailsResult> GetVideoDetailsAsync(
        string videoId,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoId) || !PlaybackRequest.LooksLikeYouTubeVideoId(videoId))
            return new YouTubeVideoDetailsResult(null, false, "Video details are unavailable for this video.");

        var cached = TryGetValidEntry(videoId, forceRefresh);
        if (cached?.Details is not null)
            return new YouTubeVideoDetailsResult(cached.Details, true, "Video details loaded.");

        var fetchLock = AcquireFetchLock(videoId);
        var acquired = false;
        try
        {
            await fetchLock.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;

            cached = TryGetValidEntry(videoId, forceRefresh);
            if (cached?.Details is not null)
                return new YouTubeVideoDetailsResult(cached.Details, true, "Video details loaded.");

            var details = await FetchVideoDetailsFromApiAsync(videoId, cancellationToken).ConfigureAwait(false);
            if (!details.IsSuccess || details.Details is null)
                return new YouTubeVideoDetailsResult(null, false,
                    details.ErrorMessage ?? "Failed to load video details.");

            var entry = cached is not null
                ? cached with { Details = details.Details }
                : new CachedVideoEntry(
                    null,
                    details.Details,
                    _timeProvider.GetUtcNow(),
                    null,
                    []);
            _cache.Set(videoId, entry);
            return new YouTubeVideoDetailsResult(details.Details, true, "Video details loaded.");
        }
        finally
        {
            ReleaseFetchLock(videoId, fetchLock, acquired);
        }
    }

    public async Task<IReadOnlyList<string>> GetQualityTracksAsync(
        string videoId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoId) || !PlaybackRequest.LooksLikeYouTubeVideoId(videoId))
            return [];

        var cached = TryGetValidEntry(videoId, forceRefresh: false, requireManifest: true);
        if (cached?.Manifest is not null)
            return cached.AvailableQualityTracks;

        try
        {
            var result = await EnsureManifestCachedAsync(videoId, forceRefresh: false, cancellationToken)
                .ConfigureAwait(false);
            return result.Entry?.AvailableQualityTracks ?? [];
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

    internal async Task PreloadUpcomingAsync(
        IReadOnlyList<string> videoIds,
        int maxCount = 3,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || videoIds is null || videoIds.Count == 0 || maxCount <= 0)
            return;

        var limit = Math.Clamp(maxCount, 1, MaxPreloadCount);
        var targets = new List<string>(limit);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawId in videoIds)
        {
            if (string.IsNullOrWhiteSpace(rawId))
                continue;
            var id = rawId.Trim();
            if (!PlaybackRequest.LooksLikeYouTubeVideoId(id) || !seen.Add(id))
                continue;

            targets.Add(id);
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

        var tasks = new List<Task>(targets.Count);
        foreach (var videoId in targets)
        {
            if (_disposed || cancellationToken.IsCancellationRequested)
                break;

            if (TryGetValidEntry(videoId, forceRefresh: false, requireManifest: true) is not null)
                continue;

            lock (_preloadGate)
            {
                if (_disposed || !_inFlightPreloads.Add(videoId))
                    continue;
            }

            tasks.Add(PreloadSingleAsync(videoId, cancellationToken));
        }

        if (tasks.Count > 0)
            await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    public void Invalidate(string videoId)
    {
        if (!string.IsNullOrWhiteSpace(videoId))
            _cache.Remove(videoId);
    }

    private async Task PreloadSingleAsync(string videoId, CancellationToken cancellationToken)
    {
        var acquiredConcurrency = false;
        try
        {
            if (_disposed || cancellationToken.IsCancellationRequested || !IsPreloadTargetRelevant(videoId))
                return;

            await _preloadConcurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquiredConcurrency = true;

            if (_disposed || cancellationToken.IsCancellationRequested || !IsPreloadTargetRelevant(videoId))
                return;

            if (TryGetValidEntry(videoId, forceRefresh: false, requireManifest: true) is not null)
                return;

            var result = await EnsureManifestCachedAsync(videoId, forceRefresh: false, cancellationToken)
                .ConfigureAwait(false);
            if (!result.IsSuccess)
                Logger.Debug("Queue preload skipped/failed for {VideoId}: {Reason}", videoId,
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
            Logger.Debug(ex, "Queue preload failed for {VideoId}", videoId);
        }
        finally
        {
            if (acquiredConcurrency)
            {
                try
                {
                    _preloadConcurrency.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            lock (_preloadGate)
            {
                _inFlightPreloads.Remove(videoId);
            }
        }
    }

    private bool IsPreloadTargetRelevant(string videoId)
    {
        lock (_preloadGate)
        {
            return _latestPreloadTargets.Contains(videoId);
        }
    }

    private async Task<(bool IsSuccess, CachedVideoEntry? Entry, string? ErrorMessage)> EnsureManifestCachedAsync(
        string videoId,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        var fetchLock = AcquireFetchLock(videoId);
        var acquired = false;
        try
        {
            await fetchLock.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;

            YouTubeVideoDetails? existingDetails = null;
            if (!forceRefresh && _cache.TryGetValue(videoId, out var rawEntry) &&
                _timeProvider.GetUtcNow() - rawEntry.CachedAt <= _cacheDuration)
                existingDetails = rawEntry.Details;

            var cached = TryGetValidEntry(videoId, forceRefresh, requireManifest: true);
            if (cached?.Manifest is not null)
                return (true, cached, null);

            var fetchResult = await FetchStreamManifestAsync(videoId, cancellationToken).ConfigureAwait(false);
            if (!fetchResult.IsSuccess || fetchResult.Manifest is null)
                return (false, null, fetchResult.ErrorMessage ?? "Failed to extract video formats.");

            var manifest = fetchResult.Manifest;
            var qualityTracks = YouTubeStreamSelector.GetAvailableQualityTracks(manifest);
            var expiry = ComputeManifestExpiry(manifest);
            var newEntry = new CachedVideoEntry(
                manifest,
                existingDetails,
                _timeProvider.GetUtcNow(),
                expiry,
                qualityTracks);

            _cache.Set(videoId, newEntry);
            return (true, newEntry, null);
        }
        finally
        {
            ReleaseFetchLock(videoId, fetchLock, acquired);
        }
    }

    private async Task<(bool IsSuccess, StreamManifest? Manifest, string? ErrorMessage)> FetchStreamManifestAsync(
        string videoId,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_timeout);

        try
        {
            var manifest = await _fetchManifestAsync(VideoId.Parse(videoId), timeoutCts.Token)
                .ConfigureAwait(false);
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
            return (false, null,
                $"Failed to extract video formats: {DiagnosticSanitizer.Sanitize(ex.Message)}");
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Unexpected failure resolving stream manifest for {VideoId}", videoId);
            return (false, null,
                $"Failed to extract video formats: {DiagnosticSanitizer.Sanitize(ex.Message)}");
        }
    }

    private async Task<(bool IsSuccess, YouTubeVideoDetails? Details, string? ErrorMessage)>
        FetchVideoDetailsFromApiAsync(string videoId, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_timeout);

        try
        {
            var (summary, description, _, _, _) = await _fetchVideoAsync(VideoId.Parse(videoId), timeoutCts.Token)
                .ConfigureAwait(false);
            return (true, new YouTubeVideoDetails(
                description,
                summary.Statistics.ViewCount,
                summary.PublishedAt,
                summary.Title,
                summary.Channel.Title), null);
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

    private CachedVideoEntry? TryGetValidEntry(string videoId, bool forceRefresh, bool requireManifest = false)
    {
        if (forceRefresh)
        {
            _cache.Remove(videoId);
            return null;
        }

        if (!_cache.TryGetValue(videoId, out var entry))
            return null;

        var now = _timeProvider.GetUtcNow();
        if (now - entry.CachedAt > _cacheDuration)
        {
            _cache.Remove(videoId);
            return null;
        }

        if (entry.Manifest is not null && IsMediaExpired(entry.MediaExpiresAt))
        {
            if (entry.Details is not null)
            {
                var demoted = entry with { Manifest = null, MediaExpiresAt = null, AvailableQualityTracks = [] };
                _cache.Set(videoId, demoted);
                return requireManifest ? null : demoted;
            }

            _cache.Remove(videoId);
            return null;
        }

        if (requireManifest && entry.Manifest is null)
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
        DateTimeOffset? earliest = manifest.ExpiresAt;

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

    private RefCountedLock AcquireFetchLock(string videoId)
    {
        lock (_fetchLocksGate)
        {
            if (!_fetchLocks.TryGetValue(videoId, out var entry))
            {
                entry = new RefCountedLock();
                _fetchLocks[videoId] = entry;
            }

            entry.RefCount++;
            return entry;
        }
    }

    private void ReleaseFetchLock(string videoId, RefCountedLock entry, bool acquired)
    {
        if (acquired)
            entry.Semaphore.Release();

        lock (_fetchLocksGate)
        {
            if (--entry.RefCount == 0 &&
                _fetchLocks.TryGetValue(videoId, out var current) &&
                ReferenceEquals(current, entry))
            {
                _fetchLocks.Remove(videoId);
                entry.Semaphore.Dispose();
            }
        }
    }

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
