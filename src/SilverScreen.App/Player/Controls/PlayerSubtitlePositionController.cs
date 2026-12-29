using System.Diagnostics;
using Giral;
using Gtk;

namespace SilverScreen.Player.Controls;

/// <summary>
///     Smoothly adjusts libmpv's <c>sub-pos</c> property so bottom subtitles slide above the
///     player controls bar when visible and return to the bottom edge when controls hide.
/// </summary>
internal sealed class PlayerSubtitlePositionController
{
    internal const double DefaultSubtitlePosition = 100.0;
    internal const double MinSubtitlePosition = 50.0;
    internal const double TransitionDurationMs = 250.0;
    private const double PositionEpsilon = 0.05;

    private readonly Widget _controlsBar;
    private readonly LifetimeScope _lifetime;
    private readonly Action<double> _setSubtitlePosition;
    private readonly Widget _viewportWidget;

    private double _animationStartPosition = DefaultSubtitlePosition;
    private long _animationStartTimestamp;
    private bool _controlsSuppressed;
    private bool _controlsVisible = true;
    private double _currentPosition = DefaultSubtitlePosition;
    private double _targetPosition = DefaultSubtitlePosition;
    private uint _tickCallbackId;

    public PlayerSubtitlePositionController(
        LifetimeScope lifetime,
        Widget viewportWidget,
        Widget controlsBar,
        Action<double> setSubtitlePosition)
    {
        _lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        _viewportWidget = viewportWidget ?? throw new ArgumentNullException(nameof(viewportWidget));
        _controlsBar = controlsBar ?? throw new ArgumentNullException(nameof(controlsBar));
        _setSubtitlePosition = setSubtitlePosition ?? throw new ArgumentNullException(nameof(setSubtitlePosition));

        _lifetime.OnRetire(StopAnimation);
    }

    public void SetControlsVisible(bool visible)
    {
        if (!_lifetime.IsActive || _controlsVisible == visible)
            return;

        _controlsVisible = visible;
        UpdateTarget(animate: true);
    }

    public void SetControlsSuppressed(bool suppressed)
    {
        if (!_lifetime.IsActive || _controlsSuppressed == suppressed)
            return;

        _controlsSuppressed = suppressed;
        UpdateTarget(animate: true);
    }

    public void OnLayoutChanged()
    {
        if (!_lifetime.IsActive)
            return;

        UpdateTarget(animate: _tickCallbackId != 0);
    }

    internal static double ComputeTargetPosition(bool controlsVisible, double viewportHeight, double controlsHeight)
    {
        if (!controlsVisible || viewportHeight <= 0 || controlsHeight <= 0)
            return DefaultSubtitlePosition;

        var liftPercent = controlsHeight / viewportHeight * 100.0;
        return Math.Clamp(DefaultSubtitlePosition - liftPercent, MinSubtitlePosition, DefaultSubtitlePosition);
    }

    internal static double InterpolateEaseOut(
        double startValue,
        double targetValue,
        double elapsedMs,
        double durationMs = TransitionDurationMs)
    {
        if (durationMs <= 0 || elapsedMs >= durationMs)
            return targetValue;
        if (elapsedMs <= 0)
            return startValue;

        var t = Math.Clamp(elapsedMs / durationMs, 0.0, 1.0);
        var inv = 1.0 - t;
        var eased = 1.0 - inv * inv * inv;
        return startValue + (targetValue - startValue) * eased;
    }

    private void UpdateTarget(bool animate)
    {
        var effectiveVisible = _controlsVisible && !_controlsSuppressed;
        var target = ComputeTargetPosition(effectiveVisible, GetViewportHeight(), GetControlsHeight());

        if (Math.Abs(target - _targetPosition) < PositionEpsilon &&
            (_tickCallbackId != 0 || Math.Abs(target - _currentPosition) < PositionEpsilon))
            return;

        _targetPosition = target;

        if (!animate || Math.Abs(_targetPosition - _currentPosition) < PositionEpsilon)
        {
            StopAnimation();
            ApplyPosition(_targetPosition);
            return;
        }

        _animationStartPosition = _currentPosition;
        _animationStartTimestamp = Stopwatch.GetTimestamp();

        if (_tickCallbackId == 0)
            _tickCallbackId = _viewportWidget.AddTickCallback(OnAnimationTick);
    }

    private bool OnAnimationTick(Widget widget, Gdk.FrameClock frameClock)
    {
        if (!_lifetime.IsActive)
        {
            _tickCallbackId = 0;
            return false;
        }

        var elapsedMs = Stopwatch.GetElapsedTime(_animationStartTimestamp).TotalMilliseconds;
        var next = InterpolateEaseOut(_animationStartPosition, _targetPosition, elapsedMs);
        ApplyPosition(next);

        if (elapsedMs >= TransitionDurationMs || Math.Abs(_targetPosition - next) < PositionEpsilon)
        {
            ApplyPosition(_targetPosition);
            _tickCallbackId = 0;
            return false;
        }

        return true;
    }

    private void ApplyPosition(double position)
    {
        _currentPosition = position;
        _setSubtitlePosition(position);
    }

    private void StopAnimation()
    {
        if (_tickCallbackId == 0)
            return;

        _viewportWidget.RemoveTickCallback(_tickCallbackId);
        _tickCallbackId = 0;
    }

    private double GetViewportHeight()
    {
        return _viewportWidget.GetHeight();
    }

    private double GetControlsHeight()
    {
        var height = _controlsBar.GetHeight();
        if (height > 0)
            return height;

        _controlsBar.GetPreferredSize(out _, out var naturalSize);
        return naturalSize.Height;
    }
}
