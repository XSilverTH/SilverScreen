using System.Globalization;
using Gdk;
using GdkPixbuf;
using Giral;
using Giral.Adwaita;
using GObject;
using Gtk;
using Pango;
using Serilog;
using SilverScreen.Common;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;
using SilverScreen.Player.RichText;

namespace SilverScreen.Player.Info;

/// <summary>
///     Encapsulates the video info details slide-up panel, backdrop dismissal,
///     and bottom-edge hover cue.
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerInfoPanelView(
    IYouTubeMediaResolver mediaResolver,
    IThumbnailService thumbnails,
    INavigationService navigation,
    PlayerLinkRouter linkRouter)
    : View<Overlay>
{
    private const int MaxDisplayedTags = 18;
    private static readonly ILogger Logger = Log.ForContext<PlayerInfoPanelView>();

    private readonly List<Texture> _loadedTextures = [];
    private bool _bottomEdgeActive;
    private VideoSummary? _currentVideo;
    private RichTextViewController? _descriptionController;
    private PlayerVideoInfoLoader? _loader;
    private CancellationTokenSource? _metadataCts;
    private CollectionModel<string, string>? _tagsModel;

    public Widget CueWidget => PlayerInfoCueRevealer;
    public bool IsOpen { get; private set; }
    public event EventHandler? Closed;

    protected override void OnInitialized()
    {
        _loader = new PlayerVideoInfoLoader(mediaResolver, Lifetime, ViewAsync);

        PlayerInfoBackdrop.SetVisible(false);
        PlayerInfoRevealer.SetVisible(false);
        PlayerInfoRevealer.RevealChild = false;
        PlayerInfoCueRevealer.SetVisible(false);
        PlayerInfoCueRevealer.RevealChild = false;
        Root.RemoveOverlay(PlayerInfoCueRevealer);
        SyncOverlayTarget(false);

        _descriptionController = new RichTextViewController(PlayerInfoDescription, linkRouter.Activate);

        _tagsModel = new CollectionModel<string, string>(Lifetime, static tag => tag);
        ViewBindings.BindItems(PlayerInfoTagsFlow)
            .ItemsSource(_tagsModel)
            .Template(new ItemTemplate<string, Button>(
                static () =>
                {
                    var chip = Button.New();
                    chip.AddCssClass("player-info-tag-chip");
                    return chip;
                },
                (chip, itemCtx) =>
                {
                    var tag = itemCtx.Item;
                    chip.SetLabel($"#{tag}");
                    SignalHandler<Button> onClicked = (_, _) =>
                        linkRouter.Activate($"{RichLabelMarkup.HashtagScheme}{tag}");
                    chip.OnClicked += onClicked;
                    itemCtx.Lifetime.OnRetire(() => chip.OnClicked -= onClicked);
                }))
            .Connect();

        Lifetime.OnRetire(() =>
        {
            CancelAndClearMetadataAssets();
            Closed = null;
        });

        SetInfoContent(null);
    }

    private void SyncOverlayTarget(bool canTarget)
    {
        Root.CanTarget = canTarget;
        if (Root.GetParent() is ViewHost host)
            host.CanTarget = canTarget;
    }

    private void Show(VideoSummary video)
    {
        if (IsRetired || _loader is null) return;
        _currentVideo = video;
        IsOpen = true;
        _bottomEdgeActive = false;
        PlayerInfoCueRevealer.RevealChild = false;
        PlayerInfoCueRevealer.SetVisible(false);
        PlayerInfoBackdrop.SetVisible(true);
        PlayerInfoRevealer.SetVisible(true);
        PlayerInfoRevealer.RevealChild = true;
        SyncOverlayTarget(true);
        PlayerInfoTitleLabel.SetText(video.Title);
        PlayerInfoChannelLabel.SetText(video.ChannelName);
        PlayerInfoCloseButton.GrabFocus();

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
            PlayerInfoStatusLabel.SetText("Loading video details…");
            PlayerInfoStatusLabel.SetVisible(true);
            PlayerInfoDescriptionScroller.SetVisible(false);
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
        if (!IsOpen && !PlayerInfoRevealer.RevealChild) return;
        IsOpen = false;
        PlayerInfoRevealer.RevealChild = false;
        if (!PlayerInfoRevealer.ChildRevealed) PlayerInfoRevealer.SetVisible(false);
        PlayerInfoBackdrop.SetVisible(false);
        PlayerInfoCueRevealer.RevealChild = false;
        if (!PlayerInfoCueRevealer.ChildRevealed) PlayerInfoCueRevealer.SetVisible(false);
        _bottomEdgeActive = false;
        SyncOverlayTarget(false);
        SetInfoContent(null);
        Closed?.Invoke(this, EventArgs.Empty);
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
        _loader?.Reset();
        _currentVideo = video;
        if (!IsOpen) SetInfoContent(null);
        if (video is not null && _loader is not null)
            _loader.LoadAsync(video.Id, () =>
            {
                if (IsOpen && _loader.LoadedDetails is { } d) SetInfoContent(d);
            }).FireAndForget();
    }

    public void UpdateVideoMetadata(VideoSummary video)
    {
        if (!string.Equals(_currentVideo?.Id, video.Id, StringComparison.Ordinal)) return;
        _currentVideo = video;
        if (IsOpen && _loader?.LoadedDetails is null)
        {
            PlayerInfoTitleLabel.SetText(video.Title);
            PlayerInfoChannelLabel.SetText(video.ChannelName);
        }
    }

    public void UpdatePointer(double x, double y, double width, double height, bool hasMedia)
    {
        if (!hasMedia || IsOpen || width <= 0 || height <= 0)
        {
            if (!_bottomEdgeActive) return;
            _bottomEdgeActive = false;
            PlayerInfoCueRevealer.RevealChild = false;
            return;
        }

        var inZone = PlayerCueGeometry.IsInfoCueActive(x, y, width, height, _bottomEdgeActive);
        if (_bottomEdgeActive == inZone) return;
        _bottomEdgeActive = inZone;
        if (inZone) PlayerInfoCueRevealer.SetVisible(true);
        PlayerInfoCueRevealer.RevealChild = inZone;
    }

    private void OnBackdropClicked()
    {
        Close();
    }

    private void OnCloseButtonClicked()
    {
        Close();
    }

    private void OnCueButtonClicked()
    {
        if (_currentVideo is { } v) Show(v);
    }

    private void OnChannelButtonClicked()
    {
        var channelUrl = _loader?.LoadedDetails?.ChannelUrl ?? _currentVideo?.ChannelUrl;
        var channelName = _loader?.LoadedDetails?.ChannelName ?? _currentVideo?.ChannelName ?? string.Empty;
        if (string.IsNullOrWhiteSpace(channelUrl)) return;
        Close();
        navigation.NavigateToChannel(channelUrl, channelName);
    }

    private void OnRevealerChildRevealed()
    {
        if (PlayerInfoRevealer is { ChildRevealed: false, RevealChild: false })
            PlayerInfoRevealer.SetVisible(false);
    }

    private void OnCueRevealerChildRevealed()
    {
        if (PlayerInfoCueRevealer is { ChildRevealed: false, RevealChild: false })
            PlayerInfoCueRevealer.SetVisible(false);
    }

    private void ShowError(string error)
    {
        PlayerInfoStatusLabel.SetText(error);
        PlayerInfoStatusLabel.SetVisible(true);
        PlayerInfoDescriptionScroller.SetVisible(false);
        ClearMetadataSections();
    }

    private void SetInfoContent(YouTubeVideoDetails? details)
    {
        CancelAndClearMetadataAssets();

        PlayerInfoTitleLabel.SetText(details?.Title ?? _currentVideo?.Title ?? "Video details");
        PlayerInfoChannelLabel.SetText(FormatChannelSubtitle(details));

        var hasDescription = details is not null && !string.IsNullOrWhiteSpace(details.Description);
        PlayerInfoStatusLabel.SetText(details is null
            ? "Move to the bottom edge to reveal video details."
            : "This video has no description.");
        PlayerInfoStatusLabel.SetVisible(!hasDescription);
        PlayerInfoDescriptionScroller.SetVisible(hasDescription);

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
                _descriptionController?.SetText(description);
            }
            catch (Exception ex)
            {
                Logger.Warning(ex, "Failed to render video description rich text; falling back to plain text");
                PlayerInfoDescription.Buffer?.SetText(description, -1);
            }
        }

        var ct = (_metadataCts = new CancellationTokenSource()).Token;
        PopulateDetailsSection(details);
        PopulateAttributeSection(
            PlayerInfoGamesSection,
            PlayerInfoGamesList,
            details.Games,
            "input-gaming-symbolic",
            true,
            ct,
            PlayerInfoGamesHeading,
            "Game",
            "Games");
        PopulateAttributeSection(
            PlayerInfoMusicSection,
            PlayerInfoMusicList,
            details.Music,
            "folder-music-symbolic",
            false,
            ct);
        PopulateTagsSection(details);
    }

    private string FormatChannelSubtitle(YouTubeVideoDetails? details)
    {
        var name = details?.ChannelName ?? _currentVideo?.ChannelName ?? string.Empty;
        if (string.IsNullOrWhiteSpace(name))
            return string.Empty;

        if (string.IsNullOrWhiteSpace(details?.ChannelHandle)) return name;
        var handle = details.ChannelHandle.StartsWith('@')
            ? details.ChannelHandle
            : $"@{details.ChannelHandle}";
        if (!string.Equals(name, handle, StringComparison.OrdinalIgnoreCase))
            return $"{name} · {handle}";

        return name;
    }

    private void PopulateDetailsSection(YouTubeVideoDetails details)
    {
        ClearListBox(PlayerInfoDetailsList);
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

        PlayerInfoDetailsSection.SetVisible(count > 0);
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
        valLabel.Ellipsize = EllipsizeMode.End;
        valLabel.AddCssClass("player-info-detail-value");

        rowBox.Append(icon);
        rowBox.Append(keyLabel);
        rowBox.Append(valLabel);

        var row = ListBoxRow.New();
        row.Activatable = false;
        row.Selectable = false;
        row.SetChild(rowBox);
        PlayerInfoDetailsList.Append(row);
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
        titleLabel.Ellipsize = EllipsizeMode.End;
        titleLabel.AddCssClass("player-info-attr-title");
        textBox.Append(titleLabel);

        var subtitleText = FormatAttributeSubtitle(item);
        if (!string.IsNullOrWhiteSpace(subtitleText))
        {
            var subLabel = Label.New(subtitleText);
            subLabel.Xalign = 0;
            subLabel.Ellipsize = EllipsizeMode.End;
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
            button.OnClicked += (_, _) => linkRouter.Activate(targetUrl);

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
            var result = await thumbnails.GetThumbnailAsync(imageUrl, ct).ConfigureAwait(false);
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

        if (pixbuf is null || IsRetired || ct.IsCancellationRequested)
        {
            pixbuf?.Dispose();
            return;
        }

        var decoded = pixbuf;
        ViewAsync.Post(() =>
        {
            try
            {
                if (IsRetired || ct.IsCancellationRequested) return;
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
        });
    }

    private void PopulateTagsSection(YouTubeVideoDetails details)
    {
        var combined = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (details.Hashtags is not null)
            combined.AddRange(details.Hashtags.Select(raw => raw.Trim().TrimStart('#'))
                .Where(clean => !string.IsNullOrWhiteSpace(clean) && seen.Add(clean)));

        if (details.Tags is not null)
            foreach (var raw in details.Tags)
            {
                var clean = raw.Trim().TrimStart('#');
                if (!string.IsNullOrWhiteSpace(clean) && seen.Add(clean))
                    combined.Add(clean);
                if (combined.Count >= MaxDisplayedTags)
                    break;
            }

        _tagsModel?.SetItems([.. combined.Take(MaxDisplayedTags)]);
        PlayerInfoTagsSection.SetVisible(combined.Count > 0);
    }

    private void ClearMetadataSections()
    {
        ClearListBox(PlayerInfoDetailsList);
        ClearListBox(PlayerInfoGamesList);
        ClearListBox(PlayerInfoMusicList);
        _tagsModel?.SetItems([]);
        PlayerInfoDetailsSection.SetVisible(false);
        PlayerInfoGamesSection.SetVisible(false);
        PlayerInfoMusicSection.SetVisible(false);
        PlayerInfoTagsSection.SetVisible(false);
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
}