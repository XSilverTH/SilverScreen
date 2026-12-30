using Adw;
using Cairo;
using Giral;
using Gtk;
using Object = GObject.Object;

namespace SilverScreen.Common;

internal enum CircularProgressTone
{
    Accent,
    Light,
    Muted,
    Success,
    Error
}

/// <summary>
///     Shared Cairo-rendered circular progress ring attached to a <see cref="DrawingArea" />.
///     Automatically redraws when the Adwaita style/accent color changes.
/// </summary>
internal sealed class CircularProgressRing
{
    private readonly DrawingArea _canvas;
    private readonly double _lineWidth;
    private readonly double? _maxDiameter;
    private readonly double _minimumActiveFraction;
    private readonly double _padding;
    private readonly double _trackAlpha;
    private readonly bool _useLightTrack;
    private double _fraction;
    private StyleManager? _styleManager;
    private CircularProgressTone _tone;

    public CircularProgressRing(
        DrawingArea canvas,
        LifetimeScope lifetime,
        double lineWidth = 2.2,
        double trackAlpha = 0.16,
        bool useLightTrack = false,
        double minimumActiveFraction = 0.0,
        CircularProgressTone initialTone = CircularProgressTone.Accent,
        double? maxDiameter = null,
        double? padding = null)
    {
        _canvas = canvas ?? throw new ArgumentNullException(nameof(canvas));
        ArgumentNullException.ThrowIfNull(lifetime);

        _lineWidth = lineWidth;
        _trackAlpha = trackAlpha;
        _useLightTrack = useLightTrack;
        _minimumActiveFraction = minimumActiveFraction;
        _tone = initialTone;
        _maxDiameter = maxDiameter;
        _padding = padding ?? lineWidth / 2.0;

        _canvas.SetDrawFunc(OnDraw);

        _styleManager = StyleManager.GetDefault();
        _styleManager.OnNotify += OnStyleManagerNotify;

        lifetime.OnRetire(() =>
        {
            if (_styleManager is null)
                return;

            _styleManager.OnNotify -= OnStyleManagerNotify;
            _styleManager = null;
        });
    }

    public void SetProgress(double fraction, CircularProgressTone? tone = null)
    {
        var clamped = Math.Clamp(fraction, 0.0, 1.0);
        var nextTone = tone ?? _tone;
        if (Math.Abs(_fraction - clamped) < 0.0005 && _tone == nextTone)
            return;

        _fraction = clamped;
        _tone = nextTone;
        _canvas.QueueDraw();
    }

    public void QueueDraw()
    {
        _canvas.QueueDraw();
    }

    private void OnStyleManagerNotify(Object sender, Object.NotifySignalArgs args)
    {
        _canvas.QueueDraw();
    }

    private void OnDraw(DrawingArea area, Context cr, int width, int height)
    {
        var size = Math.Min(width, height);
        if (size <= 0)
            return;

        var effectiveSize = _maxDiameter.HasValue ? Math.Min(size, _maxDiameter.Value) : size;
        var cx = width / 2.0;
        var cy = height / 2.0;
        var radius = effectiveSize / 2.0 - _lineWidth / 2.0 - _padding;
        if (radius <= 0)
            return;

        cr.LineWidth = _lineWidth;
        cr.LineCap = LineCap.Round;

        // Subtle track ring
        double fgR, fgG, fgB;
        if (_useLightTrack)
        {
            fgR = 1.0;
            fgG = 1.0;
            fgB = 1.0;
        }
        else
        {
            GetThemeColor(area, "window_fg_color", 0.55, 0.55, 0.58, out fgR, out fgG, out fgB);
        }

        cr.SetSourceRgba(fgR, fgG, fgB, _trackAlpha);
        cr.Arc(cx, cy, radius, 0, Math.PI * 2);
        cr.Stroke();

        var fraction = Math.Clamp(_fraction, 0.0, 1.0);
        if (fraction <= 0.001 && _minimumActiveFraction > 0 &&
            _tone is CircularProgressTone.Accent or CircularProgressTone.Light)
            fraction = _minimumActiveFraction;

        if (fraction <= 0.001)
            return;

        switch (_tone)
        {
            case CircularProgressTone.Accent:
                GetAccentColor(area, out var accR, out var accG, out var accB);
                cr.SetSourceRgba(accR, accG, accB, 0.95);
                break;
            case CircularProgressTone.Light:
                cr.SetSourceRgba(1.0, 1.0, 1.0, 1.0);
                break;
            case CircularProgressTone.Muted:
                cr.SetSourceRgba(fgR, fgG, fgB, 0.45);
                break;
            case CircularProgressTone.Success:
                GetThemeColor(area, "success_color", 0.18, 0.76, 0.49, out var okR, out var okG, out var okB);
                cr.SetSourceRgba(okR, okG, okB, 0.85);
                break;
            case CircularProgressTone.Error:
                GetThemeColor(area, "error_color", 0.88, 0.11, 0.14, out var errR, out var errG, out var errB);
                cr.SetSourceRgba(errR, errG, errB, 0.85);
                break;
        }

        const double startAngle = -Math.PI / 2.0;
        var endAngle = startAngle + fraction * Math.PI * 2.0;
        cr.Arc(cx, cy, radius, startAngle, endAngle);
        cr.Stroke();
    }

    private static void GetAccentColor(DrawingArea area, out double r, out double g, out double b)
    {
        if (area.GetStyleContext().LookupColor("accent_bg_color", out var rgba))
        {
            r = rgba.Red;
            g = rgba.Green;
            b = rgba.Blue;
            return;
        }

        var adw = UiHelpers.GetAccentColorRgba();
        r = adw.Red;
        g = adw.Green;
        b = adw.Blue;
    }

    private static void GetThemeColor(
        DrawingArea area,
        string name,
        double fallbackR,
        double fallbackG,
        double fallbackB,
        out double r,
        out double g,
        out double b)
    {
        if (area.GetStyleContext().LookupColor(name, out var rgba))
        {
            r = rgba.Red;
            g = rgba.Green;
            b = rgba.Blue;
            return;
        }

        r = fallbackR;
        g = fallbackG;
        b = fallbackB;
    }
}
