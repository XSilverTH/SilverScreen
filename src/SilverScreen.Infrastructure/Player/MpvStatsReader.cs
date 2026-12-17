using System.Globalization;
using Serilog;
using SilverScreen.Core.Player;

namespace SilverScreen.Infrastructure.Player;

internal static class MpvStatsReader
{
    private static readonly ILogger Logger = Log.ForContext(typeof(MpvStatsReader));

    public static PlaybackStats? Read(
        ILibMpvNativeApi native,
        nint handle,
        MpvState state,
        bool includeTracks,
        string? fallbackTitle,
        ref string? cachedMpvVersion,
        ref string? cachedFfmpegVersion)
    {
        if (handle == 0 || !state.HasMedia)
            return null;

        try
        {
            var videoCodec = GetString(native, handle, "video-codec", "video-format");
            var audioCodec = GetString(native, handle, "audio-codec-name", "audio-codec", "audio-format");

            return new PlaybackStats(
                GetString(native, handle, "media-title") ?? fallbackTitle,
                GetString(native, handle, "file-format"),
                GetString(native, handle, "demuxer"),
                GetString(native, handle, "path", "stream-open-filename"),
                GetLong(native, handle, "file-size"),
                videoCodec,
                GetString(native, handle, "video-decoder-name") ?? videoCodec,
                GetString(native, handle, "hwdec-current", "hwdec-active"),
                GetInt(native, handle, "video-params/w"),
                GetInt(native, handle, "video-params/h"),
                GetInt(native, handle, "dwidth", "video-params/dw"),
                GetInt(native, handle, "dheight", "video-params/dh"),
                GetDouble(native, handle, "video-params/aspect"),
                GetDouble(native, handle, "container-fps"),
                GetDouble(native, handle, "estimated-vf-fps"),
                GetDouble(native, handle, "video-bitrate"),
                GetString(native, handle, "video-params/pixelformat"),
                GetString(native, handle, "video-params/colormatrix"),
                GetString(native, handle, "video-params/colorlevels"),
                GetString(native, handle, "video-params/primaries"),
                GetString(native, handle, "video-params/gamma"),
                audioCodec,
                GetString(native, handle, "audio-decoder-name") ?? audioCodec,
                GetInt(native, handle, "audio-params/samplerate"),
                GetInt(native, handle, "audio-params/channel-count"),
                GetString(native, handle, "audio-params/channels"),
                GetString(native, handle, "audio-params/format"),
                GetDouble(native, handle, "audio-bitrate"),
                GetLong(native, handle, "frame-drop-count", "decoder-frame-drop-count"),
                GetLong(native, handle, "vo-drop-frame-count"),
                GetLong(native, handle, "mistimed-frame-count"),
                GetDouble(native, handle, "vsync-ratio"),
                GetDouble(native, handle, "avsync"),
                GetDouble(native, handle, "demuxer-cache-duration"),
                GetLong(native, handle, "demuxer-cache-state/bytes"),
                state.Position,
                state.Duration,
                GetDouble(native, handle, "percent-pos"),
                state.Speed,
                state.Volume,
                state.IsMuted,
                state.IsPaused,
                state.SubtitleTracks.FirstOrDefault(static t => t.IsSelected)?.Label,
                GetString(native, handle, "current-tracks/audio/title", "current-tracks/audio/lang"),
                includeTracks ? MpvTrackParser.ReadAllTracks(native, handle) : [],
                cachedMpvVersion ??= native.GetPropertyString(handle, "mpv-version"),
                cachedFfmpegVersion ??= native.GetPropertyString(handle, "ffmpeg-version"),
                "libmpv (OpenGL)");
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to query playback stats from libmpv");
            return null;
        }
    }

    private static string? GetString(ILibMpvNativeApi native, nint handle, params ReadOnlySpan<string> names)
    {
        foreach (var name in names)
        {
            var value = native.GetPropertyString(handle, name);
            if (!string.IsNullOrEmpty(value))
                return value;
        }

        return null;
    }

    private static int? GetInt(ILibMpvNativeApi native, nint handle, params ReadOnlySpan<string> names)
    {
        foreach (var name in names)
            if (int.TryParse(native.GetPropertyString(handle, name), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var parsed))
                return parsed;

        return null;
    }

    private static long? GetLong(ILibMpvNativeApi native, nint handle, params ReadOnlySpan<string> names)
    {
        foreach (var name in names)
            if (long.TryParse(native.GetPropertyString(handle, name), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var parsed))
                return parsed;

        return null;
    }

    private static double? GetDouble(ILibMpvNativeApi native, nint handle, params ReadOnlySpan<string> names)
    {
        foreach (var name in names)
            if (double.TryParse(native.GetPropertyString(handle, name), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed))
                return parsed;

        return null;
    }
}
