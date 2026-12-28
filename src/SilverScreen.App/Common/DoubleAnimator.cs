using Adw;
using Gtk;

namespace SilverScreen.Common;

/// <summary>Compact wrapper around <see cref="TimedAnimation" /> for smooth scalar property animations.</summary>
internal sealed class DoubleAnimator(Widget widget)
{
    private TimedAnimation? _animation;
    private double _target;

    public double Value { get; private set; }

    public void SetImmediate(double value)
    {
        Stop();
        Value = _target = value;
    }

    public void AnimateTo(double target, uint durationMs, Easing easing, Action<double> onStep, Action? onDone = null)
    {
        if (Math.Abs(_target - target) < 0.001 && (_animation is not null || Math.Abs(Value - target) < 0.001))
            return;

        _target = target;
        Stop();

        var anim = TimedAnimation.New(widget, Value, target, durationMs,
            CallbackAnimationTarget.New(v =>
            {
                Value = v;
                onStep(v);
            }));
        anim.SetEasing(easing);
        anim.OnDone += (_, _) =>
        {
            if (ReferenceEquals(_animation, anim))
                _animation = null;
            Value = target;
            onStep(target);
            onDone?.Invoke();
        };
        _animation = anim;
        anim.Play();
    }

    public void Loop(double from, double to, uint durationMs, Easing easing, Action<double> onStep)
    {
        if (_animation is not null)
            return;

        var anim = TimedAnimation.New(widget, from, to, durationMs,
            CallbackAnimationTarget.New(v =>
            {
                Value = v;
                onStep(v);
            }));
        anim.SetEasing(easing);
        anim.SetRepeatCount(0);
        anim.SetAlternate(true);
        _animation = anim;
        anim.Play();
    }

    public void Stop()
    {
        var anim = _animation;
        _animation = null;
        anim?.Pause();
    }
}
