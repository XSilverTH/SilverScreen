using Adw;
using Cairo;
using Giral;
using Gtk;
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

        var activeCount = 0;
        var pausedCount = 0;
        var failedCount = 0;
        var completedCount = 0;
        var activeProgressSum = 0.0;
        var pausedProgressSum = 0.0;
        var totalSpeed = 0.0;

        foreach (var job in jobs)
            if (job.IsActive)
            {
                activeCount++;
                activeProgressSum += job.Status == DownloadJobStatus.PostProcessing
                    ? 1.0
                    : Math.Clamp(job.ProgressFraction, 0.0, 1.0);
                if (job.SpeedBytesPerSecond is > 0)
                    totalSpeed += job.SpeedBytesPerSecond.Value;
            }
            else
            {
                switch (job.Status)
                {
                    case DownloadJobStatus.Paused:
                        pausedCount++;
                        pausedProgressSum += Math.Clamp(job.ProgressFraction, 0.0, 1.0);
                        break;
                    case DownloadJobStatus.Failed:
                        failedCount++;
                        break;
                    case DownloadJobStatus.Completed:
                        completedCount++;
                        break;
                }
            }

        StatusIcon.RemoveCssClass("success");
        StatusIcon.RemoveCssClass("error");
        StatusIcon.RemoveCssClass("dim-label");

        if (activeCount > 0)
        {
            _ringState = RingState.Active;
            _progressFraction = activeProgressSum / activeCount;
            StatusIcon.IconName = "folder-download-symbolic";
            CountLabel.SetText(activeCount.ToString());
            CountLabel.Visible = true;

            var speedText = totalSpeed > 0 ? $" · {DownloadActionHelper.FormatSpeed(totalSpeed)}" : string.Empty;
            Root.TooltipText = $"Downloads — {activeCount} active{speedText}";
        }
        else if (pausedCount > 0)
        {
            _ringState = RingState.Paused;
            _progressFraction = pausedProgressSum / pausedCount;
            StatusIcon.IconName = "media-playback-pause-symbolic";
            StatusIcon.AddCssClass("dim-label");
            CountLabel.SetText(pausedCount.ToString());
            CountLabel.Visible = true;
            Root.TooltipText = $"Downloads — {pausedCount} paused";
        }
        else if (failedCount > 0)
        {
            _ringState = RingState.Failed;
            _progressFraction = 1.0;
            StatusIcon.IconName = "dialog-error-symbolic";
            StatusIcon.AddCssClass("error");
            CountLabel.Visible = false;
            Root.TooltipText = completedCount > 0
                ? $"Downloads — {failedCount} failed, {completedCount} completed"
                : $"Downloads — {failedCount} failed";
        }
        else
        {
            _ringState = RingState.Completed;
            _progressFraction = 1.0;
            StatusIcon.IconName = "emblem-ok-symbolic";
            StatusIcon.AddCssClass("success");
            CountLabel.Visible = false;
            var noun = completedCount == 1 ? "download" : "downloads";
            Root.TooltipText = completedCount > 0
                ? $"Downloads — {completedCount} {noun} finished"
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

        try
        {
            var adw = StyleManager.GetDefault().AccentColorRgba;
            r = adw.Red;
            g = adw.Green;
            b = adw.Blue;
            return;
        }
        catch
        {
            // fallback
        }

        r = 0.21;
        g = 0.52;
        b = 0.89;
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