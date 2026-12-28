using SilverScreen.Core.Browsing.Channel;
using SilverScreen.Infrastructure.YouTube;
using YoutubeAPI.Models.Continuations;

namespace SilverScreen.Infrastructure.Browsing.Channel;

public sealed class YoutubeApiChannelFeaturedChannelsService(IYouTubeClientProvider clientProvider)
    : IChannelFeaturedChannelsService
{
    public async Task<ChannelTabPage<FeaturedChannel>> GetPageAsync(string channel, string? continuationToken,
        CancellationToken cancellationToken = default)
    {
        var client = clientProvider.GetClient().Channels;
        var page = continuationToken is null
            ? await client.GetFeaturedChannelsPageAsync(channel, cancellationToken).ConfigureAwait(false)
            : await client.GetFeaturedChannelsPageAsync(FeaturedChannelsContinuation.Import(continuationToken),
                cancellationToken).ConfigureAwait(false);

        var items = page.Items;
        var channels = new FeaturedChannel[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var avatar = ThumbnailResolutionSelector.SelectAvatarThumbnail(item.Thumbnails);
            channels[i] = new FeaturedChannel(item.Title, item.Url.AbsoluteUri, item.Handle, avatar,
                item.SubscriberCount);
        }

        return new ChannelTabPage<FeaturedChannel>(channels, page.Next?.Export());
    }
}