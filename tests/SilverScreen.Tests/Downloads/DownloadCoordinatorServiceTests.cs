using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Downloads;
using SilverScreen.Infrastructure.Preferences;
using YoutubeAPI.Downloads;
using YoutubeAPI.Models.ValueTypes;
using ApiDownloadProgress = YoutubeAPI.Downloads.DownloadProgress;
using ApiDownloadResult = YoutubeAPI.Downloads.DownloadResult;
using CoreDownloadOptions = SilverScreen.Core.Downloads.DownloadOptions;

namespace SilverScreen.Tests.Downloads;

public sealed class DownloadCoordinatorServiceTests : IDisposable
{
    private readonly string _externalDir;
    private readonly string _libraryDir;
    private readonly string _prefsPath;
    private readonly string _queuePath;
    private readonly string _tempRoot;

    public DownloadCoordinatorServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"silverscreen-dl-test-{Guid.NewGuid():N}");
        _prefsPath = Path.Combine(_tempRoot, "preferences.json");
        _libraryDir = Path.Combine(_tempRoot, "Library");
        _externalDir = Path.Combine(_tempRoot, "External");
        _queuePath = Path.Combine(_tempRoot, "downloads.json");
        Directory.CreateDirectory(_libraryDir);
        Directory.CreateDirectory(_externalDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, true);
        }
        catch
        {
        }
    }

    [Fact]
    public async Task EnqueueAsync_LibraryAndExternalDestinations_IndexesOnlyLibraryAndDeletesSupersededFile()
    {
        var prefs = new FilePreferencesService(_prefsPath);
        prefs.SavePreferences(new AppPreferences
        {
            LibraryDirectory = _libraryDir,
            MaxConcurrentDownloads = 2
        });

        using var library = new JsonLibraryService(prefs);
        using var coordinator = new DownloadCoordinatorService(
            prefs,
            library,
            _queuePath,
            (job, _, onProgress, _) =>
            {
                var ext = job.Options.Container == DownloadContainerFormat.Mkv ? "mkv" : "mp4";
                var outPath = Path.Combine(job.TargetDirectory, $"Test [{job.Video.Id}].{ext}");
                var videoId = VideoId.Parse(job.Video.Id);
                onProgress(new ApiDownloadProgress(videoId, DownloadState.Downloading, 50, 100, 1000,
                    TimeSpan.FromSeconds(1)));
                File.WriteAllText(outPath, "media-content");
                onProgress(new ApiDownloadProgress(videoId, DownloadState.PostProcessing, 100, 100));
                return Task.FromResult(new ApiDownloadResult(videoId, outPath, false, []));
            });

        var libVideo = new VideoSummary("dQw4w9WgXcQ", "Test", "Chan", TimeSpan.FromMinutes(1), "", false);
        var extVideo = new VideoSummary("M7lc1UVf-VE", "Ext", "Chan", TimeSpan.FromMinutes(2), "", false);

        var completedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completedCount = 0;
        coordinator.JobCompleted += (_, _) =>
        {
            if (Interlocked.Increment(ref completedCount) == 2)
                completedTcs.TrySetResult();
        };

        await coordinator.EnqueueAsync(new DownloadEnqueueRequest([libVideo], new CoreDownloadOptions
        {
            DestinationKind = DownloadDestinationKind.Library,
            Container = DownloadContainerFormat.Mp4
        }));

        await coordinator.EnqueueAsync(new DownloadEnqueueRequest([extVideo], new CoreDownloadOptions
        {
            DestinationKind = DownloadDestinationKind.CustomFolder,
            CustomFolderPath = _externalDir,
            Container = DownloadContainerFormat.Mp4
        }));

        await completedTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(library.ContainsPlayable("dQw4w9WgXcQ"));
        Assert.False(library.ContainsPlayable("M7lc1UVf-VE"));
        Assert.True(File.Exists(Path.Combine(_externalDir, "Test [M7lc1UVf-VE].mp4")));

        // Re-downloading same Library video in MKV must replace old .mp4 file on disk.
        var replaceTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.JobCompleted += (_, args) =>
        {
            if (args.Job.Video.Id == "dQw4w9WgXcQ" && args.Job.ResolvedFilePath?.EndsWith(".mkv") == true)
                replaceTcs.TrySetResult();
        };

        await coordinator.EnqueueAsync(new DownloadEnqueueRequest([libVideo], new CoreDownloadOptions
        {
            DestinationKind = DownloadDestinationKind.Library,
            Container = DownloadContainerFormat.Mkv
        }));

        await replaceTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(File.Exists(Path.Combine(_libraryDir, "Test [dQw4w9WgXcQ].mp4")));
        Assert.True(File.Exists(Path.Combine(_libraryDir, "Test [dQw4w9WgXcQ].mkv")));
        var updatedEntry = library.TryGetPlayableEntry("dQw4w9WgXcQ");
        Assert.NotNull(updatedEntry);
        Assert.EndsWith(".mkv", updatedEntry.ResolveFilePath(_libraryDir), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PauseAndRestart_PreservesPartFilesAndRestoresPausedJob()
    {
        var startedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prefs = new FilePreferencesService(_prefsPath);
        prefs.SavePreferences(new AppPreferences
        {
            LibraryDirectory = _libraryDir,
            MaxConcurrentDownloads = 1
        });

        using var library = new JsonLibraryService(prefs);
        var coordinator = new DownloadCoordinatorService(
            prefs,
            library,
            _queuePath,
            async (job, _, onProgress, ct) =>
            {
                var partPath = Path.Combine(job.TargetDirectory, $"Test [{job.Video.Id}].mp4.0.part");
                var metaPath = Path.Combine(job.TargetDirectory, $"Test [{job.Video.Id}].mp4.part.json");
                await File.WriteAllTextAsync(partPath, "partial", ct);
                await File.WriteAllTextAsync(metaPath, "{}", ct);
                var videoId = VideoId.Parse(job.Video.Id);
                onProgress(new ApiDownloadProgress(videoId, DownloadState.Downloading, 7, 100, 100,
                    TimeSpan.FromSeconds(5)));
                startedTcs.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return new ApiDownloadResult(videoId, partPath, false, []);
            });

        var video = new VideoSummary("abc123_X-yZ", "Test", "Chan", TimeSpan.FromMinutes(1), "", false);
        await coordinator.EnqueueAsync(new DownloadEnqueueRequest([video], new CoreDownloadOptions()));

        await startedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var jobId = Assert.Single(coordinator.Jobs).Id;
        await coordinator.PauseAsync(jobId);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (coordinator.Jobs[0].Status != DownloadJobStatus.Paused && DateTime.UtcNow < deadline)
            await Task.Delay(25);

        var partFile = Path.Combine(_libraryDir, "Test [abc123_X-yZ].mp4.0.part");
        var metaFile = Path.Combine(_libraryDir, "Test [abc123_X-yZ].mp4.part.json");
        Assert.Equal(DownloadJobStatus.Paused, coordinator.Jobs[0].Status);
        Assert.True(File.Exists(partFile));
        Assert.True(File.Exists(metaFile));

        coordinator.Dispose();

        using var restoredCoordinator = new DownloadCoordinatorService(
            prefs,
            library,
            _queuePath,
            (_, _, _, _) => throw new InvalidOperationException("Should not execute while paused."));
        var restoredJob = Assert.Single(restoredCoordinator.Jobs);
        Assert.Equal(DownloadJobStatus.Paused, restoredJob.Status);

        await restoredCoordinator.CancelAsync(restoredJob.Id);
        Assert.Equal(DownloadJobStatus.Canceled, restoredCoordinator.Jobs[0].Status);
        Assert.False(File.Exists(partFile));
        Assert.False(File.Exists(metaFile));
    }

    [Fact]
    public async Task PreferredCodecUnavailable_FallsBackToAnyCodec()
    {
        var attempts = 0;
        var prefs = new FilePreferencesService(_prefsPath);
        prefs.SavePreferences(new AppPreferences { LibraryDirectory = _libraryDir });

        using var library = new JsonLibraryService(prefs);
        using var coordinator = new DownloadCoordinatorService(
            prefs,
            library,
            _queuePath,
            (job, apiOptions, _, _) =>
            {
                attempts++;
                if (apiOptions.VideoFilter is not null)
                    throw new InvalidOperationException("No video stream matches the requested filters.");

                var outPath = Path.Combine(job.TargetDirectory, $"Test [{job.Video.Id}].mp4");
                File.WriteAllText(outPath, "ok");
                return Task.FromResult(new ApiDownloadResult(VideoId.Parse(job.Video.Id), outPath, false, []));
            });

        var completedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.JobCompleted += (_, _) => completedTcs.TrySetResult();

        var video = new VideoSummary("dQw4w9WgXcQ", "Test", "Chan", TimeSpan.FromMinutes(1), "", false);
        await coordinator.EnqueueAsync(new DownloadEnqueueRequest([video], new CoreDownloadOptions
        {
            PreferredCodec = PreferredVideoCodec.Av1
        }));

        await completedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, attempts);
        Assert.True(library.ContainsPlayable("dQw4w9WgXcQ"));
    }

    [Fact]
    public async Task EnqueueAsync_NonYouTubeId_IsSkipped()
    {
        var prefs = new FilePreferencesService(_prefsPath);
        using var library = new JsonLibraryService(prefs);
        using var coordinator = new DownloadCoordinatorService(
            prefs,
            library,
            _queuePath,
            (_, _, _, _) => throw new InvalidOperationException("Should not execute."));

        var badVideo = new VideoSummary("not-a-youtube-id", "Bad", "Chan", TimeSpan.FromMinutes(1), "", false);
        var result = await coordinator.EnqueueAsync(new DownloadEnqueueRequest([badVideo], new CoreDownloadOptions()));

        Assert.Equal(0, result.EnqueuedCount);
        Assert.Equal(1, result.SkippedCount);
        Assert.Empty(coordinator.Jobs);
    }
}