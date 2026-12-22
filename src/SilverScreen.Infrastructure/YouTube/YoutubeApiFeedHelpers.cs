using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using YoutubeAPI.Exceptions;
using ApiChannelSummary = YoutubeAPI.Models.Channels.ChannelSummary;
using ApiVideoSummary = YoutubeAPI.Models.Videos.VideoSummary;

namespace SilverScreen.Infrastructure.YouTube;

/// <summary>Shared helpers for mapping authenticated YoutubeAPI feed items.</summary>
internal static class YoutubeApiFeedHelpers
{
    /// <summary>Clears a cached video list only when the request that failed is still current.</summary>
    /// <remarks>The caller must hold the lock protecting the list and request generation.</remarks>
    public static bool TryClearCachedVideos(
        long generation,
        long currentGeneration,
        List<VideoSummary> loadedVideos)
    {
        if (generation != currentGeneration)
            return false;

        loadedVideos.Clear();
        return true;
    }

    public static bool IsAuthenticationFailure(YouTubeException exception)
    {
        return exception is AuthenticationRequiredException or AuthenticationExpiredException
            or PermissionDeniedException;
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
            : new EquatableArray<VideoChannel>(mapped.ToArray());
    }

    public static VideoSummary MapVideo(ApiVideoSummary video)
    {
        var thumbnail = ThumbnailResolutionSelector.SelectCardThumbnail(video.Thumbnails);
        var channel = video.Channel;
        var channels = MapChannels(video.Channels);
        return new VideoSummary(
            video.Id.Value,
            video.Title,
            channel.Title,
            video.Duration ?? TimeSpan.Zero,
            thumbnail,
            video.IsShort,
            video.Url.ToString(),
            video.PublishedAt is { } publishedAt ? DateOnly.FromDateTime(publishedAt.UtcDateTime) : null,
            video.PublishedAt,
            channel.Url.ToString(),
            YouTubePlaybackProgressMapper.Map(video.PlaybackProgress),
            Channels: channels,
            ViewCount: video.Statistics.ViewCount);
    }
}