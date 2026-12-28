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
    private bool _disposed;
    private string _mpvExecutablePathDraft;
    private AppPreferences _preferences;
    private string _preferredSubtitleLanguageDraft;
    private string _youTubeLanguageDraft;

    public PreferencesViewModel(IPreferencesService preferencesService)
    {
        _preferencesService = preferencesService ?? throw new ArgumentNullException(nameof(preferencesService));
        _preferences = _preferencesService.GetPreferences();
        _mpvExecutablePathDraft = _preferences.MpvExecutablePath;
        _preferredSubtitleLanguageDraft = _preferences.PreferredSubtitleLanguage;
        _youTubeLanguageDraft = _preferences.YouTubeLanguage;
        _preferencesService.PreferencesChanged += OnExternalPreferencesChanged;
    }

    // --- General: Appearance ---

    public ThemeMode Theme
    {
        get => _preferences.ThemeMode;
        set => SetPref(_preferences.ThemeMode, value, p => p with { ThemeMode = value });
    }

    // --- General: Region & Privacy ---

    public string YouTubeLanguage
    {
        get => _youTubeLanguageDraft;
        set => SetDraft(ref _youTubeLanguageDraft, value);
    }

    public bool YouTubePlaybackTelemetryEnabled
    {
        get => _preferences.YouTubePlaybackTelemetryEnabled;
        set => SetPref(_preferences.YouTubePlaybackTelemetryEnabled, value,
            p => p with { YouTubePlaybackTelemetryEnabled = value });
    }

    // --- General: Integrations ---

    public bool DiscordRichPresenceEnabled
    {
        get => _preferences.DiscordRichPresenceEnabled;
        set => SetPref(_preferences.DiscordRichPresenceEnabled, value,
            p => p with { DiscordRichPresenceEnabled = value });
    }

    public bool RydEnabled
    {
        get => _preferences.RydEnabled;
        set => SetPref(_preferences.RydEnabled, value, p => p with { RydEnabled = value });
    }

    // --- SponsorBlock ---

    public bool SponsorBlockAutoSkipEnabled
    {
        get => _preferences.SponsorBlockAutoSkipEnabled;
        set => SetPref(_preferences.SponsorBlockAutoSkipEnabled, value,
            p => p with { SponsorBlockAutoSkipEnabled = value },
            nameof(SponsorBlockAutoSkipEnabled), nameof(IsSponsorBlockActive), nameof(SponsorBlockSummary));
    }

    public bool SponsorBlockSegmentDisplayEnabled
    {
        get => _preferences.SponsorBlockSegmentDisplayEnabled;
        set => SetPref(_preferences.SponsorBlockSegmentDisplayEnabled, value,
            p => p with { SponsorBlockSegmentDisplayEnabled = value },
            nameof(SponsorBlockSegmentDisplayEnabled), nameof(IsSponsorBlockActive), nameof(SponsorBlockSummary));
    }

    public bool IsSponsorBlockActive => SponsorBlockAutoSkipEnabled || SponsorBlockSegmentDisplayEnabled;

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
        set => SetSponsorBlockCategory(SponsorBlockCategories.Sponsor, value);
    }

    public bool SponsorBlockSelfPromotion
    {
        get => HasSponsorBlockCategory(SponsorBlockCategories.SelfPromotion);
        set => SetSponsorBlockCategory(SponsorBlockCategories.SelfPromotion, value);
    }

    public bool SponsorBlockInteractionReminder
    {
        get => HasSponsorBlockCategory(SponsorBlockCategories.InteractionReminder);
        set => SetSponsorBlockCategory(SponsorBlockCategories.InteractionReminder, value);
    }

    public bool SponsorBlockIntro
    {
        get => HasSponsorBlockCategory(SponsorBlockCategories.Intro);
        set => SetSponsorBlockCategory(SponsorBlockCategories.Intro, value);
    }

    public bool SponsorBlockOutro
    {
        get => HasSponsorBlockCategory(SponsorBlockCategories.Outro);
        set => SetSponsorBlockCategory(SponsorBlockCategories.Outro, value);
    }

    public bool SponsorBlockPreview
    {
        get => HasSponsorBlockCategory(SponsorBlockCategories.Preview);
        set => SetSponsorBlockCategory(SponsorBlockCategories.Preview, value);
    }

    public bool SponsorBlockHook
    {
        get => HasSponsorBlockCategory(SponsorBlockCategories.Hook);
        set => SetSponsorBlockCategory(SponsorBlockCategories.Hook, value);
    }

    public bool SponsorBlockFiller
    {
        get => HasSponsorBlockCategory(SponsorBlockCategories.Filler);
        set => SetSponsorBlockCategory(SponsorBlockCategories.Filler, value);
    }

    // --- Playback ---

    public PlaybackBackendKind PlaybackBackend
    {
        get => _preferences.PlaybackBackendKind;
        set => SetPref(_preferences.PlaybackBackendKind, value,
            p => p with { PlaybackBackendKind = value },
            nameof(PlaybackBackend), nameof(IsExternalMpvSelected));
    }

    public bool IsExternalMpvSelected => _preferences.PlaybackBackendKind == PlaybackBackendKind.ExternalMpv;

    public bool OpenInFullscreen
    {
        get => _preferences.OpenInFullscreen;
        set => SetPref(_preferences.OpenInFullscreen, value, p => p with { OpenInFullscreen = value });
    }

    public bool AutoAdvanceNextVideo
    {
        get => _preferences.AutoAdvanceNextVideo;
        set => SetPref(_preferences.AutoAdvanceNextVideo, value, p => p with { AutoAdvanceNextVideo = value });
    }

    public ResumePlaybackMode ResumeMode
    {
        get => _preferences switch
        {
            { ResumePlaybackAutomatically: true } => ResumePlaybackMode.Automatic,
            { ResumePlaybackOnDemand: true } => ResumePlaybackMode.Ask,
            _ => ResumePlaybackMode.Off
        };
        set => SetPref(ResumeMode, value,
            p => p with
            {
                ResumePlaybackAutomatically = value == ResumePlaybackMode.Automatic,
                ResumePlaybackOnDemand = value == ResumePlaybackMode.Ask
            });
    }

    public string MpvExecutablePath
    {
        get => _mpvExecutablePathDraft;
        set => SetDraft(ref _mpvExecutablePathDraft, value);
    }

    public VideoQuality VideoQuality
    {
        get => _preferences.Quality;
        set => SetPref(_preferences.Quality, value, p => p with { Quality = value });
    }

    public PreferredVideoCodec PreferredCodec
    {
        get => _preferences.PreferredCodec;
        set => SetPref(_preferences.PreferredCodec, value, p => p with { PreferredCodec = value });
    }

    public string PreferredSubtitleLanguage
    {
        get => _preferredSubtitleLanguageDraft;
        set => SetDraft(ref _preferredSubtitleLanguageDraft, value);
    }

    public bool ExperimentalFastStartupEnabled
    {
        get => !_preferences.DisableExperimentalFastStartup;
        set => SetPref(!_preferences.DisableExperimentalFastStartup, value,
            p => p with { DisableExperimentalFastStartup = !value });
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
            SetPref(_preferences.LibraryDirectory, next,
                p => p with { LibraryDirectory = next },
                nameof(LibraryDirectory), nameof(CanResetLibraryDirectory));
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
            SetPref(_preferences.MaxConcurrentDownloads, clamped,
                p => p with { MaxConcurrentDownloads = clamped });
        }
    }

    public bool ShowCustomDownloadOption
    {
        get => _preferences.ShowCustomDownloadOption;
        set => SetPref(_preferences.ShowCustomDownloadOption, value,
            p => p with { ShowCustomDownloadOption = value });
    }

    public EquatableArray<DownloadPreset> DownloadPresets => _preferences.DownloadPresets;

    // --- Shortcuts ---

    public bool ShortcutOsdEnabled
    {
        get => _preferences.ShortcutOsdEnabled;
        set => SetPref(_preferences.ShortcutOsdEnabled, value, p => p with { ShortcutOsdEnabled = value });
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _preferencesService.PreferencesChanged -= OnExternalPreferencesChanged;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler<string>? PersistenceError;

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
        CommitMpvExecutablePath(true);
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

    private void SetPref<T>(
        T current,
        T next,
        Func<AppPreferences, AppPreferences> transform,
        [CallerMemberName] string propertyName = "")
    {
        if (EqualityComparer<T>.Default.Equals(current, next))
            return;
        UpdateAndSave(transform, propertyName);
    }

    private void SetPref<T>(
        T current,
        T next,
        Func<AppPreferences, AppPreferences> transform,
        params string[] affectedProperties)
    {
        if (EqualityComparer<T>.Default.Equals(current, next))
            return;
        UpdateAndSave(transform, affectedProperties);
    }

    private void SetDraft(ref string field, string? value, [CallerMemberName] string? propertyName = null)
    {
        var next = value ?? string.Empty;
        if (string.Equals(field, next, StringComparison.Ordinal))
            return;
        field = next;
        OnPropertyChanged(propertyName);
    }

    private bool HasSponsorBlockCategory(string category)
    {
        return _preferences.SponsorBlockCategories.Contains(category, StringComparer.Ordinal);
    }

    private void SetSponsorBlockCategory(string category, bool enabled, [CallerMemberName] string propertyName = "")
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