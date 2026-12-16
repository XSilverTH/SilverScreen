using Adw;
using Gtk;
using Pango;
using SilverScreen.Core.Common;
using Object = GObject.Object;
using WrapMode = Gtk.WrapMode;

namespace SilverScreen.Player.RichText;

/// <summary>
///     Populates a read-only <see cref="Gtk.TextView" /> with YouTube rich text:
///     clickable inline links, timestamps, hashtags, and @mentions via
///     <see cref="TextTag" />s, plus native Libadwaita pill chips with brand
///     icons for recognized social/platform links via <see cref="TextChildAnchor" />.
/// </summary>
internal sealed class RichTextViewController
{
    private readonly TextBuffer _buffer;
    private readonly TextTag _chipTag;
    private readonly Func<string, bool> _linkActivated;
    private readonly List<(int StartOffset, int EndOffset, string Href)> _linkSpans = [];
    private readonly TextTag _linkTag;
    private readonly TextView _textView;
    private string? _lastCursorName;

    public RichTextViewController(TextView textView, Func<string, bool> linkActivated)
    {
        _textView = textView ?? throw new ArgumentNullException(nameof(textView));
        _linkActivated = linkActivated ?? throw new ArgumentNullException(nameof(linkActivated));

        _textView.Editable = false;
        _textView.CursorVisible = false;
        _textView.WrapMode = WrapMode.WordChar;
        _textView.AcceptsTab = false;
        _textView.AddCssClass("rich-description-view");

        _buffer = _textView.Buffer ?? throw new InvalidOperationException("TextView has no TextBuffer.");

        _linkTag = TextTag.New("rich-link");
        _linkTag.Underline = Underline.Single;
        UpdateLinkTagColor();
        _buffer.TagTable?.Add(_linkTag);

        _chipTag = TextTag.New("social-chip");
        _chipTag.Rise = ComputeChipRise();
        _buffer.TagTable?.Add(_chipTag);

        var styleManager = StyleManager.GetDefault();
        styleManager.OnNotify += OnStyleManagerNotify;

        var click = GestureClick.New();
        click.SetButton(1);
        click.OnReleased += OnReleased;
        _textView.AddController(click);

        var motion = EventControllerMotion.New();
        motion.OnMotion += OnMotion;
        motion.OnLeave += OnLeave;
        _textView.AddController(motion);

        _textView.OnDestroy += (_, _) => styleManager.OnNotify -= OnStyleManagerNotify;
    }

    public void SetText(string? text)
    {
        _linkSpans.Clear();
        _buffer.SetText(string.Empty, 0);

        if (string.IsNullOrEmpty(text))
            return;

        _chipTag.Rise = ComputeChipRise();
        var segments = YouTubeRichText.Parse(text);
        _buffer.GetEndIter(out var iter);

        foreach (var segment in segments)
        {
            if (segment.Link is null)
            {
                _buffer.Insert(iter, segment.Text, -1);
                continue;
            }

            var href = ResolveHref(segment.Link);
            if (segment.Link.Kind == YouTubeRichTextKind.Url &&
                YouTubeSocialLinkParser.TryParse(href, out var chip))
            {
                var chipStart = iter.GetOffset();
                var anchor = _buffer.CreateChildAnchor(iter);
                var button = CreateSocialChipButton(chip);
                _textView.AddChildAtAnchor(button, anchor);
                _buffer.GetIterAtOffset(out var chipStartIter, chipStart);
                _buffer.GetEndIter(out iter);
                _buffer.ApplyTag(_chipTag, chipStartIter, iter);
                continue;
            }

            var startOffset = iter.GetOffset();
            _buffer.Insert(iter, segment.Text, -1);
            var endOffset = iter.GetOffset();
            _buffer.GetIterAtOffset(out var startIter, startOffset);
            _buffer.ApplyTag(_linkTag, startIter, iter);
            _linkSpans.Add((startOffset, endOffset, href));
        }
    }

    private Button CreateSocialChipButton(SocialLinkChip chip)
    {
        var icon = Image.NewFromIconName(GetIconName(chip.Platform));
        icon.PixelSize = 11;
        icon.AddCssClass("social-link-chip-icon");

        var sep = Label.New("/");
        sep.AddCssClass("social-link-chip-sep");

        var label = Label.New(chip.DisplayText);
        label.AddCssClass("social-link-chip-label");

        var content = Box.New(Orientation.Horizontal, 4);
        content.Valign = Align.Center;
        content.Append(icon);
        content.Append(sep);
        content.Append(label);

        var button = Button.New();
        button.Child = content;
        button.TooltipText = chip.Url;
        button.Valign = Align.Center;
        button.AddCssClass("social-link-chip");
        button.SetCursorFromName("pointer");
        button.OnClicked += (_, _) => _linkActivated(chip.Url);

        return button;
    }

