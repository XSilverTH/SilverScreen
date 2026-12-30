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

public sealed record SocialLinkChip(SocialPlatform Platform, string DisplayText, string Url);

/// <summary>Recognizes URLs for common social/creator platforms and produces shortened chip labels.</summary>
public static class YouTubeSocialLinkParser
{
    public static bool TryParse(string? url, [NotNullWhen(true)] out SocialLinkChip? chip)
    {
        chip = null;
        if (!YouTubeUrlParser.TryCreateHttpUri(url, out var uri))
            return false;

        var host = uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
            ? uri.Host[4..].ToLowerInvariant()
            : uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath.Trim('/');
        if (string.IsNullOrEmpty(path))
            return false;

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        (SocialPlatform Platform, string? Display)? match = host switch
        {
            "youtube.com" or "m.youtube.com" or "music.youtube.com" => (SocialPlatform.YouTube, ParseYouTube(segments)),
            "x.com" or "twitter.com" or "mobile.twitter.com" => (SocialPlatform.XTwitter,
                ParseSingle(segments, IsXReserved)),
            "twitch.tv" or "m.twitch.tv" => (SocialPlatform.Twitch, ParseSingle(segments, IsTwitchReserved)),
            "instagram.com" => (SocialPlatform.Instagram, ParseSingle(segments, IsInstagramReserved)),
            "tiktok.com" or "m.tiktok.com" => (SocialPlatform.TikTok, ParseAtHandle(segments)),
            "discord.gg" => (SocialPlatform.Discord, segments.Length == 1 ? segments[0] : null),
            "discord.com" or "discordapp.com" => (SocialPlatform.Discord,
                segments.Length == 2 && segments[0].Equals("invite", StringComparison.OrdinalIgnoreCase)
                    ? segments[1]
                    : null),
            "github.com" => (SocialPlatform.GitHub, segments.Length is 1 or 2 && !IsGitHubReserved(segments[0])
                ? segments.Length == 1 ? segments[0] : $"{segments[0]}/{segments[1]}"
                : null),
            "reddit.com" or "old.reddit.com" or "new.reddit.com" => (SocialPlatform.Reddit, ParseReddit(segments)),
            "bsky.app" => (SocialPlatform.Bluesky,
                segments.Length == 2 && segments[0].Equals("profile", StringComparison.OrdinalIgnoreCase)
                    ? segments[1]
                    : null),
            "threads.net" or "threads.com" => (SocialPlatform.Threads, ParseAtHandle(segments)),
            "facebook.com" or "fb.com" => (SocialPlatform.Facebook, ParseSingle(segments, IsFacebookReserved)),
            "patreon.com" => (SocialPlatform.Patreon, segments.Length switch
            {
                1 when !IsPatreonReserved(segments[0]) => segments[0],
                2 when segments[0].Equals("c", StringComparison.OrdinalIgnoreCase) => segments[1],
                _ => null
            }),
            "ko-fi.com" => (SocialPlatform.KoFi, ParseSingle(segments, IsKoFiReserved)),
            "kick.com" => (SocialPlatform.Kick, ParseSingle(segments, IsKickReserved)),
            _ => null
        };

        if (match is not { Display: { } display } || string.IsNullOrWhiteSpace(display))
            return false;

        chip = new SocialLinkChip(match.Value.Platform, Uri.UnescapeDataString(display), url!);
        return true;
    }

    private static string? ParseSingle(string[] s, Func<string, bool> isReserved)
    {
        return s.Length == 1 && !isReserved(s[0]) ? s[0] : null;
    }

    private static string? ParseAtHandle(string[] s)
    {
        return s.Length == 1 && s[0].Length > 1 && s[0][0] == '@' ? s[0] : null;
    }

    private static string? ParseYouTube(string[] s)
    {
        return s.Length switch
        {
            1 when s[0].Length > 1 && s[0][0] == '@' => s[0][1..],
            2 when s[0].Equals("c", StringComparison.OrdinalIgnoreCase) ||
                   s[0].Equals("user", StringComparison.OrdinalIgnoreCase) => s[1],
            _ => null
        };
    }

    private static string? ParseReddit(string[] s)
    {
        return s.Length != 2
            ? null
            : s[0].ToLowerInvariant() switch
            {
                "r" => $"r/{s[1]}",
                "u" or "user" => $"u/{s[1]}",
                _ => null
            };
    }

    private static bool IsXReserved(string v)
    {
        return v.ToLowerInvariant() is
            "home" or "explore" or "notifications" or "messages" or "i" or "intent" or "search" or "hashtag"
            or "compose" or "settings" or "tos" or "privacy" or "share";
    }

    private static bool IsTwitchReserved(string v)
    {
        return v.ToLowerInvariant() is
            "directory" or "downloads" or "jobs" or "p" or "products" or "search" or "settings" or "store" or "turbo"
            or "videos";
    }

    private static bool IsInstagramReserved(string v)
    {
        return v.ToLowerInvariant() is
            "p" or "reel" or "reels" or "stories" or "explore" or "accounts" or "direct" or "tv" or "about";
    }

    private static bool IsGitHubReserved(string v)
    {
        return v.ToLowerInvariant() is
            "features" or "enterprise" or "topics" or "collections" or "trending" or "events" or "sponsors"
            or "marketplace" or "pricing" or "login" or "signup" or "orgs" or "settings" or "explore" or "about"
            or "security" or "search";
    }

    private static bool IsFacebookReserved(string v)
    {
        return v.ToLowerInvariant() is
            "watch" or "groups" or "events" or "marketplace" or "gaming" or "help" or "policies" or "login"
            or "sharer.php" or "share.php" or "photo" or "photos" or "videos";
    }

    private static bool IsPatreonReserved(string v)
    {
        return v.ToLowerInvariant() is
            "join" or "login" or "signup" or "home" or "explore" or "posts" or "about";
    }

    private static bool IsKoFiReserved(string v)
    {
        return v.ToLowerInvariant() is
            "home" or "explore" or "about" or "manage" or "post" or "shop";
    }

    private static bool IsKickReserved(string v)
    {
        return v.ToLowerInvariant() is
            "categories" or "browse" or "following" or "search" or "terms-of-service" or "privacy-policy";
    }
}