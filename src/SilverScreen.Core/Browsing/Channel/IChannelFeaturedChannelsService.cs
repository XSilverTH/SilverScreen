namespace SilverScreen.Core.Browsing.Channel;

public interface IChannelFeaturedChannelsService
{
    Task<IReadOnlyList<FeaturedChannel>> GetAsync(string channel, CancellationToken cancellationToken = default);
}

public sealed record FeaturedChannel(string Name, string Url, string? Handle, string? AvatarUrl, string? SubscriberCountText);
