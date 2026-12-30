using System.Collections.Specialized;
using Giral;
using GObject;
using Gtk;
using SilverScreen.Common;
using SilverScreen.Core.Player.Live;
using SilverScreen.Core.Preferences;

namespace SilverScreen.Player.LiveChat;

[View(Composable = true)]
public sealed partial class LiveChatView(
    PlayerViewModel playerViewModel,
    LiveChatViewModel chatViewModel)
    : View<Box>
{
    private const int MaxRenderedChildren = 250;
    private bool _autoScroll = true;
    private uint _cooldownTimerId;
    private int _cooldownRemaining;

    protected override void OnInitialized()
    {
        var vadj = MessagesScroller.GetVadjustment();
        SignalHandler<Adjustment> onScrollChanged = (_, _) => UpdateAutoScrollState();
        vadj.OnValueChanged += onScrollChanged;

        Action<LiveChatItem> onAppended = AppendRow;
        Action onReset = RebuildAllRows;
        NotifyCollectionChangedEventHandler onTickerChanged = (_, _) => RebuildTicker();

        chatViewModel.MessageAppended += onAppended;
        chatViewModel.MessagesReset += onReset;
        chatViewModel.SuperChatTicker.CollectionChanged += onTickerChanged;

        var chatBindings = ViewBindings.For(chatViewModel);
        chatBindings.Observe(static vm => vm.IsLoading, loading => LoadingSpinner.Visible = loading);
        chatBindings.Observe(static vm => vm.CanSendMessages, _ => SyncComposer());
        chatBindings.Observe(static vm => vm.IsReplay, _ => SyncComposer());
        chatBindings.Observe(static vm => vm.IsSending, _ => SyncComposer());
        chatBindings.Observe(static vm => vm.PinnedBanner, SyncPinnedBanner);
        chatBindings.Observe(static vm => vm.ActivePoll, SyncPoll);

        var playerBindings = ViewBindings.For(playerViewModel);
        playerBindings.Observe(static vm => vm.ChatDisplayMode, _ => SyncHostVisibility());
        playerBindings.Observe(static vm => vm.Live, _ => SyncHostVisibility());

        SyncHostVisibility();
        RebuildAllRows();
        RebuildTicker();
        SyncPinnedBanner(chatViewModel.PinnedBanner);
        SyncPoll(chatViewModel.ActivePoll);
        SyncComposer();

        Lifetime.OnRetire(() =>
        {
            StopCooldownTimer();
            vadj.OnValueChanged -= onScrollChanged;
            chatViewModel.MessageAppended -= onAppended;
            chatViewModel.MessagesReset -= onReset;
            chatViewModel.SuperChatTicker.CollectionChanged -= onTickerChanged;
        });
    }

    private void SyncHostVisibility()
    {
        var visible = playerViewModel.ChatDisplayMode == LiveChatDisplayMode.Docked &&
                      playerViewModel.Live.SupportsChat;
        Root.SetHostVisible(visible);
        if (visible)
            ScrollToBottom();
    }

    private void OnScrollBottomClicked(Button sender, EventArgs args)
    {
        _autoScroll = true;
        ScrollBottomButton.Visible = false;
        ScrollToBottom();
    }

    private void OnComposerActivate(Entry sender, EventArgs args) => SubmitComposer();
    private void OnSendClicked(Button sender, EventArgs args) => SubmitComposer();

    private void SubmitComposer()
    {
        if (_cooldownRemaining > 0) return;
        var text = ComposerEntry.GetText();
        if (string.IsNullOrWhiteSpace(text)) return;

        ComposerEntry.SetText(string.Empty);
        _ = SendAndStartCooldownAsync(text);
    }

    private async Task SendAndStartCooldownAsync(string text)
    {
        var ok = await chatViewModel.SendMessageAsync(text);
        if (ok && chatViewModel.SlowModeSeconds > 0 && Lifetime.IsActive)
            StartCooldown(chatViewModel.SlowModeSeconds);
    }

    private void StartCooldown(int seconds)
    {
        StopCooldownTimer();
        _cooldownRemaining = seconds;
        SyncComposer();
        _cooldownTimerId = GLib.Functions.TimeoutAddSeconds(0, 1, () =>
        {
            if (!Lifetime.IsActive)
            {
                _cooldownTimerId = 0;
                return false;
            }

            _cooldownRemaining--;
            SyncComposer();
            if (_cooldownRemaining <= 0)
            {
                _cooldownTimerId = 0;
                return false;
            }

            return true;
        });
    }

    private void StopCooldownTimer()
    {
        if (_cooldownTimerId == 0) return;
        GLib.Functions.SourceRemove(_cooldownTimerId);
        _cooldownTimerId = 0;
        _cooldownRemaining = 0;
    }

    private void SyncComposer()
    {
        ComposerBox.Visible = chatViewModel.CanSendMessages && !chatViewModel.IsReplay;
        var canSend = !chatViewModel.IsSending && _cooldownRemaining <= 0;
        SendButton.Sensitive = canSend;
        SendButton.Label = _cooldownRemaining > 0 ? $"{_cooldownRemaining}s" : "↑";
    }

    private void SyncPinnedBanner(LiveChatPinnedBannerItem? banner)
    {
        if (banner is null)
        {
            PinnedBannerBox.Visible = false;
            return;
        }

        var summary = LiveChatMessageWidgetFactory.FormatPinnedSummary(banner);
        PinnedBannerBox.Visible = !string.IsNullOrWhiteSpace(summary);
        PinnedBannerLabel.SetText($"📌 {summary}");
    }

    private void SyncPoll(LiveChatPollItem? poll)
    {
        ClearBox(PollChoicesBox);
        if (poll is null || poll.IsClosed || poll.Choices.Count == 0)
        {
            PollCardBox.Visible = false;
            return;
        }

        PollCardBox.Visible = true;
        PollQuestionLabel.SetText(poll.Question);
        PollMetaLabel.SetText(poll.MetadataText ?? string.Empty);

        foreach (var choice in poll.Choices)
        {
            var row = Box.New(Orientation.Vertical, 2);
            var line = Box.New(Orientation.Horizontal, 8);
            var label = Label.New(choice.Text);
            label.SetXalign(0);
            label.SetHexpand(true);
            label.SetEllipsize(Pango.EllipsizeMode.End);
            label.AddCssClass("caption");

            var pct = Label.New(choice.VotePercentage ?? string.Empty);
            pct.AddCssClass("caption");
            pct.AddCssClass("numeric");
            pct.AddCssClass("dimmed");

            line.Append(label);
            line.Append(pct);
            row.Append(line);

            var bar = ProgressBar.New();
            bar.SetFraction(Math.Clamp(choice.VoteRatio ?? 0.0, 0.0, 1.0));
            bar.AddCssClass("live-chat-poll-bar");
            row.Append(bar);

            PollChoicesBox.Append(row);
        }
    }

    private void RebuildTicker()
    {
        ClearBox(TickerBox);
        TickerScroller.Visible = chatViewModel.SuperChatTicker.Count > 0;
        foreach (var item in chatViewModel.SuperChatTicker)
            TickerBox.Append(LiveChatMessageWidgetFactory.CreateTickerPill(item));
    }

    private void RebuildAllRows()
    {
        ClearBox(MessagesBox);
        foreach (var item in chatViewModel.Messages)
            MessagesBox.Append(LiveChatMessageWidgetFactory.CreateRow(item, isOverlay: false, showTimestamp: chatViewModel.IsReplay));

        if (_autoScroll)
            ScrollToBottom();
    }

    private void AppendRow(LiveChatItem item)
    {
        if (!Lifetime.IsActive) return;
        MessagesBox.Append(LiveChatMessageWidgetFactory.CreateRow(item, isOverlay: false, showTimestamp: chatViewModel.IsReplay));

        var count = 0;
        for (var child = MessagesBox.GetFirstChild(); child is not null; child = child.GetNextSibling())
            count++;
        while (count > MaxRenderedChildren && MessagesBox.GetFirstChild() is { } first)
        {
            MessagesBox.Remove(first);
            count--;
        }

        if (_autoScroll)
            ScrollToBottom();
        else
            ScrollBottomButton.Visible = true;
    }

    private void UpdateAutoScrollState()
    {
        var vadj = MessagesScroller.GetVadjustment();
        var atBottom = vadj.Value + vadj.PageSize >= vadj.Upper - 24;
        _autoScroll = atBottom;
        ScrollBottomButton.Visible = !atBottom;
    }

    private void ScrollToBottom()
    {
        GLib.Functions.IdleAdd(0, () =>
        {
            if (!Lifetime.IsActive) return false;
            var vadj = MessagesScroller.GetVadjustment();
            vadj.SetValue(Math.Max(0, vadj.Upper - vadj.PageSize));
            return false;
        });
    }

    private static void ClearBox(Box box)
    {
        while (box.GetFirstChild() is { } child)
            box.Remove(child);
    }
}
