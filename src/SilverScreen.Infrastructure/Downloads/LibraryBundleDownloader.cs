using Serilog;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;
using SilverScreen.Infrastructure.Player;
using SilverScreen.Infrastructure.YouTube;
using YoutubeAPI.Downloads;
using YoutubeAPI.Models.Streams;
using YoutubeAPI.Models.ValueTypes;
using ApiDownloadOptions = YoutubeAPI.Downloads.DownloadOptions;
using ApiDownloadProgress = YoutubeAPI.Downloads.DownloadProgress;
using ApiDownloadResult = YoutubeAPI.Downloads.DownloadResult;
using CoreDownloadJob = SilverScreen.Core.Downloads.DownloadJob;
using CoreDownloadOptions = SilverScreen.Core.Downloads.DownloadOptions;

namespace SilverScreen.Infrastructure.Downloads;

internal sealed record BundleDownloadProgress(
    long BytesDownloaded,
    long? TotalBytes,
    double BytesPerSecond,
    TimeSpan? Eta,
    string StatusText);

/// <summary>
///     Orchestrates per-video Library bundle downloads (<c>&lt;LibraryDirectory&gt;/&lt;videoId&gt;/</c>)
///     by delegating all YouTube stream transfers to <c>YoutubeAPI.Downloads</c> (<see cref="DownloadMode.VideoOnly" />
///     and <see cref="DownloadMode.AudioOnly" />) and saving static <c>metadata.json</c>, thumbnails, and styled
///     subtitles.
/// </summary>
internal sealed class LibraryBundleDownloader(
    IYouTubeClientProvider clientProvider,
    ILibraryService libraryService,
    ISubtitleDownloadService subtitleDownloadService,
    IYouTubeMediaResolver? mediaResolver = null,
    IThumbnailService? thumbnailService = null,
    ISponsorBlockService? sponsorBlockService = null)
{
    private static readonly ILogger Logger = Log.ForContext<LibraryBundleDownloader>();

    public async Task<string> DownloadFullBundleAsync(
        CoreDownloadJob job,
        Action<BundleDownloadProgress> onProgress,
        CancellationToken cancellationToken)
    {
        var video = job.Video;
        var options = job.Options.Normalized();
        var bundleDir = libraryService.GetBundleDirectory(video.Id);
        Directory.CreateDirectory(bundleDir);

        onProgress(new BundleDownloadProgress(0, null, 0, null, "Resolving streams…"));

        var client = clientProvider.GetClient();
        var videoId = VideoId.Parse(video.Id);
        var manifest = await client.Videos
            .GetStreamManifestAsync(videoId, true, cancellationToken)
            .ConfigureAwait(false);

        var metadataTask = SaveStaticMetadataBestEffortAsync(video, cancellationToken);
        var thumbTask = CacheBundleThumbnailBestEffortAsync(video, bundleDir, cancellationToken);

        var videoStreams = ResolveTargetVideoStreams(manifest, options);
        var audioStreams = ResolveTargetAudioStreams(manifest, options);
        var subtitles = ResolveTargetSubtitles(manifest, options);

        if (videoStreams.Count == 0 && audioStreams.Count == 0)
            throw new InvalidOperationException("No downloadable video or audio streams were found for this video.");

        var totalBytes = ComputeTotalBytes(videoStreams, audioStreams);
        long completedBytes = 0;
        var relativeThumbPath = await thumbTask.ConfigureAwait(false);
        string? primaryOutputPath = null;

        // 1. Download video tracks via YoutubeAPI.Downloads (DownloadMode.VideoOnly)
        foreach (var (qualityLabel, stream) in videoStreams)
        {
            var codec = SanitizeToken(ExtractCodecName(stream.VideoCodec ?? stream.Codecs ?? "video"));
            var outputTemplate = Path.Combine(bundleDir, $"video_{SanitizeToken(qualityLabel)}_{codec}.%(ext)s");
            var targetItag = stream.Itag;

            var apiOptions = new ApiDownloadOptions
            {
                Mode = DownloadMode.VideoOnly,
                MaxHeight = stream.Height,
                VideoFilter = s => s.Itag == targetItag,
                OutputTemplate = outputTemplate,
                ConflictPolicy = DownloadConflictPolicy.Overwrite,
                KeepPartialOnInterruption = true
            };

            var bytesBeforeTrack = completedBytes;
            var result = await RunYoutubeApiDownloadAsync(
                videoId,
                apiOptions,
                p => ReportAggregateProgress(p, bytesBeforeTrack, totalBytes, $"Downloading {qualityLabel}…",
                    onProgress),
                cancellationToken).ConfigureAwait(false);

            var finalSize = new FileInfo(result.Path).Length;
            completedBytes += finalSize;
            primaryOutputPath ??= result.Path;

            var relPath = Path.GetRelativePath(libraryService.LibraryDirectory, result.Path);
            await libraryService.AddVideoTrackAsync(
                video,
                new LibraryVideoTrack(
                    qualityLabel,
                    stream.Height ?? 0,
                    codec,
                    relPath,
                    finalSize,
                    DateTimeOffset.UtcNow),
                relativeThumbPath,
                cancellationToken).ConfigureAwait(false);
        }

        // 2. Download audio tracks via YoutubeAPI.Downloads (DownloadMode.AudioOnly)
        foreach (var audioStream in audioStreams)
        {
            var trackId = GetAudioTrackId(audioStream);
            var lang = audioStream.AudioLanguage?.Trim() ?? "und";
            var displayName = !string.IsNullOrWhiteSpace(audioStream.AudioTrackDisplayName)
                ? audioStream.AudioTrackDisplayName.Trim()
                : !string.IsNullOrWhiteSpace(lang) && !string.Equals(lang, "und", StringComparison.OrdinalIgnoreCase)
                    ? lang
                    : "Default";
            var canonicalKey = LibraryAudioTrack.BuildCanonicalKey(trackId, lang, audioStream.IsAutoDubbed);
            var outputTemplate = Path.Combine(bundleDir, $"audio_{SanitizeToken(canonicalKey)}.%(ext)s");
            var targetItag = audioStream.Itag;
            var targetTrackId = audioStream.AudioTrackId;

            var apiOptions = new ApiDownloadOptions
            {
                Mode = DownloadMode.AudioOnly,
                AudioFilter = s => MatchesAudioStream(s, targetItag, targetTrackId),
                OutputTemplate = outputTemplate,
                ConflictPolicy = DownloadConflictPolicy.Overwrite,
                KeepPartialOnInterruption = true
            };

            var bytesBeforeTrack = completedBytes;
            var result = await RunYoutubeApiDownloadAsync(
                videoId,
                apiOptions,
                p => ReportAggregateProgress(p, bytesBeforeTrack, totalBytes, $"Downloading audio ({displayName})…",
                    onProgress),
                cancellationToken).ConfigureAwait(false);

            var finalSize = new FileInfo(result.Path).Length;
            completedBytes += finalSize;
            primaryOutputPath ??= result.Path;

            var relPath = Path.GetRelativePath(libraryService.LibraryDirectory, result.Path);
            await libraryService.AddAudioTrackAsync(
                video,
                new LibraryAudioTrack(
                    trackId,
                    lang,
                    displayName,
                    audioStream.IsDefault,
                    audioStream.IsAutoDubbed,
                    relPath,
                    finalSize,
                    DateTimeOffset.UtcNow),
                relativeThumbPath,
                cancellationToken).ConfigureAwait(false);
        }

        // 3. Download subtitles via YoutubeAPI caption download + styled .ass conversion
        foreach (var sub in subtitles)
        {
            onProgress(new BundleDownloadProgress(
                completedBytes, totalBytes, 0, null, $"Downloading subtitles ({sub.DisplayName})…"));

            var baseName = sub.IsAutoGenerated
                ? $"sub_{SanitizeToken(sub.LanguageCode)}_auto"
                : $"sub_{SanitizeToken(sub.LanguageCode)}";

            var result = await subtitleDownloadService.DownloadAsync(
                sub.Url,
                sub.LanguageCode,
                sub.IsAutoGenerated,
                options.StyledSubtitles,
                bundleDir,
                baseName,
                manifest.UserAgent,
                cancellationToken).ConfigureAwait(false);

            if (result is null)
                continue;

            var relPath = Path.GetRelativePath(libraryService.LibraryDirectory, result.FilePath);
            await libraryService.AddSubtitleTrackAsync(
                video,
                new LibrarySubtitleTrack(
                    sub.LanguageCode,
                    sub.DisplayName,
                    sub.IsAutoGenerated,
                    result.IsStyledAss,
                    relPath,
                    result.FileSizeBytes,
                    DateTimeOffset.UtcNow),
                relativeThumbPath,
                cancellationToken).ConfigureAwait(false);
        }

        await metadataTask.ConfigureAwait(false);
        return primaryOutputPath ?? bundleDir;
    }

    public async Task<string> DownloadSingleTrackAsync(
        CoreDownloadJob job,
        DownloadTrackTarget target,
        Action<BundleDownloadProgress> onProgress,
        CancellationToken cancellationToken)
    {
        var video = job.Video;
        var bundleDir = libraryService.GetBundleDirectory(video.Id);
        Directory.CreateDirectory(bundleDir);

        onProgress(new BundleDownloadProgress(0, null, 0, null, $"Resolving {target.DisplayLabel}…"));

        var client = clientProvider.GetClient();
        var videoId = VideoId.Parse(video.Id);
        var manifest = await client.Videos
            .GetStreamManifestAsync(videoId, true, cancellationToken)
            .ConfigureAwait(false);

        var thumbTask = libraryService.TryGetEntry(video.Id)?.RelativeThumbnailPath is null
            ? CacheBundleThumbnailBestEffortAsync(video, bundleDir, cancellationToken)
            : Task.FromResult<string?>(null);

        switch (target.Kind)
        {
            case DownloadTrackKind.Video:
            {
                var targetHeight = target.TargetHeight ?? VideoQualities.ParseTargetHeight(target.Key);
                var stream = YouTubeStreamSelector.SelectVideoStreamForDownload(
                    manifest, targetHeight, job.Options.PreferredCodec);
                if (stream is null)
                    throw new InvalidOperationException($"Video quality {target.DisplayLabel} is not available.");

                var qualityLabel = FormatVideoQualityLabel(stream);
                var codec = SanitizeToken(ExtractCodecName(stream.VideoCodec ?? stream.Codecs ?? "video"));
                var outputTemplate = Path.Combine(bundleDir, $"video_{SanitizeToken(qualityLabel)}_{codec}.%(ext)s");
                var targetItag = stream.Itag;

                var apiOptions = new ApiDownloadOptions
                {
                    Mode = DownloadMode.VideoOnly,
                    MaxHeight = stream.Height,
                    VideoFilter = s => s.Itag == targetItag,
                    OutputTemplate = outputTemplate,
                    ConflictPolicy = DownloadConflictPolicy.Overwrite,
                    KeepPartialOnInterruption = true
                };

                var result = await RunYoutubeApiDownloadAsync(
                    videoId,
                    apiOptions,
                    p => ReportAggregateProgress(p, 0, p.TotalBytes, $"Downloading {qualityLabel}…", onProgress),
                    cancellationToken).ConfigureAwait(false);

                var finalSize = new FileInfo(result.Path).Length;
                var relPath = Path.GetRelativePath(libraryService.LibraryDirectory, result.Path);
                var relThumb = await thumbTask.ConfigureAwait(false);
                await libraryService.AddVideoTrackAsync(
                    video,
                    new LibraryVideoTrack(qualityLabel, stream.Height ?? 0, codec, relPath, finalSize,
                        DateTimeOffset.UtcNow),
                    relThumb,
                    cancellationToken).ConfigureAwait(false);
                return result.Path;
            }
            case DownloadTrackKind.Audio:
            {
                var audioStream = YouTubeStreamSelector.SelectAudioStreamForDownload(manifest, target.Key);
                if (audioStream is null)
                    throw new InvalidOperationException($"Audio track {target.DisplayLabel} is not available.");

                var trackId = GetAudioTrackId(audioStream);
                var lang = audioStream.AudioLanguage?.Trim() ?? target.LanguageCode ?? "und";
                var displayName = !string.IsNullOrWhiteSpace(audioStream.AudioTrackDisplayName)
                    ? audioStream.AudioTrackDisplayName.Trim()
                    : target.DisplayLabel;
                var canonicalKey = LibraryAudioTrack.BuildCanonicalKey(trackId, lang, audioStream.IsAutoDubbed);
                var outputTemplate = Path.Combine(bundleDir, $"audio_{SanitizeToken(canonicalKey)}.%(ext)s");
                var targetItag = audioStream.Itag;
                var targetTrackId = audioStream.AudioTrackId;

                var apiOptions = new ApiDownloadOptions
                {
                    Mode = DownloadMode.AudioOnly,
                    AudioFilter = s => MatchesAudioStream(s, targetItag, targetTrackId),
                    OutputTemplate = outputTemplate,
                    ConflictPolicy = DownloadConflictPolicy.Overwrite,
                    KeepPartialOnInterruption = true
                };

                var result = await RunYoutubeApiDownloadAsync(
                    videoId,
                    apiOptions,
                    p => ReportAggregateProgress(p, 0, p.TotalBytes, $"Downloading {displayName}…", onProgress),
                    cancellationToken).ConfigureAwait(false);

                var finalSize = new FileInfo(result.Path).Length;
                var relPath = Path.GetRelativePath(libraryService.LibraryDirectory, result.Path);
                var relThumb = await thumbTask.ConfigureAwait(false);
                await libraryService.AddAudioTrackAsync(
                    video,
                    new LibraryAudioTrack(trackId, lang, displayName, audioStream.IsDefault, audioStream.IsAutoDubbed,
                        relPath, finalSize, DateTimeOffset.UtcNow),
                    relThumb,
                    cancellationToken).ConfigureAwait(false);
                return result.Path;
            }
            case DownloadTrackKind.Subtitle:
            {
                var available = YouTubeStreamSelector.GetAvailableTracks(manifest).Subtitles;
                var sub = available.FirstOrDefault(s =>
                              string.Equals(
                                  LibrarySubtitleTrack.BuildCanonicalKey(s.LanguageCode, s.IsAutoGenerated),
                                  target.Key,
                                  StringComparison.OrdinalIgnoreCase))
                          ?? available.FirstOrDefault(s =>
                              !string.IsNullOrWhiteSpace(target.LanguageCode) &&
                              string.Equals(s.LanguageCode, target.LanguageCode, StringComparison.OrdinalIgnoreCase) &&
                              s.IsAutoGenerated == target.IsAutoGenerated);

                if (sub is null)
                    throw new InvalidOperationException($"Subtitle track {target.DisplayLabel} is not available.");

                var baseName = sub.IsAutoGenerated
                    ? $"sub_{SanitizeToken(sub.LanguageCode)}_auto"
                    : $"sub_{SanitizeToken(sub.LanguageCode)}";

                var result = await subtitleDownloadService.DownloadAsync(
                    sub.Url,
                    sub.LanguageCode,
                    sub.IsAutoGenerated,
                    target.StyledSubtitles,
                    bundleDir,
                    baseName,
                    manifest.UserAgent,
                    cancellationToken).ConfigureAwait(false);

                if (result is null)
                    throw new InvalidOperationException($"Could not download subtitle track {target.DisplayLabel}.");

                var relPath = Path.GetRelativePath(libraryService.LibraryDirectory, result.FilePath);
                var relThumb = await thumbTask.ConfigureAwait(false);
                await libraryService.AddSubtitleTrackAsync(
                    video,
                    new LibrarySubtitleTrack(sub.LanguageCode, sub.DisplayName, sub.IsAutoGenerated, result.IsStyledAss,
                        relPath, result.FileSizeBytes, DateTimeOffset.UtcNow),
                    relThumb,
                    cancellationToken).ConfigureAwait(false);
                return result.FilePath;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(target));
        }
    }

    private async Task<ApiDownloadResult> RunYoutubeApiDownloadAsync(
        VideoId videoId,
        ApiDownloadOptions apiOptions,
        Action<ApiDownloadProgress> onProgress,
        CancellationToken cancellationToken)
    {
        var ytJob = clientProvider.GetClient().Downloads.CreateJob(videoId, apiOptions);
        ytJob.ProgressChanged += onProgress;
        try
        {
            await ytJob.StartAsync(cancellationToken).ConfigureAwait(false);
            return await ytJob.Completion.ConfigureAwait(false);
        }
        finally
        {
            ytJob.ProgressChanged -= onProgress;
        }
    }

    private static void ReportAggregateProgress(
        ApiDownloadProgress progress,
        long completedBytes,
        long? aggregateTotal,
        string activeStatus,
        Action<BundleDownloadProgress> onProgress)
    {
        var currentTotal = completedBytes + progress.BytesDownloaded;
        var total = aggregateTotal ?? progress.TotalBytes;
        var eta = total is > 0 && progress.BytesPerSecond > 1 && currentTotal < total.Value
            ? TimeSpan.FromSeconds((total.Value - currentTotal) / progress.BytesPerSecond)
            : progress.Eta;

        var status = progress.State switch
        {
            DownloadState.Resolving => "Resolving…",
            DownloadState.Muxing or DownloadState.PostProcessing => "Processing…",
            _ => activeStatus
        };

        onProgress(new BundleDownloadProgress(currentTotal, total, progress.BytesPerSecond, eta, status));
    }

    private static bool MatchesAudioStream(IAudioStreamInfo candidate, int targetItag, string? targetTrackId)
    {
        if (candidate.Itag != targetItag)
            return false;
        return string.IsNullOrWhiteSpace(targetTrackId) ||
               string.Equals(candidate.AudioTrackId, targetTrackId, StringComparison.OrdinalIgnoreCase);
    }

    private async Task SaveStaticMetadataBestEffortAsync(VideoSummary video, CancellationToken ct)
    {
        try
        {
            YouTubeVideoDetails? details = null;
            if (mediaResolver is not null)
            {
                var detailsResult = await mediaResolver.GetVideoDetailsAsync(video.Id, false, ct).ConfigureAwait(false);
                if (detailsResult.IsSuccess)
                    details = detailsResult.Details;
            }

            SponsorBlockSegment[]? segments = null;
            if (sponsorBlockService is not null)
                try
                {
                    var fetched = await sponsorBlockService
                        .GetSegmentsAsync(video.Id, SponsorBlockCategories.All, ct)
                        .ConfigureAwait(false);
                    if (fetched.Count > 0)
                        segments = [.. fetched];
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Logger.Debug(ex, "SponsorBlock fetch failed during bundle download for {VideoId}", video.Id);
                }

            if (details is not null || segments is { Length: > 0 })
                await libraryService.SaveMetadataAsync(
                    video.Id,
                    new LibraryBundleMetadata(details, segments, DateTimeOffset.UtcNow),
                    ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Failed to save static metadata for bundle {VideoId}", video.Id);
        }
    }

    private async Task<string?> CacheBundleThumbnailBestEffortAsync(
        VideoSummary video, string bundleDir, CancellationToken ct)
    {
        if (thumbnailService is null || string.IsNullOrWhiteSpace(video.ThumbnailUrl))
            return null;

        try
        {
            var result = await thumbnailService.GetThumbnailAsync(video, ct).ConfigureAwait(false);
            if (result is null || !File.Exists(result.LocalPath))
                return null;

            var ext = Path.GetExtension(result.LocalPath);
            if (string.IsNullOrWhiteSpace(ext)) ext = ".jpg";
            var destPath = Path.Combine(bundleDir, $"thumbnail{ext}");
            File.Copy(result.LocalPath, destPath, true);
            return Path.GetRelativePath(libraryService.LibraryDirectory, destPath);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Failed to cache bundle thumbnail for {VideoId}", video.Id);
            return null;
        }
    }

    private static List<(string QualityLabel, VideoStreamInfo Stream)> ResolveTargetVideoStreams(
        StreamManifest manifest,
        CoreDownloadOptions options)
    {
        if (options.MediaMode == DownloadMediaMode.AudioOnly)
            return [];

        var result = new List<(string QualityLabel, VideoStreamInfo Stream)>();
        var seenLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (options.SelectedQualities is { Length: > 0 } selected)
        {
            foreach (var q in selected)
            {
                if (string.Equals(q, "Audio", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(q, "Audio only", StringComparison.OrdinalIgnoreCase))
                    continue;

                var height = VideoQualities.ParseTargetHeight(q);
                var stream =
                    YouTubeStreamSelector.SelectVideoStreamForDownload(manifest, height, options.PreferredCodec);
                if (stream is null) continue;
                var label = FormatVideoQualityLabel(stream);
                if (seenLabels.Add(label))
                    result.Add((label, stream));
            }

            return result;
        }

        var defaultStream = YouTubeStreamSelector.SelectVideoStreamForDownload(
            manifest, options.Quality.GetTargetHeight(), options.PreferredCodec);
        if (defaultStream is not null)
        {
            var label = FormatVideoQualityLabel(defaultStream);
            result.Add((label, defaultStream));
        }

        return result;
    }

    private static List<AudioStreamInfo> ResolveTargetAudioStreams(
        StreamManifest manifest,
        CoreDownloadOptions options)
    {
        var result = new List<AudioStreamInfo>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (options.SelectedAudioTrackIds is { Length: > 0 } selectedIds)
            foreach (var id in selectedIds)
            {
                var stream = YouTubeStreamSelector.SelectAudioStreamForDownload(manifest, id);
                if (stream is null) continue;
                var key = LibraryAudioTrack.BuildCanonicalKey(GetAudioTrackId(stream), stream.AudioLanguage,
                    stream.IsAutoDubbed);
                if (seenKeys.Add(key))
                    result.Add(stream);
            }

        if (result.Count == 0)
        {
            var fallback = YouTubeStreamSelector.SelectAudioStreamForDownload(manifest);
            if (fallback is not null)
                result.Add(fallback);
        }

        return result;
    }

    private static List<ResolvedSubtitleTrack> ResolveTargetSubtitles(
        StreamManifest manifest,
        CoreDownloadOptions options)
    {
        var available = YouTubeStreamSelector.GetAvailableTracks(manifest).Subtitles;
        if (available.Count == 0)
            return [];

        var result = new List<ResolvedSubtitleTrack>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (options.SelectedSubtitleKeys is { Length: > 0 } explicitKeys)
        {
            foreach (var key in explicitKeys)
            {
                var match = available.FirstOrDefault(s =>
                    string.Equals(
                        LibrarySubtitleTrack.BuildCanonicalKey(s.LanguageCode, s.IsAutoGenerated),
                        key,
                        StringComparison.OrdinalIgnoreCase));
                if (match is not null &&
                    seen.Add(LibrarySubtitleTrack.BuildCanonicalKey(match.LanguageCode, match.IsAutoGenerated)))
                    result.Add(match);
            }

            return result;
        }

        if (options.SubtitleMode == DownloadSubtitleMode.None)
            return result;

        var langs = YoutubeApiDownloadOptionsMapper.ParseSubtitleLanguages(options.SubtitleLanguage);
        foreach (var lang in langs)
        {
            var match = available.FirstOrDefault(s =>
                            !s.IsAutoGenerated &&
                            string.Equals(s.LanguageCode, lang, StringComparison.OrdinalIgnoreCase))
                        ?? available.FirstOrDefault(s =>
                            string.Equals(s.LanguageCode, lang, StringComparison.OrdinalIgnoreCase));
            if (match is not null &&
                seen.Add(LibrarySubtitleTrack.BuildCanonicalKey(match.LanguageCode, match.IsAutoGenerated)))
                result.Add(match);
        }

        return result;
    }

    private static long? ComputeTotalBytes(
        List<(string QualityLabel, VideoStreamInfo Stream)> videoStreams,
        List<AudioStreamInfo> audioStreams)
    {
        long total = 0;
        var hasAny = false;
        foreach (var (_, v) in videoStreams)
            if (v.ContentLength is > 0)
            {
                total += v.ContentLength.Value;
                hasAny = true;
            }
            else
            {
                return null;
            }

        foreach (var a in audioStreams)
            if (a.ContentLength is > 0)
            {
                total += a.ContentLength.Value;
                hasAny = true;
            }
            else
            {
                return null;
            }

        return hasAny ? total : null;
    }

    private static string FormatVideoQualityLabel(VideoStreamInfo stream)
    {
        var h = stream.Height ?? 0;
        var fps = stream.Framerate ?? 0;
        return h > 0 ? fps > 30 ? $"{h}p{fps}" : $"{h}p" : "Video";
    }

    private static string GetAudioTrackId(AudioStreamInfo stream)
    {
        if (!string.IsNullOrWhiteSpace(stream.AudioTrackId))
            return stream.AudioTrackId.Trim();
        return !string.IsNullOrWhiteSpace(stream.AudioLanguage)
            ? stream.AudioLanguage.Trim()
            : "default";
    }

    private static string ExtractCodecName(string raw)
    {
        var dot = raw.IndexOf('.');
        var head = dot > 0 ? raw[..dot] : raw;
        return head.ToLowerInvariant() switch
        {
            "av01" => "av1",
            "vp09" or "vp9" => "vp9",
            "avc1" => "h264",
            _ => head.ToLowerInvariant()
        };
    }

    private static string SanitizeToken(string value)
    {
        var chars = value.Trim().Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray();
        var s = new string(chars).Trim('_');
        return string.IsNullOrWhiteSpace(s) ? "track" : s;
    }
}