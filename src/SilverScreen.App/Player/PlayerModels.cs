using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;

namespace SilverScreen.Player;

public sealed record QualityOption(string Quality, string Label, bool IsOffline);

public sealed record PlayerQueueState(
    int Count,
    int CurrentIndex,
    bool CanGoPrevious,
    bool CanGoNext,
    bool IsSidebarOpen,
    bool IsQueuePlayback = false,
    int QueueItemCount = 0)
{
    public static PlayerQueueState Empty { get; } = new(0, -1, false, false, false);
    public bool HasMultiple => Count > 1;
    public bool HasQueueItems => QueueItemCount > 0;
}

public sealed record PlayerLoadingState(bool IsLoading, bool IsBuffering, int BufferingPercent)
{
    public static PlayerLoadingState Idle { get; } = new(false, false, 0);
}

public sealed record PlayerAudioState(double Volume, bool IsMuted)
{
    public static PlayerAudioState Default { get; } = new(100, false);
}

public sealed record PlayerEngagementState(
    VideoEngagement? Engagement,
    YouTubeRatingState RatingState,
    bool CanVote,
    bool RydEnabled)
{
    public static PlayerEngagementState Empty(bool rydEnabled)
    {
        return new PlayerEngagementState(null, YouTubeRatingState.None, false, rydEnabled);
    }
}

public sealed record PlayerPromptState(
    ResumePromptMode ResumeMode,
    TimeSpan ResumePosition,
    SponsorBlockSegment? ManualSkipSegment)
{
    public static PlayerPromptState None { get; } = new(ResumePromptMode.None, TimeSpan.Zero, null);
}

public sealed record PlayerVideoDetailsState(
    YouTubeVideoDetails? Details,
    bool IsLoading,
    string? Error)
{
    public static PlayerVideoDetailsState Empty { get; } = new(null, false, null);
}

public sealed record PlayerErrorState(PlayerErrorInfo Info, VideoSummary? FailedVideo);

public sealed record PlayerLiveState(
    bool IsLive,
    bool IsUpcoming,
    bool IsPremiere,
    bool IsDvrEnabled,
    bool IsLowLatency,
    bool HasLiveChat,
    bool HasLiveChatReplay,
    long? ConcurrentViewers,
    DateTimeOffset? ScheduledStartTime,
    DateTimeOffset? StartedAt,
    string? OfflineMessage,
    bool LiveEnded,
    bool WaitingAutoPlay = true,
    bool WaitingNotify = false)
{
    public static PlayerLiveState None { get; } = new(
        false, false, false, false, false, false, false,
        null, null, null, null, false);

    public bool SupportsChat => IsLive || IsUpcoming || HasLiveChat || HasLiveChatReplay;
}