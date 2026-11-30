using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;

namespace SilverScreen.Infrastructure.YouTube;

internal sealed record ParsedYtDlpMedia(
    ResolvedMediaStream[] Formats,
    string? DirectUrl,
    DateTimeOffset? DirectUrlExpiry,
    YouTubeVideoDetails? Details,
    string[] AvailableQualityTracks);

/// <summary>
///     Evaluates and selects formats from yt-dlp JSON dumps (<c>--dump-single-json</c>), and provides
///     the mapping from quality preference labels to mpv/yt-dlp format strings.
/// </summary>
public static partial class YtDlpFormatSelector
{
    /// <summary>
    ///     Single source of truth mapping a quality label to the yt-dlp/mpv format selector.
    ///     Null means "Best" (leave the player default in place). Pure: no I/O.
    /// </summary>
    public static string? ToMpvFormat(string preferredQuality,
        PreferredVideoCodec preferredCodec = PreferredVideoCodec.Any)
    {
        var targetHeight = ParseTargetHeight(preferredQuality);
        var codecPrefix = BuildCodecTargetFormat(preferredCodec, targetHeight);

        if (targetHeight is null)
            return codecPrefix is null
                ? null
                : $"{codecPrefix}bestvideo+bestaudio/best";

        var baseFormat = $"bestvideo[height<={targetHeight.Value}]+bestaudio/best[height<={targetHeight.Value}]";
        return codecPrefix is not null ? $"{codecPrefix}{baseFormat}" : baseFormat;
    }

    private static string? BuildCodecTargetFormat(PreferredVideoCodec codec, int? targetHeight)
    {
        var heightCondition = targetHeight.HasValue ? $"[height<={targetHeight.Value}]" : string.Empty;

        return codec switch
        {
            PreferredVideoCodec.Av1 => $"bestvideo[vcodec^=av01]{heightCondition}+bestaudio/",
            PreferredVideoCodec.Vp9 =>
                $"bestvideo[vcodec^=vp09]{heightCondition}+bestaudio/bestvideo[vcodec^=vp9]{heightCondition}+bestaudio/",
            PreferredVideoCodec.H264 =>
                $"bestvideo[vcodec^=avc1]{heightCondition}+bestaudio/bestvideo[vcodec^=h264]{heightCondition}+bestaudio/",
            _ => null
        };
    }

