using System.Text;
using Gtk;
using Pango;
using SilverScreen.Core.Common;
using SilverScreen.Core.Player.Live;
using Functions = GLib.Functions;
using WrapMode = Pango.WrapMode;

namespace SilverScreen.Player.LiveChat;

internal static class LiveChatMessageWidgetFactory
{
    public static Widget CreateRow(LiveChatItem item, bool isOverlay, bool showTimestamp = false)
    {
        return item switch
        {
            LiveChatMessageItem msg => CreateTextMessageRow(msg, isOverlay, showTimestamp),
            LiveChatSuperChatItem sc => CreateSuperChatRow(sc, isOverlay),
            LiveChatSuperStickerItem ss => CreateSuperStickerRow(ss, isOverlay),
            LiveChatMembershipItem mem => CreateMembershipRow(mem, isOverlay),
            LiveChatGiftMembershipItem gift => CreateGiftMembershipRow(gift, isOverlay),
            LiveChatModeChangeItem mode => CreateNoticeRow(mode.Text, isOverlay),
            LiveChatNoticeItem notice => CreateNoticeRow(notice.Text, isOverlay),
            _ => CreateNoticeRow(string.Empty, isOverlay)
        };
    }

    public static Widget CreateTickerPill(LiveChatItem item)
    {
        var label = item switch
        {
            LiveChatSuperChatItem sc => $"{ShortName(sc.Author.Name)} · {sc.AmountText}",
            LiveChatSuperStickerItem ss => $"{ShortName(ss.Author.Name)} · {ss.AmountText}",
            LiveChatMembershipItem mem => $"★ {ShortName(mem.Author.Name)}",
            _ => string.Empty
        };

        var pill = Label.New(label);
        pill.AddCssClass("live-chat-ticker-pill");
        pill.AddCssClass(item is LiveChatMembershipItem
            ? "live-chat-ticker-member"
            : "live-chat-ticker-superchat");
        return pill;
    }

    public static string FormatPinnedSummary(LiveChatPinnedBannerItem banner)
    {
        var text = banner.Content switch
        {
            LiveChatMessageItem m => $"{m.Author.Name}: {FormatRunsPlain(m.Runs, m.Message)}",
            LiveChatSuperChatItem sc => $"{sc.Author.Name} ({sc.AmountText}): {FormatRunsPlain(sc.Runs, sc.Message)}",
            _ => banner.HeaderText ?? string.Empty
        };
        return text.Replace('\n', ' ').Trim();
    }

    private static Widget CreateTextMessageRow(LiveChatMessageItem msg, bool isOverlay, bool showTimestamp)
    {
        var label = Label.New(null);
        label.SetXalign(0);
        label.SetWrap(true);
        label.SetWrapMode(WrapMode.WordChar);
        label.SetMaxWidthChars(36);
        label.SetSelectable(!isOverlay);
        label.SetMarkup(
            BuildMessageMarkup(msg.Author, msg.Runs, msg.Message, msg.VideoOffset, showTimestamp, isOverlay));
        label.AddCssClass(isOverlay ? "live-chat-overlay-msg" : "live-chat-docked-msg");
        return label;
    }

    private static Widget CreateSuperChatRow(LiveChatSuperChatItem sc, bool isOverlay)
    {
        var card = Box.New(Orientation.Vertical, 2);
        card.AddCssClass("live-chat-superchat");
        if (isOverlay) card.AddCssClass("live-chat-overlay-card");

        var header = Box.New(Orientation.Horizontal, 8);
        header.AddCssClass("live-chat-superchat-header");

        var author = Label.New(sc.Author.Name);
        author.SetXalign(0);
        author.SetHexpand(true);
        author.SetEllipsize(EllipsizeMode.End);
        author.SetMaxWidthChars(22);
        author.AddCssClass("live-chat-card-author");

        var amount = Label.New(sc.AmountText);
        amount.AddCssClass("live-chat-card-amount");
        amount.AddCssClass("numeric");

        header.Append(author);
        header.Append(amount);
        card.Append(header);

        var bodyText = FormatRunsPlain(sc.Runs, sc.Message);
        if (!string.IsNullOrWhiteSpace(bodyText))
        {
            var body = Label.New(bodyText);
            body.SetXalign(0);
            body.SetWrap(true);
            body.SetWrapMode(WrapMode.WordChar);
            body.SetMaxWidthChars(34);
            body.AddCssClass("live-chat-superchat-body");
            card.Append(body);
        }

        return card;
    }

    private static Widget CreateSuperStickerRow(LiveChatSuperStickerItem ss, bool isOverlay)
    {
        var card = Box.New(Orientation.Horizontal, 8);
        card.AddCssClass("live-chat-supersticker");
        if (isOverlay) card.AddCssClass("live-chat-overlay-card");

        var info = Box.New(Orientation.Vertical, 2);
        info.SetHexpand(true);
        var author = Label.New(ss.Author.Name);
        author.SetXalign(0);
        author.AddCssClass("live-chat-card-author");
        var amount = Label.New(ss.AmountText);
        amount.SetXalign(0);
        amount.AddCssClass("live-chat-card-amount");
        amount.AddCssClass("numeric");
        info.Append(author);
        info.Append(amount);
        card.Append(info);

        if (!string.IsNullOrWhiteSpace(ss.StickerLabel))
        {
            var sticker = Label.New(ss.StickerLabel);
            sticker.AddCssClass("caption");
            card.Append(sticker);
        }

        return card;
    }

