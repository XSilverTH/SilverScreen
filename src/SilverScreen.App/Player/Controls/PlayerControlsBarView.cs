using System.Globalization;
using Giral;
using Gtk;
using Serilog;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Player;

namespace SilverScreen.Player.Controls;

public sealed record QualitySelectionOption(string Quality, bool IsOffline);

/// <summary>
///     Encapsulates the bottom controls bar, declaratively composing <see cref="PlayerReactionsView" />
///     and <see cref="PlayerTimelineView" />, with volume/settings popovers and subtitle controls.
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerControlsBarView(
    INavigationService navigation,
    IPreferencesService preferences,
    LibMpvPlayer player,
    IYouTubeMediaResolver mediaResolver)
    : View<Box>
{
    private const double SpeedStep = 0.25;
    private const double MinSpeed = 0.25;
    private const double MaxSpeed = 4.0;

    private static readonly string[] DefaultQualities =
    [
        .. VideoQualities.All
            .Where(static quality => quality == VideoQuality.Best || quality.GetTargetHeight() is <= 1080)
            .Select(static quality => quality.ToPersistedString())
    ];

    private static readonly ILogger Logger = Log.ForContext<PlayerControlsBarView>();

    private readonly List<QualitySelectionOption> _qualityOptions = [new("Best", false)];

    private string? _channelUrl;
    private string? _currentLocalLabel;
    private bool _currentQualityIsLocal;
    private string? _currentQualityVideoId;
    private (bool Visible, bool CanPrevious, bool CanNext, bool IsQueueOpen)? _lastQueueControls;
    private double _lastSpeed = double.NaN;
    private double _lastVolume = double.NaN;
    private string? _lastVolumeIcon;
    private ScopedOperation<QualityLoadRequest, QualityLoadResult>? _qualityLoadOp;
    private PlayerSubtitleController? _subtitleController;
    private bool _suppressQualityNotification;
    private bool _suppressSpeedNotification;
    private bool _suppressVolumeNotification;

    public PlayerTimelineView? Timeline => PlayerTimelineHost.MountedView as PlayerTimelineView;
    public bool IsPopoverOpen => PlayerVolumePopover.GetVisible() || PlayerSettingsPopover.GetVisible();
    public bool IsQueueActive => PlayerQueueButton.Active;

    public event EventHandler<bool>? QueueToggled;
    public event EventHandler<double>? VolumeChanged;
    public event EventHandler<double>? SpeedChanged;
    public event EventHandler<QualitySelectionOption>? QualityOptionSelected;

    protected override void OnInitialized()
    {
        _subtitleController = new PlayerSubtitleController(
            Lifetime,
            preferences,
            PlayerSubtitleDropdown,
            PlayerSubtitleModel,
            PlayerSubtitleButton,
            player.SelectSubtitleTrack);

        _qualityLoadOp = ViewAsync.LatestWins<QualityLoadRequest, QualityLoadResult>(
            async (req, ct) =>
            {
                var tracks = await mediaResolver.GetQualityTracksAsync(req.VideoId, ct).ConfigureAwait(false);
                return new QualityLoadResult(tracks, req.TargetQuality, req.LocalEntry, req.IsPlayingLocal);
            },
            result => ApplyQualityTracks(result.Tracks, result.TargetQuality, result.LocalEntry, result.IsPlayingLocal),
            onError: ex => Logger.Debug(ex, "Failed to fetch quality tracks"));

        Lifetime.OnRetire(() =>
        {
            QueueToggled = null;
            VolumeChanged = null;
            SpeedChanged = null;
            QualityOptionSelected = null;
        });
    }

    public void UpdateSubtitleTracks(IReadOnlyList<LibMpvSubtitleTrack> tracks, bool suppress = false)
    {
        _subtitleController?.UpdateTracks(tracks, suppress);
    }

    public string ShowPreferredSubtitle()
    {
        return _subtitleController?.ShowPreferredSubtitle() ?? string.Empty;
    }

    public void ToggleQueue()
    {
        PlayerQueueButton.Active = !PlayerQueueButton.Active;
    }

    public void SetQueueActive(bool active)
    {
        PlayerQueueButton.Active = active;
    }

    public void SetMetadata(string title, string channelName, string? channelUrl)
    {
        _channelUrl = channelUrl;
        PlayerTitleLabel.SetText(string.IsNullOrWhiteSpace(title) ? "Nothing playing" : title);
        PlayerChannelLabel.SetText(string.IsNullOrWhiteSpace(channelName)
            ? "Choose a video to preview the embedded player."
            : channelName);
        PlayerChannelButton.Sensitive = !string.IsNullOrWhiteSpace(channelUrl);
    }

    public void SetQueueControls(bool visible, bool canPrevious, bool canNext, bool isQueueOpen)
    {
        var next = (visible, canPrevious, canNext, isQueueOpen);
        if (_lastQueueControls == next && PlayerQueueButton.Active == isQueueOpen) return;
        _lastQueueControls = next;
        PlayerQueueControls.SetVisible(visible);
        PlayerPreviousQueueButton.Sensitive = canPrevious;
        PlayerNextQueueButton.Sensitive = canNext;
        if (PlayerQueueButton.Active != isQueueOpen)
            PlayerQueueButton.Active = isQueueOpen;
    }

    public void SetVolume(double volume)
    {
        if (_lastVolume.Equals(volume)) return;
        _lastVolume = volume;
        _suppressVolumeNotification = true;
        PlayerVolumeScale.SetValue(volume);
        _suppressVolumeNotification = false;
        UpdateVolumeIcon(volume);
    }

    public void SetSpeed(double speed)
    {
        if (_lastSpeed.Equals(speed)) return;
        _lastSpeed = speed;
        _suppressSpeedNotification = true;
        PlayerSpeedScale.SetValue(speed);
        PlayerSpeedLabel.SetText($"{speed.ToString("0.##", CultureInfo.InvariantCulture)}×");
        _suppressSpeedNotification = false;
    }

    public void LoadQualityTracks(
        string videoId,
        string targetQuality,
        LibraryEntry? localEntry = null,
        bool isPlayingLocal = false)
    {
        var localLabel = localEntry?.QualityLabel;
        if (string.Equals(_currentQualityVideoId, videoId, StringComparison.Ordinal) &&
            _currentQualityIsLocal == isPlayingLocal &&
            string.Equals(_currentLocalLabel, localLabel, StringComparison.Ordinal))
            return;

        _currentQualityVideoId = videoId;
        _currentQualityIsLocal = isPlayingLocal;
        _currentLocalLabel = localLabel;

        if (localEntry is not null)
            ApplyQualityTracks([], targetQuality, localEntry, isPlayingLocal);

        if (!PlaybackRequest.LooksLikeYouTubeVideoId(videoId))
        {
            if (localEntry is null)
                ApplyQualityTracks([], targetQuality, null, false);
            return;
        }

        _qualityLoadOp?.Trigger(new QualityLoadRequest(videoId, targetQuality, localEntry, isPlayingLocal));
    }

    private void ApplyQualityTracks(
        IReadOnlyList<string> tracks,
        string targetQuality,
        LibraryEntry? localEntry,
        bool isPlayingLocal)
    {
        _suppressQualityNotification = true;
        _qualityOptions.Clear();
        var displayLabels = new List<string>();

        if (localEntry is not null)
        {
            var offlineQuality = localEntry.MediaMode == DownloadMediaMode.AudioOnly
                ? "Audio"
                : localEntry.QualityLabel;
            _qualityOptions.Add(new QualitySelectionOption(offlineQuality, true));
            displayLabels.Add($"{offlineQuality} (Offline)");

            if (tracks.Count > 0)
            {
                _qualityOptions.Add(new QualitySelectionOption("Best", false));
                displayLabels.Add("Best (Online)");
                foreach (var q in tracks)
                {
                    if (_qualityOptions.Any(o =>
                            !o.IsOffline && string.Equals(o.Quality, q, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    _qualityOptions.Add(new QualitySelectionOption(q, false));
                    displayLabels.Add($"{q} (Online)");
                }
            }
        }
        else
        {
            _qualityOptions.Add(new QualitySelectionOption("Best", false));
            displayLabels.Add("Best");
            var list = tracks.Count > 0 ? tracks : DefaultQualities.Skip(1);
            foreach (var q in list)
            {
                if (_qualityOptions.Any(o => string.Equals(o.Quality, q, StringComparison.OrdinalIgnoreCase)))
                    continue;
                _qualityOptions.Add(new QualitySelectionOption(q, false));
                displayLabels.Add(q);
            }
        }

        PlayerQualityModel.Splice(0, PlayerQualityModel.GetNItems(), [.. displayLabels]);

        var selectedIndex = isPlayingLocal && localEntry is not null
            ? 0
            : _qualityOptions.FindIndex(o =>
                !o.IsOffline && string.Equals(o.Quality, targetQuality, StringComparison.OrdinalIgnoreCase));
        PlayerQualityDropdown.SetSelected((uint)Math.Max(0, selectedIndex));
        _suppressQualityNotification = false;
    }

    private void UpdateVolumeIcon(double volume)
    {
        var icon = volume switch
        {
            <= 0 => "audio-volume-muted-symbolic",
            < 33 => "audio-volume-low-symbolic",
            < 66 => "audio-volume-medium-symbolic",
            _ => "audio-volume-high-symbolic"
        };
        if (string.Equals(_lastVolumeIcon, icon, StringComparison.Ordinal)) return;
        _lastVolumeIcon = icon;
        PlayerVolumeButton.SetIconName(icon);
    }

    private void OnChannelButtonClicked()
    {
        if (!string.IsNullOrWhiteSpace(_channelUrl))
            navigation.NavigateToChannel(_channelUrl, PlayerChannelLabel.GetText());
    }

    private void OnQueueButtonToggled()
    {
        var active = PlayerQueueButton.Active;
        if (_lastQueueControls is { } prev)
            _lastQueueControls = prev with { IsQueueOpen = active };
        QueueToggled?.Invoke(this, active);
    }

    private void OnSubtitleDropdownSelected()
    {
        _subtitleController?.OnSelectionChanged();
    }

    private void OnVolumeScaleValueChanged()
    {
        var volume = PlayerVolumeScale.GetValue();
        _lastVolume = volume;
        UpdateVolumeIcon(volume);
        if (!_suppressVolumeNotification) VolumeChanged?.Invoke(this, volume);
    }

    internal static double SnapSpeed(double speed)
    {
        if (!double.IsFinite(speed)) return 1.0;
        var snapped = Math.Round(speed / SpeedStep, MidpointRounding.AwayFromZero) * SpeedStep;
        return Math.Clamp(snapped, MinSpeed, MaxSpeed);
    }

    private void OnSpeedScaleValueChanged()
    {
        var rawSpeed = PlayerSpeedScale.GetValue();
        if (_suppressSpeedNotification)
        {
            _lastSpeed = rawSpeed;
            PlayerSpeedLabel.SetText($"{rawSpeed.ToString("0.##", CultureInfo.InvariantCulture)}×");
            return;
        }

        var previousSpeed = _lastSpeed;
        var speed = SnapSpeed(rawSpeed);
        if (Math.Abs(rawSpeed - speed) > 1e-6)
        {
            _suppressSpeedNotification = true;
            PlayerSpeedScale.SetValue(speed);
            _suppressSpeedNotification = false;
        }

        _lastSpeed = speed;
        PlayerSpeedLabel.SetText($"{speed.ToString("0.##", CultureInfo.InvariantCulture)}×");
        if (!previousSpeed.Equals(speed))
            SpeedChanged?.Invoke(this, speed);
    }

    private void OnQualityDropdownSelected()
    {
        if (_suppressQualityNotification) return;
        var selected = (int)PlayerQualityDropdown.GetSelected();
        if (selected < 0 || selected >= _qualityOptions.Count) return;

        QualityOptionSelected?.Invoke(this, _qualityOptions[selected]);
    }

    private sealed record QualityLoadRequest(
        string VideoId,
        string TargetQuality,
        LibraryEntry? LocalEntry,
        bool IsPlayingLocal);

    private sealed record QualityLoadResult(
        IReadOnlyList<string> Tracks,
        string TargetQuality,
        LibraryEntry? LocalEntry,
        bool IsPlayingLocal);
}