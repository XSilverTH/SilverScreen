using SilverScreen.Core.Common;

namespace SilverScreen.Tests.Common;

public class YouTubeSocialLinkParserTests
{
    [Theory]
    [InlineData("https://www.youtube.com/@phoenixsc", SocialPlatform.YouTube, "phoenixsc")]
    [InlineData("https://youtube.com/@feenix_sc/", SocialPlatform.YouTube, "feenix_sc")]
    [InlineData("https://www.youtube.com/c/PhoenixSC", SocialPlatform.YouTube, "PhoenixSC")]
    [InlineData("https://www.youtube.com/user/PhoenixSC", SocialPlatform.YouTube, "PhoenixSC")]
    [InlineData("https://twitter.com/phnixhamsta", SocialPlatform.XTwitter, "phnixhamsta")]
    [InlineData("https://x.com/phnixhamsta?s=20", SocialPlatform.XTwitter, "phnixhamsta")]
    [InlineData("https://www.twitch.tv/phoenixsclive", SocialPlatform.Twitch, "phoenixsclive")]
    [InlineData("https://www.instagram.com/phoenixsclive/", SocialPlatform.Instagram, "phoenixsclive")]
    [InlineData("https://www.tiktok.com/@creator", SocialPlatform.TikTok, "@creator")]
    [InlineData("https://discord.gg/silver-screen", SocialPlatform.Discord, "silver-screen")]
    [InlineData("https://discord.com/invite/silver-screen", SocialPlatform.Discord, "silver-screen")]
    [InlineData("https://github.com/xsilverth/SilverScreen", SocialPlatform.GitHub, "xsilverth/SilverScreen")]
    [InlineData("https://github.com/xsilverth", SocialPlatform.GitHub, "xsilverth")]
    [InlineData("https://www.reddit.com/r/gnome", SocialPlatform.Reddit, "r/gnome")]
    [InlineData("https://reddit.com/u/someone", SocialPlatform.Reddit, "u/someone")]
    [InlineData("https://bsky.app/profile/phoenixsc.bsky.social", SocialPlatform.Bluesky, "phoenixsc.bsky.social")]
    [InlineData("https://www.threads.net/@creator", SocialPlatform.Threads, "@creator")]
    [InlineData("https://www.facebook.com/creatorpage", SocialPlatform.Facebook, "creatorpage")]
    [InlineData("https://www.patreon.com/creator", SocialPlatform.Patreon, "creator")]
    [InlineData("https://ko-fi.com/creator", SocialPlatform.KoFi, "creator")]
    [InlineData("https://kick.com/streamer", SocialPlatform.Kick, "streamer")]
    public void TryParse_RecognizesSupportedPlatformUrls(
        string url,
        SocialPlatform expectedPlatform,
        string expectedDisplayText)
    {
        var ok = YouTubeSocialLinkParser.TryParse(url, out var chip);

        Assert.True(ok);
        Assert.NotNull(chip);
        Assert.Equal(expectedPlatform, chip.Platform);
        Assert.Equal(expectedDisplayText, chip.DisplayText);
        Assert.Equal(url, chip.Url);
    }

    [Theory]
    [InlineData("https://phoenixsc.me")]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/shorts/abc123")]
    [InlineData("https://twitter.com/intent/tweet?text=hi")]
    [InlineData("https://x.com/search?q=test")]
    [InlineData("https://www.twitch.tv/directory/following")]
    [InlineData("https://www.instagram.com/p/C12345/")]
    [InlineData("https://github.com/trending")]
    [InlineData("https://github.com/owner/repo/issues/1")]
    [InlineData("not a url")]
    [InlineData("")]
    [InlineData(null)]
    public void TryParse_LeavesNonProfileOrArbitraryUrlsAsNormalLinks(string? url)
    {
        var ok = YouTubeSocialLinkParser.TryParse(url, out var chip);

        Assert.False(ok);
        Assert.Null(chip);
    }
}
