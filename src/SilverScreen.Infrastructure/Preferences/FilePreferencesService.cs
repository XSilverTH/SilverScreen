using System.Text.Json;
using Serilog;
using SilverScreen.Core.Common;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Common;

namespace SilverScreen.Infrastructure.Preferences;

public sealed class FilePreferencesService : IPreferencesService
{
    private static readonly ILogger Logger = Log.ForContext<FilePreferencesService>();
    private readonly string _filePath;
    private readonly Lock _lock = new();
    private AppPreferences _current;

    public FilePreferencesService() : this(GetDefaultPreferencesFilePath())
    {
    }

    public FilePreferencesService(string filePath)
    {
        _filePath = filePath;
        _current = LoadOrCreate();
    }

    public event EventHandler<AppPreferences>? PreferencesChanged;

    public AppPreferences GetPreferences()
    {
        // _current is only ever replaced with a newly cloned immutable snapshot after save,
        // so Volatile.Read gives a consistent snapshot without lock contention on hot reads.
        return Clone(Volatile.Read(ref _current));
    }

    public void SavePreferences(AppPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);

        var cloned = Clone(preferences);
        lock (_lock)
        {
            if (cloned == _current)
                return;
            try
            {
                WriteAtomically(cloned);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Failed to save preferences to {PreferencesFilePath}", _filePath);
                throw new PreferencesPersistenceException(_filePath, ex);
            }

            Volatile.Write(ref _current, cloned);
        }

        if (PreferencesChanged is { } handlers)
            handlers.Invoke(this, Clone(cloned));
    }

    private static AppPreferences Clone(AppPreferences preferences)
    {
        var libraryDir = string.IsNullOrWhiteSpace(preferences.LibraryDirectory)
            ? AppPreferences.GetDefaultLibraryDirectory()
            : preferences.LibraryDirectory.Trim();
        var mpvPath = string.IsNullOrWhiteSpace(preferences.MpvExecutablePath)
            ? AppPreferences.DefaultMpvExecutablePath
            : preferences.MpvExecutablePath.Trim();
        var ytDlpPath = string.IsNullOrWhiteSpace(preferences.YtDlpExecutablePath)
            ? AppPreferences.DefaultYtDlpExecutablePath
            : preferences.YtDlpExecutablePath.Trim();
        var maxConcurrent = Math.Clamp(
            preferences.MaxConcurrentDownloads,
            AppPreferences.MinConcurrentDownloads,
            AppPreferences.MaxConcurrentDownloadsLimit);

        return preferences with
        {
            Shortcuts = (preferences.Shortcuts ?? new PlayerShortcutBindings()) with { },
            MpvExecutablePath = mpvPath,
            YtDlpExecutablePath = ytDlpPath,
            PreferredSubtitleLanguage = preferences.PreferredSubtitleLanguage?.Trim() ?? string.Empty,
            YouTubeLanguage = preferences.YouTubeLanguage?.Trim() ?? string.Empty,
            LibraryDirectory = libraryDir,
            MaxConcurrentDownloads = maxConcurrent
        };
    }

    private void WriteAtomically(AppPreferences preferences)
    {
        AtomicJsonFile.Write(_filePath, preferences, PreferencesJsonContext.Default.AppPreferences);
    }

    private AppPreferences LoadOrCreate()
    {
        try
        {
            if (File.Exists(_filePath))
            {
                using var stream = new FileStream(
                    _filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    4096,
                    FileOptions.SequentialScan);
                var preferences = JsonSerializer.Deserialize(stream, PreferencesJsonContext.Default.AppPreferences);
                if (preferences is not null) return Clone(preferences);
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to load preferences from {PreferencesFilePath}", _filePath);
        }

        return new AppPreferences();
    }

    private static string GetDefaultPreferencesFilePath()
    {
        return Path.Combine(ApplicationPaths.ConfigAppDirectory, "preferences.json");
    }
}
