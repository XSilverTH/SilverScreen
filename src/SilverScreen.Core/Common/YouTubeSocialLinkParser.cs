using System.Diagnostics.CodeAnalysis;

namespace SilverScreen.Core.Common;

public enum SocialPlatform
{
    YouTube,
    XTwitter,
    Twitch,
    Instagram,
    TikTok,
    Discord,
    GitHub,
    Reddit,
    Bluesky,
    Threads,
    Facebook,
    Patreon,
    KoFi,
    Kick
}

public sealed record SocialLinkChip(
    SocialPlatform Platform,
    string DisplayText,
    string Url);

/// <summary>
///     Recognizes URLs for common social and creator platforms and produces
///     shortened chip labels (e.g. "@phoenixsc", "phnixhamsta", "owner/repo")
///     without any network requests.
/// </summary>
public static class YouTubeSocialLinkParser
{
    private static readonly HashSet<string> XTwitterReserved =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "home", "explore", "notifications", "messages", "i", "intent",
        "search", "hashtag", "compose", "settings", "tos", "privacy", "share"
    ];

    private static readonly HashSet<string> TwitchReserved =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "directory", "downloads", "jobs", "p", "products", "search",
        "settings", "store", "turbo", "videos"
    ];

    private static readonly HashSet<string> InstagramReserved =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "p", "reel", "reels", "stories", "explore", "accounts", "direct", "tv", "about"
    ];

    private static readonly HashSet<string> GitHubReserved =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "features", "enterprise", "topics", "collections", "trending", "events",
        "sponsors", "marketplace", "pricing", "login", "signup", "orgs",
        "settings", "explore", "about", "security", "search"
    ];

    private static readonly HashSet<string> FacebookReserved =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "watch", "groups", "events", "marketplace", "gaming", "help",
        "policies", "login", "sharer.php", "share.php", "photo", "photos", "videos"
    ];

    private static readonly HashSet<string> PatreonReserved =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "join", "login", "signup", "home", "explore", "posts", "about"
    ];

    private static readonly HashSet<string> KoFiReserved =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "home", "explore", "about", "manage", "post", "shop"
    ];

    private static readonly HashSet<string> KickReserved =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "categories", "browse", "following", "search", "terms-of-service", "privacy-policy"
    ];

    public static bool TryParse(string? url, [NotNullWhen(true)] out SocialLinkChip? chip)
    {
        chip = null;
        if (string.IsNullOrWhiteSpace(url))
            return false;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        if (!uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        var host = NormalizeHost(uri.Host);
        var segments = GetPathSegments(uri);
        if (segments.Length == 0)
            return false;

        var display = host switch
        {
            "youtube.com" or "m.youtube.com" or "music.youtube.com" => ParseYouTube(segments),
            "x.com" or "twitter.com" or "mobile.twitter.com" => ParseSingleSegment(segments, XTwitterReserved),
            "twitch.tv" or "m.twitch.tv" => ParseSingleSegment(segments, TwitchReserved),
            "instagram.com" => ParseSingleSegment(segments, InstagramReserved),
            "tiktok.com" or "m.tiktok.com" => ParseTikTok(segments),
            "discord.gg" => segments.Length == 1 ? segments[0] : null,
            "discord.com" or "discordapp.com" => ParseDiscordInvite(segments),
            "github.com" => ParseGitHub(segments),
            "reddit.com" or "old.reddit.com" or "new.reddit.com" => ParseReddit(segments),
            "bsky.app" => ParseBluesky(segments),
            "threads.net" or "threads.com" => ParseAtHandle(segments),
            "facebook.com" or "fb.com" => ParseSingleSegment(segments, FacebookReserved),
            "patreon.com" => ParsePatreon(segments),
            "ko-fi.com" => ParseSingleSegment(segments, KoFiReserved),
            "kick.com" => ParseSingleSegment(segments, KickReserved),
            _ => null
        };

        if (string.IsNullOrWhiteSpace(display))
            return false;

        var platform = host switch
        {
            "youtube.com" or "m.youtube.com" or "music.youtube.com" => SocialPlatform.YouTube,
            "x.com" or "twitter.com" or "mobile.twitter.com" => SocialPlatform.XTwitter,
            "twitch.tv" or "m.twitch.tv" => SocialPlatform.Twitch,
            "instagram.com" => SocialPlatform.Instagram,
            "tiktok.com" or "m.tiktok.com" => SocialPlatform.TikTok,
            "discord.gg" or "discord.com" or "discordapp.com" => SocialPlatform.Discord,
            "github.com" => SocialPlatform.GitHub,
            "reddit.com" or "old.reddit.com" or "new.reddit.com" => SocialPlatform.Reddit,
            "bsky.app" => SocialPlatform.Bluesky,
            "threads.net" or "threads.com" => SocialPlatform.Threads,
            "facebook.com" or "fb.com" => SocialPlatform.Facebook,
            "patreon.com" => SocialPlatform.Patreon,
            "ko-fi.com" => SocialPlatform.KoFi,
            "kick.com" => SocialPlatform.Kick,
            _ => throw new InvalidOperationException()
        };

        chip = new SocialLinkChip(platform, Uri.UnescapeDataString(display), url);
        return true;
    }

    private static string NormalizeHost(string host)
    {
        return host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
            ? host[4..].ToLowerInvariant()
            : host.ToLowerInvariant();
    }

    private static string[] GetPathSegments(Uri uri)
    {
        var path = uri.AbsolutePath.Trim('/');
        return string.IsNullOrEmpty(path) ? [] : path.Split('/', StringSplitOptions.RemoveEmptyEntries);
    }

    private static string? ParseYouTube(string[] segments)
    {
        if (segments.Length == 1 && segments[0].StartsWith('@') && segments[0].Length > 1)
            return segments[0][1..];

        if (segments.Length == 2 &&
            (segments[0].Equals("c", StringComparison.OrdinalIgnoreCase) ||
             segments[0].Equals("user", StringComparison.OrdinalIgnoreCase)))
            return segments[1];

        return null;
    }

    private static string? ParseSingleSegment(string[] segments, HashSet<string> reserved)
    {
        if (segments.Length != 1)
            return null;

        var value = segments[0];
        return reserved.Contains(value) ? null : value;
    }

    private static string? ParseTikTok(string[] segments)
    {
        if (segments.Length == 1 && segments[0].StartsWith('@') && segments[0].Length > 1)
            return segments[0];

        return null;
    }

    private static string? ParseAtHandle(string[] segments)
    {
        if (segments.Length == 1 && segments[0].StartsWith('@') && segments[0].Length > 1)
            return segments[0];

        return null;
    }

    private static string? ParseDiscordInvite(string[] segments)
    {
        if (segments.Length == 2 && segments[0].Equals("invite", StringComparison.OrdinalIgnoreCase))
            return segments[1];

        return null;
    }

    private static string? ParseGitHub(string[] segments)
    {
        return segments.Length switch
        {
            1 when !GitHubReserved.Contains(segments[0]) => segments[0],
            2 when !GitHubReserved.Contains(segments[0]) => $"{segments[0]}/{segments[1]}",
            _ => null
        };
    }

    private static string? ParseReddit(string[] segments)
    {
        if (segments.Length != 2)
            return null;

        if (segments[0].Equals("r", StringComparison.OrdinalIgnoreCase))
            return $"r/{segments[1]}";

        if (segments[0].Equals("u", StringComparison.OrdinalIgnoreCase) ||
            segments[0].Equals("user", StringComparison.OrdinalIgnoreCase))
            return $"u/{segments[1]}";

        return null;
    }

    private static string? ParseBluesky(string[] segments)
    {
        if (segments.Length == 2 && segments[0].Equals("profile", StringComparison.OrdinalIgnoreCase))
            return segments[1];

        return null;
    }

    private static string? ParsePatreon(string[] segments)
    {
        return segments.Length switch
        {
            1 when !PatreonReserved.Contains(segments[0]) => segments[0],
            2 when segments[0].Equals("c", StringComparison.OrdinalIgnoreCase) => segments[1],
            _ => null
        };
    }
}