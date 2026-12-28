using System.Globalization;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using SilverScreen.Core.Common;

namespace SilverScreen.Core.Player;

public static class PlaybackStatsFormatter
{
    private const int MaxTracksPerCategory = 10;

    private static void AppendHeader(StringBuilder sb, string accentColor, string title, bool extraBlankLine = false)
    {
        sb.AppendLine($"<span weight=\"bold\" foreground=\"{accentColor}\"><b>{title}</b></span>");
        if (extraBlankLine) sb.AppendLine();
    }

    private static void AppendRow(StringBuilder sb, string label, string formattedValueMarkup)
    {
        sb.AppendLine($"  <span foreground=\"#9a9996\">{label}:</span> {formattedValueMarkup}");
    }

    private static void AppendBoldRow(StringBuilder sb, string label, string value, bool escape = false)
    {
        AppendRow(sb, label, $"<b>{(escape ? Escape(value) : value)}</b>");
    }

    private static string FormatBitrate(double? bitsPerSec)
    {
        if (bitsPerSec is null or <= 0 || !double.IsFinite(bitsPerSec.Value))
            return "—";

        var bps = bitsPerSec.Value;
        return bps switch
        {
            >= 1_000_000_000 => $"{bps / 1_000_000_000:0.00} Gbps",
            >= 1_000_000 => $"{bps / 1_000_000:0.00} Mbps",
            >= 1_000 => $"{bps / 1_000:#,##0} kbps",
            _ => $"{(int)bps} bps"
        };
    }

    private static string FormatBytes(long? bytes)
    {
        if (bytes is null or <= 0) return "—";

        var b = bytes.Value;
        return b switch
        {
            >= 1024L * 1024 * 1024 => $"{b / (1024.0 * 1024 * 1024):0.00} GB",
            >= 1024L * 1024 => $"{b / (1024.0 * 1024):0.0} MB",
            >= 1024 => $"{b / 1024.0:0.0} KB",
            _ => $"{b} B"
        };
    }

    private static string FormatFps(double? containerFps, double? estimatedFps)
    {
        var hasContainer = containerFps is > 0 && double.IsFinite(containerFps.Value);
        var hasEstimated = estimatedFps is > 0 && double.IsFinite(estimatedFps.Value);

        if (hasContainer && hasEstimated)
            return $"{containerFps!.Value:0.00} fps (container) / {estimatedFps!.Value:0.00} fps (estimated)";
        if (hasContainer)
            return $"{containerFps!.Value:0.00} fps";
        return hasEstimated ? $"{estimatedFps!.Value:0.00} fps (estimated)" : "—";
    }

    private static string FormatResolution(int? w, int? h, int? dw, int? dh, double? aspect)
    {
        if (w is null or <= 0 || h is null or <= 0) return "—";

        var aspectStr = aspect is > 0 ? $" (Aspect: {aspect.Value:0.00})" : "";
        return dw is > 0 && dh is > 0 && (dw != w || dh != h)
            ? $"{w}×{h}{aspectStr} → {dw}×{dh}"
            : $"{w}×{h}{aspectStr}";
    }

    private static string FormatAvSync(double? avsyncSeconds)
    {
        if (avsyncSeconds is null || !double.IsFinite(avsyncSeconds.Value))
            return "—";

        var ms = avsyncSeconds.Value * 1000.0;
        return $"{(ms >= 0 ? "+" : "")}{ms:0.00} ms";
    }

    private static string FormatDroppedFrames(long? total, long? vo, long? mistimed)
    {
        return $"{total ?? 0} (VO: {vo ?? 0}, Mistimed: {mistimed ?? 0})";
    }

    private static string FormatCache(double? seconds, long? bytes)
    {
        var hasSec = seconds is >= 0 && double.IsFinite(seconds.Value);
        var hasBytes = bytes is > 0;

        if (hasSec && hasBytes) return $"{seconds!.Value:0.0} s ({FormatBytes(bytes)})";
        if (hasSec) return $"{seconds!.Value:0.0} s";
        return hasBytes ? FormatBytes(bytes) : "—";
    }

