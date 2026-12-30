using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using YoutubeAPI.Models.Streams;

namespace SilverScreen.Infrastructure.YouTube;

/// <summary>
///     Selects optimal video/audio, muxed, or live HLS/DASH streams and computes available quality tracks
///     from a native <see cref="StreamManifest" />.
/// </summary>
public static class YouTubeStreamSelector
{
    /// <summary>Computes distinct available quality track labels ordered from highest to lowest resolution.</summary>
    public static IReadOnlyList<string> GetAvailableQualityTracks(StreamManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        var maxFpsByHeight = new Dictionary<int, int>();
        foreach (var stream in manifest.GetAllVideoStreams())
        {
            if (string.IsNullOrWhiteSpace(stream.Url) || stream.Height is not > 0)
                continue;

            var height = stream.Height.Value;
            var fps = stream.Framerate ?? 0;
            if (!maxFpsByHeight.TryGetValue(height, out var existingFps) || fps > existingFps)
                maxFpsByHeight[height] = fps;
        }

        if (maxFpsByHeight.Count == 0)
            return [];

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

    public static AvailableVideoTracks GetAvailableTracks(StreamManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var qualities = GetAvailableQualityTracks(manifest);
        var audioOnly = FilterValidStreams(manifest.AudioOnlyStreams);
        var audioTracks = BuildResolvedAudioTracks(audioOnly);
        var subtitles = MapSubtitles(manifest.ClosedCaptions);
        return new AvailableVideoTracks(qualities, audioTracks, subtitles);
    }

    internal static VideoStreamInfo? SelectVideoStreamForDownload(
        StreamManifest manifest,
        int? maxTargetHeight,
        PreferredVideoCodec preferredCodec)
    {
        var videoOnly = FilterValidStreams(manifest.VideoOnlyStreams);
        if (videoOnly.Count == 0)
            return null;

        return SelectBestVideoStream(videoOnly, maxTargetHeight, false, preferredCodec)
               ?? SelectBestVideoStream(videoOnly, maxTargetHeight, true, preferredCodec);
    }

    internal static AudioStreamInfo? SelectAudioStreamForDownload(
        StreamManifest manifest,
        string? preferredAudioTrack = null)
    {
        var audioOnly = FilterValidStreams(manifest.AudioOnlyStreams);
        return audioOnly.Count > 0 ? SelectBestAudioStream(audioOnly, preferredAudioTrack) : null;
    }

    public static ResolvedMedia? SelectMedia(
        StreamManifest manifest,
        string? preferredQuality = null,
        PreferredVideoCodec preferredCodec = PreferredVideoCodec.Any,
        YouTubeVideoDetails? details = null,
        string? preferredAudioTrack = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        var normalizedQuality = string.IsNullOrWhiteSpace(preferredQuality)
            ? AppPreferences.DefaultVideoQuality.ToPersistedString()
            : preferredQuality.Trim();
        var subtitles = MapSubtitles(manifest.ClosedCaptions);

        var hasBroadcastOnlyAdaptive =
            !string.IsNullOrWhiteSpace(manifest.HlsManifestUrl) &&
            (manifest.VideoOnlyStreams.Any(static s =>
                 s.Url.Contains("source=yt_live_broadcast", StringComparison.OrdinalIgnoreCase)) ||
             (manifest.VideoOnlyStreams.Count == 0 && manifest.MuxedStreams.Count == 0));

        if (manifest.IsLive || hasBroadcastOnlyAdaptive)
        {
            var liveUrl = !string.IsNullOrWhiteSpace(manifest.HlsManifestUrl)
                ? manifest.HlsManifestUrl
                : manifest.DashManifestUrl;
            if (!string.IsNullOrWhiteSpace(liveUrl))
                return BuildResult(liveUrl, null, normalizedQuality, manifest, details, subtitles, [], manifest.IsLive);
        }

        var maxTargetHeight = VideoQualities.ParseTargetHeight(normalizedQuality);
        var videoOnly = FilterValidStreams(manifest.VideoOnlyStreams);
        var audioOnly = FilterValidStreams(manifest.AudioOnlyStreams);
        var muxed = FilterValidStreams(manifest.MuxedStreams);

        var audioTracks = BuildResolvedAudioTracks(audioOnly);
        var selectedAudio = audioOnly.Count > 0
            ? SelectBestAudioStream(audioOnly, preferredAudioTrack)
            : null;

        // Prefer adaptive streams that satisfy the quality cap before relaxing to over-cap adaptive streams.
        if (videoOnly.Count > 0 && selectedAudio is not null)
        {
            var compliantVideo = SelectBestVideoStream(videoOnly, maxTargetHeight, false, preferredCodec);
            if (compliantVideo is not null)
                return BuildResult(compliantVideo.Url, selectedAudio.Url, normalizedQuality, manifest, details,
                    subtitles, audioTracks);
        }

        if (muxed.Count > 0)
        {
            var compliantMuxed = SelectBestMuxedStream(muxed, maxTargetHeight, false, preferredCodec);
            if (compliantMuxed is not null)
                return BuildResult(compliantMuxed.Url, null, normalizedQuality, manifest, details, subtitles, []);
        }

        VideoStreamInfo? fallbackVideo = null;
        if (videoOnly.Count > 0)
        {
            fallbackVideo = SelectBestVideoStream(videoOnly, maxTargetHeight, true, preferredCodec);
            if (fallbackVideo is not null && selectedAudio is not null)
                return BuildResult(fallbackVideo.Url, selectedAudio.Url, normalizedQuality, manifest, details,
                    subtitles, audioTracks);
        }

        if (muxed.Count > 0)
        {
            var fallbackMuxed = SelectBestMuxedStream(muxed, maxTargetHeight, true, preferredCodec);
            if (fallbackMuxed is not null)
                return BuildResult(fallbackMuxed.Url, null, normalizedQuality, manifest, details, subtitles, []);
        }

        if (fallbackVideo is not null)
            return BuildResult(fallbackVideo.Url, null, normalizedQuality, manifest, details, subtitles, []);

        var manifestFallbackUrl = !string.IsNullOrWhiteSpace(manifest.HlsManifestUrl)
            ? manifest.HlsManifestUrl
            : manifest.DashManifestUrl;
        return string.IsNullOrWhiteSpace(manifestFallbackUrl)
            ? null
            : BuildResult(manifestFallbackUrl, null, normalizedQuality, manifest, details, subtitles, []);
    }

    private static ResolvedMedia BuildResult(
        string videoUrl,
        string? audioUrl,
        string quality,
        StreamManifest manifest,
        YouTubeVideoDetails? details,
        IReadOnlyList<ResolvedSubtitleTrack> subtitles,
        IReadOnlyList<ResolvedAudioTrack> audioTracks,
        bool? isLive = null)
    {
        var expiry = audioUrl is not null
            ? MinExpiry(GetStreamExpiry(videoUrl, manifest.ExpiresAt), GetStreamExpiry(audioUrl, manifest.ExpiresAt))
            : GetStreamExpiry(videoUrl, manifest.ExpiresAt);
        return new ResolvedMedia(
            videoUrl,
            audioUrl,
            quality,
            expiry,
            details,
            isLive ?? manifest.IsLive,
            manifest.UserAgent,
            subtitles,
            manifest.AvailableAt,
            audioTracks)
        {
            ClientProfile = manifest.ClientProfile,
            UsedExperimentalFastStartup = manifest.UsedExperimentalFastStartup
        };
    }

    private static List<T> FilterValidStreams<T>(IReadOnlyList<T> streams) where T : IStreamInfo
    {
        return [.. streams.Where(static stream => !string.IsNullOrWhiteSpace(stream.Url))];
    }

    private static List<ResolvedSubtitleTrack> MapSubtitles(IReadOnlyList<ClosedCaptionTrack> captions)
    {
        return captions.Count == 0
            ? []
            :
            [
                .. captions
                    .Where(static track => !string.IsNullOrWhiteSpace(track.Url))
                    .Select(static track => new ResolvedSubtitleTrack(
                        track.Url,
                        track.LanguageCode,
                        track.DisplayName,
                        track.IsAutoGenerated))
            ];
    }

    private static T? SelectBestVideoStream<T>(
        List<T> videoStreams,
        int? maxHeight,
        bool allowRelaxation,
        PreferredVideoCodec preferredCodec) where T : class, IVideoStreamInfo
    {
        var eligible = maxHeight.HasValue
            ? [.. videoStreams.Where(s => s.Height.HasValue && s.Height.Value <= maxHeight.Value)]
            : videoStreams;

        if (eligible.Count == 0)
        {
            if (!allowRelaxation)
                return null;
            eligible = videoStreams;
        }

        return eligible.MaxBy(candidate => (
            CodecMatch: preferredCodec != PreferredVideoCodec.Any &&
                        preferredCodec.MatchesStreamCodec(candidate.VideoCodec ?? candidate.Codecs)
                ? 1
                : 0,
            Height: candidate.Height ?? 0,
            Fps: candidate.Framerate ?? 0,
            candidate.Bitrate));
    }

    private static MuxedStreamInfo? SelectBestMuxedStream(
        List<MuxedStreamInfo> muxedStreams,
        int? maxHeight,
        bool allowRelaxation,
        PreferredVideoCodec preferredCodec)
    {
        var defaultOnly = muxedStreams.Where(static stream => stream.IsDefault).ToList();
        return SelectBestVideoStream(defaultOnly.Count > 0 ? defaultOnly : muxedStreams, maxHeight, allowRelaxation,
            preferredCodec);
    }

    private static List<ResolvedAudioTrack> BuildResolvedAudioTracks(List<AudioStreamInfo> audioStreams)
    {
        if (audioStreams.Count == 0)
            return [];

        var bestByTrackKey = new Dictionary<string, AudioStreamInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var stream in audioStreams)
        {
            var key = GetAudioTrackKey(stream);
            if (!bestByTrackKey.TryGetValue(key, out var existing) ||
                CompareAudioQuality(stream, existing) > 0)
                bestByTrackKey[key] = stream;
        }

        if (bestByTrackKey.Count == 0)
            return [];

        var tracks = new List<ResolvedAudioTrack>(bestByTrackKey.Count);
        foreach (var (key, stream) in bestByTrackKey)
        {
            var language = stream.AudioLanguage ?? string.Empty;
            var displayName = !string.IsNullOrWhiteSpace(stream.AudioTrackDisplayName)
                ? stream.AudioTrackDisplayName.Trim()
                : !string.IsNullOrWhiteSpace(language)
                    ? language
                    : "Default";
            tracks.Add(new ResolvedAudioTrack(
                stream.Url,
                key,
                language,
                displayName,
                stream.IsDefault,
                stream.IsAutoDubbed));
        }

        tracks.Sort(static (a, b) =>
        {
            var nameCmp = StringComparer.CurrentCultureIgnoreCase.Compare(a.DisplayName, b.DisplayName);
            return nameCmp != 0
                ? nameCmp
                : StringComparer.OrdinalIgnoreCase.Compare(a.TrackId, b.TrackId);
        });

        return tracks;
    }

