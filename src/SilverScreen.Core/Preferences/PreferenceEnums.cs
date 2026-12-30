using System.Globalization;
using System.Text.Json.Serialization;
using SilverScreen.Core.Common;

namespace SilverScreen.Core.Preferences;

/// <summary>Application color-scheme preference. Persisted as "System", "Light", or "Dark".</summary>
[JsonConverter(typeof(StandardEnumJsonConverter<ThemeMode>))]
public enum ThemeMode
{
    System = 0,
    Light = 1,
    Dark = 2
}

/// <summary>Preferred video quality. Values equal target pixel height (0 = Best).</summary>
[JsonConverter(typeof(VideoQualityConverter))]
public enum VideoQuality
{
    Best = 0,
    P4320 = 4320,
    P2160 = 2160,
    P1440 = 1440,
    P1080 = 1080,
    P720 = 720,
    P480 = 480,
    P360 = 360,
    P240 = 240,
    P144 = 144
}

/// <summary>Preferred video codec for playback. Persisted as "Any", "AV1", "VP9", or "H.264".</summary>
[JsonConverter(typeof(PreferredVideoCodecConverter))]
public enum PreferredVideoCodec
{
    Any = 0,
    Av1 = 1,
    Vp9 = 2,
    H264 = 3
}

/// <summary>Playback engine preference. Persisted as "Embedded Player" or "External MPV".</summary>
[JsonConverter(typeof(PlaybackBackendKindConverter))]
public enum PlaybackBackendKind
{
    Embedded = 0,
    ExternalMpv = 1
}

/// <summary>Default live chat display mode when opening a livestream.</summary>
[JsonConverter(typeof(StandardEnumJsonConverter<LiveChatDisplayMode>))]
public enum LiveChatDisplayMode
{
    Overlay = 0,
    Docked = 1,
    Off = 2
}

public static class VideoQualities
{
    /// <summary>Quality options in display order (descending).</summary>
    public static IReadOnlyList<VideoQuality> All { get; } =
    [
        VideoQuality.Best, VideoQuality.P4320, VideoQuality.P2160, VideoQuality.P1440, VideoQuality.P1080,
        VideoQuality.P720, VideoQuality.P480, VideoQuality.P360, VideoQuality.P240, VideoQuality.P144
    ];

    extension(VideoQuality quality)
    {
        public int? GetTargetHeight()
        {
            return quality == VideoQuality.Best || !Enum.IsDefined(quality) ? null : (int)quality;
        }

        public string ToPersistedString()
        {
            return quality.GetTargetHeight() is { } h ? $"{h}p" : "Best";
        }
    }

    public static VideoQuality Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return VideoQuality.Best;

        return value.Trim().ToUpperInvariant() switch
        {
            "4320P" or "4320" or "8K" => VideoQuality.P4320,
            "2160P" or "2160" or "4K" => VideoQuality.P2160,
            "1440P" or "1440" or "2K" or "QHD" => VideoQuality.P1440,
            "1080P" or "1080" or "FHD" => VideoQuality.P1080,
            "720P" or "720" or "HD" => VideoQuality.P720,
            "480P" or "480" => VideoQuality.P480,
            "360P" or "360" => VideoQuality.P360,
            "240P" or "240" => VideoQuality.P240,
            "144P" or "144" => VideoQuality.P144,
            _ => VideoQuality.Best
        };
    }

    /// <summary>Parses a quality label (e.g. "1080p", "4K", "720p60") into a vertical height in pixels.</summary>
    public static int? ParseTargetHeight(string? quality)
    {
        if (string.IsNullOrWhiteSpace(quality))
            return null;

        var trimmed = quality.Trim();
        if (trimmed.Equals("best", StringComparison.OrdinalIgnoreCase))
            return null;

        if (Parse(trimmed).GetTargetHeight() is { } known)
            return known;

        var digits = new string([.. trimmed.TakeWhile(char.IsDigit)]);
        if (int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
            return parsed;

        if (trimmed.Contains("8K", StringComparison.OrdinalIgnoreCase)) return 4320;
        if (trimmed.Contains("4K", StringComparison.OrdinalIgnoreCase)) return 2160;
        if (trimmed.Contains("2K", StringComparison.OrdinalIgnoreCase)) return 1440;
        return null;
    }
}

public static class PreferredVideoCodecs
{
    extension(PreferredVideoCodec codec)
    {
        public string ToPersistedString()
        {
            return codec switch
            {
                PreferredVideoCodec.Av1 => "AV1",
                PreferredVideoCodec.Vp9 => "VP9",
                PreferredVideoCodec.H264 => "H.264",
                _ => "Any"
            };
        }