    /// <summary>
    ///     Parses yt-dlp single-JSON output once into compact immutable records so raw JSON strings
    ///     do not need to be retained in memory or re-parsed on subsequent quality/track queries.
    /// </summary>
    internal static ParsedYtDlpMedia? ParsePayload(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(output);
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var details = TryParseVideoDetails(root);
            var formats = ParseFormats(root);
            string? directUrl = null;
            DateTimeOffset? directUrlExpiry = null;

            if (formats.Length == 0 &&
                root.TryGetProperty("url", out var directUrlProp) &&
                directUrlProp.ValueKind == JsonValueKind.String &&
                directUrlProp.GetString() is { } candidateUrl &&
                !string.IsNullOrWhiteSpace(candidateUrl))
            {
                directUrl = candidateUrl;
                directUrlExpiry = YouTubeMediaExpiryParser.TryExtractExpiry(candidateUrl);
            }

            var qualityTracks = ComputeAvailableQualityTracks(formats);
            return new ParsedYtDlpMedia(formats, directUrl, directUrlExpiry, details, qualityTracks);
        }
    }

    public static ResolvedMedia? SelectMedia(
        string output,
        string preferredQuality,
        YouTubeVideoDetails? details = null,
        PreferredVideoCodec preferredCodec = PreferredVideoCodec.Any)
    {
        var parsed = ParsePayload(output);
        return parsed is null
            ? null
            : SelectMedia(parsed, preferredQuality, details ?? parsed.Details, preferredCodec);
    }

    internal static ResolvedMedia? SelectMedia(
        ParsedYtDlpMedia parsed,
        string preferredQuality,
        YouTubeVideoDetails? details = null,
        PreferredVideoCodec preferredCodec = PreferredVideoCodec.Any)
    {
        ArgumentNullException.ThrowIfNull(parsed);
        var formats = parsed.Formats;

        if (formats.Length == 0)
        {
            if (string.IsNullOrWhiteSpace(parsed.DirectUrl)) return null;
            return new ResolvedMedia(
                parsed.DirectUrl,
                null,
                preferredQuality,
                parsed.DirectUrlExpiry,
                details);
        }

        var maxTargetHeight = ParseTargetHeight(preferredQuality);

        // Separate formats into muxed, video-only, audio-only without extra LINQ enumerators.
        var muxed = new List<ResolvedMediaStream>();
        var videoOnly = new List<ResolvedMediaStream>();
        var audioOnly = new List<ResolvedMediaStream>();
        foreach (var format in formats)
        {
            if (string.IsNullOrWhiteSpace(format.Url)) continue;
            if (format.HasVideo && format.HasAudio)
                muxed.Add(format);
            else if (format.HasVideo)
                videoOnly.Add(format);
            else if (format.HasAudio)
                audioOnly.Add(format);
        }

        // Prefer streams that satisfy the quality cap before relaxing the adaptive selection.
        // This avoids choosing an over-cap video-only stream when a compliant muxed stream exists.
        ResolvedMediaStream? selectedVideo = null;
        if (videoOnly.Count > 0)
            selectedVideo = SelectBestVideoStream(videoOnly, maxTargetHeight, false, preferredCodec);

        ResolvedMediaStream? selectedAudio = null;
        if (audioOnly.Count > 0)
            selectedAudio = SelectBestAudioStream(audioOnly);

        if (selectedVideo is not null && selectedAudio is not null)
        {
            var expiry = MinExpiry(GetStreamExpiry(selectedVideo), GetStreamExpiry(selectedAudio));
            return new ResolvedMedia(
                selectedVideo.Url,
                selectedAudio.Url,
                preferredQuality,
                expiry,
                details);
        }

        // A compliant muxed stream is preferable to relaxing the adaptive video selection.
        var selectedMuxed = muxed.Count > 0
            ? SelectBestVideoStream(muxed, maxTargetHeight, false, preferredCodec)
            : null;
        if (selectedMuxed is not null)
            return new ResolvedMedia(
                selectedMuxed.Url,
                null,
                preferredQuality,
                GetStreamExpiry(selectedMuxed),
                details);

        // No compliant stream is available, so relax the cap for the existing fallback behavior.
        if (videoOnly.Count > 0)
            selectedVideo = SelectBestVideoStream(videoOnly, maxTargetHeight, true, preferredCodec);

        if (selectedVideo is not null && selectedAudio is not null)
        {
            var expiry = MinExpiry(GetStreamExpiry(selectedVideo), GetStreamExpiry(selectedAudio));
            return new ResolvedMedia(
                selectedVideo.Url,
                selectedAudio.Url,
                preferredQuality,
                expiry,
                details);
        }

        if (muxed.Count > 0)
        {
            selectedMuxed = SelectBestVideoStream(muxed, maxTargetHeight, true, preferredCodec);
            if (selectedMuxed is not null)
                return new ResolvedMedia(
                    selectedMuxed.Url,
                    null,
                    preferredQuality,
                    GetStreamExpiry(selectedMuxed),
                    details);
        }

        var fallback = selectedVideo ?? (muxed.Count > 0 ? muxed[0] : formats[0]);
        if (fallback is null) return null;

        return new ResolvedMedia(
            fallback.Url,
            selectedAudio?.Url,
            preferredQuality,
            GetStreamExpiry(fallback),
            details);
    }

    public static IReadOnlyList<string> GetAvailableQualityTracks(string output)
    {
        return ParsePayload(output)?.AvailableQualityTracks ?? [];
    }

    internal static IReadOnlyList<string> GetAvailableQualityTracks(ParsedYtDlpMedia parsed)
    {
        return parsed.AvailableQualityTracks;
    }

    private static DateTimeOffset? GetStreamExpiry(ResolvedMediaStream stream)
    {
        return stream.ExpiresAt ?? YouTubeMediaExpiryParser.TryExtractExpiry(stream.Url);
    }

    private static string[] ComputeAvailableQualityTracks(ResolvedMediaStream[] formats)
    {
        if (formats.Length == 0) return [];

        var maxFpsByHeight = new Dictionary<int, int>();
        foreach (var format in formats)
        {
            if (!format.HasVideo || format.Height is not > 0) continue;
            var height = format.Height.Value;
            var fps = format.Fps ?? 0;
            if (!maxFpsByHeight.TryGetValue(height, out var existingFps) || fps > existingFps)
                maxFpsByHeight[height] = fps;
        }

        if (maxFpsByHeight.Count == 0) return [];

        var heights = maxFpsByHeight.Keys.ToArray();
        Array.Sort(heights, static (a, b) => b.CompareTo(a));

        var tracks = new string[heights.Length];
        for (var i = 0; i < heights.Length; i++)
        {
            var height = heights[i];
            var maxFps = maxFpsByHeight[height];
            tracks[i] = maxFps > 30 ? $"{height}p{maxFps}" : $"{height}p";
        }

        return tracks;
    }

    private static int? ParseTargetHeight(string? quality)
    {
        if (string.IsNullOrWhiteSpace(quality))
            return null;

        var trimmed = quality.Trim();
        if (string.Equals(trimmed, "Best", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "Auto", StringComparison.OrdinalIgnoreCase))
            return null;

        if (string.Equals(trimmed, "8k", StringComparison.OrdinalIgnoreCase)) return 4320;
        if (string.Equals(trimmed, "4k", StringComparison.OrdinalIgnoreCase)) return 2160;
        if (string.Equals(trimmed, "2k", StringComparison.OrdinalIgnoreCase)) return 1440;

        // Keep named quality heights in one place while retaining yt-dlp's broader custom
        // quality syntax below (for example, frame-rate-qualified values).
        var knownQualityHeight = VideoQualities.Parse(trimmed).GetTargetHeight();
        if (knownQualityHeight.HasValue) return knownQualityHeight;

        var match = HeightRegex().Match(trimmed);
        if (match.Success && int.TryParse(match.Groups["height"].ValueSpan, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var h))
            return h;

        var bareNumberMatch = BareNumberRegex().Match(trimmed);
        if (bareNumberMatch.Success && int.TryParse(bareNumberMatch.ValueSpan, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var bareH))
            return bareH;

        if (trimmed.Contains("8K", StringComparison.OrdinalIgnoreCase) || trimmed.Contains("4320")) return 4320;
        if (trimmed.Contains("4K", StringComparison.OrdinalIgnoreCase) || trimmed.Contains("2160")) return 2160;
        if (trimmed.Contains("2K", StringComparison.OrdinalIgnoreCase) || trimmed.Contains("1440")) return 1440;

        return null;
    }

    private static bool MatchesCodec(string? videoCodec, PreferredVideoCodec preferred)
    {
        if (string.IsNullOrWhiteSpace(videoCodec) || preferred == PreferredVideoCodec.Any)
            return false;

        return preferred switch
        {
            PreferredVideoCodec.Av1 => videoCodec.StartsWith("av01", StringComparison.OrdinalIgnoreCase) ||
                                       videoCodec.StartsWith("av1", StringComparison.OrdinalIgnoreCase),
            PreferredVideoCodec.Vp9 => videoCodec.StartsWith("vp9", StringComparison.OrdinalIgnoreCase) ||
                                       videoCodec.StartsWith("vp09", StringComparison.OrdinalIgnoreCase),
            PreferredVideoCodec.H264 => videoCodec.StartsWith("avc1", StringComparison.OrdinalIgnoreCase) ||
                                        videoCodec.StartsWith("h264", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private static ResolvedMediaStream? SelectBestVideoStream(
        List<ResolvedMediaStream> videoStreams,
        int? maxHeight,
        bool allowRelaxation = true,
        PreferredVideoCodec preferredCodec = PreferredVideoCodec.Any)
    {
        var eligible = videoStreams;
        if (maxHeight.HasValue)
        {
            var filtered = new List<ResolvedMediaStream>(videoStreams.Count);
            foreach (var v in videoStreams)
                if (v.Height.HasValue && v.Height.Value <= maxHeight.Value)
                    filtered.Add(v);
            eligible = filtered;
        }

        // If nothing matches the <= maxHeight constraint (e.g. video only has higher or unstated height), fallback to all videoStreams
        if (eligible.Count == 0)
        {
            if (!allowRelaxation) return null;
            eligible = videoStreams;
        }

        ResolvedMediaStream? best = null;
        var bestCodecMatch = -1;
        var bestHeight = int.MinValue;
        var bestFps = int.MinValue;
        var bestBitrate = double.NegativeInfinity;

        foreach (var candidate in eligible)
        {
            var codecMatch = MatchesCodec(candidate.VideoCodec, preferredCodec) ? 1 : 0;
            var height = candidate.Height ?? 0;
            var fps = candidate.Fps ?? 0;
            var bitrate = candidate.Bitrate ?? 0;

            if (best is null ||
                codecMatch > bestCodecMatch ||
                (codecMatch == bestCodecMatch && (height > bestHeight ||
                                                  (height == bestHeight && (fps > bestFps ||
                                                                            (fps == bestFps &&
                                                                             bitrate > bestBitrate))))))
            {
                best = candidate;
                bestCodecMatch = codecMatch;
                bestHeight = height;
                bestFps = fps;
                bestBitrate = bitrate;
            }
        }

        return best;
    }

    private static ResolvedMediaStream? SelectBestAudioStream(List<ResolvedMediaStream> audioStreams)
    {
        ResolvedMediaStream? best = null;
        var bestBitrate = double.NegativeInfinity;
        foreach (var candidate in audioStreams)
        {
            var bitrate = candidate.Bitrate ?? 0;
            if (best is null || bitrate > bestBitrate)
            {
                best = candidate;
                bestBitrate = bitrate;
            }
        }

        return best;
    }

    private static ResolvedMediaStream[] ParseFormats(JsonElement root)
    {
        if (!root.TryGetProperty("formats", out var formatsProp) || formatsProp.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<ResolvedMediaStream>(formatsProp.GetArrayLength());

        foreach (var format in formatsProp.EnumerateArray())
        {
            if (format.ValueKind != JsonValueKind.Object) continue;

            var url = GetString(format, "url") ?? GetString(format, "manifest_url") ?? string.Empty;

            // Skip DRM or storyboards (mhtml, etc.)
            if (format.TryGetProperty("has_drm", out var hasDrm) && hasDrm.ValueKind == JsonValueKind.True &&
                hasDrm.GetBoolean())
                continue;

            var formatNote = GetString(format, "format_note");
            if (string.Equals(formatNote, "storyboard", StringComparison.OrdinalIgnoreCase))
                continue;

            var protocol = GetString(format, "protocol");
            if (string.Equals(protocol, "mhtml", StringComparison.OrdinalIgnoreCase))
                continue;

            var vcodec = GetString(format, "vcodec");
            var acodec = GetString(format, "acodec");

            var hasVideo = !string.IsNullOrWhiteSpace(vcodec) &&
                           !string.Equals(vcodec, "none", StringComparison.OrdinalIgnoreCase);
            var hasAudio = !string.IsNullOrWhiteSpace(acodec) &&
                           !string.Equals(acodec, "none", StringComparison.OrdinalIgnoreCase);

            // If neither hasVideo nor hasAudio is indicated by codec, check height / abr
            var height = GetInt(format, "height");
            var width = GetInt(format, "width");
            var fps = GetInt(format, "fps");
            var tbr = GetDouble(format, "tbr") ?? GetDouble(format, "vbr") ?? GetDouble(format, "abr");

            if (!hasVideo && height is > 0)
                hasVideo = true;

            if (!hasVideo && !hasAudio)
            {
                // Unspecified, check ext
                var ext = GetString(format, "ext");
                switch (ext)
                {
                    case "mp4" or "webm" or "mkv":
                        hasVideo = true;
                        break;
                    case "m4a" or "opus" or "mp3" or "webm_audio":
                        hasAudio = true;
                        break;
                }
            }

            var formatId = GetString(format, "format_id");
            var expiresAt = string.IsNullOrWhiteSpace(url)
                ? null
                : YouTubeMediaExpiryParser.TryExtractExpiry(url);

            list.Add(new ResolvedMediaStream(
                url,
                formatId,
                height,
                width,
                fps,
                vcodec,
                acodec,
                tbr,
                hasVideo,
                hasAudio,
                expiresAt));
        }

        return [.. list];
    }

    private static YouTubeVideoDetails? TryParseVideoDetails(JsonElement root)
    {
        var title = GetString(root, "title") ?? GetString(root, "fulltitle");
        if (string.IsNullOrWhiteSpace(title))
            return null;

        var channel = GetString(root, "channel") ?? GetString(root, "uploader") ?? GetString(root, "uploader_id");
        if (string.IsNullOrWhiteSpace(channel))
            return null;

        var description = GetString(root, "description");

        long? viewCount = null;
        if (root.TryGetProperty("view_count", out var viewProp))
            viewCount = viewProp.ValueKind switch
            {
                JsonValueKind.Number when viewProp.TryGetInt64(out var vc) => vc,
                JsonValueKind.String when long.TryParse(viewProp.GetString(), out var parsedVc) => parsedVc,
                _ => viewCount
            };

        DateTimeOffset? publishedAt = null;
        if (root.TryGetProperty("timestamp", out var tsProp) &&
            tsProp.ValueKind == JsonValueKind.Number &&
            tsProp.TryGetInt64(out var ts))
            publishedAt = DateTimeOffset.FromUnixTimeSeconds(ts);
        else if (root.TryGetProperty("release_timestamp", out var rtsProp) &&
                 rtsProp.ValueKind == JsonValueKind.Number &&
                 rtsProp.TryGetInt64(out var rts))
            publishedAt = DateTimeOffset.FromUnixTimeSeconds(rts);
        else if (root.TryGetProperty("upload_date", out var udProp) &&
                 udProp.ValueKind == JsonValueKind.String &&
                 udProp.GetString() is { Length: 8 } ud &&
                 DateTimeOffset.TryParseExact(ud, "yyyyMMdd", CultureInfo.InvariantCulture,
                     DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
            publishedAt = dto;

        return new YouTubeVideoDetails(
            description,
            viewCount,
            publishedAt,
            title,
            channel);
    }

    private static string? GetString(JsonElement element, string propertyName)
    {
        if (element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String)
            return prop.GetString();
        return null;
    }

    private static int? GetInt(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var prop)) return null;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var num)) return num;
        if (prop.ValueKind == JsonValueKind.String && int.TryParse(prop.GetString(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var strNum)) return strNum;
        return null;
    }

    private static double? GetDouble(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var prop)) return null;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var num)) return num;
        if (prop.ValueKind == JsonValueKind.String && double.TryParse(prop.GetString(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var strNum)) return strNum;
        return null;
    }

    private static DateTimeOffset? MinExpiry(DateTimeOffset? a, DateTimeOffset? b)
    {
        if (a is null) return b;
        if (b is null) return a;
        return a < b ? a : b;
    }

    [GeneratedRegex(@"(?<height>\d{2,4})p", RegexOptions.IgnoreCase, "en-US")]
    private static partial Regex HeightRegex();

    [GeneratedRegex(@"^\d{2,4}$")]
    private static partial Regex BareNumberRegex();
}
