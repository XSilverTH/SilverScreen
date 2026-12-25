using SilverScreen.Core.Browsing.Channel;
using SilverScreen.Core.Domain;
using SilverScreen.Infrastructure.YouTube;
using YoutubeAPI.Models.Continuations;
using YoutubeAPI.Models.Enums;
using YoutubeAPI.Models.ValueTypes;
using ApiChannelVideoSort = YoutubeAPI.Models.Enums.ChannelVideoSort;
using ApiVideoSummary = YoutubeAPI.Models.Videos.VideoSummary;

namespace SilverScreen.Infrastructure.Browsing.Channel;

public sealed class YoutubeApiChannelLiveService(IYouTubeClientProvider clientProvider) : IChannelLiveService
{
    public async Task<ChannelTabPage<VideoSummary>> GetLivePageAsync(
        string channel, string? continuationToken, CancellationToken cancellationToken)
    {
        var channels = clientProvider.GetClient().Channels;
        var page = continuationToken is null
            ? await channels.GetLiveStreamsPageAsync(
                ChannelReference.Parse(channel), ApiChannelVideoSort.Newest, cancellationToken).ConfigureAwait(false)
            : await channels.GetLiveStreamsPageAsync(ChannelLiveStreamsContinuation.Import(continuationToken),
                cancellationToken).ConfigureAwait(false);

        return new ChannelTabPage<VideoSummary>(page.Items.Select(MapBroadcast).ToArray(), page.Next?.Export());
    }

    internal static VideoSummary MapBroadcast(ApiVideoSummary broadcast)
    {
        var video = YoutubeApiFeedHelpers.MapVideo(broadcast);
        return video with
        {
            ChannelName = video.ChannelName == broadcast.Channel.Id.Value ? string.Empty : video.ChannelName,
            BroadcastState = broadcast.LiveState switch
            {
                LiveBroadcastState.Live => VideoBroadcastState.Live,
                LiveBroadcastState.Upcoming => VideoBroadcastState.Upcoming,
                LiveBroadcastState.Ended => VideoBroadcastState.Replay,
                _ => VideoBroadcastState.None
            },
            ScheduledStartTime = broadcast.ScheduledStartTime
        };
    }
}
