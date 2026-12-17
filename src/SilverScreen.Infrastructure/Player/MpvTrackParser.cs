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
        var trackListJson = native.GetPropertyString(handle, "track-list");
        if (string.IsNullOrWhiteSpace(trackListJson))
            return ReadSubtitleTracksLegacy(native, handle);

        try
        {
            using var doc = JsonDocument.Parse(trackListJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                var selectedTrackId = ParseLong(native.GetPropertyString(handle, "sid")) ?? 0;
                var tracks = new List<MpvSubtitleTrack>();

                foreach (var element in doc.RootElement.EnumerateArray())
                {
                    var type = GetJsonString(element, "type");
                    if (!string.Equals(type, "sub", StringComparison.Ordinal) ||
                        !element.TryGetProperty("id", out var idProp) ||
                        !idProp.TryGetInt64(out var trackId))
                        continue;

                    var title = GetJsonString(element, "title") ?? GetMetadataString(element, "title");
                    var language = GetJsonString(element, "lang") ?? GetMetadataString(element, "language");
                    var isSelected = GetJsonBool(element, "selected") || trackId == selectedTrackId;
                    var label = FormatSubtitleLabel(title, language, trackId);

                    tracks.Add(new MpvSubtitleTrack(
                        trackId,
                        language ?? label,
                        label,
                        isSelected));
                }

                return tracks;
            }
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to parse subtitle track-list JSON from libmpv");
        }

        return ReadSubtitleTracksLegacy(native, handle);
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
            return ReadAllTracksLegacy(native, handle);

        try
        {
            using var doc = JsonDocument.Parse(trackListJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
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
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to parse track-list JSON from libmpv");
        }

        return ReadAllTracksLegacy(native, handle);
    }

    public static MpvSubtitleTrack[] WithSelectedSubtitle(
        IReadOnlyList<MpvSubtitleTrack> tracks,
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

    private static List<MpvSubtitleTrack> ReadSubtitleTracksLegacy(ILibMpvNativeApi native, nint handle)
    {
        var trackCount = ParseInt(native.GetPropertyString(handle, "track-list/count")) ?? 0;
        if (trackCount <= 0)
            return [];

        var selectedTrackId = ParseLong(native.GetPropertyString(handle, "sid")) ?? 0;
        var tracks = new List<MpvSubtitleTrack>();
        for (var i = 0; i < trackCount; i++)
        {
            var prefix = $"track-list/{i}";
            if (!string.Equals(native.GetPropertyString(handle, $"{prefix}/type"), "sub", StringComparison.Ordinal))
                continue;

            var trackId = ParseLong(native.GetPropertyString(handle, $"{prefix}/id"));
            if (trackId is null)
                continue;

            var title = native.GetPropertyString(handle, $"{prefix}/title");
            var language = native.GetPropertyString(handle, $"{prefix}/lang");
            var label = FormatSubtitleLabel(title, language, trackId.Value);
            tracks.Add(new MpvSubtitleTrack(trackId.Value, language ?? label, label, trackId.Value == selectedTrackId));
        }

        return tracks;
    }

    private static List<PlaybackStatsTrack> ReadAllTracksLegacy(ILibMpvNativeApi native, nint handle)
    {
        var trackCount = ParseInt(native.GetPropertyString(handle, "track-list/count")) ?? 0;
        if (trackCount <= 0)
            return [];

        var tracks = new List<PlaybackStatsTrack>(trackCount);
        for (var i = 0; i < trackCount; i++)
        {
            var prefix = $"track-list/{i}";
            var id = ParseLong(native.GetPropertyString(handle, $"{prefix}/id"));
            if (id is null)
                continue;

            tracks.Add(new PlaybackStatsTrack(
                id.Value,
                native.GetPropertyString(handle, $"{prefix}/type") ?? "unknown",
                native.GetPropertyString(handle, $"{prefix}/title"),
                native.GetPropertyString(handle, $"{prefix}/lang"),
                native.GetPropertyString(handle, $"{prefix}/codec"),
                ParseInt(native.GetPropertyString(handle, $"{prefix}/demux-w")),
                ParseInt(native.GetPropertyString(handle, $"{prefix}/demux-h")),
                ParseDouble(native.GetPropertyString(handle, $"{prefix}/demux-fps")),
                ParseInt(native.GetPropertyString(handle, $"{prefix}/demux-samplerate")),
                native.GetPropertyString(handle, $"{prefix}/demux-channels"),
                ParseDouble(native.GetPropertyString(handle, $"{prefix}/demux-bitrate")),
                string.Equals(native.GetPropertyString(handle, $"{prefix}/selected"), "yes",
                    StringComparison.OrdinalIgnoreCase),
                string.Equals(native.GetPropertyString(handle, $"{prefix}/default"), "yes",
                    StringComparison.OrdinalIgnoreCase)));
        }

        return tracks;
    }

    private static string FormatSubtitleLabel(string? title, string? language, long trackId)
    {
        if (string.IsNullOrWhiteSpace(title))
            return string.IsNullOrWhiteSpace(language) ? $"Subtitle {trackId}" : language;

        if (string.IsNullOrWhiteSpace(language) ||
            string.Equals(title, language, StringComparison.OrdinalIgnoreCase))
            return title;

        return $"{title} ({language})";
    }

    private static string? GetJsonString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var prop) ? prop.GetString() : null;
    }

    private static string? GetMetadataString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty("metadata", out var meta) &&
               meta.TryGetProperty(propertyName, out var prop)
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
