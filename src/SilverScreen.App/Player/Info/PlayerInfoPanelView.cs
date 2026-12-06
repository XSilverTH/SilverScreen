using System.Globalization;
using Gdk;
using GdkPixbuf;
using Gtk;
using Serilog;
using SilverScreen.Common;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;
using SilverScreen.Infrastructure.Common;
using SilverScreen.Player.RichText;
using XSTH.Blueprint.Helpers;
using Object = GObject.Object;

namespace SilverScreen.Player.Info;

/// <summary>
///     Encapsulates the video info details slide-up panel, backdrop dismissal,
///     and bottom-edge hover cue.
/// </summary>
public partial class PlayerInfoPanelView : ViewBase<Overlay>
{
    private const int MaxDisplayedTags = 18;
    private static readonly ILogger Logger = Log.ForContext<PlayerInfoPanelView>();
    private readonly Action? _closed;
    private readonly Func<string, bool> _linkActivated;
    private readonly PlayerVideoInfoLoader _loader;
    private readonly INavigationService _navigation;
    private readonly IThumbnailService _thumbnails;
    private readonly List<Texture> _loadedTextures = [];
    private readonly RichTextViewController _descriptionController;
    private CancellationTokenSource? _metadataCts;
    private bool _bottomEdgeActive;
    private VideoSummary? _currentVideo;

    public PlayerInfoPanelView(
        IYouTubeMediaResolver mediaResolver,
        IThumbnailService thumbnails,
        INavigationService navigation,
        Func<string, bool> linkActivated,
        Action? closed = null)
    {
        _thumbnails = thumbnails ?? throw new ArgumentNullException(nameof(thumbnails));
        _navigation = navigation ?? throw new ArgumentNullException(nameof(navigation));
        _linkActivated = linkActivated ?? throw new ArgumentNullException(nameof(linkActivated));
        _closed = closed;
        _loader = Lifetime.Own(new PlayerVideoInfoLoader(mediaResolver));

        player_info_backdrop.SetVisible(false);
        player_info_revealer.SetVisible(false);
        player_info_revealer.RevealChild = false;
        player_info_cue_revealer.SetVisible(false);
        player_info_cue_revealer.RevealChild = false;
        Widget.RemoveOverlay(player_info_cue_revealer);
        Widget.CanTarget = false;
        _descriptionController = new RichTextViewController(player_info_description, _linkActivated);
        Lifetime.Track(() => { }, CancelAndClearMetadataAssets);

        SetInfoContent(null);
    }

    public Widget CueWidget => player_info_cue_revealer;

    public bool IsOpen { get; private set; }

    private void Show(VideoSummary video)
    {
        if (IsDisposed) return;
        _currentVideo = video;
        IsOpen = true;
        _bottomEdgeActive = false;
        player_info_cue_revealer.RevealChild = false;
        player_info_cue_revealer.SetVisible(false);
        player_info_backdrop.SetVisible(true);
        player_info_revealer.SetVisible(true);
        player_info_revealer.RevealChild = true;
        Widget.CanTarget = true;
        player_info_title_label.SetText(video.Title);
        player_info_channel_label.SetText(video.ChannelName);
        player_info_close_button.GrabFocus();

        if (_loader.LoadedDetails is { } details)
        {
            SetInfoContent(details);
        }
        else if (_loader.LoadedError is { } error)
        {
            ShowError(error);
        }
        else
        {
            player_info_status_label.SetText("Loading video details…");
            player_info_status_label.SetVisible(true);
            player_info_description_scroller.SetVisible(false);
            ClearMetadataSections();
            _loader.LoadAsync(video.Id, () =>
            {
                if (!IsOpen) return;
                if (_loader.LoadedDetails is { } d) SetInfoContent(d);
                else if (_loader.LoadedError is { } e) ShowError(e);
            }).FireAndForget();
        }
    }

    public void Close()
    {
        if (!IsOpen && !player_info_revealer.RevealChild) return;
        IsOpen = false;
        player_info_revealer.RevealChild = false;
        if (!player_info_revealer.ChildRevealed) player_info_revealer.SetVisible(false);
        player_info_backdrop.SetVisible(false);
        player_info_cue_revealer.RevealChild = false;
        if (!player_info_cue_revealer.ChildRevealed) player_info_cue_revealer.SetVisible(false);
        _bottomEdgeActive = false;
        Widget.CanTarget = false;
        SetInfoContent(null);
        _closed?.Invoke();
    }

    public void Toggle(VideoSummary? video = null)
    {
        if (IsOpen)
            Close();
        else if ((video ?? _currentVideo) is { } targetVideo)
            Show(targetVideo);
    }