    private static string FormatTime(TimeSpan position, TimeSpan duration, double? percent)
    {
        var posStr = TimeFormatting.FormatClockDuration(position);
        var durStr = TimeFormatting.FormatClockDuration(duration);
        return percent is > 0 ? $"{posStr} / {durStr} ({percent.Value:0.0}%)" : $"{posStr} / {durStr}";
    }

    public static string FormatOverviewPageMarkup(PlaybackStats stats, string accentColor = "#78aeed")
    {
        var sb = new StringBuilder();
        AppendHeader(sb, accentColor, "[1/4] Overview", true);

        AppendHeader(sb, accentColor, "File");
        if (!string.IsNullOrWhiteSpace(stats.Title))
            AppendBoldRow(sb, "Title", stats.Title, true);
        AppendRow(sb, "Format",
            $"<b>{Escape(stats.FileFormat ?? "—")}</b> (Demuxer: <b>{Escape(stats.Demuxer ?? "—")}</b>)");
        if (stats.FileSize is > 0 || !string.IsNullOrWhiteSpace(stats.ProtocolOrUrl))
        {
            var sizeStr = stats.FileSize is > 0 ? FormatBytes(stats.FileSize) : null;
            var protoStr = !string.IsNullOrWhiteSpace(stats.ProtocolOrUrl)
                ? stats.ProtocolOrUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? "https/http stream"
                    : "file/local"
                : null;
            if (sizeStr != null && protoStr != null)
                AppendRow(sb, "Size",
                    $"<b>{sizeStr}</b> • <span foreground=\"#9a9996\">Source:</span> <b>{protoStr}</b>");
            else if (sizeStr != null)
                AppendBoldRow(sb, "Size", sizeStr);
            else if (protoStr != null)
                AppendBoldRow(sb, "Source", protoStr);
        }

        sb.AppendLine();

        AppendHeader(sb, accentColor, "Video");
        var vDec = stats.VideoDecoder != null && stats.VideoDecoder != stats.VideoCodec
            ? $" [Decoder: <b>{Escape(stats.VideoDecoder)}</b>]"
            : "";
        AppendRow(sb, "Codec", $"<b>{Escape(stats.VideoCodec ?? "—")}</b>{vDec}");
        if (!string.IsNullOrWhiteSpace(stats.HwDec))
        {
            var isHw = !string.Equals(stats.HwDec, "no", StringComparison.OrdinalIgnoreCase);
            AppendBoldRow(sb, "Hardware Decoding", isHw ? $"{Escape(stats.HwDec)} (hw)" : "software (no)");
        }

        AppendBoldRow(sb, "Resolution",
            FormatResolution(stats.VideoWidth, stats.VideoHeight, stats.DisplayWidth, stats.DisplayHeight,
                stats.AspectRatio));
        AppendBoldRow(sb, "Frame Rate", FormatFps(stats.ContainerFps, stats.EstimatedFps));
        AppendBoldRow(sb, "Bitrate", FormatBitrate(stats.VideoBitrate));
        if (!string.IsNullOrWhiteSpace(stats.PixelFormat))
            AppendBoldRow(sb, "Pixel Format", stats.PixelFormat, true);
        if (!string.IsNullOrWhiteSpace(stats.ColorMatrix) || !string.IsNullOrWhiteSpace(stats.ColorLevels) ||
            !string.IsNullOrWhiteSpace(stats.Primaries))
        {
            var levels = stats.ColorLevels != null ? $" ({stats.ColorLevels})" : "";
            var prim = stats.Primaries != null ? $" • Primaries: <b>{Escape(stats.Primaries)}</b>" : "";
            var gam = stats.Gamma != null ? $" • Gamma: <b>{Escape(stats.Gamma)}</b>" : "";
            AppendRow(sb, "Color Space", $"<b>{Escape(stats.ColorMatrix ?? "—")}{levels}</b>{prim}{gam}");
        }

        sb.AppendLine();

        AppendHeader(sb, accentColor, "Audio");
        var aParts = new[]
        {
            stats.AudioSampleRate is > 0 ? $"{stats.AudioSampleRate.Value:#,##0} Hz" : null,
            stats.AudioChannelLayout ?? (stats.AudioChannels is > 0 ? $"{stats.AudioChannels.Value} ch" : null),
            stats.AudioFormat
        }.Where(static s => s != null);
        var aDetails = string.Join(", ", aParts);
        AppendRow(sb, "Codec",
            $"<b>{Escape(stats.AudioCodec ?? "—")}</b>{(aDetails.Length > 0 ? $" ({aDetails})" : "")}");
        AppendBoldRow(sb, "Bitrate", FormatBitrate(stats.AudioBitrate));
        sb.AppendLine();

        AppendHeader(sb, accentColor, "Performance");
        AppendBoldRow(sb, "A/V Sync", FormatAvSync(stats.AvSyncDifference));
        AppendBoldRow(sb, "Dropped Frames",
            FormatDroppedFrames(stats.DroppedFrames, stats.VoDroppedFrames, stats.MistimedFrames));
        AppendBoldRow(sb, "Demuxer Cache", FormatCache(stats.CacheDuration, stats.CacheBytes));
        sb.AppendLine();

        AppendHeader(sb, accentColor, "Playback");
        AppendBoldRow(sb, "Position", FormatTime(stats.Position, stats.Duration, stats.PercentPosition));
        var mutedStr = stats.IsMuted ? "<span foreground=\"#e01b24\"><b>Yes</b></span>" : "No";
        AppendRow(sb, "Speed",
            string.Create(CultureInfo.InvariantCulture,
                $"<b>{stats.Speed:0.00}×</b> • <span foreground=\"#9a9996\">Volume:</span> <b>{(int)stats.Volume}%</b> (Muted: {mutedStr})"));
        if (!string.IsNullOrWhiteSpace(stats.SubtitleTrack))
            AppendBoldRow(sb, "Subtitles", stats.SubtitleTrack, true);

        return sb.ToString().TrimEnd();
    }

