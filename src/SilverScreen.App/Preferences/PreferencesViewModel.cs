using Serilog;
using SilverScreen.Core.Common;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Preferences;

namespace SilverScreen.Preferences;

public sealed record ExecutablePathStatus(bool Found, string Detail);

public sealed record PreferencesEditorState
{
    private static readonly AppPreferences Defaults = new();

    public ThemeMode Theme { get; init; } = Defaults.ThemeMode;
    public VideoQuality VideoQuality { get; init; } = Defaults.Quality;
    public PreferredVideoCodec PreferredCodec { get; init; } = Defaults.PreferredCodec;
    public string YtDlpExecutablePath { get; init; } = Defaults.YtDlpExecutablePath;
    public string MpvExecutablePath { get; init; } = Defaults.MpvExecutablePath;
    public PlaybackBackendKind PlaybackBackend { get; init; } = Defaults.PlaybackBackendKind;
    public bool OpenInFullscreen { get; init; } = Defaults.OpenInFullscreen;
    public bool AutoAdvanceNextVideo { get; init; } = Defaults.AutoAdvanceNextVideo;
    public bool MarkWatchedVideos { get; init; } = Defaults.MarkWatchedVideos;
    public bool YouTubePlaybackTelemetryEnabled { get; init; } = Defaults.YouTubePlaybackTelemetryEnabled;
    public bool DiscordRichPresenceEnabled { get; init; } = Defaults.DiscordRichPresenceEnabled;
    public bool RydEnabled { get; init; } = Defaults.RydEnabled;
    public bool SponsorBlockAutoSkipEnabled { get; init; } = Defaults.SponsorBlockAutoSkipEnabled;
    public bool SponsorBlockSegmentDisplayEnabled { get; init; } = Defaults.SponsorBlockSegmentDisplayEnabled;
    public bool ResumePlaybackAutomatically { get; init; } = Defaults.ResumePlaybackAutomatically;
    public bool ResumePlaybackOnDemand { get; init; } = Defaults.ResumePlaybackOnDemand;
    public bool ShortcutOsdEnabled { get; init; } = Defaults.ShortcutOsdEnabled;
    public PlayerShortcutBindings Shortcuts { get; init; } = Defaults.Shortcuts;
    public int WindowWidth { get; init; } = Defaults.WindowWidth;
    public int WindowHeight { get; init; } = Defaults.WindowHeight;
    public bool WindowMaximized { get; init; } = Defaults.WindowMaximized;

    public IReadOnlyList<string> SponsorBlockCategories { get; init; } =
        [.. Defaults.SponsorBlockCategories];

    public string PreferredSubtitleLanguage { get; init; } = Defaults.PreferredSubtitleLanguage;
    public string YouTubeLanguage { get; init; } = Defaults.YouTubeLanguage;
    public string LibraryDirectory { get; init; } = Defaults.LibraryDirectory;
    public int MaxConcurrentDownloads { get; init; } = Defaults.MaxConcurrentDownloads;
    public bool ShowCustomDownloadOption { get; init; } = Defaults.ShowCustomDownloadOption;
    public EquatableArray<DownloadPreset> DownloadPresets { get; init; } = Defaults.DownloadPresets;
}

public sealed record PreferencesSaveResult(
    bool Succeeded,
    PreferencesEditorState State,
    string? ErrorMessage = null);

public enum PreferencesMutuallyExclusiveOption
{
    MarkWatchedVideos,
    YouTubePlaybackTelemetry,
    ResumePlaybackAutomatically,
    ResumePlaybackOnDemand
}

public sealed class PreferencesViewModel
{
    public const string PersistenceErrorMessage = "Unable to save preferences. Your changes were not applied.";
    private static readonly ILogger Logger = Log.ForContext<PreferencesViewModel>();

    private readonly IPreferencesService _preferencesService;
    private AppPreferences _preferences;

    public PreferencesViewModel(IPreferencesService preferencesService)
    {
        _preferencesService = preferencesService ?? throw new ArgumentNullException(nameof(preferencesService));
        _preferences = _preferencesService.GetPreferences();
        EditorState = FromPreferences(_preferences);
    }

