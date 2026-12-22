using Adw;
using Cairo;
using Giral;
using GObject;
using Gtk;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Player;

namespace SilverScreen.Player.Timeline;

/// <summary>
///     Custom-drawn segmented media timeline with YouTube-style chapter gaps,
///     hovered-chapter expansion, hover preview fill, SponsorBlock segments,
///     floating scrub cue, and GestureDrag scrubbing.
/// </summary>
[View(Composable = true)]
public sealed partial class PlayerTimelineView(
    PlayerViewModel viewModel,
    IPreferencesService preferences)
    : View<Box>
{
    private const uint HoverAnimationDurationMs = 150;
    private const uint DragAnimationDurationMs = 140;
    private const uint BufferAnimationDurationMs = 180;
    private const uint BufferFadeOutDurationMs = 220;
    private const uint BufferingPulseDurationMs = 1400;
    private const int DefaultScrubCueMarginBottom = 30;
    private const int HeatmapScrubCueMarginBottom = 58;
    private const double DefaultTimelineCenterOffsetFromBottom = 14.0;
    private const double HeatmapVisibilityThreshold = 0.005;

    private readonly PlayerTimelineState _state = new();
    private readonly TimelineBufferRange[] _singleBufferRange = new TimelineBufferRange[1];

    private TimedAnimation? _bufferAnimation;
    private TimedAnimation? _bufferFadeAnimation;
    private double _bufferOpacity;
    private double _displayedBufferEndFraction;
    private double _lastBufferStartFraction;
    private double _targetBufferEndFraction;
    private TimedAnimation? _bufferingPulseAnimation;
    private double _bufferingPulse;
    private TimedAnimation? _dragAnimation;
    private double _dragProgress;
    private double _dragStartX;
    private double _dragTarget;
    private TimedAnimation? _hoverAnimation;
    private double _hoverProgress;
    private double _hoverTarget;
    private double? _hoverX;
    private bool _isHovered;
    private bool _lastCanSeek;
    private string? _lastDurationText = "--:--";
    private string? _lastPositionText = "--:--";
    private string? _lastVideoId;
    private ScopedDelay? _throttledSeekDelay;

    public bool IsScrubbing => _state.IsScrubbing;

    protected override void OnInitialized()
    {
        PlayerTimelineCanvas.SetDrawFunc(OnDrawTimeline);
        PlayerHeatmapCanvas.SetDrawFunc(OnDrawHeatmap);

        var motion = EventControllerMotion.New();
        SignalHandler<EventControllerMotion, EventControllerMotion.EnterSignalArgs> onEnter = OnPointerEnter;
        SignalHandler<EventControllerMotion, EventControllerMotion.MotionSignalArgs> onMotion = OnPointerMotion;
        SignalHandler<EventControllerMotion> onLeave = OnPointerLeave;
        motion.OnEnter += onEnter;
        motion.OnMotion += onMotion;
        motion.OnLeave += onLeave;
        PlayerTimelineCanvas.AddController(motion);

        var drag = GestureDrag.New();
        drag.Button = 1;
        SignalHandler<GestureDrag, GestureDrag.DragBeginSignalArgs> onDragBegin = OnDragBegin;
        SignalHandler<GestureDrag, GestureDrag.DragUpdateSignalArgs> onDragUpdate = OnDragUpdate;
        SignalHandler<GestureDrag, GestureDrag.DragEndSignalArgs> onDragEnd = OnDragEnd;
        SignalHandler<Gesture, Gesture.CancelSignalArgs> onDragCancel = OnDragCancel;
        drag.OnDragBegin += onDragBegin;
        drag.OnDragUpdate += onDragUpdate;
        drag.OnDragEnd += onDragEnd;
        drag.OnCancel += onDragCancel;
        PlayerTimelineCanvas.AddController(drag);

        var bindings = ViewBindings.For(viewModel);
        bindings.Observe(static vm => vm.CurrentVideo, OnVideoChanged);
        bindings.Observe(static vm => vm.VideoDetails, _ => UpdateExpectedFromDetails());
        bindings.Observe(static vm => vm.PlaybackState, state =>
            UpdatePosition(state, viewModel.IsChromeVisible));
        bindings.Observe(static vm => vm.IsChromeVisible, visible =>
        {
            if (visible)
            {
                UpdatePosition(viewModel.PlaybackState, true);
            }
            else
            {
                StopBufferAnimations();
            }
        });
        bindings.Observe(static vm => vm.EffectiveChapters, chapters =>
        {
            _state.SetChapters(chapters);
            QueueTimelineAndHeatmapDraw();
        });
        bindings.Observe(static vm => vm.SponsorBlockSegments, _ => PlayerTimelineCanvas.QueueDraw());
        bindings.Observe(static vm => vm.ReplayHeatmap, segments =>
        {
            _state.SetHeatmap(segments);
            SyncHeatmapOverlay();
        });

        Action<double, bool> onSeekPerformed = (pos, _) =>
        {
            _state.RegisterSeek(pos);
            QueueTimelineAndHeatmapDraw();
        };
        viewModel.SeekPerformed += onSeekPerformed;

        EventHandler<AppPreferences> onPrefsChanged = (_, _) => RequestCanvasRedraw();
        preferences.PreferencesChanged += onPrefsChanged;

        Lifetime.OnRetire(() =>
        {
            CancelThrottledSeek();
            StopAnimations();

            motion.OnEnter -= onEnter;
            motion.OnMotion -= onMotion;
            motion.OnLeave -= onLeave;
            PlayerTimelineCanvas.RemoveController(motion);

            drag.OnDragBegin -= onDragBegin;
            drag.OnDragUpdate -= onDragUpdate;
            drag.OnDragEnd -= onDragEnd;
            drag.OnCancel -= onDragCancel;
            PlayerTimelineCanvas.RemoveController(drag);

            viewModel.SeekPerformed -= onSeekPerformed;
            preferences.PreferencesChanged -= onPrefsChanged;
        });
    }

    private void OnVideoChanged(SilverScreen.Core.Domain.VideoSummary? video)
    {
        if (video is null)
        {
            _lastVideoId = null;
            Reset();
            return;
        }

        if (!string.Equals(_lastVideoId, video.Id, StringComparison.Ordinal))
        {
            _lastVideoId = video.Id;
            Reset();
            SetExpectedMedia(video.Duration, false);
        }
        else if (!viewModel.HasMedia)
        {
            SetExpectedMedia(video.Duration, viewModel.VideoDetails.Details?.IsLive ?? false);
        }
    }

    private void UpdateExpectedFromDetails()
    {
        if (viewModel.HasMedia || viewModel.CurrentVideo is not { } video) return;
        if (viewModel.VideoDetails.Details is { } details)
            SetExpectedMedia(video.Duration, details.IsLive);
    }

    public void UpdatePosition(MpvState state, bool updateWidgets = true)
    {
        if (!Lifetime.IsActive) return;

        var effectiveDuration = state.Duration > TimeSpan.Zero
            ? state.Duration
            : state.HasMedia && state.IsLive
                ? TimeSpan.Zero
                : _state.ExpectedDuration ?? TimeSpan.Zero;

        var effectiveChapters = state.Chapters.Count > 0 ? state.Chapters : viewModel.EffectiveChapters;

        var accepted = _state.UpdatePlaybackState(
            state.HasMedia,
            state.Position,
            effectiveDuration,
            effectiveChapters,
            out var positionAccepted,
            state.IsLive,
            state.IsPaused,
            state.IsSeekable,
            state.IsLoading,
            state.BufferedUntil,
            state.IsBuffering,
            state.IsNetworkStream) && positionAccepted;

        SyncBufferIndicator(updateWidgets);

        if (!updateWidgets)
            return;

        SyncCursor();

        string durationText;
        if (state.Duration > TimeSpan.Zero)
            durationText = PlayerTimelineState.FormatTime(state.Duration);
        else if (_state.IsLive)
            durationText = "Live";
        else if (_state.ExpectedDuration is { } expected && expected > TimeSpan.Zero)
            durationText = PlayerTimelineState.FormatTime(expected);
        else
            durationText = state.IsLoading
                ? "--:--"
                : PlayerTimelineState.FormatDurationLabel(state.Duration, _state.IsLive);

        SetDurationText(durationText);

        if (accepted)
        {
            var posText = state.IsLoading && state.Position <= TimeSpan.Zero
                ? _state.IsLive ? "Live" : "--:--"
                : PlayerTimelineState.FormatTime(state.Position);
            SetPositionText(posText);
        }

        SyncHeatmapOverlay();
        PlayerTimelineCanvas.QueueDraw();
    }

    public void SetExpectedMedia(TimeSpan duration, bool isLive)
    {
        _state.SetExpectedMedia(duration > TimeSpan.Zero ? duration : null, isLive);
        SyncCursor();

        if (isLive)
        {
            SetDurationText("Live");
            SetPositionText("Live");
        }
        else if (duration > TimeSpan.Zero)
        {
            SetDurationText(PlayerTimelineState.FormatTime(duration));
            SetPositionText("--:--");
        }
        else
        {
            SetDurationText("--:--");
            SetPositionText("--:--");
        }

        PlayerTimelineCanvas.QueueDraw();
    }

    public void Reset()
    {
        CancelScrubbing(false);
        _state.Reset();
        _isHovered = false;
        _hoverX = null;
        StopAnimations();
        _hoverProgress = 0;
        _hoverTarget = 0;
        _dragProgress = 0;
        _dragTarget = 0;
        _displayedBufferEndFraction = 0;
        _lastBufferStartFraction = 0;
        _targetBufferEndFraction = 0;
        _bufferOpacity = 0;
        _bufferingPulse = 0;
        SyncCursor();
        SyncHeatmapOverlay();
        PlayerScrubCue.SetVisible(false);
        SetPositionText("--:--");
        SetDurationText("--:--");
        PlayerTimelineCanvas.QueueDraw();
    }

    public void SeekAbsolute(double position, bool exact = true)
    {
        viewModel.SeekAbsolute(position, exact);
    }

    public void CancelScrubbing(bool restorePlayback = true)
    {
        if (!_state.IsScrubbing) return;

        var shouldResume = _state.ResumeAfterScrub;
        var restoredPosition = _state.CancelScrub();
        viewModel.IsScrubbing = false;
        CancelThrottledSeek();

        PlayerPositionLabel.RemoveCssClass("player-time-scrubbing");
        AnimateDrag(0.0);
        if (!_isHovered)
            PlayerScrubCue.SetVisible(false);
        else if (_hoverX is { } hx)
            UpdateScrubCue(hx);

        SetPositionText(PlayerTimelineState.FormatTime(restoredPosition));
        QueueTimelineAndHeatmapDraw();

        if (!restorePlayback) return;
        viewModel.SeekAbsolute(restoredPosition.TotalSeconds, true);
        if (shouldResume) viewModel.SetPaused(false);
    }

    private void OnDrawTimeline(DrawingArea area, Context cr, int width, int height)
    {
        var model = BuildRenderModel(width);
        PlayerTimelineRenderer.Render(cr, width, height, in model);
    }

    private void OnDrawHeatmap(DrawingArea area, Context cr, int width, int height)
    {
        var model = BuildRenderModel(width);
        var canvasHeight = PlayerTimelineCanvas.GetAllocatedHeight();
        var centerOffset = canvasHeight > 0 ? canvasHeight / 2.0 : DefaultTimelineCenterOffsetFromBottom;
        var barCenterY = height - centerOffset;
        PlayerTimelineRenderer.RenderHeatmap(cr, width, height, barCenterY, in model);
    }

    private PlayerTimelineRenderModel BuildRenderModel(int width)
    {
        var duration = _state.EffectiveDuration;
        var progressFraction = PlayerTimelineState.CalculateProgressFraction(_state.DisplayPosition, duration);
        double? hoverFraction = _isHovered && _hoverX is { } hx && _state.CanSeek
            ? PlayerTimelineState.GetFractionAtX(hx, width, PlayerTimelineRenderer.HorizontalPadding)
            : null;

        var showSponsorBlock = preferences.GetPreferences().SponsorBlockSegmentDisplayEnabled;
        IReadOnlyList<TimelineBufferRange> bufferedRanges = [];
        if (_state.GetBufferedRange() is { } range)
        {
            var endFraction = _displayedBufferEndFraction > 0.0
                ? Math.Clamp(_displayedBufferEndFraction, 0.0, 1.0)
                : range.EndFraction;
            if (endFraction > range.StartFraction)
            {
                _singleBufferRange[0] = new TimelineBufferRange(range.StartFraction, endFraction);
                bufferedRanges = _singleBufferRange;
            }
        }
        else if (_bufferOpacity > 0.001 && _displayedBufferEndFraction > _lastBufferStartFraction)
        {
            _singleBufferRange[0] = new TimelineBufferRange(_lastBufferStartFraction, _displayedBufferEndFraction);
            bufferedRanges = _singleBufferRange;
        }

        return new PlayerTimelineRenderModel(
            progressFraction,
            hoverFraction,
            _hoverProgress,
            _dragProgress,
            _state.CanSeek,
            _state.IsLive,
            duration,
            _state.ChapterSegments,
            viewModel.SponsorBlockSegments,
            showSponsorBlock,
            bufferedRanges,
            _state.IsBuffering,
            _bufferingPulse,
            _bufferOpacity,
            _state.HeatmapCurve);
    }

    private void OnPointerEnter(EventControllerMotion sender, EventControllerMotion.EnterSignalArgs args)
    {
        HandlePointerMove(args.X);
    }

    private void OnPointerMotion(EventControllerMotion sender, EventControllerMotion.MotionSignalArgs args)
    {
        HandlePointerMove(args.X);
    }

    private void HandlePointerMove(double x)
    {
        if (!Lifetime.IsActive) return;

        _isHovered = true;
        _hoverX = x;

        if (!_state.CanSeek)
        {
            PlayerScrubCue.SetVisible(false);
            return;
        }

        AnimateHover(1.0);
        viewModel.RegisterChromeActivity();

        if (!_state.IsScrubbing)
            UpdateScrubCue(x);

        QueueTimelineAndHeatmapDraw();
    }

    private void OnPointerLeave(EventControllerMotion sender, EventArgs args)
    {
        _isHovered = false;
        _hoverX = null;
        AnimateHover(0.0);

        if (!_state.IsScrubbing)
            PlayerScrubCue.SetVisible(false);

        QueueTimelineAndHeatmapDraw();
    }

    private void OnDragBegin(GestureDrag sender, GestureDrag.DragBeginSignalArgs args)
    {
        if (!Lifetime.IsActive || !_state.CanSeek)
        {
            sender.SetState(EventSequenceState.Denied);
            return;
        }

        _dragStartX = args.StartX;
        var targetSeconds = GetSecondsAtX(_dragStartX);

        _state.BeginScrub(targetSeconds);
        viewModel.IsScrubbing = true;
        if (_state.ResumeAfterScrub)
            viewModel.SetPaused(true);

        PlayerPositionLabel.AddCssClass("player-time-scrubbing");
        AnimateDrag(1.0);

        var targetTime = TimeSpan.FromSeconds(targetSeconds);
        SetPositionText(PlayerTimelineState.FormatTime(targetTime));
        UpdateScrubCue(_dragStartX);
        DispatchThrottledSeek(targetSeconds);

        viewModel.RegisterChromeActivity();
        QueueTimelineAndHeatmapDraw();
    }

    private void OnDragUpdate(GestureDrag sender, GestureDrag.DragUpdateSignalArgs args)
    {
        if (!Lifetime.IsActive || !_state.IsScrubbing) return;

        var currentX = _dragStartX + args.OffsetX;
        var targetSeconds = GetSecondsAtX(currentX);

        _state.UpdateScrub(targetSeconds);
        SetPositionText(PlayerTimelineState.FormatTime(TimeSpan.FromSeconds(targetSeconds)));
        UpdateScrubCue(currentX);
        DispatchThrottledSeek(targetSeconds);

        viewModel.RegisterChromeActivity();
        QueueTimelineAndHeatmapDraw();
    }

    private void OnDragEnd(GestureDrag sender, GestureDrag.DragEndSignalArgs args)
    {
        if (!Lifetime.IsActive || !_state.IsScrubbing) return;

        var finalX = _dragStartX + args.OffsetX;
        var finalSeconds = GetSecondsAtX(finalX);

        CancelThrottledSeek();
        PlayerPositionLabel.RemoveCssClass("player-time-scrubbing");
        AnimateDrag(0.0);

        var shouldResume = _state.ResumeAfterScrub;
        _state.EndScrub(finalSeconds);
        viewModel.IsScrubbing = false;
        viewModel.SeekAbsolute(finalSeconds, true);
        if (shouldResume)
            viewModel.SetPaused(false);

        SetPositionText(PlayerTimelineState.FormatTime(_state.PlaybackPosition));

        if (_isHovered && _hoverX is { } hx)
            UpdateScrubCue(hx);
        else
            PlayerScrubCue.SetVisible(false);

        viewModel.RegisterChromeActivity();
        QueueTimelineAndHeatmapDraw();
    }

    private void OnDragCancel(Gesture sender, Gesture.CancelSignalArgs args)
    {
        CancelScrubbing();
    }

    private double GetSecondsAtX(double x)
    {
        var width = PlayerTimelineCanvas.GetAllocatedWidth();
        var duration = _state.EffectiveDuration;
        if (width <= 0 || duration <= TimeSpan.Zero) return 0.0;

        var fraction = PlayerTimelineState.GetFractionAtX(x, width, PlayerTimelineRenderer.HorizontalPadding);
        return fraction * duration.TotalSeconds;
    }

    private void UpdateScrubCue(double pointerX)
    {
        var hostWidth = PlayerTimelineOverlay.GetAllocatedWidth();
        var canvasWidth = PlayerTimelineCanvas.GetAllocatedWidth();
        var duration = _state.EffectiveDuration;
        if (canvasWidth <= 0 || duration <= TimeSpan.Zero)
        {
            PlayerScrubCue.SetVisible(false);
            return;
        }

        var fraction = PlayerTimelineState.GetFractionAtX(pointerX, canvasWidth, PlayerTimelineRenderer.HorizontalPadding);
        var targetTime = TimeSpan.FromSeconds(fraction * duration.TotalSeconds);
        var clampedX = PlayerTimelineState.GetXAtFraction(fraction, canvasWidth, PlayerTimelineRenderer.HorizontalPadding);

        var cueWidth = PlayerScrubCue.GetAllocatedWidth();
        var badgeX = PlayerTimelineState.CalculateScrubCueBadgePosition(clampedX, cueWidth, hostWidth);
        PlayerScrubCue.MarginStart = (int)Math.Round(badgeX);
        SyncScrubCueClearance();

        PlayerScrubTimeLabel.SetText(PlayerTimelineState.FormatTime(targetTime));

        if (_state.IsScrubbing)
        {
            var delta = _state.CalculateScrubDelta(targetTime);
            PlayerScrubDeltaLabel.SetText(PlayerTimelineState.FormatDelta(delta));
            PlayerScrubDeltaLabel.SetVisible(true);
        }
        else
        {
            PlayerScrubDeltaLabel.SetVisible(false);
        }

        var chapter = _state.GetChapterAt(targetTime);
        if (chapter is not null && !string.IsNullOrWhiteSpace(chapter.Title))
        {
            PlayerScrubChapterLabel.SetText(chapter.Title);
            PlayerScrubChapterLabel.SetVisible(true);
        }
        else
        {
            PlayerScrubChapterLabel.SetVisible(false);
        }

        PlayerScrubCue.SetVisible(true);
    }

    private void DispatchThrottledSeek(double targetSeconds)
    {
        if (_state.ShouldDispatchThrottledSeek(out var delay) && _throttledSeekDelay is null)
        {
            SeekAbsolute(targetSeconds, false);
        }
        else if (_throttledSeekDelay is null)
        {
            _throttledSeekDelay = ViewAsync.Delay(TimeSpan.FromMilliseconds(delay), () =>
            {
                _throttledSeekDelay = null;
                if (!Lifetime.IsActive || !_state.IsScrubbing) return;
                _state.RecordThrottledSeekDispatched();
                SeekAbsolute(_state.LatestScrubPositionSeconds, false);
            });
        }
    }

    private void CancelThrottledSeek()
    {
        _throttledSeekDelay?.Cancel();
        _throttledSeekDelay = null;
    }

    private void AnimateHover(double target)
    {
        if (Math.Abs(_hoverTarget - target) < 0.001)
            return;

        _hoverTarget = target;
        _hoverAnimation?.Pause();
        if (Math.Abs(_hoverProgress - target) < 0.005)
        {
            _hoverProgress = target;
            _hoverAnimation = null;
            return;
        }

        var animTarget = CallbackAnimationTarget.New(value =>
        {
            if (!Lifetime.IsActive) return;
            _hoverProgress = value;
            QueueTimelineAndHeatmapDraw();
        });
        var anim = TimedAnimation.New(PlayerTimelineCanvas, _hoverProgress, target, HoverAnimationDurationMs, animTarget);
        anim.SetEasing(Easing.EaseOutCubic);
        anim.OnDone += (_, _) =>
        {
            if (!Lifetime.IsActive) return;
            _hoverProgress = target;
            _hoverAnimation = null;
            QueueTimelineAndHeatmapDraw();
        };
        _hoverAnimation = anim;
        anim.Play();
    }

    private void AnimateDrag(double target)
    {
        if (Math.Abs(_dragTarget - target) < 0.001)
            return;

        _dragTarget = target;
        _dragAnimation?.Pause();
        if (Math.Abs(_dragProgress - target) < 0.005)
        {
            _dragProgress = target;
            _dragAnimation = null;
            return;
        }

        var animTarget = CallbackAnimationTarget.New(value =>
        {
            if (!Lifetime.IsActive) return;
            _dragProgress = value;
            QueueTimelineAndHeatmapDraw();
        });
        var anim = TimedAnimation.New(PlayerTimelineCanvas, _dragProgress, target, DragAnimationDurationMs, animTarget);
        anim.SetEasing(Easing.EaseOutCubic);
        anim.OnDone += (_, _) =>
        {
            if (!Lifetime.IsActive) return;
            _dragProgress = target;
            _dragAnimation = null;
            QueueTimelineAndHeatmapDraw();
        };
        _dragAnimation = anim;
        anim.Play();
    }

    private void SyncBufferIndicator(bool animate)
    {
        var targetRange = _state.GetBufferedRange();
        if (targetRange is null)
        {
            _bufferAnimation?.Pause();
            _bufferAnimation = null;

            var shouldFadeOut = animate &&
                                AreAnimationsEnabled() &&
                                _bufferOpacity > 0.001 &&
                                _state.HasMedia &&
                                _state.IsNetworkStream &&
                                !_state.IsLive &&
                                _state.IsFullyBuffered &&
                                _displayedBufferEndFraction > _lastBufferStartFraction;

            if (shouldFadeOut)
            {
                _displayedBufferEndFraction = 1.0;
                _targetBufferEndFraction = 1.0;
                FadeOutBufferIndicator();
            }
            else
            {
                _bufferFadeAnimation?.Pause();
                _bufferFadeAnimation = null;
                _bufferOpacity = 0;
                _displayedBufferEndFraction = 0;
                _lastBufferStartFraction = 0;
                _targetBufferEndFraction = 0;
            }
        }
        else
        {
            _bufferFadeAnimation?.Pause();
            _bufferFadeAnimation = null;
            _bufferOpacity = 1.0;
            _lastBufferStartFraction = targetRange.Value.StartFraction;

            var targetEnd = targetRange.Value.EndFraction;
            var shouldSnap = !animate ||
                             !AreAnimationsEnabled() ||
                             _displayedBufferEndFraction <= 0.0001 ||
                             targetEnd < _displayedBufferEndFraction - 0.001 ||
                             Math.Abs(_displayedBufferEndFraction - targetEnd) < 0.002;

            if (shouldSnap)
            {
                _bufferAnimation?.Pause();
                _bufferAnimation = null;
                _displayedBufferEndFraction = targetEnd;
                _targetBufferEndFraction = targetEnd;
            }
            else if (Math.Abs(_targetBufferEndFraction - targetEnd) >= 0.001)
            {
                AnimateBufferEnd(targetEnd);
            }
        }

        var shouldPulse = animate &&
                          _state.IsBuffering &&
                          _state.HasMedia &&
                          !_state.IsLive &&
                          AreAnimationsEnabled();
        if (shouldPulse)
            StartBufferingPulseIfNeeded();
        else
            StopBufferingPulse();
    }

    private void AnimateBufferEnd(double target)
    {
        _targetBufferEndFraction = target;
        _bufferAnimation?.Pause();

        var animTarget = CallbackAnimationTarget.New(value =>
        {
            if (!Lifetime.IsActive) return;
            _displayedBufferEndFraction = value;
            PlayerTimelineCanvas.QueueDraw();
        });
        var anim = TimedAnimation.New(
            PlayerTimelineCanvas,
            _displayedBufferEndFraction,
            target,
            BufferAnimationDurationMs,
            animTarget);
        anim.SetEasing(Easing.EaseOutCubic);
        anim.OnDone += (_, _) =>
        {
            if (!Lifetime.IsActive) return;
            _displayedBufferEndFraction = target;
            _bufferAnimation = null;
            PlayerTimelineCanvas.QueueDraw();
        };
        _bufferAnimation = anim;
        anim.Play();
    }

    private void FadeOutBufferIndicator()
    {
        if (_bufferFadeAnimation is not null)
            return;

        var animTarget = CallbackAnimationTarget.New(value =>
        {
            if (!Lifetime.IsActive) return;
            _bufferOpacity = value;
            PlayerTimelineCanvas.QueueDraw();
        });
        var anim = TimedAnimation.New(
            PlayerTimelineCanvas,
            _bufferOpacity,
            0.0,
            BufferFadeOutDurationMs,
            animTarget);
        anim.SetEasing(Easing.EaseOutCubic);
        anim.OnDone += (_, _) =>
        {
            if (!Lifetime.IsActive) return;
            _bufferFadeAnimation = null;
            _bufferOpacity = 0.0;
            _displayedBufferEndFraction = 0.0;
            _lastBufferStartFraction = 0.0;
            _targetBufferEndFraction = 0.0;
            PlayerTimelineCanvas.QueueDraw();
        };
        _bufferFadeAnimation = anim;
        anim.Play();
    }

    private void StartBufferingPulseIfNeeded()
    {
        if (_bufferingPulseAnimation is not null)
            return;

        var animTarget = CallbackAnimationTarget.New(value =>
        {
            if (!Lifetime.IsActive) return;
            _bufferingPulse = value;
            PlayerTimelineCanvas.QueueDraw();
        });
        var anim = TimedAnimation.New(
            PlayerTimelineCanvas,
            0.0,
            1.0,
            BufferingPulseDurationMs,
            animTarget);
        anim.SetEasing(Easing.Linear);
        anim.OnDone += (_, _) =>
        {
            if (!Lifetime.IsActive) return;
            _bufferingPulseAnimation = null;
            _bufferingPulse = 0.0;
            if (_state.IsBuffering && _state.HasMedia && !_state.IsLive && viewModel.IsChromeVisible && AreAnimationsEnabled())
                StartBufferingPulseIfNeeded();
            else
                PlayerTimelineCanvas.QueueDraw();
        };
        _bufferingPulseAnimation = anim;
        anim.Play();
    }

    private void StopBufferingPulse()
    {
        if (_bufferingPulseAnimation is null && _bufferingPulse == 0.0)
            return;

        _bufferingPulseAnimation?.Pause();
        _bufferingPulseAnimation = null;
        _bufferingPulse = 0.0;
    }

    private void StopBufferAnimations()
    {
        _bufferAnimation?.Pause();
        _bufferAnimation = null;
        _bufferFadeAnimation?.Pause();
        _bufferFadeAnimation = null;
        if (_state.GetBufferedRange() is { } range)
        {
            _bufferOpacity = 1.0;
            _lastBufferStartFraction = range.StartFraction;
            _displayedBufferEndFraction = range.EndFraction;
            _targetBufferEndFraction = range.EndFraction;
        }
        else
        {
            _bufferOpacity = 0.0;
            _displayedBufferEndFraction = 0.0;
            _lastBufferStartFraction = 0.0;
            _targetBufferEndFraction = 0.0;
        }
        StopBufferingPulse();
    }

    private static bool AreAnimationsEnabled()
    {
        return Settings.GetDefault()?.GtkEnableAnimations ?? true;
    }

    private void StopAnimations()
    {
        _hoverAnimation?.Pause();
        _hoverAnimation = null;
        _dragAnimation?.Pause();
        _dragAnimation = null;
        _bufferAnimation?.Pause();
        _bufferAnimation = null;
        _bufferFadeAnimation?.Pause();
        _bufferFadeAnimation = null;
        StopBufferingPulse();
    }

    private void SyncCursor()
    {
        var canSeek = _state.CanSeek;
        if (_lastCanSeek == canSeek) return;
        _lastCanSeek = canSeek;
        PlayerTimelineCanvas.SetCursorFromName(canSeek ? "pointer" : null);
    }

    private void SetPositionText(string text)
    {
        if (string.Equals(_lastPositionText, text, StringComparison.Ordinal)) return;
        _lastPositionText = text;
        PlayerPositionLabel.SetText(text);
    }

    private void SetDurationText(string text)
    {
        if (string.Equals(_lastDurationText, text, StringComparison.Ordinal)) return;
        _lastDurationText = text;
        PlayerDurationLabel.SetText(text);
    }

    private void SyncScrubCueClearance()
    {
        var targetMargin = _state.HasHeatmap ? HeatmapScrubCueMarginBottom : DefaultScrubCueMarginBottom;
        if (PlayerScrubCue.MarginBottom != targetMargin)
            PlayerScrubCue.MarginBottom = targetMargin;
    }

    private void SyncHeatmapOverlay()
    {
        SyncScrubCueClearance();

        var shouldShow = _state.HasHeatmap && Math.Max(_hoverProgress, _dragProgress) > HeatmapVisibilityThreshold;
        if (PlayerHeatmapCanvas.GetVisible() != shouldShow)
            PlayerHeatmapCanvas.SetVisible(shouldShow);

        if (shouldShow)
            PlayerHeatmapCanvas.QueueDraw();
    }

    private void QueueTimelineAndHeatmapDraw()
    {
        PlayerTimelineCanvas.QueueDraw();
        SyncHeatmapOverlay();
    }

    private void RequestCanvasRedraw()
    {
        ViewAsync.Post(() =>
        {
            if (Lifetime.IsActive)
                PlayerTimelineCanvas.QueueDraw();
        });
    }
}