    public static string FormatPerformancePageMarkup(PlaybackStats stats, string accentColor = "#78aeed")
    {
        var sb = new StringBuilder();
        AppendHeader(sb, accentColor, "[2/4] Performance and timings", true);

        AppendHeader(sb, accentColor, "Rendering");
        AppendBoldRow(sb, "Estimated Output FPS",
            stats.EstimatedFps is > 0 ? $"{stats.EstimatedFps.Value:0.00} fps" : "—");
        AppendBoldRow(sb, "Container Frame Rate",
            stats.ContainerFps is > 0 ? $"{stats.ContainerFps.Value:0.00} fps" : "—");
        if (stats.VsyncRatio is not null)
            AppendBoldRow(sb, "Vsync Ratio", stats.VsyncRatio.Value.ToString("0.000", CultureInfo.InvariantCulture));
        AppendBoldRow(sb, "Decoder Dropped Frames", (stats.DroppedFrames ?? 0).ToString());
        AppendBoldRow(sb, "VO Output Dropped Frames", (stats.VoDroppedFrames ?? 0).ToString());
        AppendBoldRow(sb, "Mistimed Frames", (stats.MistimedFrames ?? 0).ToString());
        AppendBoldRow(sb, "A/V Sync Difference", FormatAvSync(stats.AvSyncDifference));
        sb.AppendLine();

        AppendHeader(sb, accentColor, "Bitrate");
        AppendBoldRow(sb, "Current Video Bitrate", FormatBitrate(stats.VideoBitrate));
        AppendBoldRow(sb, "Current Audio Bitrate", FormatBitrate(stats.AudioBitrate));
        var totalBitrate = (stats.VideoBitrate ?? 0) + (stats.AudioBitrate ?? 0);
        if (totalBitrate > 0)
            AppendBoldRow(sb, "Total Stream Bitrate", FormatBitrate(totalBitrate));
        sb.AppendLine();

        AppendHeader(sb, accentColor, "Cache");
        AppendBoldRow(sb, "Buffered Duration", stats.CacheDuration is > 0 ? $"{stats.CacheDuration.Value:0.0} s" : "—");
        AppendBoldRow(sb, "Buffered Data", FormatBytes(stats.CacheBytes));
        AppendBoldRow(sb, "Demuxer Engine", stats.Demuxer ?? "—", true);
        AppendBoldRow(sb, "Container Format", stats.FileFormat ?? "—", true);

        return sb.ToString().TrimEnd();
    }

