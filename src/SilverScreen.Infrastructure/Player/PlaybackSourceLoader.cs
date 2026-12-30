using Serilog;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;

namespace SilverScreen.Infrastructure.Player;

public enum MediaResolutionMode
{
    Standard,
    Refresh,
    Stock
}

public sealed record PlaybackSourceOptions(
    string Quality,
    AppPreferences Preferences,
    bool KeepOpen,
    MediaResolutionMode Mode = MediaResolutionMode.Standard,
    TimeSpan? InitialDelay = null,
    TimeSpan? StartPosition = null,
    bool StartPaused = false,
    double? RestoreVolume = null,
    double? RestoreSpeed = null,
    string? PreferredSubtitleLanguageOverride = null,
    string? PreferredAudioTrackOverride = null,
    bool IsOfflineMode = false,
    LibraryEntry? LocalBundle = null,
    string? LibraryDirectory = null,
    bool ForceOnlineVideo = false,
    AvailableVideoTracks? OnlineTracksForMerge = null);

public abstract record PlaybackSourceLoadResult
{
    public sealed record Success(MpvMediaSource Source, ResolvedMedia? ResolvedMedia) : PlaybackSourceLoadResult;

    public sealed record Failure(string ErrorMessage) : PlaybackSourceLoadResult;
}

public sealed record StreamRecoveryPlan(MediaResolutionMode Mode, TimeSpan? RetryDelay);

