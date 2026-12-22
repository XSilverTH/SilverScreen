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
            [new MpvChapter(TimeSpan.Zero, "Intro")],
            TimeSpan.Zero);
        Assert.Single(zeroDuration);
        Assert.Equal(new TimelineChapterSegment(0.0, 1.0, string.Empty), zeroDuration[0]);
    }

    [Fact]
    public void ComputeChapterSegments_SplitsNormalizedSegmentsCorrectly()
    {
        var duration = TimeSpan.FromSeconds(100);
        var chapters = new List<MpvChapter>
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
        var chapters = new List<MpvChapter>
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

    [Fact]
    public void CalculateBufferedRange_ReturnsNormalizedRangeForNetworkVod()
    {
        var range = PlayerTimelineState.CalculateBufferedRange(
            TimeSpan.FromSeconds(25),
            TimeSpan.FromSeconds(60),
            TimeSpan.FromSeconds(100),
            hasMedia: true,
            isNetworkStream: true,
            isLive: false);

        Assert.NotNull(range);
        Assert.Equal(0.25, range!.Value.StartFraction, 6);
        Assert.Equal(0.60, range.Value.EndFraction, 6);
    }

    [Fact]
    public void CalculateBufferedRange_SuppressesLocalLiveAndNonPositiveRanges()
    {
        var duration = TimeSpan.FromSeconds(100);

        Assert.Null(PlayerTimelineState.CalculateBufferedRange(
            TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(50), duration,
            hasMedia: true, isNetworkStream: false, isLive: false));

        Assert.Null(PlayerTimelineState.CalculateBufferedRange(
            TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(50), duration,
            hasMedia: true, isNetworkStream: true, isLive: true));

        Assert.Null(PlayerTimelineState.CalculateBufferedRange(
            TimeSpan.FromSeconds(50), TimeSpan.FromSeconds(40), duration,
            hasMedia: true, isNetworkStream: true, isLive: false));

        Assert.Null(PlayerTimelineState.CalculateBufferedRange(
            TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(50), TimeSpan.Zero,
            hasMedia: true, isNetworkStream: true, isLive: false));

        // Fully buffered (exact duration and within EOF tolerance) -> hidden
        Assert.Null(PlayerTimelineState.CalculateBufferedRange(
            TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(100), duration,
            hasMedia: true, isNetworkStream: true, isLive: false));

        Assert.Null(PlayerTimelineState.CalculateBufferedRange(
            TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(99.7), duration,
            hasMedia: true, isNetworkStream: true, isLive: false));
    }

    [Fact]
    public void GetBufferedRange_StaysAnchoredToPlaybackPositionWhileScrubbing()
    {
        var state = new PlayerTimelineState();
        state.UpdatePlaybackState(
            hasMedia: true,
            position: TimeSpan.FromSeconds(30),
            duration: TimeSpan.FromSeconds(100),
            chapters: [],
            out _,
            isLive: false,
            isPaused: false,
            isSeekable: true,
            isLoading: false,
            bufferedUntil: TimeSpan.FromSeconds(65),
            isBuffering: false,
            isNetworkStream: true);

        state.BeginScrub(30);
        state.UpdateScrub(10);

        // Display position moved to 10s, but buffered range remains anchored at [0.30, 0.65]
        Assert.Equal(TimeSpan.FromSeconds(10), state.DisplayPosition);
        var range = state.GetBufferedRange();
        Assert.NotNull(range);
        Assert.Equal(0.30, range!.Value.StartFraction, 6);
        Assert.Equal(0.65, range.Value.EndFraction, 6);

        // Incoming buffer updates while scrubbing still update BufferedUntil
        state.UpdatePlaybackState(
            hasMedia: true,
            position: TimeSpan.FromSeconds(31),
            duration: TimeSpan.FromSeconds(100),
            chapters: [],
            out var accepted,
            bufferedUntil: TimeSpan.FromSeconds(75));

        Assert.False(accepted);
        var updatedRange = state.GetBufferedRange();
        Assert.NotNull(updatedRange);
        Assert.Equal(0.30, updatedRange!.Value.StartFraction, 6);
        Assert.Equal(0.75, updatedRange.Value.EndFraction, 6);

        state.Reset();
        Assert.Null(state.GetBufferedRange());
    }
}
