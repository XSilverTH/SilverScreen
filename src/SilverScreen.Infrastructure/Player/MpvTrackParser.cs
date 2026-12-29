using System.Globalization;
using System.Text.Json;
using Serilog;
using SilverScreen.Core.Player;

namespace SilverScreen.Infrastructure.Player;

public static class MpvTrackParser
{
    private static readonly ILogger Logger = Log.ForContext(typeof(MpvTrackParser));

    internal static List<MpvSubtitleTrack> ReadSubtitleTracks(ILibMpvNativeApi native, nint handle)
    {
        var selectedTrackId = ParseLong(native.GetPropertyString(handle, "sid")) ?? 0;
        var allTracks = ReadAllTracks(native, handle);
        var tracks = new List<MpvSubtitleTrack>();
        foreach (var track in allTracks)
        {
            if (!string.Equals(track.Type, "sub", StringComparison.Ordinal))
                continue;

            var label = FormatSubtitleLabel(track.Title, track.Language, track.Id);
            tracks.Add(new MpvSubtitleTrack(
                track.Id,
                track.Language ?? label,
                label,
                track.IsSelected || track.Id == selectedTrackId));
        }

        return tracks;
    }

    internal static List<MpvAudioTrack> ReadAudioTracks(ILibMpvNativeApi native, nint handle)
    {
        var selectedTrackId = ParseLong(native.GetPropertyString(handle, "aid")) ?? 0;
        var allTracks = ReadAllTracks(native, handle);
        var tracks = new List<MpvAudioTrack>();
        foreach (var track in allTracks)
        {
            if (!string.Equals(track.Type, "audio", StringComparison.Ordinal))
                continue;

            var label = FormatAudioLabel(track.Title, track.Language, track.Id);
            var language = track.Language ?? string.Empty;
            tracks.Add(new MpvAudioTrack(
                track.Id,
                string.IsNullOrWhiteSpace(language) ? track.Id.ToString(CultureInfo.InvariantCulture) : language,
                language,
                label,
                track.IsSelected || track.Id == selectedTrackId,
                track.IsDefault));
        }

        return tracks;
    }

    internal static List<MpvChapter> ReadChapters(ILibMpvNativeApi native, nint handle)
    {
        var chapterCount = ParseInt(native.GetPropertyString(handle, "chapter-list/count")) ?? 0;
        if (chapterCount <= 0)
            return [];

        var chapters = new List<MpvChapter>(chapterCount);
        for (var i = 0; i < chapterCount; i++)
        {
            var prefix = $"chapter-list/{i}";
            var seconds = ParseDouble(native.GetPropertyString(handle, $"{prefix}/time"));
            if (seconds is null or < 0)
                continue;

            var title = native.GetPropertyString(handle, $"{prefix}/title");
            chapters.Add(new MpvChapter(
                TimeSpan.FromSeconds(seconds.Value),
                string.IsNullOrWhiteSpace(title) ? $"Chapter {i + 1}" : title));
        }

        return chapters;
    }

