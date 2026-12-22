using SilverScreen.Core.Common;
using SilverScreen.Core.Player;

namespace SilverScreen.Core.Preferences;

/// <summary>
///     Application color-scheme preference.
///     Persisted as "System", "Light", or "Dark" (see <see cref="ThemeModes" />).
/// </summary>
public enum ThemeMode
{
    System = 0,
    Light = 1,
    Dark = 2
}

/// <summary>
///     Preferred video quality.
///     Persisted as "Best", "4320p", "2160p", "1440p", "1080p", "720p", "480p", "360p", "240p", or "144p" (see
///     <see cref="VideoQualities" />).
/// </summary>
public enum VideoQuality
{
    Best = 0,
    P4320 = 1,
    P2160 = 2,
    P1440 = 3,
    P1080 = 4,
    P720 = 5,
    P480 = 6,
    P360 = 7,
    P240 = 8,
    P144 = 9
}

/// <summary>
///     Preferred video codec for playback.
///     Persisted as "Any", "AV1", "VP9", or "H.264" (see <see cref="PreferredVideoCodecs" />).
/// </summary>
public enum PreferredVideoCodec
{
    Any = 0,
    Av1 = 1,
    Vp9 = 2,
    H264 = 3
}

/// <summary>
///     Playback engine preference.
///     Persisted as "Embedded Player" or "External MPV" (see <see cref="PlaybackBackends" />).
/// </summary>
public enum PlaybackBackendKind
{
    Embedded = 0,
    ExternalMpv = 1
}

/// <summary>
///     Persisted-string mapping for <see cref="ThemeMode" />.
///     Reads are case-insensitive; unknown values fall back to <see cref="ThemeMode.System" />.
/// </summary>
public static class ThemeModes
{
    public static string ToPersistedString(this ThemeMode mode)
    {
        return mode switch
        {
            ThemeMode.Light => "Light",
            ThemeMode.Dark => "Dark",
            _ => "System"
        };
    }

    public static ThemeMode Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return ThemeMode.System;

        var trimmed = value.AsSpan().Trim();
        if (trimmed.Equals("Light", StringComparison.OrdinalIgnoreCase))
            return ThemeMode.Light;
        return trimmed.Equals("Dark", StringComparison.OrdinalIgnoreCase)
            ? ThemeMode.Dark
            : ThemeMode.System;
    }
}

/// <summary>
///     Persisted-string mapping for <see cref="VideoQuality" />.
///     Reads are case-insensitive; unknown values fall back to <see cref="VideoQuality.Best" />.
/// </summary>
public static class VideoQualities
{
    /// <summary>Quality options in display order.</summary>
    public static IReadOnlyList<VideoQuality> All { get; } = Array.AsReadOnly(Enum.GetValues<VideoQuality>());

    extension(VideoQuality quality)
    {
        /// <summary>Gets the maximum vertical resolution represented by a fixed quality, or null for Best.</summary>
        public int? GetTargetHeight()
        {
            return quality switch
            {
                VideoQuality.P4320 => 4320,
                VideoQuality.P2160 => 2160,
                VideoQuality.P1440 => 1440,
                VideoQuality.P1080 => 1080,
                VideoQuality.P720 => 720,
                VideoQuality.P480 => 480,
                VideoQuality.P360 => 360,
                VideoQuality.P240 => 240,
                VideoQuality.P144 => 144,
                _ => null
            };
        }

        public string ToPersistedString()
        {
            return quality switch
            {
                VideoQuality.P4320 => "4320p",
                VideoQuality.P2160 => "2160p",
                VideoQuality.P1440 => "1440p",
                VideoQuality.P1080 => "1080p",
                VideoQuality.P720 => "720p",
                VideoQuality.P480 => "480p",
                VideoQuality.P360 => "360p",
                VideoQuality.P240 => "240p",
                VideoQuality.P144 => "144p",
                _ => "Best"
            };
        }
    }

    public static VideoQuality Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return VideoQuality.Best;

        var trimmed = value.AsSpan().Trim();
        if (trimmed.Equals("4320p", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("4320", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("8K", StringComparison.OrdinalIgnoreCase))
            return VideoQuality.P4320;
        if (trimmed.Equals("2160p", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("2160", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("4K", StringComparison.OrdinalIgnoreCase))
            return VideoQuality.P2160;
        if (trimmed.Equals("1440p", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("1440", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("2K", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("QHD", StringComparison.OrdinalIgnoreCase))
            return VideoQuality.P1440;
        if (trimmed.Equals("1080p", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("1080", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("FHD", StringComparison.OrdinalIgnoreCase))
            return VideoQuality.P1080;
        if (trimmed.Equals("720p", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("720", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("HD", StringComparison.OrdinalIgnoreCase))
            return VideoQuality.P720;
        if (trimmed.Equals("480p", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("480", StringComparison.OrdinalIgnoreCase))
            return VideoQuality.P480;
        if (trimmed.Equals("360p", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("360", StringComparison.OrdinalIgnoreCase))
            return VideoQuality.P360;
        if (trimmed.Equals("240p", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("240", StringComparison.OrdinalIgnoreCase))
            return VideoQuality.P240;
        if (trimmed.Equals("144p", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("144", StringComparison.OrdinalIgnoreCase))
            return VideoQuality.P144;

        return VideoQuality.Best;
    }
}

/// <summary>
///     Persisted-string mapping for <see cref="PreferredVideoCodec" />.
///     Reads are case-insensitive; unknown values fall back to <see cref="PreferredVideoCodec.Any" />.
/// </summary>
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
    }

    public static PreferredVideoCodec Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return PreferredVideoCodec.Any;

        var trimmed = value.AsSpan().Trim();
        if (trimmed.Equals("AV1", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("AV01", StringComparison.OrdinalIgnoreCase))
            return PreferredVideoCodec.Av1;
        if (trimmed.Equals("VP9", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("VP09", StringComparison.OrdinalIgnoreCase))
            return PreferredVideoCodec.Vp9;
        if (trimmed.Equals("H.264", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("H264", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("AVC", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("AVC1", StringComparison.OrdinalIgnoreCase))
            return PreferredVideoCodec.H264;

        return PreferredVideoCodec.Any;
    }
}

public sealed class ThemeModeConverter : PersistedEnumJsonConverter<ThemeMode>
{
    protected override ThemeMode DefaultValue => ThemeMode.System;

    protected override ThemeMode ParseValue(string? value)
    {
        return ThemeModes.Parse(value);
    }

    protected override string FormatValue(ThemeMode value)
    {
        return value.ToPersistedString();
    }
}

public sealed class VideoQualityConverter : PersistedEnumJsonConverter<VideoQuality>
{
    protected override VideoQuality DefaultValue => VideoQuality.Best;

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
    protected override PreferredVideoCodec DefaultValue => PreferredVideoCodec.Any;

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
    protected override PlaybackBackendKind DefaultValue => PlaybackBackendKind.Embedded;

    protected override PlaybackBackendKind ParseValue(string? value)
    {
        return PlaybackBackends.Parse(value);
    }

    protected override string FormatValue(PlaybackBackendKind value)
    {
        return value.ToPersistedString();
    }
}