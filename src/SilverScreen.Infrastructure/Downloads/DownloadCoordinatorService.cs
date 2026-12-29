using System.Diagnostics;
using Serilog;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Common;
using SilverScreen.Infrastructure.Player;
using SilverScreen.Infrastructure.YouTube;
using YoutubeAPI.Downloads;
using ApiDownloadOptions = YoutubeAPI.Downloads.DownloadOptions;
using ApiDownloadProgress = YoutubeAPI.Downloads.DownloadProgress;
using ApiDownloadResult = YoutubeAPI.Downloads.DownloadResult;
using CoreDownloadJob = SilverScreen.Core.Downloads.DownloadJob;

namespace SilverScreen.Infrastructure.Downloads;

public sealed class DownloadJobEventArgs(CoreDownloadJob job) : EventArgs
{
    public CoreDownloadJob Job { get; } = job;
}

/// <summary>
///     App-managed native <c>YoutubeAPI</c> download worker pool with bounded concurrency,
///     per-job progress/speed/ETA, pause/resume via partial files, cancel/retry, and persisted
///     queue recovery across restarts.
/// </summary>
public sealed class DownloadCoordinatorService : IDownloadService, IDisposable
{
    private const int CurrentQueueSchemaVersion = 1;
    private static readonly ILogger Logger = Log.ForContext<DownloadCoordinatorService>();
    private static readonly TimeSpan ProgressNotifyInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan QueuePersistInterval = TimeSpan.FromSeconds(2);

    private readonly Dictionary<Guid, CancellationTokenSource> _activeCts = [];
    private readonly Dictionary<Guid, Task> _activeTasks = [];
    private readonly HashSet<Guid> _cancelRequested = [];
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly bool _enablePostProcessing;

    private readonly Func<CoreDownloadJob, ApiDownloadOptions, Action<ApiDownloadProgress>, CancellationToken,
        Task<ApiDownloadResult>> _executeDownloadAsync;

    private readonly Func<CoreDownloadJob, ApiDownloadOptions, DownloadBatchOptions, Action<DownloadBatchProgress>,
        CancellationToken, Task<DownloadBatchResult>>? _executePlaylistDownloadAsync;

    private readonly LibraryBundleDownloader? _bundleDownloader;
    private readonly List<CoreDownloadJob> _jobs = [];
    private readonly ILibraryService _libraryService;
    private readonly Lock _lock = new();
    private readonly IOfflineModeService? _offlineMode;
    private readonly IPreferencesService _preferencesService;
    private readonly string _queueFilePath;
    private readonly ISponsorBlockService? _sponsorBlockService;
    private readonly ISubtitleDownloadService? _subtitleDownloadService;
    private readonly IThumbnailService? _thumbnailService;
    private readonly IYouTubeClientProvider? _clientProvider;
    private bool _disposed;
    private long _lastPersistTick;
    private long _lastProgressNotifyTick;

    public DownloadCoordinatorService(
        IPreferencesService preferencesService,
        ILibraryService libraryService,
        IYouTubeClientProvider clientProvider,
        ISubtitleDownloadService subtitleDownloadService,
        IYouTubeMediaResolver? mediaResolver = null,
        IThumbnailService? thumbnailService = null,
        ISponsorBlockService? sponsorBlockService = null,
        IOfflineModeService? offlineMode = null)
        : this(
            preferencesService,
            libraryService,
            Path.Combine(ApplicationPaths.DataAppDirectory, "downloads.json"),
            CreateClientExecutor(clientProvider ?? throw new ArgumentNullException(nameof(clientProvider))),
            thumbnailService,
            sponsorBlockService,
            true,
            CreatePlaylistClientExecutor(clientProvider),
            offlineMode)
    {
        ArgumentNullException.ThrowIfNull(subtitleDownloadService);
        _clientProvider = clientProvider;
        _subtitleDownloadService = subtitleDownloadService;
        _bundleDownloader = new LibraryBundleDownloader(
            clientProvider,
            libraryService,
            subtitleDownloadService,
            mediaResolver,
            thumbnailService,
            sponsorBlockService);
    }

    internal DownloadCoordinatorService(
        IPreferencesService preferencesService,
        ILibraryService libraryService,
        string queueFilePath,
        Func<CoreDownloadJob, ApiDownloadOptions, Action<ApiDownloadProgress>, CancellationToken,
            Task<ApiDownloadResult>> executeDownloadAsync,
        IThumbnailService? thumbnailService = null,
        ISponsorBlockService? sponsorBlockService = null,
        bool enablePostProcessing = false,
        Func<CoreDownloadJob, ApiDownloadOptions, DownloadBatchOptions, Action<DownloadBatchProgress>,
            CancellationToken, Task<DownloadBatchResult>>? executePlaylistDownloadAsync = null,
        IOfflineModeService? offlineMode = null)
    {
        _preferencesService = preferencesService ?? throw new ArgumentNullException(nameof(preferencesService));
        _libraryService = libraryService ?? throw new ArgumentNullException(nameof(libraryService));
        _queueFilePath = string.IsNullOrWhiteSpace(queueFilePath)
            ? throw new ArgumentException("Queue file path is required.", nameof(queueFilePath))
            : queueFilePath;
        _executeDownloadAsync = executeDownloadAsync ?? throw new ArgumentNullException(nameof(executeDownloadAsync));
        _executePlaylistDownloadAsync = executePlaylistDownloadAsync;
        _thumbnailService = thumbnailService;
        _sponsorBlockService = sponsorBlockService;
        _enablePostProcessing = enablePostProcessing;
        _offlineMode = offlineMode;

        LoadQueueFromDisk();
        _preferencesService.PreferencesChanged += OnPreferencesChanged;
    }

