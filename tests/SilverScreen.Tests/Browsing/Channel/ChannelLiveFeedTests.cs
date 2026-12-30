using SilverScreen.Browsing.Channel;
using SilverScreen.Core.Browsing.Channel;
using SilverScreen.Core.Domain;

namespace SilverScreen.Tests.Browsing.Channel;

public sealed class ChannelLiveFeedTests
{
    [Fact]
    public async Task RefreshAsync_ContinuesPastAnEmptyPageBeforeShowingEmptyState()
    {
        var upcoming = Broadcast("upcoming", VideoBroadcastState.Upcoming);
        using var feed = new ChannelLiveFeed(new LiveService(token => token switch
        {
            null => new ChannelTabPage<VideoSummary>([], "page-2"),
            "page-2" => new ChannelTabPage<VideoSummary>([upcoming]),
            _ => throw new InvalidOperationException()
        }));
        feed.SetChannel("@creator", "Creator");

        await feed.RefreshAsync();

        Assert.Equal(upcoming, Assert.Single(feed.State.Videos));
        Assert.False(feed.HasMore);
    }

    [Fact]
    public async Task RestoredFeed_CanRetryItsNextPageWithoutLosingBroadcasts()
    {
        var live = Broadcast("live", VideoBroadcastState.Live);
        var replay = Broadcast("replay", VideoBroadcastState.Replay);
        var failOnce = true;
        var service = new LiveService(token => token switch
        {
            null => new ChannelTabPage<VideoSummary>([live], "next-page"),
            "next-page" when failOnce => throw new IOException("Connection lost"),
            "next-page" => new ChannelTabPage<VideoSummary>([live, replay]),
            _ => throw new InvalidOperationException()
        });
        using var original = new ChannelLiveFeed(service);
        original.SetChannel("@creator", "Creator");
        await original.RefreshAsync();
        using var restored = new ChannelLiveFeed(service);
        restored.SetChannel("@creator", "Creator");
        restored.RestoreSnapshot(original.CaptureSnapshot());

        await restored.LoadMoreAsync();

        Assert.Equal(live, Assert.Single(restored.State.Videos));
        Assert.NotNull(restored.State.PaginationError);
        Assert.True(restored.HasMore);

        failOnce = false;
        await restored.LoadMoreAsync();

        Assert.Equal(new[] { live, replay }, restored.State.Videos);
        Assert.Null(restored.State.PaginationError);
        Assert.False(restored.HasMore);
    }

    private static VideoSummary Broadcast(string id, VideoBroadcastState state)
    {
        return new VideoSummary(id, id, "Creator", TimeSpan.Zero, string.Empty, false) { BroadcastState = state };
    }

    private sealed class LiveService(Func<string?, ChannelTabPage<VideoSummary>> getPage) : IChannelService
    {
        public Task<ChannelPage> GetChannelAsync(string channelUrl, string fallbackName, ChannelVideoSort sort,
            string? continuationToken, int count, CancellationToken cancellationToken)
        {
            throw new NotSupportedException();
        }

        public Task<ChannelTabPage<VideoSummary>> GetLivePageAsync(
            string channel, string? continuationToken, CancellationToken cancellationToken)
        {
            return Task.FromResult(getPage(continuationToken));
        }
    }
}