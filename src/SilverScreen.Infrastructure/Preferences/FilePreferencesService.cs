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

    public FilePreferencesService()
        : this(Path.Combine(ApplicationPaths.ConfigAppDirectory, "preferences.json"))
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
        return Normalize(Volatile.Read(ref _current));
    }

    public void SavePreferences(AppPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);

        var normalized = Normalize(preferences);
        lock (_lock)
        {
            if (normalized == _current)
                return;
            try
            {
                AtomicJsonFile.Write(_filePath, normalized, PreferencesJsonContext.Default.AppPreferences);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Failed to save preferences to {PreferencesFilePath}", _filePath);
                throw new PreferencesPersistenceException(_filePath, ex);
            }

            Volatile.Write(ref _current, normalized);
        }

        PreferencesChanged?.Invoke(this, Normalize(normalized));
    }

    private static AppPreferences Normalize(AppPreferences preferences)
    {
        return preferences with
        {
            MpvExecutablePath = string.IsNullOrWhiteSpace(preferences.MpvExecutablePath)
                ? AppPreferences.DefaultMpvExecutablePath
                : preferences.MpvExecutablePath.Trim(),
            PreferredSubtitleLanguage = preferences.PreferredSubtitleLanguage?.Trim() ?? string.Empty,
            YouTubeLanguage = preferences.YouTubeLanguage?.Trim() ?? string.Empty,
            LibraryDirectory = string.IsNullOrWhiteSpace(preferences.LibraryDirectory)
                ? AppPreferences.GetDefaultLibraryDirectory()
                : preferences.LibraryDirectory.Trim(),
            MaxConcurrentDownloads = Math.Clamp(
                preferences.MaxConcurrentDownloads,
                AppPreferences.MinConcurrentDownloads,
                AppPreferences.MaxConcurrentDownloadsLimit)
        };
    }

    private AppPreferences LoadOrCreate()
    {
        try
        {
            if (AtomicJsonFile.Read(_filePath, PreferencesJsonContext.Default.AppPreferences) is { } loaded)
                return Normalize(loaded);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to load preferences from {PreferencesFilePath}", _filePath);
        }

        return new AppPreferences();
    }
}