    public static string FormatTracksPageMarkup(PlaybackStats stats, string accentColor = "#78aeed")
    {
        var sb = new StringBuilder();
        AppendHeader(sb, accentColor, "[3/4] Tracks", true);

        AppendTrackSection(sb, accentColor, "Video", "video", stats.Tracks,
            BuildFallbackVideoTrackLine(stats),
            static track =>
            {
                var dim = track is { Width: > 0, Height: > 0 } ? $" ({track.Width}×{track.Height})" : "";
                var fps = track.Fps is > 0 ? $" @ {track.Fps.Value:0.00} fps" : "";
                var br = track.Bitrate is > 0 ? $" • {FormatBitrate(track.Bitrate)}" : "";
                return $"<b>{Escape(track.Codec ?? "video")}</b>{dim}{fps}{br}";
            });

        sb.AppendLine();

        AppendTrackSection(sb, accentColor, "Audio", "audio", stats.Tracks,
            BuildFallbackAudioTrackLine(stats),
            static track =>
            {
                var title = !string.IsNullOrWhiteSpace(track.Title) ? $" - {Escape(track.Title)}" :
                    !string.IsNullOrWhiteSpace(track.Language) ? $" - {Escape(track.Language)}" : "";
                var sr = track.SampleRate is > 0 ? $" {track.SampleRate.Value} Hz" : "";
                var ch = !string.IsNullOrWhiteSpace(track.Channels) ? $" {Escape(track.Channels)}" : "";
                var br = track.Bitrate is > 0 ? $" • {FormatBitrate(track.Bitrate)}" : "";
                return $"<b>{Escape(track.Codec ?? "audio")}</b>{sr}{ch}{br}{title}";
            });

        sb.AppendLine();

        AppendTrackSection(sb, accentColor, "Subtitle", "subtitle", stats.Tracks,
            typeFilter: "sub",
            emptyLine: "  <span foreground=\"#9a9996\">No subtitle tracks found</span>",
            formatTrack: static track =>
            {
                var title = !string.IsNullOrWhiteSpace(track.Title) ? Escape(track.Title) :
                    !string.IsNullOrWhiteSpace(track.Language) ? Escape(track.Language) : "Subtitle";
                var codec = !string.IsNullOrWhiteSpace(track.Codec) ? $" ({Escape(track.Codec)})" : "";
                return $"{title}{codec}";
            });

        return sb.ToString().TrimEnd();
    }

