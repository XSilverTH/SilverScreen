using SilverScreen.Core.Common;
using SilverScreen.Core.Preferences;

namespace SilverScreen.Core.Downloads;

/// <summary>
///     Target storage destination for a download job or preset.
/// </summary>
public enum DownloadDestinationKind
{
    Library = 0,
    CustomFolder = 1
}

/// <summary>
///     Whether a download produces a video+audio file or extracts audio only.
/// </summary>
public enum DownloadMediaMode
{
    VideoAndAudio = 0,
    AudioOnly = 1
}

/// <summary>
///     Target container / audio output format for downloads.
/// </summary>
public enum DownloadContainerFormat
{
    Auto = 0,
    Mp4 = 1,
    Mkv = 2,
    Webm = 3,
    Mp3 = 4,
    M4A = 5,
    Opus = 6,
    Flac = 7
}

/// <summary>
///     How subtitles are handled during download.
/// </summary>
public enum DownloadSubtitleMode
{
    None = 0,
    Embedded = 1,
    Sidecar = 2
}

/// <summary>
///     SponsorBlock processing mode for external folder downloads.
///     (Library downloads store segments in SilverScreen's index instead.)
/// </summary>
public enum SponsorBlockDownloadMode
{
    MarkAsChapters = 0,
    Strip = 1,
    Off = 2
}

/// <summary>
///     Lifecycle state of an individual per-video download job.
/// </summary>
public enum DownloadJobStatus
{
    Queued = 0,
    Downloading = 1,
    PostProcessing = 2,
    Paused = 3,
    Completed = 4,
    Failed = 5,
    Canceled = 6
}

public static class DownloadDestinationKinds
{
    extension(DownloadDestinationKind kind)
    {
        public string ToPersistedString()
        {
            return kind switch
            {
                DownloadDestinationKind.CustomFolder => "CustomFolder",
                _ => "Library"
            };
        }

        public string ToDisplayString()
        {
            return kind switch
            {
                DownloadDestinationKind.CustomFolder => "Choose folder…",
                _ => "Library"
            };
        }
    }

    public static DownloadDestinationKind Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return DownloadDestinationKind.Library;

        var trimmed = value.AsSpan().Trim();
        return trimmed.Equals("CustomFolder", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals("External", StringComparison.OrdinalIgnoreCase)
            ? DownloadDestinationKind.CustomFolder
            : DownloadDestinationKind.Library;
    }
}

public static class DownloadMediaModes
{
    extension(DownloadMediaMode mode)
    {
        public string ToPersistedString()
        {
            return mode switch
            {
                DownloadMediaMode.AudioOnly => "AudioOnly",
                _ => "VideoAndAudio"
            };
        }

        public string ToDisplayString()
        {
            return mode switch
            {
                DownloadMediaMode.AudioOnly => "Audio only",
                _ => "Video + Audio"
            };
        }
    }

    public static DownloadMediaMode Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return DownloadMediaMode.VideoAndAudio;

        return value.AsSpan().Trim().Equals("AudioOnly", StringComparison.OrdinalIgnoreCase)
            ? DownloadMediaMode.AudioOnly
            : DownloadMediaMode.VideoAndAudio;
    }
}

public static class DownloadContainerFormats
{
    public static readonly DownloadContainerFormat[] VideoContainers =
    [
        DownloadContainerFormat.Auto,
        DownloadContainerFormat.Mp4,
        DownloadContainerFormat.Mkv,
        DownloadContainerFormat.Webm
    ];

    public static readonly DownloadContainerFormat[] AudioContainers =
    [
        DownloadContainerFormat.Auto,
        DownloadContainerFormat.M4A,
        DownloadContainerFormat.Opus,
        DownloadContainerFormat.Mp3,
        DownloadContainerFormat.Flac
    ];

    public static IReadOnlyList<DownloadContainerFormat> GetForMode(DownloadMediaMode mode)
    {
        return mode == DownloadMediaMode.AudioOnly ? AudioContainers : VideoContainers;
    }

    extension(DownloadContainerFormat format)
    {
        public bool IsAudioContainer()
        {
            return format is DownloadContainerFormat.Mp3
                or DownloadContainerFormat.M4A
                or DownloadContainerFormat.Opus
                or DownloadContainerFormat.Flac;
        }

        public DownloadContainerFormat NormalizeForMode(DownloadMediaMode mode)
        {
            if (format == DownloadContainerFormat.Auto)
                return DownloadContainerFormat.Auto;

            return mode == DownloadMediaMode.AudioOnly
                ? format.IsAudioContainer() ? format : DownloadContainerFormat.Auto
                : !format.IsAudioContainer()
                    ? format
                    : DownloadContainerFormat.Auto;
        }

        public string ToPersistedString()
        {
            return format switch
            {
                DownloadContainerFormat.Mp4 => "mp4",
                DownloadContainerFormat.Mkv => "mkv",
                DownloadContainerFormat.Webm => "webm",
                DownloadContainerFormat.Mp3 => "mp3",
                DownloadContainerFormat.M4A => "m4a",
                DownloadContainerFormat.Opus => "opus",
                DownloadContainerFormat.Flac => "flac",
                _ => "Auto"
            };
        }

