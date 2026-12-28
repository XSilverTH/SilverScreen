using System.Diagnostics.CodeAnalysis;

namespace SilverScreen.Core.Common;

public union YouTubeUrlParseResult(
    YouTubeUrlParseResult.NotYouTube,
    YouTubeUrlParseResult.Video,
    YouTubeUrlParseResult.Shorts,
    YouTubeUrlParseResult.Channel,
    YouTubeUrlParseResult.Playlist,
    YouTubeUrlParseResult.Post,
    YouTubeUrlParseResult.UnknownYouTube,
    YouTubeUrlParseResult.Invalid)
{
    public string? CanonicalWatchUrl => Value switch
    {
        Video(var videoId) => $"https://www.youtube.com/watch?v={Uri.EscapeDataString(videoId)}",
        Shorts(var videoId) => $"https://www.youtube.com/watch?v={Uri.EscapeDataString(videoId)}",
        _ => null
    };

    public sealed record NotYouTube;

    public sealed record Video(string VideoId);

    public sealed record Shorts(string VideoId);

    public sealed record Channel(string ChannelPath);

    public sealed record Playlist(string PlaylistId);

    public sealed record Post(string PostId);

    public sealed record UnknownYouTube;

    public sealed record Invalid;
}

public static class YouTubeUrlParser
{
    private static readonly char[] PathSeparators = ['/'];