    internal static List<PlaybackStatsTrack> ReadAllTracks(ILibMpvNativeApi native, nint handle)
    {
        var trackListJson = native.GetPropertyString(handle, "track-list");
        if (string.IsNullOrWhiteSpace(trackListJson))
            return [];

        try
        {
            using var doc = JsonDocument.Parse(trackListJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return [];

            var tracks = new List<PlaybackStatsTrack>(doc.RootElement.GetArrayLength());
            foreach (var element in doc.RootElement.EnumerateArray())
            {
                if (!element.TryGetProperty("id", out var idProp) || !idProp.TryGetInt64(out var id))
                    continue;

                tracks.Add(new PlaybackStatsTrack(
                    id,
                    GetJsonString(element, "type") ?? "unknown",
                    GetJsonString(element, "title") ?? GetMetadataString(element, "title"),
                    GetJsonString(element, "lang") ?? GetMetadataString(element, "language"),
                    GetJsonString(element, "codec"),
                    GetJsonInt(element, "demux-w"),
                    GetJsonInt(element, "demux-h"),
                    GetJsonDouble(element, "demux-fps"),
                    GetJsonInt(element, "demux-samplerate"),
                    GetJsonString(element, "demux-channels"),
                    GetJsonDouble(element, "demux-bitrate"),
                    GetJsonBool(element, "selected"),
                    GetJsonBool(element, "default")));
            }

            return tracks;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to parse track-list JSON from libmpv");
            return [];
        }
    }

    internal static PlaybackStats? ReadStats(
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
                GetParsed(native, handle, ParseLong, "file-size"),
                videoCodec,
                GetString(native, handle, "video-decoder-name") ?? videoCodec,
                GetString(native, handle, "hwdec-current", "hwdec-active"),
                GetParsed(native, handle, ParseInt, "video-params/w"),
                GetParsed(native, handle, ParseInt, "video-params/h"),
                GetParsed(native, handle, ParseInt, "dwidth", "video-params/dw"),
                GetParsed(native, handle, ParseInt, "dheight", "video-params/dh"),
                GetParsed(native, handle, ParseDouble, "video-params/aspect"),
                GetParsed(native, handle, ParseDouble, "container-fps"),
                GetParsed(native, handle, ParseDouble, "estimated-vf-fps"),
                GetParsed(native, handle, ParseDouble, "video-bitrate"),
                GetString(native, handle, "video-params/pixelformat"),
                GetString(native, handle, "video-params/colormatrix"),
                GetString(native, handle, "video-params/colorlevels"),
                GetString(native, handle, "video-params/primaries"),
                GetString(native, handle, "video-params/gamma"),
                audioCodec,
                GetString(native, handle, "audio-decoder-name") ?? audioCodec,
                GetParsed(native, handle, ParseInt, "audio-params/samplerate"),
                GetParsed(native, handle, ParseInt, "audio-params/channel-count"),
                GetString(native, handle, "audio-params/channels"),
                GetString(native, handle, "audio-params/format"),
                GetParsed(native, handle, ParseDouble, "audio-bitrate"),
                GetParsed(native, handle, ParseLong, "frame-drop-count", "decoder-frame-drop-count"),
                GetParsed(native, handle, ParseLong, "vo-drop-frame-count"),
                GetParsed(native, handle, ParseLong, "mistimed-frame-count"),
                GetParsed(native, handle, ParseDouble, "vsync-ratio"),
                GetParsed(native, handle, ParseDouble, "avsync"),
                GetParsed(native, handle, ParseDouble, "demuxer-cache-duration"),
                GetParsed(native, handle, ParseLong, "demuxer-cache-state/bytes"),
                state.Position,
                state.Duration,
                GetParsed(native, handle, ParseDouble, "percent-pos"),
                state.Speed,
                state.Volume,
                state.IsMuted,
                state.IsPaused,
                state.SubtitleTracks.FirstOrDefault(static t => t.IsSelected)?.Label,
                state.AudioTracks.FirstOrDefault(static t => t.IsSelected)?.Label ??
                GetString(native, handle, "current-tracks/audio/title", "current-tracks/audio/lang"),
                includeTracks ? ReadAllTracks(native, handle) : [],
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

    public static MpvSubtitleTrack[] WithSelectedSubtitle(
        IReadOnlyList<MpvSubtitleTrack> tracks,
        long selectedTrackId)
    {
        return [.. tracks.Select(track => track with { IsSelected = track.Id == selectedTrackId })];
    }

    public static MpvAudioTrack[] WithSelectedAudio(
        IReadOnlyList<MpvAudioTrack> tracks,
        long selectedTrackId)
    {
        return [.. tracks.Select(track => track with { IsSelected = track.Id == selectedTrackId })];
    }

    public static int FindPreferredSubtitleIndex(
        IReadOnlyList<ResolvedSubtitleTrack> subtitles,
        string? preferredLanguage)
    {
        if (subtitles.Count == 0 || string.IsNullOrWhiteSpace(preferredLanguage))
            return -1;

        var trimmed = preferredLanguage.Trim();
        for (var i = 0; i < subtitles.Count; i++)
            if (!subtitles[i].IsAutoGenerated && SubtitleLanguageMatches(subtitles[i].LanguageCode, trimmed))
                return i;

        for (var i = 0; i < subtitles.Count; i++)
            if (SubtitleLanguageMatches(subtitles[i].LanguageCode, trimmed))
                return i;

        return -1;
    }

    public static bool SubtitleLanguageMatches(string? language, string preferredLanguage)
    {
        if (string.IsNullOrWhiteSpace(language) || string.IsNullOrWhiteSpace(preferredLanguage))
            return false;
        if (string.Equals(language, preferredLanguage, StringComparison.OrdinalIgnoreCase))
            return true;

        var langSep = language.IndexOfAny(['-', '_']);
        var prefSep = preferredLanguage.IndexOfAny(['-', '_']);
        return language.AsSpan(0, langSep < 0 ? language.Length : langSep)
            .Equals(preferredLanguage.AsSpan(0, prefSep < 0 ? preferredLanguage.Length : prefSep),
                StringComparison.OrdinalIgnoreCase);
    }

    internal static string FormatSubtitleLabel(string? title, string? language, long trackId)
    {
        if (string.IsNullOrWhiteSpace(title))
            return string.IsNullOrWhiteSpace(language) ? $"Subtitle {trackId}" : language;

        return string.IsNullOrWhiteSpace(language) ||
               string.Equals(title, language, StringComparison.OrdinalIgnoreCase)
            ? title
            : $"{title} ({language})";
    }

    internal static string FormatAudioLabel(string? title, string? language, long trackId)
    {
        if (string.IsNullOrWhiteSpace(title))
            return string.IsNullOrWhiteSpace(language) ? $"Audio {trackId}" : language;

        return string.IsNullOrWhiteSpace(language) ||
               string.Equals(title, language, StringComparison.OrdinalIgnoreCase)
            ? title
            : $"{title} ({language})";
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

    private static T? GetParsed<T>(
        ILibMpvNativeApi native,
        nint handle,
        Func<string?, T?> parser,
        params ReadOnlySpan<string> names) where T : struct
    {
        foreach (var name in names)
            if (parser(native.GetPropertyString(handle, name)) is { } parsed)
                return parsed;
        return null;
    }

    private static string? GetJsonString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var prop) ? prop.GetString() : null;
    }

    private static string? GetMetadataString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty("metadata", out var meta) && meta.TryGetProperty(propertyName, out var prop)
            ? prop.GetString()
            : null;
    }

    private static int? GetJsonInt(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var prop) && prop.TryGetInt32(out var val) ? val : null;
    }

    private static double? GetJsonDouble(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var prop) && prop.TryGetDouble(out var val) &&
               double.IsFinite(val)
            ? val
            : null;
    }

    private static bool GetJsonBool(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var prop) &&
               (prop.ValueKind == JsonValueKind.True ||
                (prop.ValueKind == JsonValueKind.String &&
                 string.Equals(prop.GetString(), "yes", StringComparison.OrdinalIgnoreCase)));
    }

    private static int? ParseInt(string? value)
    {
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }

    private static long? ParseLong(string? value)
    {
        return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }

    private static double? ParseDouble(string? value)
    {
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
               double.IsFinite(parsed)
            ? parsed
            : null;
    }
}