using System.Globalization;
using Giral;
using GObject;
using Gtk;
using SilverScreen.Core.Preferences;
using Object = GObject.Object;

namespace SilverScreen.Player.Osd;

public enum OsdActionKind
{
    None,
    PlayPause,
    Volume,
    Speed,
    Seek,
    SeekToBeginning,
    Subtitles,
    Queue,
    VideoInfo,
    Stats,
    Fullscreen,
    NextVideo,
    PreviousVideo,
    Resume,
    SkipSponsor
}

public sealed record OsdDisplayModel(string IconName, string Text);

/// <summary>
///     Pure OSD aggregation state: coalesces rapid key repeats (seek accumulation) into display models.
///     Composed by <see cref="PlayerOsdController" />.
/// </summary>
public class PlayerOsdState(
    uint aggregationWindowMilliseconds = PlayerOsdState.DefaultAggregationWindowMilliseconds,
    Func<long>? tickCountProvider = null)
{
    private const uint DefaultAggregationWindowMilliseconds = 600;
    public const uint DefaultHoldDurationMilliseconds = 700;

    private readonly Func<long> _getTickCount = tickCountProvider ?? (() => Environment.TickCount64);

    public OsdActionKind CurrentActionKind { get; private set; } = OsdActionKind.None;
    public int AccumulatedSeekDeltaSeconds { get; private set; }
    private long LastKeypressTimestamp { get; set; }
    public bool IsActive { get; private set; }

    public OsdDisplayModel ProcessSeek(int deltaSeconds)
    {
        var now = _getTickCount();
        if (CurrentActionKind == OsdActionKind.Seek && now - LastKeypressTimestamp <= aggregationWindowMilliseconds)
        {
            AccumulatedSeekDeltaSeconds += deltaSeconds;
        }
        else
        {
            CurrentActionKind = OsdActionKind.Seek;
            AccumulatedSeekDeltaSeconds = deltaSeconds;
        }

        LastKeypressTimestamp = now;
        IsActive = true;

        var icon = AccumulatedSeekDeltaSeconds >= 0
            ? "media-seek-forward-symbolic"
            : "media-seek-backward-symbolic";
        var text = FormatSeekDelta(AccumulatedSeekDeltaSeconds);

        return new OsdDisplayModel(icon, text);
    }

    public OsdDisplayModel ProcessVolume(double volume, bool isMuted)
    {
        RecordAction(OsdActionKind.Volume);
        var icon = GetVolumeIcon(volume, isMuted);
        var text = isMuted ? "Muted" : $"{Math.Clamp((int)Math.Round(volume), 0, 100)}%";
        return new OsdDisplayModel(icon, text);
    }

    public OsdDisplayModel ProcessPlayPause(bool isPaused)
    {
        RecordAction(OsdActionKind.PlayPause);
        var icon = isPaused ? "media-playback-pause-symbolic" : "media-playback-start-symbolic";
        var text = isPaused ? "Paused" : "Playing";
        return new OsdDisplayModel(icon, text);
    }

    public OsdDisplayModel ProcessSpeed(double speed)
    {
        RecordAction(OsdActionKind.Speed);
        var text = FormatSpeed(speed);
        return new OsdDisplayModel("speedometer-symbolic", text);
    }

    public OsdDisplayModel ProcessSeekToBeginning()
    {
        RecordAction(OsdActionKind.SeekToBeginning);
        return new OsdDisplayModel("media-skip-backward-symbolic", "Beginning");
    }

    public OsdDisplayModel ProcessSubtitles(string trackOrOff)
    {
        RecordAction(OsdActionKind.Subtitles);
        return new OsdDisplayModel("subtitles-symbolic", string.IsNullOrWhiteSpace(trackOrOff) ? "Off" : trackOrOff);
    }

    public OsdDisplayModel ProcessQueue(bool isOpen)
    {
        RecordAction(OsdActionKind.Queue);
        return new OsdDisplayModel("view-list-symbolic", isOpen ? "Queue Open" : "Queue Closed");
    }

    public OsdDisplayModel ProcessVideoInfo(bool isOpen)
    {
        RecordAction(OsdActionKind.VideoInfo);
        return new OsdDisplayModel("info-symbolic", isOpen ? "Video Info Open" : "Video Info Closed");
    }

    public OsdDisplayModel ProcessStats(bool isOpen)
    {
        RecordAction(OsdActionKind.Stats);
        return new OsdDisplayModel("utilities-system-monitor-symbolic",
            isOpen ? "Playback Stats: Open" : "Playback Stats: Closed");
    }

    public OsdDisplayModel ProcessFullscreen(bool isFullscreen)
    {
        RecordAction(OsdActionKind.Fullscreen);
        return new OsdDisplayModel(
            isFullscreen ? "view-fullscreen-symbolic" : "view-restore-symbolic",
            isFullscreen ? "Fullscreen" : "Exit Fullscreen");
    }

    public OsdDisplayModel ProcessNextVideo()
    {
        RecordAction(OsdActionKind.NextVideo);
        return new OsdDisplayModel("media-skip-forward-symbolic", "Next Video");
    }

    public OsdDisplayModel ProcessPreviousVideo()
    {
        RecordAction(OsdActionKind.PreviousVideo);
        return new OsdDisplayModel("media-skip-backward-symbolic", "Previous Video");
    }

    public OsdDisplayModel ProcessResumed()
    {
        RecordAction(OsdActionKind.Resume);
        return new OsdDisplayModel("media-playback-start-symbolic", "Resumed");
    }

    public OsdDisplayModel ProcessSkippedSponsor()
    {
        RecordAction(OsdActionKind.SkipSponsor);
        return new OsdDisplayModel("media-seek-forward-symbolic", "Skipped Sponsor");
    }

    public void Reset()
    {
        CurrentActionKind = OsdActionKind.None;
        AccumulatedSeekDeltaSeconds = 0;
        IsActive = false;
    }

    private void RecordAction(OsdActionKind kind)
    {
        CurrentActionKind = kind;
        AccumulatedSeekDeltaSeconds = 0;
        LastKeypressTimestamp = _getTickCount();
        IsActive = true;
    }

    private static string FormatSeekDelta(int totalSeconds)
    {
        if (totalSeconds == 0)
            return "0s";

        var sign = totalSeconds > 0 ? "+" : "-";
        var abs = Math.Abs(totalSeconds);
        if (abs < 60)
            return $"{sign}{abs}s";

        var minutes = abs / 60;
        var seconds = abs % 60;
        return seconds == 0 ? $"{sign}{minutes}m" : $"{sign}{minutes}m {seconds}s";
    }

    private static string FormatSpeed(double speed)
    {
        return $"{speed.ToString("0.##", CultureInfo.InvariantCulture)}×";
    }

    private static string GetVolumeIcon(double volume, bool isMuted)
    {
        if (isMuted || volume <= 0) return "audio-volume-muted-symbolic";
        return volume switch
        {
            <= 33 => "audio-volume-low-symbolic",
            <= 66 => "audio-volume-medium-symbolic",
            _ => "audio-volume-high-symbolic"
        };
    }
}

