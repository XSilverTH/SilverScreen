using System.Globalization;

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

public enum OsdNudgeDirection
{
    None,
    Left,
    Right
}

public sealed record OsdDisplayModel(
    string IconName,
    string? Text = null,
    string? SecondaryText = null,
    double? LevelFraction = null,
    bool IsDimmed = false,
    bool SuppressWhenChromeVisible = false,
    OsdNudgeDirection Nudge = OsdNudgeDirection.None)
{
    public bool IsIconOnly =>
        string.IsNullOrEmpty(Text) && string.IsNullOrEmpty(SecondaryText) && LevelFraction is null;
}

/// <summary>Pure OSD aggregation state: coalesces rapid seek repeats into display models.</summary>
public class PlayerOsdState(
    uint aggregationWindowMilliseconds = 600,
    Func<long>? tickCountProvider = null)
{
    public const uint DefaultHoldDurationMilliseconds = 700;
    private readonly Func<long> _getTickCount = tickCountProvider ?? (() => Environment.TickCount64);
    private long _lastKeypressTimestamp;

    public OsdActionKind CurrentActionKind { get; private set; } = OsdActionKind.None;
    public int AccumulatedSeekDeltaSeconds { get; private set; }
    public bool IsActive { get; private set; }

    public OsdDisplayModel ProcessSeek(int deltaSeconds)
    {
        var now = _getTickCount();
        if (CurrentActionKind == OsdActionKind.Seek && now - _lastKeypressTimestamp <= aggregationWindowMilliseconds)
        {
            AccumulatedSeekDeltaSeconds += deltaSeconds;
        }
        else
        {
            CurrentActionKind = OsdActionKind.Seek;
            AccumulatedSeekDeltaSeconds = deltaSeconds;
        }

        _lastKeypressTimestamp = now;
        IsActive = true;

        var icon = AccumulatedSeekDeltaSeconds >= 0 ? "media-seek-forward-symbolic" : "media-seek-backward-symbolic";
        return new OsdDisplayModel(icon, FormatSeekDelta(AccumulatedSeekDeltaSeconds),
            Nudge: deltaSeconds >= 0 ? OsdNudgeDirection.Right : OsdNudgeDirection.Left);
    }

    public OsdDisplayModel ProcessSeekToPosition(TimeSpan position)
    {
        return Emit(OsdActionKind.Seek,
            new OsdDisplayModel("media-seek-forward-symbolic", PlayerTimelineState.FormatTime(position)));
    }

    public OsdDisplayModel ProcessVolume(double volume, bool isMuted)
    {
        var clamped = Math.Clamp((int)Math.Round(volume), 0, 100);
        var effective = isMuted ? 0 : clamped;
        return Emit(OsdActionKind.Volume, new OsdDisplayModel(GetVolumeIcon(clamped, isMuted), $"{effective}%",
            LevelFraction: effective / 100.0, IsDimmed: isMuted || clamped == 0));
    }

    public OsdDisplayModel ProcessPlayPause(bool isPaused)
    {
        return Emit(OsdActionKind.PlayPause,
            new OsdDisplayModel(isPaused ? "media-playback-pause-symbolic" : "media-playback-start-symbolic",
                SuppressWhenChromeVisible: true));
    }

    public OsdDisplayModel ProcessSpeed(double speed)
    {
        return Emit(OsdActionKind.Speed,
            new OsdDisplayModel("speedometer-symbolic", $"{speed.ToString("0.##", CultureInfo.InvariantCulture)}×"));
    }

    public OsdDisplayModel ProcessSeekToBeginning()
    {
        return Emit(OsdActionKind.SeekToBeginning,
            new OsdDisplayModel("media-skip-backward-symbolic", "0:00", Nudge: OsdNudgeDirection.Left));
    }

    public OsdDisplayModel ProcessSubtitles(string trackOrOff)
    {
        return Emit(OsdActionKind.Subtitles,
            new OsdDisplayModel("subtitles-symbolic", string.IsNullOrWhiteSpace(trackOrOff) ? "Off" : trackOrOff));
    }

    public OsdDisplayModel ProcessQueue(bool isOpen)
    {
        return Emit(OsdActionKind.Queue,
            new OsdDisplayModel("view-list-symbolic", isOpen ? "Open" : "Closed", "Queue"));
    }

    public OsdDisplayModel ProcessVideoInfo(bool isOpen)
    {
        return Emit(OsdActionKind.VideoInfo, new OsdDisplayModel("info-symbolic", isOpen ? "Open" : "Closed", "Info"));
    }

    public OsdDisplayModel ProcessStats(bool isOpen)
    {
        return Emit(OsdActionKind.Stats,
            new OsdDisplayModel("utilities-system-monitor-symbolic", isOpen ? "On" : "Off", "Stats"));
    }

    public OsdDisplayModel ProcessFullscreen(bool isFullscreen)
    {
        return Emit(OsdActionKind.Fullscreen,
            new OsdDisplayModel(isFullscreen ? "view-fullscreen-symbolic" : "view-restore-symbolic"));
    }

    public OsdDisplayModel ProcessNextVideo()
    {
        return Emit(OsdActionKind.NextVideo, new OsdDisplayModel("media-skip-forward-symbolic", "Next"));
    }

    public OsdDisplayModel ProcessPreviousVideo()
    {
        return Emit(OsdActionKind.PreviousVideo, new OsdDisplayModel("media-skip-backward-symbolic", "Previous"));
    }

    public OsdDisplayModel ProcessResumed()
    {
        return Emit(OsdActionKind.Resume, new OsdDisplayModel("media-playback-start-symbolic", "Resumed"));
    }

    public OsdDisplayModel ProcessSkippedSegment(string categoryLabel)
    {
        return Emit(OsdActionKind.SkipSponsor, new OsdDisplayModel("media-seek-forward-symbolic",
            string.IsNullOrWhiteSpace(categoryLabel) ? "Sponsor" : categoryLabel, "Skipped",
            Nudge: OsdNudgeDirection.Right));
    }

    public void Reset()
    {
        CurrentActionKind = OsdActionKind.None;
        AccumulatedSeekDeltaSeconds = 0;
        IsActive = false;
    }

    private OsdDisplayModel Emit(OsdActionKind kind, OsdDisplayModel model)
    {
        CurrentActionKind = kind;
        AccumulatedSeekDeltaSeconds = 0;
        _lastKeypressTimestamp = _getTickCount();
        IsActive = true;
        return model;
    }

    private static string FormatSeekDelta(int totalSeconds)
    {
        if (totalSeconds == 0) return "0s";
        var sign = totalSeconds > 0 ? "+" : "-";
        var abs = Math.Abs(totalSeconds);
        return abs < 60 ? $"{sign}{abs}s"
            : abs % 60 == 0 ? $"{sign}{abs / 60}m" : $"{sign}{abs / 60}m {abs % 60}s";
    }

    internal static string GetVolumeIcon(double volume, bool isMuted)
    {
        return isMuted || volume <= 0
            ? "audio-volume-muted-symbolic"
            : volume switch
            {
                <= 33 => "audio-volume-low-symbolic",
                <= 66 => "audio-volume-medium-symbolic",
                _ => "audio-volume-high-symbolic"
            };
    }
}