    public static YouTubeUrlParseResult Parse(string? input)
    {
        var text = input?.Trim();
        if (string.IsNullOrWhiteSpace(text) || !Uri.TryCreate(text, UriKind.Absolute, out var uri))
            return new YouTubeUrlParseResult.NotYouTube();

        if (!IsSupportedScheme(uri))
            return IsYouTubeHost(uri.Host)
                ? new YouTubeUrlParseResult.Invalid()
                : new YouTubeUrlParseResult.NotYouTube();

        if (!IsYouTubeHost(uri.Host)) return new YouTubeUrlParseResult.NotYouTube();

        return uri.Host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase)
            ? ParseShortHost(uri)
            : ParseYouTubeHost(uri);
    }

    private static YouTubeUrlParseResult ParseShortHost(Uri uri)
    {
        var firstSegment = GetPathSegment(uri, 0);
        if (firstSegment is null) return new YouTubeUrlParseResult.UnknownYouTube();

        // youtu.be/shorts/<id> shares carry a redundant leading segment; strip it.
        var videoId = firstSegment.Equals("shorts", StringComparison.OrdinalIgnoreCase)
            ? GetPathSegment(uri, 1)
            : firstSegment;
        if (videoId is null) return new YouTubeUrlParseResult.UnknownYouTube();

        return IsValidVideoId(videoId)
            ? new YouTubeUrlParseResult.Video(videoId)
            : new YouTubeUrlParseResult.Invalid();
    }

    private static YouTubeUrlParseResult ParseYouTubeHost(Uri uri)
    {
        var firstSegment = GetPathSegment(uri, 0);
        if (firstSegment is null) return new YouTubeUrlParseResult.UnknownYouTube();

        if (firstSegment.Equals("watch", StringComparison.OrdinalIgnoreCase))
        {
            var videoId = GetQueryValue(uri.Query, "v");
            if (string.IsNullOrWhiteSpace(videoId)) return new YouTubeUrlParseResult.UnknownYouTube();

            return IsValidVideoId(videoId)
                ? new YouTubeUrlParseResult.Video(videoId)
                : new YouTubeUrlParseResult.Invalid();
        }

        if (firstSegment.Equals("shorts", StringComparison.OrdinalIgnoreCase))
        {
            var videoId = GetPathSegment(uri, 1);
            if (videoId is null) return new YouTubeUrlParseResult.UnknownYouTube();

            return IsValidVideoId(videoId)
                ? new YouTubeUrlParseResult.Shorts(videoId)
                : new YouTubeUrlParseResult.Invalid();
        }

        if (firstSegment.Equals("embed", StringComparison.OrdinalIgnoreCase)
            || firstSegment.Equals("v", StringComparison.OrdinalIgnoreCase)
            || firstSegment.Equals("live", StringComparison.OrdinalIgnoreCase)
            || firstSegment.Equals("clip", StringComparison.OrdinalIgnoreCase))
        {
            // Embed, legacy /v/, live and clip links all address a single video; play it like a watch URL.
            var embeddedVideoId = GetPathSegment(uri, 1);
            if (embeddedVideoId is null) return new YouTubeUrlParseResult.UnknownYouTube();

            return IsValidVideoId(embeddedVideoId)
                ? new YouTubeUrlParseResult.Video(embeddedVideoId)
                : new YouTubeUrlParseResult.Invalid();
        }

        if (firstSegment.Equals("post", StringComparison.OrdinalIgnoreCase))
        {
            var postId = GetPathSegment(uri, 1);
            if (postId is null) return new YouTubeUrlParseResult.UnknownYouTube();

            return IsValidPostId(postId)
                ? new YouTubeUrlParseResult.Post(postId)
                : new YouTubeUrlParseResult.Invalid();
        }

        if (firstSegment.Equals("playlist", StringComparison.OrdinalIgnoreCase))
        {
            var playlistId = GetQueryValue(uri.Query, "list");
            return string.IsNullOrWhiteSpace(playlistId)
                ? new YouTubeUrlParseResult.UnknownYouTube()
                : new YouTubeUrlParseResult.Playlist(playlistId);
        }

        if (firstSegment.Equals("channel", StringComparison.OrdinalIgnoreCase)
            || firstSegment.Equals("c", StringComparison.OrdinalIgnoreCase)
            || firstSegment.Equals("user", StringComparison.OrdinalIgnoreCase)
            || firstSegment.Equals("u", StringComparison.OrdinalIgnoreCase)
            || firstSegment.Equals("handle", StringComparison.OrdinalIgnoreCase)
            || firstSegment.StartsWith('@'))
        {
            var communitySegmentIndex = firstSegment.StartsWith('@') ? 1 : 2;
            var tabSegment = GetPathSegment(uri, communitySegmentIndex);
            if (tabSegment is not null &&
                (tabSegment.Equals("community", StringComparison.OrdinalIgnoreCase) ||
                 tabSegment.Equals("posts", StringComparison.OrdinalIgnoreCase)))
            {
                var lb = GetQueryValue(uri.Query, "lb");
                if (!string.IsNullOrWhiteSpace(lb))
                    return IsValidPostId(lb)
                        ? new YouTubeUrlParseResult.Post(lb)
                        : new YouTubeUrlParseResult.Invalid();
            }

            return new YouTubeUrlParseResult.Channel(uri.AbsolutePath.Trim('/'));
        }

        return new YouTubeUrlParseResult.UnknownYouTube();
    }

    private static bool IsSupportedScheme(Uri uri)
    {
        return uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
               || uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsYouTubeHost(string host)
    {
        return host.Equals("youtube.com", StringComparison.OrdinalIgnoreCase)
               || host.Equals("www.youtube.com", StringComparison.OrdinalIgnoreCase)
               || host.Equals("m.youtube.com", StringComparison.OrdinalIgnoreCase)
               || host.Equals("music.youtube.com", StringComparison.OrdinalIgnoreCase)
               || host.Equals("youtube-nocookie.com", StringComparison.OrdinalIgnoreCase)
               || host.Equals("www.youtube-nocookie.com", StringComparison.OrdinalIgnoreCase)
               || host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetPathSegment(Uri uri, int index)
    {
        var segments = uri.AbsolutePath.Split(PathSeparators, StringSplitOptions.RemoveEmptyEntries);
        return index < segments.Length ? SafeUnescape(segments[index]) : null;
    }

    private static string? GetQueryValue(string query, string key)
    {
        var trimmedQuery = query.TrimStart('?');
        return trimmedQuery.Length == 0
            ? null
            : (from pair in trimmedQuery.Split('&', StringSplitOptions.RemoveEmptyEntries)
                let separatorIndex = pair.IndexOf('=', StringComparison.Ordinal)
                let rawKey = separatorIndex >= 0 ? pair[..separatorIndex] : pair
                where SafeUnescape(rawKey).Equals(key, StringComparison.OrdinalIgnoreCase)
                select separatorIndex >= 0 ? pair[(separatorIndex + 1)..] : string.Empty
                into rawValue
                select SafeUnescape(rawValue.Replace('+', ' '))).FirstOrDefault();
    }

    private static string SafeUnescape(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value);
        }
        catch (UriFormatException)
        {
            return value;
        }
    }

    public static bool TryCreateHttpUri(string? url, [NotNullWhen(true)] out Uri? uri)
    {
        uri = null;
        return !string.IsNullOrWhiteSpace(url) &&
               Uri.TryCreate(url.Trim(), UriKind.Absolute, out uri) &&
               IsSupportedScheme(uri);
    }

    public static bool IsValidVideoId(string videoId)
    {
        return videoId.Length == 11
               && videoId.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
    }

    public static bool IsValidPostId(string? postId)
    {
        if (string.IsNullOrWhiteSpace(postId))
            return false;

        var trimmed = postId.Trim();
        return trimmed.Length is >= 16 and <= 64
               && trimmed.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
    }

    public static string? GetChannelTabSegment(string? channelUrlOrPath)
    {
        if (string.IsNullOrWhiteSpace(channelUrlOrPath))
            return null;

        var path = channelUrlOrPath.Trim();
        if (TryCreateHttpUri(path, out var uri))
        {
            if (!IsYouTubeHost(uri.Host) || uri.Host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase))
                return null;
            path = uri.AbsolutePath;
        }
        else if (path.AsSpan().IndexOfAny('?', '#') is var end && end >= 0)
        {
            path = path[..end];
        }

        var segments = path.Split(PathSeparators, StringSplitOptions.RemoveEmptyEntries);
        return segments switch
        {
            [var handle, var tab] when handle.Length > 1 && handle[0] == '@' =>
                SafeUnescape(tab).ToLowerInvariant(),
            [var kind, _, var tab] when kind.ToLowerInvariant() is "channel" or "c" or "user" or "u" or "handle" =>
                SafeUnescape(tab).ToLowerInvariant(),
            _ => null
        };
    }
}