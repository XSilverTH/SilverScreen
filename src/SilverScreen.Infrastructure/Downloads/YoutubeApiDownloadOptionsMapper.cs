using SilverScreen.Core.Downloads;
using SilverScreen.Core.Preferences;
using YoutubeAPI.Downloads;
using YoutubeAPI.Models.Streams;
using ApiDownloadOptions = YoutubeAPI.Downloads.DownloadOptions;
using CoreDownloadJob = SilverScreen.Core.Downloads.DownloadJob;
using CoreDownloadOptions = SilverScreen.Core.Downloads.DownloadOptions;

namespace SilverScreen.Infrastructure.Downloads;

/// <summary>
///     Maps SilverScreen's user-facing <see cref="CoreDownloadOptions" /> to
///     <see cref="ApiDownloadOptions" /> consumed by <c>YoutubeAPI.Downloads</c>.
/// </summary>
public static class YoutubeApiDownloadOptionsMapper
{
    public const string OutputFileTemplate = "%(title)s [%(id)s].%(ext)s";

    public static ApiDownloadOptions Build(
        CoreDownloadJob job,
        bool includeCodecFilter = true,
        bool forceOverwrite = false)
    {
        ArgumentNullException.ThrowIfNull(job);

        var options = job.Options.Normalized();
        var isAudioOnly = options.MediaMode == DownloadMediaMode.AudioOnly;
        var audioFormat = isAudioOnly && options.Container != DownloadContainerFormat.Auto &&
                          options.Container.IsAudioContainer()
            ? options.Container.ToPersistedString()
            : null;

        var handledByStyledSubtitles = !isAudioOnly && options.StyledSubtitles;
        var subtitleLanguages = options.SubtitleMode != DownloadSubtitleMode.None && !handledByStyledSubtitles
            ? ParseSubtitleLanguages(options.SubtitleLanguage)
            : null;

        var embedSubtitles = options.SubtitleMode == DownloadSubtitleMode.Embedded &&
                             !handledByStyledSubtitles &&
                             CanEmbedSubtitles(isAudioOnly, audioFormat);

        var embedThumbnail = options.EmbedThumbnail &&
                             CanEmbedThumbnail(isAudioOnly, options.Container, audioFormat);

        Func<IVideoStreamInfo, bool>? videoFilter = !isAudioOnly &&
                                                    includeCodecFilter &&
                                                    options.PreferredCodec != PreferredVideoCodec.Any
            ? stream => MatchesPreferredCodec(stream, options.PreferredCodec)
            : null;

        var conflictPolicy = forceOverwrite || options.DestinationKind == DownloadDestinationKind.Library
            ? DownloadConflictPolicy.Overwrite
            : DownloadConflictPolicy.Rename;

        return new ApiDownloadOptions
        {
            Mode = isAudioOnly ? DownloadMode.AudioOnly : DownloadMode.Combined,
            MaxHeight = isAudioOnly ? null : options.Quality.GetTargetHeight(),
            AudioFormat = audioFormat,
            VideoFilter = videoFilter,
            OutputTemplate = Path.Combine(job.TargetDirectory, OutputFileTemplate),
            ConflictPolicy = conflictPolicy,
            SubtitleLanguages = subtitleLanguages,
            EmbedSubtitles = embedSubtitles,
            EmbedThumbnail = embedThumbnail,
            KeepPartialOnInterruption = true
        };
    }

    private static bool CanEmbedSubtitles(bool isAudioOnly, string? audioFormat)
    {
        if (!isAudioOnly)
            return true;

        return audioFormat is not ("mp3" or "opus" or "flac");
    }

    private static bool CanEmbedThumbnail(bool isAudioOnly, DownloadContainerFormat container, string? audioFormat)
    {
        if (isAudioOnly)
            return !string.Equals(audioFormat, "opus", StringComparison.OrdinalIgnoreCase);

        return container != DownloadContainerFormat.Webm;
    }

    public static IReadOnlyList<string> ParseSubtitleLanguages(string? rawLanguages)
    {
        if (string.IsNullOrWhiteSpace(rawLanguages))
            return ["en"];

        var parsed = rawLanguages
            .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(static s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return parsed.Length > 0 ? parsed : ["en"];
    }

    public static bool MatchesPreferredCodec(IVideoStreamInfo stream, PreferredVideoCodec codec)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return codec.MatchesStreamCodec(stream.VideoCodec ?? stream.Codecs ?? stream.MimeType);
    }
}