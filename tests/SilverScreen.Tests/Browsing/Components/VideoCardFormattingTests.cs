using SilverScreen.Browsing.Components;
using SilverScreen.Core.Domain;

namespace SilverScreen.Tests.Browsing.Components;

public class VideoCardFormattingTests
{
    [Theory]
    [InlineData(0, "0:00")]
    [InlineData(45, "0:45")]
    [InlineData(75, "1:15")]
    [InlineData(3665, "1:01:05")]
    public void FormatDuration_FormatsCorrectly(int totalSeconds, string expected)
    {
        var result = VideoCardFormatting.FormatDuration(TimeSpan.FromSeconds(totalSeconds));
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData(VideoBroadcastState.Live, 0, "Live")]
    [InlineData(VideoBroadcastState.Upcoming, 75, "Upcoming")]
    [InlineData(VideoBroadcastState.Replay, 0, "Replay")]
    [InlineData(VideoBroadcastState.Replay, 75, "Replay · 1:15")]
    [InlineData(VideoBroadcastState.None, 0, "")]
    [InlineData(VideoBroadcastState.None, 75, "1:15")]
    public void FormatThumbnailBadge_LabelsStreamsWithoutInventingDurations(
        VideoBroadcastState state, int seconds, string expected)
    {
        var video = new VideoSummary("v1", "Video", "Channel", TimeSpan.FromSeconds(seconds), "", false)
        {
            BroadcastState = state
        };

        Assert.Equal(expected, VideoCardFormatting.FormatThumbnailBadge(video));
    }

    [Fact]
    public void FormatUploadAge_DateOnly_CalculatesDaysWeeksMonthsYears()
    {
        var today = new DateOnly(2026, 11, 21);
        Assert.Equal("Today", VideoCardFormatting.FormatUploadAge(today, today));
        Assert.Equal("1 day ago", VideoCardFormatting.FormatUploadAge(today.AddDays(-1), today));
        Assert.Equal("3 days ago", VideoCardFormatting.FormatUploadAge(today.AddDays(-3), today));
        Assert.Equal("2 weeks ago", VideoCardFormatting.FormatUploadAge(today.AddDays(-14), today));
        Assert.Equal("2 months ago", VideoCardFormatting.FormatUploadAge(today.AddDays(-60), today));
        Assert.Equal("1 year ago", VideoCardFormatting.FormatUploadAge(today.AddDays(-365), today));
        Assert.Equal("2 years ago", VideoCardFormatting.FormatUploadAge(today.AddDays(-730), today));
    }

    [Fact]
    public void FormatUploadAge_DateTimeOffset_CalculatesMinutesHours()
    {
        var now = new DateTimeOffset(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal("Just now", VideoCardFormatting.FormatUploadAge(now.AddSeconds(-30), now));
        Assert.Equal("15 minutes ago", VideoCardFormatting.FormatUploadAge(now.AddMinutes(-15), now));
        Assert.Equal("3 hours ago", VideoCardFormatting.FormatUploadAge(now.AddHours(-3), now));
    }

    [Theory]
    [InlineData(0, "0 views")]
    [InlineData(1, "1 view")]
    [InlineData(542, "542 views")]
    [InlineData(1_000, "1K views")]
    [InlineData(1_250, "1.2K views")]
    [InlineData(999_999, "999.9K views")]
    [InlineData(1_000_000, "1M views")]
    [InlineData(2_450_000, "2.4M views")]
    [InlineData(1_000_000_000, "1B views")]
    [InlineData(3_600_000_000, "3.6B views")]
    public void FormatViewCount_FormatsCompactly(long views, string expected)
    {
        Assert.Equal(expected, VideoCardFormatting.FormatViewCount(views));
    }

    [Fact]
    public void FormatViewCount_NegativeReturnsEmpty()
    {
        Assert.Equal(string.Empty, VideoCardFormatting.FormatViewCount(-1));
        Assert.Equal(string.Empty, VideoCardFormatting.FormatExactViewCount(-1));
    }

    [Fact]
    public void FormatCardTooltip_IncludesTitleChannelAndViews()
    {
        var video = new VideoSummary(
            "v1", "Test Title", "Test Channel", TimeSpan.FromMinutes(5), "http://thumb", false, ViewCount: 12345);
        var tooltip = VideoCardFormatting.FormatCardTooltip(video);
        Assert.Contains("Test Title", tooltip);
        Assert.Contains("Test Channel", tooltip);
        Assert.Contains("12,345 views", tooltip);
    }

    [Fact]
    public void FormatCardTooltip_IncludesTitleAndChannel()
    {
        var video = new VideoSummary(
            "v1", "Test Title", "Test Channel", TimeSpan.FromMinutes(5), "http://thumb", false);
        var tooltip = VideoCardFormatting.FormatCardTooltip(video);
        Assert.Contains("Test Title", tooltip);
        Assert.Contains("Test Channel", tooltip);
    }
}