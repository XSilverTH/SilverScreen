namespace SilverScreen.Core.Browsing.Channel;

public interface IChannelFeaturedChannelsService
{
    Task<ChannelTabPage<FeaturedChannel>> GetPageAsync(string channel, string? continuationToken,
        CancellationToken cancellationToken = default);
}

public sealed record FeaturedChannel(string Name, string Url, string? Handle, string? AvatarUrl, long? SubscriberCount);