        public string ToDisplayString()
        {
            return codec switch
            {
                PreferredVideoCodec.Av1 => "AV1",
                PreferredVideoCodec.Vp9 => "VP9",
                PreferredVideoCodec.H264 => "H.264 / AVC",
                _ => "No preference"
            };
        }

        public bool MatchesStreamCodec(string? codecName)
        {
            if (codec == PreferredVideoCodec.Any)
                return true;
            if (string.IsNullOrWhiteSpace(codecName))
                return false;

            var normalized = codecName.Trim();
            return codec switch
            {
                PreferredVideoCodec.Av1 => normalized.Contains("av01", StringComparison.OrdinalIgnoreCase) ||
                                           normalized.Contains("av1", StringComparison.OrdinalIgnoreCase),
                PreferredVideoCodec.Vp9 => normalized.Contains("vp9", StringComparison.OrdinalIgnoreCase) ||
                                           normalized.Contains("vp09", StringComparison.OrdinalIgnoreCase),
                PreferredVideoCodec.H264 => normalized.Contains("avc1", StringComparison.OrdinalIgnoreCase) ||
                                            normalized.Contains("h264", StringComparison.OrdinalIgnoreCase) ||
                                            normalized.Contains("h.264", StringComparison.OrdinalIgnoreCase),
                _ => true
            };
        }
    }

    public static PreferredVideoCodec Parse(string? value)
    {
        return string.IsNullOrWhiteSpace(value)
            ? PreferredVideoCodec.Any
            : value.Trim().ToUpperInvariant() switch
            {
                "AV1" or "AV01" => PreferredVideoCodec.Av1,
                "VP9" or "VP09" => PreferredVideoCodec.Vp9,
                "H.264" or "H264" or "AVC" or "AVC1" => PreferredVideoCodec.H264,
                _ => PreferredVideoCodec.Any
            };
    }
}

public static class PlaybackBackends
{
    private const string ExternalMpv = "External MPV";
    private const string EmbeddedPlayer = "Embedded Player";
    private const string ExternalMpvDisplayName = "External MPV (separate window)";
    private const string EmbeddedDisplayName = "Built-in player";
    private const string EmbeddedShortName = "Built-in";

    extension(PlaybackBackendKind kind)
    {
        public string ToPersistedString()
        {
            return kind == PlaybackBackendKind.Embedded ? EmbeddedPlayer : ExternalMpv;
        }

        public string ToDisplayName()
        {
            return kind == PlaybackBackendKind.Embedded ? EmbeddedDisplayName : ExternalMpvDisplayName;
        }

        public string ToShortName()
        {
            return kind == PlaybackBackendKind.Embedded ? EmbeddedShortName : ExternalMpv;
        }
    }

    public static PlaybackBackendKind Parse(string? backend)
    {
        if (string.IsNullOrWhiteSpace(backend))
            return PlaybackBackendKind.ExternalMpv;

        var value = backend.Trim();
        return value.Equals(EmbeddedPlayer, StringComparison.OrdinalIgnoreCase) ||
               value.Equals(EmbeddedDisplayName, StringComparison.OrdinalIgnoreCase) ||
               value.Equals(EmbeddedShortName, StringComparison.OrdinalIgnoreCase) ||
               value.Equals("Internal player", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("Embedded", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("LibMpv", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("embedded-player", StringComparison.OrdinalIgnoreCase)
            ? PlaybackBackendKind.Embedded
            : PlaybackBackendKind.ExternalMpv;
    }
}

public sealed class VideoQualityConverter : PersistedEnumJsonConverter<VideoQuality>
{
    protected override VideoQuality ParseValue(string? value)
    {
        return VideoQualities.Parse(value);
    }

    protected override string FormatValue(VideoQuality value)
    {
        return value.ToPersistedString();
    }
}

public sealed class PreferredVideoCodecConverter : PersistedEnumJsonConverter<PreferredVideoCodec>
{
    protected override PreferredVideoCodec ParseValue(string? value)
    {
        return PreferredVideoCodecs.Parse(value);
    }

    protected override string FormatValue(PreferredVideoCodec value)
    {
        return value.ToPersistedString();
    }
}

public sealed class PlaybackBackendKindConverter : PersistedEnumJsonConverter<PlaybackBackendKind>
{
    protected override PlaybackBackendKind ParseValue(string? value)
    {
        return PlaybackBackends.Parse(value);
    }

    protected override string FormatValue(PlaybackBackendKind value)
    {
        return value.ToPersistedString();
    }
}