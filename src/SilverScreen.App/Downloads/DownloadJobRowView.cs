using Gdk;
using Giral;
using Gtk;
using Serilog;
using SilverScreen.Common;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;
using Task = System.Threading.Tasks.Task;

namespace SilverScreen.Downloads;

[View]
public sealed partial class DownloadJobRowView(
    IDownloadService downloads,
    ILibraryService library,
    IThumbnailService thumbnails,
    IPlaybackModeRoutingService playback,
    INotificationService notifications)
    : View<Box, DownloadJob>
{
    private const int ThumbWidth = 64;
    private const int ThumbHeight = 36;
    private static readonly ILogger Logger = Log.ForContext<DownloadJobRowView>();

    protected override void OnViewModelBound()
    {
        var job = ViewModel;
        TitleLabel.SetText(job.Video.Title);
        TitleLabel.TooltipText = job.Video.Title;

        ProgressBar.Visible = !job.IsFinished;
        ProgressBar.Fraction = job.Status == DownloadJobStatus.PostProcessing
            ? 1.0
            : Math.Clamp(job.ProgressFraction, 0, 1);

        if (job.Status == DownloadJobStatus.Paused)
            ProgressBar.AddCssClass("downloads-progress-paused");
        else
            ProgressBar.RemoveCssClass("downloads-progress-paused");

        StatusLabel.SetText(FormatStatusLine(job));
        StatusLabel.TooltipText = job.Status == DownloadJobStatus.Failed && !string.IsNullOrWhiteSpace(job.ErrorMessage)
            ? job.ErrorMessage
            : null;

        ApplyStatusStyling(job.Status);

        var isCompleted = job.Status == DownloadJobStatus.Completed;
        var canPlay = isCompleted &&
                      job.Options.DestinationKind == DownloadDestinationKind.Library &&
                      library.ContainsPlayable(job.Video.Id);
        var canOpenFolder = isCompleted && !canPlay && !string.IsNullOrWhiteSpace(ResolveFolderPath(job));

        PlayButton.Visible = canPlay;
        OpenFolderButton.Visible = canOpenFolder;
        PauseButton.Visible = job.CanPause;
        ResumeButton.Visible = job.CanResume;
        RetryButton.Visible = job.CanRetry;
        CancelButton.Visible = job.CanCancel;
        RemoveButton.Visible = job.IsFinished;

        MediaStackState.Reset(ThumbStack, true);
        Bind(ThumbPicture, p => p.Paintable)
            .FromAsync(ct => LoadThumbnailAsync(job.Video, ct))
            .LatestWins()
            .Owned()
            .PendingValue(null)
            .OnStateChanged(state =>
            {
                if (!IsRetired)
                    MediaStackState.Apply(ThumbStack, state, ThumbPicture.Paintable is not null);
            });

        BindingLifetime.OnRetire(() =>
        {
            ThumbPicture.SetPaintable(null);
            ThumbStack.VisibleChildName = MediaStackState.Loading;
        });
    }

    private void ApplyStatusStyling(DownloadJobStatus status)
    {
        StatusLabel.RemoveCssClass("success");
        StatusLabel.RemoveCssClass("error");
        StatusLabel.RemoveCssClass("dim-label");
        StatusIcon.RemoveCssClass("success");
        StatusIcon.RemoveCssClass("error");

        switch (status)
        {
            case DownloadJobStatus.Completed:
                StatusLabel.AddCssClass("success");
                StatusIcon.IconName = "emblem-ok-symbolic";
                StatusIcon.AddCssClass("success");
                StatusIcon.Visible = true;
                break;

            case DownloadJobStatus.Failed:
                StatusLabel.AddCssClass("error");
                StatusIcon.IconName = "dialog-error-symbolic";
                StatusIcon.AddCssClass("error");
                StatusIcon.Visible = true;
                break;

            default:
                StatusLabel.AddCssClass("dim-label");
                StatusIcon.Visible = false;
                break;
        }
    }

    private async Task<Paintable?> LoadThumbnailAsync(VideoSummary video, CancellationToken ct)
    {
        try
        {
            var result = await thumbnails.GetThumbnailAsync(video, ct).ConfigureAwait(false);
            if (result is null)
                return null;

            using var pixbuf = await ImagePixbufLoader
                .DecodeAsync(result.LocalPath, ThumbWidth, ThumbHeight, ct)
                .ConfigureAwait(false);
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
                return job is { DownloadedBytes: > 0, TotalBytes: > 0 }
                    ? $"Paused · {job.ProgressFraction * 100:0}%"
                    : "Paused";
            case DownloadJobStatus.PostProcessing:
                return "Processing…";
            case DownloadJobStatus.Completed:
                if (job.Options.DestinationKind == DownloadDestinationKind.Library)
                    return job.TotalBytes is > 0
                        ? $"Saved to Library · {DownloadActionHelper.FormatBytes(job.TotalBytes.Value)}"
                        : "Saved to Library";
                var folderName = Path.GetFileName(job.TargetDirectory.TrimEnd(Path.DirectorySeparatorChar));
                return string.IsNullOrWhiteSpace(folderName)
                    ? $"Saved to {job.TargetDirectory}"
                    : $"Saved to {folderName}";
            case DownloadJobStatus.Failed:
                return string.IsNullOrWhiteSpace(job.ErrorMessage) ? "Download failed" : job.ErrorMessage;
            case DownloadJobStatus.Canceled:
                return "Canceled";
            default:
                var parts = new List<string>(4);
                if (job is { TotalBytes: > 0, DownloadedBytes: >= 0 })
                {
                    parts.Add($"{job.ProgressFraction * 100:0}%");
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
                    parts.Add(DownloadActionHelper.FormatEta(eta));

                return string.Join(" · ", parts);
        }
    }

    private static string? ResolveFolderPath(DownloadJob job)
    {
        if (!string.IsNullOrWhiteSpace(job.ResolvedFilePath))
        {
            var dir = Path.GetDirectoryName(job.ResolvedFilePath);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                return dir;
        }

        return !string.IsNullOrWhiteSpace(job.TargetDirectory) && Directory.Exists(job.TargetDirectory)
            ? job.TargetDirectory
            : null;
    }

    private void PopdownAncestorPopover()
    {
        if (Root.GetAncestor(Popover.GetGType()) is Popover popover)
            popover.Popdown();
    }

    private void OnPlayClicked()
    {
        if (!TryGetViewModel(out var job))
            return;

        var entry = library.TryGetPlayableEntry(job.Video.Id);
        if (entry is null)
        {
            notifications.ShowToast("Downloaded file is missing from disk.");
            return;
        }

        PopdownAncestorPopover();
        var playable = entry.ToPlayableVideoSummary(library.LibraryDirectory);
        PlayInternalAsync(playable).FireAndForget(Logger);
    }

    private async Task PlayInternalAsync(VideoSummary video)
    {
        try
        {
            var result = await playback.PlayAsync(new PlaybackRequest([video])).ConfigureAwait(false);
            if (!PlaybackResult.IsSuccessStatus(result))
                notifications.ShowToast(result);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to play completed download");
            notifications.ShowToast($"Could not play “{video.Title}”.");
        }
    }

    private void OnOpenFolderClicked()
    {
        if (!TryGetViewModel(out var job))
            return;

        var folder = ResolveFolderPath(job);
        if (string.IsNullOrWhiteSpace(folder))
            return;

        PopdownAncestorPopover();
        try
        {
            var uri = new Uri(folder.EndsWith(Path.DirectorySeparatorChar)
                ? folder
                : folder + Path.DirectorySeparatorChar);
            Launcher.LaunchAsync(uri).FireAndForget(Logger);
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Failed to open download folder {Folder}", folder);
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
