namespace SilverScreen.Core.Browsing.Subscriptions;

public sealed record SubscribedChannel(
    string Id,
    string Title,
    string Url,
    string? AvatarUrl,
    string? Description = null,
    long? SubscriberCount = null);

public sealed record SubscribedChannelsResult(
    AuthenticatedFeedStatus Status,
    IReadOnlyList<SubscribedChannel> Channels,
    string StatusMessage);

/// <summary>Loads the signed-in account's subscribed channels and subscription feed from YouTube.</summary>
public interface IAuthenticatedSubscriptionsService
{
    Task<SubscribedChannelsResult> LoadSubscribedChannelsAsync(
        CancellationToken cancellationToken = default);

    // ReSharper disable UnusedParameter.Global
    Task<AuthenticatedFeedResult> LoadFirstFeedPageAsync(
        int count = VideoFeedConstants.DefaultPageSize,
        CancellationToken cancellationToken = default);

    Task<AuthenticatedFeedResult> LoadNextFeedPageAsync(
        int count = VideoFeedConstants.DefaultPageSize,
        CancellationToken cancellationToken = default);
    // ReSharper restore UnusedParameter.Global
}