    private static AudioStreamInfo? SelectBestAudioStream(
        List<AudioStreamInfo> audioStreams,
        string? preferredAudioTrack = null)
    {
        if (string.IsNullOrWhiteSpace(preferredAudioTrack))
            return audioStreams.MaxBy(static candidate =>
            {
                var quality = GetAudioQualityRank(candidate);
                return (
                    IsDefault: candidate.IsDefault ? 1 : 0,
                    IsOriginalOrHuman: !candidate.IsAutoDubbed ? 1 : 0,
                    quality.IsItag251,
                    quality.IsOpus,
                    quality.Bitrate);
            });

        var trimmed = preferredAudioTrack.Trim();
        var exactTrackMatches = audioStreams
            .Where(s => string.Equals(GetAudioTrackKey(s), trimmed, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (exactTrackMatches.Count > 0)
            return SelectHighestQualityAudio(exactTrackMatches);

        var languageMatches = audioStreams
            .Where(s => AudioLanguageMatches(s.AudioLanguage, trimmed))
            .ToList();
        if (languageMatches.Count > 0)
        {
            var nonAutoDubbed = languageMatches.Where(static s => !s.IsAutoDubbed).ToList();
            return SelectHighestQualityAudio(nonAutoDubbed.Count > 0 ? nonAutoDubbed : languageMatches);
        }

        return audioStreams.MaxBy(static candidate =>
        {
            var quality = GetAudioQualityRank(candidate);
            return (
                IsDefault: candidate.IsDefault ? 1 : 0,
                IsOriginalOrHuman: !candidate.IsAutoDubbed ? 1 : 0,
                quality.IsItag251,
                quality.IsOpus,
                quality.Bitrate);
        });
    }

    private static AudioStreamInfo? SelectHighestQualityAudio(List<AudioStreamInfo> candidates)
    {
        return candidates.MaxBy(GetAudioQualityRank);
    }

    private static int CompareAudioQuality(AudioStreamInfo left, AudioStreamInfo right)
    {
        return Comparer<(int IsItag251, int IsOpus, long Bitrate)>.Default.Compare(
            GetAudioQualityRank(left), GetAudioQualityRank(right));
    }

    private static (int IsItag251, int IsOpus, long Bitrate) GetAudioQualityRank(AudioStreamInfo candidate)
    {
        var codecText = candidate.AudioCodec ?? candidate.Codecs;
        return (
            IsItag251: candidate.Itag == 251 ? 1 : 0,
            IsOpus: !string.IsNullOrWhiteSpace(codecText) &&
                    codecText.Contains("opus", StringComparison.OrdinalIgnoreCase)
                ? 1
                : 0,
            candidate.Bitrate);
    }

    private static string GetAudioTrackKey(AudioStreamInfo stream)
    {
        if (!string.IsNullOrWhiteSpace(stream.AudioTrackId))
            return stream.AudioTrackId.Trim();
        if (!string.IsNullOrWhiteSpace(stream.AudioLanguage))
            return stream.AudioLanguage.Trim();
        return !string.IsNullOrWhiteSpace(stream.AudioTrackDisplayName)
            ? stream.AudioTrackDisplayName.Trim()
            : string.Empty;
    }

    private static bool AudioLanguageMatches(string? language, string preferredLanguage)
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

    private static DateTimeOffset? GetStreamExpiry(string? url, DateTimeOffset? manifestExpiry)
    {
        return YouTubeMediaExpiryParser.TryExtractExpiry(url) ?? manifestExpiry;
    }

    private static DateTimeOffset? MinExpiry(DateTimeOffset? a, DateTimeOffset? b)
    {
        return a is null ? b : b is null ? a : a < b ? a : b;
    }
}