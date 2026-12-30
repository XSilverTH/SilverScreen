using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Downloads;
using SilverScreen.Infrastructure.Preferences;

namespace SilverScreen.Tests.Downloads;

public sealed class JsonLibraryServiceTests : IDisposable
{
    private readonly string _libraryDirA;
    private readonly string _libraryDirB;
    private readonly string _prefsPath;
    private readonly string _tempRoot;

    public JsonLibraryServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"silverscreen-lib-test-{Guid.NewGuid():N}");
        _prefsPath = Path.Combine(_tempRoot, "preferences.json");
        _libraryDirA = Path.Combine(_tempRoot, "LibraryA");
        _libraryDirB = Path.Combine(_tempRoot, "LibraryB");
        Directory.CreateDirectory(_libraryDirA);
        Directory.CreateDirectory(_libraryDirB);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, true);
        }
        catch
        {
        }
    }

    [Fact]
    public async Task BundleTracksAndMetadata_PersistAndRestoreCleanly()
    {
        var prefsService = new FilePreferencesService(_prefsPath);
        prefsService.SavePreferences(new AppPreferences { LibraryDirectory = _libraryDirA });

        using var library = new JsonLibraryService(prefsService);
        var video = new VideoSummary("dQw4w9WgXcQ", "Sample", "Channel", TimeSpan.FromMinutes(3), "", false);
        var bundleDir = library.GetBundleDirectory(video.Id);
        Directory.CreateDirectory(bundleDir);

        var videoPath = Path.Combine(bundleDir, "video_1080p_vp9.webm");
        var audioPath = Path.Combine(bundleDir, "audio_en.m4a");
        var subPath = Path.Combine(bundleDir, "sub_en.ass");
        await File.WriteAllTextAsync(videoPath, "video-bytes");
        await File.WriteAllTextAsync(audioPath, "audio-bytes");
        await File.WriteAllTextAsync(subPath, "[Script Info]");

        var now = DateTimeOffset.UtcNow;
        await library.AddVideoTrackAsync(video,
            new LibraryVideoTrack("1080p", 1080, "vp9", Path.GetRelativePath(_libraryDirA, videoPath), 11, now));
        await library.AddAudioTrackAsync(video,
            new LibraryAudioTrack("en.4", "en", "English", true, false, Path.GetRelativePath(_libraryDirA, audioPath),
                11, now));
        await library.AddSubtitleTrackAsync(video,
            new LibrarySubtitleTrack("en", "English", false, true, Path.GetRelativePath(_libraryDirA, subPath), 13,
                now));

        await library.SaveMetadataAsync(video.Id, new LibraryBundleMetadata(
            new YouTubeVideoDetails("Static description", 1000, now, "Sample", "Channel"),
            [
                new SponsorBlockSegment("seg1", TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(25),
                    SponsorBlockCategories.Sponsor)
            ],
            now));

        await library.SaveLocalProgressAsync(video.Id,
            new LocalPlaybackProgress(TimeSpan.FromSeconds(42), TimeSpan.FromMinutes(3), false, now));

        var indexPath = Path.Combine(_libraryDirA, JsonLibraryService.IndexFileName);
        Assert.True(File.Exists(indexPath));
        var rawJson = await File.ReadAllTextAsync(indexPath);
        Assert.DoesNotContain("\n", rawJson);

        using var reloaded = new JsonLibraryService(prefsService);
        var loaded = reloaded.TryGetPlayableEntry("dQw4w9WgXcQ");
        Assert.NotNull(loaded);
        Assert.Equal("1080p", loaded.QualityLabel);
        Assert.Single(loaded.VideoTracks);
        Assert.Single(loaded.AudioTracks);
        Assert.Single(loaded.SubtitleTracks);
        Assert.True(loaded.SubtitleTracks[0].IsStyledAss);
        Assert.Equal(TimeSpan.FromSeconds(42), loaded.LocalProgress?.Position);
        Assert.Equal(videoPath, loaded.ToPlayableVideoSummary(_libraryDirA).LocalFilePath);

        var meta = await reloaded.LoadMetadataAsync("dQw4w9WgXcQ");
        Assert.NotNull(meta);
        Assert.Equal("Static description", meta.Details?.Description);
        Assert.Single(meta.SponsorBlockSegments!);
    }

    [Fact]
    public async Task RemoveLastMediaTrack_DeletesBundleDirectoryAndRemovesEntry()
    {
        var prefsService = new FilePreferencesService(_prefsPath);
        prefsService.SavePreferences(new AppPreferences { LibraryDirectory = _libraryDirA });

        using var library = new JsonLibraryService(prefsService);
        var video = new VideoSummary("dQw4w9WgXcQ", "Sample", "Channel", TimeSpan.FromMinutes(3), "", false);
        var bundleDir = library.GetBundleDirectory(video.Id);
        Directory.CreateDirectory(bundleDir);
        var videoPath = Path.Combine(bundleDir, "video_720p_h264.mp4");
        await File.WriteAllTextAsync(videoPath, "video-bytes");

        await library.AddVideoTrackAsync(video,
            new LibraryVideoTrack("720p", 720, "h264", Path.GetRelativePath(_libraryDirA, videoPath), 11,
                DateTimeOffset.UtcNow));

        Assert.True(library.ContainsPlayable("dQw4w9WgXcQ"));

        await library.RemoveVideoTrackAsync("dQw4w9WgXcQ", "720p", true);

        Assert.False(library.ContainsPlayable("dQw4w9WgXcQ"));
        Assert.False(Directory.Exists(bundleDir));
    }

    [Fact]
    public async Task PreferencesChanged_LibraryDirectoryChange_SwitchesActiveIndex()
    {
        var prefsService = new FilePreferencesService(_prefsPath);
        prefsService.SavePreferences(new AppPreferences { LibraryDirectory = _libraryDirA });

        using var library = new JsonLibraryService(prefsService);
        var video = new VideoSummary("vid11111111", "A", "Chan", TimeSpan.FromMinutes(1), "", false);
        var bundleDir = library.GetBundleDirectory(video.Id);
        Directory.CreateDirectory(bundleDir);
        var fileA = Path.Combine(bundleDir, "video_1080p_av1.webm");
        await File.WriteAllTextAsync(fileA, "a");

        await library.AddVideoTrackAsync(video,
            new LibraryVideoTrack("1080p", 1080, "av1", Path.GetRelativePath(_libraryDirA, fileA), 1,
                DateTimeOffset.UtcNow));

        Assert.Single(library.Entries);

        var changedRaised = false;
        library.LibraryChanged += (_, _) => changedRaised = true;
        prefsService.SavePreferences(new AppPreferences { LibraryDirectory = _libraryDirB });

        Assert.True(changedRaised);
        Assert.Equal(_libraryDirB, library.LibraryDirectory);
        Assert.Empty(library.Entries);
    }
}