    public void Dispose()
    {
        Task[] running;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _preferencesService.PreferencesChanged -= OnPreferencesChanged;

            for (var i = 0; i < _jobs.Count; i++)
                if (_jobs[i].IsActive)
                    _jobs[i] = WithIdleStatus(_jobs[i], DownloadJobStatus.Paused, "Paused");

            PersistQueueLocked(true);
            _disposeCts.Cancel();
            running = [.. _activeTasks.Values];
        }

        try
        {
            Task.WhenAll(running).Wait(TimeSpan.FromSeconds(3));
        }
        catch (Exception)
        {
        }

        _disposeCts.Dispose();
    }

    public IReadOnlyList<CoreDownloadJob> Jobs
    {
        get
        {
            lock (_lock)
            {
                return [.. _jobs];
            }
        }
    }

    public event EventHandler? JobsChanged;

    public Task<DownloadEnqueueResult> EnqueueAsync(
        DownloadEnqueueRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (request.Videos.Count == 0)
            return Task.FromResult(new DownloadEnqueueResult(0, 0, "No videos selected to download."));

        var prefs = _preferencesService.GetPreferences();
        var options = request.Options.Normalized();
        var targetDirectory = options.ResolveTargetDirectory(prefs.LibraryDirectory);
        var enqueued = 0;
        var skipped = 0;

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            foreach (var video in request.Videos)
            {
                if (string.IsNullOrWhiteSpace(video.Id) || !PlaybackRequest.LooksLikeYouTubeVideoId(video.Id))
                {
                    skipped++;
                    continue;
                }

                var duplicate = _jobs.Any(j =>
                    !j.IsTrackAddition &&
                    string.Equals(j.Video.Id, video.Id, StringComparison.Ordinal) &&
                    string.Equals(j.TargetDirectory, targetDirectory, StringComparison.Ordinal) &&
                    (j.IsActive || j.Status == DownloadJobStatus.Paused));
                if (duplicate)
                {
                    skipped++;
                    continue;
                }

                _jobs.Insert(0, new CoreDownloadJob(
                    Guid.NewGuid(), video, options, targetDirectory, request.PresetName,
                    DownloadJobStatus.Queued, 0, null, null, null, null, "Queued", null, null,
                    DateTimeOffset.UtcNow));
                enqueued++;
            }

            if (enqueued > 0)
                PersistQueueLocked(true);
        }

        if (enqueued > 0)
        {
            ScheduleProcessing();
            JobsChanged?.Invoke(this, EventArgs.Empty);
        }

        var message = (enqueued, skipped) switch
        {
            (0, > 0) => "Selected video(s) cannot be downloaded or are already queued.",
            (1, 0) => $"Queued “{request.Videos[0].Title}” for download.",
            (> 1, 0) => $"Queued {enqueued} videos for download.",
            _ => $"Queued {enqueued} videos ({skipped} skipped)."
        };

        return Task.FromResult(new DownloadEnqueueResult(enqueued, skipped, message));
    }

    public Task<DownloadEnqueueResult> EnqueueTrackAsync(
        TrackDownloadEnqueueRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var video = request.Video;
        var target = request.Target;
        if (string.IsNullOrWhiteSpace(video.Id) || !PlaybackRequest.LooksLikeYouTubeVideoId(video.Id))
            return Task.FromResult(new DownloadEnqueueResult(0, 1, "Video cannot be downloaded."));

        var prefs = _preferencesService.GetPreferences();
        var options = new SilverScreen.Core.Downloads.DownloadOptions
        {
            DestinationKind = DownloadDestinationKind.Library,
            PreferredCodec = request.PreferredCodec,
            StyledSubtitles = target.StyledSubtitles
        }.Normalized();
        var targetDirectory = _libraryService.GetBundleDirectory(video.Id);

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var duplicate = _jobs.Any(j =>
                j.TrackTarget is { } existing &&
                string.Equals(j.Video.Id, video.Id, StringComparison.Ordinal) &&
                existing.Kind == target.Kind &&
                string.Equals(existing.Key, target.Key, StringComparison.OrdinalIgnoreCase) &&
                (j.IsActive || j.Status == DownloadJobStatus.Paused));

            if (duplicate)
                return Task.FromResult(new DownloadEnqueueResult(0, 1,
                    $"“{target.DisplayLabel}” is already queued for download."));

            _jobs.Insert(0, new CoreDownloadJob(
                Guid.NewGuid(),
                video,
                options,
                targetDirectory,
                target.DisplayLabel,
                DownloadJobStatus.Queued,
                0,
                null,
                null,
                null,
                null,
                $"Queued {target.DisplayLabel}",
                null,
                null,
                DateTimeOffset.UtcNow,
                TrackTarget: target));
            PersistQueueLocked(true);
        }

        ScheduleProcessing();
        JobsChanged?.Invoke(this, EventArgs.Empty);
        return Task.FromResult(new DownloadEnqueueResult(1, 0, $"Downloading {target.DisplayLabel}…"));
    }

    public Task<DownloadEnqueueResult> EnqueuePlaylistAsync(
        PlaylistDownloadEnqueueRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(request.PlaylistId))
            return Task.FromResult(new DownloadEnqueueResult(0, 1, "Playlist cannot be downloaded."));

        var prefs = _preferencesService.GetPreferences();
        var options = request.Options.Normalized();
        var title = string.IsNullOrWhiteSpace(request.Title) ? "Playlist" : request.Title.Trim();
        var baseDir = options.ResolveTargetDirectory(prefs.LibraryDirectory);
        var targetDirectory = Path.Combine(baseDir, SanitizeFolderName(title));

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var duplicate = _jobs.Any(j =>
                string.Equals(j.PlaylistId, request.PlaylistId, StringComparison.Ordinal) &&
                string.Equals(j.TargetDirectory, targetDirectory, StringComparison.Ordinal) &&
                (j.IsActive || j.Status == DownloadJobStatus.Paused));
            if (duplicate)
                return Task.FromResult(new DownloadEnqueueResult(0, 1, $"Playlist “{title}” is already queued."));

            var placeholder = new VideoSummary(
                request.PlaylistId,
                title,
                string.Empty,
                TimeSpan.Zero,
                request.ThumbnailUrl ?? string.Empty,
                false);

            _jobs.Insert(0, new CoreDownloadJob(
                Guid.NewGuid(),
                placeholder,
                options,
                targetDirectory,
                request.PresetName,
                DownloadJobStatus.Queued,
                0,
                null,
                null,
                null,
                null,
                "Queued playlist",
                null,
                null,
                DateTimeOffset.UtcNow,
                PlaylistId: request.PlaylistId));
            PersistQueueLocked(true);
        }

        ScheduleProcessing();
        JobsChanged?.Invoke(this, EventArgs.Empty);

        return Task.FromResult(new DownloadEnqueueResult(1, 0, $"Queued playlist “{title}” for download."));
    }

    public Task PauseAllActiveAsync()
    {
        List<Guid> toPause;
        lock (_lock)
        {
            if (_disposed) return Task.CompletedTask;
            toPause = _jobs.Where(static j => j.CanPause).Select(static j => j.Id).ToList();
        }

        foreach (var id in toPause)
            _ = PauseAsync(id);
        return Task.CompletedTask;
    }

    public Task PauseAsync(Guid jobId)
    {
        TryMutateJob(jobId, job =>
        {
            if (!job.CanPause) return null;
            if (job.Status == DownloadJobStatus.Queued)
                return WithIdleStatus(job, DownloadJobStatus.Paused, "Paused");

            if (_activeCts.TryGetValue(jobId, out var cts))
                cts.Cancel();
            return null;
        }, out _);
        return Task.CompletedTask;
    }

    public Task ResumeAsync(Guid jobId)
    {
        if (TryMutateJob(jobId, job =>
            {
                if (!job.CanResume) return null;
                _cancelRequested.Remove(jobId);
                return job with { Status = DownloadJobStatus.Queued, ErrorMessage = null, StatusText = "Queued" };
            }, out _))
            ScheduleProcessing();

        return Task.CompletedTask;
    }

    public Task CancelAsync(Guid jobId)
    {
        (string Dir, string VideoId)? cleanup = null;
        TryMutateJob(jobId, job =>
        {
            if (!job.CanCancel) return null;
            if (job.Status is DownloadJobStatus.Queued or DownloadJobStatus.Paused)
            {
                cleanup = (job.TargetDirectory, job.Video.Id);
                return WithIdleStatus(job, DownloadJobStatus.Canceled, "Canceled");
            }

            if (_activeCts.TryGetValue(jobId, out var cts))
            {
                _cancelRequested.Add(jobId);
                cts.Cancel();
            }

            return null;
        }, out _);

        if (cleanup is { } target)
            CleanupPartFiles(target.Dir, target.VideoId);

        return Task.CompletedTask;
    }

    public Task RetryAsync(Guid jobId)
    {
        if (TryMutateJob(jobId, job =>
            {
                if (!job.CanRetry) return null;
                _cancelRequested.Remove(jobId);
                return WithIdleStatus(job, DownloadJobStatus.Queued, "Queued") with
                {
                    ProgressFraction = 0,
                    DownloadedBytes = null,
                    TotalBytes = null,
                    ErrorMessage = null,
                    CompletedAt = null
                };
            }, out _))
            ScheduleProcessing();

        return Task.CompletedTask;
    }

    public Task RemoveAsync(Guid jobId)
    {
        var changed = false;
        lock (_lock)
        {
            if (_disposed) return Task.CompletedTask;
            var index = FindJobIndexLocked(jobId);
            if (index >= 0 && !_jobs[index].IsActive)
            {
                _jobs.RemoveAt(index);
                PersistQueueLocked(true);
                changed = true;
            }
        }

        if (changed)
            JobsChanged?.Invoke(this, EventArgs.Empty);

        return Task.CompletedTask;
    }

    public Task ClearFinishedAsync()
    {
        int removed;
        lock (_lock)
        {
            if (_disposed) return Task.CompletedTask;
            removed = _jobs.RemoveAll(static j => j.IsFinished);
            if (removed > 0)
                PersistQueueLocked(true);
        }

        if (removed > 0)
            JobsChanged?.Invoke(this, EventArgs.Empty);

        return Task.CompletedTask;
    }

    public event EventHandler<DownloadJobEventArgs>? JobCompleted;
    public event EventHandler<DownloadJobEventArgs>? JobFailed;

    private void OnPreferencesChanged(object? sender, AppPreferences preferences)
    {
        ScheduleProcessing();
    }

    private void ScheduleProcessing()
    {
        List<(CoreDownloadJob Job, CancellationToken Token)> toStart = [];
        var maxConcurrency = Math.Clamp(
            _preferencesService.GetPreferences().MaxConcurrentDownloads,
            AppPreferences.MinConcurrentDownloads,
            AppPreferences.MaxConcurrentDownloadsLimit);

        lock (_lock)
        {
            if (_disposed || _offlineMode?.IsOfflineMode == true) return;

            while (_activeTasks.Count + toStart.Count < maxConcurrency)
            {
                var nextIndex = _jobs.FindLastIndex(static j => j.Status == DownloadJobStatus.Queued);
                if (nextIndex < 0)
                    break;

                var job = _jobs[nextIndex] with
                {
                    Status = DownloadJobStatus.Downloading,
                    ErrorMessage = null,
                    StatusText = "Starting…"
                };
                _jobs[nextIndex] = job;

                var cts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
                _activeCts[job.Id] = cts;
                toStart.Add((job, cts.Token));
            }

            if (toStart.Count > 0)
                PersistQueueLocked(true);
        }

        if (toStart.Count == 0)
            return;

        foreach (var (job, token) in toStart)
        {
            var task = Task.Run(() => RunJobAsync(job, token), CancellationToken.None);
            lock (_lock)
            {
                if (_disposed) continue;
                _activeTasks[job.Id] = task;
            }
        }

        JobsChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task RunJobAsync(CoreDownloadJob initialJob, CancellationToken cancellationToken)
    {
        var jobId = initialJob.Id;
        try
        {
            if (initialJob.IsPlaylist)
                await RunPlaylistJobCoreAsync(initialJob, cancellationToken).ConfigureAwait(false);
            else
                await RunSingleJobCoreAsync(initialJob, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            var shouldCleanup = false;
            TryMutateJob(jobId, job =>
            {
                shouldCleanup = _cancelRequested.Contains(jobId);
                return shouldCleanup
                    ? WithIdleStatus(job, DownloadJobStatus.Canceled, "Canceled")
                    : WithIdleStatus(job, DownloadJobStatus.Paused, "Paused");
            }, out _);

            if (shouldCleanup && !initialJob.IsPlaylist)
                CleanupPartFiles(initialJob.TargetDirectory, initialJob.Video.Id);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Download job {JobId} failed", jobId);
            FailJob(jobId, DiagnosticSanitizer.Sanitize(ex.Message));
        }
        finally
        {
            CancellationTokenSource? cts;
            lock (_lock)
            {
                _activeTasks.Remove(jobId);
                _activeCts.Remove(jobId, out cts);
                _cancelRequested.Remove(jobId);
            }

            cts?.Dispose();
            ScheduleProcessing();
        }
    }

    private async Task RunSingleJobCoreAsync(CoreDownloadJob initialJob, CancellationToken cancellationToken)
    {
        var jobId = initialJob.Id;
        Task<IReadOnlyList<SponsorBlockSegment>>? sponsorBlockTask = null;

        var prefs = _preferencesService.GetPreferences();
        Directory.CreateDirectory(initialJob.TargetDirectory);

        if (initialJob.TrackTarget is { } trackTarget && _bundleDownloader is not null)
        {
            var trackOutput = await _bundleDownloader.DownloadSingleTrackAsync(
                initialJob,
                trackTarget,
                p => ApplyBundleProgress(jobId, p),
                cancellationToken).ConfigureAwait(false);
            CompleteJob(jobId, $"Downloaded {trackTarget.DisplayLabel}", trackOutput);
            return;
        }

        var options = initialJob.Options.Normalized();
        var isLibrary = options.DestinationKind == DownloadDestinationKind.Library;
        if (isLibrary && _bundleDownloader is not null)
        {
            var bundleOutput = await _bundleDownloader.DownloadFullBundleAsync(
                initialJob,
                p => ApplyBundleProgress(jobId, p),
                cancellationToken).ConfigureAwait(false);
            CompleteJob(jobId, "Completed", bundleOutput);
            return;
        }

        var previousEntry = isLibrary ? _libraryService.TryGetEntry(initialJob.Video.Id) : null;
        var hasPartFiles = HasPartFiles(initialJob.TargetDirectory, initialJob.Video.Id);
        var forceOverwrite = isLibrary && previousEntry is not null && !hasPartFiles;

        if (_sponsorBlockService is not null &&
            (isLibrary || options.SponsorBlockMode != SponsorBlockDownloadMode.Off))
        {
            var categories = isLibrary
                ? SponsorBlockCategories.All
                : prefs.SponsorBlockCategories.Count > 0
                    ? (IReadOnlyList<string>)[.. prefs.SponsorBlockCategories]
                    : SponsorBlockCategories.All;
            sponsorBlockTask = FetchSponsorBlockSegmentsBestEffortAsync(
                initialJob.Video.Id, categories, cancellationToken);
        }

        var result = await ExecuteWithCodecFallbackAsync(
                initialJob, forceOverwrite, progress => ApplyProgress(jobId, progress), cancellationToken)
            .ConfigureAwait(false);

        if (options.SubtitleMode == DownloadSubtitleMode.Embedded && result.Sidecars.Count > 0)
            foreach (var sidecar in result.Sidecars)
                if (sidecar.EndsWith(".vtt", StringComparison.OrdinalIgnoreCase))
                    AtomicJsonFile.TryDelete(sidecar);

        var resolvedPath = ResolveOutputFilePath(result.Path, initialJob.TargetDirectory, initialJob.Video.Id);
        if (string.IsNullOrWhiteSpace(resolvedPath) || !File.Exists(resolvedPath))
        {
            FailJob(jobId, "Download finished, but the output media file could not be found.");
            return;
        }

        var sponsorSegments = sponsorBlockTask is not null
            ? await sponsorBlockTask.ConfigureAwait(false)
            : [];

        List<string>? styledSubsToEmbed = null;
        if (!isLibrary && options.SubtitleMode != DownloadSubtitleMode.None && options.StyledSubtitles &&
            _subtitleDownloadService is not null && _clientProvider is not null)
        {
            styledSubsToEmbed = await DownloadStyledCustomFolderSubtitlesBestEffortAsync(
                initialJob, resolvedPath, options, cancellationToken).ConfigureAwait(false);
        }

        if (_enablePostProcessing)
        {
            TryMutateJob(jobId, static job => job.Status == DownloadJobStatus.PostProcessing
                ? null
                : WithIdleStatus(job, DownloadJobStatus.PostProcessing, "Processing…"), out _);
            resolvedPath = await DownloadPostProcessor
                .ProcessAsync(initialJob, resolvedPath, sponsorSegments, cancellationToken,
                    options.SubtitleMode == DownloadSubtitleMode.Embedded ? styledSubsToEmbed : null)
                .ConfigureAwait(false);
            if (options.SubtitleMode == DownloadSubtitleMode.Embedded && styledSubsToEmbed is not null)
                foreach (var subPath in styledSubsToEmbed)
                    AtomicJsonFile.TryDelete(subPath);
        }

        if (isLibrary)
        {
            var actualHeight = options.MediaMode == DownloadMediaMode.AudioOnly
                ? null
                : options.Quality.GetTargetHeight();
            var actualExt = Path.GetExtension(resolvedPath).TrimStart('.');
            await FinalizeLibraryEntryAsync(
                    initialJob, resolvedPath, actualHeight, actualExt, previousEntry, sponsorSegments)
                .ConfigureAwait(false);
        }

        CompleteJob(jobId, "Completed", resolvedPath);
    }

    private async Task<ApiDownloadResult> ExecuteWithCodecFallbackAsync(
        CoreDownloadJob job,
        bool forceOverwrite,
        Action<ApiDownloadProgress> onProgress,
        CancellationToken cancellationToken)
    {
        var apiOptions = YoutubeApiDownloadOptionsMapper.Build(job, true, forceOverwrite);
        try
        {
            return await _executeDownloadAsync(job, apiOptions, onProgress, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
            when (apiOptions.VideoFilter is not null &&
                  ex.Message.Contains("No video stream matches", StringComparison.OrdinalIgnoreCase))
        {
            Logger.Debug("Preferred codec {Codec} unavailable for {VideoId}; falling back to any codec",
                job.Options.PreferredCodec, job.Video.Id);
            var fallbackOptions = YoutubeApiDownloadOptionsMapper.Build(job, false, forceOverwrite);
            return await _executeDownloadAsync(job, fallbackOptions, onProgress, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static Func<CoreDownloadJob, ApiDownloadOptions, Action<ApiDownloadProgress>, CancellationToken,
        Task<ApiDownloadResult>> CreateClientExecutor(IYouTubeClientProvider clientProvider)
    {
        return async (job, options, onProgress, ct) =>
        {
            var ytJob = clientProvider.GetClient().Downloads.CreateJob(job.Video.Id, options);
            ytJob.ProgressChanged += onProgress;
            try
            {
                await ytJob.StartAsync(ct).ConfigureAwait(false);
                return await ytJob.Completion.ConfigureAwait(false);
            }
            finally
            {
                ytJob.ProgressChanged -= onProgress;
            }
        };
    }

    private static Func<CoreDownloadJob, ApiDownloadOptions, DownloadBatchOptions, Action<DownloadBatchProgress>,
        CancellationToken, Task<DownloadBatchResult>> CreatePlaylistClientExecutor(
        IYouTubeClientProvider clientProvider)
    {
        return async (job, options, batchOptions, onProgress, ct) =>
        {
            var batch = clientProvider.GetClient().Downloads.CreatePlaylist(job.PlaylistId!, options, batchOptions);
            batch.ProgressChanged += onProgress;
            try
            {
                await batch.StartAsync(ct).ConfigureAwait(false);
                return await batch.Completion.ConfigureAwait(false);
            }
            finally
            {
                batch.ProgressChanged -= onProgress;
            }
        };
    }

    private async Task RunPlaylistJobCoreAsync(CoreDownloadJob initialJob, CancellationToken cancellationToken)
    {
        var jobId = initialJob.Id;
        if (_executePlaylistDownloadAsync is null)
        {
            FailJob(jobId, "Playlist downloads are not configured.");
            return;
        }

        var prefs = _preferencesService.GetPreferences();
        Directory.CreateDirectory(initialJob.TargetDirectory);

        var apiOptions = YoutubeApiDownloadOptionsMapper.Build(initialJob);
        var batchOptions = new DownloadBatchOptions
        {
            Concurrency = Math.Clamp(
                prefs.MaxConcurrentDownloads,
                AppPreferences.MinConcurrentDownloads,
                AppPreferences.MaxConcurrentDownloadsLimit)
        };

        var result = await _executePlaylistDownloadAsync(
                initialJob, apiOptions, batchOptions,
                progress => ApplyPlaylistProgress(jobId, progress),
                cancellationToken)
            .ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();

        if (result.SourceError is not null && result.Completed == 0)
        {
            FailJob(jobId, DiagnosticSanitizer.Sanitize(result.SourceError.Message));
            return;
        }

        if (result.Failed > 0 && result.Completed == 0)
        {
            var firstError = result.Items.FirstOrDefault(static i => i.Error is not null)?.Error?.Message
                             ?? "Failed to download playlist videos.";
            FailJob(jobId, DiagnosticSanitizer.Sanitize(firstError));
            return;
        }

        var summary = result.Failed > 0
            ? $"Completed ({result.Completed} downloaded, {result.Failed} failed)"
            : result.Completed == 1
                ? "Completed (1 video)"
                : $"Completed ({result.Completed} videos)";

        CompleteJob(jobId, summary, initialJob.TargetDirectory);
    }

    private void CompleteJob(Guid jobId, string statusText, string resolvedFilePath)
    {
        if (TryMutateJob(jobId, job => WithIdleStatus(job, DownloadJobStatus.Completed, statusText) with
            {
                ProgressFraction = 1.0,
                ErrorMessage = null,
                ResolvedFilePath = resolvedFilePath,
                CompletedAt = DateTimeOffset.UtcNow
            }, out var completed) && completed is not null)
            JobCompleted?.Invoke(this, new DownloadJobEventArgs(completed));
    }

    private void ApplyPlaylistProgress(Guid jobId, DownloadBatchProgress progress)
    {
        UpdateProgressThrottled(jobId, current =>
        {
            if (current.Status is DownloadJobStatus.Canceled or DownloadJobStatus.Paused or DownloadJobStatus.Completed
                or DownloadJobStatus.Failed)
                return null;

            double fraction = 0;
            if (progress.Total is > 0)
            {
                double itemSum = 0;
                foreach (var item in progress.Items)
                    itemSum += item.State == DownloadState.Completed
                        ? 1.0
                        : item.TotalBytes is > 0
                            ? Math.Clamp((double)item.BytesDownloaded / item.TotalBytes.Value, 0, 1)
                            : 0;
                fraction = Math.Clamp(itemSum / progress.Total.Value, 0, 1);
            }
            else if (progress.TotalBytes is > 0)
            {
                fraction = Math.Clamp((double)progress.BytesDownloaded / progress.TotalBytes.Value, 0, 1);
            }

            double speed = 0;
            foreach (var item in progress.Items)
                if (item.State == DownloadState.Downloading && item.BytesPerSecond > 0)
                    speed += item.BytesPerSecond;

            var statusText = progress.Total is > 0
                ? $"{progress.Completed} / {progress.Total.Value} videos"
                : progress.Completed > 0
                    ? $"{progress.Completed} videos downloaded…"
                    : "Fetching playlist…";

            return current with
            {
                Status = DownloadJobStatus.Downloading,
                ProgressFraction = fraction,
                DownloadedBytes = progress.BytesDownloaded > 0 ? progress.BytesDownloaded : current.DownloadedBytes,
                TotalBytes = progress.TotalBytes,
                SpeedBytesPerSecond = speed > 0 ? speed : null,
                Eta = null,
                StatusText = statusText
            };
        });
    }

    private static string SanitizeFolderName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "Playlist" : cleaned;
    }

    private void ApplyBundleProgress(Guid jobId, BundleDownloadProgress progress)
    {
        UpdateProgressThrottled(jobId, current =>
        {
            if (current.Status is DownloadJobStatus.Canceled or DownloadJobStatus.Paused or DownloadJobStatus.Completed
                or DownloadJobStatus.Failed)
                return null;

            var fraction = progress.TotalBytes is > 0
                ? Math.Clamp((double)progress.BytesDownloaded / progress.TotalBytes.Value, 0, 1)
                : current.ProgressFraction;

            return current with
            {
                Status = DownloadJobStatus.Downloading,
                ProgressFraction = fraction,
                DownloadedBytes = progress.BytesDownloaded > 0 ? progress.BytesDownloaded : current.DownloadedBytes,
                TotalBytes = progress.TotalBytes ?? current.TotalBytes,
                SpeedBytesPerSecond = progress.BytesPerSecond > 0 ? progress.BytesPerSecond : null,
                Eta = progress.Eta,
                StatusText = progress.StatusText
            };
        });
    }

    private async Task<List<string>?> DownloadStyledCustomFolderSubtitlesBestEffortAsync(
        CoreDownloadJob job,
        string mediaPath,
        SilverScreen.Core.Downloads.DownloadOptions options,
        CancellationToken cancellationToken)
    {
        if (_subtitleDownloadService is null || _clientProvider is null)
            return null;

        try
        {
            var manifest = await _clientProvider.GetClient().Videos
                .GetStreamManifestAsync(YoutubeAPI.Models.ValueTypes.VideoId.Parse(job.Video.Id), false, cancellationToken)
                .ConfigureAwait(false);
            var available = YouTubeStreamSelector.GetAvailableTracks(manifest).Subtitles;
            if (available.Count == 0)
                return null;

            var selected = new List<ResolvedSubtitleTrack>();
            if (options.SelectedSubtitleKeys is { Length: > 0 } keys)
            {
                foreach (var key in keys)
                {
                    var match = available.FirstOrDefault(s =>
                        string.Equals(LibrarySubtitleTrack.BuildCanonicalKey(s.LanguageCode, s.IsAutoGenerated),
                            key, StringComparison.OrdinalIgnoreCase));
                    if (match is not null)
                        selected.Add(match);
                }
            }
            else
            {
                foreach (var lang in YoutubeApiDownloadOptionsMapper.ParseSubtitleLanguages(options.SubtitleLanguage))
                {
                    var match = available.FirstOrDefault(s =>
                                    !s.IsAutoGenerated &&
                                    string.Equals(s.LanguageCode, lang, StringComparison.OrdinalIgnoreCase))
                                ?? available.FirstOrDefault(s =>
                                    string.Equals(s.LanguageCode, lang, StringComparison.OrdinalIgnoreCase));
                    if (match is not null)
                        selected.Add(match);
                }
            }

            if (selected.Count == 0)
                return null;

            var dir = Path.GetDirectoryName(mediaPath) ?? job.TargetDirectory;
            var baseName = Path.GetFileNameWithoutExtension(mediaPath);
            var downloaded = new List<string>(selected.Count);
            foreach (var sub in selected)
            {
                var suffix = sub.IsAutoGenerated ? $".{sub.LanguageCode}.auto" : $".{sub.LanguageCode}";
                var result = await _subtitleDownloadService.DownloadAsync(
                    sub.Url, sub.LanguageCode, sub.IsAutoGenerated, true, dir, $"{baseName}{suffix}",
                    manifest.UserAgent, cancellationToken).ConfigureAwait(false);
                if (result is not null)
                    downloaded.Add(result.FilePath);
            }

            return downloaded.Count > 0 ? downloaded : null;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Styled subtitle download failed for custom folder export of {VideoId}", job.Video.Id);
            return null;
        }
    }

    private async Task FinalizeLibraryEntryAsync(
        CoreDownloadJob job,
        string resolvedPath,
        int? actualHeight,
        string? actualExt,
        LibraryEntry? previousEntry,
        IReadOnlyList<SponsorBlockSegment> sponsorSegments)
    {
        var libraryDir = _libraryService.LibraryDirectory;
        var relativeFilePath = Path.GetRelativePath(libraryDir, resolvedPath);

        if (previousEntry is not null)
        {
            var previousAbsPath = previousEntry.ResolveFilePath(libraryDir);
            if (!string.Equals(previousAbsPath, resolvedPath, StringComparison.Ordinal))
                AtomicJsonFile.TryDelete(previousAbsPath);
        }

        var relativeThumbPath = await CacheLibraryThumbnailAsync(job.Video, libraryDir).ConfigureAwait(false);
        var fileSize = new FileInfo(resolvedPath).Length;
        var qualityLabel = QualityMismatchHelper.FormatQualityLabel(job.Options.MediaMode, job.Options.Quality, actualHeight);
        var now = DateTimeOffset.UtcNow;

        if (job.Options.MediaMode == DownloadMediaMode.AudioOnly)
        {
            await _libraryService.AddAudioTrackAsync(
                job.Video,
                new LibraryAudioTrack("default", "und", "Default", true, false, relativeFilePath, fileSize, now),
                relativeThumbPath).ConfigureAwait(false);
        }
        else
        {
            await _libraryService.AddVideoTrackAsync(
                job.Video,
                new LibraryVideoTrack(qualityLabel, actualHeight ?? 0, actualExt ?? "mkv", relativeFilePath, fileSize, now),
                relativeThumbPath).ConfigureAwait(false);
        }

        if (sponsorSegments.Count > 0)
        {
            await _libraryService.SaveMetadataAsync(
                job.Video.Id,
                new LibraryBundleMetadata(null, [.. sponsorSegments], now)).ConfigureAwait(false);
        }
    }

    private async Task<string?> CacheLibraryThumbnailAsync(VideoSummary video, string libraryDir)
    {
        if (_thumbnailService is null || string.IsNullOrWhiteSpace(video.ThumbnailUrl))
            return null;

        try
        {
            var result = await _thumbnailService.GetThumbnailAsync(video).ConfigureAwait(false);
            if (result is null || !File.Exists(result.LocalPath))
                return null;

            var thumbsDir = Path.Combine(libraryDir, JsonLibraryService.ThumbnailsDirectoryName);
            Directory.CreateDirectory(thumbsDir);
            var ext = Path.GetExtension(result.LocalPath);
            if (string.IsNullOrWhiteSpace(ext)) ext = ".jpg";
            var destPath = Path.Combine(thumbsDir, $"{video.Id}{ext}");
            File.Copy(result.LocalPath, destPath, true);
            return Path.GetRelativePath(libraryDir, destPath);
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Failed to cache offline Library thumbnail for {VideoId}", video.Id);
            return null;
        }
    }

    private async Task<IReadOnlyList<SponsorBlockSegment>> FetchSponsorBlockSegmentsBestEffortAsync(
        string videoId,
        IReadOnlyList<string> categories,
        CancellationToken cancellationToken)
    {
        if (_sponsorBlockService is null)
            return [];

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            return await _sponsorBlockService
                .GetSegmentsAsync(videoId, categories, timeoutCts.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Skipping SponsorBlock segment prefetch for {VideoId}", videoId);
            return [];
        }
    }

    private void ApplyProgress(Guid jobId, ApiDownloadProgress progress)
    {
        UpdateProgressThrottled(jobId, job =>
        {
            var (nextStatus, statusText) = progress.State switch
            {
                DownloadState.Resolving => (DownloadJobStatus.Downloading, "Resolving…"),
                DownloadState.Downloading => (DownloadJobStatus.Downloading, "Downloading…"),
                DownloadState.Muxing or DownloadState.PostProcessing => (DownloadJobStatus.PostProcessing, "Processing…"),
                _ => (job.Status, job.StatusText ?? "Downloading…")
            };

            var fraction = progress is { TotalBytes: > 0, BytesDownloaded: >= 0 }
                ? Math.Clamp((double)progress.BytesDownloaded / progress.TotalBytes.Value, 0, 1)
                : job.ProgressFraction;
            var speed = nextStatus == DownloadJobStatus.Downloading && progress.BytesPerSecond > 0
                ? progress.BytesPerSecond
                : (double?)null;

            return job with
            {
                Status = nextStatus,
                ProgressFraction = fraction,
                DownloadedBytes = progress.BytesDownloaded > 0 ? progress.BytesDownloaded : job.DownloadedBytes,
                TotalBytes = progress.TotalBytes ?? job.TotalBytes,
                SpeedBytesPerSecond = speed,
                Eta = nextStatus == DownloadJobStatus.Downloading ? progress.Eta : null,
                StatusText = statusText
            };
        });
    }

    private void UpdateProgressThrottled(Guid jobId, Func<CoreDownloadJob, CoreDownloadJob?> update)
    {
        var shouldNotify = false;
        lock (_lock)
        {
            if (_disposed) return;
            var index = FindJobIndexLocked(jobId);
            if (index < 0) return;

            var previous = _jobs[index];
            var next = update(previous);
            if (next is null) return;
            _jobs[index] = next;

            var now = Stopwatch.GetTimestamp();
            if (next.Status != previous.Status ||
                Stopwatch.GetElapsedTime(_lastProgressNotifyTick, now) >= ProgressNotifyInterval)
            {
                _lastProgressNotifyTick = now;
                shouldNotify = true;
            }

            if (Stopwatch.GetElapsedTime(_lastPersistTick, now) >= QueuePersistInterval)
            {
                _lastPersistTick = now;
                PersistQueueLocked(false);
            }
        }

        if (shouldNotify)
            JobsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void FailJob(Guid jobId, string errorMessage)
    {
        if (TryMutateJob(jobId,
                job => WithIdleStatus(job, DownloadJobStatus.Failed, "Failed") with { ErrorMessage = errorMessage },
                out var failed) && failed is not null)
            JobFailed?.Invoke(this, new DownloadJobEventArgs(failed));
    }

    private bool TryMutateJob(
        Guid jobId,
        Func<CoreDownloadJob, CoreDownloadJob?> transform,
        out CoreDownloadJob? updated)
    {
        updated = null;
        lock (_lock)
        {
            if (_disposed) return false;
            var index = FindJobIndexLocked(jobId);
            if (index < 0) return false;

            updated = transform(_jobs[index]);
            if (updated is null) return false;

            _jobs[index] = updated;
            PersistQueueLocked(true);
        }

        JobsChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private static CoreDownloadJob WithIdleStatus(CoreDownloadJob job, DownloadJobStatus status, string statusText)
    {
        return job with { Status = status, SpeedBytesPerSecond = null, Eta = null, StatusText = statusText };
    }

    private int FindJobIndexLocked(Guid jobId)
    {
        return _jobs.FindIndex(j => j.Id == jobId);
    }

    private void LoadQueueFromDisk()
    {
        try
        {
            var persisted = AtomicJsonFile.Read(_queueFilePath, LibraryJsonContext.Default.PersistedDownloadQueue);
            if (persisted?.Jobs is null)
                return;

            lock (_lock)
            {
                foreach (var job in persisted.Jobs)
                {
                    if (job.Status == DownloadJobStatus.Completed)
                        continue;

                    _jobs.Add(job.IsActive
                        ? WithIdleStatus(job, DownloadJobStatus.Paused, "Paused")
                        : job);
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to restore download queue from {QueueFilePath}", _queueFilePath);
        }
    }

    private void PersistQueueLocked(bool force)
    {
        if (!force && _disposed)
            return;

        try
        {
            var persistable = _jobs.Where(static j => j.Status is not DownloadJobStatus.Completed).ToArray();
            AtomicJsonFile.Write(
                _queueFilePath,
                new PersistedDownloadQueue(CurrentQueueSchemaVersion, persistable),
                LibraryJsonContext.Default.PersistedDownloadQueue);
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Failed to persist download queue to {QueueFilePath}", _queueFilePath);
        }
    }

    private static IEnumerable<string> EnumerateJobFiles(string directory, string videoId)
    {
        if (!Directory.Exists(directory))
            return [];

        var idToken = $"[{videoId}]";
        return Directory.EnumerateFiles(directory)
            .Where(file => Path.GetFileName(file).Contains(idToken, StringComparison.Ordinal));
    }

    private static bool IsPartFile(string fileName) =>
        fileName.Contains(".part", StringComparison.OrdinalIgnoreCase);

    private static string? ResolveOutputFilePath(string? finalFilePath, string targetDirectory, string videoId)
    {
        if (!string.IsNullOrWhiteSpace(finalFilePath) && File.Exists(finalFilePath))
            return Path.GetFullPath(finalFilePath);

        try
        {
            foreach (var file in EnumerateJobFiles(targetDirectory, videoId))
            {
                var name = Path.GetFileName(file);
                if (IsPartFile(name)) continue;

                var ext = Path.GetExtension(name);
                if (ext.Equals(".srt", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".vtt", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".ass", StringComparison.OrdinalIgnoreCase))
                    continue;

                return Path.GetFullPath(file);
            }
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Failed to scan {TargetDirectory} for {VideoId}", targetDirectory, videoId);
        }

        return null;
    }

    private static bool HasPartFiles(string directory, string videoId)
    {
        try
        {
            return EnumerateJobFiles(directory, videoId).Any(static file => IsPartFile(Path.GetFileName(file)));
        }
        catch
        {
            return false;
        }
    }

    private static void CleanupPartFiles(string directory, string videoId)
    {
        try
        {
            foreach (var file in EnumerateJobFiles(directory, videoId))
                if (IsPartFile(Path.GetFileName(file)))
                    AtomicJsonFile.TryDelete(file);
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Failed to clean up .part files in {Directory}", directory);
        }
    }
}