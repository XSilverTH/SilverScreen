using Giral;
using GObject;
using Gtk;
using SilverScreen.Core.Common;
using SilverScreen.Infrastructure.Player;
using Point = Graphene.Point;
using Range = Gtk.Range;

namespace SilverScreen.Player.Timeline;

/// <summary>
///     Pure timeline/playback-position state: scrubbing lifecycle, seek reconciliation,
///     chapter hit-testing, and time formatting.
///     Composed by <see cref="PlayerTimelineController" />.
/// </summary>
public class PlayerTimelineState(
    uint seekThrottleIntervalMs = PlayerTimelineState.DefaultSeekThrottleIntervalMilliseconds,
    long reconciliationLatchMs = PlayerTimelineState.DefaultReconciliationLatchMilliseconds,
    double seekToleranceSeconds = PlayerTimelineState.DefaultSeekReconciliationToleranceSeconds,
    Func<long>? tickCountProvider = null)
{
    private const uint DefaultSeekThrottleIntervalMilliseconds = 120;
    private const long DefaultReconciliationLatchMilliseconds = 400;
    private const double DefaultSeekReconciliationToleranceSeconds = 1.5;

    private readonly Func<long> _getTickCount = tickCountProvider ?? (() => Environment.TickCount64);

    public bool IsScrubbing { get; private set; }
    public bool IsPaused { get; private set; } = true;
    public bool ResumeAfterScrub { get; private set; }
    public TimeSpan PlaybackPosition { get; private set; }
    public TimeSpan Duration { get; private set; }
    public IReadOnlyList<LibMpvChapter> Chapters { get; private set; } = [];
    public bool HasMedia { get; private set; }
    public TimeSpan ScrubStartPosition { get; private set; }
    public double LatestScrubPositionSeconds { get; private set; }
    public double PendingSeekTargetSeconds { get; private set; } = -1;
    public long ReconciliationLatchExpiry { get; private set; }

    public long LastThrottledSeekTime { get; private set; }
    public bool IsLive { get; private set; }
    public TimeSpan? ExpectedDuration { get; private set; }

    public void SetExpectedMedia(TimeSpan? expectedDuration, bool isLive)
    {
        ExpectedDuration = expectedDuration;
        IsLive = isLive;
        if (expectedDuration is { } duration && duration > TimeSpan.Zero) Duration = duration;
    }

    public void SetDuration(TimeSpan duration)
    {
        Duration = duration;
    }

    public void SetChapters(IReadOnlyList<LibMpvChapter> chapters)
    {
        Chapters = chapters;
    }

    public void SetPositionDirect(TimeSpan position)
    {
        PlaybackPosition = position;
    }

    public bool UpdatePlaybackState(
        bool hasMedia,
        TimeSpan position,
        TimeSpan duration,
        IReadOnlyList<LibMpvChapter> chapters,
        out bool positionAccepted,
        bool? isLive = null,
        bool? isPaused = null)
    {
        HasMedia = hasMedia;
        Duration = duration;
        Chapters = chapters;
        if (hasMedia && isLive is { } live)
        {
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
        ResumeAfterScrub = false;
        PlaybackPosition = TimeSpan.Zero;
        Duration = TimeSpan.Zero;
        Chapters = [];
        HasMedia = false;
        ScrubStartPosition = TimeSpan.Zero;
        LatestScrubPositionSeconds = 0;
        PendingSeekTargetSeconds = -1;
        ReconciliationLatchExpiry = 0;
        LastThrottledSeekTime = 0;
        IsLive = false;
        ExpectedDuration = null;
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

    public LibMpvChapter? GetChapterAt(TimeSpan position)
    {
        return GetChapterAt(position, Chapters);
    }

    public static LibMpvChapter? GetChapterAt(TimeSpan position, IReadOnlyList<LibMpvChapter> chapters)
    {
        LibMpvChapter? match = null;
        foreach (var chapter in chapters)
            if (chapter.Start <= position)
                match = chapter;
            else
                break;
        return match;
    }

    public static double CalculateChapterMarkerPosition(
        TimeSpan chapterStart,
        TimeSpan duration,
        int trackStart,
        int trackWidth,
        int hostWidth,
        int markerWidth = 20)
    {
        var trackPos = PlayerTimelineGeometry.GetTrackPosition(chapterStart, duration, trackStart, trackWidth);
        return Math.Clamp(Math.Round(trackPos - markerWidth / 2d), 0, Math.Max(0, hostWidth - markerWidth));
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

    public static string FormatDurationLabel(TimeSpan duration, bool isLive = false)
    {
        if (isLive) return "Live";
        return duration <= TimeSpan.Zero ? "--:--" : FormatTime(duration);
    }

    public static double CalculateProgressFraction(TimeSpan position, TimeSpan duration)
    {
        return duration <= TimeSpan.Zero ? 0.0 : Math.Clamp(position.TotalSeconds / duration.TotalSeconds, 0.0, 1.0);
    }
}

internal sealed class PlayerTimelineController
{
    private readonly AsyncScope _async;
    private readonly Label _durationLabel;
    private readonly LifetimeScope _lifetime;
    private readonly Label _positionLabel;
    private readonly Action _registerActivity;
    private readonly Label _scrubChapterLabel;
    private readonly Box _scrubCue;
    private readonly Label _scrubDeltaLabel;
    private readonly Label _scrubTimeLabel;
    private readonly Action<double, bool> _seekAbsolute;
    private readonly Action<bool>? _setPaused;

    private readonly Scale _timeline;
    private readonly Overlay _timelineOverlay;
    private string? _lastDurationText;
    private string? _lastPositionText;
    private double _lastRangeMax = double.NaN;
    private bool? _lastSensitive;
    private double _lastTimelineValue = double.NaN;
    private ScopedDelay? _throttledSeekDelay;
    private bool _updatingControls;

    public PlayerTimelineController(
        LifetimeScope lifetime,
        AsyncScope asyncScope,
        Scale timeline,
        Overlay timelineOverlay,
        Box scrubCue,
        Label scrubTimeLabel,
        Label scrubDeltaLabel,
        Label scrubChapterLabel,
        Label positionLabel,
        Label durationLabel,
        Action<double, bool> seekAbsolute,
        Action registerActivity,
        Action<bool>? setPaused = null,
        PlayerTimelineState? state = null)
    {
        _lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        _async = asyncScope ?? throw new ArgumentNullException(nameof(asyncScope));
        _timeline = timeline;
        _timelineOverlay = timelineOverlay;
        _scrubCue = scrubCue;
        _scrubTimeLabel = scrubTimeLabel;
        _scrubDeltaLabel = scrubDeltaLabel;
        _scrubChapterLabel = scrubChapterLabel;
        _positionLabel = positionLabel;
        _durationLabel = durationLabel;
        _seekAbsolute = seekAbsolute;
        _registerActivity = registerActivity;
        _setPaused = setPaused;
        State = state ?? new PlayerTimelineState();

        var timelineMotionController = EventControllerMotion.New();
        SignalHandler<EventControllerMotion, EventControllerMotion.MotionSignalArgs> onMotion = OnTimelineMotion;
        SignalHandler<EventControllerMotion> onLeave = OnTimelineLeave;
        timelineMotionController.OnMotion += onMotion;
        timelineMotionController.OnLeave += onLeave;
        _timelineOverlay.AddController(timelineMotionController);

        var timelineEventController = EventControllerLegacy.New();
        timelineEventController.SetPropagationPhase(PropagationPhase.Capture);
        ReturningSignalHandler<EventControllerLegacy, EventControllerLegacy.EventSignalArgs, bool> onTimelineEvent =
            OnTimelineEvent;
        timelineEventController.OnEvent += onTimelineEvent;
        _timeline.AddController(timelineEventController);

        SignalHandler<Range> onValueChanged = OnTimelineValueChanged;
        _timeline.OnValueChanged += onValueChanged;

        _lifetime.OnRetire(() =>
        {
            CancelThrottledSeek();
            timelineMotionController.OnMotion -= onMotion;
            timelineMotionController.OnLeave -= onLeave;
            _timelineOverlay.RemoveController(timelineMotionController);

            timelineEventController.OnEvent -= onTimelineEvent;
            _timeline.RemoveController(timelineEventController);

            _timeline.OnValueChanged -= onValueChanged;
        });
    }

    public bool IsScrubbing => State.IsScrubbing;
    public TimeSpan PlaybackPosition => State.PlaybackPosition;
    private PlayerTimelineState State { get; }

    public void UpdatePosition(LibMpvPlaybackState state, bool updateWidgets = true)
    {
        if (!_lifetime.IsActive) return;

        var effectiveDuration = state.Duration > TimeSpan.Zero
            ? state.Duration
            : state.HasMedia && state.IsLive
                ? TimeSpan.Zero
                : State.ExpectedDuration ?? TimeSpan.Zero;

        var accepted = State.UpdatePlaybackState(state.HasMedia, state.Position, effectiveDuration, state.Chapters,
            out var positionAccepted, state.IsLive, state.IsPaused) && positionAccepted;

        if (!updateWidgets)
            return;

        _updatingControls = true;
        try
        {
            string durationText;
            double rangeMax;
            bool sensitive;

            if (state.Duration > TimeSpan.Zero)
            {
                durationText = PlayerTimelineState.FormatTime(state.Duration);
                rangeMax = state.Duration.TotalSeconds;
                sensitive = state is { IsSeekable: true, IsLoading: false };
            }
            else if (State.IsLive)
            {
                durationText = "Live";
                rangeMax = 0;
                sensitive = false;
            }
            else if (State.ExpectedDuration is { } expected && expected > TimeSpan.Zero)
            {
                durationText = PlayerTimelineState.FormatTime(expected);
                rangeMax = expected.TotalSeconds;
                sensitive = false;
            }
            else
            {
                durationText = state.IsLoading
                    ? "--:--"
                    : PlayerTimelineState.FormatDurationLabel(state.Duration, State.IsLive);
                rangeMax = 0;
                sensitive = false;
            }

            if (!string.Equals(_lastDurationText, durationText, StringComparison.Ordinal))
            {
                _lastDurationText = durationText;
                _durationLabel.SetText(durationText);
            }

            if (!_lastRangeMax.Equals(rangeMax))
            {
                _lastRangeMax = rangeMax;
                _timeline.SetRange(0, rangeMax);
            }

            if (_lastSensitive != sensitive)
            {
                _lastSensitive = sensitive;
                _timeline.SetSensitive(sensitive);
            }

            if (!accepted) return;

            var posText = state.IsLoading && state.Position <= TimeSpan.Zero
                ? State.IsLive ? "Live" : "--:--"
                : PlayerTimelineState.FormatTime(state.Position);
            if (!string.Equals(_lastPositionText, posText, StringComparison.Ordinal))
            {
                _lastPositionText = posText;
                _positionLabel.SetText(posText);
            }

            var maxSeconds = effectiveDuration.TotalSeconds;
            var value = Math.Clamp(state.Position.TotalSeconds, 0, Math.Max(0, maxSeconds));
            if (_lastTimelineValue.Equals(value)) return;
            _lastTimelineValue = value;
            _timeline.SetValue(value);
        }
        finally
        {
            _updatingControls = false;
        }
    }

    public void SeekAbsolute(double position, bool exact = true)
    {
        State.RegisterSeek(position);
        _seekAbsolute(position, exact);
    }

    public void CancelScrubbing(bool restorePlayback = true)
    {
        if (!IsScrubbing) return;
        var shouldResume = State.ResumeAfterScrub;
        var restoredPosition = State.CancelScrub();
        CancelThrottledSeek();
        _positionLabel.RemoveCssClass("player-time-scrubbing");
        _timeline.RemoveCssClass("dragging");
        _scrubCue.SetVisible(false);
        _updatingControls = true;
        try
        {
            _lastTimelineValue = restoredPosition.TotalSeconds;
            _timeline.SetValue(restoredPosition.TotalSeconds);
            _lastPositionText = PlayerTimelineState.FormatTime(restoredPosition);
            _positionLabel.SetText(_lastPositionText);
        }
        finally
        {
            _updatingControls = false;
        }

        if (!restorePlayback) return;
        State.RegisterSeek(restoredPosition.TotalSeconds);
        _seekAbsolute(restoredPosition.TotalSeconds, true);
        if (shouldResume) _setPaused?.Invoke(false);
    }

    public void Reset()
    {
        CancelScrubbing(false);
        State.Reset();
        _scrubCue.SetVisible(false);
        _updatingControls = true;
        try
        {
            _lastRangeMax = 0;
            _lastTimelineValue = 0;
            _lastSensitive = false;
            _lastPositionText = "--:--";
            _lastDurationText = "--:--";
            _timeline.SetRange(0, 0);
            _timeline.SetValue(0);
            _timeline.SetSensitive(false);
            _positionLabel.SetText("--:--");
            _durationLabel.SetText("--:--");
        }
        finally
        {
            _updatingControls = false;
        }
    }

    public void SetExpectedMedia(TimeSpan? expectedDuration, bool isLive)
    {
        State.SetExpectedMedia(expectedDuration, isLive);
        _updatingControls = true;
        try
        {
            if (isLive)
            {
                _lastDurationText = "Live";
                _lastPositionText = "Live";
                _lastRangeMax = 0;
                _durationLabel.SetText("Live");
                _positionLabel.SetText("Live");
                _timeline.SetRange(0, 0);
            }
            else if (expectedDuration is { } duration && duration > TimeSpan.Zero)
            {
                _lastDurationText = PlayerTimelineState.FormatTime(duration);
                _lastPositionText = "--:--";
                _lastRangeMax = duration.TotalSeconds;
                _durationLabel.SetText(_lastDurationText);
                _positionLabel.SetText("--:--");
                _timeline.SetRange(0, duration.TotalSeconds);
            }
            else
            {
                _lastDurationText = "--:--";
                _lastPositionText = "--:--";
                _lastRangeMax = 0;
                _durationLabel.SetText("--:--");
                _positionLabel.SetText("--:--");
                _timeline.SetRange(0, 0);
            }

            _lastTimelineValue = 0;
            _lastSensitive = false;
            _timeline.SetValue(0);
            _timeline.SetSensitive(false);
        }
        finally
        {
            _updatingControls = false;
        }
    }

    private void OnTimelineMotion(EventControllerMotion sender, EventControllerMotion.MotionSignalArgs args)
    {
        if (!_lifetime.IsActive || !State.HasMedia || State.Duration <= TimeSpan.Zero || !_timeline.GetSensitive())
        {
            _scrubCue.SetVisible(false);
            return;
        }

        _registerActivity();
        UpdateScrubCue(args.X);
    }

    private void OnTimelineLeave(object? sender, EventArgs args)
    {
        if (!IsScrubbing)
            _scrubCue.SetVisible(false);
    }

    private void UpdateScrubCue(double pointerX)
    {
        var currentPosition = IsScrubbing ? TimeSpan.FromSeconds(_timeline.GetValue()) : State.PlaybackPosition;
        var (trackStart, trackWidth) = PlayerTimelineGeometry.GetTrack(
            _timeline,
            _timelineOverlay,
            currentPosition,
            State.Duration);

        var targetTime =
            PlayerTimelineGeometry.GetPositionAtCoordinate(pointerX, trackStart, trackWidth, State.Duration);

        var cueWidth = _scrubCue.GetAllocatedWidth();
        var hostWidth = _timelineOverlay.GetAllocatedWidth();
        var badgeX = PlayerTimelineState.CalculateScrubCueBadgePosition(pointerX, cueWidth, hostWidth);
        _scrubCue.MarginStart = (int)Math.Round(badgeX);

        _scrubTimeLabel.SetText(PlayerTimelineState.FormatTime(targetTime));

        if (IsScrubbing)
        {
            var delta = State.CalculateScrubDelta(targetTime);
            _scrubDeltaLabel.SetText(PlayerTimelineState.FormatDelta(delta));
            _scrubDeltaLabel.SetVisible(true);
        }
        else
        {
            _scrubDeltaLabel.SetVisible(false);
        }

        var chapter = State.GetChapterAt(targetTime);
        if (chapter is not null && !string.IsNullOrWhiteSpace(chapter.Title))
        {
            _scrubChapterLabel.SetText(chapter.Title);
            _scrubChapterLabel.SetVisible(true);
        }
        else
        {
            _scrubChapterLabel.SetVisible(false);
        }

        _scrubCue.SetVisible(true);
    }

    private double? ConvertEventToOverlayX(Gdk.Event evt)
    {
        if (!evt.GetPosition(out var surfaceX, out var surfaceY))
            return null;

        if (_timeline.GetNative() is not { } native || native is not Widget nativeWidget)
            return surfaceX;

        native.GetSurfaceTransform(out var offsetX, out var offsetY);
        var point = new Point { X = (float)(surfaceX - offsetX), Y = (float)(surfaceY - offsetY) };
        return nativeWidget.ComputePoint(_timelineOverlay, point, out var transformed)
            ? transformed.X
            : null;
    }

    private static bool IsPrimaryButton(Gdk.Event evt)
    {
        return evt is not Gdk.ButtonEvent buttonEvent || buttonEvent.GetButton() == 1;
    }

    private bool OnTimelineEvent(EventControllerLegacy sender, EventControllerLegacy.EventSignalArgs args)
    {
        var evt = sender.GetCurrentEvent();
        if (evt is null) return false;
        switch (evt.GetEventType())
        {
            case Gdk.EventType.ButtonPress:
                if (IsPrimaryButton(evt))
                    BeginScrubbing(evt);
                break;

            case Gdk.EventType.TouchBegin:
                BeginScrubbing(evt);
                break;

            case Gdk.EventType.MotionNotify:
            case Gdk.EventType.TouchUpdate:
                if (IsScrubbing)
                {
                    _registerActivity();
                    if (ConvertEventToOverlayX(evt) is { } overlayX)
                        UpdateScrubCue(overlayX);
                }

                break;

            case Gdk.EventType.ButtonRelease:
                if (IsScrubbing && IsPrimaryButton(evt))
                    EndScrubbing();
                break;

            case Gdk.EventType.TouchEnd:
                if (IsScrubbing)
                    EndScrubbing();
                break;

            case Gdk.EventType.TouchCancel:
            case Gdk.EventType.GrabBroken:
                if (IsScrubbing)
                    CancelScrubbing();
                break;
        }

        return false;
    }

    private void BeginScrubbing(Gdk.Event evt)
    {
        if (!_lifetime.IsActive || !State.HasMedia || !_timeline.GetSensitive() || State.Duration <= TimeSpan.Zero)
            return;

        if (IsScrubbing) return;

        State.BeginScrub(_timeline.GetValue());
        if (State.ResumeAfterScrub)
            _setPaused?.Invoke(true);
        _positionLabel.AddCssClass("player-time-scrubbing");
        _timeline.AddCssClass("dragging");
        _registerActivity();
        if (ConvertEventToOverlayX(evt) is { } overlayX)
            UpdateScrubCue(overlayX);
    }

    private void EndScrubbing()
    {
        if (!IsScrubbing) return;
        _positionLabel.RemoveCssClass("player-time-scrubbing");
        _timeline.RemoveCssClass("dragging");
        _scrubCue.SetVisible(false);
        CancelThrottledSeek();

        var shouldResume = State.ResumeAfterScrub;
        var finalPosition = _timeline.GetValue();
        State.EndScrub(finalPosition);
        _seekAbsolute(finalPosition, true);
        if (shouldResume)
            _setPaused?.Invoke(false);
        _positionLabel.SetText(PlayerTimelineState.FormatTime(State.PlaybackPosition));
        _registerActivity();
    }

    private void OnTimelineValueChanged(object? sender, EventArgs args)
    {
        if (_updatingControls || !_timeline.GetSensitive()) return;

        var targetSeconds = _timeline.GetValue();
        _lastTimelineValue = targetSeconds;
        State.SetPositionDirect(TimeSpan.FromSeconds(targetSeconds));
        _lastPositionText = PlayerTimelineState.FormatTime(State.PlaybackPosition);
        _positionLabel.SetText(_lastPositionText);

        if (IsScrubbing)
        {
            State.UpdateScrub(targetSeconds);
            if (State.ShouldDispatchThrottledSeek(out var delay) && _throttledSeekDelay is null)
                SeekAbsolute(State.LatestScrubPositionSeconds, false);
            else if (_throttledSeekDelay is null)
                _throttledSeekDelay = _async.Delay(TimeSpan.FromMilliseconds(delay), () =>
                {
                    _throttledSeekDelay = null;
                    if (!_lifetime.IsActive || !IsScrubbing) return;
                    State.RecordThrottledSeekDispatched();
                    SeekAbsolute(State.LatestScrubPositionSeconds, false);
                });
        }
        else
        {
            SeekAbsolute(targetSeconds);
            _registerActivity();
        }
    }

    private void CancelThrottledSeek()
    {
        _throttledSeekDelay?.Cancel();
        _throttledSeekDelay = null;
    }
}