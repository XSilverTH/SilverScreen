using System.Text.Json.Serialization;
using SilverScreen.Core.Common;
using SilverScreen.Core.Downloads;
using VideoQualityEnum = SilverScreen.Core.Preferences.VideoQuality;

namespace SilverScreen.Core.Preferences;

public sealed record AppPreferences
{
    public const string DefaultMpvExecutablePath = "mpv";
    public const string DefaultYtDlpExecutablePath = "yt-dlp";
    public const VideoQuality DefaultVideoQuality = VideoQuality.Best;

    public const int DefaultMaxConcurrentDownloads = 2;
    public const int MinConcurrentDownloads = 1;
    public const int MaxConcurrentDownloadsLimit = 8;

    [JsonPropertyName("Theme")]
    [JsonConverter(typeof(ThemeModeConverter))]
    public ThemeMode ThemeMode { get; set; } = ThemeMode.System;

    [JsonPropertyName("PlaybackBackend")]
    [JsonConverter(typeof(PlaybackBackendKindConverter))]
    public PlaybackBackendKind PlaybackBackendKind { get; set; } = PlaybackBackendKind.Embedded;

    public bool OpenInFullscreen { get; set; } = true;
    public bool AutoAdvanceNextVideo { get; set; } = true;
    public bool DisableExperimentalFastStartup { get; set; }
    public string MpvExecutablePath { get; set; } = DefaultMpvExecutablePath;

    [JsonPropertyName("VideoQuality")]
    [JsonConverter(typeof(VideoQualityConverter))]
    public VideoQualityEnum Quality { get; set; } = DefaultVideoQuality;

    [JsonPropertyName("PreferredCodec")]
    [JsonConverter(typeof(PreferredVideoCodecConverter))]
    public PreferredVideoCodec PreferredCodec { get; set; } = PreferredVideoCodec.Any;

    public string PreferredSubtitleLanguage { get; set; } = string.Empty;
    public bool SubtitlesEnabled { get; set; } = true;
    public string YouTubeLanguage { get; set; } = DefaultYouTubeLanguage;
    public const string DefaultYouTubeLanguage = "en";

    public string GetEffectiveYouTubeLanguage()
    {
        return string.IsNullOrWhiteSpace(YouTubeLanguage) ? DefaultYouTubeLanguage : YouTubeLanguage.Trim();
    }
    public string YtDlpExecutablePath { get; set; } = DefaultYtDlpExecutablePath;
    public bool YouTubePlaybackTelemetryEnabled { get; set; }
    public bool DiscordRichPresenceEnabled { get; set; }
    public bool RydEnabled { get; set; }
    public bool SponsorBlockAutoSkipEnabled { get; set; }
    public bool SponsorBlockSegmentDisplayEnabled { get; set; } = true;
    public bool ResumePlaybackAutomatically { get; set; }
    public bool ResumePlaybackOnDemand { get; set; }
    public bool ShortcutOsdEnabled { get; set; } = true;
    public PlayerShortcutBindings Shortcuts { get; set; } = new();
    public int WindowWidth { get; set; } = 1180;
    public int WindowHeight { get; set; } = 760;
    public bool WindowMaximized { get; set; }

    public EquatableArray<string> SponsorBlockCategories { get; set; } =
        [.. Player.SponsorBlockCategories.All];

    public string LibraryDirectory { get; set; } = GetDefaultLibraryDirectory();
    public int MaxConcurrentDownloads { get; set; } = DefaultMaxConcurrentDownloads;
    public bool ShowCustomDownloadOption { get; set; } = true;
    public EquatableArray<DownloadPreset> DownloadPresets { get; set; } = EquatableArray<DownloadPreset>.Empty;

    public static string GetDefaultLibraryDirectory()
    {
        var videosDir = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (string.IsNullOrWhiteSpace(videosDir))
        {
            var userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            videosDir = string.IsNullOrWhiteSpace(userHome)
                ? Path.GetTempPath()
                : Path.Combine(userHome, "Videos");
        }

        return Path.Combine(videosDir, ApplicationPaths.Name);
    }
}