    public PreferencesEditorState EditorState { get; private set; }


    public PreferencesSaveResult Save(PreferencesEditorState editorState,
        PreferencesMutuallyExclusiveOption? changedOption = null)
    {
        ArgumentNullException.ThrowIfNull(editorState);

        var normalizedState = Normalize(editorState, changedOption);
        _preferences = _preferencesService.GetPreferences();
        var preferences = ToPreferences(normalizedState, _preferences);

        try
        {
            _preferencesService.SavePreferences(preferences);
            _preferences = preferences;
            EditorState = normalizedState;
            return new PreferencesSaveResult(true, EditorState);
        }
        catch (PreferencesPersistenceException exception)
        {
            Logger.Warning(exception, "Failed to persist preferences");
            _preferences = _preferencesService.GetPreferences();
            EditorState = FromPreferences(_preferences);
            return new PreferencesSaveResult(false, EditorState, PersistenceErrorMessage);
        }
    }

    private static PreferencesEditorState Normalize(PreferencesEditorState state,
        PreferencesMutuallyExclusiveOption? changedOption)
    {
        return changedOption switch
        {
            PreferencesMutuallyExclusiveOption.MarkWatchedVideos when state.MarkWatchedVideos =>
                state with { YouTubePlaybackTelemetryEnabled = false },
            PreferencesMutuallyExclusiveOption.YouTubePlaybackTelemetry when state.YouTubePlaybackTelemetryEnabled =>
                state with { MarkWatchedVideos = false },
            PreferencesMutuallyExclusiveOption.ResumePlaybackAutomatically when state.ResumePlaybackAutomatically =>
                state with { ResumePlaybackOnDemand = false },
            PreferencesMutuallyExclusiveOption.ResumePlaybackOnDemand when state.ResumePlaybackOnDemand =>
                state with { ResumePlaybackAutomatically = false },
            _ => state with
            {
                MarkWatchedVideos = state is { MarkWatchedVideos: true, YouTubePlaybackTelemetryEnabled: false },
                ResumePlaybackOnDemand = state is { ResumePlaybackAutomatically: false, ResumePlaybackOnDemand: true }
            }
        };
    }

    private static PreferencesEditorState FromPreferences(AppPreferences preferences)
    {
        return new PreferencesEditorState
        {
            Theme = preferences.ThemeMode,
            VideoQuality = preferences.Quality,
            PreferredCodec = preferences.PreferredCodec,
            YtDlpExecutablePath = preferences.YtDlpExecutablePath,
            MpvExecutablePath = preferences.MpvExecutablePath,
            PlaybackBackend = preferences.PlaybackBackendKind,
            OpenInFullscreen = preferences.OpenInFullscreen,
            AutoAdvanceNextVideo = preferences.AutoAdvanceNextVideo,
            MarkWatchedVideos = preferences.MarkWatchedVideos,
            YouTubePlaybackTelemetryEnabled = preferences.YouTubePlaybackTelemetryEnabled,
            DiscordRichPresenceEnabled = preferences.DiscordRichPresenceEnabled,
            RydEnabled = preferences.RydEnabled,
            SponsorBlockAutoSkipEnabled = preferences.SponsorBlockAutoSkipEnabled,
            SponsorBlockSegmentDisplayEnabled = preferences.SponsorBlockSegmentDisplayEnabled,
            ResumePlaybackAutomatically = preferences.ResumePlaybackAutomatically,
            ResumePlaybackOnDemand = preferences.ResumePlaybackOnDemand,
            ShortcutOsdEnabled = preferences.ShortcutOsdEnabled,
            Shortcuts = preferences.Shortcuts,
            WindowWidth = preferences.WindowWidth,
            WindowHeight = preferences.WindowHeight,
            WindowMaximized = preferences.WindowMaximized,
            SponsorBlockCategories = [.. preferences.SponsorBlockCategories],
            PreferredSubtitleLanguage = preferences.PreferredSubtitleLanguage,
            YouTubeLanguage = preferences.YouTubeLanguage,
            LibraryDirectory = preferences.LibraryDirectory,
            MaxConcurrentDownloads = preferences.MaxConcurrentDownloads,
            ShowCustomDownloadOption = preferences.ShowCustomDownloadOption,
            DownloadPresets = preferences.DownloadPresets
        };
    }

