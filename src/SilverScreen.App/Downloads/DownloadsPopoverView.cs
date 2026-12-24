using Adw;
using Giral;
using Serilog;
using SilverScreen.Common;
using SilverScreen.Core.Common;
using SilverScreen.Core.Downloads;

namespace SilverScreen.Downloads;

/// <summary>
///     Compact, fixed-width popover displaying active, paused, and recent downloads.
/// </summary>
[View(Composable = true)]
public sealed partial class DownloadsPopoverView(IDownloadService downloads)
    : View<Bin>
{
    private static readonly ILogger Logger = Log.ForContext<DownloadsPopoverView>();
    private CollectionModel<DownloadJob, Guid>? _jobsModel;

    protected override void OnInitialized()
    {
        _jobsModel = new CollectionModel<DownloadJob, Guid>(Lifetime, static j => j.Id);
        ViewBindings.BindItems(DownloadsList)
            .ItemsSource(_jobsModel)
            .Template<DownloadJobRowView>()
            .Connect();

        downloads.JobsChanged += OnJobsChanged;
        Lifetime.OnRetire(() => downloads.JobsChanged -= OnJobsChanged);

        RenderDownloads();
    }

    private void OnJobsChanged(object? sender, EventArgs e)
    {
        ViewAsync.Post(RenderDownloads);
    }

    private void OnClearFinishedClicked()
    {
        downloads.ClearFinishedAsync().FireAndForget(Logger);
    }

    private void RenderDownloads()
    {
        if (!Lifetime.IsActive)
            return;

        var jobs = downloads.Jobs;
        if (jobs.Count == 0)
        {
            _jobsModel?.SetItems([]);
            ClearFinishedButton.Visible = false;
            SummaryLabel.SetText("No active downloads");
            return;
        }

        // Show active/paused items at the top so live progress is always immediately visible.
        var ordered = jobs
            .OrderBy(static j => j.Status switch
            {
                DownloadJobStatus.Downloading => 0,
                DownloadJobStatus.PostProcessing => 1,
                DownloadJobStatus.Queued => 2,
                DownloadJobStatus.Paused => 3,
                DownloadJobStatus.Failed => 4,
                DownloadJobStatus.Completed => 5,
                _ => 6
            })
            .ToArray();

        _jobsModel?.SetItems(ordered);
        ClearFinishedButton.Visible = ordered.Any(static j => j.IsFinished);
        SummaryLabel.SetText(FormatSummary(ordered));
    }

    private static string FormatSummary(DownloadJob[] jobs)
    {
        var summary = DownloadJobsSummary.Compute(jobs);
        var parts = new List<string>(3);
        if (summary.ActiveCount > 0)
        {
            parts.Add($"{summary.ActiveCount} active");
            if (summary.TotalBytesPerSecond > 0)
                parts.Add(DownloadActionHelper.FormatSpeed(summary.TotalBytesPerSecond));
        }
        else if (summary.PausedCount > 0)
        {
            parts.Add($"{summary.PausedCount} paused");
        }

        if (summary.ActiveCount == 0 && summary.FailedCount > 0)
            parts.Add($"{summary.FailedCount} failed");
        if (summary.ActiveCount == 0 && summary.CompletedCount > 0)
            parts.Add($"{summary.CompletedCount} completed");

        return parts.Count > 0 ? string.Join(" · ", parts) : $"{jobs.Length} recent";
    }
}