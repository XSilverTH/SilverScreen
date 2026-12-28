using Serilog;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Browsing;
using SilverScreen.Core.Browsing.Subscriptions;
using SilverScreen.Infrastructure.YouTube;
using YoutubeAPI.Exceptions;
using YoutubeAPI.Models.Channels;
using YoutubeAPI.Models.Continuations;
using YoutubeAPI.Models.Feeds;
using VideoSummary = SilverScreen.Core.Domain.VideoSummary;

namespace SilverScreen.Infrastructure.Browsing.Subscriptions;

/// <summary>Keeps the current YoutubeAPI subscriptions and subscribed-channel pages for the active session.</summary>
public sealed class YoutubeApiSubscriptionsService(
    ISessionService sessionService,
    IYouTubeClientProvider clientProvider)
    : YoutubeApiAuthenticatedFeedServiceBase<SubscriptionsContinuation>(sessionService, clientProvider),
        IAuthenticatedSubscriptionsService
{
    private const string ChannelsSuccessMessage = "Subscribed channels loaded.";
    private const string ChannelsEmptyMessage = "No subscribed channels were returned.";

    private static readonly ILogger LogInstance = Log.ForContext<YoutubeApiSubscriptionsService>();

    protected override ILogger Logger => LogInstance;
    protected override string FeedLabel => "subscriptions";
    protected override string AuthRequiredMessage => SessionGate.SubscriptionsSignedOutMessage;
    protected override string EmptyFeedMessage => "No subscription videos were returned.";
    protected override string NoContinuationMessage => "No additional subscription videos are available.";
    protected override string InvalidContinuationMessage => "Invalid subscription continuation.";
    protected override string SuccessMessage => "Subscriptions loaded.";
    protected override string LoadErrorMessage => SessionGate.SubscriptionsErrorMessage;

    public Task<AuthenticatedFeedResult> LoadFirstFeedPageAsync(
        int count = VideoFeedConstants.DefaultPageSize,
        CancellationToken cancellationToken = default)
    {
        return LoadFirstPageCoreAsync(count, cancellationToken);
    }

    public Task<AuthenticatedFeedResult> LoadNextFeedPageAsync(
        int count = VideoFeedConstants.DefaultPageSize,
        CancellationToken cancellationToken = default)
    {
        return LoadNextPageCoreAsync(count, cancellationToken);
    }

    public async Task<SubscribedChannelsResult> LoadSubscribedChannelsAsync(
        CancellationToken cancellationToken = default)
    {
        if (!IsSessionActive())
        {
            InvalidateAndClearCachedResults();
            return new SubscribedChannelsResult(
                AuthenticatedFeedStatus.AuthenticationRequired,
                [],
                SessionGate.SubscriptionsSignedOutMessage);
        }

        var generation = GetCurrentGeneration();
        try
        {
            var page = await ClientProvider.GetAuthenticatedClient().Account
                .GetSubscribedChannelsPageAsync(cancellationToken)
                .ConfigureAwait(false);
            var channels = page.Items.Select(MapChannel).ToArray();
            return new SubscribedChannelsResult(
                channels.Length > 0 ? AuthenticatedFeedStatus.Success : AuthenticatedFeedStatus.Empty,
                channels,
                channels.Length > 0 ? ChannelsSuccessMessage : ChannelsEmptyMessage);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (YouTubeException exception) when (YoutubeApiFeedHelpers.IsAuthenticationFailure(exception))
        {
            LogInstance.Warning(exception, "YoutubeAPI rejected authentication while loading subscribed channels");
            TryClearCachedResults(generation);
            return new SubscribedChannelsResult(
                AuthenticatedFeedStatus.AuthenticationRejected,
                [],
                SessionGate.ServiceAuthenticationRejectedMessage);
        }
        catch (Exception exception)
        {
            LogInstance.Warning(exception, "Failed while loading subscribed channels");
            return new SubscribedChannelsResult(
                AuthenticatedFeedStatus.TemporaryBackendFailure,
                [],
                SessionGate.SubscriptionsErrorMessage);
        }
    }

    protected override SubscriptionsContinuation ImportContinuation(string token)
    {
        return SubscriptionsContinuation.Import(token);
    }

    protected override async Task<(IReadOnlyList<VideoSummary> Videos, string? NextToken)> FetchRawPageAsync(
        SubscriptionsContinuation? continuation,
        int pageSize,
        bool isFirstPage,
        HashSet<string> knownVideoIds,
        CancellationToken cancellationToken)
    {
        var page = continuation is null
            ? await ClientProvider.GetAuthenticatedClient().Account
                .GetSubscriptionsFeedPageAsync(cancellationToken)
                .ConfigureAwait(false)
            : await ClientProvider.GetAuthenticatedClient().Account
                .GetSubscriptionsFeedPageAsync(continuation, cancellationToken)
                .ConfigureAwait(false);
        var videos = page.Items
            .OfType<VideoFeedItem>()
            .Where(static item => !item.Video.IsShort)
            .Select(static item => YoutubeApiFeedHelpers.MapVideo(item.Video))
            .ToArray();
        return (videos, page.Next?.Export());
    }

    private static SubscribedChannel MapChannel(ChannelSummary channel)
    {
        var avatarUrl = channel.Thumbnails.Count > 0 ? channel.Thumbnails[0].Url.ToString() : null;
        return new SubscribedChannel(
            channel.Id.Value,
            channel.Title,
            channel.Url.ToString(),
            avatarUrl,
            null,
            channel.SubscriberCount);
    }
}