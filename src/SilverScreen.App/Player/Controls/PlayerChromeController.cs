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

    private readonly LifetimeScope _lifetime;
    private readonly Action? _onActivity;
    private readonly Action<bool>? _onControlsVisibilityChanged;
    private readonly Action<double, double>? _onPointerMoved;
    private readonly Widget _playerControls;
    private readonly Widget _viewWidget;
    private ScopedDelay? _hideControlsDelay;
    private ScopedDelay? _idleHideDelay;
    private double _lastPointerX = double.NaN;
    private double _lastPointerY = double.NaN;

    public PlayerChromeController(
        LifetimeScope lifetime,
        AsyncScope asyncScope,
        Widget viewWidget,
        Widget headerBar,
        Widget centerControls,
        Widget playerControls,
        Func<bool> hasOpenPopover,
        Action? onActivity = null,
        Action<double, double>? onPointerMoved = null,
        Action<bool>? onControlsVisibilityChanged = null)
    {
        _lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        _async = asyncScope ?? throw new ArgumentNullException(nameof(asyncScope));
        _viewWidget = viewWidget;
        _headerBar = headerBar;
        _centerControls = centerControls;
        _playerControls = playerControls;
        _hasOpenPopover = hasOpenPopover;
        _onActivity = onActivity;
        _onPointerMoved = onPointerMoved;
        _onControlsVisibilityChanged = onControlsVisibilityChanged;

        var motionController = EventControllerMotion.New();
        motionController.SetPropagationPhase(PropagationPhase.Capture);
        SignalHandler<EventControllerMotion, EventControllerMotion.MotionSignalArgs> onMotion = OnMotion;
        motionController.OnMotion += onMotion;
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
            motionController.OnMotion -= onMotion;
            _viewWidget.RemoveController(motionController);
            clickGesture.OnPressed -= onPressed;
            _viewWidget.RemoveController(clickGesture);
        });

        RegisterActivity();
    }

    public bool ControlsVisible { get; private set; } = true;

    public void RegisterActivity()
    {
        if (!_lifetime.IsActive) return;
        _onActivity?.Invoke();
        SetControlsVisible(true);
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
        if (ControlsVisible == visible) return;
        ControlsVisible = visible;

        CancelHideControlsTimeout();

        if (visible)
        {
            SetControlVisibleImmediate(_headerBar, true);
            SetControlVisibleImmediate(_centerControls, true);
            SetControlVisibleImmediate(_playerControls, true);
        }
        else
        {
            CancelIdleHideTimeout();
            SetControlFadingOut(_headerBar);
            SetControlFadingOut(_centerControls);
            SetControlFadingOut(_playerControls);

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
        if (!visible) _viewWidget.GrabFocus();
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

    private void OnPressed(GestureClick sender, GestureClick.PressedSignalArgs args)
    {
        RegisterActivity();
    }
}