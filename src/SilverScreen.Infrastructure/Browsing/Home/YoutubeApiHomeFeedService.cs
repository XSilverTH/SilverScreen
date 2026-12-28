using Serilog;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Browsing;
using SilverScreen.Core.Browsing.Home;
using SilverScreen.Infrastructure.YouTube;
using YoutubeAPI.Models.Continuations;
using YoutubeAPI.Models.Feeds;
using VideoSummary = SilverScreen.Core.Domain.VideoSummary;

namespace SilverScreen.Infrastructure.Browsing.Home;

/// <summary>Keeps the current YoutubeAPI home-feed page sequence for the active session.</summary>
public sealed class YoutubeApiHomeFeedService(ISessionService sessionService, IYouTubeClientProvider clientProvider)
    : YoutubeApiAuthenticatedFeedServiceBase<HomeContinuation>(sessionService, clientProvider),
        IAuthenticatedHomeFeedService
{
    private static readonly ILogger LogInstance = Log.ForContext<YoutubeApiHomeFeedService>();

    protected override ILogger Logger => LogInstance;
    protected override string FeedLabel => "home recommendations";
    protected override string AuthRequiredMessage => SessionGate.HomeServiceAuthenticationRequiredMessage;
    protected override string EmptyFeedMessage => "No usable recommendations were returned.";
    protected override string NoContinuationMessage => "No additional recommendations are available.";
    protected override string InvalidContinuationMessage => "Invalid recommendation continuation.";
    protected override string SuccessMessage => "Recommendations loaded.";
    protected override string LoadErrorMessage => SessionGate.HomeLoadErrorMessage;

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

    protected override HomeContinuation ImportContinuation(string token)
    {
        return HomeContinuation.Import(token);
    }

    protected override async Task<(IReadOnlyList<VideoSummary> Videos, string? NextToken)> FetchRawPageAsync(
        HomeContinuation? continuation,
        int pageSize,
        bool isFirstPage,
        HashSet<string> knownVideoIds,
        CancellationToken cancellationToken)
    {
        var videos = new List<VideoSummary>();
        var currentContinuation = continuation;
        string? nextToken;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            var currentToken = currentContinuation?.Export();
            var page = currentContinuation is null
                ? await ClientProvider.GetAuthenticatedClient().Account.GetHomeFeedPageAsync(cancellationToken)
                    .ConfigureAwait(false)
                : await ClientProvider.GetAuthenticatedClient().Account
                    .GetHomeFeedPageAsync(currentContinuation, cancellationToken)
                    .ConfigureAwait(false);

            videos.AddRange(page.Items.OfType<VideoFeedItem>().Where(static item => !item.Video.IsShort)
                .Select(static item => YoutubeApiFeedHelpers.MapVideo(item.Video))
                .Where(video => knownVideoIds.Add(video.Id)));

            nextToken = page.Next?.Export();
            // Return the first batch promptly after a single round-trip while VideoListView streams the rest;
            // on continuation pages, only loop if Shorts/duplicate filtering produced zero new videos.
            var targetCount = isFirstPage ? Math.Min(pageSize, 12) : 1;
            if (videos.Count >= targetCount || string.IsNullOrWhiteSpace(nextToken))
            {
                if (string.IsNullOrWhiteSpace(nextToken))
                    nextToken = null;
                break;
            }

            if (string.Equals(nextToken, currentToken, StringComparison.Ordinal))
            {
                nextToken = null;
                break;
            }

            currentContinuation = page.Next;
        } while (true);

        return (videos, nextToken);
    }
}