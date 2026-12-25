using SilverScreen.Core.Browsing.Channel;
using SilverScreen.Infrastructure.YouTube;

namespace SilverScreen.Infrastructure.Browsing.Channel;

public sealed class YoutubeApiChannelFeaturedChannelsService(IYouTubeClientProvider clientProvider)
    : IChannelFeaturedChannelsService
{
    public async Task<IReadOnlyList<FeaturedChannel>> GetAsync(string channel, CancellationToken cancellationToken = default)
    {
        var items = await clientProvider.GetClient().Channels.GetFeaturedChannelsAsync(channel, cancellationToken)
            .ConfigureAwait(false);
        var channels = new FeaturedChannel[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var avatar = ThumbnailResolutionSelector.SelectAvatarThumbnail(item.Thumbnails);
            channels[i] = new FeaturedChannel(item.Title, item.Url.AbsoluteUri, item.Handle, avatar, item.SubscriberCountText);
        }

        return channels;
    }
}
