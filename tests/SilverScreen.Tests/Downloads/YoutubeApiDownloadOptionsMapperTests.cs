using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Downloads;
using YoutubeAPI.Downloads;
using YoutubeAPI.Models.Streams;
using CoreDownloadJob = SilverScreen.Core.Downloads.DownloadJob;
using CoreDownloadOptions = SilverScreen.Core.Downloads.DownloadOptions;

namespace SilverScreen.Tests.Downloads;

public sealed class YoutubeApiDownloadOptionsMapperTests
{
    private static CoreDownloadJob CreateJob(CoreDownloadOptions options, string targetDir = "/tmp/downloads")
    {
        var video = new VideoSummary("dQw4w9WgXcQ", "Test Video", "Test Channel", TimeSpan.FromMinutes(3), "", false);
        return new CoreDownloadJob(
            Guid.NewGuid(),
            video,
            options,
            targetDir,
            null,
            DownloadJobStatus.Queued,
            0,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            DateTimeOffset.UtcNow);
    }

    [Fact]
    public void Build_VideoAndAudio_MapsQualityCodecAndOutputTemplate()
    {
        var job = CreateJob(new CoreDownloadOptions
        {
            DestinationKind = DownloadDestinationKind.Library,
            MediaMode = DownloadMediaMode.VideoAndAudio,
            Quality = VideoQuality.P1080,
            PreferredCodec = PreferredVideoCodec.Av1,
            EmbedThumbnail = true
        });

        var mapped = YoutubeApiDownloadOptionsMapper.Build(job);

        Assert.Equal(DownloadMode.Combined, mapped.Mode);
        Assert.Equal(1080, mapped.MaxHeight);
        Assert.Null(mapped.AudioFormat);
        Assert.NotNull(mapped.VideoFilter);
        Assert.Equal(Path.Combine("/tmp/downloads", YoutubeApiDownloadOptionsMapper.OutputFileTemplate),
            mapped.OutputTemplate);
        Assert.Equal(DownloadConflictPolicy.Overwrite, mapped.ConflictPolicy);
        Assert.True(mapped.EmbedThumbnail);
        Assert.True(mapped.KeepPartialOnInterruption);
    }

    [Fact]
    public void Build_CustomFolder_UsesRenameConflictPolicyUnlessForceOverwrite()
    {
        var job = CreateJob(new CoreDownloadOptions
        {
            DestinationKind = DownloadDestinationKind.CustomFolder,
            CustomFolderPath = "/tmp/custom"
        }, "/tmp/custom");

        Assert.Equal(DownloadConflictPolicy.Rename, YoutubeApiDownloadOptionsMapper.Build(job).ConflictPolicy);
        Assert.Equal(DownloadConflictPolicy.Overwrite,
            YoutubeApiDownloadOptionsMapper.Build(job, forceOverwrite: true).ConflictPolicy);
    }

    [Fact]
    public void Build_AudioOnly_MapsAudioFormatAndRespectsThumbnailAndSubtitleLimits()
    {
        var opusJob = CreateJob(new CoreDownloadOptions
        {
            MediaMode = DownloadMediaMode.AudioOnly,
            Container = DownloadContainerFormat.Opus,
            SubtitleMode = DownloadSubtitleMode.Embedded,
            SubtitleLanguage = "en,ja",
            EmbedThumbnail = true
        });

        var opusMapped = YoutubeApiDownloadOptionsMapper.Build(opusJob);
        Assert.Equal(DownloadMode.AudioOnly, opusMapped.Mode);
        Assert.Null(opusMapped.MaxHeight);
        Assert.Equal("opus", opusMapped.AudioFormat);
        Assert.False(opusMapped.EmbedSubtitles);
        Assert.False(opusMapped.EmbedThumbnail);
        Assert.Equal(["en", "ja"], opusMapped.SubtitleLanguages);

        var m4aJob = CreateJob(new CoreDownloadOptions
        {
            MediaMode = DownloadMediaMode.AudioOnly,
            Container = DownloadContainerFormat.M4a,
            SubtitleMode = DownloadSubtitleMode.Embedded,
            EmbedThumbnail = true
        });

        var m4aMapped = YoutubeApiDownloadOptionsMapper.Build(m4aJob);
        Assert.Equal("m4a", m4aMapped.AudioFormat);
        Assert.True(m4aMapped.EmbedSubtitles);
        Assert.True(m4aMapped.EmbedThumbnail);
    }

    [Fact]
    public void Build_WebmVideo_DisablesThumbnailEmbedding()
    {
        var job = CreateJob(new CoreDownloadOptions
        {
            MediaMode = DownloadMediaMode.VideoAndAudio,
            Container = DownloadContainerFormat.Webm,
            EmbedThumbnail = true
        });

        var mapped = YoutubeApiDownloadOptionsMapper.Build(job);
        Assert.False(mapped.EmbedThumbnail);
    }

    [Fact]
    public void Build_IncludeCodecFilterFalse_OmitsVideoFilter()
    {
        var job = CreateJob(new CoreDownloadOptions
        {
            MediaMode = DownloadMediaMode.VideoAndAudio,
            PreferredCodec = PreferredVideoCodec.Vp9
        });

        var mapped = YoutubeApiDownloadOptionsMapper.Build(job, includeCodecFilter: false);
        Assert.Null(mapped.VideoFilter);
    }

    [Theory]
    [InlineData("", new[] { "en" })]
    [InlineData("en, ja ; fr", new[] { "en", "ja", "fr" })]
    [InlineData("en,EN", new[] { "en" })]
    public void ParseSubtitleLanguages_HandlesDelimitersAndDefaults(string input, string[] expected)
    {
        Assert.Equal(expected, YoutubeApiDownloadOptionsMapper.ParseSubtitleLanguages(input));
    }

    [Theory]
    [InlineData("av01.0.08M.08", PreferredVideoCodec.Av1, true)]
    [InlineData("vp09.00.41.08", PreferredVideoCodec.Vp9, true)]
    [InlineData("avc1.640028", PreferredVideoCodec.H264, true)]
    [InlineData("avc1.640028", PreferredVideoCodec.Av1, false)]
    public void MatchesPreferredCodec_MatchesExpectedCodecFamily(
        string videoCodec,
        PreferredVideoCodec preferred,
        bool expected)
    {
        var stream = new VideoStreamInfo(
            137,
            "https://example.invalid/video",
            "mp4",
            "video/mp4",
            1000,
            1024,
            videoCodec,
            1920,
            1080,
            30,
            "1080p",
            videoCodec);

        Assert.Equal(expected, YoutubeApiDownloadOptionsMapper.MatchesPreferredCodec(stream, preferred));
    }
}
