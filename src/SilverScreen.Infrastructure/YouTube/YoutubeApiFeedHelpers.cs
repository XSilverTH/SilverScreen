using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using YoutubeAPI.Exceptions;
using ApiChannelSummary = YoutubeAPI.Models.Channels.ChannelSummary;
using ApiLiveBroadcastState = YoutubeAPI.Models.Enums.LiveBroadcastState;
using ApiPlaybackProgress = YoutubeAPI.Models.Videos.VideoPlaybackProgress;
using ApiVideoSummary = YoutubeAPI.Models.Videos.VideoSummary;

namespace SilverScreen.Infrastructure.YouTube;

/// <summary>Shared helpers for mapping authenticated YoutubeAPI feed items and playback progress.</summary>
internal static class YoutubeApiFeedHelpers
{
    public static bool IsAuthenticationFailure(YouTubeException exception)
    {
        return exception is AuthenticationRequiredException or AuthenticationExpiredException
            or PermissionDeniedException;
    }

    public static YouTubePlaybackProgress? MapPlaybackProgress(ApiPlaybackProgress? progress)
    {
        return progress is null
            ? null
            : new YouTubePlaybackProgress(progress.WatchedFraction, progress.ResumePosition, progress.IsCompleted);
    }

    public static EquatableArray<VideoChannel> MapChannels(IReadOnlyList<ApiChannelSummary>? channels)
    {
        if (channels is null || channels.Count == 0)
            return EquatableArray<VideoChannel>.Empty;

        var mapped = new List<VideoChannel>(channels.Count);
        foreach (var ch in channels)
        {
            var url = ch.Url.ToString();
            if (!VideoChannel.IsNavigableUrl(url))
                continue;

            var avatarUrl = ThumbnailResolutionSelector.SelectAvatarThumbnail(ch.Thumbnails);
            mapped.Add(new VideoChannel(
                ch.Title,
                url,
                ch.Handle,
                string.IsNullOrWhiteSpace(avatarUrl) ? null : avatarUrl,
                ch.SubscriberCount,
                ch.IsVerified));
        }

        return mapped.Count == 0
            ? EquatableArray<VideoChannel>.Empty
            : new EquatableArray<VideoChannel>([.. mapped]);
    }

    public static VideoSummary MapVideo(ApiVideoSummary video, string? fallbackChannelName = null)
    {
        var thumbnail = ThumbnailResolutionSelector.SelectCardThumbnail(video.Thumbnails);
        var channel = video.Channel;
        var channelTitle = channel.Title;
        if (string.IsNullOrWhiteSpace(channelTitle))
            channelTitle = fallbackChannelName ?? string.Empty;
        else if (fallbackChannelName is not null &&
                 string.Equals(channelTitle, channel.Id.Value, StringComparison.Ordinal))
            channelTitle = fallbackChannelName;
        var channels = MapChannels(video.Channels);
        var broadcastState = video.LiveState switch
        {
            ApiLiveBroadcastState.Live => VideoBroadcastState.Live,
            ApiLiveBroadcastState.Upcoming => VideoBroadcastState.Upcoming,
            ApiLiveBroadcastState.Ended => VideoBroadcastState.Replay,
            _ => VideoBroadcastState.None
        };

        return new VideoSummary(
            video.Id.Value,
            video.Title,
            channelTitle,
            video.Duration ?? TimeSpan.Zero,
            thumbnail,
            video.IsShort,
            video.Url.ToString(),
            video.PublishedAt is { } publishedAt ? DateOnly.FromDateTime(publishedAt.UtcDateTime) : null,
            video.PublishedAt,
            channel.Url.ToString(),
            MapPlaybackProgress(video.PlaybackProgress),
            Channels: channels,
            ViewCount: video.Statistics.ViewCount)
        {
            BroadcastState = broadcastState,
            ScheduledStartTime = video.ScheduledStartTime,
            ConcurrentViewers = video.ConcurrentViewers
        };
    }
}