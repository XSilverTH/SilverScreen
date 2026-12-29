using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.YouTube;
using YoutubeAPI.Models.Streams;

namespace SilverScreen.Tests.YouTube;

public sealed class YouTubeStreamSelectorTests
{
    private static StreamManifest CreateAdaptiveManifest()
    {
        return new StreamManifest(
            [
                new MuxedStreamInfo(
                    18,
                    "https://rr1.googlevideo.com/videoplayback?expire=1757200000&itag=18",
                    "mp4",
                    "video/mp4",
                    500_000,
                    null,
                    "avc1.42001E, mp4a.40.2",
                    640,
                    360,
                    30,
                    "360p",
                    "avc1.42001E",
                    "mp4a.40.2",
                    44100,
                    2,
                    "AUDIO_QUALITY_LOW")
            ],
            [
                new VideoStreamInfo(
                    137,
                    "https://rr1.googlevideo.com/videoplayback?expire=1757200000&itag=137",
                    "mp4",
                    "video/mp4",
                    4_000_000,
                    null,
                    "avc1.640028",
                    1920,
                    1080,
                    60,
                    "1080p60",
                    "avc1.640028"),
                new VideoStreamInfo(
                    248,
                    "https://rr1.googlevideo.com/videoplayback?expire=1757200000&itag=248",
                    "webm",
                    "video/webm",
                    2_500_000,
                    null,
                    "vp9",
                    1920,
                    1080,
                    30,
                    "1080p",
                    "vp09.00.41.08"),
                new VideoStreamInfo(
                    399,
                    "https://rr1.googlevideo.com/videoplayback?expire=1757200000&itag=399",
                    "mp4",
                    "video/mp4",
                    2_000_000,
                    null,
                    "av01.0.08M.08",
                    1920,
                    1080,
                    60,
                    "1080p60",
                    "av01.0.08M.08"),
                new VideoStreamInfo(
                    136,
                    "https://rr1.googlevideo.com/videoplayback?expire=1757200000&itag=136",
                    "mp4",
                    "video/mp4",
                    1_500_000,
                    null,
                    "avc1.4d401f",
                    1280,
                    720,
                    30,
                    "720p",
                    "avc1.4d401f"),
                new VideoStreamInfo(
                    135,
                    "https://rr1.googlevideo.com/videoplayback?expire=1757200000&itag=135",
                    "mp4",
                    "video/mp4",
                    800_000,
                    null,
                    "avc1.4d401e",
                    854,
                    480,
                    30,
                    "480p",
                    "avc1.4d401e")
            ],
            [
                new AudioStreamInfo(
                    140,
                    "https://rr1.googlevideo.com/videoplayback?expire=1757195000&itag=140",
                    "m4a",
                    "audio/mp4",
                    128_000,
                    null,
                    "mp4a.40.2",
                    "mp4a.40.2",
                    44100,
                    2,
                    "AUDIO_QUALITY_MEDIUM"),
                new AudioStreamInfo(
                    251,
                    "https://rr1.googlevideo.com/videoplayback?expire=1757190000&itag=251",
                    "webm",
                    "audio/webm",
                    160_000,
                    null,
                    "opus",
                    "opus",
                    48000,
                    2,
                    "AUDIO_QUALITY_MEDIUM")
            ],
            [
                new ClosedCaptionTrack("https://www.youtube.com/api/timedtext?v=abc&lang=en&fmt=vtt", "en", "English",
                    false),
                new ClosedCaptionTrack("", "es", "Spanish", true)
            ],
            TimeSpan.FromMinutes(3),
            DateTimeOffset.FromUnixTimeSeconds(1757200000),
            "Mozilla/5.0 TestAgent");
    }

    [Fact]
    public void GetAvailableQualityTracks_ReturnsOrderedTracksWithHighFpsSuffix()
    {
        var manifest = CreateAdaptiveManifest();

        var tracks = YouTubeStreamSelector.GetAvailableQualityTracks(manifest);

        Assert.Equal(["1080p60", "720p", "480p", "360p"], tracks);
    }

    [Fact]
    public void GetAvailableQualityTracks_IncludesUnusualHeights()
    {
        var manifest = new StreamManifest(
            [],
            [
                new VideoStreamInfo(1, "https://cdn.example/8k", "mp4", "video/mp4", 10_000, null, "av01", 7680, 4320,
                    60, "4320p60", "av01"),
                new VideoStreamInfo(2, "https://cdn.example/weird", "mp4", "video/mp4", 2_000, null, "avc1", 1536, 864,
                    30, "864p", "avc1")
            ],
            [],
            []);

        var tracks = YouTubeStreamSelector.GetAvailableQualityTracks(manifest);

        Assert.Equal(["4320p60", "864p"], tracks);
    }

