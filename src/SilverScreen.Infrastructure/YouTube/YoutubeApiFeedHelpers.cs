using System.Collections.Generic;
using SilverScreen.Core.Domain;
using YoutubeAPI.Exceptions;
using VideoPlaybackProgress = YoutubeAPI.Models.Videos.VideoPlaybackProgress;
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

    public static VideoSummary MapVideo(
        ApiVideoSummary video,
        VideoPlaybackProgress? playbackProgress)
    {
        var thumbnail = ThumbnailResolutionSelector.SelectCardThumbnail(video.Thumbnails);
        var channel = video.Channel;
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
            YouTubePlaybackProgressMapper.Map(playbackProgress));
    }
}
