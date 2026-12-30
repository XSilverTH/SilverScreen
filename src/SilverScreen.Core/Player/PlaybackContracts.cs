using SilverScreen.Core.Domain;

namespace SilverScreen.Core.Player;

public interface IPlaybackService
{
    Task<string> PlayAsync(PlaybackRequest request);

    Task<string> PlayAlternateAsync(PlaybackRequest request)
    {
        return PlayAsync(request);
    }
}

public interface IPlaybackPresenceService : IDisposable
{
    void SetPlaybackState(PlaybackRequest request, PlaybackPresenceState state);
    void Clear();
}

public interface IVideoEngagementService
{
    Task<VideoEngagement?> GetEngagementAsync(string videoId, CancellationToken cancellationToken = default);
}

public interface IYouTubeMediaResolver
{
    Task<YouTubeMediaResolutionResult> ResolveMediaAsync(
        string videoId, string? preferredQuality = null, bool forceRefresh = false,
        CancellationToken cancellationToken = default, string? preferredAudioTrack = null);

    Task<YouTubeMediaResolutionResult> ResolveStockMediaAsync(
        string videoId, string? preferredQuality = null, CancellationToken cancellationToken = default,
        string? preferredAudioTrack = null);

    Task<YouTubeVideoDetailsResult> GetVideoDetailsAsync(
        string videoId, bool forceRefresh = false, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> GetQualityTracksAsync(
        string videoId, CancellationToken cancellationToken = default);

    Task<AvailableVideoTracks?> GetAvailableTracksAsync(
        string videoId, CancellationToken cancellationToken = default)
    {
        return Task.FromResult<AvailableVideoTracks?>(null);
    }

    void PreloadUpcoming(IReadOnlyList<string> videoIds, int maxCount = 3);
    void Invalidate(string videoId);
}

public interface IYouTubePlaybackProgressService
{
    Task<YouTubePlaybackProgress?> GetAsync(string videoId, CancellationToken cancellationToken = default);
}

public interface IYouTubePlaybackTelemetryService : IDisposable
{
    IYouTubePlaybackTelemetrySession Start(PlaybackRequest request);
}

public interface IYouTubePlaybackTelemetrySession : IDisposable
{
    void UpdateQueue(PlaybackRequest request, int currentIndex);
    void UpdateState(PlaybackPresenceState state);
}

public interface IYouTubeRatingService
{
    Task<YouTubeRatingState> GetRatingStateAsync(string videoId, CancellationToken cancellationToken = default);
    Task<bool> SubmitVoteAsync(string videoId, VideoVote vote, CancellationToken cancellationToken = default);
    Task<bool> RemoveVoteAsync(string videoId, VideoVote vote, CancellationToken cancellationToken = default);
}

public interface IWatchHistoryPauseState
{
    bool IsPaused { get; }
    event EventHandler? Changed;
    void SetPaused(bool paused);
}

public sealed class WatchHistoryPauseState : IWatchHistoryPauseState
{
    private int _isPaused;
    public bool IsPaused => Volatile.Read(ref _isPaused) != 0;
    public event EventHandler? Changed;

    public void SetPaused(bool paused)
    {
        var next = paused ? 1 : 0;
        if (Interlocked.Exchange(ref _isPaused, next) != next)
            Changed?.Invoke(this, EventArgs.Empty);
    }
}