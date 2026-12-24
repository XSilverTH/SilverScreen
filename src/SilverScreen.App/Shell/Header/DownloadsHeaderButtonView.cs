using Adw;
using Cairo;
using Giral;
using Gtk;
using SilverScreen.Common;
using SilverScreen.Core.Downloads;
using SilverScreen.Downloads;
using Object = GObject.Object;

namespace SilverScreen.Shell.Header;

/// <summary>
///     Conditionally visible Downloads header button with a circular progress/status ring
///     and a lazily mounted <see cref="DownloadsPopoverView" />.
/// </summary>
[View(Composable = true)]
public sealed partial class DownloadsHeaderButtonView(IDownloadService downloads)
    : View<MenuButton>
{
    private double _progressFraction;
    private RingState _ringState = RingState.Active;
    private StyleManager? _styleManager;

    protected override void OnInitialized()
    {
        ProgressRingCanvas.SetDrawFunc(OnDrawRing);
        SetButtonVisible(false);

        downloads.JobsChanged += OnJobsChanged;

        _styleManager = StyleManager.GetDefault();
        _styleManager.OnNotify += OnStyleManagerNotify;

        Lifetime.OnRetire(() =>
        {
            downloads.JobsChanged -= OnJobsChanged;
            if (_styleManager is null)
                return;

            _styleManager.OnNotify -= OnStyleManagerNotify;
            _styleManager = null;
        });

        UpdateIndicator();
        ViewAsync.Idle(UpdateIndicator);
    }

    private void OnJobsChanged(object? sender, EventArgs e)
    {
        ViewAsync.Post(UpdateIndicator);
    }

    private void OnStyleManagerNotify(Object sender, Object.NotifySignalArgs args)
    {
        if (Lifetime.IsActive)
            ProgressRingCanvas.QueueDraw();
    }

    private void OnPopoverVisibleChanged()
    {
        if (DownloadsPopover.GetVisible() && !DownloadsPopoverHost.IsLoaded)
            ViewAsync.Run(async ct => await DownloadsPopoverHost.LoadAsync(ct));
    }

    private void UpdateIndicator()
    {
        if (!Lifetime.IsActive)
            return;

        var jobs = downloads.Jobs;
        if (jobs.Count == 0)
        {
            if (DownloadsPopover.GetVisible())
                DownloadsPopover.Popdown();
            SetButtonVisible(false);
            return;
        }

        SetButtonVisible(true);

        var summary = DownloadJobsSummary.Compute(jobs);

        StatusIcon.RemoveCssClass("success");
        StatusIcon.RemoveCssClass("error");
        StatusIcon.RemoveCssClass("dim-label");

        if (summary.ActiveCount > 0)
        {
            _ringState = RingState.Active;
            _progressFraction = summary.AverageProgress;
            StatusIcon.IconName = "folder-download-symbolic";
            CountLabel.SetText(summary.ActiveCount.ToString());
            CountLabel.Visible = true;

            var speedText = summary.TotalBytesPerSecond > 0
                ? $" · {DownloadActionHelper.FormatSpeed(summary.TotalBytesPerSecond)}"
                : string.Empty;
            Root.TooltipText = $"Downloads — {summary.ActiveCount} active{speedText}";
        }
        else if (summary.PausedCount > 0)
        {
            _ringState = RingState.Paused;
            _progressFraction = summary.PausedAverageProgress;
            StatusIcon.IconName = "media-playback-pause-symbolic";
            StatusIcon.AddCssClass("dim-label");
            CountLabel.SetText(summary.PausedCount.ToString());
            CountLabel.Visible = true;
            Root.TooltipText = $"Downloads — {summary.PausedCount} paused";
        }
        else if (summary.FailedCount > 0)
        {
            _ringState = RingState.Failed;
            _progressFraction = 1.0;
            StatusIcon.IconName = "dialog-error-symbolic";
            StatusIcon.AddCssClass("error");
            CountLabel.Visible = false;
            Root.TooltipText = summary.CompletedCount > 0
                ? $"Downloads — {summary.FailedCount} failed, {summary.CompletedCount} completed"
                : $"Downloads — {summary.FailedCount} failed";
        }
        else
        {
            _ringState = RingState.Completed;
            _progressFraction = 1.0;
            StatusIcon.IconName = "emblem-ok-symbolic";
            StatusIcon.AddCssClass("success");
            CountLabel.Visible = false;
            var noun = summary.CompletedCount == 1 ? "download" : "downloads";
            Root.TooltipText = summary.CompletedCount > 0
                ? $"Downloads — {summary.CompletedCount} {noun} finished"
                : "Downloads";
        }

        ProgressRingCanvas.QueueDraw();
    }

    private void OnDrawRing(DrawingArea area, Context cr, int width, int height)
    {
        var size = Math.Min(width, height);
        if (size <= 0)
            return;

        var cx = width / 2.0;
        var cy = height / 2.0;
        const double lineWidth = 2.2;
        var radius = size / 2.0 - lineWidth;
        if (radius <= 0)
            return;

        cr.LineWidth = lineWidth;
        cr.LineCap = LineCap.Round;

        // Subtle track ring
        GetThemeColor(area, "window_fg_color", 0.55, 0.55, 0.58, out var fgR, out var fgG, out var fgB);
        cr.SetSourceRgba(fgR, fgG, fgB, 0.16);
        cr.Arc(cx, cy, radius, 0, Math.PI * 2);
        cr.Stroke();

        var fraction = Math.Clamp(_progressFraction, 0.0, 1.0);
        if (fraction <= 0.001 && _ringState == RingState.Active)
            fraction = 0.06; // tiny leading arc while starting/queued

        if (fraction <= 0.001)
            return;

        switch (_ringState)
        {
            case RingState.Active:
                GetAccentColor(area, out var accR, out var accG, out var accB);
                cr.SetSourceRgba(accR, accG, accB, 0.95);
                break;
            case RingState.Paused:
                cr.SetSourceRgba(fgR, fgG, fgB, 0.45);
                break;
            case RingState.Completed:
                GetThemeColor(area, "success_color", 0.18, 0.76, 0.49, out var okR, out var okG, out var okB);
                cr.SetSourceRgba(okR, okG, okB, 0.85);
                break;
            case RingState.Failed:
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

    private void SetButtonVisible(bool visible)
    {
        Root.Visible = visible;
        if (Root.GetParent() is ViewHost host)
            host.Visible = visible;
    }

    private enum RingState
    {
        Active,
        Paused,
        Completed,
        Failed
    }
}