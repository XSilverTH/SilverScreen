using System.Diagnostics;
using System.Globalization;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;

namespace SilverScreen.Player.RichText;

/// <summary>
///     Routes activated rich-text links: timestamps seek within the current video,
///     hashtags search in-app, supported YouTube links navigate in-app, and
///     everything else opens in the system browser.
/// </summary>
public sealed class PlayerLinkRouter(
    Action<double> seekRequested,
    Action<VideoSummary> videoRequested,
    Action<string, string> channelRequested,
    Action<string> searchRequested,
    Action<string> externalRequested,
    Action<string>? postRequested = null)
{
    public bool Activate(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
            return true;

        if (TryParseSeekUri(uri, out var seconds))
        {
            seekRequested(seconds);
            return true;
        }

        if (TryParseHashtagUri(uri, out var tag))
        {
            searchRequested(tag);
            return true;
        }

        if (!IsWebUrl(uri)) return true;
        var parsed = YouTubeUrlParser.Parse(uri);
        return parsed switch
        {
            YouTubeUrlParseResult.Video(var videoId) => ActivateVideo(videoId, false, parsed.CanonicalWatchUrl),
            YouTubeUrlParseResult.Shorts(var videoId) => ActivateVideo(videoId, true, parsed.CanonicalWatchUrl),
            YouTubeUrlParseResult.Channel(var channelPath) => ActivateChannel(channelPath),
            YouTubeUrlParseResult.Post(var postId) when postRequested is not null => ActivatePost(postId),
            YouTubeUrlParseResult.Post or YouTubeUrlParseResult.NotYouTube or YouTubeUrlParseResult.Playlist
                or YouTubeUrlParseResult.UnknownYouTube or YouTubeUrlParseResult.Invalid => ActivateExternal(uri),
            _ => throw new UnreachableException()
        };
    }

    private bool ActivatePost(string postId)
    {
        postRequested?.Invoke(postId);
        return true;
    }

    private bool ActivateVideo(string videoId, bool isShort, string? canonicalWatchUrl)
    {
        videoRequested(VideoSummary.CreatePlaceholder(videoId, isShort, canonicalWatchUrl));
        return true;
    }

    private bool ActivateChannel(string channelPath)
    {
        var normalizedChannel = channelPath.Trim('/');
        channelRequested($"https://www.youtube.com/{normalizedChannel}", normalizedChannel);
        return true;
    }

    private bool ActivateExternal(string uri)
    {
        externalRequested(uri);
        return true;
    }

    private static bool TryParseSeekUri(string uri, out double seconds)
    {
        seconds = 0;
        return uri.StartsWith(RichLabelMarkup.SeekScheme, StringComparison.Ordinal) &&
               double.TryParse(uri.AsSpan(RichLabelMarkup.SeekScheme.Length),
                   NumberStyles.Float,
                   CultureInfo.InvariantCulture,
                   out seconds) &&
               seconds >= 0;
    }

    private static bool TryParseHashtagUri(string uri, out string tag)
    {
        tag = string.Empty;
        if (!uri.StartsWith(RichLabelMarkup.HashtagScheme, StringComparison.Ordinal))
            return false;

        tag = uri[RichLabelMarkup.HashtagScheme.Length..];
        return tag.Length > 0;
    }

    private static bool IsWebUrl(string uri)
    {
        return Uri.TryCreate(uri, UriKind.Absolute, out var absolute) &&
               (absolute.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                absolute.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));
    }
}