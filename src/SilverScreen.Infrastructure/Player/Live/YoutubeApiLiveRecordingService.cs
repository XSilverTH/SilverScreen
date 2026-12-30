using System.Collections.Concurrent;
using Serilog;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player.Live;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.YouTube;
using YoutubeAPI.Downloads;
using YoutubeAPI.Models.Live;
using YoutubeAPI.Models.ValueTypes;
using ApiDownloadOptions = YoutubeAPI.Downloads.DownloadOptions;
using ApiDownloadJob = YoutubeAPI.Downloads.DownloadJob;

namespace SilverScreen.Infrastructure.Player.Live;

public sealed class YoutubeApiLiveRecordingService(
    IYouTubeClientProvider clientProvider,
    IPreferencesService preferencesService,
    ILibraryService? libraryService = null) : ILiveRecordingService, IDisposable
{
    private static readonly ILogger Logger = Log.ForContext<YoutubeApiLiveRecordingService>();
    private readonly ConcurrentDictionary<string, ActiveRecording> _active = new(StringComparer.Ordinal);
    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var rec in _active.Values)
            try
            {
                _ = rec.Job.StopRecordingAsync();
            }
            catch
            {
            }

        _active.Clear();
    }

    public event EventHandler<LiveRecordingProgress>? RecordingChanged;

    public LiveRecordingProgress? GetActiveRecording(string videoId)
    {
        return _active.TryGetValue(videoId, out var rec) ? rec.Current : null;
    }

    public IReadOnlyList<LiveRecordingProgress> GetActiveRecordings()
    {
        return _active.Values.Select(static r => r.Current).ToArray();
    }

    public Task<bool> StartRecordingAsync(
        VideoSummary video,
        LiveRecordingOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(video);
        ArgumentNullException.ThrowIfNull(options);

        if (_disposed || string.IsNullOrWhiteSpace(video.Id))
            return Task.FromResult(false);

        if (_active.ContainsKey(video.Id))
            return Task.FromResult(false);

        var prefs = preferencesService.GetPreferences();
        var libraryDir = string.IsNullOrWhiteSpace(prefs.LibraryDirectory)
            ? AppPreferences.GetDefaultLibraryDirectory()
            : prefs.LibraryDirectory;
        var outputDir = Path.Combine(libraryDir, "LiveRecordings");
        Directory.CreateDirectory(outputDir);

        var template = Path.Combine(outputDir, "%(title)s [%(id)s].%(ext)s");
        var maxHeight = options.AudioOnly ? null : VideoQualities.ParseTargetHeight(options.Quality);

        var apiOptions = new ApiDownloadOptions
        {
            Mode = options.AudioOnly ? DownloadMode.AudioOnly : DownloadMode.Combined,
            MaxHeight = maxHeight,
            OutputTemplate = template,
            ConflictPolicy = DownloadConflictPolicy.Rename,
            WriteThumbnail = true,
            WriteMetadata = true,
            Live = new LiveDownloadOptions
            {
                FromStart = options.FromStart,
                WriteLiveChat = options.ArchiveChat,
                LiveChatMode = LiveChatMode.LiveChat
            }
        };

        var client = clientProvider.GetClient();
        var job = client.Downloads.CreateJob(VideoId.Parse(video.Id), apiOptions);
        var initial = new LiveRecordingProgress(video.Id, TimeSpan.Zero, 0, 0, true);
        var recording = new ActiveRecording(video, job, initial);

        if (!_active.TryAdd(video.Id, recording))
            return Task.FromResult(false);

        job.ProgressChanged += progress =>
        {
            var updated = recording.Current with
            {
                RecordedDuration = progress.RecordedDuration ?? recording.Current.RecordedDuration,
                BytesWritten = progress.BytesDownloaded,
                IsActive = progress.State is DownloadState.Pending
                    or DownloadState.Resolving
                    or DownloadState.WaitingForLive
                    or DownloadState.Downloading
                    or DownloadState.Muxing
                    or DownloadState.PostProcessing
            };
            recording.Current = updated;
            RecordingChanged?.Invoke(this, updated);
        };

        RecordingChanged?.Invoke(this, initial);
        _ = RunRecordingAsync(recording, cancellationToken);
        return Task.FromResult(true);
    }

    public async Task StopRecordingAsync(string videoId)
    {
        if (string.IsNullOrWhiteSpace(videoId) || !_active.TryGetValue(videoId, out var recording))
            return;

        try
        {
            await recording.Job.StopRecordingAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to stop live recording for {VideoId}", videoId);
        }
    }

    private async Task RunRecordingAsync(ActiveRecording recording, CancellationToken cancellationToken)
    {
        try
        {
            await recording.Job.StartAsync(cancellationToken).ConfigureAwait(false);
            var result = await recording.Job.Completion.ConfigureAwait(false);

            var chatSidecar = result.Sidecars.FirstOrDefault(static s =>
                s.EndsWith(".ndjson", StringComparison.OrdinalIgnoreCase));
            var completed = recording.Current with
            {
                IsActive = false,
                OutputPath = result.Path,
                ChatArchivePath = chatSidecar
            };
            recording.Current = completed;
            _active.TryRemove(recording.Video.Id, out _);
            RecordingChanged?.Invoke(this, completed);

            await TryRegisterInLibraryAsync(recording.Video, result).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Live recording failed for {VideoId}", recording.Video.Id);
            var failed = recording.Current with
            {
                IsActive = false,
                ErrorMessage = ex.Message
            };
            recording.Current = failed;
            _active.TryRemove(recording.Video.Id, out _);
            RecordingChanged?.Invoke(this, failed);
        }
    }

    private async Task TryRegisterInLibraryAsync(VideoSummary video, DownloadResult result)
    {
        if (libraryService is null || string.IsNullOrWhiteSpace(result.Path) || !File.Exists(result.Path))
            return;

        try
        {
            var libraryDir = libraryService.LibraryDirectory;
            var relPath = Path.GetRelativePath(libraryDir, result.Path);
            var fileSize = new FileInfo(result.Path).Length;
            var track = new LibraryVideoTrack(
                "Live",
                0,
                "live",
                relPath,
                fileSize,
                DateTimeOffset.UtcNow);
            await libraryService.AddVideoTrackAsync(video, track).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to register recorded livestream {VideoId} in library", video.Id);
        }
    }

    private sealed class ActiveRecording(VideoSummary video, ApiDownloadJob job, LiveRecordingProgress current)
    {
        public VideoSummary Video { get; } = video;
        public ApiDownloadJob Job { get; } = job;
        public LiveRecordingProgress Current { get; set; } = current;
    }
}