    private static AppPreferences ToPreferences(PreferencesEditorState state, AppPreferences current)
    {
        return current with
        {
            ThemeMode = state.Theme,
            Quality = state.VideoQuality,
            PreferredCodec = state.PreferredCodec,
            YtDlpExecutablePath = string.IsNullOrWhiteSpace(state.YtDlpExecutablePath)
                ? AppPreferences.DefaultYtDlpExecutablePath
                : state.YtDlpExecutablePath.Trim(),
            MpvExecutablePath = string.IsNullOrWhiteSpace(state.MpvExecutablePath)
                ? AppPreferences.DefaultMpvExecutablePath
                : state.MpvExecutablePath.Trim(),
            PlaybackBackendKind = state.PlaybackBackend,
            OpenInFullscreen = state.OpenInFullscreen,
            AutoAdvanceNextVideo = state.AutoAdvanceNextVideo,
            MarkWatchedVideos = state.MarkWatchedVideos,
            YouTubePlaybackTelemetryEnabled = state.YouTubePlaybackTelemetryEnabled,
            DiscordRichPresenceEnabled = state.DiscordRichPresenceEnabled,
            RydEnabled = state.RydEnabled,
            SponsorBlockAutoSkipEnabled = state.SponsorBlockAutoSkipEnabled,
            SponsorBlockSegmentDisplayEnabled = state.SponsorBlockSegmentDisplayEnabled,
            ResumePlaybackAutomatically = state.ResumePlaybackAutomatically,
            ResumePlaybackOnDemand = state.ResumePlaybackOnDemand,
            ShortcutOsdEnabled = state.ShortcutOsdEnabled,
            Shortcuts = state.Shortcuts,
            WindowWidth = state.WindowWidth,
            WindowHeight = state.WindowHeight,
            WindowMaximized = state.WindowMaximized,
            SponsorBlockCategories = [.. state.SponsorBlockCategories],
            PreferredSubtitleLanguage = state.PreferredSubtitleLanguage,
            YouTubeLanguage = state.YouTubeLanguage.Trim(),
            LibraryDirectory = state.LibraryDirectory,
            MaxConcurrentDownloads = state.MaxConcurrentDownloads,
            ShowCustomDownloadOption = state.ShowCustomDownloadOption,
            DownloadPresets = state.DownloadPresets
        };
    }

    /// <summary>
    ///     Validates an executable path: non-empty, resolvable (direct path or PATH lookup),
    ///     and executable where the platform tracks an executable bit.
    /// </summary>
    public static ExecutablePathStatus ValidateExecutablePath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return new ExecutablePathStatus(false, "Enter an executable path.");

        var path = rawPath.Trim();
        string? candidate;
        if (path.Contains(Path.DirectorySeparatorChar) ||
            path.Contains(Path.AltDirectorySeparatorChar))
        {
            candidate = path;
            if (!File.Exists(candidate))
                return new ExecutablePathStatus(false, $"Not found at {candidate}.");
        }
        else
        {
            candidate = FindOnPath(path);
            if (candidate is null)
                return new ExecutablePathStatus(false, $"“{path}” was not found on PATH.");
        }

        if ((OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && !IsExecutable(candidate))
            return new ExecutablePathStatus(false, $"{candidate} is not executable.");

        return new ExecutablePathStatus(true, $"Found at {candidate}.");
    }

    private static string? FindOnPath(string fileName)
    {
        var pathVariable = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathVariable))
            return null;

        foreach (var directory in pathVariable.Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(directory))
                continue;

            try
            {
                var candidate = Path.Combine(directory.Trim(), fileName);
                if (File.Exists(candidate))
                    return candidate;
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
            {
                // Malformed PATH entry — skip it.
            }
        }

        return null;
    }

    private static bool IsExecutable(string path)
    {
        try
        {
            var mode = File.GetUnixFileMode(path);
            return (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
