using System.ComponentModel;
using System.Runtime.CompilerServices;
using Serilog;
using SilverScreen.Core.Common;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;

namespace SilverScreen.Preferences;

public sealed record ExecutablePathStatus(bool Found, string Detail);

public enum ResumePlaybackMode
{
    Off = 0,
    Ask = 1,
    Automatic = 2
}

public enum PreferencesPageId
{
    General,
    Playback,
    Downloads,
    Shortcuts
}

public sealed class PreferencesViewModel : INotifyPropertyChanged, IDisposable
{
    public const string PersistenceErrorMessage = "Unable to save preferences. Your changes were not applied.";
    private static readonly ILogger Logger = Log.ForContext<PreferencesViewModel>();

    private readonly IPreferencesService _preferencesService;
    private AppPreferences _preferences;
    private string _mpvExecutablePathDraft;
    private string _preferredSubtitleLanguageDraft;
    private string _youTubeLanguageDraft;
    private bool _disposed;

    public PreferencesViewModel(IPreferencesService preferencesService)
    {
        _preferencesService = preferencesService ?? throw new ArgumentNullException(nameof(preferencesService));
        _preferences = _preferencesService.GetPreferences();
        _mpvExecutablePathDraft = _preferences.MpvExecutablePath;
        _preferredSubtitleLanguageDraft = _preferences.PreferredSubtitleLanguage;
        _youTubeLanguageDraft = _preferences.YouTubeLanguage;
        _preferencesService.PreferencesChanged += OnExternalPreferencesChanged;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler<string>? PersistenceError;

    // --- General: Appearance ---

    public ThemeMode Theme
    {
        get => _preferences.ThemeMode;
        set
        {
            if (_preferences.ThemeMode == value)
                return;
            UpdateAndSave(p => p with { ThemeMode = value }, nameof(Theme));
        }
    }

    // --- General: Region & Privacy ---

    public string YouTubeLanguage
    {
        get => _youTubeLanguageDraft;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(_youTubeLanguageDraft, next, StringComparison.Ordinal))
                return;
            _youTubeLanguageDraft = next;
            OnPropertyChanged();
        }
    }

    public bool YouTubePlaybackTelemetryEnabled
    {
        get => _preferences.YouTubePlaybackTelemetryEnabled;
        set
        {
            if (_preferences.YouTubePlaybackTelemetryEnabled == value)
                return;
            UpdateAndSave(p => p with { YouTubePlaybackTelemetryEnabled = value },
                nameof(YouTubePlaybackTelemetryEnabled));
        }
    }

    // --- General: Integrations ---

    public bool DiscordRichPresenceEnabled
    {
        get => _preferences.DiscordRichPresenceEnabled;
        set
        {
            if (_preferences.DiscordRichPresenceEnabled == value)
                return;
            UpdateAndSave(p => p with { DiscordRichPresenceEnabled = value },
                nameof(DiscordRichPresenceEnabled));
        }
    }

    public bool RydEnabled
    {
        get => _preferences.RydEnabled;
        set
        {
            if (_preferences.RydEnabled == value)
                return;
            UpdateAndSave(p => p with { RydEnabled = value }, nameof(RydEnabled));
        }
    }

    // --- SponsorBlock ---

    public bool SponsorBlockAutoSkipEnabled
    {
        get => _preferences.SponsorBlockAutoSkipEnabled;
        set
        {
            if (_preferences.SponsorBlockAutoSkipEnabled == value)
                return;
            UpdateAndSave(
                p => p with { SponsorBlockAutoSkipEnabled = value },
                nameof(SponsorBlockAutoSkipEnabled),
                nameof(IsSponsorBlockActive),
                nameof(SponsorBlockSummary));
        }
    }

    public bool SponsorBlockSegmentDisplayEnabled
    {
        get => _preferences.SponsorBlockSegmentDisplayEnabled;
        set
        {
            if (_preferences.SponsorBlockSegmentDisplayEnabled == value)
                return;
            UpdateAndSave(
                p => p with { SponsorBlockSegmentDisplayEnabled = value },
                nameof(SponsorBlockSegmentDisplayEnabled),
                nameof(IsSponsorBlockActive),
                nameof(SponsorBlockSummary));
        }
    }

    public bool IsSponsorBlockActive =>
        SponsorBlockAutoSkipEnabled || SponsorBlockSegmentDisplayEnabled;

    public string SponsorBlockSummary
    {
        get
        {
            if (!IsSponsorBlockActive)
                return "Off";

            var count = _preferences.SponsorBlockCategories.Length;
            var categoryText = count == 1 ? "1 category" : $"{count} categories";

            return (SponsorBlockAutoSkipEnabled, SponsorBlockSegmentDisplayEnabled) switch
            {
                (true, true) => $"Auto-skip and timeline markers · {categoryText}",
                (true, false) => $"Auto-skip · {categoryText}",
                (false, true) => $"Timeline markers only · {categoryText}",
                _ => "Off"
            };
        }
    }

    public bool SponsorBlockSponsor
    {
        get => HasSponsorBlockCategory(SponsorBlockCategories.Sponsor);
        set => SetSponsorBlockCategory(SponsorBlockCategories.Sponsor, value, nameof(SponsorBlockSponsor));
    }

    public bool SponsorBlockSelfPromotion
    {
        get => HasSponsorBlockCategory(SponsorBlockCategories.SelfPromotion);
        set => SetSponsorBlockCategory(SponsorBlockCategories.SelfPromotion, value, nameof(SponsorBlockSelfPromotion));
    }

    public bool SponsorBlockInteractionReminder
    {
        get => HasSponsorBlockCategory(SponsorBlockCategories.InteractionReminder);
        set => SetSponsorBlockCategory(SponsorBlockCategories.InteractionReminder, value,
            nameof(SponsorBlockInteractionReminder));
    }

    public bool SponsorBlockIntro
    {
        get => HasSponsorBlockCategory(SponsorBlockCategories.Intro);
        set => SetSponsorBlockCategory(SponsorBlockCategories.Intro, value, nameof(SponsorBlockIntro));
    }

    public bool SponsorBlockOutro
    {
        get => HasSponsorBlockCategory(SponsorBlockCategories.Outro);
        set => SetSponsorBlockCategory(SponsorBlockCategories.Outro, value, nameof(SponsorBlockOutro));
    }

    public bool SponsorBlockPreview
    {
        get => HasSponsorBlockCategory(SponsorBlockCategories.Preview);
        set => SetSponsorBlockCategory(SponsorBlockCategories.Preview, value, nameof(SponsorBlockPreview));
    }

    public bool SponsorBlockHook
    {
        get => HasSponsorBlockCategory(SponsorBlockCategories.Hook);
        set => SetSponsorBlockCategory(SponsorBlockCategories.Hook, value, nameof(SponsorBlockHook));
    }

    public bool SponsorBlockFiller
    {
        get => HasSponsorBlockCategory(SponsorBlockCategories.Filler);
        set => SetSponsorBlockCategory(SponsorBlockCategories.Filler, value, nameof(SponsorBlockFiller));
    }

    // --- Playback ---

    public PlaybackBackendKind PlaybackBackend
    {
        get => _preferences.PlaybackBackendKind;
        set
        {
            if (_preferences.PlaybackBackendKind == value)
                return;
            UpdateAndSave(
                p => p with { PlaybackBackendKind = value },
                nameof(PlaybackBackend),
                nameof(IsExternalMpvSelected));
        }
    }

    public bool IsExternalMpvSelected => _preferences.PlaybackBackendKind == PlaybackBackendKind.ExternalMpv;

    public bool OpenInFullscreen
    {
        get => _preferences.OpenInFullscreen;
        set
        {
            if (_preferences.OpenInFullscreen == value)
                return;
            UpdateAndSave(p => p with { OpenInFullscreen = value }, nameof(OpenInFullscreen));
        }
    }

    public bool AutoAdvanceNextVideo
    {
        get => _preferences.AutoAdvanceNextVideo;
        set
        {
            if (_preferences.AutoAdvanceNextVideo == value)
                return;
            UpdateAndSave(p => p with { AutoAdvanceNextVideo = value }, nameof(AutoAdvanceNextVideo));
        }
    }

    public ResumePlaybackMode ResumeMode
    {
        get => _preferences switch
        {
            { ResumePlaybackAutomatically: true } => ResumePlaybackMode.Automatic,
            { ResumePlaybackOnDemand: true } => ResumePlaybackMode.Ask,
            _ => ResumePlaybackMode.Off
        };
        set
        {
            if (ResumeMode == value)
                return;
            var auto = value == ResumePlaybackMode.Automatic;
            var onDemand = value == ResumePlaybackMode.Ask;
            UpdateAndSave(
                p => p with { ResumePlaybackAutomatically = auto, ResumePlaybackOnDemand = onDemand },
                nameof(ResumeMode));
        }
    }

    public string MpvExecutablePath
    {
        get => _mpvExecutablePathDraft;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(_mpvExecutablePathDraft, next, StringComparison.Ordinal))
                return;
            _mpvExecutablePathDraft = next;
            OnPropertyChanged();
        }
    }

    public VideoQuality VideoQuality
    {
        get => _preferences.Quality;
        set
        {
            if (_preferences.Quality == value)
                return;
            UpdateAndSave(p => p with { Quality = value }, nameof(VideoQuality));
        }
    }

    public PreferredVideoCodec PreferredCodec
    {
        get => _preferences.PreferredCodec;
        set
        {
            if (_preferences.PreferredCodec == value)
                return;
            UpdateAndSave(p => p with { PreferredCodec = value }, nameof(PreferredCodec));
        }
    }

    public string PreferredSubtitleLanguage
    {
        get => _preferredSubtitleLanguageDraft;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(_preferredSubtitleLanguageDraft, next, StringComparison.Ordinal))
                return;
            _preferredSubtitleLanguageDraft = next;
            OnPropertyChanged();
        }
    }

    public bool ExperimentalFastStartupEnabled
    {
        get => !_preferences.DisableExperimentalFastStartup;
        set
        {
            var disable = !value;
            if (_preferences.DisableExperimentalFastStartup == disable)
                return;
            UpdateAndSave(
                p => p with { DisableExperimentalFastStartup = disable },
                nameof(ExperimentalFastStartupEnabled));
        }
    }

    // --- Downloads ---

    public string LibraryDirectory
    {
        get => _preferences.LibraryDirectory;
        set
        {
            var next = string.IsNullOrWhiteSpace(value)
                ? AppPreferences.GetDefaultLibraryDirectory()
                : value.Trim();
            if (string.Equals(_preferences.LibraryDirectory, next, StringComparison.Ordinal))
                return;
            UpdateAndSave(
                p => p with { LibraryDirectory = next },
                nameof(LibraryDirectory),
                nameof(CanResetLibraryDirectory));
        }
    }

    public bool CanResetLibraryDirectory =>
        !string.Equals(_preferences.LibraryDirectory, AppPreferences.GetDefaultLibraryDirectory(),
            StringComparison.Ordinal);

    public int MaxConcurrentDownloads
    {
        get => _preferences.MaxConcurrentDownloads;
        set
        {
            var clamped = Math.Clamp(value, AppPreferences.MinConcurrentDownloads,
                AppPreferences.MaxConcurrentDownloadsLimit);
            if (_preferences.MaxConcurrentDownloads == clamped)
                return;
            UpdateAndSave(p => p with { MaxConcurrentDownloads = clamped }, nameof(MaxConcurrentDownloads));
        }
    }

    public bool ShowCustomDownloadOption
    {
        get => _preferences.ShowCustomDownloadOption;
        set
        {
            if (_preferences.ShowCustomDownloadOption == value)
                return;
            UpdateAndSave(p => p with { ShowCustomDownloadOption = value }, nameof(ShowCustomDownloadOption));
        }
    }

    public EquatableArray<DownloadPreset> DownloadPresets => _preferences.DownloadPresets;

    // --- Shortcuts ---

    public bool ShortcutOsdEnabled
    {
        get => _preferences.ShortcutOsdEnabled;
        set
        {
            if (_preferences.ShortcutOsdEnabled == value)
                return;
            UpdateAndSave(p => p with { ShortcutOsdEnabled = value }, nameof(ShortcutOsdEnabled));
        }
    }

    // --- Text field commit methods (called on debounce / apply / browse / close) ---

    public void CommitYouTubeLanguage()
    {
        var trimmed = _youTubeLanguageDraft.Trim();
        if (string.Equals(_preferences.YouTubeLanguage, trimmed, StringComparison.Ordinal))
            return;
        UpdateAndSave(p => p with { YouTubeLanguage = trimmed }, nameof(YouTubeLanguage));
    }

    public void CommitPreferredSubtitleLanguage()
    {
        var trimmed = _preferredSubtitleLanguageDraft.Trim();
        if (string.Equals(_preferences.PreferredSubtitleLanguage, trimmed, StringComparison.Ordinal))
            return;
        UpdateAndSave(p => p with { PreferredSubtitleLanguage = trimmed }, nameof(PreferredSubtitleLanguage));
    }

    public void CommitMpvExecutablePath(bool normalizeEmptyToDefault = false)
    {
        var trimmed = _mpvExecutablePathDraft.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            if (!normalizeEmptyToDefault)
                return;
            trimmed = AppPreferences.DefaultMpvExecutablePath;
            _mpvExecutablePathDraft = trimmed;
        }

        if (string.Equals(_preferences.MpvExecutablePath, trimmed, StringComparison.Ordinal))
        {
            if (normalizeEmptyToDefault)
                OnPropertyChanged(nameof(MpvExecutablePath));
            return;
        }

        UpdateAndSave(p => p with { MpvExecutablePath = trimmed }, nameof(MpvExecutablePath));
    }

    public void CommitAllPendingText()
    {
        CommitYouTubeLanguage();
        CommitPreferredSubtitleLanguage();
        CommitMpvExecutablePath(normalizeEmptyToDefault: true);
    }

    public void ResetLibraryDirectory()
    {
        LibraryDirectory = AppPreferences.GetDefaultLibraryDirectory();
    }

    public void SaveDownloadPreset(DownloadPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);

        var list = new List<DownloadPreset>(_preferences.DownloadPresets);
        var idx = list.FindIndex(p => string.Equals(p.Id, preset.Id, StringComparison.Ordinal));
        if (idx >= 0)
            list[idx] = preset;
        else
            list.Add(preset);

        UpdateAndSave(p => p with { DownloadPresets = [.. list] }, nameof(DownloadPresets));
    }

    public void DeleteDownloadPreset(string presetId)
    {
        var next = _preferences.DownloadPresets
            .Where(p => !string.Equals(p.Id, presetId, StringComparison.Ordinal))
            .ToArray();

        UpdateAndSave(p => p with { DownloadPresets = [.. next] }, nameof(DownloadPresets));
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _preferencesService.PreferencesChanged -= OnExternalPreferencesChanged;
    }

    private bool HasSponsorBlockCategory(string category)
    {
        return _preferences.SponsorBlockCategories.Contains(category, StringComparer.Ordinal);
    }

    private void SetSponsorBlockCategory(string category, bool enabled, string propertyName)
    {
        if (HasSponsorBlockCategory(category) == enabled)
            return;

        var list = new List<string>(_preferences.SponsorBlockCategories);
        if (enabled)
            list.Add(category);
        else
            list.RemoveAll(c => string.Equals(c, category, StringComparison.Ordinal));

        UpdateAndSave(
            p => p with { SponsorBlockCategories = [.. list] },
            propertyName,
            nameof(SponsorBlockSummary));
    }

    private void UpdateAndSave(Func<AppPreferences, AppPreferences> transform, params string[] affectedProperties)
    {
        var current = _preferencesService.GetPreferences();
        var next = transform(current);

        try
        {
            _preferencesService.SavePreferences(next);
            _preferences = _preferencesService.GetPreferences();
            foreach (var prop in affectedProperties)
                OnPropertyChanged(prop);
        }
        catch (PreferencesPersistenceException ex)
        {
            Logger.Warning(ex, "Failed to persist preferences");
            _preferences = _preferencesService.GetPreferences();
            SyncDraftsFromPreferences();
            foreach (var prop in affectedProperties)
                OnPropertyChanged(prop);
            PersistenceError?.Invoke(this, PersistenceErrorMessage);
        }
    }

    private void OnExternalPreferencesChanged(object? sender, AppPreferences updated)
    {
        if (updated == _preferences)
            return;

        _preferences = updated;
        SyncDraftsFromPreferences();
        OnPropertyChanged(string.Empty);
    }

    private void SyncDraftsFromPreferences()
    {
        _mpvExecutablePathDraft = _preferences.MpvExecutablePath;
        _preferredSubtitleLanguageDraft = _preferences.PreferredSubtitleLanguage;
        _youTubeLanguageDraft = _preferences.YouTubeLanguage;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    /// <summary>
    ///     Validates an executable path: non-empty, resolvable (direct path or PATH lookup),
    ///     and executable where the platform tracks an executable bit.
    /// </summary>
    public static ExecutablePathStatus ValidateExecutablePath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return new ExecutablePathStatus(false, "Enter a path or executable name.");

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
