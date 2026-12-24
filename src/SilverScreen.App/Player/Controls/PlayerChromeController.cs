using Gdk;
using Giral;
using GObject;
using Gtk;

namespace SilverScreen.Player.Controls;

internal sealed class PlayerChromeController
{
    private static readonly TimeSpan ControlsIdleDelay = TimeSpan.FromMilliseconds(1_500);
    private static readonly TimeSpan HideFadeDelay = TimeSpan.FromMilliseconds(250);
    private readonly AsyncScope _async;
    private readonly Widget _centerControls;
    private readonly Func<bool> _hasOpenPopover;
    private readonly Widget _headerBar;
    private readonly Cursor? _hiddenCursor;
    private readonly LifetimeScope _lifetime;
    private readonly Action<bool>? _onControlsVisibilityChanged;
    private readonly Action? _onPointerLeft;
    private readonly Action<double, double>? _onPointerMoved;
    private readonly Widget _playerControls;
    private readonly Func<bool> _shouldHideCursor;
    private readonly Widget _viewWidget;
    private bool _cursorHidden;
    private ScopedDelay? _hideControlsDelay;
    private ScopedDelay? _idleHideDelay;
    private double _lastPointerX = double.NaN;
    private double _lastPointerY = double.NaN;
    private bool _playbackControlsSuppressed;

    public PlayerChromeController(
        LifetimeScope lifetime,
        AsyncScope asyncScope,
        Widget viewWidget,
        Widget headerBar,
        Widget centerControls,
        Widget playerControls,
        Func<bool> hasOpenPopover,
        Func<bool> shouldHideCursor,
        Action<double, double>? onPointerMoved = null,
        Action<bool>? onControlsVisibilityChanged = null,
        Action? onPointerLeft = null)
    {
        _lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        _async = asyncScope ?? throw new ArgumentNullException(nameof(asyncScope));
        _viewWidget = viewWidget;
        _headerBar = headerBar;
        _centerControls = centerControls;
        _playerControls = playerControls;
        _hasOpenPopover = hasOpenPopover;
        _shouldHideCursor = shouldHideCursor;
        _onPointerMoved = onPointerMoved;
        _onControlsVisibilityChanged = onControlsVisibilityChanged;
        _onPointerLeft = onPointerLeft;
        _hiddenCursor = Cursor.NewFromName("none", null);

        var motionController = EventControllerMotion.New();
        motionController.SetPropagationPhase(PropagationPhase.Capture);
        SignalHandler<EventControllerMotion, EventControllerMotion.MotionSignalArgs> onMotion = OnMotion;
        SignalHandler<EventControllerMotion> onLeave = OnLeave;
        motionController.OnMotion += onMotion;
        motionController.OnLeave += onLeave;
        _viewWidget.AddController(motionController);

        var clickGesture = GestureClick.New();
        clickGesture.Button = 0;
        clickGesture.SetPropagationPhase(PropagationPhase.Capture);
        SignalHandler<GestureClick, GestureClick.PressedSignalArgs> onPressed = OnPressed;
        clickGesture.OnPressed += onPressed;
        _viewWidget.AddController(clickGesture);

        _lifetime.OnRetire(() =>
        {
            CancelIdleHideTimeout();
            CancelHideControlsTimeout();
            SetCursorHidden(false);
            motionController.OnMotion -= onMotion;
            motionController.OnLeave -= onLeave;
            _viewWidget.RemoveController(motionController);
            clickGesture.OnPressed -= onPressed;
            _viewWidget.RemoveController(clickGesture);
        });

        RegisterActivity();
    }

    private bool ControlsVisible { get; set; } = true;

    public void RegisterActivity()
    {
        if (!_lifetime.IsActive) return;
        SetControlsVisible(true);
        ScheduleIdleHideTimeout();
    }

    public void SetPlaybackControlsSuppressed(bool suppressed)
    {
        if (!_lifetime.IsActive || _playbackControlsSuppressed == suppressed) return;
        _playbackControlsSuppressed = suppressed;

        if (suppressed)
        {
            SetControlVisibleImmediate(_centerControls, false);
            SetControlVisibleImmediate(_playerControls, false);
            SetCursorHidden(false);
            return;
        }

        if (!ControlsVisible) return;

        SetControlVisibleImmediate(_centerControls, true);
        SetControlVisibleImmediate(_playerControls, true);
        ScheduleIdleHideTimeout();
    }

