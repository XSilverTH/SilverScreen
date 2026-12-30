using Giral;
using Gtk;
using Serilog;
using SilverScreen.Common;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;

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

    private PrimaryAction _primaryAction;
    private bool _secondaryCancels;

    protected override void OnViewModelBound()
    {
        var job = ViewModel;
        TitleLabel.SetText(job.Video.Title);
        TitleLabel.TooltipText = job.Video.Title;

        ProgressBar.Visible = !job.IsFinished;
        ProgressBar.Fraction = job.Status == DownloadJobStatus.PostProcessing
            ? 1.0
            : Math.Clamp(job.ProgressFraction, 0, 1);
        ProgressBar.SetCssClass("downloads-progress-paused", job.Status == DownloadJobStatus.Paused);

        StatusLabel.SetText(FormatStatusLine(job));
        StatusLabel.TooltipText = job.Status == DownloadJobStatus.Failed && !string.IsNullOrWhiteSpace(job.ErrorMessage)
            ? job.ErrorMessage
            : null;

        var isCompleted = job.Status == DownloadJobStatus.Completed;
        var isFailed = job.Status == DownloadJobStatus.Failed;
        StatusLabel.SetCssClass("success", isCompleted);
        StatusLabel.SetCssClass("error", isFailed);
        StatusLabel.SetCssClass("dimmed", !isCompleted && !isFailed);
        StatusIcon.SetCssClass("success", isCompleted);
        StatusIcon.SetCssClass("error", isFailed);
        StatusIcon.Visible = isCompleted || isFailed;
        if (isCompleted) StatusIcon.IconName = "emblem-ok-symbolic";
        else if (isFailed) StatusIcon.IconName = "dialog-error-symbolic";

        ConfigureActions(job, isCompleted);

        MediaStackState.Reset(ThumbStack, true);
        Bind(ThumbPicture, p => p.Paintable)
            .FromAsync(ct => ImagePixbufLoader.LoadVideoThumbnailTextureAsync(
                thumbnails, job.Video, ThumbWidth, ThumbHeight, cancellationToken: ct))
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

    private void ConfigureActions(DownloadJob job, bool isCompleted)
    {
        var canPlay = isCompleted &&
                      job is { IsPlaylist: false, Options.DestinationKind: DownloadDestinationKind.Library } &&
                      library.ContainsPlayable(job.Video.Id);
        var canOpenFolder = isCompleted && !canPlay && !string.IsNullOrWhiteSpace(ResolveFolderPath(job));

        (_primaryAction, var icon, var tooltip) =
            (canPlay, canOpenFolder, job.CanPause, job.CanResume, job.CanRetry) switch
            {
                (true, _, _, _, _) => (PrimaryAction.Play, "media-playback-start-symbolic", "Play"),
                (_, true, _, _, _) => (PrimaryAction.OpenFolder, "folder-open-symbolic", "Open folder"),
                (_, _, true, _, _) => (PrimaryAction.Pause, "media-playback-pause-symbolic", "Pause download"),
                (_, _, _, true, _) => (PrimaryAction.Resume, "media-playback-start-symbolic", "Resume download"),
                (_, _, _, _, true) => (PrimaryAction.Retry, "view-refresh-symbolic", "Retry download"),
                _ => (PrimaryAction.None, null, null)
            };

        PrimaryActionButton.Visible = _primaryAction != PrimaryAction.None;
        if (icon is not null) PrimaryActionButton.IconName = icon;
        PrimaryActionButton.TooltipText = tooltip;

        _secondaryCancels = job.CanCancel;
        SecondaryActionButton.Visible = job.CanCancel || job.IsFinished;
        SecondaryActionButton.TooltipText = job.CanCancel ? "Cancel download" : "Dismiss";
    }

    private static string FormatStatusLine(DownloadJob job)
    {
        return job.Status switch
        {
            DownloadJobStatus.Queued => "Queued",
            DownloadJobStatus.Paused => job is { DownloadedBytes: > 0, TotalBytes: > 0 }
                ? $"Paused · {job.ProgressFraction * 100:0}%"
                : "Paused",
            DownloadJobStatus.PostProcessing => "Processing…",
            DownloadJobStatus.Failed => string.IsNullOrWhiteSpace(job.ErrorMessage)
                ? "Download failed"
                : job.ErrorMessage,
            DownloadJobStatus.Canceled => "Canceled",
            DownloadJobStatus.Completed => FormatCompletedStatus(job),
            _ => FormatActiveStatus(job)
        };
    }

    private static string FormatCompletedStatus(DownloadJob job)
    {
        if (job.IsPlaylist && !string.IsNullOrWhiteSpace(job.StatusText))
            return job.StatusText;
        if (job.Options.DestinationKind == DownloadDestinationKind.Library)
            return job.TotalBytes is > 0
                ? $"Saved to Library · {DownloadActionHelper.FormatBytes(job.TotalBytes.Value)}"
                : "Saved to Library";
        var folderName = Path.GetFileName(job.TargetDirectory.TrimEnd(Path.DirectorySeparatorChar));
        return string.IsNullOrWhiteSpace(folderName) ? $"Saved to {job.TargetDirectory}" : $"Saved to {folderName}";
    }

    private static string FormatActiveStatus(DownloadJob job)
    {
        var parts = new List<string>(4);
        if (job.IsPlaylist)
        {
            parts.Add(job.StatusText ?? "Downloading playlist…");
        }
        else if (job is { TotalBytes: > 0, DownloadedBytes: >= 0 })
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
        if (job is { IsPlaylist: false, Eta: { } eta })
            parts.Add(DownloadActionHelper.FormatEta(eta));

        return string.Join(" · ", parts);
    }

    private static string? ResolveFolderPath(DownloadJob job)
    {
        if (!string.IsNullOrWhiteSpace(job.ResolvedFilePath))
        {
            if (Directory.Exists(job.ResolvedFilePath)) return job.ResolvedFilePath;
            var dir = Path.GetDirectoryName(job.ResolvedFilePath);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir)) return dir;
        }

        return !string.IsNullOrWhiteSpace(job.TargetDirectory) && Directory.Exists(job.TargetDirectory)
            ? job.TargetDirectory
            : null;
    }

    private void OnPrimaryActionClicked()
    {
        if (!TryGetViewModel(out var job)) return;
        switch (_primaryAction)
        {
            case PrimaryAction.Play:
                var entry = library.TryGetPlayableEntry(job.Video.Id);
                if (entry is null)
                {
                    notifications.ShowToast("Downloaded file is missing from disk.");
                    return;
                }

                Root.PopdownAncestorPopover();
                var playable = entry.ToPlayableVideoSummary(library.LibraryDirectory);
                UiHelpers.PlayAndToastAsync(playback, new PlaybackRequest([playable]), notifications, "Downloads",
                        fallbackTitle: playable.Title)
                    .FireAndForget(Logger);
                break;
            case PrimaryAction.OpenFolder:
                Root.PopdownAncestorPopover();
                UiHelpers.OpenFolder(ResolveFolderPath(job));
                break;
            case PrimaryAction.Pause: downloads.PauseAsync(job.Id).FireAndForget(Logger); break;
            case PrimaryAction.Resume: downloads.ResumeAsync(job.Id).FireAndForget(Logger); break;
            case PrimaryAction.Retry: downloads.RetryAsync(job.Id).FireAndForget(Logger); break;
        }
    }

    private void OnSecondaryActionClicked()
    {
        if (!TryGetViewModel(out var job)) return;
        (_secondaryCancels ? downloads.CancelAsync(job.Id) : downloads.RemoveAsync(job.Id)).FireAndForget(Logger);
    }

    private enum PrimaryAction
    {
        None,
        Play,
        OpenFolder,
        Pause,
        Resume,
        Retry
    }
}