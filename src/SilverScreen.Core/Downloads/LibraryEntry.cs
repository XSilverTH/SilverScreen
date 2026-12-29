using System.Text.Json.Serialization;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;

namespace SilverScreen.Core.Downloads;

/// <summary>
///     Metadata record persisted in the Library's hidden index for a downloaded video bundle.
///     Each video owns a folder under the Library directory containing elementary video, audio,
///     and subtitle tracks plus static <c>metadata.json</c> and thumbnail assets.
/// </summary>
public sealed record LibraryEntry(
    VideoSummary Video,
    string RelativeBundleDirectory,
    string? RelativeThumbnailPath,
    DateTimeOffset DownloadedAt,
    LibraryVideoTrack[] VideoTracks,
    LibraryAudioTrack[] AudioTracks,
    LibrarySubtitleTrack[] SubtitleTracks,
    LocalPlaybackProgress? LocalProgress = null)
{
    public const string MetadataFileName = "metadata.json";

    [JsonIgnore]
    public long FileSizeBytes =>
        VideoTracks.Sum(static t => Math.Max(0, t.FileSizeBytes)) +
        AudioTracks.Sum(static t => Math.Max(0, t.FileSizeBytes)) +
        SubtitleTracks.Sum(static t => Math.Max(0, t.FileSizeBytes));

    [JsonIgnore]
    public bool HasVideo => VideoTracks.Length > 0;

    [JsonIgnore]
    public bool HasAudio => AudioTracks.Length > 0;

    [JsonIgnore]
    public DownloadMediaMode MediaMode => HasVideo ? DownloadMediaMode.VideoAndAudio : DownloadMediaMode.AudioOnly;

    [JsonIgnore]
    public string QualityLabel
    {
        get
        {
            if (VideoTracks.Length == 0)
                return "Audio";

            var best = VideoTracks.OrderByDescending(static t => t.Height).First();
            return best.QualityLabel;
        }
    }

    public string FormatBadgeLabel()
    {
        if (VideoTracks.Length == 0)
            return "Audio";

        var best = VideoTracks.OrderByDescending(static t => t.Height).First().QualityLabel;
        return VideoTracks.Length == 1
            ? best
            : $"{best} (+{VideoTracks.Length - 1})";
    }

    public string ResolveBundleDirectory(string libraryDirectory) =>
        LibraryPathHelper.Resolve(libraryDirectory, RelativeBundleDirectory);

    public string ResolveMetadataPath(string libraryDirectory) =>
        Path.Combine(ResolveBundleDirectory(libraryDirectory), MetadataFileName);

    public string? ResolveThumbnailPath(string libraryDirectory)
    {
        if (string.IsNullOrWhiteSpace(RelativeThumbnailPath))
            return null;

        return LibraryPathHelper.Resolve(libraryDirectory, RelativeThumbnailPath);
    }

    public LibraryVideoTrack? GetPreferredVideoTrack(string libraryDirectory, string? requestedQuality = null)
    {
        var available = VideoTracks
            .Where(t => t.IsAvailable(libraryDirectory))
            .OrderByDescending(static t => t.Height)
            .ToArray();

        if (available.Length == 0)
            return null;

        if (!string.IsNullOrWhiteSpace(requestedQuality) &&
            !string.Equals(requestedQuality, "Best", StringComparison.OrdinalIgnoreCase))
        {
            var exact = available.FirstOrDefault(t =>
                string.Equals(t.QualityLabel, requestedQuality, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
                return exact;
        }

        return available[0];
    }

    public LibraryAudioTrack? GetPreferredAudioTrack(string libraryDirectory, string? preferredTrackId = null)
    {
        var available = AudioTracks
            .Where(t => t.IsAvailable(libraryDirectory))
            .ToArray();

        if (available.Length == 0)
            return null;

        if (!string.IsNullOrWhiteSpace(preferredTrackId))
        {
            var exact = available.FirstOrDefault(t =>
                string.Equals(t.TrackId, preferredTrackId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(t.CanonicalKey, preferredTrackId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(t.LanguageCode, preferredTrackId, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
                return exact;
        }

        return available.FirstOrDefault(static t => t.IsDefault)
               ?? available.FirstOrDefault(static t => !t.IsAutoDubbed)
               ?? available[0];
    }

    public string ResolveFilePath(string libraryDirectory)
    {
        if (GetPreferredVideoTrack(libraryDirectory) is { } video)
            return video.ResolveFilePath(libraryDirectory);

        if (GetPreferredAudioTrack(libraryDirectory) is { } audio)
            return audio.ResolveFilePath(libraryDirectory);

        return ResolveBundleDirectory(libraryDirectory);
    }

    public bool IsFileAvailable(string libraryDirectory)
    {
        if (string.IsNullOrWhiteSpace(libraryDirectory))
            return false;

        return VideoTracks.Any(t => t.IsAvailable(libraryDirectory)) ||
               AudioTracks.Any(t => t.IsAvailable(libraryDirectory));
    }

    public VideoSummary ToPlayableVideoSummary(string libraryDirectory)
    {
        var primaryPath = ResolveFilePath(libraryDirectory);
        var progress = LocalProgress?.ToYouTubePlaybackProgress() ?? Video.PlaybackProgress;
        return Video with
        {
            LocalFilePath = primaryPath,
            PlaybackProgress = progress
        };
    }
}
