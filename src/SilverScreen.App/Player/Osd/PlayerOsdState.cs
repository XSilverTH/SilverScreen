using System.Globalization;
using SilverScreen.Player.Timeline;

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
        string.IsNullOrEmpty(Text) &&
        string.IsNullOrEmpty(SecondaryText) &&
        LevelFraction is null;
}

/// <summary>
///     Pure OSD aggregation state: coalesces rapid key repeats (seek accumulation) into display models.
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
        var nudge = deltaSeconds >= 0 ? OsdNudgeDirection.Right : OsdNudgeDirection.Left;
        return new OsdDisplayModel(icon, FormatSeekDelta(AccumulatedSeekDeltaSeconds), Nudge: nudge);
    }

    public OsdDisplayModel ProcessSeekToPosition(TimeSpan position)
    {
        RecordAction(OsdActionKind.Seek);
        return new OsdDisplayModel("media-seek-forward-symbolic", PlayerTimelineState.FormatTime(position));
    }

    public OsdDisplayModel ProcessVolume(double volume, bool isMuted)
    {
        RecordAction(OsdActionKind.Volume);
        var clamped = Math.Clamp((int)Math.Round(volume), 0, 100);
        var icon = GetVolumeIcon(clamped, isMuted);
        var effectivePercent = isMuted ? 0 : clamped;
        return new OsdDisplayModel(
            icon,
            $"{effectivePercent}%",
            LevelFraction: effectivePercent / 100.0,
            IsDimmed: isMuted || clamped == 0);
    }

    public OsdDisplayModel ProcessPlayPause(bool isPaused)
    {
        RecordAction(OsdActionKind.PlayPause);
        var icon = isPaused ? "media-playback-pause-symbolic" : "media-playback-start-symbolic";
        return new OsdDisplayModel(icon, SuppressWhenChromeVisible: true);
    }

    public OsdDisplayModel ProcessSpeed(double speed)
    {
        RecordAction(OsdActionKind.Speed);
        return new OsdDisplayModel("speedometer-symbolic", FormatSpeed(speed));
    }

    public OsdDisplayModel ProcessSeekToBeginning()
    {
        RecordAction(OsdActionKind.SeekToBeginning);
        return new OsdDisplayModel("media-skip-backward-symbolic", "0:00", Nudge: OsdNudgeDirection.Left);
    }

    public OsdDisplayModel ProcessSubtitles(string trackOrOff)
    {
        RecordAction(OsdActionKind.Subtitles);
        return new OsdDisplayModel("subtitles-symbolic", string.IsNullOrWhiteSpace(trackOrOff) ? "Off" : trackOrOff);
    }

    public OsdDisplayModel ProcessQueue(bool isOpen)
    {
        RecordAction(OsdActionKind.Queue);
        return new OsdDisplayModel("view-list-symbolic", isOpen ? "Open" : "Closed", SecondaryText: "Queue");
    }

    public OsdDisplayModel ProcessVideoInfo(bool isOpen)
    {
        RecordAction(OsdActionKind.VideoInfo);
        return new OsdDisplayModel("info-symbolic", isOpen ? "Open" : "Closed", SecondaryText: "Info");
    }

    public OsdDisplayModel ProcessStats(bool isOpen)
    {
        RecordAction(OsdActionKind.Stats);
        return new OsdDisplayModel("utilities-system-monitor-symbolic", isOpen ? "On" : "Off", SecondaryText: "Stats");
    }

    public OsdDisplayModel ProcessFullscreen(bool isFullscreen)
    {
        RecordAction(OsdActionKind.Fullscreen);
        return new OsdDisplayModel(isFullscreen ? "view-fullscreen-symbolic" : "view-restore-symbolic");
    }

    public OsdDisplayModel ProcessNextVideo()
    {
        RecordAction(OsdActionKind.NextVideo);
        return new OsdDisplayModel("media-skip-forward-symbolic", "Next");
    }

    public OsdDisplayModel ProcessPreviousVideo()
    {
        RecordAction(OsdActionKind.PreviousVideo);
        return new OsdDisplayModel("media-skip-backward-symbolic", "Previous");
    }

    public OsdDisplayModel ProcessResumed()
    {
        RecordAction(OsdActionKind.Resume);
        return new OsdDisplayModel("media-playback-start-symbolic", "Resumed");
    }

    public OsdDisplayModel ProcessSkippedSponsor()
    {
        return ProcessSkippedSegment("Sponsor");
    }

    public OsdDisplayModel ProcessSkippedSegment(string categoryLabel)
    {
        RecordAction(OsdActionKind.SkipSponsor);
        var label = string.IsNullOrWhiteSpace(categoryLabel) ? "Sponsor" : categoryLabel;
        return new OsdDisplayModel(
            "media-seek-forward-symbolic",
            label,
            SecondaryText: "Skipped",
            Nudge: OsdNudgeDirection.Right);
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
