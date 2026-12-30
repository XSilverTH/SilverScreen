using SilverScreen.Core.Player.Live;
using SilverScreen.Player.LiveChat;
using SilverScreen.Player.Timeline;

namespace SilverScreen.Tests.Player;

public class LiveStreamTests
{
    [Fact]
    public void TimelineState_AllowsSeekingWhenLiveAndDvrEnabled()
    {
        var state = new PlayerTimelineState();
        state.UpdatePlaybackState(
            hasMedia: true,
            position: TimeSpan.FromMinutes(20),
            duration: TimeSpan.FromMinutes(30),
            chapters: [],
            out _,
            isLive: true,
            isPaused: false,
            isSeekable: true,
            isLoading: false,
            isDvrEnabled: true);

        Assert.True(state.IsLive);
        Assert.True(state.IsDvrEnabled);
        Assert.True(state.CanSeek);
        Assert.False(state.IsAtLiveEdge);
        Assert.Equal(TimeSpan.FromMinutes(10), state.BehindLiveOffset);
        Assert.Equal("-10:00", PlayerTimelineState.FormatBehindLive(state.BehindLiveOffset));
    }

    [Fact]
    public void TimelineState_DisablesSeekingWhenLiveWithoutDvr()
    {
        var state = new PlayerTimelineState();
        state.UpdatePlaybackState(
            hasMedia: true,
            position: TimeSpan.FromMinutes(20),
            duration: TimeSpan.FromMinutes(30),
            chapters: [],
            out _,
            isLive: true,
            isPaused: false,
            isSeekable: true,
            isLoading: false,
            isDvrEnabled: false);

        Assert.True(state.IsLive);
        Assert.False(state.IsDvrEnabled);
        Assert.False(state.CanSeek);
        Assert.True(state.IsAtLiveEdge);
    }

    [Fact]
    public void LiveChatViewModel_HandlesMessagesTickerPinsPollsModerationAndSlowMode()
    {
        using var vm = new LiveChatViewModel(null, action => action());
        var author = new LiveChatAuthorInfo("UC1", "Alice", null, [], false, false, false, false);

        var msg1 = new LiveChatMessageItem("m1", null, null, author, "hello", [new LiveChatTextRun("hello")]);
        var superChat = new LiveChatSuperChatItem(
            "sc1", null, null, author, "great stream!", [new LiveChatTextRun("great stream!")],
            "$10.00", 10m, "USD", new LiveChatColorPalette());
        var pin = new LiveChatPinnedBannerItem("p1", null, null, "b1", "Pinned", msg1);
        var poll = new LiveChatPollItem("poll1", null, null, "pid1", "Layout?", "412",
            [new LiveChatPollOption("Docked", 0.64, "64%"), new LiveChatPollOption("Overlay", 0.36, "36%")], false);

        vm.ApplyChatItem(msg1);
        vm.ApplyChatItem(superChat);
        vm.ApplyChatItem(pin);
        vm.ApplyChatItem(poll);
        vm.ApplyChatItem(new LiveChatModeChangeItem("mc1", null, null, "Slow mode is on (5s)", null));

        Assert.Equal(3, vm.Messages.Count);
        Assert.Single(vm.SuperChatTicker);
        Assert.NotNull(vm.PinnedBanner);
        Assert.NotNull(vm.ActivePoll);
        Assert.Equal(5, vm.SlowModeSeconds);

        // Moderation & clearing
        vm.ApplyChatItem(new LiveChatDeletedItem("d1", null, null, "m1"));
        Assert.DoesNotContain(vm.Messages, m => m.Id == "m1");

        vm.ApplyChatItem(new LiveChatBannerClearedItem("bc1", null, null, "b1"));
        Assert.Null(vm.PinnedBanner);

        vm.ApplyChatItem(new LiveChatPollClosedItem("pc1", null, null, "pid1"));
        Assert.Null(vm.ActivePoll);

        vm.ApplyChatItem(new LiveChatAuthorClearedItem("ac1", null, null, "UC1"));
        Assert.DoesNotContain(vm.Messages, m => m.Id == "sc1");
    }
}