    public void SetVideo(VideoSummary? video)
    {
        if (string.Equals(_currentVideo?.Id, video?.Id, StringComparison.Ordinal)) return;
        if (IsOpen) Close();
        _loader.Reset();
        _currentVideo = video;
        if (!IsOpen) SetInfoContent(null);
        if (video is not null)
            _loader.LoadAsync(video.Id, () =>
            {
                if (IsOpen && _loader.LoadedDetails is { } d) SetInfoContent(d);
            }).FireAndForget();
    }

    public void UpdatePointer(double x, double y, double width, double height, bool hasMedia)
    {
        if (!hasMedia || IsOpen || width <= 0 || height <= 0)
        {
            if (!_bottomEdgeActive) return;
            _bottomEdgeActive = false;
            player_info_cue_revealer.RevealChild = false;
            return;
        }

        var inZone = PlayerCueGeometry.IsInfoCueActive(x, y, width, height, _bottomEdgeActive);
        if (_bottomEdgeActive == inZone) return;
        _bottomEdgeActive = inZone;
        if (inZone) player_info_cue_revealer.SetVisible(true);
        player_info_cue_revealer.RevealChild = inZone;
    }

    private void OnBackdropClicked(object? sender, EventArgs args) => Close();

    private void OnCloseButtonClicked(object? sender, EventArgs args) => Close();

    private void OnCueButtonClicked(object? sender, EventArgs args)
    {
        if (_currentVideo is { } v) Show(v);
    }

    private void OnChannelButtonClicked(object? sender, EventArgs args)
    {
        var channelUrl = _loader.LoadedDetails?.ChannelUrl ?? _currentVideo?.ChannelUrl;
        var channelName = _loader.LoadedDetails?.ChannelName ?? _currentVideo?.ChannelName ?? string.Empty;
        if (string.IsNullOrWhiteSpace(channelUrl)) return;
        Close();
        _navigation.NavigateToChannel(channelUrl, channelName);
    }

    private void OnRevealerNotify(Object sender, Object.NotifySignalArgs args)
    {
        if (args.Pspec.GetName() == "child-revealed" &&
            player_info_revealer is { ChildRevealed: false, RevealChild: false })
            player_info_revealer.SetVisible(false);
    }

    private void OnCueRevealerNotify(Object sender, Object.NotifySignalArgs args)
    {
        if (args.Pspec.GetName() == "child-revealed" &&
            player_info_cue_revealer is { ChildRevealed: false, RevealChild: false })
            player_info_cue_revealer.SetVisible(false);
    }

    private void ShowError(string error)
    {
        player_info_status_label.SetText(error);
        player_info_status_label.SetVisible(true);
        player_info_description_scroller.SetVisible(false);
        ClearMetadataSections();
    }

    private void SetInfoContent(YouTubeVideoDetails? details)
    {
        CancelAndClearMetadataAssets();

        player_info_title_label.SetText(details?.Title ?? _currentVideo?.Title ?? "Video details");
        player_info_channel_label.SetText(FormatChannelSubtitle(details));

        var hasDescription = details is not null && !string.IsNullOrWhiteSpace(details.Description);
        player_info_status_label.SetText(details is null
            ? "Move to the bottom edge to reveal video details."
            : "This video has no description.");
        player_info_status_label.SetVisible(!hasDescription);
        player_info_description_scroller.SetVisible(hasDescription);

        if (details is null)
        {
            ClearMetadataSections();
            return;
        }

        if (hasDescription)
        {
            var description = details.Description!;
            try
            {
                _descriptionController.SetText(description);
            }
            catch (Exception ex)
            {
                Logger.Warning(ex, "Failed to render video description rich text; falling back to plain text");
                player_info_description.Buffer?.SetText(description, -1);
            }
        }

        var ct = (_metadataCts = new CancellationTokenSource()).Token;
        PopulateDetailsSection(details);
        PopulateAttributeSection(
            player_info_games_section,
            player_info_games_list,
            details.Games,
            "input-gaming-symbolic",
            isPortrait: true,
            ct,
            player_info_games_heading,
            "Game",
            "Games");
        PopulateAttributeSection(
            player_info_music_section,
            player_info_music_list,
            details.Music,
            "folder-music-symbolic",
            isPortrait: false,
            ct);
        PopulateTagsSection(details);
    }

    private string FormatChannelSubtitle(YouTubeVideoDetails? details)
    {
        var name = details?.ChannelName ?? _currentVideo?.ChannelName ?? string.Empty;
        if (string.IsNullOrWhiteSpace(name))
            return string.Empty;

        if (!string.IsNullOrWhiteSpace(details?.ChannelHandle))
        {
            var handle = details.ChannelHandle.StartsWith('@')
                ? details.ChannelHandle
                : $"@{details.ChannelHandle}";
            if (!string.Equals(name, handle, StringComparison.OrdinalIgnoreCase))
                return $"{name} · {handle}";
        }

        return name;
    }

