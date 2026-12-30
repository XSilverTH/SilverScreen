using SilverScreen.Core.Domain;

namespace SilverScreen.Core.Browsing.Channel;

public enum ChannelVideoSort
{
    Newest,
    Oldest,
    Popular
}

public sealed record ChannelPage(
    string Url,
    string Name,
    string? Description,
    string? AvatarUrl,
    long? SubscriberCount,
    IReadOnlyList<VideoSummary> Videos,
    ChannelVideoSort Sort,
    string? StatusMessage = null,
    bool IsSuccess = true,
    string? NextContinuationToken = null,
    string? ChannelId = null,
    bool? IsSubscribed = null,
    string? BannerUrl = null,
    string? Handle = null)
{
    public static ChannelPage Failed(string url, string name, ChannelVideoSort sort, string message)
    {
        return new ChannelPage(url, name, null, null, null, [], sort, message, false);
    }
}

public sealed record ChannelSubscriptionResult(
    bool IsSuccess,
    bool IsSubscribed,
    string? Message = null,
    string? ChannelId = null);

public sealed record ChannelTabPage<T>(IReadOnlyList<T> Items, string? ContinuationToken = null);

public sealed record ChannelPlaylist(string Id, string Title, int? ItemCount, string? ThumbnailUrl);

public sealed record ChannelPlaylistItem(string Title, VideoSummary? Video, string? UnavailableReason);

public sealed record FeaturedChannel(string Name, string Url, string? Handle, string? AvatarUrl, long? SubscriberCount);

public interface IChannelService
{
    Task<ChannelPage> GetChannelAsync(string channelUrl, string fallbackName, ChannelVideoSort sort,
        string? continuationToken, int count, CancellationToken cancellationToken);

    Task<ChannelSubscriptionResult> SubscribeAsync(string channelIdOrUrl,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(new ChannelSubscriptionResult(false, false, "Subscribing is not supported."));
    }

    Task<ChannelSubscriptionResult> UnsubscribeAsync(string channelIdOrUrl,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(new ChannelSubscriptionResult(false, true, "Unsubscribing is not supported."));
    }

    Task<ChannelTabPage<VideoSummary>> GetLivePageAsync(
        string channel, string? continuationToken, CancellationToken cancellationToken)
    {
        return Task.FromResult(new ChannelTabPage<VideoSummary>([]));
    }

    Task<ChannelTabPage<ChannelPlaylist>> GetPlaylistsPageAsync(
        string channel, string? continuationToken, CancellationToken cancellationToken)
    {
        return Task.FromResult(new ChannelTabPage<ChannelPlaylist>([]));
    }

    /// <returns>The playlist page, or <see langword="null" /> if the playlist itself is unavailable.</returns>
    Task<ChannelTabPage<ChannelPlaylistItem>?> GetPlaylistItemsPageAsync(
        string playlistId, string? continuationToken, CancellationToken cancellationToken)
    {
        return Task.FromResult<ChannelTabPage<ChannelPlaylistItem>?>(null);
    }

    Task<ChannelTabPage<FeaturedChannel>> GetFeaturedChannelsPageAsync(
        string channel, string? continuationToken, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(new ChannelTabPage<FeaturedChannel>([]));
    }
}