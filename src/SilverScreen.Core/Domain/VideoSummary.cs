namespace SilverScreen.Core.Domain;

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
    string? LocalFilePath = null)
{
    public const string PlaceholderChannelName = "YouTube";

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

    public bool HasPlaceholderTitle =>
        string.IsNullOrWhiteSpace(Title) ||
        string.Equals(Title, FormatPlaceholderTitle(Id), StringComparison.Ordinal);

    public bool HasPlaceholderChannel =>
        string.IsNullOrWhiteSpace(ChannelName) ||
        (string.Equals(ChannelName, PlaceholderChannelName, StringComparison.Ordinal) &&
         string.IsNullOrWhiteSpace(ChannelUrl));

    public VideoSummary WithDetails(YouTubeVideoDetails details)
    {
        ArgumentNullException.ThrowIfNull(details);

        var title = HasPlaceholderTitle && !string.IsNullOrWhiteSpace(details.Title)
            ? details.Title
            : Title;
        var channelName = HasPlaceholderChannel && !string.IsNullOrWhiteSpace(details.ChannelName)
            ? details.ChannelName
            : ChannelName;
        var channelUrl = string.IsNullOrWhiteSpace(ChannelUrl) && !string.IsNullOrWhiteSpace(details.ChannelUrl)
            ? details.ChannelUrl
            : ChannelUrl;
        var duration = Duration <= TimeSpan.Zero && !details.IsLive && details.Duration is { } d && d > TimeSpan.Zero
            ? d
            : Duration;
        var thumbnailUrl = string.IsNullOrWhiteSpace(ThumbnailUrl) && !string.IsNullOrWhiteSpace(details.ThumbnailUrl)
            ? details.ThumbnailUrl
            : ThumbnailUrl;
        var publishedAt = PublishedAt ?? details.PublishedAt;
        var approximateUploadDate = ApproximateUploadDate ??
                                    (details.PublishedAt is { } pub ? DateOnly.FromDateTime(pub.UtcDateTime) : null);

        if (string.Equals(title, Title, StringComparison.Ordinal) &&
            string.Equals(channelName, ChannelName, StringComparison.Ordinal) &&
            string.Equals(channelUrl, ChannelUrl, StringComparison.Ordinal) &&
            duration == Duration &&
            string.Equals(thumbnailUrl, ThumbnailUrl, StringComparison.Ordinal) &&
            publishedAt == PublishedAt &&
            approximateUploadDate == ApproximateUploadDate)
            return this;

        return this with
        {
            Title = title,
            ChannelName = channelName,
            ChannelUrl = channelUrl,
            Duration = duration,
            ThumbnailUrl = thumbnailUrl,
            PublishedAt = publishedAt,
            ApproximateUploadDate = approximateUploadDate
        };
    }
}