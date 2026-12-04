using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Player;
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

    /// <summary>
    ///     Selects the best playable media streams (adaptive video+audio, muxed, or live HLS/DASH)
    ///     matching <paramref name="preferredQuality" /> and <paramref name="preferredCodec" />.
    /// </summary>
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
                return new ResolvedMedia(
                    liveUrl,
                    null,
                    normalizedQuality,
                    GetStreamExpiry(liveUrl, manifest.ExpiresAt),
                    details,
                    IsLive: true,
                    UserAgent: manifest.UserAgent,
                    Subtitles: subtitles,
                    AvailableAt: manifest.AvailableAt)
                {
                    ClientProfile = manifest.ClientProfile,
                    UsedExperimentalFastStartup = manifest.UsedExperimentalFastStartup
                };
        }

        var maxTargetHeight = MpvCommandBuilder.ParseTargetHeight(normalizedQuality);
        var videoOnly = FilterValidStreams(manifest.VideoOnlyStreams);
        var audioOnly = FilterValidStreams(manifest.AudioOnlyStreams);
        var muxed = FilterValidStreams(manifest.MuxedStreams);

        var selectedAudio = audioOnly.Count > 0 ? SelectBestAudioStream(audioOnly) : null;

        // Prefer adaptive streams that satisfy the quality cap before relaxing to over-cap adaptive streams.
        if (videoOnly.Count > 0 && selectedAudio is not null)
        {
            var compliantVideo = SelectBestVideoStream(videoOnly, maxTargetHeight, allowRelaxation: false, preferredCodec);
            if (compliantVideo is not null)
                return BuildAdaptiveResult(compliantVideo, selectedAudio, normalizedQuality, manifest, details, subtitles);
        }

        // Compliant muxed stream is preferable to an over-cap adaptive video stream.
        if (muxed.Count > 0)
        {
            var compliantMuxed = SelectBestMuxedStream(muxed, maxTargetHeight, allowRelaxation: false, preferredCodec);
            if (compliantMuxed is not null)
                return BuildSingleStreamResult(compliantMuxed.Url, normalizedQuality, manifest, details, subtitles);
        }

        // Relax height cap if no compliant stream exists.
        IVideoStreamInfo? fallbackVideo = null;
        if (videoOnly.Count > 0)
        {
            fallbackVideo = SelectBestVideoStream(videoOnly, maxTargetHeight, allowRelaxation: true, preferredCodec);
            if (fallbackVideo is not null && selectedAudio is not null)
                return BuildAdaptiveResult(fallbackVideo, selectedAudio, normalizedQuality, manifest, details, subtitles);
        }

        if (muxed.Count > 0)
        {
            var fallbackMuxed = SelectBestMuxedStream(muxed, maxTargetHeight, allowRelaxation: true, preferredCodec);
            if (fallbackMuxed is not null)
                return BuildSingleStreamResult(fallbackMuxed.Url, normalizedQuality, manifest, details, subtitles);
        }

        if (fallbackVideo is not null)
            return BuildSingleStreamResult(fallbackVideo.Url, normalizedQuality, manifest, details, subtitles);

        var manifestFallbackUrl = !string.IsNullOrWhiteSpace(manifest.HlsManifestUrl)
            ? manifest.HlsManifestUrl
            : manifest.DashManifestUrl;
        return string.IsNullOrWhiteSpace(manifestFallbackUrl)
            ? null
            : BuildSingleStreamResult(manifestFallbackUrl, normalizedQuality, manifest, details, subtitles);
    }

    private static ResolvedMedia BuildAdaptiveResult(
        IVideoStreamInfo video,
        IAudioStreamInfo audio,
        string quality,
        StreamManifest manifest,
        YouTubeVideoDetails? details,
        IReadOnlyList<ResolvedSubtitleTrack> subtitles)
    {
        var expiry = MinExpiry(
            GetStreamExpiry(video.Url, manifest.ExpiresAt),
            GetStreamExpiry(audio.Url, manifest.ExpiresAt));
        return new ResolvedMedia(
            video.Url,
            audio.Url,
            quality,
            expiry,
            details,
            IsLive: manifest.IsLive,
            UserAgent: manifest.UserAgent,
            Subtitles: subtitles,
            AvailableAt: manifest.AvailableAt)
        {
            ClientProfile = manifest.ClientProfile,
            UsedExperimentalFastStartup = manifest.UsedExperimentalFastStartup
        };
    }

    private static ResolvedMedia BuildSingleStreamResult(
        string url,
        string quality,
        StreamManifest manifest,
        YouTubeVideoDetails? details,
        IReadOnlyList<ResolvedSubtitleTrack> subtitles)
    {
        return new ResolvedMedia(
            url,
            null,
            quality,
            GetStreamExpiry(url, manifest.ExpiresAt),
            details,
            IsLive: manifest.IsLive,
            UserAgent: manifest.UserAgent,
            Subtitles: subtitles,
            AvailableAt: manifest.AvailableAt)
        {
            ClientProfile = manifest.ClientProfile,
            UsedExperimentalFastStartup = manifest.UsedExperimentalFastStartup
        };
    }

    private static List<T> FilterValidStreams<T>(IReadOnlyList<T> streams) where T : IStreamInfo
    {
        var result = new List<T>(streams.Count);
        foreach (var stream in streams)
            if (!string.IsNullOrWhiteSpace(stream.Url))
                result.Add(stream);
        return result;
    }

    private static IReadOnlyList<ResolvedSubtitleTrack> MapSubtitles(IReadOnlyList<ClosedCaptionTrack> captions)
    {
        if (captions.Count == 0)
            return [];

        var list = new List<ResolvedSubtitleTrack>(captions.Count);
        foreach (var track in captions)
        {
            if (string.IsNullOrWhiteSpace(track.Url))
                continue;
            list.Add(new ResolvedSubtitleTrack(
                track.Url,
                track.LanguageCode,
                track.DisplayName,
                track.IsAutoGenerated));
        }

        return list;
    }

    private static T? SelectBestVideoStream<T>(
        List<T> videoStreams,
        int? maxHeight,
        bool allowRelaxation,
        PreferredVideoCodec preferredCodec) where T : class, IVideoStreamInfo
    {
        var eligible = videoStreams;
        if (maxHeight.HasValue)
        {
            var filtered = new List<T>(videoStreams.Count);
            foreach (var stream in videoStreams)
                if (stream.Height.HasValue && stream.Height.Value <= maxHeight.Value)
                    filtered.Add(stream);
            eligible = filtered;
        }

        if (eligible.Count == 0)
        {
            if (!allowRelaxation)
                return null;
            eligible = videoStreams;
        }

        T? best = null;
        var bestCodecMatch = -1;
        var bestHeight = int.MinValue;
        var bestFps = int.MinValue;
        var bestBitrate = long.MinValue;

        foreach (var candidate in eligible)
        {
            var codecMatch = MatchesCodec(candidate.VideoCodec ?? candidate.Codecs, preferredCodec) ? 1 : 0;
            var height = candidate.Height ?? 0;
            var fps = candidate.Framerate ?? 0;
            var bitrate = candidate.Bitrate;

            if (best is null ||
                codecMatch > bestCodecMatch ||
                (codecMatch == bestCodecMatch && (height > bestHeight ||
                                                  (height == bestHeight && (fps > bestFps ||
                                                                            (fps == bestFps && bitrate > bestBitrate))))))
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

    private static MuxedStreamInfo? SelectBestMuxedStream(
        List<MuxedStreamInfo> muxedStreams,
        int? maxHeight,
        bool allowRelaxation,
        PreferredVideoCodec preferredCodec)
    {
        var defaultOnly = new List<MuxedStreamInfo>(muxedStreams.Count);
        foreach (var stream in muxedStreams)
            if (stream.IsDefault)
                defaultOnly.Add(stream);

        var candidates = defaultOnly.Count > 0 ? defaultOnly : muxedStreams;
        return SelectBestVideoStream(candidates, maxHeight, allowRelaxation, preferredCodec);
    }

    private static AudioStreamInfo? SelectBestAudioStream(List<AudioStreamInfo> audioStreams)
    {
        AudioStreamInfo? best = null;
        var bestIsDefault = -1;
        var bestIsItag251 = -1;
        var bestIsOpus = -1;
        var bestBitrate = long.MinValue;

        foreach (var candidate in audioStreams)
        {
            var isDefault = candidate.IsDefault ? 1 : 0;
            var isItag251 = candidate.Itag == 251 ? 1 : 0;
            var codecText = candidate.AudioCodec ?? candidate.Codecs;
            var isOpus = !string.IsNullOrWhiteSpace(codecText) &&
                         codecText.Contains("opus", StringComparison.OrdinalIgnoreCase)
                ? 1
                : 0;
            var bitrate = candidate.Bitrate;

            if (best is null ||
                isDefault > bestIsDefault ||
                (isDefault == bestIsDefault && (isItag251 > bestIsItag251 ||
                                                (isItag251 == bestIsItag251 && (isOpus > bestIsOpus ||
                                                                                (isOpus == bestIsOpus &&
                                                                                 bitrate > bestBitrate))))))
            {
                best = candidate;
                bestIsDefault = isDefault;
                bestIsItag251 = isItag251;
                bestIsOpus = isOpus;
                bestBitrate = bitrate;
            }
        }

        return best;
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

    private static DateTimeOffset? GetStreamExpiry(string? url, DateTimeOffset? manifestExpiry)
    {
        return YouTubeMediaExpiryParser.TryExtractExpiry(url) ?? manifestExpiry;
    }

    private static DateTimeOffset? MinExpiry(DateTimeOffset? a, DateTimeOffset? b)
    {
        if (a is null) return b;
        if (b is null) return a;
        return a < b ? a : b;
    }
}