    private void ScheduleIdleHideTimeout()
    {
        CancelIdleHideTimeout();
        _idleHideDelay = _async.Delay(ControlsIdleDelay, OnIdleHideTimeout);
    }

    private void OnIdleHideTimeout()
    {
        _idleHideDelay = null;
        if (!_lifetime.IsActive || !ControlsVisible) return;
        if (_hasOpenPopover())
        {
            ScheduleIdleHideTimeout();
            return;
        }

        SetControlsVisible(false);
    }

    private void CancelIdleHideTimeout()
    {
        _idleHideDelay?.Cancel();
        _idleHideDelay = null;
    }

    private void CancelHideControlsTimeout()
    {
        _hideControlsDelay?.Cancel();
        _hideControlsDelay = null;
    }

    private void RegisterPointerActivity(double x, double y)
    {
        if (!_lifetime.IsActive) return;
        if (Math.Abs(x - _lastPointerX) < 0.2 && Math.Abs(y - _lastPointerY) < 0.2) return;
        _lastPointerX = x;
        _lastPointerY = y;
        RegisterActivity();
        _onPointerMoved?.Invoke(x, y);
    }

    private void SetControlsVisible(bool visible)
    {
        if (ControlsVisible == visible)
        {
            if (visible) SetCursorHidden(false);
            return;
        }

        var hadFocusInChrome = !visible && IsFocusInsideChrome();
        ControlsVisible = visible;
        CancelHideControlsTimeout();

        if (visible)
        {
            SetCursorHidden(false);
            SetControlVisibleImmediate(_headerBar, true);
            SetControlVisibleImmediate(_centerControls, !_playbackControlsSuppressed);
            SetControlVisibleImmediate(_playerControls, !_playbackControlsSuppressed);
        }
        else
        {
            CancelIdleHideTimeout();
            SetControlFadingOut(_headerBar);
            if (!_playbackControlsSuppressed)
            {
                SetControlFadingOut(_centerControls);
                SetControlFadingOut(_playerControls);
            }

            SetCursorHidden(_shouldHideCursor());

            _hideControlsDelay = _async.Delay(HideFadeDelay, () =>
            {
                _hideControlsDelay = null;
                if (!_lifetime.IsActive || ControlsVisible) return;

                _headerBar.SetVisible(false);
                _centerControls.SetVisible(false);
                _playerControls.SetVisible(false);
            });
        }

        _onControlsVisibilityChanged?.Invoke(visible);
        if (hadFocusInChrome) _viewWidget.GrabFocus();
    }

    private bool IsFocusInsideChrome()
    {
        if (_viewWidget.GetRoot() is not Window window)
            return false;

        var focused = window.GetFocus();
        if (focused is null)
            return false;

        return IsDescendantOrSelf(focused, _headerBar) ||
               IsDescendantOrSelf(focused, _centerControls) ||
               IsDescendantOrSelf(focused, _playerControls);
    }

    private static bool IsDescendantOrSelf(Widget widget, Widget ancestor)
    {
        return ReferenceEquals(widget, ancestor) || widget.IsAncestor(ancestor);
    }

    private void SetCursorHidden(bool hidden)
    {
        if (_cursorHidden == hidden) return;
        _cursorHidden = hidden;
        _viewWidget.SetCursor(hidden ? _hiddenCursor : null);
    }

    private static void SetControlVisibleImmediate(Widget control, bool visible)
    {
        control.SetVisible(visible);
        control.SetSensitive(visible);
        if (visible)
            control.RemoveCssClass("player-chrome-hidden");
        else
            control.AddCssClass("player-chrome-hidden");
    }

    private static void SetControlFadingOut(Widget control)
    {
        control.SetSensitive(false);
        control.AddCssClass("player-chrome-hidden");
    }

    private void OnMotion(EventControllerMotion sender, EventControllerMotion.MotionSignalArgs args)
    {
        RegisterPointerActivity(args.X, args.Y);
    }

    private void OnLeave(EventControllerMotion sender, EventArgs args)
    {
        SetCursorHidden(false);
        _lastPointerX = double.NaN;
        _lastPointerY = double.NaN;
        _onPointerLeft?.Invoke();
    }

    private void OnPressed(GestureClick sender, GestureClick.PressedSignalArgs args)
    {
        RegisterActivity();
    }
}