/// <summary>
///     Resolves a <see cref="VideoSummary" /> into an <see cref="MpvMediaSource" />, handling
///     local files, YouTube stream expiry/refresh, availability-delay waiting, subtitle selection,
///     403/expiry recovery policy, and upcoming-video preloading.
/// </summary>
public sealed class PlaybackSourceLoader(
    IYouTubeMediaResolver? mediaResolver,
    TimeSpan? freshStreamRetryDelay = null,
    Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
{
    private static readonly TimeSpan DefaultFreshStreamRetryDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MaxStreamAvailabilityDelay = TimeSpan.FromSeconds(30);
    private static readonly ILogger Logger = Log.ForContext<PlaybackSourceLoader>();
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync = delayAsync ?? Task.Delay;

    private readonly TimeSpan _freshStreamRetryDelay = freshStreamRetryDelay ?? DefaultFreshStreamRetryDelay;

    public async Task<PlaybackSourceLoadResult> LoadAsync(
        VideoSummary video,
        PlaybackSourceOptions options,
        Action<TimeSpan>? onDelayDetected = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(video);
        ArgumentNullException.ThrowIfNull(options);

        if (options.InitialDelay is { } retryDelay && retryDelay > TimeSpan.Zero)
            await WaitBoundedAsync(retryDelay, onDelayDetected, cancellationToken).ConfigureAwait(false);

        if (options.LocalBundle is { } bundle &&
            !string.IsNullOrWhiteSpace(options.LibraryDirectory) &&
            !options.ForceOnlineVideo)
        {
            var bundleSource = TryBuildLocalBundleSource(bundle, options.LibraryDirectory, options);
            if (bundleSource is not null)
                return new PlaybackSourceLoadResult.Success(bundleSource, null);
        }

        if (!string.IsNullOrWhiteSpace(video.LocalFilePath) && !options.ForceOnlineVideo)
        {
            if (!Path.IsPathFullyQualified(video.LocalFilePath))
                return new PlaybackSourceLoadResult.Failure("Local playback path must be an absolute path.");

            return new PlaybackSourceLoadResult.Success(
                new MpvMediaSource(
                    video.LocalFilePath,
                    AutoSelectEmbeddedSubtitles: options.Preferences.SubtitlesEnabled,
                    KeepOpen: options.KeepOpen,
                    StartPosition: options.StartPosition,
                    StartPaused: options.StartPaused,
                    RestoreVolume: options.RestoreVolume,
                    RestoreSpeed: options.RestoreSpeed),
                null);
        }

        if (options.IsOfflineMode)
            return new PlaybackSourceLoadResult.Failure("This video is not downloaded for offline playback.");

        if (string.IsNullOrWhiteSpace(video.Id) || !PlaybackRequest.LooksLikeYouTubeVideoId(video.Id))
            return new PlaybackSourceLoadResult.Failure("No playable URL is available.");

        if (mediaResolver is null)
            return new PlaybackSourceLoadResult.Failure("No media resolver is configured for embedded playback.");

        var result = await (options.Mode == MediaResolutionMode.Stock
                ? mediaResolver.ResolveStockMediaAsync(video.Id, options.Quality, cancellationToken,
                    options.PreferredAudioTrackOverride)
                : mediaResolver.ResolveMediaAsync(
                    video.Id, options.Quality, options.Mode == MediaResolutionMode.Refresh, cancellationToken,
                    options.PreferredAudioTrackOverride))
            .ConfigureAwait(false);

        if (result is YouTubeMediaResolutionResult.Success(var media) &&
            options.Mode == MediaResolutionMode.Standard &&
            IsExpiringSoon(media.ExpiresAt))
        {
            var refreshed = await mediaResolver
                .ResolveMediaAsync(video.Id, options.Quality, true, cancellationToken,
                    options.PreferredAudioTrackOverride)
                .ConfigureAwait(false);

            switch (refreshed)
            {
                case YouTubeMediaResolutionResult.Success(var freshMedia):
                    media = freshMedia;
                    break;
                case YouTubeMediaResolutionResult.Failure(var refreshError) when IsExpired(media.ExpiresAt):
                    return new PlaybackSourceLoadResult.Failure(refreshError);
            }

            result = new YouTubeMediaResolutionResult.Success(media);
        }

        if (result is YouTubeMediaResolutionResult.Failure(var statusMessage))
            return new PlaybackSourceLoadResult.Failure(statusMessage);

        if (result is not YouTubeMediaResolutionResult.Success(var resolved) ||
            string.IsNullOrWhiteSpace(resolved.VideoUrl) ||
            !Uri.TryCreate(resolved.VideoUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return new PlaybackSourceLoadResult.Failure("Resolved stream URL is invalid.");

        if (resolved.AvailableAt is { } availableAt)
        {
            var availabilityDelay = availableAt - DateTimeOffset.UtcNow;
            if (availabilityDelay > TimeSpan.Zero)
            {
                Logger.Information(
                    "Waiting {DelaySeconds:0.0}s for YouTube stream {VideoId} availability timestamp",
                    availabilityDelay.TotalSeconds, video.Id);
                await WaitBoundedAsync(availabilityDelay, onDelayDetected, cancellationToken).ConfigureAwait(false);
            }
        }

        Logger.Debug(
            "Resolved YouTube stream {VideoId}; ClientProfile: {ClientProfile}; ExperimentalFastStartup: {ExperimentalFastStartup}",
            video.Id, resolved.ClientProfile, resolved.UsedExperimentalFastStartup);

        var externalSubtitles = BuildMergedExternalSubtitles(
            options.LocalBundle, options.LibraryDirectory, resolved.Subtitles, options);
        var externalAudioTracks = BuildMergedExternalAudioTracks(
            options.LocalBundle, options.LibraryDirectory, resolved.AudioTracks, resolved.AudioUrl, options);
        var primaryAudioUri = externalAudioTracks?.FirstOrDefault(static t => t.IsSelected)?.Url ?? resolved.AudioUrl;
        var source = new MpvMediaSource(
            resolved.VideoUrl,
            primaryAudioUri,
            resolved.UserAgent,
            false,
            options.KeepOpen,
            resolved.IsLive,
            options.StartPosition,
            options.StartPaused,
            options.RestoreVolume,
            options.RestoreSpeed,
            externalSubtitles,
            externalAudioTracks,
            resolved.IsDvrEnabled,
            resolved.LiveTargetBitrate);

        return new PlaybackSourceLoadResult.Success(source, resolved);
    }

    public StreamRecoveryPlan? TryPlanRecovery(
        VideoSummary video,
        MpvMediaEndedEventArgs ended,
        ResolvedMedia? resolvedMedia,
        bool hadMedia,
        bool hasRetriedCurrentItem,
        DateTimeOffset? lastRecoveryAt)
    {
        if (mediaResolver is null ||
            !string.IsNullOrWhiteSpace(video.LocalFilePath) ||
            !PlaybackRequest.LooksLikeYouTubeVideoId(video.Id))
            return null;

        if (!CanAttemptRecovery(hadMedia, hasRetriedCurrentItem, lastRecoveryAt))
            return null;

        var httpStatus = ended.HttpStatusCode ?? MpvEngine.ParseHttpStreamErrorStatus(ended.ErrorDetail);
        var mode = !hadMedia && resolvedMedia is { UsedExperimentalFastStartup: true } && httpStatus == 403
            ? MediaResolutionMode.Stock
            : MediaResolutionMode.Refresh;

        if (mode == MediaResolutionMode.Refresh &&
            !IsRecoverableStreamError(ended.ErrorDetail, httpStatus, resolvedMedia))
            return null;

        TimeSpan? retryDelay = null;
        if (mode == MediaResolutionMode.Refresh && !IsExpiringSoon(resolvedMedia?.ExpiresAt))
        {
            if (resolvedMedia?.AvailableAt is { } availableAt && availableAt > DateTimeOffset.UtcNow)
                retryDelay = availableAt - DateTimeOffset.UtcNow;
            else if (!hadMedia && _freshStreamRetryDelay > TimeSpan.Zero)
                retryDelay = _freshStreamRetryDelay;
        }

        mediaResolver.Invalidate(video.Id);
        return new StreamRecoveryPlan(mode, retryDelay);
    }

    public void PreloadUpcoming(IReadOnlyList<VideoSummary> videos, int currentIndex, bool isOfflineMode = false)
    {
        if (isOfflineMode || mediaResolver is null || videos.Count == 0)
            return;

        var start = Math.Max(0, currentIndex + 1);
        if (start >= videos.Count)
            return;

        var upcomingIds = new List<string>();
        for (var i = start; i < videos.Count; i++)
        {
            var video = videos[i];
            if (string.IsNullOrWhiteSpace(video.LocalFilePath) &&
                PlaybackRequest.LooksLikeYouTubeVideoId(video.Id))
                upcomingIds.Add(video.Id);
        }

        if (upcomingIds.Count > 0)
            mediaResolver.PreloadUpcoming(upcomingIds);
    }

    public static bool IsRecoverableStreamError(string? detail, ResolvedMedia? media)
    {
        return IsRecoverableStreamError(detail, MpvEngine.ParseHttpStreamErrorStatus(detail), media);
    }

    private static bool IsRecoverableStreamError(string? detail, int? httpStatus, ResolvedMedia? media)
    {
        return IsExpiringSoon(media?.ExpiresAt) ||
               (httpStatus ?? MpvEngine.ParseHttpStreamErrorStatus(detail)) is 403 or 404 or 410;
    }

    private static bool CanAttemptRecovery(bool hadMedia, bool hasRetriedCurrentItem, DateTimeOffset? lastRecoveryAt)
    {
        if (!hasRetriedCurrentItem)
            return true;

        return hadMedia &&
               lastRecoveryAt is { } last &&
               DateTimeOffset.UtcNow - last >= TimeSpan.FromSeconds(10);
    }

    private static bool IsExpiringSoon(DateTimeOffset? expiresAt)
    {
        return expiresAt is { } exp && exp <= DateTimeOffset.UtcNow + TimeSpan.FromSeconds(60);
    }

    private static bool IsExpired(DateTimeOffset? expiresAt)
    {
        return expiresAt is { } exp && exp <= DateTimeOffset.UtcNow;
    }

    private async Task WaitBoundedAsync(
        TimeSpan delay,
        Action<TimeSpan>? onDelayDetected,
        CancellationToken cancellationToken)
    {
        var bounded = delay > MaxStreamAvailabilityDelay ? MaxStreamAvailabilityDelay : delay;
        if (bounded <= TimeSpan.Zero)
            return;

        onDelayDetected?.Invoke(bounded);
        await _delayAsync(bounded, cancellationToken).ConfigureAwait(false);
    }

    private static MpvMediaSource? TryBuildLocalBundleSource(
        LibraryEntry bundle,
        string libraryDirectory,
        PlaybackSourceOptions options)
    {
        var isAudioOnlyRequested = string.Equals(options.Quality, "Audio", StringComparison.OrdinalIgnoreCase) ||
                                   string.Equals(options.Quality, "Audio only", StringComparison.OrdinalIgnoreCase);

        var localVideo = isAudioOnlyRequested
            ? null
            : bundle.GetPreferredVideoTrack(libraryDirectory, options.Quality);
        var localAudio = bundle.GetPreferredAudioTrack(libraryDirectory, options.PreferredAudioTrackOverride);

        if (localVideo is null && localAudio is null)
            return null;

        var onlineTracks = options.IsOfflineMode ? null : options.OnlineTracksForMerge;
        var mergedAudio = BuildMergedExternalAudioTracks(
            bundle, libraryDirectory, onlineTracks?.AudioTracks, null, options);
        var mergedSubtitles = BuildMergedExternalSubtitles(
            bundle, libraryDirectory, onlineTracks?.Subtitles, options);

        if (localVideo is not null)
        {
            var primaryAudio = mergedAudio?.FirstOrDefault(static t => t.IsSelected)?.Url
                               ?? localAudio?.ResolveFilePath(libraryDirectory);
            return new MpvMediaSource(
                localVideo.ResolveFilePath(libraryDirectory),
                primaryAudio,
                null,
                false,
                options.KeepOpen,
                false,
                options.StartPosition,
                options.StartPaused,
                options.RestoreVolume,
                options.RestoreSpeed,
                mergedSubtitles,
                mergedAudio);
        }

        // Audio-only local playback
        var primaryAudioPath = mergedAudio?.FirstOrDefault(static t => t.IsSelected)?.Url
                               ?? localAudio!.ResolveFilePath(libraryDirectory);
        return new MpvMediaSource(
            primaryAudioPath,
            null,
            null,
            false,
            options.KeepOpen,
            false,
            options.StartPosition,
            options.StartPaused,
            options.RestoreVolume,
            options.RestoreSpeed,
            mergedSubtitles,
            mergedAudio is { Length: > 1 } ? mergedAudio : null);
    }

    private static MpvExternalSubtitle[]? BuildMergedExternalSubtitles(
        LibraryEntry? bundle,
        string? libraryDirectory,
        IReadOnlyList<ResolvedSubtitleTrack>? onlineSubtitles,
        PlaybackSourceOptions options)
    {
        var merged = new List<(string Url, string Lang, string Name, bool IsAuto)>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (bundle is not null && !string.IsNullOrWhiteSpace(libraryDirectory))
        {
            foreach (var sub in bundle.SubtitleTracks)
            {
                if (!sub.IsAvailable(libraryDirectory))
                    continue;
                if (seenKeys.Add(sub.CanonicalKey))
                    merged.Add((sub.ResolveFilePath(libraryDirectory), sub.LanguageCode, sub.DisplayName,
                        sub.IsAutoGenerated));
            }
        }

        if (onlineSubtitles is { Count: > 0 })
        {
            foreach (var sub in onlineSubtitles)
            {
                var key = LibrarySubtitleTrack.BuildCanonicalKey(sub.LanguageCode, sub.IsAutoGenerated);
                if (seenKeys.Add(key))
                    merged.Add((sub.Url, sub.LanguageCode, sub.DisplayName, sub.IsAutoGenerated));
            }
        }

        if (merged.Count == 0)
            return null;

        var preferredLang = options.Preferences.SubtitlesEnabled
            ? options.PreferredSubtitleLanguageOverride ?? options.Preferences.PreferredSubtitleLanguage
            : options.PreferredSubtitleLanguageOverride;
        var resolvedView = merged.Select(static s => new ResolvedSubtitleTrack(s.Url, s.Lang, s.Name, s.IsAuto)).ToArray();
        var selectedIndex = string.IsNullOrWhiteSpace(preferredLang)
            ? -1
            : MpvTrackParser.FindPreferredSubtitleIndex(resolvedView, preferredLang);

        var result = new MpvExternalSubtitle[merged.Count];
        for (var i = 0; i < merged.Count; i++)
        {
            var item = merged[i];
            result[i] = new MpvExternalSubtitle(
                item.Url,
                item.Lang,
                item.Name,
                i == selectedIndex,
                item.IsAuto);
        }

        return result;
    }

    private static MpvExternalAudioTrack[]? BuildMergedExternalAudioTracks(
        LibraryEntry? bundle,
        string? libraryDirectory,
        IReadOnlyList<ResolvedAudioTrack>? onlineAudioTracks,
        string? selectedOnlineAudioUrl,
        PlaybackSourceOptions options)
    {
        var merged = new List<(string Url, string TrackId, string Lang, string Name, bool IsDefault, bool IsAutoDubbed)>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (bundle is not null && !string.IsNullOrWhiteSpace(libraryDirectory))
        {
            foreach (var audio in bundle.AudioTracks)
            {
                if (!audio.IsAvailable(libraryDirectory))
                    continue;
                if (seenKeys.Add(audio.CanonicalKey))
                    merged.Add((audio.ResolveFilePath(libraryDirectory), audio.TrackId, audio.LanguageCode,
                        audio.DisplayName, audio.IsDefault, audio.IsAutoDubbed));
            }
        }

        if (onlineAudioTracks is { Count: > 0 })
        {
            foreach (var audio in onlineAudioTracks)
            {
                var key = LibraryAudioTrack.BuildCanonicalKey(audio.TrackId, audio.LanguageCode, audio.IsAutoDubbed);
                if (seenKeys.Add(key))
                    merged.Add((audio.Url, audio.TrackId, audio.LanguageCode, audio.DisplayName,
                        audio.IsDefault, audio.IsAutoDubbed));
            }
        }

        if (merged.Count == 0)
            return null;

        var selectedIndex = -1;
        var overrideKey = options.PreferredAudioTrackOverride;
        if (!string.IsNullOrWhiteSpace(overrideKey))
        {
            selectedIndex = merged.FindIndex(t =>
                string.Equals(t.TrackId, overrideKey, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(LibraryAudioTrack.BuildCanonicalKey(t.TrackId, t.Lang, t.IsAutoDubbed), overrideKey,
                    StringComparison.OrdinalIgnoreCase) ||
                string.Equals(t.Lang, overrideKey, StringComparison.OrdinalIgnoreCase));
        }

        if (selectedIndex < 0 && !string.IsNullOrWhiteSpace(selectedOnlineAudioUrl))
            selectedIndex = merged.FindIndex(t => string.Equals(t.Url, selectedOnlineAudioUrl, StringComparison.Ordinal));

        if (selectedIndex < 0)
            selectedIndex = merged.FindIndex(static t => t.IsDefault);
        if (selectedIndex < 0)
            selectedIndex = 0;

        var result = new MpvExternalAudioTrack[merged.Count];
        for (var i = 0; i < merged.Count; i++)
        {
            var t = merged[i];
            result[i] = new MpvExternalAudioTrack(
                t.Url, t.TrackId, t.Lang, t.Name, i == selectedIndex, t.IsDefault, t.IsAutoDubbed);
        }

        return result;
    }
}