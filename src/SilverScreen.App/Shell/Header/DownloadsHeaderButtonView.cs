using Giral;
using Gtk;
using SilverScreen.Common;
using SilverScreen.Core.Downloads;
using SilverScreen.Downloads;

namespace SilverScreen.Shell.Header;

/// <summary>
///     Conditionally visible Downloads header button with a circular progress/status ring
///     and a lazily mounted <see cref="DownloadsPopoverView" />.
/// </summary>
[View(Composable = true)]
public sealed partial class DownloadsHeaderButtonView(IDownloadService downloads)
    : View<MenuButton>
{
    private CircularProgressRing? _progressRing;

    protected override void OnInitialized()
    {
        _progressRing = new CircularProgressRing(
            ProgressRingCanvas,
            Lifetime,
            lineWidth: 2.2,
            trackAlpha: 0.16,
            useLightTrack: false,
            minimumActiveFraction: 0.06,
            initialTone: CircularProgressTone.Accent);
        SetButtonVisible(false);

        downloads.JobsChanged += OnJobsChanged;

        Lifetime.OnRetire(() => downloads.JobsChanged -= OnJobsChanged);

        UpdateIndicator();
        ViewAsync.Idle(UpdateIndicator);
    }

    private void OnJobsChanged(object? sender, EventArgs e)
    {
        ViewAsync.Post(UpdateIndicator);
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
        StatusIcon.RemoveCssClass("dimmed");

        if (summary.ActiveCount > 0)
        {
            _progressRing?.SetProgress(summary.AverageProgress, CircularProgressTone.Accent);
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
            _progressRing?.SetProgress(summary.PausedAverageProgress, CircularProgressTone.Muted);
            StatusIcon.IconName = "media-playback-pause-symbolic";
            StatusIcon.AddCssClass("dimmed");
            CountLabel.SetText(summary.PausedCount.ToString());
            CountLabel.Visible = true;
            Root.TooltipText = $"Downloads — {summary.PausedCount} paused";
        }
        else if (summary.FailedCount > 0)
        {
            _progressRing?.SetProgress(1.0, CircularProgressTone.Error);
            StatusIcon.IconName = "dialog-error-symbolic";
            StatusIcon.AddCssClass("error");
            CountLabel.Visible = false;
            Root.TooltipText = summary.CompletedCount > 0
                ? $"Downloads — {summary.FailedCount} failed, {summary.CompletedCount} completed"
                : $"Downloads — {summary.FailedCount} failed";
        }
        else
        {
            _progressRing?.SetProgress(1.0, CircularProgressTone.Success);
            StatusIcon.IconName = "emblem-ok-symbolic";
            StatusIcon.AddCssClass("success");
            CountLabel.Visible = false;
            var noun = summary.CompletedCount == 1 ? "download" : "downloads";
            Root.TooltipText = summary.CompletedCount > 0
                ? $"Downloads — {summary.CompletedCount} {noun} finished"
                : "Downloads";
        }

        _progressRing?.QueueDraw();
    }

    private void SetButtonVisible(bool visible)
    {
        Root.Visible = visible;
        if (Root.GetParent() is ViewHost host)
            host.Visible = visible;
    }
}