    private void PopulateDetailsSection(YouTubeVideoDetails details)
    {
        ClearListBox(player_info_details_list);
        var count = 0;

        if (details.ViewCount is { } views and >= 0)
        {
            AddDetailRow("view-reveal-symbolic", "Views",
                $"{views.ToString("N0", CultureInfo.CurrentCulture)} views");
            count++;
        }

        if (details.PublishedAt is { } publishedAt)
        {
            AddDetailRow("x-office-calendar-symbolic", "Published",
                publishedAt.ToLocalTime().ToString("d", CultureInfo.CurrentCulture));
            count++;
        }

        if (!string.IsNullOrWhiteSpace(details.Category))
        {
            AddDetailRow("applications-multimedia-symbolic", "Category", details.Category);
            count++;
        }

        player_info_details_section.SetVisible(count > 0);
    }

    private void AddDetailRow(string iconName, string labelText, string valueText)
    {
        var rowBox = Box.New(Orientation.Horizontal, 10);
        rowBox.AddCssClass("player-info-detail-row");

        var icon = Image.NewFromIconName(iconName);
        icon.PixelSize = 16;
        icon.AddCssClass("dim-label");
        icon.Valign = Align.Center;

        var keyLabel = Label.New(labelText);
        keyLabel.Xalign = 0;
        keyLabel.Hexpand = true;
        keyLabel.Valign = Align.Center;
        keyLabel.AddCssClass("player-info-detail-key");

        var valLabel = Label.New(valueText);
        valLabel.Xalign = 1;
        valLabel.Valign = Align.Center;
        valLabel.Ellipsize = Pango.EllipsizeMode.End;
        valLabel.AddCssClass("player-info-detail-value");

        rowBox.Append(icon);
        rowBox.Append(keyLabel);
        rowBox.Append(valLabel);

        var row = ListBoxRow.New();
        row.Activatable = false;
        row.Selectable = false;
        row.SetChild(rowBox);
        player_info_details_list.Append(row);
    }

    private void PopulateAttributeSection(
        Box section,
        ListBox list,
        IReadOnlyList<YouTubeVideoAttribute>? items,
        string fallbackIcon,
        bool isPortrait,
        CancellationToken ct,
        Label? headingLabel = null,
        string? singularTitle = null,
        string? pluralTitle = null)
    {
        ClearListBox(list);
        if (items is null || items.Count == 0)
        {
            section.SetVisible(false);
            return;
        }

        if (headingLabel is not null && singularTitle is not null && pluralTitle is not null)
            headingLabel.SetText(items.Count == 1 ? singularTitle : pluralTitle);

        foreach (var item in items)
            AddAttributeRow(list, item, fallbackIcon, isPortrait, ct);

        section.SetVisible(true);
    }

    private void AddAttributeRow(
        ListBox list,
        YouTubeVideoAttribute item,
        string fallbackIcon,
        bool isPortrait,
        CancellationToken ct)
    {
        var content = Box.New(Orientation.Horizontal, 12);
        content.AddCssClass("player-info-attr-row");

        var artWidth = isPortrait ? 36 : 42;
        var artHeight = isPortrait ? 50 : 42;

        var artFrame = Frame.New(null);
        artFrame.AddCssClass("player-info-art-frame");
        artFrame.WidthRequest = artWidth;
        artFrame.HeightRequest = artHeight;
        artFrame.Valign = Align.Center;

        var fallback = Image.NewFromIconName(fallbackIcon);
        fallback.PixelSize = 20;
        fallback.AddCssClass("dim-label");
        artFrame.SetChild(fallback);

        if (!string.IsNullOrWhiteSpace(item.ImageUrl))
            LoadAttributeArtAsync(artFrame, item.ImageUrl, artWidth, artHeight, ct).FireAndForget(Logger);

        var textBox = Box.New(Orientation.Vertical, 2);
        textBox.Hexpand = true;
        textBox.Valign = Align.Center;

        var titleLabel = Label.New(item.Title);
        titleLabel.Xalign = 0;
        titleLabel.Ellipsize = Pango.EllipsizeMode.End;
        titleLabel.AddCssClass("player-info-attr-title");
        textBox.Append(titleLabel);

        var subtitleText = FormatAttributeSubtitle(item);
        if (!string.IsNullOrWhiteSpace(subtitleText))
        {
            var subLabel = Label.New(subtitleText);
            subLabel.Xalign = 0;
            subLabel.Ellipsize = Pango.EllipsizeMode.End;
            subLabel.AddCssClass("caption");
            subLabel.AddCssClass("dim-label");
            textBox.Append(subLabel);
        }

        content.Append(artFrame);
        content.Append(textBox);

        var row = ListBoxRow.New();
        row.Selectable = false;

        if (!string.IsNullOrWhiteSpace(item.TargetUrl))
        {
            var arrow = Image.NewFromIconName("adw-external-link-symbolic");
            arrow.PixelSize = 14;
            arrow.Valign = Align.Center;
            arrow.AddCssClass("dim-label");
            content.Append(arrow);

            var button = Button.New();
            button.AddCssClass("flat");
            button.AddCssClass("player-info-attr-button");
            button.SetChild(content);
            var targetUrl = item.TargetUrl;
            button.OnClicked += (_, _) => _linkActivated(targetUrl);

            row.Activatable = false;
            row.SetChild(button);
        }
        else
        {
            row.Activatable = false;
            row.SetChild(content);
        }

        list.Append(row);
    }

