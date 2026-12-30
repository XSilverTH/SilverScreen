namespace SilverScreen.Core.Domain;

public sealed record YouTubeVideoAttribute(
    string Title,
    string? Subtitle,
    string? SecondarySubtitle,
    string? ImageUrl,
    string? TargetUrl,
    bool IsPortrait);

public sealed record YouTubeVideoChapter(
    TimeSpan Start,
    string Title);

public sealed record YouTubeReplayHeatmapSegment(
    TimeSpan Start,
    TimeSpan Duration,
    double Intensity)
{
    public TimeSpan End => Start + Duration;
}

public sealed record YouTubeVideoDetails(
    string? Description,
    long? ViewCount,
    DateTimeOffset? PublishedAt,
    string Title,
    string ChannelName,
    long? LikeCount = null,
    long? CommentCount = null,
    string? Category = null,
    TimeSpan? Duration = null,
    bool IsLive = false,
    IReadOnlyList<string>? Tags = null,
    IReadOnlyList<string>? Hashtags = null,
    IReadOnlyList<YouTubeVideoAttribute>? Games = null,
    IReadOnlyList<YouTubeVideoAttribute>? Music = null,
    string? ChannelHandle = null,
    string? ChannelUrl = null,
    long? SubscriberCount = null,
    bool IsChannelVerified = false,
    IReadOnlyList<YouTubeVideoChapter>? Chapters = null,
    string? ThumbnailUrl = null,
    IReadOnlyList<VideoChannel>? Channels = null,
    IReadOnlyList<YouTubeReplayHeatmapSegment>? ReplayHeatmap = null,
    VideoBroadcastState BroadcastState = VideoBroadcastState.None,
    bool IsPremiere = false,
    long? ConcurrentViewers = null,
    DateTimeOffset? ScheduledStartTime = null,
    DateTimeOffset? StartedAt = null,
    bool IsDvrEnabled = false,
    TimeSpan? MaxDvrDuration = null,
    bool HasLiveChat = false,
    bool HasLiveChatReplay = false,
    string? OfflineMessage = null);

public sealed record YouTubeVideoDetailsResult(
    YouTubeVideoDetails? Details,
    bool IsSuccess,
    string StatusMessage);