using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using SilverScreen.Core.Common;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;

namespace SilverScreen.Infrastructure.Player;

public sealed record MpvPlaybackCommand(string ExecutablePath, IReadOnlyList<string> Arguments);

public static partial class MpvCommandBuilder
{
    /// <summary>
    ///     Builds the external-mpv argv for the FULL queue snapshot: watch URLs plus cookie
    ///     lease plus ytdl-format plus IPC endpoint. mpv+yt-dlp fetch formats and advance the
    ///     playlist itself. Resolved direct URLs are never used here. Pure: no I/O.
    /// </summary>
    public static MpvPlaybackCommand Build(PlaybackRequest request, PlaybackOptions options,
        string? cookieFilePath = null, string? inputIpcServerPath = null,
        IReadOnlyList<string>? playbackUrls = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(options);

        if (!options.ExternalMpvEnabled)
            throw new InvalidOperationException("External MPV playback is disabled.");

        if (string.IsNullOrWhiteSpace(options.MpvExecutablePath))
            throw new InvalidOperationException(RuntimeDependencyGuidance.MpvUnavailable(options.MpvExecutablePath));

        // Throws PlaybackRequest.EmptyQueueMessage when the snapshot is empty; the service
        // returns that text as the status string instead of throwing out of PlayAsync.
        playbackUrls ??= GetPlaybackUrls(request);
        if (playbackUrls.Count != request.Videos.Length)
            throw new ArgumentException("Playback URL count must match the request queue.", nameof(playbackUrls));

        var arguments = new List<string>();
        if (options.Fullscreen)
            arguments.Add("--fs");

        var hasRemoteTargets = playbackUrls.Any(static url => !IsLocalFileTarget(url));
        if (hasRemoteTargets)
        {
            var ytdlRawOptions = new List<string>();
            if (!string.IsNullOrWhiteSpace(cookieFilePath))
            {
                arguments.Add("--cookies");
                arguments.Add($"--cookies-file={cookieFilePath}");
                ytdlRawOptions.Add($"cookies={cookieFilePath}");
            }

            if (options.MarkWatchedVideos)
                ytdlRawOptions.Add("mark-watched=");

            if (ytdlRawOptions.Count > 0)
                arguments.Add($"--ytdl-raw-options={string.Join(',', ytdlRawOptions)}");

            var ytdlFormat = BuildYtdlFormat(options.VideoQuality, options.PreferredCodec);
            if (ytdlFormat is not null)
                arguments.Add($"--ytdl-format={ytdlFormat}");

            if (!string.IsNullOrWhiteSpace(options.YtDlpExecutablePath))
                arguments.Add($"--script-opts=ytdl_hook-ytdl_path={options.YtDlpExecutablePath}");
        }

        arguments.Add(options.AutoAdvanceNextVideo ? "--keep-open=yes" : "--keep-open=always");
        if (!string.IsNullOrWhiteSpace(inputIpcServerPath))
            arguments.Add($"--input-ipc-server={inputIpcServerPath}");

        if (request.EffectiveStartIndex > 0)
            arguments.Add($"--playlist-start={request.EffectiveStartIndex}");

        arguments.AddRange(playbackUrls);

        return new MpvPlaybackCommand(options.MpvExecutablePath, arguments);
    }

    public static bool IsLocalFileTarget(string? target)
    {
        return !string.IsNullOrWhiteSpace(target) && Path.IsPathFullyQualified(target);
    }

    public static IReadOnlyList<string> GetPlaybackUrls(PlaybackRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Videos.IsDefaultOrEmpty)
            throw new InvalidOperationException(PlaybackRequest.EmptyQueueMessage);