    private static void AppendTrackSection(
        StringBuilder sb,
        string accentColor,
        string heading,
        string pluralLabel,
        IReadOnlyList<PlaybackStatsTrack> allTracks,
        string emptyLine,
        Func<PlaybackStatsTrack, string> formatTrack,
        string? typeFilter = null)
    {
        AppendHeader(sb, accentColor, heading);
        var filter = typeFilter ?? pluralLabel;
        var tracks = allTracks.Where(t => string.Equals(t.Type, filter, StringComparison.OrdinalIgnoreCase)).ToList();
        if (tracks.Count == 0)
        {
            sb.AppendLine(emptyLine);
            return;
        }

        var displayed = 0;
        var selectedTrack = tracks.FirstOrDefault(static t => t.IsSelected);
        foreach (var track in tracks)
        {
            if (displayed >= MaxTracksPerCategory && track != selectedTrack)
                continue;

            var def = track.IsDefault ? " [Default]" : "";
            var tag = track.IsSelected ? " <span foreground=\"#33d17a\"><b>[Selected]</b></span>" : "";
            sb.AppendLine($"  <b>[#{track.Id}]</b> {formatTrack(track)}{def}{tag}");
            displayed++;
        }

        if (tracks.Count > displayed)
            sb.AppendLine(
                $"  <span foreground=\"#9a9996\">… and {tracks.Count - displayed} more {pluralLabel} tracks</span>");
    }

    private static string BuildFallbackVideoTrackLine(PlaybackStats stats)
    {
        var res = stats is { VideoWidth: > 0, VideoHeight: > 0 } ? $"{stats.VideoWidth}×{stats.VideoHeight}" : null;
        var fps = stats.ContainerFps is > 0 ? $"@{stats.ContainerFps.Value:0.00} fps" : null;
        var details = string.Join(" ", new[] { res, fps }.Where(static s => s != null));
        return
            $"  <b>[#1]</b> <b>{Escape(stats.VideoCodec ?? "—")}</b> {details} <span foreground=\"#33d17a\"><b>[Active]</b></span>";
    }

    private static string BuildFallbackAudioTrackLine(PlaybackStats stats)
    {
        var sr = stats.AudioSampleRate is > 0 ? $"{stats.AudioSampleRate.Value} Hz" : null;
        var ch = stats.AudioChannelLayout ?? (stats.AudioChannels is > 0 ? $"{stats.AudioChannels.Value} ch" : null);
        var details = string.Join(", ", new[] { sr, ch }.Where(static s => s != null));
        var detailsStr = details.Length > 0 ? $" ({details})" : "";
        return
            $"  <b>[#1]</b> <b>{Escape(stats.AudioCodec ?? "—")}</b>{detailsStr} <span foreground=\"#33d17a\"><b>[Active]</b></span>";
    }

    public static string FormatEnginePageMarkup(PlaybackStats stats, string accentColor = "#78aeed")
    {
        var sb = new StringBuilder();
        AppendHeader(sb, accentColor, "[4/4] System", true);

        AppendHeader(sb, accentColor, "Media");
        AppendBoldRow(sb, "Player Engine", "libmpv");
        if (!string.IsNullOrWhiteSpace(stats.MpvVersion))
            AppendBoldRow(sb, "mpv Version", stats.MpvVersion, true);
        if (!string.IsNullOrWhiteSpace(stats.FfmpegVersion))
            AppendBoldRow(sb, "FFmpeg / libavcodec", stats.FfmpegVersion, true);
        AppendBoldRow(sb, "Video Output", stats.VoBackend ?? "libmpv (OpenGL / libepoxy)", true);
        if (!string.IsNullOrWhiteSpace(stats.HwDec))
            AppendBoldRow(sb, "Hardware Decoder", stats.HwDec, true);
        sb.AppendLine();

        AppendHeader(sb, accentColor, "Application");
        AppendBoldRow(sb, "App", "SilverScreen");
        AppendBoldRow(sb, "Framework", $"GTK 4 / Libadwaita / {Escape(RuntimeInformation.FrameworkDescription)}");
        AppendBoldRow(sb, "Platform",
            $"{Escape(Environment.OSVersion.VersionString)} ({RuntimeInformation.ProcessArchitecture})");

        return sb.ToString().TrimEnd();
    }

    private static string Escape(string text)
    {
        return SecurityElement.Escape(text);
    }
}