    private static Widget CreateMembershipRow(LiveChatMembershipItem mem, bool isOverlay)
    {
        var card = Box.New(Orientation.Vertical, 2);
        card.AddCssClass("live-chat-membership");
        if (isOverlay) card.AddCssClass("live-chat-overlay-card");

        var header = Box.New(Orientation.Horizontal, 8);
        header.AddCssClass("live-chat-membership-header");
        var author = Label.New($"★ {mem.Author.Name}");
        author.SetXalign(0);
        author.SetHexpand(true);
        author.SetEllipsize(EllipsizeMode.End);
        author.SetMaxWidthChars(18);
        author.AddCssClass("live-chat-card-author");
        header.Append(author);

        var sub = mem.HeaderText ?? mem.Subtext;
        if (!string.IsNullOrWhiteSpace(sub))
        {
            var subLabel = Label.New(sub);
            subLabel.SetEllipsize(EllipsizeMode.End);
            subLabel.SetMaxWidthChars(16);
            subLabel.AddCssClass("caption");
            header.Append(subLabel);
        }

        card.Append(header);

        var bodyText = FormatRunsPlain(mem.Runs, mem.Message ?? string.Empty);
        if (!string.IsNullOrWhiteSpace(bodyText))
        {
            var body = Label.New(bodyText);
            body.SetXalign(0);
            body.SetWrap(true);
            body.SetWrapMode(WrapMode.WordChar);
            body.SetMaxWidthChars(34);
            body.AddCssClass("live-chat-membership-body");
            card.Append(body);
        }

        return card;
    }

    private static Widget CreateGiftMembershipRow(LiveChatGiftMembershipItem gift, bool isOverlay)
    {
        var card = Box.New(Orientation.Horizontal, 6);
        card.AddCssClass("live-chat-membership");
        if (isOverlay) card.AddCssClass("live-chat-overlay-card");

        var label = Label.New($"★ {gift.Author.Name} · {gift.HeaderText}");
        label.SetXalign(0);
        label.SetWrap(true);
        label.SetWrapMode(WrapMode.WordChar);
        label.SetMaxWidthChars(34);
        label.AddCssClass("live-chat-membership-body");
        card.Append(label);
        return card;
    }

    private static Widget CreateNoticeRow(string text, bool isOverlay)
    {
        var label = Label.New(text);
        label.SetHalign(Align.Center);
        label.SetWrap(true);
        label.AddCssClass("caption");
        label.AddCssClass(isOverlay ? "live-chat-overlay-notice" : "live-chat-notice");
        return label;
    }

    private static string BuildMessageMarkup(
        LiveChatAuthorInfo author,
        IReadOnlyList<LiveChatTextRun> runs,
        string fallbackMessage,
        TimeSpan? videoOffset,
        bool showTimestamp,
        bool isOverlay)
    {
        var sb = new StringBuilder(128);

        if (showTimestamp && videoOffset is { } offset && offset >= TimeSpan.Zero)
        {
            var ts = Escape(TimeFormatting.FormatClockDuration(offset));
            sb.Append("<span alpha=\"55%\" size=\"smaller\">").Append(ts).Append(" </span>");
        }

        var escapedAuthor = Escape(author.Name);
        if (author.IsOwner)
            sb.Append("<span background=\"#f6c344\" foreground=\"#111111\" weight=\"bold\"> ")
                .Append(escapedAuthor).Append(" </span>");
        else if (author.IsModerator)
            sb.Append("<span foreground=\"#62a0ea\" weight=\"bold\">")
                .Append(escapedAuthor)
                .Append("</span> <span foreground=\"#62a0ea\" size=\"x-small\" weight=\"bold\">MOD</span>");
        else if (author.IsMember)
            sb.Append("<span foreground=\"#57e389\" weight=\"bold\">")
                .Append(escapedAuthor).Append("</span>");
        else
            sb.Append("<span alpha=\"").Append(isOverlay ? "82%" : "72%").Append("\" weight=\"semibold\">")
                .Append(escapedAuthor).Append("</span>");

        sb.Append(' ');
        sb.Append(Escape(FormatRunsPlain(runs, fallbackMessage)));
        return sb.ToString();
    }

    internal static string FormatRunsPlain(IReadOnlyList<LiveChatTextRun> runs, string fallback)
    {
        if (runs.Count == 0)
            return fallback;

        var sb = new StringBuilder(fallback.Length + 16);
        foreach (var run in runs)
            if (!string.IsNullOrEmpty(run.Text))
                sb.Append(run.Text);
            else if (run.Emoji is { } emoji)
                sb.Append(!string.IsNullOrEmpty(emoji.Shortcut) ? emoji.Shortcut : emoji.EmojiId);

        return sb.Length > 0 ? sb.ToString() : fallback;
    }

    private static string ShortName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "?";
        var trimmed = name.Trim();
        return trimmed.Length <= 10 ? trimmed : trimmed[..9] + "…";
    }

    private static string Escape(string text)
    {
        return Functions.MarkupEscapeText(text ?? string.Empty, -1);
    }
}