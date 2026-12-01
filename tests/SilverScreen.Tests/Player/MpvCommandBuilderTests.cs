using System.Collections.Immutable;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Player;

namespace SilverScreen.Tests.Player;

public sealed class MpvCommandBuilderTests
{
    private static VideoSummary CreateVideo(string id, string? watchUrl = null)
    {
        return new VideoSummary(id, $"Title {id}", "Channel", TimeSpan.FromMinutes(3), "", false, watchUrl);
    }

    [Fact]
    public void Build_ThrowsWhenExternalMpvDisabled()
    {
        var request = new PlaybackRequest([CreateVideo("abc12345678")]);
        var options = new PlaybackOptions { ExternalMpvEnabled = false };

        var ex = Assert.Throws<InvalidOperationException>(() =>
            MpvCommandBuilder.Build(request, options));

        Assert.Equal("External MPV playback is disabled.", ex.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Build_ThrowsWhenMpvExecutablePathMissing(string? executablePath)
    {
        var request = new PlaybackRequest([CreateVideo("abc12345678")]);
        var options = new PlaybackOptions { MpvExecutablePath = executablePath! };

        Assert.Throws<InvalidOperationException>(() =>
            MpvCommandBuilder.Build(request, options));
    }

    [Fact]
    public void Build_ThrowsWhenQueueIsEmpty()
    {
        var request = new PlaybackRequest(ImmutableArray<VideoSummary>.Empty);
        var options = new PlaybackOptions();

        var ex = Assert.Throws<InvalidOperationException>(() =>
            MpvCommandBuilder.Build(request, options));

        Assert.Equal(PlaybackRequest.EmptyQueueMessage, ex.Message);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Build_Fullscreen_TogglesFullscreenArgument(bool fullscreen, bool shouldContain)
    {
        var request = new PlaybackRequest([CreateVideo("abc12345678")]);
        var options = new PlaybackOptions { Fullscreen = fullscreen };

        var command = MpvCommandBuilder.Build(request, options);

        if (shouldContain)
            Assert.Contains("--fs", command.Arguments);
        else
            Assert.DoesNotContain("--fs", command.Arguments);
    }

    [Theory]
    [InlineData(true, "--keep-open=yes")]
    [InlineData(false, "--keep-open=always")]
    public void Build_AutoAdvanceNextVideo_SetsCorrectKeepOpenFlag(bool autoAdvance, string expectedFlag)
    {
        var request = new PlaybackRequest([CreateVideo("abc12345678")]);
        var options = new PlaybackOptions { AutoAdvanceNextVideo = autoAdvance };

        var command = MpvCommandBuilder.Build(request, options);

        Assert.Contains(expectedFlag, command.Arguments);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Build_MarkWatchedVideos_TogglesMarkWatchedRawOption(bool markWatched, bool shouldContain)
    {
        var request = new PlaybackRequest([CreateVideo("abc12345678")]);
        var options = new PlaybackOptions { MarkWatchedVideos = markWatched };

        var command = MpvCommandBuilder.Build(request, options);

        if (shouldContain)
            Assert.Contains("--ytdl-raw-options=mark-watched=", command.Arguments);
        else
            Assert.DoesNotContain("--ytdl-raw-options=mark-watched=", command.Arguments);
    }

    [Theory]
    [InlineData("4320p", "--ytdl-format=bestvideo[height<=4320]+bestaudio/best[height<=4320]")]
    [InlineData("2160p", "--ytdl-format=bestvideo[height<=2160]+bestaudio/best[height<=2160]")]
    [InlineData("1440p", "--ytdl-format=bestvideo[height<=1440]+bestaudio/best[height<=1440]")]
    [InlineData("1080p", "--ytdl-format=bestvideo[height<=1080]+bestaudio/best[height<=1080]")]
    [InlineData("720p", "--ytdl-format=bestvideo[height<=720]+bestaudio/best[height<=720]")]
    [InlineData("480p", "--ytdl-format=bestvideo[height<=480]+bestaudio/best[height<=480]")]
    [InlineData("360p", "--ytdl-format=bestvideo[height<=360]+bestaudio/best[height<=360]")]
    [InlineData("240p", "--ytdl-format=bestvideo[height<=240]+bestaudio/best[height<=240]")]
    [InlineData("144p", "--ytdl-format=bestvideo[height<=144]+bestaudio/best[height<=144]")]
    [InlineData("Best", null)]
    public void Build_VideoQuality_SetsExpectedFormatArgument(string quality, string? expectedArg)
    {
        var request = new PlaybackRequest([CreateVideo("abc12345678")]);
        var options = new PlaybackOptions { VideoQuality = quality };

        var command = MpvCommandBuilder.Build(request, options);

        if (expectedArg is not null)
            Assert.Contains(expectedArg, command.Arguments);
        else
            Assert.DoesNotContain(command.Arguments, a => a.StartsWith("--ytdl-format="));
    }

    [Fact]
    public void Build_WithPreferredCodec_SetsExpectedCodecFormatArgument()
    {
        var request = new PlaybackRequest([CreateVideo("abc12345678")]);
        var options = new PlaybackOptions { VideoQuality = "1080p", PreferredCodec = PreferredVideoCodec.Av1 };

        var command = MpvCommandBuilder.Build(request, options);

        Assert.Contains(
            "--ytdl-format=bestvideo[vcodec^=av01][height<=1080]+bestaudio/bestvideo[height<=1080]+bestaudio/best[height<=1080]",
            command.Arguments);
    }

    [Theory]
    [InlineData("yt-dlp", "--script-opts=ytdl_hook-ytdl_path=yt-dlp")]
    [InlineData("/usr/local/bin/yt-dlp", "--script-opts=ytdl_hook-ytdl_path=/usr/local/bin/yt-dlp")]
    public void Build_WithYtDlpExecutablePath_AddsScriptOptsArgument(string path, string expectedArg)
    {
        var request = new PlaybackRequest([CreateVideo("abc12345678")]);
        var options = new PlaybackOptions { YtDlpExecutablePath = path };

        var command = MpvCommandBuilder.Build(request, options);

        Assert.Contains(expectedArg, command.Arguments);
    }

    [Fact]
    public void Build_WithCookieFilePath_IncludesCookieArguments()
    {
        const string cookiePath = "/tmp/silverscreen/cookies.txt";
        var request = new PlaybackRequest([CreateVideo("abc12345678")]);
        var options = new PlaybackOptions();

        var command = MpvCommandBuilder.Build(request, options, cookiePath);

        Assert.Contains("--cookies", command.Arguments);
        Assert.Contains($"--cookies-file={cookiePath}", command.Arguments);
        Assert.Contains($"--ytdl-raw-options=cookies={cookiePath}", command.Arguments);
    }

    [Fact]
    public void Build_WithCookieFilePathAndMarkWatched_CombinesYtdlRawOptions()
    {
        const string cookiePath = "/tmp/silverscreen/cookies.txt";
        var request = new PlaybackRequest([CreateVideo("abc12345678")]);
        var options = new PlaybackOptions { MarkWatchedVideos = true };

        var command = MpvCommandBuilder.Build(request, options, cookiePath);

        Assert.Contains("--cookies", command.Arguments);
        Assert.Contains($"--cookies-file={cookiePath}", command.Arguments);
        Assert.Contains($"--ytdl-raw-options=cookies={cookiePath},mark-watched=", command.Arguments);
    }

    [Fact]
    public void Build_WithInputIpcServerPath_IncludesIpcServerArgument()
    {
        const string socketPath = "/tmp/silverscreen-mpv/ipc.sock";
        var request = new PlaybackRequest([CreateVideo("abc12345678")]);
        var options = new PlaybackOptions();

        var command = MpvCommandBuilder.Build(request, options, inputIpcServerPath: socketPath);

        Assert.Contains($"--input-ipc-server={socketPath}", command.Arguments);
    }

    [Fact]
    public void Build_WithPositiveStartIndex_IncludesPlaylistStart()
    {
        var videos = ImmutableArray.Create(
            CreateVideo("video000001"),
            CreateVideo("video000002"),
            CreateVideo("video000003"));
        var request = new PlaybackRequest(videos, 2);
        var options = new PlaybackOptions();

        var command = MpvCommandBuilder.Build(request, options);

        Assert.Contains("--playlist-start=2", command.Arguments);
    }

    [Fact]
    public void Build_QueueItems_AppendsAllWatchUrlsInOrder()
    {
        var videos = ImmutableArray.Create(
            CreateVideo("vid11111111"),
            CreateVideo("vid22222222"),
            CreateVideo("vid33333333"));
        var request = new PlaybackRequest(videos);
        var options = new PlaybackOptions();

        var command = MpvCommandBuilder.Build(request, options);

        var trailingUrls = command.Arguments.TakeLast(3).ToList();
        Assert.Equal(
        [
            "https://www.youtube.com/watch?v=vid11111111",
            "https://www.youtube.com/watch?v=vid22222222",
            "https://www.youtube.com/watch?v=vid33333333"
        ], trailingUrls);
    }

    [Fact]
    public void Build_VideoWithCustomWatchUrl_PreservesCustomUrl()
    {
        const string customUrl = "https://example.com/custom/watch?v=xyz";
        var request = new PlaybackRequest([CreateVideo("abc12345678", customUrl)]);
        var options = new PlaybackOptions();

        var command = MpvCommandBuilder.Build(request, options);

        Assert.Equal(customUrl, command.Arguments[^1]);
    }

    [Fact]
    public void Build_WithCustomPlaybackUrls_PreservesRequestQueueAndAppliesTransportUrls()
    {
        var v1 = CreateVideo("vid1_123456");
        var v2 = CreateVideo("vid2_123456");
        var request = new PlaybackRequest([v1, v2], 1);
        var transportUrls = new[] { "https://example.com/stream1", "https://example.com/stream2" };

        var command = MpvCommandBuilder.Build(request, new PlaybackOptions(), playbackUrls: transportUrls);

        Assert.Contains("--playlist-start=1", command.Arguments);
        Assert.Equal("https://example.com/stream1", command.Arguments[^2]);
        Assert.Equal("https://example.com/stream2", command.Arguments[^1]);
        // Original video identities/watch URLs untouched
        Assert.Equal(2, request.Videos.Length);
        Assert.Equal("vid1_123456", request.Videos[0].Id);
        Assert.Equal("vid2_123456", request.Videos[1].Id);
    }

    [Fact]
    public void Build_ThrowsWhenCustomPlaybackUrlCountDiffersFromQueueCount()
    {
        var v1 = CreateVideo("vid1_123456");
        var v2 = CreateVideo("vid2_123456");
        var request = new PlaybackRequest([v1, v2]);
        var transportUrls = new[] { "https://example.com/stream1" };

        Assert.Throws<ArgumentException>(() =>
            MpvCommandBuilder.Build(request, new PlaybackOptions(), playbackUrls: transportUrls));
    }

    [Fact]
    public void GetPlaybackUrls_ThrowsWhenUrlIsNotHttpOrHttps()
    {
        var request = new PlaybackRequest([CreateVideo("abc12345678", "file:///local/video.mp4")]);

        var ex = Assert.Throws<InvalidOperationException>(() =>
            MpvCommandBuilder.GetPlaybackUrls(request));

        Assert.Equal("Playback URL must be an absolute HTTP or HTTPS URL.", ex.Message);
    }

    [Fact]
    public void GetPlaybackUrls_ThrowsWhenVideoIdIsInvalidAndNoWatchUrl()
    {
        var request = new PlaybackRequest([CreateVideo("invalid-id")]);

        var ex = Assert.Throws<InvalidOperationException>(() =>
            MpvCommandBuilder.GetPlaybackUrls(request));

        Assert.Equal("No playable URL is available.", ex.Message);
    }

    [Theory]
    [InlineData("Best", null)]
    [InlineData("4320p", "bestvideo[height<=4320]+bestaudio/best[height<=4320]")]
    [InlineData("2160p", "bestvideo[height<=2160]+bestaudio/best[height<=2160]")]
    [InlineData("1440p", "bestvideo[height<=1440]+bestaudio/best[height<=1440]")]
    [InlineData("1080p", "bestvideo[height<=1080]+bestaudio/best[height<=1080]")]
    [InlineData("864p", "bestvideo[height<=864]+bestaudio/best[height<=864]")]
    [InlineData("720p", "bestvideo[height<=720]+bestaudio/best[height<=720]")]
    [InlineData("480p", "bestvideo[height<=480]+bestaudio/best[height<=480]")]
    [InlineData("360p", "bestvideo[height<=360]+bestaudio/best[height<=360]")]
    [InlineData("240p", "bestvideo[height<=240]+bestaudio/best[height<=240]")]
    [InlineData("144p", "bestvideo[height<=144]+bestaudio/best[height<=144]")]
    [InlineData("4K", "bestvideo[height<=2160]+bestaudio/best[height<=2160]")]
    [InlineData("2K", "bestvideo[height<=1440]+bestaudio/best[height<=1440]")]
    [InlineData("8K", "bestvideo[height<=4320]+bestaudio/best[height<=4320]")]
    [InlineData("1080p60", "bestvideo[height<=1080]+bestaudio/best[height<=1080]")]
    [InlineData("2160p (4K)", "bestvideo[height<=2160]+bestaudio/best[height<=2160]")]
    [InlineData("", null)]
    [InlineData("auto", null)]
    public void BuildYtdlFormat_MapsExpectedQualityStrings(string quality, string? expected)
    {
        var actual = MpvCommandBuilder.BuildYtdlFormat(quality);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void BuildYtdlFormat_WithPreferredCodec_GeneratesFallbackChain()
    {
        var av1_1080 = MpvCommandBuilder.BuildYtdlFormat("1080p", PreferredVideoCodec.Av1);
        Assert.Equal(
            "bestvideo[vcodec^=av01][height<=1080]+bestaudio/bestvideo[height<=1080]+bestaudio/best[height<=1080]",
            av1_1080);

        var av1_best = MpvCommandBuilder.BuildYtdlFormat("Best", PreferredVideoCodec.Av1);
        Assert.Equal("bestvideo[vcodec^=av01]+bestaudio/bestvideo+bestaudio/best", av1_best);

        var vp9_1080 = MpvCommandBuilder.BuildYtdlFormat("1080p", PreferredVideoCodec.Vp9);
        Assert.Equal(
            "bestvideo[vcodec^=vp09][height<=1080]+bestaudio/bestvideo[vcodec^=vp9][height<=1080]+bestaudio/bestvideo[height<=1080]+bestaudio/best[height<=1080]",
            vp9_1080);

        var h264_720 = MpvCommandBuilder.BuildYtdlFormat("720p", PreferredVideoCodec.H264);
        Assert.Equal(
            "bestvideo[vcodec^=avc1][height<=720]+bestaudio/bestvideo[vcodec^=h264][height<=720]+bestaudio/bestvideo[height<=720]+bestaudio/best[height<=720]",
            h264_720);
    }
}