    [Fact]
    public void SelectMedia_AdaptiveStreams_SelectsBestAndPairsOpusAudioWithMinExpiry()
    {
        var manifest = CreateAdaptiveManifest();
        var details = new YouTubeVideoDetails("Desc", 100, null, "Title", "Channel");

        var media = YouTubeStreamSelector.SelectMedia(manifest, "Best", PreferredVideoCodec.Any, details);

        Assert.NotNull(media);
        Assert.Contains("itag=137", media.VideoUrl);
        Assert.NotNull(media.AudioUrl);
        Assert.Contains("itag=251", media.AudioUrl);
        Assert.Equal("Best", media.Quality);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1757190000), media.ExpiresAt);
        Assert.Equal("Mozilla/5.0 TestAgent", media.UserAgent);
        Assert.False(media.IsLive);
        Assert.Same(details, media.Details);
        var caption = Assert.Single(media.Subtitles);
        Assert.Equal("en", caption.LanguageCode);
        Assert.Equal("English", caption.DisplayName);
        Assert.False(caption.IsAutoGenerated);
    }

    [Theory]
    [InlineData(PreferredVideoCodec.Av1, "itag=399")]
    [InlineData(PreferredVideoCodec.Vp9, "itag=248")]
    [InlineData(PreferredVideoCodec.H264, "itag=137")]
    public void SelectMedia_RespectsPreferredVideoCodec(PreferredVideoCodec codec, string expectedItag)
    {
        var manifest = CreateAdaptiveManifest();

        var media = YouTubeStreamSelector.SelectMedia(manifest, "1080p", codec);

        Assert.NotNull(media);
        Assert.Contains(expectedItag, media.VideoUrl);
        Assert.NotNull(media.AudioUrl);
        Assert.Contains("itag=251", media.AudioUrl);
    }

    [Fact]
    public void SelectMedia_QualityCap_PrefersCompliantMuxedOverOverCapAdaptive()
    {
        var manifest = new StreamManifest(
            [
                new MuxedStreamInfo(
                    18,
                    "https://rr1.googlevideo.com/videoplayback?expire=1757200000&itag=18",
                    "mp4",
                    "video/mp4",
                    500_000,
                    null,
                    "avc1.42001E, mp4a.40.2",
                    640,
                    360,
                    30,
                    "360p",
                    "avc1.42001E",
                    "mp4a.40.2",
                    44100,
                    2,
                    null)
            ],
            [
                new VideoStreamInfo(
                    137,
                    "https://rr1.googlevideo.com/videoplayback?expire=1757200000&itag=137",
                    "mp4",
                    "video/mp4",
                    4_000_000,
                    null,
                    "avc1.640028",
                    1920,
                    1080,
                    30,
                    "1080p",
                    "avc1.640028")
            ],
            [
                new AudioStreamInfo(
                    251,
                    "https://rr1.googlevideo.com/videoplayback?expire=1757190000&itag=251",
                    "webm",
                    "audio/webm",
                    160_000,
                    null,
                    "opus",
                    "opus",
                    48000,
                    2,
                    null)
            ],
            []);

        var media = YouTubeStreamSelector.SelectMedia(manifest, "360p");

        Assert.NotNull(media);
        Assert.Contains("itag=18", media.VideoUrl);
        Assert.Null(media.AudioUrl);
    }

    [Fact]
    public void SelectMedia_AudioSelection_PrioritizesDefaultTrackOverDubbedHigherBitrate()
    {
        var manifest = new StreamManifest(
            [],
            [
                new VideoStreamInfo(137, "https://cdn.example/video.mp4", "mp4", "video/mp4", 4_000_000, null,
                    "avc1", 1920, 1080, 30, "1080p", "avc1")
            ],
            [
                new AudioStreamInfo(251, "https://cdn.example/dubbed.webm", "webm", "audio/webm", 256_000, null,
                    "opus", "opus", 48000, 2, null, false, "es"),
                new AudioStreamInfo(140, "https://cdn.example/original.m4a", "m4a", "audio/mp4", 128_000, null,
                    "mp4a.40.2", "mp4a.40.2", 44100, 2, null, true, "en")
            ],
            []);

        var media = YouTubeStreamSelector.SelectMedia(manifest, "1080p");

        Assert.NotNull(media);
        Assert.Equal("https://cdn.example/original.m4a", media.AudioUrl);
    }

    [Fact]
    public void SelectMedia_MultiAudioTracks_DeduplicatesBitratesSortsByDisplayNameAndPreservesAutoDubbedFlag()
    {
        var manifest = new StreamManifest(
            [],
            [
                new VideoStreamInfo(137, "https://cdn.example/video.mp4", "mp4", "video/mp4", 4_000_000, null,
                    "avc1", 1920, 1080, 30, "1080p", "avc1")
            ],
            [
                new AudioStreamInfo(140, "https://cdn.example/ja-140.m4a", "m4a", "audio/mp4", 128_000, null,
                    "mp4a.40.2", "mp4a.40.2", 44100, 2, null, true, "ja", "ja.4", "Japanese original", false),
                new AudioStreamInfo(251, "https://cdn.example/ja-251.webm", "webm", "audio/webm", 160_000, null,
                    "opus", "opus", 48000, 2, null, true, "ja", "ja.4", "Japanese original", false),
                new AudioStreamInfo(140, "https://cdn.example/en-140.m4a", "m4a", "audio/mp4", 128_000, null,
                    "mp4a.40.2", "mp4a.40.2", 44100, 2, null, false, "en", "en.3", "English", true),
                new AudioStreamInfo(251, "https://cdn.example/en-251.webm", "webm", "audio/webm", 160_000, null,
                    "opus", "opus", 48000, 2, null, false, "en", "en.3", "English", true)
            ],
            []);

        var media = YouTubeStreamSelector.SelectMedia(manifest, "1080p");

        Assert.NotNull(media);
        Assert.Equal("https://cdn.example/ja-251.webm", media.AudioUrl);
        Assert.Equal(2, media.AudioTracks.Count);

        Assert.Equal("English", media.AudioTracks[0].DisplayName);
        Assert.Equal("en.3", media.AudioTracks[0].TrackId);
        Assert.Equal("en", media.AudioTracks[0].LanguageCode);
        Assert.Equal("https://cdn.example/en-251.webm", media.AudioTracks[0].Url);
        Assert.True(media.AudioTracks[0].IsAutoDubbed);
        Assert.False(media.AudioTracks[0].IsDefault);

        Assert.Equal("Japanese original", media.AudioTracks[1].DisplayName);
        Assert.Equal("ja.4", media.AudioTracks[1].TrackId);
        Assert.Equal("ja", media.AudioTracks[1].LanguageCode);
        Assert.Equal("https://cdn.example/ja-251.webm", media.AudioTracks[1].Url);
        Assert.False(media.AudioTracks[1].IsAutoDubbed);
        Assert.True(media.AudioTracks[1].IsDefault);
    }

    [Fact]
    public void SelectMedia_PreferredAudioTrack_MatchesExactTrackIdOrLanguagePreferringNonAutoDubbed()
    {
        var manifest = new StreamManifest(
            [],
            [
                new VideoStreamInfo(137, "https://cdn.example/video.mp4", "mp4", "video/mp4", 4_000_000, null,
                    "avc1", 1920, 1080, 30, "1080p", "avc1")
            ],
            [
                new AudioStreamInfo(251, "https://cdn.example/ja.webm", "webm", "audio/webm", 160_000, null,
                    "opus", "opus", 48000, 2, null, true, "ja", "ja.4", "Japanese original", false),
                new AudioStreamInfo(251, "https://cdn.example/en-auto.webm", "webm", "audio/webm", 192_000, null,
                    "opus", "opus", 48000, 2, null, false, "en", "en.3", "English (auto-dubbed)", true),
                new AudioStreamInfo(251, "https://cdn.example/en-human.webm", "webm", "audio/webm", 160_000, null,
                    "opus", "opus", 48000, 2, null, false, "en", "en.2", "English", false)
            ],
            []);

        var byLang = YouTubeStreamSelector.SelectMedia(manifest, "1080p", preferredAudioTrack: "en");
        Assert.NotNull(byLang);
        Assert.Equal("https://cdn.example/en-human.webm", byLang.AudioUrl);

        var byExactId = YouTubeStreamSelector.SelectMedia(manifest, "1080p", preferredAudioTrack: "en.3");
        Assert.NotNull(byExactId);
        Assert.Equal("https://cdn.example/en-auto.webm", byExactId.AudioUrl);
    }

    [Fact]
    public void SelectMedia_LiveStream_UsesHlsManifestAndExtractsPathExpiry()
    {
        var manifest = new StreamManifest(
            [],
            [],
            [],
            [],
            null,
            null,
            "AppleCoreMedia/1.0",
            "https://manifest.googlevideo.com/api/manifest/hls_variant/expire/1757300000/source/yt_live_broadcast/file/index.m3u8",
            "https://manifest.googlevideo.com/api/manifest/dash/expire/1757300000/file/manifest.mpd",
            true);

        var media = YouTubeStreamSelector.SelectMedia(manifest, "720p");

        Assert.NotNull(media);
        Assert.True(media.IsLive);
        Assert.Contains("hls_variant", media.VideoUrl);
        Assert.Null(media.AudioUrl);
        Assert.Equal("AppleCoreMedia/1.0", media.UserAgent);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1757300000), media.ExpiresAt);
    }

    [Fact]
    public void SelectMedia_LiveStreamWithoutHls_FallsBackToDashManifest()
    {
        var manifest = new StreamManifest(
            [],
            [],
            [],
            [],
            null,
            DateTimeOffset.FromUnixTimeSeconds(1757300000),
            "Mozilla/5.0",
            null,
            "https://manifest.googlevideo.com/api/manifest/dash/index.mpd",
            true);

        var media = YouTubeStreamSelector.SelectMedia(manifest, "Best");

        Assert.NotNull(media);
        Assert.True(media.IsLive);
        Assert.Equal("https://manifest.googlevideo.com/api/manifest/dash/index.mpd", media.VideoUrl);
        Assert.Null(media.AudioUrl);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1757300000), media.ExpiresAt);
    }

    [Fact]
    public void SelectMedia_VodHlsFallback_WhenNoAdaptiveOrMuxedStreams()
    {
        var manifest = new StreamManifest(
            [],
            [],
            [],
            [],
            TimeSpan.FromMinutes(2),
            DateTimeOffset.FromUnixTimeSeconds(1757400000),
            "VisionOS/1.0",
            "https://manifest.googlevideo.com/api/manifest/hls_vod/index.m3u8");

        var media = YouTubeStreamSelector.SelectMedia(manifest, "1080p");

        Assert.NotNull(media);
        Assert.False(media.IsLive);
        Assert.Equal("https://manifest.googlevideo.com/api/manifest/hls_vod/index.m3u8", media.VideoUrl);
        Assert.Null(media.AudioUrl);
    }

    [Fact]
    public void SelectMedia_PropagatesAvailableAtFromManifest()
    {
        var availableAt = DateTimeOffset.FromUnixTimeSeconds(1757200015);
        var manifest = new StreamManifest(
            [],
            [
                new VideoStreamInfo(137, "https://cdn.example/video.mp4", "mp4", "video/mp4", 4_000_000, null,
                    "avc1", 1920, 1080, 30, "1080p", "avc1")
            ],
            [
                new AudioStreamInfo(251, "https://cdn.example/audio.webm", "webm", "audio/webm", 160_000, null,
                    "opus", "opus", 48000, 2, null)
            ],
            [],
            availableAt: availableAt);

        var media = YouTubeStreamSelector.SelectMedia(manifest, "1080p");

        Assert.NotNull(media);
        Assert.Equal(availableAt, media.AvailableAt);
    }

    [Fact]
    public void SelectMedia_EmptyManifest_ReturnsNull()
    {
        var manifest = new StreamManifest([], [], [], []);

        var media = YouTubeStreamSelector.SelectMedia(manifest, "Best");

        Assert.Null(media);
    }

    [Theory]
    [InlineData("https://rr1.googlevideo.com/videoplayback?expire=1757200000&itag=137", 1757200000L)]
    [InlineData("https://manifest.googlevideo.com/api/manifest/hls_variant/expire/1757300000/file/index.m3u8",
        1757300000L)]
    [InlineData("https://manifest.googlevideo.com/api/manifest/hls_variant/expire/1757300000", 1757300000L)]
    [InlineData("https://example.com/video.mp4", null)]
    public void YouTubeMediaExpiryParser_ExtractsQueryAndPathExpiries(string url, long? expectedUnix)
    {
        var actual = YouTubeMediaExpiryParser.TryExtractExpiry(url);
        var expected = expectedUnix.HasValue
            ? DateTimeOffset.FromUnixTimeSeconds(expectedUnix.Value)
            : (DateTimeOffset?)null;
        Assert.Equal(expected, actual);
    }
}