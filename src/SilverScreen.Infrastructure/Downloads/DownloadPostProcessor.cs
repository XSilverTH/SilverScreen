using System.Diagnostics;
using System.Globalization;
using System.Text;
using Serilog;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;

namespace SilverScreen.Infrastructure.Downloads;

/// <summary>
///     Optional <c>ffmpeg</c> post-processing for downloaded media: explicit video container remuxing,
///     metadata tagging, and SponsorBlock chapter marking / segment stripping for external folder downloads.
/// </summary>
internal static class DownloadPostProcessor
{
    private static readonly ILogger Logger = Log.ForContext(typeof(DownloadPostProcessor));

    public static async Task<string> ProcessAsync(
        DownloadJob job,
        string inputPath,
        IReadOnlyList<SponsorBlockSegment> sponsorBlockSegments,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
            return inputPath;

        var options = job.Options.Normalized();
        var currentExt = Path.GetExtension(inputPath).TrimStart('.').ToLowerInvariant();
        var targetExt = ResolveTargetExtension(options, currentExt);
        var needsRemux = !string.Equals(currentExt, targetExt, StringComparison.OrdinalIgnoreCase);
        var needsMetadata = options.EmbedMetadata;

        var applySponsorBlock = options.DestinationKind == DownloadDestinationKind.CustomFolder &&
                                options.SponsorBlockMode != SponsorBlockDownloadMode.Off &&
                                sponsorBlockSegments.Count > 0;
        var markChapters = applySponsorBlock && options.SponsorBlockMode == SponsorBlockDownloadMode.MarkAsChapters;
        var stripSegments = applySponsorBlock && options.SponsorBlockMode == SponsorBlockDownloadMode.Strip;

        if (!needsRemux && !needsMetadata && !markChapters && !stripSegments)
            return inputPath;

        var ffmpegPath = FindFfmpegExecutable();
        if (ffmpegPath is null)
        {
            Logger.Debug("Skipping ffmpeg post-processing for {VideoId}: ffmpeg not found on PATH", job.Video.Id);
            return inputPath;
        }

        var directory = Path.GetDirectoryName(inputPath)!;
        var baseName = Path.GetFileNameWithoutExtension(inputPath);
        var finalPath = Path.Combine(directory, $"{baseName}.{targetExt}");
        var tempOutput = Path.Combine(directory, $".{baseName}.post-{Guid.NewGuid():N}.{targetExt}");
        string? metadataFile = null;

        try
        {
            var args = new List<string> { "-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-i", inputPath };

            if (stripSegments && TryBuildTrimFilter(sponsorBlockSegments, job.Video.Duration,
                    options.MediaMode == DownloadMediaMode.AudioOnly, out var filterComplex, out var mapArgs))
            {
                args.Add("-filter_complex");
                args.Add(filterComplex);
                args.AddRange(mapArgs);
            }
            else
            {
                if (markChapters)
                {
                    metadataFile = Path.Combine(directory, $".{baseName}.ffmeta-{Guid.NewGuid():N}.txt");
                    await File.WriteAllTextAsync(metadataFile, BuildChaptersMetadata(sponsorBlockSegments),
                        new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
                    args.Add("-i");
                    args.Add(metadataFile);
                    args.Add("-map_metadata");
                    args.Add("1");
                }

                args.Add("-map");
                args.Add("0");
                args.Add("-c");
                args.Add("copy");
            }

            if (needsMetadata)
                AddMetadataArgs(args, job);

            args.Add(tempOutput);

            var exitCode = await RunFfmpegAsync(ffmpegPath, args, cancellationToken).ConfigureAwait(false);
            if (exitCode != 0 || !File.Exists(tempOutput))
            {
                Logger.Warning(
                    "ffmpeg post-processing failed (exit {ExitCode}) for {VideoId}; keeping downloaded file",
                    exitCode, job.Video.Id);
                return inputPath;
            }

            File.Move(tempOutput, finalPath, true);
            if (!string.Equals(finalPath, inputPath, StringComparison.Ordinal) && File.Exists(inputPath))
                TryDelete(inputPath);

            return finalPath;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Post-processing failed for {VideoId}; keeping downloaded file", job.Video.Id);
            return inputPath;
        }
        finally
        {
            if (File.Exists(tempOutput))
                TryDelete(tempOutput);
            if (metadataFile is not null && File.Exists(metadataFile))
                TryDelete(metadataFile);
        }
    }

    private static string ResolveTargetExtension(DownloadOptions options, string currentExt)
    {
        if (options.MediaMode == DownloadMediaMode.VideoAndAudio &&
            options.Container != DownloadContainerFormat.Auto &&
            !options.Container.IsAudioContainer())
            return options.Container.ToPersistedString();

        return currentExt;
    }

    private static void AddMetadataArgs(List<string> args, DownloadJob job)
    {
        if (!string.IsNullOrWhiteSpace(job.Video.Title))
        {
            args.Add("-metadata");
            args.Add($"title={job.Video.Title}");
        }

        if (!string.IsNullOrWhiteSpace(job.Video.ChannelName))
        {
            args.Add("-metadata");
            args.Add($"artist={job.Video.ChannelName}");
        }

        var watchUrl = PlaybackRequest.BuildWatchUrl(job.Video.Id);
        if (!string.IsNullOrWhiteSpace(watchUrl))
        {
            args.Add("-metadata");
            args.Add($"comment={watchUrl}");
        }
    }

    private static string BuildChaptersMetadata(IReadOnlyList<SponsorBlockSegment> segments)
    {
        var sb = new StringBuilder();
        sb.AppendLine(";FFMETADATA1");

        foreach (var seg in segments.OrderBy(static s => s.Start))
        {
            var startMs = Math.Max(0L, (long)Math.Round(seg.Start.TotalMilliseconds));
            var endMs = Math.Max(startMs + 1, (long)Math.Round(seg.End.TotalMilliseconds));
            sb.AppendLine("[CHAPTER]");
            sb.AppendLine("TIMEBASE=1/1000");
            sb.Append("START=").AppendLine(startMs.ToString(CultureInfo.InvariantCulture));
            sb.Append("END=").AppendLine(endMs.ToString(CultureInfo.InvariantCulture));
            sb.Append("title=[SponsorBlock]: ").AppendLine(EscapeFfMetadata(seg.Category));
        }

        return sb.ToString();
    }

    private static string EscapeFfMetadata(string value)
    {
        return value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("=", "\\=", StringComparison.Ordinal)
            .Replace(";", "\\;", StringComparison.Ordinal)
            .Replace("#", "\\#", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Replace("\r", "", StringComparison.Ordinal);
    }

    private static bool TryBuildTrimFilter(
        IReadOnlyList<SponsorBlockSegment> segments,
        TimeSpan duration,
        bool audioOnly,
        out string filterComplex,
        out List<string> mapArgs)
    {
        filterComplex = string.Empty;
        mapArgs = [];

        var totalSeconds = duration.TotalSeconds;
        var merged = MergeSegments(segments);
        if (merged.Count == 0)
            return false;

        var keep = new List<(double Start, double? End)>();
        var cursor = 0.0;
        foreach (var (start, end) in merged)
        {
            if (start > cursor + 0.05)
                keep.Add((cursor, start));
            cursor = Math.Max(cursor, end);
        }

        if (totalSeconds <= 0 || cursor < totalSeconds - 0.05)
            keep.Add((cursor, null));

        if (keep.Count == 0)
            return false;

        var sb = new StringBuilder();
        var concatInputs = new StringBuilder();
        for (var i = 0; i < keep.Count; i++)
        {
            var (start, end) = keep[i];
            var trimSpec = end.HasValue
                ? $"start={start.ToString("0.###", CultureInfo.InvariantCulture)}:end={end.Value.ToString("0.###", CultureInfo.InvariantCulture)}"
                : $"start={start.ToString("0.###", CultureInfo.InvariantCulture)}";

            if (!audioOnly)
            {
                sb.Append($"[0:v]trim={trimSpec},setpts=PTS-STARTPTS[v{i}];");
                sb.Append($"[0:a]atrim={trimSpec},asetpts=PTS-STARTPTS[a{i}];");
                concatInputs.Append($"[v{i}][a{i}]");
            }
            else
            {
                sb.Append($"[0:a]atrim={trimSpec},asetpts=PTS-STARTPTS[a{i}];");
                concatInputs.Append($"[a{i}]");
            }
        }

        if (!audioOnly)
        {
            sb.Append($"{concatInputs}concat=n={keep.Count}:v=1:a=1[outv][outa]");
            mapArgs.Add("-map");
            mapArgs.Add("[outv]");
            mapArgs.Add("-map");
            mapArgs.Add("[outa]");
        }
        else
        {
            sb.Append($"{concatInputs}concat=n={keep.Count}:v=0:a=1[outa]");
            mapArgs.Add("-map");
            mapArgs.Add("[outa]");
        }

        filterComplex = sb.ToString();
        return true;
    }

    private static List<(double Start, double End)> MergeSegments(IReadOnlyList<SponsorBlockSegment> segments)
    {
        var ordered = segments
            .Where(static s => s.End > s.Start && s.Start >= TimeSpan.Zero)
            .OrderBy(static s => s.Start)
            .ToList();

        var merged = new List<(double Start, double End)>();
        foreach (var seg in ordered)
        {
            var start = seg.Start.TotalSeconds;
            var end = seg.End.TotalSeconds;
            if (merged.Count == 0 || start > merged[^1].End)
                merged.Add((start, end));
            else
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, end));
        }

        return merged;
    }

    private static async Task<int> RunFfmpegAsync(
        string executable,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in arguments)
            startInfo.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
            return -1;

        var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(true);
            }
            catch
            {
            }

            try
            {
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
            }
            catch
            {
            }

            throw;
        }

        await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
        return process.ExitCode;
    }

    internal static string? FindFfmpegExecutable()
    {
        var configured = Environment.GetEnvironmentVariable("YTAPI_FFMPEG_PATH");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var found = FindExecutable(configured.Trim());
            if (found is not null)
                return found;
        }

        var name = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        var local = Path.Combine(AppContext.BaseDirectory, name);
        if (File.Exists(local))
            return local;

        return FindExecutable(name);
    }

    private static string? FindExecutable(string path)
    {
        if (Path.IsPathRooted(path) || path.Contains(Path.DirectorySeparatorChar) ||
            path.Contains(Path.AltDirectorySeparatorChar))
            return File.Exists(path) ? Path.GetFullPath(path) : null;

        var dirs = Environment.GetEnvironmentVariable("PATH")
            ?.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries) ?? [];
        foreach (var dir in dirs)
        {
            var candidate = Path.Combine(dir.Trim('"'), path);
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
        }
    }
}
