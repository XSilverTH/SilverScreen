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

    public static ResolvedMedia? SelectMedia(
        StreamManifest manifest,
        string? preferredQuality = null,
        PreferredVideoCodec preferredCodec = PreferredVideoCodec.Any,
        YouTubeVideoDetails? details = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        var normalizedQuality = string.IsNullOrWhiteSpace(preferredQuality)
            ? AppPreferences.DefaultVideoQuality.ToPersistedString()
            : preferredQuality.Trim();
        var subtitles = MapSubtitles(manifest.ClosedCaptions);

        if (manifest.IsLive)
        {
            var liveUrl = !string.IsNullOrWhiteSpace(manifest.HlsManifestUrl)
                ? manifest.HlsManifestUrl
                : manifest.DashManifestUrl;
            if (!string.IsNullOrWhiteSpace(liveUrl))
                return BuildResult(liveUrl, null, normalizedQuality, manifest, details, subtitles, true);
        }

        var maxTargetHeight = VideoQualities.ParseTargetHeight(normalizedQuality);
        var videoOnly = FilterValidStreams(manifest.VideoOnlyStreams);
        var audioOnly = FilterValidStreams(manifest.AudioOnlyStreams);
        var muxed = FilterValidStreams(manifest.MuxedStreams);

        var selectedAudio = audioOnly.Count > 0 ? SelectBestAudioStream(audioOnly) : null;

        // Prefer adaptive streams that satisfy the quality cap before relaxing to over-cap adaptive streams.
        if (videoOnly.Count > 0 && selectedAudio is not null)
        {
            var compliantVideo = SelectBestVideoStream(videoOnly, maxTargetHeight, false, preferredCodec);
            if (compliantVideo is not null)
                return BuildResult(compliantVideo.Url, selectedAudio.Url, normalizedQuality, manifest, details,
                    subtitles);
        }

        if (muxed.Count > 0)
        {
            var compliantMuxed = SelectBestMuxedStream(muxed, maxTargetHeight, false, preferredCodec);
            if (compliantMuxed is not null)
                return BuildResult(compliantMuxed.Url, null, normalizedQuality, manifest, details, subtitles);
        }

        VideoStreamInfo? fallbackVideo = null;
        if (videoOnly.Count > 0)
        {
            fallbackVideo = SelectBestVideoStream(videoOnly, maxTargetHeight, true, preferredCodec);
            if (fallbackVideo is not null && selectedAudio is not null)
                return BuildResult(fallbackVideo.Url, selectedAudio.Url, normalizedQuality, manifest, details,
                    subtitles);
        }

        if (muxed.Count > 0)
        {
            var fallbackMuxed = SelectBestMuxedStream(muxed, maxTargetHeight, true, preferredCodec);
            if (fallbackMuxed is not null)
                return BuildResult(fallbackMuxed.Url, null, normalizedQuality, manifest, details, subtitles);
        }

        if (fallbackVideo is not null)
            return BuildResult(fallbackVideo.Url, null, normalizedQuality, manifest, details, subtitles);

        var manifestFallbackUrl = !string.IsNullOrWhiteSpace(manifest.HlsManifestUrl)
            ? manifest.HlsManifestUrl
            : manifest.DashManifestUrl;
        return string.IsNullOrWhiteSpace(manifestFallbackUrl)
            ? null
            : BuildResult(manifestFallbackUrl, null, normalizedQuality, manifest, details, subtitles);
    }

    private static ResolvedMedia BuildResult(
        string videoUrl,
        string? audioUrl,
        string quality,
        StreamManifest manifest,
        YouTubeVideoDetails? details,
        IReadOnlyList<ResolvedSubtitleTrack> subtitles,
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
            manifest.AvailableAt)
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
            ? videoStreams.Where(s => s.Height.HasValue && s.Height.Value <= maxHeight.Value).ToList()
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

    private static AudioStreamInfo? SelectBestAudioStream(List<AudioStreamInfo> audioStreams)
    {
        return audioStreams.MaxBy(static candidate =>
        {
            var codecText = candidate.AudioCodec ?? candidate.Codecs;
            return (
                IsDefault: candidate.IsDefault ? 1 : 0,
                IsItag251: candidate.Itag == 251 ? 1 : 0,
                IsOpus: !string.IsNullOrWhiteSpace(codecText) &&
                        codecText.Contains("opus", StringComparison.OrdinalIgnoreCase)
                    ? 1
                    : 0,
                candidate.Bitrate);
        });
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