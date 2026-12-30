using System.Collections.Specialized;
using Giral;
using GObject;
using Gtk;
using SilverScreen.Common;
using SilverScreen.Core.Player.Live;
using SilverScreen.Core.Preferences;

namespace SilverScreen.Player.LiveChat;

[View(Composable = true)]
public sealed partial class LiveChatOverlayView(
    PlayerViewModel playerViewModel,
    LiveChatViewModel chatViewModel)
    : View<Box>
{
    private const int MaxRenderedChildren = 140;
    private bool _autoScroll = true;

    public bool IsComposerOpen => OverlayComposeToggle.Active;

    protected override void OnInitialized()
    {
        var vadj = OverlayMessagesScroller.GetVadjustment();
        SignalHandler<Adjustment> onScrollChanged = (_, _) =>
        {
            _autoScroll = vadj.Value + vadj.PageSize >= vadj.Upper - 24;
        };
        vadj.OnValueChanged += onScrollChanged;

        Action<LiveChatItem> onAppended = AppendRow;
        Action onReset = RebuildAllRows;
        NotifyCollectionChangedEventHandler onTickerChanged = (_, _) => RebuildTicker();

        chatViewModel.MessageAppended += onAppended;
        chatViewModel.MessagesReset += onReset;
        chatViewModel.SuperChatTicker.CollectionChanged += onTickerChanged;

        var chatBindings = ViewBindings.For(chatViewModel);
        chatBindings.Observe(static vm => vm.CanSendMessages, _ => SyncComposer());
        chatBindings.Observe(static vm => vm.IsReplay, _ => SyncComposer());
        chatBindings.Observe(static vm => vm.PinnedBanner, SyncPinnedBanner);
        chatBindings.Observe(static vm => vm.ActivePoll, SyncPoll);

        var playerBindings = ViewBindings.For(playerViewModel);
        playerBindings.Observe(static vm => vm.ChatDisplayMode, _ => SyncVisibility());
        playerBindings.Observe(static vm => vm.Live, _ => SyncVisibility());

        SyncVisibility();
        RebuildAllRows();
        RebuildTicker();
        SyncPinnedBanner(chatViewModel.PinnedBanner);
        SyncPoll(chatViewModel.ActivePoll);
        SyncComposer();

        Lifetime.OnRetire(() =>
        {
            vadj.OnValueChanged -= onScrollChanged;
            chatViewModel.MessageAppended -= onAppended;
            chatViewModel.MessagesReset -= onReset;
            chatViewModel.SuperChatTicker.CollectionChanged -= onTickerChanged;
        });
    }

    /// <summary>
    ///     Adjusts top and bottom margins so the full-height overlay stretches cleanly between
    ///     the header bar and controls bar without ever overlapping player chrome.
    /// </summary>
    public void SetChromeInsets(int topMargin, int bottomMargin)
    {
        if (!Lifetime.IsActive) return;
        Root.SetMarginTop(Math.Max(12, topMargin));
        Root.SetMarginBottom(Math.Max(12, bottomMargin));
    }

    private void SyncVisibility()
    {
        var visible = playerViewModel.ChatDisplayMode == LiveChatDisplayMode.Overlay &&
                      playerViewModel.Live.SupportsChat;
        Root.SetHostVisible(visible, syncCanTarget: true);
        if (visible)
            ScrollToBottom();
    }

    private void SyncComposer()
    {
        var canCompose = chatViewModel.CanSendMessages && !chatViewModel.IsReplay;
        OverlayComposerRow.Visible = canCompose;
        if (!canCompose && OverlayComposeToggle.Active)
            OverlayComposeToggle.Active = false;
    }

    private void OnComposeToggleToggled(ToggleButton sender, EventArgs args)
    {
        var open = sender.Active;
        OverlayComposerEntry.Visible = open;
        OverlaySendButton.Visible = open;
        OverlayComposerRow.SetHalign(open ? Align.Fill : Align.End);
        if (open)
            OverlayComposerEntry.GrabFocus();
    }

    private void OnOverlayComposerActivate(Entry sender, EventArgs args) => SubmitMessage();
    private void OnOverlaySendClicked(Button sender, EventArgs args) => SubmitMessage();

    private void SubmitMessage()
    {
        var text = OverlayComposerEntry.GetText();
        if (string.IsNullOrWhiteSpace(text)) return;
        OverlayComposerEntry.SetText(string.Empty);
        _ = chatViewModel.SendMessageAsync(text);
    }

    private void SyncPinnedBanner(LiveChatPinnedBannerItem? banner)
    {
        if (banner is null)
        {
            OverlayPinnedBox.Visible = false;
            return;
        }

        var summary = LiveChatMessageWidgetFactory.FormatPinnedSummary(banner);
        OverlayPinnedBox.Visible = !string.IsNullOrWhiteSpace(summary);
        OverlayPinnedLabel.SetText($"📌 {summary}");
    }

    private void SyncPoll(LiveChatPollItem? poll)
    {
        ClearBox(OverlayPollChoices);
        if (poll is null || poll.IsClosed || poll.Choices.Count == 0)
        {
            OverlayPollBox.Visible = false;
            return;
        }

        OverlayPollBox.Visible = true;
        OverlayPollQuestion.SetText(poll.Question);
        OverlayPollMeta.SetText(poll.MetadataText ?? string.Empty);

        foreach (var choice in poll.Choices)
        {
            var row = Box.New(Orientation.Vertical, 2);
            var line = Box.New(Orientation.Horizontal, 6);
            var label = Label.New(choice.Text);
            label.SetXalign(0);
            label.SetHexpand(true);
            label.SetEllipsize(Pango.EllipsizeMode.End);
            label.AddCssClass("caption");

            var pct = Label.New(choice.VotePercentage ?? string.Empty);
            pct.AddCssClass("caption");
            pct.AddCssClass("numeric");

            line.Append(label);
            line.Append(pct);
            row.Append(line);

            var bar = ProgressBar.New();
            bar.SetFraction(Math.Clamp(choice.VoteRatio ?? 0.0, 0.0, 1.0));
            bar.AddCssClass("live-chat-poll-bar");
            row.Append(bar);
            OverlayPollChoices.Append(row);
        }
    }

    private void RebuildTicker()
    {
        ClearBox(OverlayTickerBox);
        OverlayTickerScroller.Visible = chatViewModel.SuperChatTicker.Count > 0;
        foreach (var item in chatViewModel.SuperChatTicker)
            OverlayTickerBox.Append(LiveChatMessageWidgetFactory.CreateTickerPill(item));
    }

    private void RebuildAllRows()
    {
        ClearBox(OverlayMessagesBox);
        foreach (var item in chatViewModel.Messages)
            OverlayMessagesBox.Append(LiveChatMessageWidgetFactory.CreateRow(item, isOverlay: true, showTimestamp: false));

        if (_autoScroll)
            ScrollToBottom();
    }

    private void AppendRow(LiveChatItem item)
    {
        if (!Lifetime.IsActive) return;
        OverlayMessagesBox.Append(LiveChatMessageWidgetFactory.CreateRow(item, isOverlay: true, showTimestamp: false));

        var count = 0;
        for (var child = OverlayMessagesBox.GetFirstChild(); child is not null; child = child.GetNextSibling())
            count++;
        while (count > MaxRenderedChildren && OverlayMessagesBox.GetFirstChild() is { } first)
        {
            OverlayMessagesBox.Remove(first);
            count--;
        }

        if (_autoScroll)
            ScrollToBottom();
    }

    private void ScrollToBottom()
    {
        GLib.Functions.IdleAdd(0, () =>
        {
            if (!Lifetime.IsActive) return false;
            var vadj = OverlayMessagesScroller.GetVadjustment();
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
