using System.Globalization;
using Giral;
using Gtk;
using SilverScreen.Browsing.Components;
using SilverScreen.Common;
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
    private string? _currentVideoId;
    private string? _lastVolumeIcon;
    private bool _suppressAudioTrackNotification;
    private bool _suppressQualityNotification;
    private bool _suppressQueueNotification;
    private bool _suppressSpeedNotification;
    private bool _suppressSubtitleNotification;
    private bool _suppressVolumeNotification;
    private IReadOnlyList<MpvAudioTrack> _audioTracks = [];
    private IReadOnlyList<MpvSubtitleTrack> _tracks = [];

    public PlayerTimelineView? Timeline => PlayerTimelineHost.MountedView as PlayerTimelineView;

    public bool IsPopoverOpen =>
        PlayerVolumePopover.GetVisible() ||
        PlayerSettingsPopover.GetVisible() ||
        (_channelPicker?.IsOpen ?? false);

    protected override void OnInitialized()
    {
        ConfigureQualityDropdownFactory();
        ConfigureAudioTrackDropdownFactory();
        ConfigureSubtitleDropdownFactory();

        var bindings = ViewBindings.For(viewModel);
        bindings.Observe(static vm => vm.CurrentVideo, _ => ApplyMetadata());
        bindings.Observe(static vm => vm.VideoDetails, _ => ApplyMetadata());
        bindings.Observe(static vm => vm.Live, _ => ApplyLiveViewers());
        bindings.Observe(static vm => vm.Error, _ => ApplyMetadata());
        bindings.Observe(static vm => vm.IsOfflineMode, _ => ApplyOfflineMode());
        bindings.Observe(static vm => vm.Queue, ApplyQueueControls);
        bindings.Observe(static vm => vm.Audio, ApplyAudio);
        bindings.Observe(static vm => vm.Speed, ApplySpeed);
        bindings.Observe(static vm => vm.AudioTracks, ApplyAudioTracks);
        bindings.Observe(static vm => vm.SubtitleTracks, ApplySubtitleTracks);
        bindings.Observe(static vm => vm.QualityOptions, _ => ApplyQualityOptions());
        bindings.Observe(static vm => vm.SelectedQualityIndex, _ => ApplySelectedQualityIndex());

        ApplyOfflineMode();
        ApplyLiveViewers();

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
            if (!string.Equals(_currentVideoId, video.Id, StringComparison.Ordinal))
                _channelPicker?.Dismiss();
            _currentVideoId = video.Id;

            var channels = video.Channels.Count > 0
                ? (IReadOnlyList<VideoChannel>)video.Channels
                : [];
            var isMulti = channels.Count > 1;

            _channels = channels;
            _channelUrl = video.ChannelUrl;
            var displayChannel = video.DisplayChannelName;

            PlayerTitleLabel.SetText(string.IsNullOrWhiteSpace(video.Title) ? "Nothing playing" : video.Title);
            PlayerChannelLabel.SetText(string.IsNullOrWhiteSpace(displayChannel)
                ? "Choose a video to preview the embedded player."
                : displayChannel);
            PlayerChannelChevron.Visible = isMulti && !viewModel.IsOfflineMode;
            PlayerChannelButton.TooltipText = viewModel.IsOfflineMode
                ? null
                : isMulti
                    ? "Show channels"
                    : "Open channel";
            PlayerChannelButton.Sensitive = !viewModel.IsOfflineMode && (isMulti || VideoChannel.IsNavigableUrl(_channelUrl));
        }
        else
        {
            _channelPicker?.Dismiss();
            _currentVideoId = null;
            _channels = [];
            _channelUrl = null;
            PlayerTitleLabel.SetText("Nothing playing");
            PlayerChannelLabel.SetText("Choose a video to preview the embedded player.");
            PlayerChannelChevron.Visible = false;
            PlayerChannelButton.TooltipText = "Open channel";
            PlayerChannelButton.Sensitive = false;
        }
        ApplyLiveViewers();
    }

    private void ApplyLiveViewers()
    {
        var live = viewModel.Live;
        var show = viewModel.Error is null &&
                   (live.IsLive || live.IsUpcoming) &&
                   live.ConcurrentViewers is { } viewers and >= 0;
        PlayerLiveViewersBox.Visible = show;
        if (show)
            PlayerLiveViewersLabel.SetText(PresentationFormatting.FormatCompactNumber(live.ConcurrentViewers!.Value));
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
        Suppress(ref _suppressQueueNotification, () => PlayerQueueButton.Active = queue.IsSidebarOpen);
    }

    private void ApplyAudio(PlayerAudioState audio)
    {
        Suppress(ref _suppressVolumeNotification, () =>
        {
            if (Math.Abs(PlayerVolumeScale.GetValue() - audio.Volume) > 0.01)
                PlayerVolumeScale.SetValue(audio.Volume);
        });

        var pct = Math.Clamp((int)Math.Round(audio.Volume), 0, 100);
        PlayerVolumeValueLabel.SetText(audio.IsMuted ? "Muted" : $"{pct}%");

        var icon = PlayerOsdState.GetVolumeIcon(audio.Volume, audio.IsMuted);
        if (string.Equals(_lastVolumeIcon, icon, StringComparison.Ordinal)) return;

        _lastVolumeIcon = icon;
        PlayerVolumeButton.SetIconName(icon);
        PlayerMuteToggleButton.SetIconName(icon);
    }

    private void ApplySpeed(double speed)
    {
        Suppress(ref _suppressSpeedNotification, () =>
        {
            if (Math.Abs(PlayerSpeedScale.GetValue() - speed) > 1e-6)
                PlayerSpeedScale.SetValue(speed);
            PlayerSpeedLabel.SetText($"{speed.ToString("0.##", CultureInfo.InvariantCulture)}×");
        });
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
        downloadedIcon.SetPixelSize(14);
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

    private void ApplyOfflineMode()
    {
        PlayerReactionsHost.Visible = !viewModel.IsOfflineMode;
        ApplyMetadata();
    }

    private void ConfigureAudioTrackDropdownFactory()
    {
        var factory = SignalListItemFactory.New();
        factory.OnSetup += OnAudioTrackItemSetup;
        factory.OnBind += OnAudioTrackItemBind;
        PlayerAudioTrackDropdown.SetFactory(factory);
    }

    private static void OnAudioTrackItemSetup(object? sender, SignalListItemFactory.SetupSignalArgs args)
    {
        if (args.Object is not ListItem listItem)
            return;

        var row = Box.New(Orientation.Horizontal, 6);
        row.SetValign(Align.Center);

        var downloadedIcon = Image.NewFromIconName("folder-download-symbolic");
        downloadedIcon.SetPixelSize(14);
        downloadedIcon.SetValign(Align.Center);
        downloadedIcon.AccessibleRole = AccessibleRole.Presentation;
        downloadedIcon.SetVisible(false);

        var label = Label.New(string.Empty);
        label.SetXalign(0);
        label.SetEllipsize(Pango.EllipsizeMode.End);

        var autoDubIcon = Image.NewFromIconName("audio-auto-dub-symbolic");
        autoDubIcon.SetPixelSize(14);
        autoDubIcon.SetValign(Align.Center);
        autoDubIcon.SetTooltipText("Auto-dubbed");
        autoDubIcon.AddCssClass("dimmed");
        autoDubIcon.AccessibleRole = AccessibleRole.Presentation;
        autoDubIcon.SetVisible(false);

        row.Append(downloadedIcon);
        row.Append(label);
        row.Append(autoDubIcon);
        listItem.SetChild(row);
    }

    private void OnAudioTrackItemBind(object? sender, SignalListItemFactory.BindSignalArgs args)
    {
        if (args.Object is not ListItem listItem ||
            listItem.GetChild() is not Box row ||
            row.GetFirstChild() is not Image downloadedIcon ||
            downloadedIcon.GetNextSibling() is not Label label ||
            row.GetLastChild() is not Image autoDubIcon)
            return;

        var text = (listItem.GetItem() as StringObject)?.GetString() ?? string.Empty;
        var position = listItem.GetPosition();
        var track = position < (uint)_audioTracks.Count ? _audioTracks[(int)position] : null;
        var isAutoDubbed = track?.IsAutoDubbed == true;
        var isOffline = track?.IsOffline == true;

        label.SetLabel(text);
        downloadedIcon.SetVisible(isOffline);
        autoDubIcon.SetVisible(isAutoDubbed);
        listItem.SetAccessibleLabel(isOffline ? $"{text} (Downloaded)" : isAutoDubbed ? $"{text} (Auto-dubbed)" : text);
    }

    private void ConfigureSubtitleDropdownFactory()
    {
        var factory = SignalListItemFactory.New();
        factory.OnSetup += OnSubtitleItemSetup;
        factory.OnBind += OnSubtitleItemBind;
        PlayerSubtitleDropdown.SetFactory(factory);
    }

    private static void OnSubtitleItemSetup(object? sender, SignalListItemFactory.SetupSignalArgs args)
    {
        if (args.Object is not ListItem listItem)
            return;

        var row = Box.New(Orientation.Horizontal, 6);
        row.SetValign(Align.Center);

        var downloadedIcon = Image.NewFromIconName("folder-download-symbolic");
        downloadedIcon.SetPixelSize(14);
        downloadedIcon.SetValign(Align.Center);
        downloadedIcon.AccessibleRole = AccessibleRole.Presentation;
        downloadedIcon.SetVisible(false);

        var label = Label.New(string.Empty);
        label.SetXalign(0);
        label.SetEllipsize(Pango.EllipsizeMode.End);

        row.Append(downloadedIcon);
        row.Append(label);
        listItem.SetChild(row);
    }

    private void OnSubtitleItemBind(object? sender, SignalListItemFactory.BindSignalArgs args)
    {
        if (args.Object is not ListItem listItem ||
            listItem.GetChild() is not Box row ||
            row.GetFirstChild() is not Image downloadedIcon ||
            row.GetLastChild() is not Label label)
            return;

        var text = (listItem.GetItem() as StringObject)?.GetString() ?? string.Empty;
        var position = listItem.GetPosition();
        // Position 0 is "Off"; tracks start at index 1
        var trackIndex = (int)position - 1;
        var isOffline = trackIndex >= 0 && trackIndex < _tracks.Count && _tracks[trackIndex].IsOffline;

        label.SetLabel(text);
        downloadedIcon.SetVisible(isOffline);
        listItem.SetAccessibleLabel(isOffline ? $"{text} (Downloaded)" : text);
    }

    private void ApplyAudioTracks(IReadOnlyList<MpvAudioTrack> tracks)
    {
        var labelsChanged = _audioTracks.Count != tracks.Count ||
                            _audioTracks.Where((t, i) =>
                                    !string.Equals(t.Label, tracks[i].Label, StringComparison.Ordinal) ||
                                    t.IsAutoDubbed != tracks[i].IsAutoDubbed)
                                .Any();
        _audioTracks = tracks;

        var hasMultiple = tracks.Count > 1;
        PlayerAudioTrackRow.SetVisible(hasMultiple);
        if (!hasMultiple)
            return;

        uint selected = 0;
        for (var i = 0; i < tracks.Count; i++)
        {
            if (tracks[i].IsSelected)
            {
                selected = (uint)i;
                break;
            }
        }

        Suppress(ref _suppressAudioTrackNotification, () =>
        {
            if (labelsChanged)
            {
                var labels = tracks.Select(static t => t.Label).ToArray();
                PlayerAudioTrackModel.Splice(0, PlayerAudioTrackModel.GetNItems(), labels);
            }

            if (PlayerAudioTrackDropdown.GetSelected() != selected)
                PlayerAudioTrackDropdown.SetSelected(selected);
        });
    }

    private void ApplyQualityOptions()
    {
        Suppress(ref _suppressQualityNotification, () =>
        {
            var labels = viewModel.QualityOptions.Select(static o => o.Label).ToArray();
            PlayerQualityModel.Splice(0, PlayerQualityModel.GetNItems(), labels);
            ApplySelectedQualityIndexCore();
        });
    }

    private void ApplySelectedQualityIndex()
    {
        Suppress(ref _suppressQualityNotification, ApplySelectedQualityIndexCore);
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

        Suppress(ref _suppressSubtitleNotification, () =>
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
        });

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

    private void OnAudioTrackDropdownSelected()
    {
        if (_suppressAudioTrackNotification || _audioTracks.Count <= 1) return;
        var selected = (int)PlayerAudioTrackDropdown.GetSelected();
        if (selected >= 0 && selected < _audioTracks.Count)
            viewModel.SelectAudioTrack(_audioTracks[selected].Id);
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
            Suppress(ref _suppressSpeedNotification, () => PlayerSpeedScale.SetValue(snapped));

        viewModel.SetSpeed(snapped);
    }

    private static void Suppress(ref bool flag, Action action)
    {
        flag = true;
        try
        {
            action();
        }
        finally
        {
            flag = false;
        }
    }

    private void OnQualityDropdownSelected()
    {
        if (_suppressQualityNotification) return;
        var selected = (int)PlayerQualityDropdown.GetSelected();
        if (selected >= 0 && selected < viewModel.QualityOptions.Count)
            viewModel.SelectQuality(viewModel.QualityOptions[selected]);
    }
}