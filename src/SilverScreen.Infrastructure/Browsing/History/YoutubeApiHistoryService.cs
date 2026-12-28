using Serilog;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Browsing;
using SilverScreen.Core.Browsing.History;
using SilverScreen.Infrastructure.YouTube;
using YoutubeAPI.Models.Continuations;
using YoutubeAPI.Models.Feeds;
using VideoSummary = SilverScreen.Core.Domain.VideoSummary;

namespace SilverScreen.Infrastructure.Browsing.History;

/// <summary>Keeps the current YoutubeAPI watch-history page sequence for the active session.</summary>
public sealed class YoutubeApiHistoryService(ISessionService sessionService, IYouTubeClientProvider clientProvider)
    : YoutubeApiAuthenticatedFeedServiceBase<HistoryContinuation>(sessionService, clientProvider),
        IAuthenticatedHistoryService
{
    private static readonly ILogger LogInstance = Log.ForContext<YoutubeApiHistoryService>();

    protected override ILogger Logger => LogInstance;
    protected override string FeedLabel => "watch history";
    protected override string AuthRequiredMessage => SessionGate.HistoryServiceAuthenticationRequiredMessage;
    protected override string EmptyFeedMessage => "No watch history was returned.";
    protected override string NoContinuationMessage => "No additional watch history is available.";
    protected override string InvalidContinuationMessage => "Invalid history continuation.";
    protected override string SuccessMessage => "Watch history loaded.";
    protected override string LoadErrorMessage => SessionGate.HistoryErrorMessage;

    public Task<AuthenticatedFeedResult> LoadFirstPageAsync(
        int count = VideoFeedConstants.DefaultPageSize,
        CancellationToken cancellationToken = default)
    {
        return LoadFirstPageCoreAsync(count, cancellationToken);
    }

    public Task<AuthenticatedFeedResult> LoadNextPageAsync(
        int count = VideoFeedConstants.DefaultPageSize,
        CancellationToken cancellationToken = default)
    {
        return LoadNextPageCoreAsync(count, cancellationToken);
    }

    protected override HistoryContinuation ImportContinuation(string token)
    {
        return HistoryContinuation.Import(token);
    }

    protected override async Task<(IReadOnlyList<VideoSummary> Videos, string? NextToken)> FetchRawPageAsync(
        HistoryContinuation? continuation,
        int pageSize,
        bool isFirstPage,
        HashSet<string> knownVideoIds,
        CancellationToken cancellationToken)
    {
        var page = continuation is null
            ? await ClientProvider.GetAuthenticatedClient().Account.GetHistoryPageAsync(cancellationToken)
                .ConfigureAwait(false)
            : await ClientProvider.GetAuthenticatedClient().Account
                .GetHistoryPageAsync(continuation, cancellationToken)
                .ConfigureAwait(false);
        var videos = page.Items
            .Select(static entry => entry.Item)
            .OfType<VideoFeedItem>()
            .Where(static item => !item.Video.IsShort)
            .Select(static item => YoutubeApiFeedHelpers.MapVideo(item.Video))
            .ToArray();
        return (videos, page.Next?.Export());
    }
}