    private async Task LoadAttributeArtAsync(
        Frame artFrame,
        string imageUrl,
        int width,
        int height,
        CancellationToken ct)
    {
        Pixbuf? pixbuf = null;
        try
        {
            var result = await _thumbnails.GetThumbnailAsync(imageUrl, ct).ConfigureAwait(false);
            if (result is not null)
                pixbuf = await ImagePixbufLoader.DecodeAsync(result.LocalPath, width * 2, height * 2, ct)
                    .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Failed to load attribute artwork from {Url}", imageUrl);
            return;
        }

        if (pixbuf is null || IsDisposed || ct.IsCancellationRequested)
        {
            pixbuf?.Dispose();
            return;
        }

        var decoded = pixbuf;
        Lifetime.Idle(() =>
        {
            try
            {
                if (IsDisposed || ct.IsCancellationRequested) return false;
                var texture = Texture.NewForPixbuf(decoded);
                _loadedTextures.Add(texture);
                var picture = Picture.NewForPaintable(texture);
                picture.ContentFit = ContentFit.Cover;
                picture.CanShrink = true;
                picture.WidthRequest = width;
                picture.HeightRequest = height;
                artFrame.SetChild(picture);
            }
            finally
            {
                decoded.Dispose();
            }

            return false;
        });
    }

    private void PopulateTagsSection(YouTubeVideoDetails details)
    {
        ClearWrapBox(player_info_tags_flow);

        var combined = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (details.Hashtags is not null)
        {
            foreach (var raw in details.Hashtags)
            {
                var clean = raw.Trim().TrimStart('#');
                if (!string.IsNullOrWhiteSpace(clean) && seen.Add(clean))
                    combined.Add(clean);
            }
        }

        if (details.Tags is not null)
        {
            foreach (var raw in details.Tags)
            {
                var clean = raw.Trim().TrimStart('#');
                if (!string.IsNullOrWhiteSpace(clean) && seen.Add(clean))
                    combined.Add(clean);
                if (combined.Count >= MaxDisplayedTags)
                    break;
            }
        }

        if (combined.Count == 0)
        {
            player_info_tags_section.SetVisible(false);
            return;
        }

        foreach (var tag in combined.Take(MaxDisplayedTags))
        {
            var chip = Button.NewWithLabel($"#{tag}");
            chip.AddCssClass("player-info-tag-chip");
            var targetTag = tag;
            chip.OnClicked += (_, _) => _linkActivated($"{RichLabelMarkup.HashtagScheme}{targetTag}");
            player_info_tags_flow.Append(chip);
        }

        player_info_tags_section.SetVisible(true);
    }

    private void ClearMetadataSections()
    {
        ClearListBox(player_info_details_list);
        ClearListBox(player_info_games_list);
        ClearListBox(player_info_music_list);
        ClearWrapBox(player_info_tags_flow);
        player_info_details_section.SetVisible(false);
        player_info_games_section.SetVisible(false);
        player_info_music_section.SetVisible(false);
        player_info_tags_section.SetVisible(false);
    }

    private void CancelAndClearMetadataAssets()
    {
        if (_metadataCts is not null)
        {
            _metadataCts.Cancel();
            _metadataCts.Dispose();
            _metadataCts = null;
        }

        foreach (var texture in _loadedTextures)
            texture.Dispose();
        _loadedTextures.Clear();
    }

    private static string? FormatAttributeSubtitle(YouTubeVideoAttribute item)
    {
        if (!string.IsNullOrWhiteSpace(item.Subtitle) && !string.IsNullOrWhiteSpace(item.SecondarySubtitle))
            return $"{item.Subtitle} · {item.SecondarySubtitle}";
        return !string.IsNullOrWhiteSpace(item.Subtitle) ? item.Subtitle : item.SecondarySubtitle;
    }

    private static void ClearListBox(ListBox list)
    {
        while (list.GetFirstChild() is { } child)
            list.Remove(child);
    }

    private static void ClearWrapBox(Adw.WrapBox wrapBox)
    {
        while (wrapBox.GetFirstChild() is { } child)
            wrapBox.Remove(child);
    }
}
