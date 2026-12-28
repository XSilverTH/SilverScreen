using System.Globalization;
using Gdk;
using Giral;
using Giral.Adwaita;
using GObject;
using Gtk;
using Pango;
using Serilog;
using SilverScreen.Browsing.Components;
using SilverScreen.Common;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Player.RichText;

namespace SilverScreen.Player.Info;

/// <summary>
///     Video info details slide-up panel, backdrop dismissal, and bottom-edge hover cue
///     reactively bound to <see cref="PlayerViewModel" /> (reuses its single details fetch).
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerInfoPanelView(
    PlayerViewModel viewModel,
    IThumbnailService thumbnails,
    INavigationService navigation,
    PlayerLinkRouter linkRouter)
    : View<Overlay>
{
    private const int MaxDisplayedTags = 18;
    private static readonly ILogger Logger = Log.ForContext<PlayerInfoPanelView>();

    private readonly List<Texture> _loadedTextures = [];
    private ChannelPickerPopover? _channelPicker;
    private EdgeHoverCueController? _cue;
    private string? _currentVideoId;
    private RichTextViewController? _descriptionController;
    private CancellationTokenSource? _metadataCts;
    private CollectionModel<string, string>? _tagsModel;

    public Widget CueWidget => PlayerInfoCueButton;
    public bool IsOpen => viewModel.IsInfoPanelOpen;

    protected override void OnInitialized()
    {
        PlayerInfoBackdrop.SetVisible(false);
        PlayerInfoRevealer.SetVisible(false);
        PlayerInfoRevealer.RevealChild = false;
        PlayerInfoCueButton.SetVisible(false);
        PlayerInfoCueButton.RemoveCssClass("revealed");
        Root.RemoveOverlay(PlayerInfoCueButton);
        SyncOverlayTarget(false);

        _cue = new EdgeHoverCueController(
            PlayerInfoCueButton,
            ViewAsync,
            () => IsRetired,
            PlayerCueGeometry.IsInfoCueActive);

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

        var bindings = ViewBindings.For(viewModel);
        bindings.Observe(static vm => vm.IsInfoPanelOpen, ApplyOpenState);
        bindings.Observe(static vm => vm.VideoDetails, _ =>
        {
            if (viewModel.IsInfoPanelOpen) RefreshOpenContent();
        });
        bindings.Observe(static vm => vm.CurrentVideo, video =>
        {
            if (!string.Equals(_currentVideoId, video?.Id, StringComparison.Ordinal))
                _channelPicker?.Dismiss();
            _currentVideoId = video?.Id;

            if (video is null)
            {
                viewModel.SetInfoPanelOpen(false);
                SetInfoContent(null);
            }
            else if (viewModel.IsInfoPanelOpen)
            {
                RefreshOpenContent();
            }
        });

        Lifetime.OnRetire(() =>
        {
            _cue?.CancelPending();
            CancelAndClearMetadataAssets();
            _channelPicker?.Dispose();
            _channelPicker = null;
        });
        SetInfoContent(null);
    }

    private void SyncOverlayTarget(bool canTarget)
    {
        Root.CanTarget = canTarget;
        if (Root.GetParent() is ViewHost host)
            host.CanTarget = canTarget;
    }

    private void ApplyOpenState(bool open)
    {
        if (IsRetired) return;

        if (open && viewModel.CurrentVideo is not null)
        {
            _cue?.HideImmediate();
            PlayerInfoBackdrop.SetVisible(true);
            PlayerInfoRevealer.SetVisible(true);
            PlayerInfoRevealer.RevealChild = true;
            SyncOverlayTarget(true);
            PlayerInfoCloseButton.GrabFocus();
            RefreshOpenContent();
        }
        else
        {
            _channelPicker?.Dismiss();
            PlayerInfoRevealer.RevealChild = false;
            if (!PlayerInfoRevealer.ChildRevealed) PlayerInfoRevealer.SetVisible(false);
            PlayerInfoBackdrop.SetVisible(false);
            _cue?.HideImmediate();
            SyncOverlayTarget(false);
            SetInfoContent(null);
        }
    }

    private void RefreshOpenContent()
    {
        if (IsRetired) return;
        var detailsState = viewModel.VideoDetails;
        if (detailsState.Details is { } details)
        {
            SetInfoContent(details);
        }
        else if (detailsState.IsLoading)
        {
            PlayerInfoTitleLabel.SetText(viewModel.CurrentVideo?.Title ?? "Video details");
            PlayerInfoChannelLabel.SetText(viewModel.CurrentVideo?.DisplayChannelName ?? string.Empty);
            UpdateChannelButtonState();
            PlayerInfoLoadingSpinner.SetVisible(true);
            PlayerInfoStatusLabel.SetVisible(false);
            PlayerInfoDescriptionScroller.SetVisible(false);
            ClearMetadataSections();
        }
        else if (!string.IsNullOrWhiteSpace(detailsState.Error))
        {
            PlayerInfoTitleLabel.SetText(viewModel.CurrentVideo?.Title ?? "Video details");
            PlayerInfoChannelLabel.SetText(viewModel.CurrentVideo?.DisplayChannelName ?? string.Empty);
            UpdateChannelButtonState();
            ShowError(detailsState.Error);
        }
        else
        {
            SetInfoContent(null);
        }
    }

    public void UpdatePointer(double x, double y, double width, double height, bool hasMedia)
    {
        _cue?.UpdatePointer(x, y, width, height, hasMedia && !IsOpen);
    }

    public void ClearPointer()
    {
        _cue?.ClearPointer();
    }

    private void OnBackdropClicked()
    {
        viewModel.SetInfoPanelOpen(false);
    }

    private void OnCloseButtonClicked()
    {
        viewModel.SetInfoPanelOpen(false);
    }

    private void OnCueButtonClicked()
    {
        viewModel.SetInfoPanelOpen(true);
    }

    private void OnChannelButtonClicked()
    {
        var channels = GetEffectiveChannels();
        if (channels.Count > 1)
        {
            _channelPicker ??= new ChannelPickerPopover(
                Context,
                thumbnails,
                ch =>
                {
                    viewModel.SetInfoPanelOpen(false);
                    navigation.NavigateToChannel(ch.Url, ch.Name);
                });
            _channelPicker.Show(PlayerInfoChannelButton, channels);
            return;
        }

        var channelUrl = viewModel.CurrentVideo?.ChannelUrl;
        var channelName = viewModel.CurrentVideo?.ChannelName ?? string.Empty;
        if (!VideoChannel.IsNavigableUrl(channelUrl)) return;
        viewModel.SetInfoPanelOpen(false);
        navigation.NavigateToChannel(channelUrl!, channelName);
    }

    private void OnRevealerChildRevealed()
    {
        if (PlayerInfoRevealer is { ChildRevealed: false, RevealChild: false })
            PlayerInfoRevealer.SetVisible(false);
    }

    private void ShowError(string error)
    {
        PlayerInfoLoadingSpinner.SetVisible(false);
        PlayerInfoStatusLabel.SetText(error);
        PlayerInfoStatusLabel.SetVisible(true);
        PlayerInfoDescriptionScroller.SetVisible(false);
        ClearMetadataSections();
    }

    private void SetInfoContent(YouTubeVideoDetails? details)
    {
        CancelAndClearMetadataAssets();
        PlayerInfoLoadingSpinner.SetVisible(false);

        PlayerInfoTitleLabel.SetText(details?.Title ?? viewModel.CurrentVideo?.Title ?? "Video details");
        PlayerInfoChannelLabel.SetText(FormatChannelSubtitle(details));
        UpdateChannelButtonState();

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

    private IReadOnlyList<VideoChannel> GetEffectiveChannels()
    {
        return viewModel.CurrentVideo is { Channels.Count: > 0 } video ? video.Channels : [];
    }

    private void UpdateChannelButtonState()
    {
        var channels = GetEffectiveChannels();
        var isMulti = channels.Count > 1;
        var channelUrl = viewModel.CurrentVideo?.ChannelUrl;
        PlayerInfoChannelChevron.Visible = isMulti;
        PlayerInfoChannelButton.TooltipText = isMulti ? "Show channels" : "Open channel";
        PlayerInfoChannelButton.Sensitive = isMulti || VideoChannel.IsNavigableUrl(channelUrl);
    }

    private string FormatChannelSubtitle(YouTubeVideoDetails? details)
    {
        var video = viewModel.CurrentVideo;
        if (video is null) return string.Empty;

        var channels = GetEffectiveChannels();
        var name = video.DisplayChannelName;
        if (channels.Count > 1)
            return name;

        if (string.IsNullOrWhiteSpace(name))
            return string.Empty;

        if (string.IsNullOrWhiteSpace(details?.ChannelHandle) ||
            !string.Equals(details.ChannelName, video.ChannelName, StringComparison.OrdinalIgnoreCase))
            return name;

        var handle = details.ChannelHandle.StartsWith('@')
            ? details.ChannelHandle
            : $"@{details.ChannelHandle}";
        return !string.Equals(name, handle, StringComparison.OrdinalIgnoreCase)
            ? $"{name} · {handle}"
            : name;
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
        Texture? texture;
        try
        {
            texture = await ImagePixbufLoader.LoadTextureAsync(thumbnails, imageUrl, width * 2, height * 2, ct)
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

        if (texture is null)
            return;

        ViewAsync.Post(() =>
        {
            if (IsRetired || ct.IsCancellationRequested)
            {
                texture.Dispose();
                return;
            }

            _loadedTextures.Add(texture);
            var picture = Picture.NewForPaintable(texture);
            picture.ContentFit = ContentFit.Cover;
            picture.CanShrink = true;
            picture.WidthRequest = width;
            picture.HeightRequest = height;
            artFrame.SetChild(picture);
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