internal sealed class PlayerOsdController
{
    private readonly AsyncScope _async;
    private readonly TimeSpan _holdDuration;
    private readonly LifetimeScope _lifetime;
    private readonly Image _osdIcon;
    private readonly Label _osdLabel;
    private readonly Revealer _osdRevealer;
    private readonly PlayerOsdState _state;
    private bool _enabled;
    private ScopedDelay? _hideDelay;

    public PlayerOsdController(
        LifetimeScope lifetime,
        AsyncScope asyncScope,
        IPreferencesService preferences,
        Revealer osdRevealer,
        Image osdIcon,
        Label osdLabel,
        PlayerOsdState? state = null,
        uint holdDurationMilliseconds = PlayerOsdState.DefaultHoldDurationMilliseconds)
    {
        _lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        _async = asyncScope ?? throw new ArgumentNullException(nameof(asyncScope));
        _osdRevealer = osdRevealer;
        _osdIcon = osdIcon;
        _osdLabel = osdLabel;
        _state = state ?? new PlayerOsdState();
        _holdDuration = TimeSpan.FromMilliseconds(holdDurationMilliseconds);

        _enabled = preferences.GetPreferences().ShortcutOsdEnabled;
        _osdRevealer.SetVisible(false);
        _osdRevealer.RevealChild = false;

        SignalHandler<Object, Object.NotifySignalArgs> onNotify = OnOsdRevealerNotify;
        Object.NotifySignal.Connect(_osdRevealer, onNotify, detail: "child-revealed");
        preferences.PreferencesChanged += OnPreferencesChanged;

        _lifetime.OnRetire(() =>
        {
            Object.NotifySignal.Disconnect(_osdRevealer, onNotify);
            preferences.PreferencesChanged -= OnPreferencesChanged;
            HideImmediate();
        });
    }