    private void OnReleased(GestureClick sender, GestureClick.ReleasedSignalArgs args)
    {
        if (_buffer.HasSelection)
            return;

        if (TryGetHrefAtWidgetCoords((int)args.X, (int)args.Y, out var href))
            _linkActivated(href);
    }

    private void OnMotion(EventControllerMotion sender, EventControllerMotion.MotionSignalArgs args)
    {
        var overLink = TryGetHrefAtWidgetCoords((int)args.X, (int)args.Y, out _);
        SetCursor(overLink ? "pointer" : "text");
    }

    private void OnLeave(EventControllerMotion sender, EventArgs args)
    {
        SetCursor(null);
    }

    private void SetCursor(string? cursorName)
    {
        if (string.Equals(_lastCursorName, cursorName, StringComparison.Ordinal))
            return;

        _lastCursorName = cursorName;
        _textView.SetCursorFromName(cursorName);
    }

    private bool TryGetHrefAtWidgetCoords(int widgetX, int widgetY, out string href)
    {
        href = string.Empty;
        if (_linkSpans.Count == 0)
            return false;

        _textView.WindowToBufferCoords(TextWindowType.Widget, widgetX, widgetY, out var bx, out var by);
        if (!_textView.GetIterAtLocation(out var iter, bx, by))
            return false;

        var offset = iter.GetOffset();
        foreach (var (startOffset, endOffset, spanHref) in _linkSpans)
        {
            if (offset >= startOffset && offset < endOffset)
            {
                href = spanHref;
                return true;
            }

            if (startOffset > offset)
                break;
        }

        return false;
    }

    private void OnStyleManagerNotify(Object sender, Object.NotifySignalArgs args)
    {
        var name = args.Pspec.GetName();
        if (name is "accent-color-rgba" or "dark")
            UpdateLinkTagColor();
    }

    private int ComputeChipRise()
    {
        var metrics = _textView.GetPangoContext().GetMetrics(null, null);
        // Shift the chip down by its own ~0.82em descent so its label baseline matches the surrounding text.
        return -(int)(metrics.GetDescent() * 0.82);
    }

    private void UpdateLinkTagColor()
    {
        try
        {
            _linkTag.ForegroundRgba = StyleManager.GetDefault().AccentColorRgba;
        }
        catch
        {
            _linkTag.Foreground = StyleManager.GetDefault().Dark ? "#78aeed" : "#3584e4";
        }
    }

    private static string ResolveHref(YouTubeRichTextToken token)
    {
        return token.Kind switch
        {
            YouTubeRichTextKind.Url => token.Value,
            YouTubeRichTextKind.Timestamp =>
                $"{RichLabelMarkup.SeekScheme}{(long)token.Timestamp.GetValueOrDefault().TotalSeconds}",
            YouTubeRichTextKind.Hashtag => $"{RichLabelMarkup.HashtagScheme}{token.Value}",
            YouTubeRichTextKind.Mention => "https://www.youtube.com/@" + token.Value,
            _ => token.Value
        };
    }

    private static string GetIconName(SocialPlatform platform)
    {
        return platform switch
        {
            SocialPlatform.YouTube => "brand-youtube-symbolic",
            SocialPlatform.XTwitter => "brand-x-symbolic",
            SocialPlatform.Twitch => "brand-twitch-symbolic",
            SocialPlatform.Instagram => "brand-instagram-symbolic",
            SocialPlatform.TikTok => "brand-tiktok-symbolic",
            SocialPlatform.Discord => "brand-discord-symbolic",
            SocialPlatform.GitHub => "brand-github-symbolic",
            SocialPlatform.Reddit => "brand-reddit-symbolic",
            SocialPlatform.Bluesky => "brand-bluesky-symbolic",
            SocialPlatform.Threads => "brand-threads-symbolic",
            SocialPlatform.Facebook => "brand-facebook-symbolic",
            SocialPlatform.Patreon => "brand-patreon-symbolic",
            SocialPlatform.KoFi => "brand-kofi-symbolic",
            SocialPlatform.Kick => "brand-kick-symbolic",
            _ => "web-browser-symbolic"
        };
    }
}