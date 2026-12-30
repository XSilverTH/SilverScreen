using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.ComponentModel;
using Serilog;
using SilverScreen.Core.Common;
using SilverScreen.Core.Downloads;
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

public sealed class PreferencesViewModel : ObservableObject, IDisposable
{
    public const string PersistenceErrorMessage = "Unable to save preferences. Your changes were not applied.";
    private static readonly ILogger Logger = Log.ForContext<PreferencesViewModel>();

    private readonly IPreferencesService _preferencesService;
    private bool _disposed;
    private string _mpvExecutablePathDraft;
    private AppPreferences _preferences;
    private string _preferredAudioLanguageDraft;
    private string _preferredSubtitleLanguageDraft;
    private string _youTubeLanguageDraft;

    public PreferencesViewModel(IPreferencesService preferencesService)
    {
        _preferencesService = preferencesService ?? throw new ArgumentNullException(nameof(preferencesService));
        _preferences = _preferencesService.GetPreferences();
        _mpvExecutablePathDraft = _preferences.MpvExecutablePath;
        _preferredAudioLanguageDraft = _preferences.PreferredAudioLanguage;
        _preferredSubtitleLanguageDraft = _preferences.PreferredSubtitleLanguage;
        _youTubeLanguageDraft = _preferences.YouTubeLanguage;
        _preferencesService.PreferencesChanged += OnExternalPreferencesChanged;
    }

    public ThemeMode Theme
    {
        get => _preferences.ThemeMode;
        set => SetPref(_preferences.ThemeMode, value, p => p with { ThemeMode = value });
    }

    public string YouTubeLanguage
    {
        get => _youTubeLanguageDraft;
        set => SetProperty(ref _youTubeLanguageDraft, value ?? string.Empty, StringComparer.Ordinal);
    }

    public bool YouTubePlaybackTelemetryEnabled
    {
        get => _preferences.YouTubePlaybackTelemetryEnabled;
        set => SetPref(_preferences.YouTubePlaybackTelemetryEnabled, value,
            p => p with { YouTubePlaybackTelemetryEnabled = value });
    }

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

