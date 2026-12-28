using System.Diagnostics;
using SilverScreen.Core.Common;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;

namespace SilverScreen.Infrastructure.Player;

public sealed class PlaybackOptions
{
    public string MpvExecutablePath { get; init; } = AppPreferences.DefaultMpvExecutablePath;
    public bool ExternalMpvEnabled { get; init; } = true;
    public string VideoQuality { get; init; } = AppPreferences.DefaultVideoQuality.ToPersistedString();
    public PreferredVideoCodec PreferredCodec { get; init; } = PreferredVideoCodec.Any;
    public bool Fullscreen { get; init; } = true;
    public bool AutoAdvanceNextVideo { get; init; } = true;
}

public sealed record MpvPlaybackCommand(string ExecutablePath, IReadOnlyList<string> Arguments);

public static class MpvCommandBuilder
{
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

        playbackUrls ??= GetPlaybackUrls(request);
        if (playbackUrls.Count != request.Videos.Length)
            throw new ArgumentException("Playback URL count must match the request queue.", nameof(playbackUrls));

        var arguments = new List<string>();
        if (options.Fullscreen)
            arguments.Add("--fs");

        var hasRemoteTargets = playbackUrls.Any(static url => !IsLocalFileTarget(url));
        if (hasRemoteTargets)
        {
            if (!string.IsNullOrWhiteSpace(cookieFilePath))
                arguments.AddRange([
                    "--cookies",
                    $"--cookies-file={cookieFilePath}",
                    $"--ytdl-raw-options=cookies={cookieFilePath}"
                ]);

            if (BuildYtdlFormat(options.VideoQuality, options.PreferredCodec) is { } ytdlFormat)
                arguments.Add($"--ytdl-format={ytdlFormat}");
        }

        arguments.Add(options.AutoAdvanceNextVideo ? "--keep-open=yes" : "--keep-open=always");
        if (!string.IsNullOrWhiteSpace(inputIpcServerPath))
            arguments.Add($"--input-ipc-server={inputIpcServerPath}");
        if (request.EffectiveStartIndex > 0)
            arguments.Add($"--playlist-start={request.EffectiveStartIndex}");

        arguments.AddRange(playbackUrls);
        return new MpvPlaybackCommand(options.MpvExecutablePath, arguments);
    }

    private static bool IsLocalFileTarget(string? target)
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
            if (!YouTubeUrlParser.TryCreateHttpUri(playbackUrl, out _))
                throw new InvalidOperationException("Playback URL must be an absolute HTTP or HTTPS URL.");

            playbackUrls.Add(playbackUrl);
        }

        return playbackUrls;
    }

    public static string? BuildYtdlFormat(string videoQuality,
        PreferredVideoCodec preferredCodec = PreferredVideoCodec.Any)
    {
        var targetHeight = VideoQualities.ParseTargetHeight(videoQuality);
        var codecPrefix = BuildCodecTargetFormat(preferredCodec, targetHeight);

        if (targetHeight is null)
            return codecPrefix is null ? null : $"{codecPrefix}bestvideo+bestaudio/best";

        var baseFormat = $"bestvideo[height<={targetHeight.Value}]+bestaudio/best[height<={targetHeight.Value}]";
        return codecPrefix is not null ? $"{codecPrefix}{baseFormat}" : baseFormat;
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
        foreach (var argument in command.Arguments)
            startInfo.ArgumentList.Add(argument);
        return startInfo;
    }
}