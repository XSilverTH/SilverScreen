using System.Text.Json.Serialization;
using SilverScreen.Core.Common;
using SilverScreen.Core.Preferences;

namespace SilverScreen.Core.Downloads;

[JsonConverter(typeof(DownloadDestinationKindConverter))]
public enum DownloadDestinationKind
{
    Library = 0,
    CustomFolder = 1
}

[JsonConverter(typeof(StandardEnumJsonConverter<DownloadMediaMode>))]
public enum DownloadMediaMode
{
    VideoAndAudio = 0,
    AudioOnly = 1
}

[JsonConverter(typeof(DownloadContainerFormatConverter))]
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

[JsonConverter(typeof(StandardEnumJsonConverter<DownloadSubtitleMode>))]
public enum DownloadSubtitleMode
{
    None = 0,
    Embedded = 1,
    Sidecar = 2
}

[JsonConverter(typeof(StandardEnumJsonConverter<SponsorBlockDownloadMode>))]
public enum SponsorBlockDownloadMode
{
    MarkAsChapters = 0,
    Strip = 1,
    Off = 2
}

[JsonConverter(typeof(StandardEnumJsonConverter<DownloadJobStatus>))]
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
            return kind == DownloadDestinationKind.CustomFolder ? "CustomFolder" : "Library";
        }

        public string ToDisplayString()
        {
            return kind == DownloadDestinationKind.CustomFolder ? "Choose folder…" : "Library";
        }
    }

    public static DownloadDestinationKind Parse(string? value)
    {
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
        public string ToDisplayString()
        {
            return mode == DownloadMediaMode.AudioOnly ? "Audio only" : "Video + Audio";
        }
    }
}

public static class DownloadContainerFormats
{
    public static readonly DownloadContainerFormat[] VideoContainers =
    [
        DownloadContainerFormat.Auto, DownloadContainerFormat.Mp4, DownloadContainerFormat.Mkv,
        DownloadContainerFormat.Webm
    ];

    public static readonly DownloadContainerFormat[] AudioContainers =
    [
        DownloadContainerFormat.Auto, DownloadContainerFormat.M4A, DownloadContainerFormat.Opus,
        DownloadContainerFormat.Mp3, DownloadContainerFormat.Flac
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
                or DownloadContainerFormat.M4A or DownloadContainerFormat.Opus or DownloadContainerFormat.Flac;
        }

        public DownloadContainerFormat NormalizeForMode(DownloadMediaMode mode)
        {
            return format == DownloadContainerFormat.Auto ||
                   mode == DownloadMediaMode.AudioOnly == format.IsAudioContainer()
                ? format
                : DownloadContainerFormat.Auto;
        }

        public string ToPersistedString()
        {
            return format == DownloadContainerFormat.Auto ? "Auto" : format.ToString().ToLowerInvariant();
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
        return Enum.TryParse<DownloadContainerFormat>(value.AsSpan().Trim(), true, out var parsed) &&
               Enum.IsDefined(parsed)
            ? parsed
            : DownloadContainerFormat.Auto;
    }
}

public static class DownloadSubtitleModes
{
    extension(DownloadSubtitleMode mode)
    {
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
}

public static class SponsorBlockDownloadModes
{
    extension(SponsorBlockDownloadMode mode)
    {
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
}

public static class QualityMismatchHelper
{
    public static string FormatQualityLabel(DownloadMediaMode mediaMode, VideoQuality requestedQuality,
        int? actualHeight)
    {
        if (mediaMode == DownloadMediaMode.AudioOnly)
            return "Audio";

        return actualHeight is > 0 ? $"{actualHeight.Value}p" : requestedQuality.ToPersistedString();
    }

    public static bool TryGetMismatchMessage(LibraryEntry entry, VideoQuality configuredQuality, out string message)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (entry.MediaMode == DownloadMediaMode.AudioOnly)
        {
            message = "Playing offline audio copy";
            return true;
        }

        var maxHeight = entry.VideoTracks.Length > 0 ? entry.VideoTracks.Max(static t => t.Height) : 0;
        var isMatch = configuredQuality == VideoQuality.Best
            ? maxHeight >= 1080
            : configuredQuality.GetTargetHeight() is { } targetHeight && maxHeight > 0 &&
              entry.VideoTracks.Any(t => t.Height == targetHeight);

        message = isMatch ? string.Empty : $"Playing offline copy ({entry.QualityLabel})";
        return !isMatch;
    }
}

public sealed class DownloadDestinationKindConverter : PersistedEnumJsonConverter<DownloadDestinationKind>
{
    protected override DownloadDestinationKind ParseValue(string? value)
    {
        return DownloadDestinationKinds.Parse(value);
    }

    protected override string FormatValue(DownloadDestinationKind value)
    {
        return value.ToPersistedString();
    }
}

public sealed class DownloadContainerFormatConverter : PersistedEnumJsonConverter<DownloadContainerFormat>
{
    protected override DownloadContainerFormat ParseValue(string? value)
    {
        return DownloadContainerFormats.Parse(value);
    }

    protected override string FormatValue(DownloadContainerFormat value)
    {
        return value.ToPersistedString();
    }
}