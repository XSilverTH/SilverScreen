using System.Globalization;
using Giral;
using Gtk;
using SilverScreen.Browsing.Components;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Player;

namespace SilverScreen.Player.Controls;

/// <summary>
///     Bottom controls bar reactively bound to <see cref="PlayerViewModel" />,
///     declaratively composing <see cref="PlayerReactionsView" /> and <see cref="PlayerTimelineView" />.
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerControlsBarView(
    PlayerViewModel viewModel,
    INavigationService navigation,
    IPreferencesService preferences,
    IThumbnailService thumbnails)
    : View<Box>
{
    private const double SpeedStep = 0.25;
    private const double MinSpeed = 0.25;
    private const double MaxSpeed = 4.0;

    private ChannelPickerPopover? _channelPicker;
    private string? _channelUrl;
    private IReadOnlyList<VideoChannel> _channels = [];
    private string? _lastVolumeIcon;
    private bool _suppressQualityNotification;
    private bool _suppressQueueNotification;
    private bool _suppressSpeedNotification;
    private bool _suppressSubtitleNotification;
    private bool _suppressVolumeNotification;
    private IReadOnlyList<MpvSubtitleTrack> _tracks = [];

    public PlayerTimelineView? Timeline => PlayerTimelineHost.MountedView as PlayerTimelineView;

    public bool IsPopoverOpen =>
        PlayerVolumePopover.GetVisible() ||
        PlayerSettingsPopover.GetVisible() ||
        (_channelPicker?.IsOpen ?? false);

    protected override void OnInitialized()
    {
        ConfigureQualityDropdownFactory();

        var bindings = ViewBindings.For(viewModel);
        bindings.Observe(static vm => vm.CurrentVideo, _ => ApplyMetadata());
        bindings.Observe(static vm => vm.VideoDetails, _ => ApplyMetadata());
        bindings.Observe(static vm => vm.Error, _ => ApplyMetadata());
        bindings.Observe(static vm => vm.Queue, ApplyQueueControls);
        bindings.Observe(static vm => vm.Audio, ApplyAudio);
        bindings.Observe(static vm => vm.Speed, ApplySpeed);
        bindings.Observe(static vm => vm.SubtitleTracks, ApplySubtitleTracks);
        bindings.Observe(static vm => vm.QualityOptions, _ => ApplyQualityOptions());
        bindings.Observe(static vm => vm.SelectedQualityIndex, _ => ApplySelectedQualityIndex());

        EventHandler<AppPreferences> onPrefsChanged = (_, _) => ViewAsync.Post(UpdateSubtitleButton);
        preferences.PreferencesChanged += onPrefsChanged;
        Lifetime.OnRetire(() =>
        {
            preferences.PreferencesChanged -= onPrefsChanged;
            _channelPicker?.Dispose();
            _channelPicker = null;
        });
    }

    internal static double SnapSpeed(double speed)
    {
        if (!double.IsFinite(speed)) return 1.0;
        var snapped = Math.Round(speed / SpeedStep, MidpointRounding.AwayFromZero) * SpeedStep;
        return Math.Clamp(snapped, MinSpeed, MaxSpeed);
    }

    private void ApplyMetadata()
    {
        if (viewModel.Error is { } error)
        {
            _channelPicker?.Dismiss();
            _channels = [];
            _channelUrl = null;
            PlayerTitleLabel.SetText(error.Info.Title);
            PlayerChannelLabel.SetText(error.Info.Message);
            PlayerChannelChevron.Visible = false;
            PlayerChannelButton.Sensitive = false;
            PlayerChannelButton.TooltipText = "Open channel";
            return;
        }

        if (viewModel.CurrentVideo is { } video)
        {
            var details = viewModel.VideoDetails.Details;
            var channels = details?.Channels is { Count: > 0 } detailChannels
                ? detailChannels
                : video.Channels.Count > 0
                    ? (IReadOnlyList<VideoChannel>)video.Channels
                    : [];
            var isMulti = channels.Count > 1;

            _channels = channels;
            _channelUrl = VideoChannel.IsNavigableUrl(details?.ChannelUrl)
                ? details!.ChannelUrl
                : video.ChannelUrl;

            var displayChannel = VideoChannel.FormatDisplayName(
                channels,
                string.IsNullOrWhiteSpace(video.ChannelName)
                    ? details?.ChannelName ?? string.Empty
                    : video.ChannelName);

            PlayerTitleLabel.SetText(string.IsNullOrWhiteSpace(video.Title) ? "Nothing playing" : video.Title);
            PlayerChannelLabel.SetText(string.IsNullOrWhiteSpace(displayChannel)
                ? "Choose a video to preview the embedded player."
                : displayChannel);
            PlayerChannelChevron.Visible = isMulti;
            PlayerChannelButton.TooltipText = isMulti ? "Show channels" : "Open channel";
            PlayerChannelButton.Sensitive = isMulti || VideoChannel.IsNavigableUrl(_channelUrl);
        }
        else
        {
            _channelPicker?.Dismiss();
            _channels = [];
            _channelUrl = null;
            PlayerTitleLabel.SetText("Nothing playing");
            PlayerChannelLabel.SetText("Choose a video to preview the embedded player.");
            PlayerChannelChevron.Visible = false;
            PlayerChannelButton.TooltipText = "Open channel";
            PlayerChannelButton.Sensitive = false;
        }
    }

    private void ApplyQueueControls(PlayerQueueState queue)
    {
        var showNavigation = queue.HasMultiple;
        var showControls = showNavigation || queue.HasQueueItems;
        PlayerQueueControls.SetVisible(showControls);
        PlayerPreviousQueueButton.SetVisible(showNavigation);
        PlayerNextQueueButton.SetVisible(showNavigation);
        PlayerPreviousQueueButton.Sensitive = queue.CanGoPrevious;
        PlayerNextQueueButton.Sensitive = queue.CanGoNext;

        if (PlayerQueueButton.Active == queue.IsSidebarOpen) return;
        _suppressQueueNotification = true;
        try
        {
            PlayerQueueButton.Active = queue.IsSidebarOpen;
        }
        finally
        {
            _suppressQueueNotification = false;
        }
    }

    private void ApplyAudio(PlayerAudioState audio)
    {
        _suppressVolumeNotification = true;
        try
        {
            if (Math.Abs(PlayerVolumeScale.GetValue() - audio.Volume) > 0.01)
                PlayerVolumeScale.SetValue(audio.Volume);
        }
        finally
        {
            _suppressVolumeNotification = false;
        }

        var pct = Math.Clamp((int)Math.Round(audio.Volume), 0, 100);
        PlayerVolumeValueLabel.SetText(audio.IsMuted ? "Muted" : $"{pct}%");

        var icon = audio.IsMuted || audio.Volume <= 0
            ? "audio-volume-muted-symbolic"
            : audio.Volume switch
            {
                < 33 => "audio-volume-low-symbolic",
                < 66 => "audio-volume-medium-symbolic",
                _ => "audio-volume-high-symbolic"
            };
        if (string.Equals(_lastVolumeIcon, icon, StringComparison.Ordinal)) return;

        _lastVolumeIcon = icon;
        PlayerVolumeButton.SetIconName(icon);
        PlayerMuteToggleButton.SetIconName(icon);
    }

    private void ApplySpeed(double speed)
    {
        _suppressSpeedNotification = true;
        try
        {
            if (Math.Abs(PlayerSpeedScale.GetValue() - speed) > 1e-6)
                PlayerSpeedScale.SetValue(speed);
            PlayerSpeedLabel.SetText($"{speed.ToString("0.##", CultureInfo.InvariantCulture)}×");
        }
        finally
        {
            _suppressSpeedNotification = false;
        }
    }

    private void ConfigureQualityDropdownFactory()
    {
        var factory = SignalListItemFactory.New();
        factory.OnSetup += OnQualityItemSetup;
        factory.OnBind += OnQualityItemBind;
        PlayerQualityDropdown.SetFactory(factory);
    }

    private static void OnQualityItemSetup(object? sender, SignalListItemFactory.SetupSignalArgs args)
    {
        if (args.Object is not ListItem listItem)
            return;

        var row = Box.New(Orientation.Horizontal, 6);
        row.SetValign(Align.Center);

        var downloadedIcon = Image.NewFromIconName("folder-download-symbolic");
        downloadedIcon.SetPixelSize(16);
        downloadedIcon.SetValign(Align.Center);
        downloadedIcon.AccessibleRole = AccessibleRole.Presentation;
        downloadedIcon.SetVisible(false);

        var label = Label.New(string.Empty);
        label.SetXalign(0);

        row.Append(downloadedIcon);
        row.Append(label);
        listItem.SetChild(row);
    }

    private void OnQualityItemBind(object? sender, SignalListItemFactory.BindSignalArgs args)
    {
        if (args.Object is not ListItem listItem ||
            listItem.GetChild() is not Box row ||
            row.GetFirstChild() is not Image downloadedIcon ||
            row.GetLastChild() is not Label label)
            return;

        var text = (listItem.GetItem() as StringObject)?.GetString() ?? string.Empty;
        var position = listItem.GetPosition();
        var options = viewModel.QualityOptions;
        var isDownloaded = position < (uint)options.Count && options[(int)position].IsOffline;

        label.SetLabel(text);
        downloadedIcon.SetVisible(isDownloaded);
        listItem.SetAccessibleLabel(isDownloaded ? $"{text} (Downloaded)" : text);
    }

    private void ApplyQualityOptions()
    {
        _suppressQualityNotification = true;
        try
        {
            var labels = viewModel.QualityOptions.Select(static o => o.Label).ToArray();
            PlayerQualityModel.Splice(0, PlayerQualityModel.GetNItems(), labels);
            ApplySelectedQualityIndexCore();
        }
        finally
        {
            _suppressQualityNotification = false;
        }
    }

    private void ApplySelectedQualityIndex()
    {
        _suppressQualityNotification = true;
        try
        {
            ApplySelectedQualityIndexCore();
        }
        finally
        {
            _suppressQualityNotification = false;
        }
    }

    private void ApplySelectedQualityIndexCore()
    {
        var idx = viewModel.SelectedQualityIndex;
        if (idx >= 0 && idx < viewModel.QualityOptions.Count && PlayerQualityDropdown.GetSelected() != (uint)idx)
            PlayerQualityDropdown.SetSelected((uint)idx);
    }

    private void ApplySubtitleTracks(IReadOnlyList<MpvSubtitleTrack> tracks)
    {
        var labelsChanged = _tracks.Count != tracks.Count ||
                            _tracks.Where((t, i) =>
                                    t.Id != tracks[i].Id || !string.Equals(t.Label, tracks[i].Label,
                                        StringComparison.Ordinal))
                                .Any();
        _tracks = tracks;

        uint selected = 0;
        for (var i = 0; i < tracks.Count; i++)
            if (tracks[i].IsSelected)
            {
                selected = (uint)i + 1;
                break;
            }

        _suppressSubtitleNotification = true;
        try
        {
            if (labelsChanged)
            {
                var labels = new string[tracks.Count + 1];
                labels[0] = "Off";
                for (var i = 0; i < tracks.Count; i++)
                    labels[i + 1] = tracks[i].Label;
                PlayerSubtitleModel.Splice(0, PlayerSubtitleModel.GetNItems(), labels);
            }

            if (PlayerSubtitleDropdown.GetSelected() != selected)
                PlayerSubtitleDropdown.SetSelected(selected);
        }
        finally
        {
            _suppressSubtitleNotification = false;
        }

        UpdateSubtitleButton();
    }

    private void UpdateSubtitleButton()
    {
        var hasTracks = _tracks.Count > 0;
        PlayerSubtitleButton.Sensitive = hasTracks;
        if (!hasTracks)
        {
            PlayerSubtitleButton.SetTooltipText("No subtitles available");
            return;
        }

        var active = _tracks.FirstOrDefault(static t => t.IsSelected);
        var prefLang = preferences.GetPreferences().PreferredSubtitleLanguage;
        PlayerSubtitleButton.SetTooltipText(active is not null
            ? $"Turn off subtitles ({active.Label})"
            : string.IsNullOrWhiteSpace(prefLang)
                ? "Toggle subtitles"
                : $"Use preferred subtitles ({prefLang})");
    }

    private void OnChannelButtonClicked()
    {
        if (_channels.Count > 1)
        {
            _channelPicker ??= new ChannelPickerPopover(
                Context,
                thumbnails,
                ch => navigation.NavigateToChannel(ch.Url, ch.Name),
                PositionType.Top);
            _channelPicker.Show(PlayerChannelButton, _channels);
            return;
        }

        if (VideoChannel.IsNavigableUrl(_channelUrl))
            navigation.NavigateToChannel(_channelUrl!, PlayerChannelLabel.GetText());
    }

    private void OnQueueButtonToggled()
    {
        if (_suppressQueueNotification) return;
        viewModel.SetQueueOpen(PlayerQueueButton.Active);
    }

    private void OnSubtitleDropdownSelected()
    {
        if (_suppressSubtitleNotification || _tracks.Count == 0) return;
        var selected = (int)PlayerSubtitleDropdown.GetSelected();
        switch (selected)
        {
            case 0:
                viewModel.SelectSubtitleTrack(0);
                break;
            case > 0 when selected <= _tracks.Count:
                viewModel.SelectSubtitleTrack(_tracks[selected - 1].Id);
                break;
        }
    }

    private void OnVolumeScaleValueChanged()
    {
        if (_suppressVolumeNotification) return;
        viewModel.SetVolume(PlayerVolumeScale.GetValue());
    }

    private void OnSpeedScaleValueChanged()
    {
        if (_suppressSpeedNotification) return;
        var rawSpeed = PlayerSpeedScale.GetValue();
        var snapped = SnapSpeed(rawSpeed);
        if (Math.Abs(rawSpeed - snapped) > 1e-6)
        {
            _suppressSpeedNotification = true;
            try
            {
                PlayerSpeedScale.SetValue(snapped);
            }
            finally
            {
                _suppressSpeedNotification = false;
            }
        }

        viewModel.SetSpeed(snapped);
    }

    private void OnQualityDropdownSelected()
    {
        if (_suppressQualityNotification) return;
        var selected = (int)PlayerQualityDropdown.GetSelected();
        if (selected >= 0 && selected < viewModel.QualityOptions.Count)
            viewModel.SelectQuality(viewModel.QualityOptions[selected]);
    }
}