    public EquatableArray<string> SponsorBlockCategories => _preferences.SponsorBlockCategories;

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
        set => SetPref(ResumeMode, value, p => p with
        {
            ResumePlaybackAutomatically = value == ResumePlaybackMode.Automatic,
            ResumePlaybackOnDemand = value == ResumePlaybackMode.Ask
        });
    }

    public string MpvExecutablePath
    {
        get => _mpvExecutablePathDraft;
        set => SetProperty(ref _mpvExecutablePathDraft, value ?? string.Empty, StringComparer.Ordinal);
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

    public string PreferredAudioLanguage
    {
        get => _preferredAudioLanguageDraft;
        set => SetProperty(ref _preferredAudioLanguageDraft, value ?? string.Empty, StringComparer.Ordinal);
    }

    public string PreferredSubtitleLanguage
    {
        get => _preferredSubtitleLanguageDraft;
        set => SetProperty(ref _preferredSubtitleLanguageDraft, value ?? string.Empty, StringComparer.Ordinal);
    }

    public bool ExperimentalFastStartupEnabled
    {
        get => !_preferences.DisableExperimentalFastStartup;
        set => SetPref(!_preferences.DisableExperimentalFastStartup, value,
            p => p with { DisableExperimentalFastStartup = !value });
    }

    public string LibraryDirectory
    {
        get => _preferences.LibraryDirectory;
        set
        {
            var next = string.IsNullOrWhiteSpace(value) ? AppPreferences.GetDefaultLibraryDirectory() : value.Trim();
            SetPref(_preferences.LibraryDirectory, next, p => p with { LibraryDirectory = next },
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
            SetPref(_preferences.MaxConcurrentDownloads, clamped, p => p with { MaxConcurrentDownloads = clamped });
        }
    }

    public bool ShowCustomDownloadOption
    {
        get => _preferences.ShowCustomDownloadOption;
        set => SetPref(_preferences.ShowCustomDownloadOption, value, p => p with { ShowCustomDownloadOption = value });
    }

    public EquatableArray<DownloadPreset> DownloadPresets => _preferences.DownloadPresets;

    public bool ShortcutOsdEnabled
    {
        get => _preferences.ShortcutOsdEnabled;
        set => SetPref(_preferences.ShortcutOsdEnabled, value, p => p with { ShortcutOsdEnabled = value });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _preferencesService.PreferencesChanged -= OnExternalPreferencesChanged;
    }

    public bool HasSponsorBlockCategory(string category)
    {
        return _preferences.SponsorBlockCategories.Contains(category, StringComparer.Ordinal);
    }

    public void SetSponsorBlockCategory(string category, bool enabled)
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
            nameof(SponsorBlockCategories),
            nameof(SponsorBlockSummary));
    }

    public event EventHandler<string>? PersistenceError;

    public void CommitYouTubeLanguage()
    {
        CommitDraft(_youTubeLanguageDraft, _preferences.YouTubeLanguage,
            static (p, v) => p with { YouTubeLanguage = v }, nameof(YouTubeLanguage));
    }

    public void CommitPreferredAudioLanguage()
    {
        CommitDraft(_preferredAudioLanguageDraft, _preferences.PreferredAudioLanguage,
            static (p, v) => p with { PreferredAudioLanguage = v }, nameof(PreferredAudioLanguage));
    }

    public void CommitPreferredSubtitleLanguage()
    {
        CommitDraft(_preferredSubtitleLanguageDraft, _preferences.PreferredSubtitleLanguage,
            static (p, v) => p with { PreferredSubtitleLanguage = v }, nameof(PreferredSubtitleLanguage));
    }

    public void CommitMpvExecutablePath(bool normalizeEmptyToDefault = false)
    {
        var trimmed = _mpvExecutablePathDraft.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            if (!normalizeEmptyToDefault) return;
            trimmed = AppPreferences.DefaultMpvExecutablePath;
            _mpvExecutablePathDraft = trimmed;
        }

        if (string.Equals(_preferences.MpvExecutablePath, trimmed, StringComparison.Ordinal))
        {
            if (normalizeEmptyToDefault) OnPropertyChanged(nameof(MpvExecutablePath));
            return;
        }

        UpdateAndSave(p => p with { MpvExecutablePath = trimmed }, nameof(MpvExecutablePath));
    }

    public void CommitAllPendingText()
    {
        CommitYouTubeLanguage();
        CommitPreferredAudioLanguage();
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
        if (idx >= 0) list[idx] = preset;
        else list.Add(preset);
        UpdateAndSave(p => p with { DownloadPresets = [.. list] }, nameof(DownloadPresets));
    }

    public void DeleteDownloadPreset(string presetId)
    {
        UpdateAndSave(
            p => p with
            {
                DownloadPresets =
                [
                    .. _preferences.DownloadPresets.Where(x =>
                        !string.Equals(x.Id, presetId, StringComparison.Ordinal))
                ]
            },
            nameof(DownloadPresets));
    }

    private void CommitDraft(string draft, string current, Func<AppPreferences, string, AppPreferences> update,
        string propertyName)
    {
        var trimmed = draft.Trim();
        if (!string.Equals(current, trimmed, StringComparison.Ordinal))
            UpdateAndSave(p => update(p, trimmed), propertyName);
    }

    private void SetPref<T>(T current, T next, Func<AppPreferences, AppPreferences> transform,
        [CallerMemberName] string propertyName = "")
    {
        if (!EqualityComparer<T>.Default.Equals(current, next))
            UpdateAndSave(transform, propertyName);
    }

    private void SetPref<T>(T current, T next, Func<AppPreferences, AppPreferences> transform,
        params string[] affectedProperties)
    {
        if (!EqualityComparer<T>.Default.Equals(current, next))
            UpdateAndSave(transform, affectedProperties);
    }

    private void UpdateAndSave(Func<AppPreferences, AppPreferences> transform, params string[] affectedProperties)
    {
        var next = transform(_preferencesService.GetPreferences());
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
        if (updated == _preferences) return;
        _preferences = updated;
        SyncDraftsFromPreferences();
        OnPropertyChanged(string.Empty);
    }

    private void SyncDraftsFromPreferences()
    {
        _mpvExecutablePathDraft = _preferences.MpvExecutablePath;
        _preferredAudioLanguageDraft = _preferences.PreferredAudioLanguage;
        _preferredSubtitleLanguageDraft = _preferences.PreferredSubtitleLanguage;
        _youTubeLanguageDraft = _preferences.YouTubeLanguage;
    }

    public static ExecutablePathStatus ValidateExecutablePath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return new ExecutablePathStatus(false, "Enter a path or executable name.");

        var path = rawPath.Trim();
        var isDirectPath = path.Contains(Path.DirectorySeparatorChar) || path.Contains(Path.AltDirectorySeparatorChar);
        if (ApplicationPaths.TryFindExecutable(path) is { } found)
            return new ExecutablePathStatus(true, $"Found at {found}.");

        if (isDirectPath)
            return File.Exists(path)
                ? new ExecutablePathStatus(false, $"{path} is not executable.")
                : new ExecutablePathStatus(false, $"Not found at {path}.");

        return new ExecutablePathStatus(false, $"“{path}” was not found on PATH.");
    }
}