using Serilog;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Common;

namespace SilverScreen.Infrastructure.Downloads;

/// <summary>
///     Manages the offline Library index stored as a hidden minified JSON file
///     (<c>.silverscreen-library.json</c>) inside the configured Library folder,
///     alongside cached thumbnails in <c>.silverscreen-thumbs/</c>.
/// </summary>
public sealed class JsonLibraryService : ILibraryService, IDisposable
{
    public const string IndexFileName = ".silverscreen-library.json";
    public const string ThumbnailsDirectoryName = ".silverscreen-thumbs";
    private const int CurrentSchemaVersion = 1;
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
        {
            AtomicJsonFile.TryDelete(removed.ResolveFilePath(libraryDir));
            AtomicJsonFile.TryDelete(removed.ResolveThumbnailPath(libraryDir));
        }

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
            if (index?.Entries is null)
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

    private static string ResolveDirectory(string? configuredDirectory)
    {
        return Path.GetFullPath(string.IsNullOrWhiteSpace(configuredDirectory)
            ? AppPreferences.GetDefaultLibraryDirectory()
            : configuredDirectory.Trim());
    }
}