        public string ToDisplayString()
        {
            return format switch
            {
                DownloadContainerFormat.Mp4 => "MP4",
                DownloadContainerFormat.Mkv => "MKV",
                DownloadContainerFormat.Webm => "WebM",
                DownloadContainerFormat.Mp3 => "MP3",
                DownloadContainerFormat.M4A => "M4A",
                DownloadContainerFormat.Opus => "Opus",
                DownloadContainerFormat.Flac => "FLAC",
                _ => "Auto"
            };
        }
    }

    public static DownloadContainerFormat Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return DownloadContainerFormat.Auto;

        var trimmed = value.AsSpan().Trim();
        if (trimmed.Equals("mp4", StringComparison.OrdinalIgnoreCase)) return DownloadContainerFormat.Mp4;
        if (trimmed.Equals("mkv", StringComparison.OrdinalIgnoreCase)) return DownloadContainerFormat.Mkv;
        if (trimmed.Equals("webm", StringComparison.OrdinalIgnoreCase)) return DownloadContainerFormat.Webm;
        if (trimmed.Equals("mp3", StringComparison.OrdinalIgnoreCase)) return DownloadContainerFormat.Mp3;
        if (trimmed.Equals("m4a", StringComparison.OrdinalIgnoreCase)) return DownloadContainerFormat.M4A;
        if (trimmed.Equals("opus", StringComparison.OrdinalIgnoreCase)) return DownloadContainerFormat.Opus;
        return trimmed.Equals("flac", StringComparison.OrdinalIgnoreCase)
            ? DownloadContainerFormat.Flac
            : DownloadContainerFormat.Auto;
    }
}

public static class DownloadSubtitleModes
{
    extension(DownloadSubtitleMode mode)
    {
        public string ToPersistedString()
        {
            return mode switch
            {
                DownloadSubtitleMode.Embedded => "Embedded",
                DownloadSubtitleMode.Sidecar => "Sidecar",
                _ => "None"
            };
        }

        public string ToDisplayString()
        {
            return mode switch
            {
                DownloadSubtitleMode.Embedded => "Embedded",
                DownloadSubtitleMode.Sidecar => "Sidecar (.vtt)",
                _ => "Off"
            };
        }
    }

    public static DownloadSubtitleMode Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return DownloadSubtitleMode.None;

        var trimmed = value.AsSpan().Trim();
        if (trimmed.Equals("Embedded", StringComparison.OrdinalIgnoreCase)) return DownloadSubtitleMode.Embedded;
        return trimmed.Equals("Sidecar", StringComparison.OrdinalIgnoreCase)
            ? DownloadSubtitleMode.Sidecar
            : DownloadSubtitleMode.None;
    }
}

public static class SponsorBlockDownloadModes
{
    extension(SponsorBlockDownloadMode mode)
    {
        public string ToPersistedString()
        {
            return mode switch
            {
                SponsorBlockDownloadMode.Strip => "Strip",
                SponsorBlockDownloadMode.Off => "Off",
                _ => "MarkAsChapters"
            };
        }

        public string ToDisplayString()
        {
            return mode switch
            {
                SponsorBlockDownloadMode.Strip => "Strip segments",
                SponsorBlockDownloadMode.Off => "Off",
                _ => "Mark as chapters"
            };
        }
    }

    public static SponsorBlockDownloadMode Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return SponsorBlockDownloadMode.MarkAsChapters;

        var trimmed = value.AsSpan().Trim();
        if (trimmed.Equals("Strip", StringComparison.OrdinalIgnoreCase)) return SponsorBlockDownloadMode.Strip;
        return trimmed.Equals("Off", StringComparison.OrdinalIgnoreCase)
            ? SponsorBlockDownloadMode.Off
            : SponsorBlockDownloadMode.MarkAsChapters;
    }
}

public static class DownloadJobStatuses
{
    public static string ToPersistedString(this DownloadJobStatus status)
    {
        return status switch
        {
            DownloadJobStatus.Downloading => "Downloading",
            DownloadJobStatus.PostProcessing => "PostProcessing",
            DownloadJobStatus.Paused => "Paused",
            DownloadJobStatus.Completed => "Completed",
            DownloadJobStatus.Failed => "Failed",
            DownloadJobStatus.Canceled => "Canceled",
            _ => "Queued"
        };
    }

    public static DownloadJobStatus Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return DownloadJobStatus.Queued;

