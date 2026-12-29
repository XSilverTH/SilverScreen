using Serilog;
using SilverScreen.Core.Domain;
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
    string? PreferredAudioTrackOverride = null);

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

        if (!string.IsNullOrWhiteSpace(video.LocalFilePath))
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

        var externalSubtitles = BuildExternalSubtitles(resolved.Subtitles, options);
        var externalAudioTracks = BuildExternalAudioTracks(resolved.AudioTracks, resolved.AudioUrl);
        var source = new MpvMediaSource(
            resolved.VideoUrl,
            resolved.AudioUrl,
            resolved.UserAgent,
            false,
            options.KeepOpen,
            resolved.IsLive,
            options.StartPosition,
            options.StartPaused,
            options.RestoreVolume,
            options.RestoreSpeed,
            externalSubtitles,
            externalAudioTracks);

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

    public void PreloadUpcoming(IReadOnlyList<VideoSummary> videos, int currentIndex)
    {
        if (mediaResolver is null || videos.Count == 0)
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

    private static MpvExternalSubtitle[]? BuildExternalSubtitles(
        IReadOnlyList<ResolvedSubtitleTrack>? subtitles,
        PlaybackSourceOptions options)
    {
        if (subtitles is not { Count: > 0 })
            return null;

        var preferredLang = options.Preferences.SubtitlesEnabled
            ? options.PreferredSubtitleLanguageOverride ?? options.Preferences.PreferredSubtitleLanguage
            : null;
        var selectedIndex = MpvTrackParser.FindPreferredSubtitleIndex(subtitles, preferredLang);

        var result = new MpvExternalSubtitle[subtitles.Count];
        for (var i = 0; i < subtitles.Count; i++)
        {
            var sub = subtitles[i];
            result[i] = new MpvExternalSubtitle(
                sub.Url,
                sub.LanguageCode,
                sub.DisplayName,
                i == selectedIndex,
                sub.IsAutoGenerated);
        }

        return result;
    }

    private static MpvExternalAudioTrack[]? BuildExternalAudioTracks(
        IReadOnlyList<ResolvedAudioTrack>? audioTracks,
        string? selectedAudioUrl)
    {
        if (audioTracks is not { Count: > 0 } || string.IsNullOrWhiteSpace(selectedAudioUrl))
            return null;

        var selectedIndex = -1;
        for (var i = 0; i < audioTracks.Count; i++)
        {
            if (string.Equals(audioTracks[i].Url, selectedAudioUrl, StringComparison.Ordinal))
            {
                selectedIndex = i;
                break;
            }
        }

        if (selectedIndex < 0)
            return null;

        var result = new MpvExternalAudioTrack[audioTracks.Count];
        for (var i = 0; i < audioTracks.Count; i++)
        {
            var track = audioTracks[i];
            result[i] = new MpvExternalAudioTrack(
                track.Url,
                track.TrackId,
                track.LanguageCode,
                track.DisplayName,
                i == selectedIndex,
                track.IsDefault,
                track.IsAutoDubbed);
        }

        return result;
    }
}