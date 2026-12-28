using SilverScreen.Browsing.Components;
using SilverScreen.Core.Browsing.Channel;
using SilverScreen.Core.Domain;

namespace SilverScreen.Browsing.Channel;

internal sealed class ChannelLiveFeed(IChannelLiveService service) : PagedFeedEngine(
    statusMapper: static (_, _, state) => state.IsSuccess ? EmptyStatus : ErrorStatus,
    paginationLoadingMessage: "Loading more streams…")
{
    private static readonly VideoListStatus EmptyStatus = new(
        "No live streams", "This channel has no live streams to show.", "video-display-symbolic");

    private static readonly VideoListStatus ErrorStatus = new(
        "Could not load live streams", "Check your connection and try again.", "network-error-symbolic", true);

    private string _channelName = string.Empty;

    public void SetChannel(string channel, string name)
    {
        Reset();
        UpdateChannelName(name);
        Configure((token, _, ct) => FetchPageAsync(channel, token, ct));
    }

    public void UpdateChannelName(string name)
    {
        Volatile.Write(ref _channelName, name);
    }

    private async Task<FeedPageResult> FetchPageAsync(string channel, string? token, CancellationToken ct)
    {
        HashSet<string>? emptyPageTokens = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var page = await service.GetLivePageAsync(channel, token, ct).ConfigureAwait(false);
            if (page.Items.Count > 0)
                return new FeedPageResult(WithChannelName(page.Items, Volatile.Read(ref _channelName)),
                    page.ContinuationToken);

            if (page.ContinuationToken is not { } next)
                return FeedPageResult.Empty;
            if (next == token || !(emptyPageTokens ??= new HashSet<string>(StringComparer.Ordinal)).Add(next))
                return FeedPageResult.Failed("Could not load live streams. Try again.");

            token = next;
        }
    }

    private static IReadOnlyList<VideoSummary> WithChannelName(IReadOnlyList<VideoSummary> videos, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return videos;

        VideoSummary[]? updated = null;
        for (var i = 0; i < videos.Count; i++)
        {
            var video = videos[i];
            if (!string.IsNullOrWhiteSpace(video.ChannelName))
                continue;

            updated ??= videos.ToArray();
            updated[i] = video with { ChannelName = name };
        }

        return updated ?? videos;
    }
}