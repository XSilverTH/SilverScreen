using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Infrastructure.Player;

namespace SilverScreen.Player.Timeline;

/// <summary>
///     Normalized chapter span on the timeline in [0, 1] fraction space.
/// </summary>
public readonly record struct TimelineChapterSegment(double StartFraction, double EndFraction, string Title);

/// <summary>
///     Normalized buffered media range on the timeline in [0, 1] fraction space.
/// </summary>
public readonly record struct TimelineBufferRange(double StartFraction, double EndFraction);

/// <summary>
///     Pure timeline state: playback position, scrubbing lifecycle, seek throttling,
///     post-seek reconciliation latch, chapter segmentation, and time/delta formatting.
/// </summary>
public sealed class PlayerTimelineState(
    uint seekThrottleIntervalMs = PlayerTimelineState.DefaultSeekThrottleIntervalMilliseconds,
    long reconciliationLatchMs = PlayerTimelineState.DefaultReconciliationLatchMilliseconds,
    double seekToleranceSeconds = PlayerTimelineState.DefaultSeekReconciliationToleranceSeconds,
    Func<long>? tickCountProvider = null)
{
    private const uint DefaultSeekThrottleIntervalMilliseconds = 120;
    private const long DefaultReconciliationLatchMilliseconds = 400;
    private const double DefaultSeekReconciliationToleranceSeconds = 1.5;
    private const double FullyBufferedToleranceSeconds = 0.5;

    private readonly Func<long> _getTickCount = tickCountProvider ?? (() => Environment.TickCount64);
    private TimelineHeatmapCurve? _cachedHeatmapCurve;
    private bool _heatmapDirty = true;
    private bool _segmentsDirty = true;

    public bool IsScrubbing { get; private set; }
    public bool IsPaused { get; private set; } = true;
    private bool IsSeekable { get; set; }
    private bool IsLoading { get; set; }
    public bool ResumeAfterScrub { get; private set; }
    public TimeSpan PlaybackPosition { get; private set; }
    public TimeSpan Duration { get; private set; }
    public IReadOnlyList<MpvChapter> Chapters { get; private set; } = [];
    public IReadOnlyList<YouTubeReplayHeatmapSegment> HeatmapSegments { get; private set; } = [];
    public bool HasMedia { get; private set; }
    public TimeSpan ScrubStartPosition { get; private set; }
    public double LatestScrubPositionSeconds { get; private set; }
    public double PendingSeekTargetSeconds { get; private set; } = -1;
    public long ReconciliationLatchExpiry { get; private set; }
    public long LastThrottledSeekTime { get; private set; }
    public bool IsLive { get; private set; }
    public bool IsDvrEnabled { get; private set; }
    public TimeSpan? ExpectedDuration { get; private set; }
    private TimeSpan BufferedUntil { get; set; }
    public bool IsBuffering { get; private set; }
    public bool IsNetworkStream { get; private set; }

    public TimeSpan EffectiveDuration =>
        Duration > TimeSpan.Zero
            ? Duration
            : HasMedia && IsLive
                ? TimeSpan.Zero
                : ExpectedDuration ?? TimeSpan.Zero;

    public bool CanSeek =>
        HasMedia && IsSeekable && !IsLoading && Duration > TimeSpan.Zero && (!IsLive || IsDvrEnabled);

    public bool IsAtLiveEdge =>
        !IsLive || !CanSeek || Duration <= TimeSpan.Zero || (Duration - DisplayPosition).TotalSeconds <= 25.0;

    public TimeSpan BehindLiveOffset =>
        IsLive && Duration > DisplayPosition ? Duration - DisplayPosition : TimeSpan.Zero;

    public TimeSpan DisplayPosition =>
        IsScrubbing ? TimeSpan.FromSeconds(LatestScrubPositionSeconds) : PlaybackPosition;

    public IReadOnlyList<TimelineChapterSegment> ChapterSegments
    {
        get
        {
            if (!_segmentsDirty)
                return field;

            field = ComputeChapterSegments(Chapters, EffectiveDuration);
            _segmentsDirty = false;
            return field;
        }
    } = [new(0.0, 1.0, string.Empty)];

    public TimelineHeatmapCurve? HeatmapCurve
    {
        get
        {
            if (!_heatmapDirty)
                return _cachedHeatmapCurve;

            _cachedHeatmapCurve = IsLive
                ? null
                : TimelineHeatmapCurve.TryCreate(HeatmapSegments, EffectiveDuration);
            _heatmapDirty = false;
            return _cachedHeatmapCurve;
        }
    }

    public bool HasHeatmap => CanSeek && !IsLive && HeatmapCurve is not null;

    public bool IsFullyBuffered => IsFullyBufferedAt(BufferedUntil, EffectiveDuration);

    public void SetExpectedMedia(TimeSpan? expectedDuration, bool isLive)
    {
        ExpectedDuration = expectedDuration;
        if (IsLive != isLive)
        {
            IsLive = isLive;
            _heatmapDirty = true;
        }

        if (expectedDuration is { } duration && duration > TimeSpan.Zero)
        {
            if (Duration == duration) return;
            Duration = duration;
            _segmentsDirty = true;
            _heatmapDirty = true;
        }
        else if (isLive)
        {
            Duration = TimeSpan.Zero;
            _segmentsDirty = true;
            _heatmapDirty = true;
        }
    }

    public void SetDuration(TimeSpan duration)
    {
        if (Duration == duration) return;
        Duration = duration;
        _segmentsDirty = true;
        _heatmapDirty = true;
    }

    public void SetChapters(IReadOnlyList<MpvChapter> chapters)
    {
        if (AreChaptersEqual(Chapters, chapters)) return;
        Chapters = chapters;
        _segmentsDirty = true;
    }

    public void SetHeatmap(IReadOnlyList<YouTubeReplayHeatmapSegment> segments)
    {
        if (ReferenceEquals(HeatmapSegments, segments)) return;
        if (HeatmapSegments.Count == 0 && segments.Count == 0) return;
        HeatmapSegments = segments;
        _heatmapDirty = true;
    }

    public void SetPositionDirect(TimeSpan position)
    {
        PlaybackPosition = position;
    }

    public bool UpdatePlaybackState(
        bool hasMedia,
        TimeSpan position,
        TimeSpan duration,
        IReadOnlyList<MpvChapter> chapters,
        out bool positionAccepted,
        bool? isLive = null,
        bool? isPaused = null,
        bool? isSeekable = null,
        bool? isLoading = null,
        TimeSpan? bufferedUntil = null,
        bool? isBuffering = null,
        bool? isNetworkStream = null,
        bool? isDvrEnabled = null)
    {
        HasMedia = hasMedia;
        if (isSeekable is { } seekable) IsSeekable = seekable;
        if (isLoading is { } loading) IsLoading = loading;
        if (bufferedUntil is { } buffered) BufferedUntil = buffered > TimeSpan.Zero ? buffered : TimeSpan.Zero;
        if (isBuffering is { } buffering) IsBuffering = buffering;
        if (isNetworkStream is { } networkStream) IsNetworkStream = networkStream;
        if (isDvrEnabled is { } dvr) IsDvrEnabled = dvr;

        if (Duration != duration)
        {
            Duration = duration;
            _segmentsDirty = true;
            _heatmapDirty = true;
        }

        if (!AreChaptersEqual(Chapters, chapters))
        {
            Chapters = chapters;
            _segmentsDirty = true;
        }

        if (hasMedia && isLive is { } live)
        {
            if (IsLive != live)
                _heatmapDirty = true;
            IsLive = live;
            if (live)
                ExpectedDuration = null;
            else if (duration > TimeSpan.Zero)
                ExpectedDuration = duration;
        }

        if (!IsScrubbing && isPaused is { } paused)
            IsPaused = paused;

        if (IsScrubbing)
        {
            positionAccepted = false;
            return false;
        }

        var now = _getTickCount();
        var withinLatch = now < ReconciliationLatchExpiry;
        var isCloseToPending = PendingSeekTargetSeconds >= 0 &&
                               Math.Abs(position.TotalSeconds - PendingSeekTargetSeconds) <= seekToleranceSeconds;

        if (withinLatch && !isCloseToPending)
        {
            positionAccepted = false;
            return false;
        }

        if (isCloseToPending)
        {
            ReconciliationLatchExpiry = 0;
            PendingSeekTargetSeconds = -1;
        }

        PlaybackPosition = position;
        positionAccepted = true;
        return true;
    }

    public void RegisterSeek(double targetSeconds)
    {
        PendingSeekTargetSeconds = targetSeconds;
        ReconciliationLatchExpiry = _getTickCount() + reconciliationLatchMs;
    }

    public void Reset()
    {
        IsScrubbing = false;
        IsPaused = true;
        IsSeekable = false;
        IsLoading = false;
        ResumeAfterScrub = false;
        PlaybackPosition = TimeSpan.Zero;
        Duration = TimeSpan.Zero;
        Chapters = [];
        HeatmapSegments = [];
        _cachedHeatmapCurve = null;
        HasMedia = false;
        ScrubStartPosition = TimeSpan.Zero;
        LatestScrubPositionSeconds = 0;
        PendingSeekTargetSeconds = -1;
        ReconciliationLatchExpiry = 0;
        LastThrottledSeekTime = 0;
        IsLive = false;
        IsDvrEnabled = false;
        ExpectedDuration = null;
        BufferedUntil = TimeSpan.Zero;
        IsBuffering = false;
        IsNetworkStream = false;
        _segmentsDirty = true;
        _heatmapDirty = true;
    }

    public void BeginScrub(double initialTimelineValue)
    {
        IsScrubbing = true;
        ResumeAfterScrub = !IsPaused;
        ScrubStartPosition = PlaybackPosition;
        LatestScrubPositionSeconds = initialTimelineValue;
    }

    public void UpdateScrub(double targetSeconds)
    {
        LatestScrubPositionSeconds = targetSeconds;
    }

    public TimeSpan CalculateScrubDelta(TimeSpan targetTime)
    {
        return targetTime - ScrubStartPosition;
    }

    public TimeSpan CancelScrub()
    {
        if (!IsScrubbing) return PlaybackPosition;
        IsScrubbing = false;
        ResumeAfterScrub = false;
        PlaybackPosition = ScrubStartPosition;
        return ScrubStartPosition;
    }

    public double EndScrub(double finalTimelineValue)
    {
        IsScrubbing = false;
        ResumeAfterScrub = false;
        RegisterSeek(finalTimelineValue);
        PlaybackPosition = TimeSpan.FromSeconds(finalTimelineValue);
        return finalTimelineValue;
    }

    public bool ShouldDispatchThrottledSeek(out uint delayMilliseconds)
    {
        var now = _getTickCount();
        var elapsed = now - LastThrottledSeekTime;
        if (elapsed >= seekThrottleIntervalMs)
        {
            LastThrottledSeekTime = now;
            delayMilliseconds = 0;
            return true;
        }

        delayMilliseconds = Math.Max(10u, (uint)(seekThrottleIntervalMs - elapsed));
        return false;
    }

    public void RecordThrottledSeekDispatched()
    {
        LastThrottledSeekTime = _getTickCount();
    }

    public MpvChapter? GetChapterAt(TimeSpan position)
    {
        return GetChapterAt(position, Chapters);
    }

    public static MpvChapter? GetChapterAt(TimeSpan position, IReadOnlyList<MpvChapter> chapters)
    {
        MpvChapter? match = null;
        foreach (var chapter in chapters)
            if (chapter.Start <= position)
                match = chapter;
            else
                break;
        return match;
    }

    public static IReadOnlyList<TimelineChapterSegment> ComputeChapterSegments(
        IReadOnlyList<MpvChapter> chapters,
        TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero || chapters.Count == 0)
            return [new TimelineChapterSegment(0.0, 1.0, string.Empty)];

        var totalSeconds = duration.TotalSeconds;
        var starts = new List<(double Fraction, string Title)>(chapters.Count);
        foreach (var chapter in chapters)
        {
            var fraction = Math.Clamp(chapter.Start.TotalSeconds / totalSeconds, 0.0, 1.0);
            if (fraction >= 1.0) continue;
            if (starts.Count > 0 && fraction <= starts[^1].Fraction + 1e-6) continue;
            starts.Add((fraction, chapter.Title));
        }

        if (starts.Count == 0)
            return [new TimelineChapterSegment(0.0, 1.0, string.Empty)];

        var segments = new List<TimelineChapterSegment>(starts.Count + 1);
        if (starts[0].Fraction > 1e-4)
            segments.Add(new TimelineChapterSegment(0.0, starts[0].Fraction, string.Empty));

        for (var i = 0; i < starts.Count; i++)
        {
            var end = i + 1 < starts.Count ? starts[i + 1].Fraction : 1.0;
            if (end > starts[i].Fraction + 1e-6)
                segments.Add(new TimelineChapterSegment(starts[i].Fraction, end, starts[i].Title));
        }

        return segments.Count > 0 ? segments : [new TimelineChapterSegment(0.0, 1.0, string.Empty)];
    }

    public static double GetFractionAtX(double x, double width, double horizontalPadding)
    {
        var trackWidth = width - horizontalPadding * 2.0;
        return trackWidth <= 0 ? 0.0 : Math.Clamp((x - horizontalPadding) / trackWidth, 0.0, 1.0);
    }

    public static double GetXAtFraction(double fraction, double width, double horizontalPadding)
    {
        var trackWidth = Math.Max(0.0, width - horizontalPadding * 2.0);
        return horizontalPadding + Math.Clamp(fraction, 0.0, 1.0) * trackWidth;
    }

    public static double CalculateScrubCueBadgePosition(
        double pointerX,
        double cueWidth,
        double hostWidth,
        double margin = 8.0)
    {
        if (cueWidth <= 0) cueWidth = 80;
        return Math.Clamp(pointerX - cueWidth / 2d, margin, Math.Max(margin, hostWidth - cueWidth - margin));
    }

    public static string FormatTime(TimeSpan value)
    {
        return TimeFormatting.FormatClockDuration(value, true);
    }

    public static string FormatDelta(TimeSpan delta)
    {
        var sign = delta < TimeSpan.Zero ? "-" : "+";
        var abs = delta.Duration();
        return abs.TotalHours >= 1
            ? $"{sign}{(int)abs.TotalHours}:{abs.Minutes:D2}:{abs.Seconds:D2}"
            : $"{sign}{(int)abs.TotalMinutes}:{abs.Seconds:D2}";
    }

    public static string FormatBehindLive(TimeSpan behind)
    {
        if (behind <= TimeSpan.Zero)
            return "Live";
        return behind.TotalHours >= 1
            ? $"-{(int)behind.TotalHours}:{behind.Minutes:D2}:{behind.Seconds:D2}"
            : $"-{(int)behind.TotalMinutes}:{behind.Seconds:D2}";
    }

    public static string FormatDurationLabel(TimeSpan duration, bool isLive = false)
    {
        if (isLive) return "Live";
        return duration <= TimeSpan.Zero ? "--:--" : FormatTime(duration);
    }

    public TimelineBufferRange? GetBufferedRange()
    {
        return CalculateBufferedRange(
            PlaybackPosition,
            BufferedUntil,
            EffectiveDuration,
            HasMedia,
            IsNetworkStream,
            IsLive);
    }

    public static TimelineBufferRange? CalculateBufferedRange(
        TimeSpan playbackPosition,
        TimeSpan bufferedUntil,
        TimeSpan duration,
        bool hasMedia,
        bool isNetworkStream,
        bool isLive)
    {
        if (!hasMedia || !isNetworkStream || isLive || duration <= TimeSpan.Zero || bufferedUntil <= TimeSpan.Zero)
            return null;

        if (IsFullyBufferedAt(bufferedUntil, duration))
            return null;

        var startFraction = CalculateProgressFraction(playbackPosition, duration);
        var endFraction = CalculateProgressFraction(bufferedUntil, duration);
        if (endFraction <= startFraction)
            return null;

        return new TimelineBufferRange(startFraction, endFraction);
    }

    private static bool IsFullyBufferedAt(TimeSpan bufferedUntil, TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero || bufferedUntil <= TimeSpan.Zero)
            return false;

        var remainingSeconds = (duration - bufferedUntil).TotalSeconds;
        return remainingSeconds <= 0.0 ||
               (duration.TotalSeconds > 2.0 && remainingSeconds <= FullyBufferedToleranceSeconds);
    }

    public static double CalculateProgressFraction(TimeSpan position, TimeSpan duration)
    {
        return duration <= TimeSpan.Zero ? 0.0 : Math.Clamp(position.TotalSeconds / duration.TotalSeconds, 0.0, 1.0);
    }

    private static bool AreChaptersEqual(IReadOnlyList<MpvChapter> a, IReadOnlyList<MpvChapter> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (a[i] != b[i])
                return false;
        return true;
    }
}