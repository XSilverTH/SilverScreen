using SilverScreen.Infrastructure.Player;
using SilverScreen.Player.Timeline;

namespace SilverScreen.Tests.Player;

public class PlayerTimelineGeometryTests
{
    [Fact]
    public void GetFractionAtX_MapsAndClampsWithinTrackPadding()
    {
        const double width = 520;
        const double pad = 10; // track is [10..510], width 500

        Assert.Equal(0.0, PlayerTimelineState.GetFractionAtX(0, width, pad));
        Assert.Equal(0.0, PlayerTimelineState.GetFractionAtX(10, width, pad));
        Assert.Equal(0.5, PlayerTimelineState.GetFractionAtX(260, width, pad), 6);
        Assert.Equal(1.0, PlayerTimelineState.GetFractionAtX(510, width, pad));
        Assert.Equal(1.0, PlayerTimelineState.GetFractionAtX(600, width, pad));
    }

    [Fact]
    public void GetFractionAtX_ReturnsZeroWhenTrackWidthIsNonPositive()
    {
        Assert.Equal(0.0, PlayerTimelineState.GetFractionAtX(50, 20, 10));
        Assert.Equal(0.0, PlayerTimelineState.GetFractionAtX(50, 0, 10));
    }

    [Fact]
    public void GetXAtFraction_MapsAndClampsToTrackBounds()
    {
        const double width = 520;
        const double pad = 10;

        Assert.Equal(10.0, PlayerTimelineState.GetXAtFraction(-0.5, width, pad));
        Assert.Equal(10.0, PlayerTimelineState.GetXAtFraction(0.0, width, pad));
        Assert.Equal(260.0, PlayerTimelineState.GetXAtFraction(0.5, width, pad), 6);
        Assert.Equal(510.0, PlayerTimelineState.GetXAtFraction(1.0, width, pad));
        Assert.Equal(510.0, PlayerTimelineState.GetXAtFraction(1.5, width, pad));
    }

    [Fact]
    public void ComputeChapterSegments_ReturnsSingleFullSegmentWhenNoChaptersOrZeroDuration()
    {
        var noChapters = PlayerTimelineState.ComputeChapterSegments([], TimeSpan.FromMinutes(10));
        Assert.Single(noChapters);
        Assert.Equal(new TimelineChapterSegment(0.0, 1.0, string.Empty), noChapters[0]);

        var zeroDuration = PlayerTimelineState.ComputeChapterSegments(
            [new LibMpvChapter(TimeSpan.Zero, "Intro")],
            TimeSpan.Zero);
        Assert.Single(zeroDuration);
        Assert.Equal(new TimelineChapterSegment(0.0, 1.0, string.Empty), zeroDuration[0]);
    }

    [Fact]
    public void ComputeChapterSegments_SplitsNormalizedSegmentsCorrectly()
    {
        var duration = TimeSpan.FromSeconds(100);
        var chapters = new List<LibMpvChapter>
        {
            new(TimeSpan.Zero, "Intro"),
            new(TimeSpan.FromSeconds(25), "Part 1"),
            new(TimeSpan.FromSeconds(75), "Outro")
        };

        var segments = PlayerTimelineState.ComputeChapterSegments(chapters, duration);

        Assert.Equal(3, segments.Count);
        Assert.Equal(new TimelineChapterSegment(0.0, 0.25, "Intro"), segments[0]);
        Assert.Equal(new TimelineChapterSegment(0.25, 0.75, "Part 1"), segments[1]);
        Assert.Equal(new TimelineChapterSegment(0.75, 1.0, "Outro"), segments[2]);
    }

    [Fact]
    public void ComputeChapterSegments_PrependsLeadingSegmentWhenFirstChapterStartsAfterZero()
    {
        var duration = TimeSpan.FromSeconds(100);
        var chapters = new List<LibMpvChapter>
        {
            new(TimeSpan.FromSeconds(20), "Main"),
            new(TimeSpan.FromSeconds(80), "End")
        };

        var segments = PlayerTimelineState.ComputeChapterSegments(chapters, duration);

        Assert.Equal(3, segments.Count);
        Assert.Equal(new TimelineChapterSegment(0.0, 0.2, string.Empty), segments[0]);
        Assert.Equal(new TimelineChapterSegment(0.2, 0.8, "Main"), segments[1]);
        Assert.Equal(new TimelineChapterSegment(0.8, 1.0, "End"), segments[2]);
    }

    [Fact]
    public void YouTubeChapterParser_ParsesCommonDescriptionFormats()
    {
        const string description = """
            Check out my links below!

            Chapters:
            0:00 Intro
            01:25 - Getting Started
            [05:10] Deep Dive
            10:00 - 12:30 Demo Section
            1:02:03 Outro

            Thanks for watching!
            """;

        var chapters = SilverScreen.Core.Player.YouTubeChapterParser.ParseFromDescription(description);

        Assert.Equal(5, chapters.Count);
        Assert.Equal(new SilverScreen.Core.Player.VideoChapter(TimeSpan.Zero, "Intro"), chapters[0]);
        Assert.Equal(new SilverScreen.Core.Player.VideoChapter(TimeSpan.FromSeconds(85), "Getting Started"), chapters[1]);
        Assert.Equal(new SilverScreen.Core.Player.VideoChapter(TimeSpan.FromSeconds(310), "Deep Dive"), chapters[2]);
        Assert.Equal(new SilverScreen.Core.Player.VideoChapter(TimeSpan.FromMinutes(10), "Demo Section"), chapters[3]);
        Assert.Equal(new SilverScreen.Core.Player.VideoChapter(new TimeSpan(1, 2, 3), "Outro"), chapters[4]);
    }

    [Fact]
    public void YouTubeChapterParser_ParsesTrailingTimestamps()
    {
        const string description = """
            Intro 0:00
            Main Topic - 2:15
            Summary (8:40)
            """;

        var chapters = SilverScreen.Core.Player.YouTubeChapterParser.ParseFromDescription(description);

        Assert.Equal(3, chapters.Count);
        Assert.Equal("Intro", chapters[0].Title);
        Assert.Equal(TimeSpan.FromSeconds(135), chapters[1].Start);
        Assert.Equal("Main Topic", chapters[1].Title);
        Assert.Equal(TimeSpan.FromSeconds(520), chapters[2].Start);
        Assert.Equal("Summary", chapters[2].Title);
    }

    [Fact]
    public void YouTubeChapterParser_IgnoresDescriptionsWithoutZeroStartOrMultipleTimestamps()
    {
        Assert.Empty(SilverScreen.Core.Player.YouTubeChapterParser.ParseFromDescription("Check out 2:30 for the best part!"));
        Assert.Empty(SilverScreen.Core.Player.YouTubeChapterParser.ParseFromDescription("0:00 Only one timestamp"));
        Assert.Empty(SilverScreen.Core.Player.YouTubeChapterParser.ParseFromDescription(null));
    }
}
