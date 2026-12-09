using Gdk;
using Giral;
using Gtk;
using Serilog;
using SilverScreen.Common;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;

namespace SilverScreen.Downloads;

[View]
public sealed partial class DownloadJobRowView(
    IDownloadService downloads,
    IThumbnailService thumbnails)
    : View<Box, DownloadJob>
{
    private static readonly ILogger Logger = Log.ForContext<DownloadJobRowView>();

    protected override void OnViewModelBound()
    {
        var job = ViewModel;
        TitleLabel.SetText(job.Video.Title);

        ProgressBar.Visible = !job.IsFinished;
        ProgressBar.Fraction = job.Status == DownloadJobStatus.PostProcessing
            ? 1.0
            : Math.Clamp(job.ProgressFraction, 0, 1);

        StatusLabel.SetText(FormatStatusLine(job));
        if (job.Status == DownloadJobStatus.Failed)
            StatusLabel.AddCssClass("error");
        else
            StatusLabel.RemoveCssClass("error");

        PauseButton.Visible = job.CanPause;
        ResumeButton.Visible = job.CanResume;
        RetryButton.Visible = job.CanRetry;
        CancelButton.Visible = job.CanCancel;
        RemoveButton.Visible = job.IsFinished;

        ThumbStack.VisibleChildName = "placeholder";
        Bind(ThumbPicture, p => p.Paintable)
            .FromAsync(ct => LoadThumbnailAsync(job.Video, ct))
            .LatestWins()
            .Owned()
            .PendingValue(null)
            .OnStateChanged(_ =>
            {
                if (!IsRetired)
                    ThumbStack.VisibleChildName = ThumbPicture.Paintable is not null
                        ? "picture"
                        : "placeholder";
            });
    }

    private async Task<Paintable?> LoadThumbnailAsync(VideoSummary video, CancellationToken ct)
    {
        try
        {
            var result = await thumbnails.GetThumbnailAsync(video, ct).ConfigureAwait(false);
            if (result is null)
                return null;

            using var pixbuf = await ImagePixbufLoader.DecodeAsync(result.LocalPath, 96, 54, ct).ConfigureAwait(false);
            return pixbuf is not null ? Texture.NewForPixbuf(pixbuf) : null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static string FormatStatusLine(DownloadJob job)
    {
        switch (job.Status)
        {
            case DownloadJobStatus.Queued:
                return "Queued";
            case DownloadJobStatus.Paused:
                return job.DownloadedBytes is > 0 && job.TotalBytes is > 0
                    ? $"Paused · {job.ProgressFraction * 100:0.#}% ({DownloadActionHelper.FormatBytes(job.DownloadedBytes.Value)} / {DownloadActionHelper.FormatBytes(job.TotalBytes.Value)})"
                    : "Paused";
            case DownloadJobStatus.PostProcessing:
                return "Processing media & metadata…";
            case DownloadJobStatus.Completed:
                return job.Options.DestinationKind == DownloadDestinationKind.Library
                    ? "Saved to Library"
                    : $"Saved to {job.TargetDirectory}";
            case DownloadJobStatus.Failed:
                return string.IsNullOrWhiteSpace(job.ErrorMessage) ? "Download failed" : $"Failed: {job.ErrorMessage}";
            case DownloadJobStatus.Canceled:
                return "Canceled";
            default:
                var parts = new List<string>(4);
                if (job.TotalBytes is > 0 && job.DownloadedBytes is >= 0)
                {
                    parts.Add($"{job.ProgressFraction * 100:0.#}%");
                    parts.Add(
                        $"{DownloadActionHelper.FormatBytes(job.DownloadedBytes.Value)} / {DownloadActionHelper.FormatBytes(job.TotalBytes.Value)}");
                }
                else if (job.DownloadedBytes is > 0)
                {
                    parts.Add(DownloadActionHelper.FormatBytes(job.DownloadedBytes.Value));
                }
                else
                {
                    parts.Add(job.StatusText ?? "Starting…");
                }

                if (job.SpeedBytesPerSecond is > 0)
                    parts.Add(DownloadActionHelper.FormatSpeed(job.SpeedBytesPerSecond.Value));
                if (job.Eta is { } eta)
                    parts.Add($"ETA {DownloadActionHelper.FormatEta(eta)}");

                return string.Join(" · ", parts);
        }
    }

    private void OnPauseClicked()
    {
        if (TryGetViewModel(out var job))
            downloads.PauseAsync(job.Id).FireAndForget(Logger);
    }

    private void OnResumeClicked()
    {
        if (TryGetViewModel(out var job))
            downloads.ResumeAsync(job.Id).FireAndForget(Logger);
    }

    private void OnRetryClicked()
    {
        if (TryGetViewModel(out var job))
            downloads.RetryAsync(job.Id).FireAndForget(Logger);
    }

    private void OnCancelClicked()
    {
        if (TryGetViewModel(out var job))
            downloads.CancelAsync(job.Id).FireAndForget(Logger);
    }

    private void OnRemoveClicked()
    {
        if (TryGetViewModel(out var job))
            downloads.RemoveAsync(job.Id).FireAndForget(Logger);
    }
}