    private void OnOsdRevealerNotify(Object sender, Object.NotifySignalArgs args)
    {
        if (_osdRevealer is { ChildRevealed: false, RevealChild: false })
            _osdRevealer.SetVisible(false);
    }

    public void ShowSeek(int deltaSeconds)
    {
        ShowIfEnabled(() => _state.ProcessSeek(deltaSeconds));
    }

    public void ShowVolume(double volume, bool isMuted)
    {
        ShowIfEnabled(() => _state.ProcessVolume(volume, isMuted));
    }

    public void ShowPlayPause(bool isPaused)
    {
        ShowIfEnabled(() => _state.ProcessPlayPause(isPaused));
    }

    public void ShowSpeed(double speed)
    {
        ShowIfEnabled(() => _state.ProcessSpeed(speed));
    }

    public void ShowSeekToBeginning()
    {
        ShowIfEnabled(_state.ProcessSeekToBeginning);
    }

    public void ShowSubtitles(string trackOrOff)
    {
        ShowIfEnabled(() => _state.ProcessSubtitles(trackOrOff));
    }

    public void ShowQueue(bool isOpen)
    {
        ShowIfEnabled(() => _state.ProcessQueue(isOpen));
    }

    public void ShowVideoInfo(bool isOpen)
    {
        ShowIfEnabled(() => _state.ProcessVideoInfo(isOpen));
    }

    public void ShowFullscreen(bool isFullscreen)
    {
        ShowIfEnabled(() => _state.ProcessFullscreen(isFullscreen));
    }

    public void ShowNextVideo()
    {
        ShowIfEnabled(_state.ProcessNextVideo);
    }

    public void ShowPreviousVideo()
    {
        ShowIfEnabled(_state.ProcessPreviousVideo);
    }

    public void ShowResumed()
    {
        ShowIfEnabled(_state.ProcessResumed);
    }

    public void ShowSkippedSponsor()
    {
        ShowIfEnabled(_state.ProcessSkippedSponsor);
    }

    public void SetChromeVisible(bool visible)
    {
        if (!_lifetime.IsActive) return;
        if (visible)
            _osdRevealer.RemoveCssClass("player-osd-chrome-hidden");
        else
            _osdRevealer.AddCssClass("player-osd-chrome-hidden");
    }

    public void HideImmediate()
    {
        _hideDelay?.Cancel();
        _hideDelay = null;
        _osdRevealer.RevealChild = false;
        _osdRevealer.SetVisible(false);
        _state.Reset();
    }

    private void ShowIfEnabled(Func<OsdDisplayModel> buildModel)
    {
        if (!_enabled || !_lifetime.IsActive)
            return;
        ApplyAndScheduleHide(buildModel());
    }

    private void ApplyAndScheduleHide(OsdDisplayModel model)
    {
        _osdIcon.SetFromIconName(model.IconName);
        _osdLabel.SetText(model.Text);
        _osdRevealer.SetVisible(true);
        _osdRevealer.RevealChild = true;

        _hideDelay?.Cancel();
        _hideDelay = _async.Delay(_holdDuration, () =>
        {
            _hideDelay = null;
            if (!_lifetime.IsActive) return;
            _osdRevealer.RevealChild = false;
            _state.Reset();
        });
    }

    private void OnPreferencesChanged(object? sender, AppPreferences preferences)
    {
        _async.Post(() =>
        {
            _enabled = preferences.ShortcutOsdEnabled;
            if (!_enabled)
                HideImmediate();
        });
    }
}