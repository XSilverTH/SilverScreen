using System.Text.RegularExpressions;
using SilverScreen.Core.Common;

namespace SilverScreen.Player.Status;

public sealed record PlayerErrorInfo(
    string Title,
    string Message,
    string IconName,
    string TechnicalDetail);

public static partial class PlayerErrorClassifier
{
    [GeneratedRegex(
        @"\b(?:failed|unable|could not|cannot|can't|error).{0,40}\b(?:opengl|egl|glx)\b|\b(?:opengl|egl|glx)\b.{0,40}\b(?:failed|unable|could not|cannot|error)\b|\bglarea\b.{0,40}\b(?:failed|unable|error|context)\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex GraphicsContextPattern();

    [GeneratedRegex(
        @"\b(?:network is unreachable|connection (?:refused|timed out|reset|failed)|(?:connect|connection) to .{1,100} (?:failed|refused|timed out)|could not resolve host|name or service not known|no route to host|host is unreachable|handshake failed|network error while resolving video streams|timed out resolving video streams|^timed out\b|^timeout\b)\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex ConnectionPattern();

    [GeneratedRegex(@"\b(?:sign in|log ?in|authentication required|age-restricted|not a bot|bot verification)\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex SignInPattern();

    [GeneratedRegex(
        @"\b(?:video unavailable|private video|video has been removed|removed by the uploader|not available in your country|geo-blocked|geo-restricted|premieres in)\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex UnavailablePattern();

    [GeneratedRegex(
        @"\b(?:extractor|cipher solver|n-token|manifest expired|stream manifest|format not found|failed to extract|stream extraction|expired stream)\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex ExtractionPattern();

    [GeneratedRegex(@"\bhttp(?:/[\d.]+)?\s+(?:error\s+)?(?:403|410)\b", RegexOptions.CultureInvariant)]
    private static partial Regex HttpErrorCodePattern();

    [GeneratedRegex(@"\bhttp\s+status(?:\s+code)?\s*[:=]?\s*(?:403|410)\b", RegexOptions.CultureInvariant)]
    private static partial Regex HttpStatusCodePattern();

    public static PlayerErrorInfo Classify(string? rawDetail)
    {
        var sanitized = DiagnosticSanitizer.Sanitize(rawDetail?.Trim() ?? string.Empty);
        if (string.IsNullOrWhiteSpace(sanitized))
            return new PlayerErrorInfo(
                "Playback Failed",
                "An unexpected playback error occurred.",
                "dialog-error-symbolic",
                "No additional error detail was reported.");
        var lower = sanitized.ToLowerInvariant();

        // Classify concrete renderer and transport failures before higher-level extractor messages.
        if (GraphicsContextPattern().IsMatch(lower))
            return new PlayerErrorInfo(
                "Graphics Context Error",
                "Could not create an OpenGL context for embedded video rendering.",
                "dialog-error-symbolic",
                sanitized);

        if (ConnectionPattern().IsMatch(lower))
            return new PlayerErrorInfo(
                "Connection Failed",
                "Could not reach YouTube servers. Check your internet connection and try again.",
                "network-error-symbolic",
                sanitized);

        if (SignInPattern().IsMatch(lower))
            return new PlayerErrorInfo(
                "Sign-in Required",
                "YouTube requires account verification or sign-in to view this video.",
                "avatar-default-symbolic",
                sanitized);

        if (UnavailablePattern().IsMatch(lower) ||
            (lower.Contains("live stream") && lower.Contains("offline")))
            return new PlayerErrorInfo(
                "Video Unavailable",
                "This video is private, removed, or unavailable in your location.",
                "dialog-error-symbolic",
                sanitized);

        if (ExtractionPattern().IsMatch(lower) ||
            HttpErrorCodePattern().IsMatch(lower) ||
            HttpStatusCodePattern().IsMatch(lower))
            return new PlayerErrorInfo(
                "Stream Extraction Failed",
                "The media extractor could not resolve a compatible video stream.",
                "dialog-error-symbolic",
                sanitized);

        return new PlayerErrorInfo(
            "Playback Failed",
            "The media player encountered an error while loading or decoding this video.",
            "dialog-error-symbolic",
            sanitized);
    }
}