        var playbackUrls = new List<string>(request.Videos.Length);
        foreach (var video in request.Videos)
        {
            if (!string.IsNullOrWhiteSpace(video.LocalFilePath))
            {
                if (!Path.IsPathFullyQualified(video.LocalFilePath))
                    throw new InvalidOperationException("Local playback path must be an absolute path.");

                playbackUrls.Add(video.LocalFilePath);
                continue;
            }

            var playbackUrl = string.IsNullOrWhiteSpace(video.WatchUrl)
                ? PlaybackRequest.BuildWatchUrl(video.Id)
                : video.WatchUrl;

            if (string.IsNullOrWhiteSpace(playbackUrl))
                throw new InvalidOperationException("No playable URL is available.");

            if (!Uri.TryCreate(playbackUrl, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                throw new InvalidOperationException("Playback URL must be an absolute HTTP or HTTPS URL.");

            playbackUrls.Add(playbackUrl);
        }

        return playbackUrls;
    }

    /// <summary>
    ///     Single source of truth mapping a quality label and codec preference to the yt-dlp/mpv format selector.
    ///     Null means "Best" (leave the player default in place). Pure: no I/O.
    /// </summary>
    public static string? BuildYtdlFormat(string videoQuality,
        PreferredVideoCodec preferredCodec = PreferredVideoCodec.Any)
    {
        var targetHeight = ParseTargetHeight(videoQuality);
        var codecPrefix = BuildCodecTargetFormat(preferredCodec, targetHeight);

        if (targetHeight is null)
            return codecPrefix is null
                ? null
                : $"{codecPrefix}bestvideo+bestaudio/best";

        var baseFormat = $"bestvideo[height<={targetHeight.Value}]+bestaudio/best[height<={targetHeight.Value}]";
        return codecPrefix is not null ? $"{codecPrefix}{baseFormat}" : baseFormat;
    }

    internal static int? ParseTargetHeight(string? quality)
    {
        if (string.IsNullOrWhiteSpace(quality))
            return null;

        var trimmed = quality.Trim();
        if (string.Equals(trimmed, "Best", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "Auto", StringComparison.OrdinalIgnoreCase))
            return null;

        if (string.Equals(trimmed, "8k", StringComparison.OrdinalIgnoreCase)) return 4320;
        if (string.Equals(trimmed, "4k", StringComparison.OrdinalIgnoreCase)) return 2160;
        if (string.Equals(trimmed, "2k", StringComparison.OrdinalIgnoreCase)) return 1440;

        var knownQualityHeight = VideoQualities.Parse(trimmed).GetTargetHeight();
        if (knownQualityHeight.HasValue) return knownQualityHeight;

        var match = HeightRegex().Match(trimmed);
        if (match.Success && int.TryParse(match.Groups["height"].ValueSpan, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var h))
            return h;

        var bareNumberMatch = BareNumberRegex().Match(trimmed);
        if (bareNumberMatch.Success && int.TryParse(bareNumberMatch.ValueSpan, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var bareH))
            return bareH;

        if (trimmed.Contains("8K", StringComparison.OrdinalIgnoreCase) || trimmed.Contains("4320")) return 4320;
        if (trimmed.Contains("4K", StringComparison.OrdinalIgnoreCase) || trimmed.Contains("2160")) return 2160;
        if (trimmed.Contains("2K", StringComparison.OrdinalIgnoreCase) || trimmed.Contains("1440")) return 1440;

        return null;
    }

    private static string? BuildCodecTargetFormat(PreferredVideoCodec codec, int? targetHeight)
    {
        var heightCondition = targetHeight.HasValue ? $"[height<={targetHeight.Value}]" : string.Empty;

        return codec switch
        {
            PreferredVideoCodec.Av1 => $"bestvideo[vcodec^=av01]{heightCondition}+bestaudio/",
            PreferredVideoCodec.Vp9 =>
                $"bestvideo[vcodec^=vp09]{heightCondition}+bestaudio/bestvideo[vcodec^=vp9]{heightCondition}+bestaudio/",
            PreferredVideoCodec.H264 =>
                $"bestvideo[vcodec^=avc1]{heightCondition}+bestaudio/bestvideo[vcodec^=h264]{heightCondition}+bestaudio/",
            _ => null
        };
    }

    [GeneratedRegex(@"(?<height>\d{2,4})p", RegexOptions.IgnoreCase, "en-US")]
    private static partial Regex HeightRegex();

    [GeneratedRegex(@"^\d{2,4}$")]
    private static partial Regex BareNumberRegex();

    public static ProcessStartInfo BuildStartInfo(MpvPlaybackCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);

        var startInfo = new ProcessStartInfo
        {
            FileName = command.ExecutablePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var argument in command.Arguments) startInfo.ArgumentList.Add(argument);

        return startInfo;
    }
}