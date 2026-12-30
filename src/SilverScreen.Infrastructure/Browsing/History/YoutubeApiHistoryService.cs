using Serilog;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Browsing.History;
using SilverScreen.Infrastructure.YouTube;
using YoutubeAPI.Models.Continuations;
using YoutubeAPI.Models.Feeds;
using VideoSummary = SilverScreen.Core.Domain.VideoSummary;

namespace SilverScreen.Infrastructure.Browsing.History;

/// <summary>Keeps the current YoutubeAPI watch-history page sequence for the active session.</summary>
public sealed class YoutubeApiHistoryService(ISessionService sessionService, IYouTubeClientProvider clientProvider)
    : YoutubeApiAuthenticatedFeedServiceBase<HistoryContinuation>(
            sessionService,
            clientProvider,
            new AuthenticatedFeedMessages(
                "watch history",
                SessionGate.HistoryServiceAuthenticationRequiredMessage,
                "No watch history was returned.",
                "No additional watch history is available.",
                "Invalid history continuation.",
                "Watch history loaded.",
                SessionGate.HistoryErrorMessage),
            Log.ForContext<YoutubeApiHistoryService>()),
        IAuthenticatedHistoryService
{
    protected override HistoryContinuation ImportContinuation(string token)
    {
        return HistoryContinuation.Import(token);
    }

    protected override async Task<(IReadOnlyList<VideoSummary> Videos, string? NextToken)> FetchRawPageAsync(
        HistoryContinuation? continuation, int pageSize, bool isFirstPage,
        HashSet<string> knownVideoIds, CancellationToken cancellationToken)
    {
        var page = continuation is null
            ? await ClientProvider.GetAuthenticatedClient().Account.GetHistoryPageAsync(cancellationToken)
                .ConfigureAwait(false)
            : await ClientProvider.GetAuthenticatedClient().Account.GetHistoryPageAsync(continuation, cancellationToken)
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