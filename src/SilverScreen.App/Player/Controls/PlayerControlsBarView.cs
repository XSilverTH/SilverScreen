using System.Globalization;
using Giral;
using Gtk;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Player;
using SilverScreen.Player.Timeline;

namespace SilverScreen.Player.Controls;

/// <summary>
///     Bottom controls bar reactively bound to <see cref="PlayerViewModel" />,
///     declaratively composing <see cref="PlayerReactionsView" /> and <see cref="PlayerTimelineView" />.
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerControlsBarView(
    PlayerViewModel viewModel,
    INavigationService navigation,
    IPreferencesService preferences)
    : View<Box>
{
    private const double SpeedStep = 0.25;
    private const double MinSpeed = 0.25;
    private const double MaxSpeed = 4.0;

    private string? _channelUrl;
    private string? _lastVolumeIcon;
    private bool _suppressQualityNotification;
    private bool _suppressQueueNotification;
    private bool _suppressSpeedNotification;
    private bool _suppressSubtitleNotification;
    private bool _suppressVolumeNotification;
    private IReadOnlyList<MpvSubtitleTrack> _tracks = [];

    public PlayerTimelineView? Timeline => PlayerTimelineHost.MountedView as PlayerTimelineView;
    public bool IsPopoverOpen => PlayerVolumePopover.GetVisible() || PlayerSettingsPopover.GetVisible();

    protected override void OnInitialized()
    {
        var bindings = ViewBindings.For(viewModel);
        bindings.Observe(static vm => vm.CurrentVideo, _ => ApplyMetadata());
        bindings.Observe(static vm => vm.Error, _ => ApplyMetadata());
        bindings.Observe(static vm => vm.Queue, ApplyQueueControls);
        bindings.Observe(static vm => vm.Audio, ApplyAudio);
        bindings.Observe(static vm => vm.Speed, ApplySpeed);
        bindings.Observe(static vm => vm.SubtitleTracks, ApplySubtitleTracks);
        bindings.Observe(static vm => vm.QualityOptions, _ => ApplyQualityOptions());
        bindings.Observe(static vm => vm.SelectedQualityIndex, _ => ApplySelectedQualityIndex());

        EventHandler<AppPreferences> onPrefsChanged = (_, _) => ViewAsync.Post(UpdateSubtitleButton);
        preferences.PreferencesChanged += onPrefsChanged;
        Lifetime.OnRetire(() => preferences.PreferencesChanged -= onPrefsChanged);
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
            _channelUrl = null;
            PlayerTitleLabel.SetText(error.Info.Title);
            PlayerChannelLabel.SetText(error.Info.Message);
            PlayerChannelButton.Sensitive = false;
            return;
        }

        if (viewModel.CurrentVideo is { } video)
        {
            _channelUrl = video.ChannelUrl;
            PlayerTitleLabel.SetText(string.IsNullOrWhiteSpace(video.Title) ? "Nothing playing" : video.Title);
            PlayerChannelLabel.SetText(string.IsNullOrWhiteSpace(video.ChannelName)
                ? "Choose a video to preview the embedded player."
                : video.ChannelName);
            PlayerChannelButton.Sensitive = !string.IsNullOrWhiteSpace(video.ChannelUrl);
        }
        else
        {
            _channelUrl = null;
            PlayerTitleLabel.SetText("Nothing playing");
            PlayerChannelLabel.SetText("Choose a video to preview the embedded player.");
            PlayerChannelButton.Sensitive = false;
        }
    }

    private void ApplyQueueControls(PlayerQueueState queue)
    {
        PlayerQueueControls.SetVisible(queue.HasMultiple);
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
        if (!string.Equals(_lastVolumeIcon, icon, StringComparison.Ordinal))
        {
            _lastVolumeIcon = icon;
            PlayerVolumeButton.SetIconName(icon);
            PlayerMuteToggleButton.SetIconName(icon);
        }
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
                                t.Id != tracks[i].Id || !string.Equals(t.Label, tracks[i].Label, StringComparison.Ordinal))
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
        if (!string.IsNullOrWhiteSpace(_channelUrl))
            navigation.NavigateToChannel(_channelUrl, PlayerChannelLabel.GetText());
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
        if (selected == 0)
            viewModel.SelectSubtitleTrack(0, savePreference: true);
        else if (selected > 0 && selected <= _tracks.Count)
            viewModel.SelectSubtitleTrack(_tracks[selected - 1].Id, savePreference: true);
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
