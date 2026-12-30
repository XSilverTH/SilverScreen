using Adw;
using Cairo;
using Giral;
using GObject;
using Gtk;
using SilverScreen.Common;
using SilverScreen.Core.Domain;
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
    private readonly TimelineBufferRange[] _singleBufferRange = new TimelineBufferRange[1];

    private readonly PlayerTimelineState _state = new();
    private DoubleAnimator _bufferEndAnim = null!;
    private DoubleAnimator _bufferFadeAnim = null!;
    private DoubleAnimator _bufferingPulseAnim = null!;
    private DoubleAnimator _dragAnim = null!;
    private double _dragStartX;

    private DoubleAnimator _hoverAnim = null!;
    private double? _hoverX;
    private bool _isHovered;
    private double _lastBufferStartFraction;
    private bool _lastCanSeek;
    private string? _lastDurationText = "--:--";
    private string? _lastPositionText = "--:--";
    private string? _lastVideoId;
    private ScopedDelay? _throttledSeekDelay;

    public bool IsScrubbing => _state.IsScrubbing;

    protected override void OnInitialized()
    {
        _hoverAnim = new DoubleAnimator(PlayerTimelineCanvas);
        _dragAnim = new DoubleAnimator(PlayerTimelineCanvas);
        _bufferEndAnim = new DoubleAnimator(PlayerTimelineCanvas);
        _bufferFadeAnim = new DoubleAnimator(PlayerTimelineCanvas);
        _bufferingPulseAnim = new DoubleAnimator(PlayerTimelineCanvas);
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
                UpdatePosition(viewModel.PlaybackState);
            else
                StopBufferAnimations();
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

    private void OnVideoChanged(VideoSummary? video)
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

    private void UpdatePosition(MpvState state, bool updateWidgets = true)
    {
        if (!Lifetime.IsActive) return;

        var effectiveDuration = state.Duration > TimeSpan.Zero
            ? state.Duration
            : state is { HasMedia: true, IsLive: true }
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
            state.IsNetworkStream,
            state.IsDvrEnabled || viewModel.Live.IsDvrEnabled) && positionAccepted;

        SyncBufferIndicator(updateWidgets);

        if (!updateWidgets)
            return;

        SyncCursor();
        SyncLivePill();

        string durationText;
        if (state.Duration > TimeSpan.Zero)
            durationText = PlayerTimelineState.FormatTime(state.Duration);
        else if (_state.IsLive)
            durationText = string.Empty;
        else if (_state.ExpectedDuration is { } expected && expected > TimeSpan.Zero)
            durationText = PlayerTimelineState.FormatTime(expected);
        else
            durationText = state.IsLoading
                ? "--:--"
                : PlayerTimelineState.FormatDurationLabel(state.Duration, _state.IsLive);

        SetDurationText(durationText);

        if (accepted && !_state.IsLive)
        {
            var posText = state.IsLoading && state.Position <= TimeSpan.Zero
                ? "--:--"
                : PlayerTimelineState.FormatTime(state.Position);
            SetPositionText(posText);
        }

        SyncHeatmapOverlay();
        PlayerTimelineCanvas.QueueDraw();
    }

    private void SyncLivePill()
    {
        var isLive = _state.IsLive;
        PlayerLivePillButton.Visible = isLive;
        PlayerLiveSpacer.Visible = isLive;
        PlayerPositionLabel.Visible = !isLive;
        if (!isLive)
            return;

        var atLive = _state.IsAtLiveEdge;
        PlayerLivePillDot.SetCssClass("dimmed-live-dot", !atLive);
        var label = atLive ? "Live" : PlayerTimelineState.FormatBehindLive(_state.BehindLiveOffset);
        PlayerLivePillLabel.SetText(label);
        PlayerLivePillButton.Sensitive = !atLive || _state.IsPaused;
        PlayerLivePillButton.TooltipText = atLive ? null : "Jump to live";
    }

    private void OnLivePillClicked(Button sender, EventArgs args)
    {
        viewModel.SeekToLiveEdge();
    }

    private void SetExpectedMedia(TimeSpan duration, bool isLive)
    {
        _state.SetExpectedMedia(duration > TimeSpan.Zero ? duration : null, isLive);
        SyncCursor();

        if (isLive)
        {
            SyncLivePill();
            SetDurationText(string.Empty);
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

    private void Reset()
    {
        CancelScrubbing(false);
        _state.Reset();
        _isHovered = false;
        _hoverX = null;
        StopAnimations();
        _hoverAnim.SetImmediate(0);
        _dragAnim.SetImmediate(0);
        _bufferEndAnim.SetImmediate(0);
        _bufferFadeAnim.SetImmediate(0);
        _bufferingPulseAnim.SetImmediate(0);
        _lastBufferStartFraction = 0;
        SyncCursor();
        SyncHeatmapOverlay();
        PlayerScrubCue.SetVisible(false);
        SetPositionText("--:--");
        SetDurationText("--:--");
        PlayerTimelineCanvas.QueueDraw();
    }

    private void SeekAbsolute(double position, bool exact = true)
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
        var displayedBufferEnd = _bufferEndAnim.Value;
        var bufferOpacity = _bufferFadeAnim.Value;
        if (_state.GetBufferedRange() is { } range)
        {
            var endFraction = displayedBufferEnd > 0.0
                ? Math.Clamp(displayedBufferEnd, 0.0, 1.0)
                : range.EndFraction;
            if (endFraction > range.StartFraction)
            {
                _singleBufferRange[0] = range with { EndFraction = endFraction };
                bufferedRanges = _singleBufferRange;
            }
        }
        else if (bufferOpacity > 0.001 && displayedBufferEnd > _lastBufferStartFraction)
        {
            _singleBufferRange[0] = new TimelineBufferRange(_lastBufferStartFraction, displayedBufferEnd);
            bufferedRanges = _singleBufferRange;
        }

        return new PlayerTimelineRenderModel(
            progressFraction,
            hoverFraction,
            _hoverAnim.Value,
            _dragAnim.Value,
            _state.CanSeek,
            _state.IsLive,
            duration,
            _state.ChapterSegments,
            viewModel.SponsorBlockSegments,
            showSponsorBlock,
            bufferedRanges,
            _state.IsBuffering,
            _bufferingPulseAnim.Value,
            bufferOpacity,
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

        var fraction =
            PlayerTimelineState.GetFractionAtX(pointerX, canvasWidth, PlayerTimelineRenderer.HorizontalPadding);
        var targetTime = TimeSpan.FromSeconds(fraction * duration.TotalSeconds);
        var clampedX =
            PlayerTimelineState.GetXAtFraction(fraction, canvasWidth, PlayerTimelineRenderer.HorizontalPadding);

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
            SeekAbsolute(targetSeconds, false);
        else if (_throttledSeekDelay is null)
            _throttledSeekDelay = ViewAsync.Delay(TimeSpan.FromMilliseconds(delay), () =>
            {
                _throttledSeekDelay = null;
                if (!Lifetime.IsActive || !_state.IsScrubbing) return;
                _state.RecordThrottledSeekDispatched();
                SeekAbsolute(_state.LatestScrubPositionSeconds, false);
            });
    }

    private void CancelThrottledSeek()
    {
        _throttledSeekDelay?.Cancel();
        _throttledSeekDelay = null;
    }

    private void AnimateHover(double target)
    {
        _hoverAnim.AnimateTo(target, HoverAnimationDurationMs, Easing.EaseOutCubic, _ =>
        {
            if (Lifetime.IsActive) QueueTimelineAndHeatmapDraw();
        });
    }

    private void AnimateDrag(double target)
    {
        _dragAnim.AnimateTo(target, DragAnimationDurationMs, Easing.EaseOutCubic, _ =>
        {
            if (Lifetime.IsActive) QueueTimelineAndHeatmapDraw();
        });
    }

    private void SyncBufferIndicator(bool animate)
    {
        var targetRange = _state.GetBufferedRange();
        if (targetRange is null)
        {
            _bufferEndAnim.Stop();
            var shouldFadeOut = animate && AreAnimationsEnabled() && _bufferFadeAnim.Value > 0.001 &&
                                _state is
                                {
                                    HasMedia: true, IsNetworkStream: true, IsLive: false, IsFullyBuffered: true
                                } &&
                                _bufferEndAnim.Value > _lastBufferStartFraction;

            if (shouldFadeOut)
            {
                _bufferEndAnim.SetImmediate(1.0);
                _bufferFadeAnim.AnimateTo(0.0, BufferFadeOutDurationMs, Easing.EaseOutCubic,
                    _ =>
                    {
                        if (Lifetime.IsActive) PlayerTimelineCanvas.QueueDraw();
                    },
                    () =>
                    {
                        if (!Lifetime.IsActive) return;
                        _bufferEndAnim.SetImmediate(0);
                        _lastBufferStartFraction = 0;
                        PlayerTimelineCanvas.QueueDraw();
                    });
            }
            else
            {
                _bufferFadeAnim.SetImmediate(0);
                _bufferEndAnim.SetImmediate(0);
                _lastBufferStartFraction = 0;
            }
        }
        else
        {
            _bufferFadeAnim.SetImmediate(1.0);
            _lastBufferStartFraction = targetRange.Value.StartFraction;

            var targetEnd = targetRange.Value.EndFraction;
            var shouldSnap = !animate || !AreAnimationsEnabled() ||
                             _bufferEndAnim.Value <= 0.0001 ||
                             targetEnd < _bufferEndAnim.Value - 0.001 ||
                             Math.Abs(_bufferEndAnim.Value - targetEnd) < 0.002;

            if (shouldSnap)
                _bufferEndAnim.SetImmediate(targetEnd);
            else
                _bufferEndAnim.AnimateTo(targetEnd, BufferAnimationDurationMs, Easing.EaseOutCubic,
                    _ =>
                    {
                        if (Lifetime.IsActive) PlayerTimelineCanvas.QueueDraw();
                    });
        }

        if (animate && _state is { IsBuffering: true, HasMedia: true, IsLive: false } && AreAnimationsEnabled())
            _bufferingPulseAnim.Loop(0.0, 1.0, BufferingPulseDurationMs, Easing.Linear,
                _ =>
                {
                    if (Lifetime.IsActive) PlayerTimelineCanvas.QueueDraw();
                });
        else
            _bufferingPulseAnim.SetImmediate(0.0);
    }

    private void StopBufferAnimations()
    {
        if (_state.GetBufferedRange() is { } range)
        {
            _bufferFadeAnim.SetImmediate(1.0);
            _lastBufferStartFraction = range.StartFraction;
            _bufferEndAnim.SetImmediate(range.EndFraction);
        }
        else
        {
            _bufferFadeAnim.SetImmediate(0.0);
            _bufferEndAnim.SetImmediate(0.0);
            _lastBufferStartFraction = 0.0;
        }

        _bufferingPulseAnim.SetImmediate(0.0);
    }

    private static bool AreAnimationsEnabled()
    {
        return Settings.GetDefault()?.GtkEnableAnimations ?? true;
    }

    private void StopAnimations()
    {
        _hoverAnim.Stop();
        _dragAnim.Stop();
        _bufferEndAnim.Stop();
        _bufferFadeAnim.Stop();
        _bufferingPulseAnim.SetImmediate(0.0);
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

        var shouldShow = _state.HasHeatmap && Math.Max(_hoverAnim.Value, _dragAnim.Value) > HeatmapVisibilityThreshold;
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