        var trimmed = value.AsSpan().Trim();
        if (trimmed.Equals("Downloading", StringComparison.OrdinalIgnoreCase)) return DownloadJobStatus.Downloading;
        if (trimmed.Equals("PostProcessing", StringComparison.OrdinalIgnoreCase))
            return DownloadJobStatus.PostProcessing;
        if (trimmed.Equals("Paused", StringComparison.OrdinalIgnoreCase)) return DownloadJobStatus.Paused;
        if (trimmed.Equals("Completed", StringComparison.OrdinalIgnoreCase)) return DownloadJobStatus.Completed;
        if (trimmed.Equals("Failed", StringComparison.OrdinalIgnoreCase)) return DownloadJobStatus.Failed;
        return trimmed.Equals("Canceled", StringComparison.OrdinalIgnoreCase)
            ? DownloadJobStatus.Canceled
            : DownloadJobStatus.Queued;
    }
}

public static class QualityMismatchHelper
{
    private static int? GetTargetHeight(VideoQuality quality)
    {
        return quality.GetTargetHeight();
    }

    public static string FormatQualityLabel(DownloadMediaMode mediaMode, VideoQuality requestedQuality,
        int? actualHeight)
    {
        if (mediaMode == DownloadMediaMode.AudioOnly)
            return "Audio";

        return actualHeight is > 0 ? $"{actualHeight.Value}p" : requestedQuality.ToPersistedString();
    }

    /// <summary>
    ///     Determines whether playing the local Library copy differs from the user's configured
    ///     default quality preference, returning an informational toast message if mismatched.
    /// </summary>
    public static bool TryGetMismatchMessage(
        LibraryEntry entry,
        VideoQuality configuredQuality,
        out string message)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (entry.MediaMode == DownloadMediaMode.AudioOnly)
        {
            message = "Playing offline audio copy";
            return true;
        }

        if (configuredQuality == VideoQuality.Best)
        {
            if (entry.RequestedQuality == VideoQuality.Best)
            {
                message = string.Empty;
                return false;
            }

            message = $"Playing offline copy ({entry.QualityLabel})";
            return true;
        }

        var targetHeight = GetTargetHeight(configuredQuality);
        if (targetHeight.HasValue && entry.ActualHeight is > 0)
        {
            if (entry.ActualHeight.Value == targetHeight.Value)
            {
                message = string.Empty;
                return false;
            }

            message = $"Playing offline copy ({entry.QualityLabel})";
            return true;
        }

        if (entry.RequestedQuality == configuredQuality)
        {
            message = string.Empty;
            return false;
        }

        message = $"Playing offline copy ({entry.QualityLabel})";
        return true;
    }
}

public sealed class DownloadDestinationKindConverter : PersistedEnumJsonConverter<DownloadDestinationKind>
{
    protected override DownloadDestinationKind DefaultValue => DownloadDestinationKind.Library;

    protected override DownloadDestinationKind ParseValue(string? value)
    {
        return DownloadDestinationKinds.Parse(value);
    }

    protected override string FormatValue(DownloadDestinationKind value)
    {
        return value.ToPersistedString();
    }
}

public sealed class DownloadMediaModeConverter : PersistedEnumJsonConverter<DownloadMediaMode>
{
    protected override DownloadMediaMode DefaultValue => DownloadMediaMode.VideoAndAudio;

    protected override DownloadMediaMode ParseValue(string? value)
    {
        return DownloadMediaModes.Parse(value);
    }

    protected override string FormatValue(DownloadMediaMode value)
    {
        return value.ToPersistedString();
    }
}

public sealed class DownloadContainerFormatConverter : PersistedEnumJsonConverter<DownloadContainerFormat>
{
    protected override DownloadContainerFormat DefaultValue => DownloadContainerFormat.Auto;

    protected override DownloadContainerFormat ParseValue(string? value)
    {
        return DownloadContainerFormats.Parse(value);
    }

    protected override string FormatValue(DownloadContainerFormat value)
    {
        return value.ToPersistedString();
    }
}

public sealed class DownloadSubtitleModeConverter : PersistedEnumJsonConverter<DownloadSubtitleMode>
{
    protected override DownloadSubtitleMode DefaultValue => DownloadSubtitleMode.None;

    protected override DownloadSubtitleMode ParseValue(string? value)
    {
        return DownloadSubtitleModes.Parse(value);
    }

    protected override string FormatValue(DownloadSubtitleMode value)
    {
        return value.ToPersistedString();
    }
}

public sealed class SponsorBlockDownloadModeConverter : PersistedEnumJsonConverter<SponsorBlockDownloadMode>
{
    protected override SponsorBlockDownloadMode DefaultValue => SponsorBlockDownloadMode.MarkAsChapters;

    protected override SponsorBlockDownloadMode ParseValue(string? value)
    {
        return SponsorBlockDownloadModes.Parse(value);
    }

    protected override string FormatValue(SponsorBlockDownloadMode value)
    {
        return value.ToPersistedString();
    }
}

public sealed class DownloadJobStatusConverter : PersistedEnumJsonConverter<DownloadJobStatus>
{
    protected override DownloadJobStatus DefaultValue => DownloadJobStatus.Queued;

    protected override DownloadJobStatus ParseValue(string? value)
    {
        return DownloadJobStatuses.Parse(value);
    }

    protected override string FormatValue(DownloadJobStatus value)
    {
        return value.ToPersistedString();
    }
}