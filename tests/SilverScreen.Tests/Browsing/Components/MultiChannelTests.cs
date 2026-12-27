using SilverScreen.Browsing.Components;
using SilverScreen.Core.Domain;

namespace SilverScreen.Tests.Browsing.Components;

public sealed class MultiChannelTests
{
    [Fact]
    public void FormatDisplayName_HandlesSingleTwoAndManyChannels()
    {
        var ch1 = new VideoChannel("Hart", "https://www.youtube.com/channel/UCHmgfTBO-XJ6bFKpAOBpXPQ");
        var ch2 = new VideoChannel("Plan3", "https://www.youtube.com/channel/UC1234567890123456789012");
        var ch3 = new VideoChannel("KairoLabs", "https://www.youtube.com/channel/UC9999999999999999999999");

        Assert.Equal("Fallback", VideoChannel.FormatDisplayName(null, "Fallback"));
        Assert.Equal("Hart", VideoChannel.FormatDisplayName([ch1], "Hart"));
        Assert.Equal("Hart and Plan3", VideoChannel.FormatDisplayName([ch1, ch2], "Raw"));
        Assert.Equal("Hart and 2 more", VideoChannel.FormatDisplayName([ch1, ch2, ch3], "Raw"));
    }

    [Fact]
    public void VideoSummary_WithDetails_MergesCollaboratorChannels()
    {
        var initial = new VideoSummary(
            "abc12345678",
            "Collab Video",
            "Hart and Plan3",
            TimeSpan.FromMinutes(10),
            "https://example.com/thumb.jpg",
            false,
            ChannelUrl: "https://www.youtube.com/channel/UC0000000000000000000000");

        Assert.False(initial.IsMultiChannel);
        Assert.False(initial.HasNavigableChannel);

        var collaborators = new[]
        {
            new VideoChannel("Hart", "https://www.youtube.com/channel/UCHmgfTBO-XJ6bFKpAOBpXPQ", "@HartYT_", null,
                482_000),
            new VideoChannel("Plan3", "https://www.youtube.com/channel/UC1234567890123456789012", "@Plan3Makes", null,
                195_000)
        };

        var details = new YouTubeVideoDetails(
            "desc",
            1000,
            DateTimeOffset.UtcNow,
            "Collab Video",
            "Hart and Plan3",
            ChannelUrl: collaborators[0].Url,
            Channels: collaborators);

        var merged = initial.WithDetails(details);

        Assert.True(merged.IsMultiChannel);
        Assert.True(merged.HasNavigableChannel);
        Assert.Equal(2, merged.Channels.Count);
        Assert.Equal("Hart and Plan3", merged.DisplayChannelName);
        Assert.Equal(collaborators[0].Url, merged.ChannelUrl);
    }

    [Fact]
    public void VideoSummary_WithDetails_PreservesKnownChannelNameAndUrlFromDetailsMismatch()
    {
        const string knownName = "LMG Clips";
        const string knownUrl = "https://www.youtube.com/channel/UCclips";
        var initial = new VideoSummary(
            "clips",
            "Clips video",
            knownName,
            TimeSpan.FromMinutes(10),
            "https://example.com/thumb.jpg",
            false,
            ChannelUrl: knownUrl);
        var details = new YouTubeVideoDetails(
            "description",
            1000,
            DateTimeOffset.UtcNow,
            "Clips video",
            "LMG Live",
            ChannelUrl: "https://www.youtube.com/channel/UClive");

        var merged = initial.WithDetails(details);

        Assert.Equal(knownName, merged.ChannelName);
        Assert.Equal(knownUrl, merged.ChannelUrl);
        Assert.Equal(knownName, merged.DisplayChannelName);
    }

    [Fact]
    public void ChannelPickerPopover_FormatSubtitle_CombinesHandleAndSubscribers()
    {
        var both = new VideoChannel("Hart", "https://www.youtube.com/channel/UC1", "@HartYT_", null, 482_000);
        Assert.Equal("@HartYT_ · 482K subscribers", ChannelPickerPopover.FormatSubtitle(both));

        var handleOnly = new VideoChannel("Hart", "https://www.youtube.com/channel/UC1", "@HartYT_");
        Assert.Equal("@HartYT_", ChannelPickerPopover.FormatSubtitle(handleOnly));

        var subsOnly = new VideoChannel("Hart", "https://www.youtube.com/channel/UC1", null, null, 1_500_000);
        Assert.Equal("1.5M subscribers", ChannelPickerPopover.FormatSubtitle(subsOnly));

        var fromUrl = new VideoChannel("Hart", "https://www.youtube.com/@HartYT_");
        Assert.Equal("@HartYT_", ChannelPickerPopover.FormatSubtitle(fromUrl));
    }

    [Fact]
    public void VideoSummary_WithDetails_UsesDetailsAttributionOnlyWhenSummaryAttributionIsMissing()
    {
        const string detailName = "LMG Clips";
        const string detailUrl = "https://www.youtube.com/channel/UCclips";
        var initial = VideoSummary.CreatePlaceholder("clips");
        var details = new YouTubeVideoDetails(
            "description",
            1000,
            DateTimeOffset.UtcNow,
            "Clips video",
            detailName,
            ChannelUrl: detailUrl);

        var merged = initial.WithDetails(details);

        Assert.Equal(detailName, merged.ChannelName);
        Assert.Equal(detailUrl, merged.ChannelUrl);
        Assert.Equal(detailName, merged.DisplayChannelName);
        Assert.True(merged.HasNavigableChannel);
    }

    [Fact]
    public void VideoSummary_RecordEquality_ComparesChannelsStructurally()
    {
        var ch1 = new VideoChannel("Hart", "https://www.youtube.com/channel/UC1");
        var ch2 = new VideoChannel("Plan3", "https://www.youtube.com/channel/UC2");

        var a = new VideoSummary("id", "t", "Hart and Plan3", TimeSpan.FromMinutes(1), "", false,
            Channels: [ch1, ch2]);
        var b = new VideoSummary("id", "t", "Hart and Plan3", TimeSpan.FromMinutes(1), "", false,
            Channels: [ch1, ch2]);

        Assert.Equal(a, b);
    }
}