using SilverScreen.Core.Common;

namespace SilverScreen.Core.Domain;

public enum VideoBroadcastState
{
    None,
    Upcoming,
    Live,
    Replay
}

public sealed record VideoSummary(
    string Id,
    string Title,
    string ChannelName,
    TimeSpan Duration,
    string ThumbnailUrl,
    bool IsShort,
    string? WatchUrl = null,
    DateOnly? ApproximateUploadDate = null,
    DateTimeOffset? PublishedAt = null,
    string? ChannelUrl = null,
    YouTubePlaybackProgress? PlaybackProgress = null,
    string? LocalFilePath = null,
    EquatableArray<VideoChannel> Channels = default,
    long? ViewCount = null)
{
    public const string PlaceholderChannelName = "YouTube";

    public VideoBroadcastState BroadcastState { get; init; }
    public DateTimeOffset? ScheduledStartTime { get; init; }
    public long? ConcurrentViewers { get; init; }
    public bool IsPremiere { get; init; }
    public bool HasLiveChatReplay { get; init; }

    public bool HasPlaceholderTitle =>
        string.IsNullOrWhiteSpace(Title) ||
        string.Equals(Title, FormatPlaceholderTitle(Id), StringComparison.Ordinal);

    public bool HasPlaceholderChannel =>
        string.IsNullOrWhiteSpace(ChannelName) ||
        (string.Equals(ChannelName, PlaceholderChannelName, StringComparison.Ordinal) &&
         string.IsNullOrWhiteSpace(ChannelUrl));

    public bool IsMultiChannel => Channels.Count > 1;

    public bool HasNavigableChannel
    {
        get
        {
            if (Channels.Count <= 0)
                return VideoChannel.IsNavigableUrl(ChannelUrl);

            foreach (var channel in Channels.AsSpan())
                if (channel.IsNavigable)
                    return true;

            return false;
        }
    }

    public string DisplayChannelName =>
        VideoChannel.FormatDisplayName(Channels.Count > 0 ? Channels : (IReadOnlyList<VideoChannel>?)null, ChannelName);

    public static string FormatPlaceholderTitle(string videoId)
    {
        return $"YouTube video {videoId}";
    }

    public static VideoSummary CreatePlaceholder(string videoId, bool isShort = false, string? watchUrl = null)
    {
        return new VideoSummary(
            videoId,
            FormatPlaceholderTitle(videoId),
            PlaceholderChannelName,
            TimeSpan.Zero,
            string.Empty,
            isShort,
            watchUrl);
    }

    public VideoSummary WithDetails(YouTubeVideoDetails details)
    {
        ArgumentNullException.ThrowIfNull(details);

        var title = HasPlaceholderTitle && !string.IsNullOrWhiteSpace(details.Title)
            ? details.Title
            : Title;
        var channels = details.Channels is { Count: > 0 } detailChannels &&
                       (Channels.IsEmpty || detailChannels.Count > Channels.Count ||
                        (Channels.Count == detailChannels.Count && HasMissingChannelMetadata(Channels, detailChannels)))
            ? [.. detailChannels]
            : Channels;
        var channelName = HasPlaceholderChannel && !string.IsNullOrWhiteSpace(details.ChannelName)
            ? details.ChannelName
            : ChannelName;
        var channelUrl = !VideoChannel.IsNavigableUrl(ChannelUrl) && !string.IsNullOrWhiteSpace(details.ChannelUrl)
            ? details.ChannelUrl
            : ChannelUrl;
        var duration = Duration <= TimeSpan.Zero && details is { IsLive: false, Duration: { Ticks: > 0 } d }
            ? d
            : Duration;
        var thumbnailUrl = string.IsNullOrWhiteSpace(ThumbnailUrl) && !string.IsNullOrWhiteSpace(details.ThumbnailUrl)
            ? details.ThumbnailUrl
            : ThumbnailUrl;
        var publishedAt = PublishedAt ?? details.PublishedAt;
        var approximateUploadDate = ApproximateUploadDate ??
                                    (details.PublishedAt is { } pub ? DateOnly.FromDateTime(pub.UtcDateTime) : null);
        var viewCount = details.ViewCount is { } detailViews and >= 0
            ? detailViews
            : ViewCount;
        var broadcastState = details.BroadcastState != VideoBroadcastState.None
            ? details.BroadcastState
            : details.IsLive
                ? VideoBroadcastState.Live
                : BroadcastState;
        var scheduledStartTime = details.ScheduledStartTime ?? ScheduledStartTime;
        var concurrentViewers = details.ConcurrentViewers ?? ConcurrentViewers;
        var isPremiere = details.IsPremiere || IsPremiere;
        var hasLiveChatReplay = details.HasLiveChatReplay || HasLiveChatReplay;

        if (string.Equals(title, Title, StringComparison.Ordinal) &&
            string.Equals(channelName, ChannelName, StringComparison.Ordinal) &&
            string.Equals(channelUrl, ChannelUrl, StringComparison.Ordinal) &&
            channels.Equals(Channels) &&
            duration == Duration &&
            string.Equals(thumbnailUrl, ThumbnailUrl, StringComparison.Ordinal) &&
            publishedAt == PublishedAt &&
            approximateUploadDate == ApproximateUploadDate &&
            viewCount == ViewCount &&
            broadcastState == BroadcastState &&
            scheduledStartTime == ScheduledStartTime &&
            concurrentViewers == ConcurrentViewers &&
            isPremiere == IsPremiere &&
            hasLiveChatReplay == HasLiveChatReplay)
            return this;

        return this with
        {
            Title = title,
            ChannelName = channelName,
            ChannelUrl = channelUrl,
            Channels = channels,
            Duration = duration,
            ThumbnailUrl = thumbnailUrl,
            PublishedAt = publishedAt,
            ApproximateUploadDate = approximateUploadDate,
            ViewCount = viewCount,
            BroadcastState = broadcastState,
            ScheduledStartTime = scheduledStartTime,
            ConcurrentViewers = concurrentViewers,
            IsPremiere = isPremiere,
            HasLiveChatReplay = hasLiveChatReplay
        };
    }

    private static bool HasMissingChannelMetadata(
        EquatableArray<VideoChannel> existing,
        IReadOnlyList<VideoChannel> incoming)
    {
        for (var i = 0; i < existing.Count; i++)
        {
            var current = existing[i];
            var next = incoming[i];
            if ((string.IsNullOrWhiteSpace(current.AvatarUrl) && !string.IsNullOrWhiteSpace(next.AvatarUrl)) ||
                (string.IsNullOrWhiteSpace(current.Handle) && !string.IsNullOrWhiteSpace(next.Handle)) ||
                (current.SubscriberCount is null && next.SubscriberCount is not null))
                return true;
        }

        return false;
    }
}