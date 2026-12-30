using Serilog;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Common;

namespace SilverScreen.Infrastructure.Downloads;

/// <summary>
///     Manages the offline Library bundle index stored as a hidden minified JSON file
///     (<c>.silverscreen-library.json</c>) inside the configured Library folder,
///     with each video owning a per-video bundle folder (<c>&lt;videoId&gt;/</c>).
/// </summary>
public sealed class JsonLibraryService : ILibraryService, IDisposable
{
    public const string IndexFileName = ".silverscreen-library.json";
    public const string ThumbnailsDirectoryName = ".silverscreen-thumbs";
    private const int CurrentSchemaVersion = 2;
    private static readonly ILogger Logger = Log.ForContext<JsonLibraryService>();

    private readonly Dictionary<string, LibraryEntry> _entries = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private readonly IPreferencesService _preferencesService;
    private bool _disposed;
    private string _libraryDirectory;

    public JsonLibraryService(IPreferencesService preferencesService)
    {
        _preferencesService = preferencesService ?? throw new ArgumentNullException(nameof(preferencesService));
        _libraryDirectory = ResolveDirectory(_preferencesService.GetPreferences().LibraryDirectory);
        LoadFromDiskLocked();
        _preferencesService.PreferencesChanged += OnPreferencesChanged;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _preferencesService.PreferencesChanged -= OnPreferencesChanged;
    }

    public string LibraryDirectory
    {
        get
        {
            lock (_lock)
            {
                return _libraryDirectory;
            }
        }
    }

    public IReadOnlyList<LibraryEntry> Entries
    {
        get
        {
            lock (_lock)
            {
                return [.. _entries.Values.OrderByDescending(static e => e.DownloadedAt)];
            }
        }
    }

    public event EventHandler? LibraryChanged;

    public string GetBundleDirectory(string videoId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(videoId);
        return Path.Combine(LibraryDirectory, SanitizeVideoId(videoId));
    }

    public LibraryEntry? TryGetEntry(string videoId)
    {
        return TryGetEntryWithDirectory(videoId, out var entry, out _) ? entry : null;
    }

    public LibraryEntry? TryGetPlayableEntry(string videoId)
    {
        return TryGetEntryWithDirectory(videoId, out var entry, out var libraryDir) && entry.IsFileAvailable(libraryDir)
            ? entry
            : null;
    }

    public bool ContainsPlayable(string videoId)
    {
        return TryGetPlayableEntry(videoId) is not null;
    }

    public string? TryGetThumbnailPath(string videoId)
    {
        if (!TryGetEntryWithDirectory(videoId, out var entry, out var libraryDir))
            return null;

        var path = entry.ResolveThumbnailPath(libraryDir);
        return !string.IsNullOrWhiteSpace(path) && File.Exists(path) ? path : null;
    }

    public Task<LibraryBundleMetadata?> LoadMetadataAsync(string videoId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryGetEntryWithDirectory(videoId, out var entry, out var libraryDir))
            return Task.FromResult<LibraryBundleMetadata?>(null);

