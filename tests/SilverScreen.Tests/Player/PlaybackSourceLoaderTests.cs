using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Player;

namespace SilverScreen.Tests.Player;

public sealed class PlaybackSourceLoaderTests
{
    [Theory]
    [InlineData("HTTP error 403 Forbidden", true)]
    [InlineData("HTTP error 404 Not Found", true)]
    [InlineData("HTTP error 410 Gone", true)]
    [InlineData("HTTP 403 Forbidden", true)]
    [InlineData("HTTP error 503 Service Unavailable (stream expired)", false)]
    [InlineData("HTTP error 500: upstream returned 403", false)]
    [InlineData("Decoder mentioned HTTP 403 in unrelated text", false)]
    [InlineData("stream expired", false)]
    public void IsRecoverableStreamError_RequiresExpiredHttpStatus(string detail, bool expected)
    {
        Assert.Equal(expected, PlaybackSourceLoader.IsRecoverableStreamError(detail, null));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LoadAsync_LocalFile_BypassesResolverAndHonorsSubtitleSetting(bool subtitlesEnabled)
    {
        var resolver = new FakeMediaResolver();
        var loader = new PlaybackSourceLoader(resolver);
        var video = new VideoSummary("local-1", "Local Video", "Local", TimeSpan.FromMinutes(2), "", false,
            LocalFilePath: "/tmp/test-video.mkv");

        var result = await loader.LoadAsync(video, new PlaybackSourceOptions(
            "Best", new AppPreferences { SubtitlesEnabled = subtitlesEnabled }, KeepOpen: true));

        var success = Assert.IsType<PlaybackSourceLoadResult.Success>(result);
        Assert.Equal("/tmp/test-video.mkv", success.Source.VideoUri);
        Assert.Equal(subtitlesEnabled, success.Source.AutoSelectEmbeddedSubtitles);
        Assert.Empty(resolver.ResolveCalls);
    }

    [Fact]
    public async Task LoadAsync_RelativeLocalPath_FailsValidation()
    {
        var loader = new PlaybackSourceLoader(new FakeMediaResolver());
        var video = new VideoSummary("local-1", "Local", "Local", TimeSpan.FromMinutes(1), "", false,
            LocalFilePath: "relative/video.mkv");

        var result = await loader.LoadAsync(video, new PlaybackSourceOptions("Best", new AppPreferences(), true));
        var failure = Assert.IsType<PlaybackSourceLoadResult.Failure>(result);
        Assert.Contains("absolute path", failure.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task LoadAsync_AdaptiveStream_MapsSubtitlesAndPrefersNonAutoTrack(
        bool subtitlesEnabled, bool expectSelected)
    {
        var resolver = new FakeMediaResolver();
        resolver.SetMedia("abc123_X-yZ", new ResolvedMedia(
            "https://cdn.example.com/video-1080p.webm",
            "https://cdn.example.com/audio-opus.webm",
            "1080p",
            DateTimeOffset.UtcNow.AddHours(6),
            null,
            false,
            "SilverScreenTestUA/1.0",
            [
                new ResolvedSubtitleTrack("https://cdn.example.com/sub-fr.vtt", "fr", "French"),
                new ResolvedSubtitleTrack("https://cdn.example.com/sub-en-auto.vtt", "en", "English (auto)", true),
                new ResolvedSubtitleTrack("https://cdn.example.com/sub-en.vtt", "en", "English")
            ]));

        var loader = new PlaybackSourceLoader(resolver);
        var result = await loader.LoadAsync(
            Video("abc123_X-yZ"),
            new PlaybackSourceOptions(
                "1080p",
                new AppPreferences { SubtitlesEnabled = subtitlesEnabled, PreferredSubtitleLanguage = "en" },
                KeepOpen: false));

        var success = Assert.IsType<PlaybackSourceLoadResult.Success>(result);
        Assert.Equal("https://cdn.example.com/video-1080p.webm", success.Source.VideoUri);
        Assert.Equal("https://cdn.example.com/audio-opus.webm", success.Source.AudioUri);
        Assert.Equal("SilverScreenTestUA/1.0", success.Source.UserAgent);
        Assert.False(success.Source.KeepOpen);
        Assert.NotNull(success.Source.ExternalSubtitles);
        Assert.Equal(3, success.Source.ExternalSubtitles.Count);
        Assert.False(success.Source.ExternalSubtitles[0].IsSelected);
        Assert.False(success.Source.ExternalSubtitles[1].IsSelected);
        Assert.Equal(expectSelected, success.Source.ExternalSubtitles[2].IsSelected);
    }

    [Fact]
    public async Task LoadAsync_ExpiringSoonStream_TriggersForcedRefresh()
    {
        var resolver = new FakeMediaResolver();
        resolver.SetMedia("abc123_X-yZ", new ResolvedMedia(
            "https://cdn.example.com/stale.webm", null, "Best", DateTimeOffset.UtcNow.AddSeconds(15), null));
        resolver.SetForceRefreshMedia("abc123_X-yZ", new ResolvedMedia(
            "https://cdn.example.com/fresh.webm", null, "Best", DateTimeOffset.UtcNow.AddHours(6), null));

        var loader = new PlaybackSourceLoader(resolver);
        var result = await loader.LoadAsync(Video("abc123_X-yZ"),
            new PlaybackSourceOptions("Best", new AppPreferences(), true));

        var success = Assert.IsType<PlaybackSourceLoadResult.Success>(result);
        Assert.Equal(2, resolver.ResolveCalls.Count);
        Assert.Equal("https://cdn.example.com/fresh.webm", success.Source.VideoUri);
    }

    [Fact]
    public async Task LoadAsync_AvailableAtFuture_WaitsBoundedDelayAndNotifies()
    {
        var resolver = new FakeMediaResolver();
        resolver.SetMedia("abc123_X-yZ", new ResolvedMedia(
            "https://cdn.example.com/delayed.webm",
            null,
            "Best",
            DateTimeOffset.UtcNow.AddHours(1),
            null,
            AvailableAt: DateTimeOffset.UtcNow.AddSeconds(90)));

        TimeSpan? waited = null;
        TimeSpan? notified = null;
        var loader = new PlaybackSourceLoader(resolver, delayAsync: (d, _) =>
        {
            waited = d;
            return Task.CompletedTask;
        });

        var result = await loader.LoadAsync(
            Video("abc123_X-yZ"),
            new PlaybackSourceOptions("Best", new AppPreferences(), true),
            onDelayDetected: d => notified = d);

        Assert.IsType<PlaybackSourceLoadResult.Success>(result);
        Assert.Equal(TimeSpan.FromSeconds(30), waited);
        Assert.Equal(TimeSpan.FromSeconds(30), notified);
    }

    [Fact]
    public void TryPlanRecovery_FastStartup403BeforeMedia_SelectsStockModeAndInvalidatesCache()
    {
        var resolver = new FakeMediaResolver();
        var loader = new PlaybackSourceLoader(resolver);
        var resolved = new ResolvedMedia("https://cdn.example.com/fast.webm", null, "Best",
            DateTimeOffset.UtcNow.AddHours(6), null) { UsedExperimentalFastStartup = true };

        var plan = loader.TryPlanRecovery(
            Video("abc123_X-yZ"),
            new MpvMediaEndedEventArgs(MpvEndReason.Error, "Failed to open", 403),
            resolved,
            hadMedia: false,
            hasRetriedCurrentItem: false,
            lastRecoveryAt: null);

        Assert.NotNull(plan);
        Assert.Equal(MediaResolutionMode.Stock, plan.Mode);
        Assert.Null(plan.RetryDelay);
        Assert.Contains("abc123_X-yZ", resolver.InvalidatedIds);
    }

    [Fact]
    public void TryPlanRecovery_Fresh403WithoutFastStartup_SelectsRefreshWithDelay()
    {
        var resolver = new FakeMediaResolver();
        var loader = new PlaybackSourceLoader(resolver, freshStreamRetryDelay: TimeSpan.FromSeconds(2));
        var resolved = new ResolvedMedia("https://cdn.example.com/std.webm", null, "Best",
            DateTimeOffset.UtcNow.AddHours(6), null);

        var plan = loader.TryPlanRecovery(
            Video("abc123_X-yZ"),
            new MpvMediaEndedEventArgs(MpvEndReason.Error, "HTTP error 403 Forbidden", 403),
            resolved,
            hadMedia: false,
            hasRetriedCurrentItem: false,
            lastRecoveryAt: null);

        Assert.NotNull(plan);
        Assert.Equal(MediaResolutionMode.Refresh, plan.Mode);
        Assert.Equal(TimeSpan.FromSeconds(2), plan.RetryDelay);
    }

    [Fact]
    public void TryPlanRecovery_AlreadyRetriedBeforeMedia_ReturnsNull()
    {
        var loader = new PlaybackSourceLoader(new FakeMediaResolver());
        var plan = loader.TryPlanRecovery(
            Video("abc123_X-yZ"),
            new MpvMediaEndedEventArgs(MpvEndReason.Error, "HTTP error 403 Forbidden", 403),
            null,
            hadMedia: false,
            hasRetriedCurrentItem: true,
            lastRecoveryAt: DateTimeOffset.UtcNow);

        Assert.Null(plan);
    }

    private static VideoSummary Video(string id) =>
        new(id, $"Video {id}", "Channel", TimeSpan.FromMinutes(3), "https://img.example.com/t.jpg", false);
}