        var path = entry.ResolveMetadataPath(libraryDir);
        try
        {
            var metadata = AtomicJsonFile.Read(path, LibraryJsonContext.Default.LibraryBundleMetadata);
            return Task.FromResult(metadata);
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Failed to read bundle metadata from {Path}", path);
            return Task.FromResult<LibraryBundleMetadata?>(null);
        }
    }

    public Task SaveMetadataAsync(
        string videoId,
        LibraryBundleMetadata metadata,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(videoId);
        ArgumentNullException.ThrowIfNull(metadata);
        cancellationToken.ThrowIfCancellationRequested();

        var bundleDir = GetBundleDirectory(videoId);
        Directory.CreateDirectory(bundleDir);
        var path = Path.Combine(bundleDir, LibraryEntry.MetadataFileName);
        AtomicJsonFile.Write(path, metadata, LibraryJsonContext.Default.LibraryBundleMetadata);
        return Task.CompletedTask;
    }

    public Task UpsertAsync(LibraryEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _entries[entry.Video.Id] = entry;
            WriteToDiskLocked();
        }

        LibraryChanged?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public Task AddVideoTrackAsync(
        VideoSummary video,
        LibraryVideoTrack track,
        string? relativeThumbnailPath = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(video);
        ArgumentNullException.ThrowIfNull(track);
        cancellationToken.ThrowIfCancellationRequested();

        string? fileToDelete = null;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var existing = GetOrCreateEntryLocked(video, relativeThumbnailPath);
            var tracks = existing.VideoTracks.ToList();
            var idx = tracks.FindIndex(t =>
                string.Equals(t.QualityLabel, track.QualityLabel, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                var prevPath = tracks[idx].ResolveFilePath(_libraryDirectory);
                var nextPath = track.ResolveFilePath(_libraryDirectory);
                if (!string.Equals(prevPath, nextPath, StringComparison.Ordinal))
                    fileToDelete = prevPath;
                tracks[idx] = track;
            }
            else
            {
                tracks.Add(track);
            }

            _entries[video.Id] = existing with
            {
                Video = video with { LocalFilePath = null },
                RelativeThumbnailPath = relativeThumbnailPath ?? existing.RelativeThumbnailPath,
                DownloadedAt = DateTimeOffset.UtcNow,
                VideoTracks = [.. tracks.OrderByDescending(static t => t.Height)]
            };
            WriteToDiskLocked();
        }

        if (fileToDelete is not null)
            AtomicJsonFile.TryDelete(fileToDelete);

        LibraryChanged?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public Task AddAudioTrackAsync(
        VideoSummary video,
        LibraryAudioTrack track,
        string? relativeThumbnailPath = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(video);
        ArgumentNullException.ThrowIfNull(track);
        cancellationToken.ThrowIfCancellationRequested();

        string? fileToDelete = null;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var existing = GetOrCreateEntryLocked(video, relativeThumbnailPath);
            var tracks = existing.AudioTracks.ToList();
            var idx = tracks.FindIndex(t =>
                string.Equals(t.CanonicalKey, track.CanonicalKey, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                var prevPath = tracks[idx].ResolveFilePath(_libraryDirectory);
                var nextPath = track.ResolveFilePath(_libraryDirectory);
                if (!string.Equals(prevPath, nextPath, StringComparison.Ordinal))
                    fileToDelete = prevPath;
                tracks[idx] = track;
            }
            else
            {
                tracks.Add(track);
            }

            _entries[video.Id] = existing with
            {
                Video = video with { LocalFilePath = null },
                RelativeThumbnailPath = relativeThumbnailPath ?? existing.RelativeThumbnailPath,
                DownloadedAt = DateTimeOffset.UtcNow,
                AudioTracks = [.. tracks]
            };
            WriteToDiskLocked();
        }

        if (fileToDelete is not null)
            AtomicJsonFile.TryDelete(fileToDelete);

        LibraryChanged?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public Task AddSubtitleTrackAsync(
        VideoSummary video,
        LibrarySubtitleTrack track,
        string? relativeThumbnailPath = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(video);
        ArgumentNullException.ThrowIfNull(track);
        cancellationToken.ThrowIfCancellationRequested();

        string? fileToDelete = null;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var existing = GetOrCreateEntryLocked(video, relativeThumbnailPath);
            var tracks = existing.SubtitleTracks.ToList();
            var idx = tracks.FindIndex(t =>
                string.Equals(t.CanonicalKey, track.CanonicalKey, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                var prevPath = tracks[idx].ResolveFilePath(_libraryDirectory);
                var nextPath = track.ResolveFilePath(_libraryDirectory);
                if (!string.Equals(prevPath, nextPath, StringComparison.Ordinal))
                    fileToDelete = prevPath;
                tracks[idx] = track;
            }
            else
            {
                tracks.Add(track);
            }

            _entries[video.Id] = existing with
            {
                Video = video with { LocalFilePath = null },
                RelativeThumbnailPath = relativeThumbnailPath ?? existing.RelativeThumbnailPath,
                SubtitleTracks = [.. tracks]
            };
            WriteToDiskLocked();
        }

        if (fileToDelete is not null)
            AtomicJsonFile.TryDelete(fileToDelete);

        LibraryChanged?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public Task RemoveVideoTrackAsync(
        string videoId,
        string qualityLabel,
        bool deleteFileFromDisk = true,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return MutateTracksForRemovalAsync(
            videoId,
            entry =>
            {
                var removed = entry.VideoTracks.Where(t =>
                    string.Equals(t.QualityLabel, qualityLabel, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (removed.Length == 0) return (null, []);
                var remaining = entry.VideoTracks.Where(t =>
                    !string.Equals(t.QualityLabel, qualityLabel, StringComparison.OrdinalIgnoreCase)).ToArray();
                return (entry with { VideoTracks = remaining },
                    removed.Select(t => t.ResolveFilePath(_libraryDirectory)).ToArray());
            },
            deleteFileFromDisk);
    }

    public Task RemoveAudioTrackAsync(
        string videoId,
        string trackId,
        bool deleteFileFromDisk = true,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return MutateTracksForRemovalAsync(
            videoId,
            entry =>
            {
                var removed = entry.AudioTracks.Where(t =>
                    string.Equals(t.TrackId, trackId, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(t.CanonicalKey, trackId, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (removed.Length == 0) return (null, []);
                var remaining = entry.AudioTracks.Where(t => !removed.Contains(t)).ToArray();
                return (entry with { AudioTracks = remaining },
                    removed.Select(t => t.ResolveFilePath(_libraryDirectory)).ToArray());
            },
            deleteFileFromDisk);
    }

    public Task RemoveSubtitleTrackAsync(
        string videoId,
        string languageCode,
        bool isAutoGenerated,
        bool deleteFileFromDisk = true,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = LibrarySubtitleTrack.BuildCanonicalKey(languageCode, isAutoGenerated);
        return MutateTracksForRemovalAsync(
            videoId,
            entry =>
            {
                var removed = entry.SubtitleTracks.Where(t =>
                    string.Equals(t.CanonicalKey, key, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (removed.Length == 0) return (null, []);
                var remaining = entry.SubtitleTracks.Where(t => !removed.Contains(t)).ToArray();
                return (entry with { SubtitleTracks = remaining },
                    removed.Select(t => t.ResolveFilePath(_libraryDirectory)).ToArray());
            },
            deleteFileFromDisk);
    }

    public Task SaveLocalProgressAsync(
        string videoId,
        LocalPlaybackProgress progress,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoId))
            return Task.CompletedTask;

        cancellationToken.ThrowIfCancellationRequested();
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_entries.TryGetValue(videoId, out var existing))
                return Task.CompletedTask;

            _entries[videoId] = existing with { LocalProgress = progress };
            WriteToDiskLocked();
        }

        return Task.CompletedTask;
    }

    public Task RemoveAsync(string videoId, bool deleteFileFromDisk = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoId))
            return Task.CompletedTask;

        cancellationToken.ThrowIfCancellationRequested();

        LibraryEntry? removed;
        string libraryDir;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_entries.Remove(videoId, out removed))
                return Task.CompletedTask;

            libraryDir = _libraryDirectory;
            WriteToDiskLocked();
        }

        if (deleteFileFromDisk)
            DeleteBundleDirectoryBestEffort(removed.ResolveBundleDirectory(libraryDir));

        LibraryChanged?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public Task ReloadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _libraryDirectory = ResolveDirectory(_preferencesService.GetPreferences().LibraryDirectory);
            LoadFromDiskLocked();
        }

        LibraryChanged?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    private Task MutateTracksForRemovalAsync(
        string videoId,
        Func<LibraryEntry, (LibraryEntry? Updated, string[] RemovedFiles)> mutator,
        bool deleteFileFromDisk)
    {
        if (string.IsNullOrWhiteSpace(videoId))
            return Task.CompletedTask;

        string[] filesToDelete = [];
        string? bundleDirToDelete = null;
        var changed = false;

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_entries.TryGetValue(videoId, out var existing))
                return Task.CompletedTask;

            var (updated, removedFiles) = mutator(existing);
            if (updated is null)
                return Task.CompletedTask;

            filesToDelete = removedFiles;
            if (updated.VideoTracks.Length == 0 && updated.AudioTracks.Length == 0)
            {
                _entries.Remove(videoId);
                bundleDirToDelete = existing.ResolveBundleDirectory(_libraryDirectory);
            }
            else
            {
                _entries[videoId] = updated;
            }

            WriteToDiskLocked();
            changed = true;
        }

        if (deleteFileFromDisk)
        {
            if (bundleDirToDelete is not null)
                DeleteBundleDirectoryBestEffort(bundleDirToDelete);
            else
                foreach (var file in filesToDelete)
                    AtomicJsonFile.TryDelete(file);
        }

        if (changed)
            LibraryChanged?.Invoke(this, EventArgs.Empty);

        return Task.CompletedTask;
    }

    private LibraryEntry GetOrCreateEntryLocked(VideoSummary video, string? relativeThumbnailPath)
    {
        if (_entries.TryGetValue(video.Id, out var existing))
            return existing;

        var relativeBundleDir = SanitizeVideoId(video.Id);
        return new LibraryEntry(
            video with { LocalFilePath = null },
            relativeBundleDir,
            relativeThumbnailPath,
            DateTimeOffset.UtcNow,
            [],
            [],
            []);
    }

    private bool TryGetEntryWithDirectory(string videoId, out LibraryEntry entry, out string libraryDir)
    {
        entry = null!;
        libraryDir = string.Empty;
        if (string.IsNullOrWhiteSpace(videoId))
            return false;

        lock (_lock)
        {
            if (!_entries.TryGetValue(videoId, out entry!))
                return false;
            libraryDir = _libraryDirectory;
            return true;
        }
    }

    private void OnPreferencesChanged(object? sender, AppPreferences preferences)
    {
        var nextDir = ResolveDirectory(preferences.LibraryDirectory);
        lock (_lock)
        {
            if (_disposed || string.Equals(_libraryDirectory, nextDir, StringComparison.Ordinal))
                return;

            _libraryDirectory = nextDir;
            LoadFromDiskLocked();
        }

        LibraryChanged?.Invoke(this, EventArgs.Empty);
    }

    private void LoadFromDiskLocked()
    {
        _entries.Clear();
        var indexPath = Path.Combine(_libraryDirectory, IndexFileName);
        try
        {
            var index = AtomicJsonFile.Read(indexPath, LibraryJsonContext.Default.PersistedLibraryIndex);
            if (index is null || index.Version != CurrentSchemaVersion || index.Entries is null)
                return;

            foreach (var entry in index.Entries)
                if (!string.IsNullOrWhiteSpace(entry.Video?.Id))
                    _entries[entry.Video.Id] = entry;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to load Library index from {IndexPath}", indexPath);
        }
    }

    private void WriteToDiskLocked()
    {
        Directory.CreateDirectory(_libraryDirectory);
        var indexPath = Path.Combine(_libraryDirectory, IndexFileName);
        var payload = new PersistedLibraryIndex(
            CurrentSchemaVersion,
            [.. _entries.Values.OrderByDescending(static e => e.DownloadedAt)]);

        try
        {
            AtomicJsonFile.Write(indexPath, payload, LibraryJsonContext.Default.PersistedLibraryIndex);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to persist Library index to {IndexPath}", indexPath);
        }
    }

    private static void DeleteBundleDirectoryBestEffort(string bundleDir)
    {
        try
        {
            if (Directory.Exists(bundleDir))
                Directory.Delete(bundleDir, true);
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Failed to delete bundle directory {BundleDir}", bundleDir);
        }
    }

    private static string SanitizeVideoId(string videoId)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(videoId.Trim().Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray());
    }

    private static string ResolveDirectory(string? configuredDirectory)
    {
        return Path.GetFullPath(string.IsNullOrWhiteSpace(configuredDirectory)
            ? AppPreferences.GetDefaultLibraryDirectory()
            : configuredDirectory.Trim());
    }
}