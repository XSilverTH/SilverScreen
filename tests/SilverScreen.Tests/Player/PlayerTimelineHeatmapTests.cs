using SilverScreen.Core.Domain;
using SilverScreen.Player.Timeline;

namespace SilverScreen.Tests.Player;

public class PlayerTimelineHeatmapTests
{
    [Fact]
    public void TryCreate_ReturnsNullForMissingEmptySingleOrZeroDuration()
    {
        var validSegments = new[]
        {
            new YouTubeReplayHeatmapSegment(TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(50), 0.2),
            new YouTubeReplayHeatmapSegment(TimeSpan.FromSeconds(50), TimeSpan.FromSeconds(50), 1.0)
        };

        Assert.Null(TimelineHeatmapCurve.TryCreate(null, TimeSpan.FromSeconds(100)));
        Assert.Null(TimelineHeatmapCurve.TryCreate([], TimeSpan.FromSeconds(100)));
        Assert.Null(TimelineHeatmapCurve.TryCreate([validSegments[0]], TimeSpan.FromSeconds(100)));
        Assert.Null(TimelineHeatmapCurve.TryCreate(validSegments, TimeSpan.Zero));
        Assert.Null(TimelineHeatmapCurve.TryCreate(validSegments, TimeSpan.FromSeconds(-10)));
    }

    [Fact]
    public void TryCreate_SuppressesFlatAndLowVarianceCurves()
    {
        var duration = TimeSpan.FromSeconds(100);

        // Completely flat curve
        var flat = Enumerable.Range(0, 20)
            .Select(i => new YouTubeReplayHeatmapSegment(
                TimeSpan.FromSeconds(i * 5),
                TimeSpan.FromSeconds(5),
                0.5))
            .ToArray();
        Assert.Null(TimelineHeatmapCurve.TryCreate(flat, duration));

        // All zeros
        var zeros = Enumerable.Range(0, 20)
            .Select(i => new YouTubeReplayHeatmapSegment(
                TimeSpan.FromSeconds(i * 5),
                TimeSpan.FromSeconds(5),
                0.0))
            .ToArray();
        Assert.Null(TimelineHeatmapCurve.TryCreate(zeros, duration));

        // Tiny noise around 0.95..1.00 (range = 0.05 < 0.08)
        var tinyNoise = Enumerable.Range(0, 20)
            .Select(i => new YouTubeReplayHeatmapSegment(
                TimeSpan.FromSeconds(i * 5),
                TimeSpan.FromSeconds(5),
                0.95 + (i % 2) * 0.05))
            .ToArray();
        Assert.Null(TimelineHeatmapCurve.TryCreate(tinyNoise, duration));

        // 99 identical points + 1 slight bump (low stdDev < 0.025)
        var singleTinyBump = Enumerable.Range(0, 100)
            .Select(i => new YouTubeReplayHeatmapSegment(
                TimeSpan.FromSeconds(i),
                TimeSpan.FromSeconds(1),
                i == 50 ? 0.55 : 0.50))
            .ToArray();
        Assert.Null(TimelineHeatmapCurve.TryCreate(singleTinyBump, duration));
    }

    [Fact]
    public void TryCreate_PreservesRelativeProportionsInsteadOfMinMaxStretching()
    {
        var duration = TimeSpan.FromSeconds(100);
        var segments = new[]
        {
            new YouTubeReplayHeatmapSegment(TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(25), 0.30),
            new YouTubeReplayHeatmapSegment(TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(25), 0.30),
            new YouTubeReplayHeatmapSegment(TimeSpan.FromSeconds(50), TimeSpan.FromSeconds(25), 0.60),
            new YouTubeReplayHeatmapSegment(TimeSpan.FromSeconds(75), TimeSpan.FromSeconds(25), 0.30)
        };

        var curve = TimelineHeatmapCurve.TryCreate(segments, duration);
        Assert.NotNull(curve);

        // Peak (0.60) normalizes to 1.0, while moderately-watched sections (0.30) stay at 0.50 — NOT stretched to 0.0
        Assert.Equal(0.50, curve!.Sample(0.125), 4);
        Assert.Equal(0.50, curve.Sample(0.375), 4);
        Assert.Equal(1.00, curve.Sample(0.625), 4);
        Assert.Equal(0.50, curve.Sample(0.875), 4);
    }

    [Fact]
    public void Sample_InterpolatesSmoothlyAndClampsOutOfRangeFractions()
    {
        var duration = TimeSpan.FromSeconds(100);
        var segments = new[]
        {
            new YouTubeReplayHeatmapSegment(TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(50), 0.20),
            new YouTubeReplayHeatmapSegment(TimeSpan.FromSeconds(50), TimeSpan.FromSeconds(50), 1.00)
        };

        var curve = TimelineHeatmapCurve.TryCreate(segments, duration);
        Assert.NotNull(curve);

        // Midpoints are at 0.25 (0.20) and 0.75 (1.00)
        Assert.Equal(0.20, curve!.Sample(-0.5), 4);
        Assert.Equal(0.20, curve.Sample(0.0), 4);
        Assert.Equal(0.20, curve.Sample(0.25), 4);
        Assert.Equal(0.60, curve.Sample(0.50), 4);
        Assert.Equal(1.00, curve.Sample(0.75), 4);
        Assert.Equal(1.00, curve.Sample(1.0), 4);
        Assert.Equal(1.00, curve.Sample(1.5), 4);
    }

    [Fact]
    public void PlayerTimelineState_HasHeatmap_RespectsSeekableLiveAndReset()
    {
        var state = new PlayerTimelineState();
        var segments = new[]
        {
            new YouTubeReplayHeatmapSegment(TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(25), 0.15),
            new YouTubeReplayHeatmapSegment(TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(25), 0.40),
            new YouTubeReplayHeatmapSegment(TimeSpan.FromSeconds(50), TimeSpan.FromSeconds(25), 1.00),
            new YouTubeReplayHeatmapSegment(TimeSpan.FromSeconds(75), TimeSpan.FromSeconds(25), 0.20)
        };

        state.SetHeatmap(segments);

        // Not yet playing / not seekable -> false
        Assert.False(state.HasHeatmap);

        // Seekable VOD -> true
        state.UpdatePlaybackState(
            hasMedia: true,
            position: TimeSpan.FromSeconds(10),
            duration: TimeSpan.FromSeconds(100),
            chapters: [],
            out _,
            isLive: false,
            isPaused: false,
            isSeekable: true,
            isLoading: false);
        Assert.True(state.HasHeatmap);
        Assert.NotNull(state.HeatmapCurve);

        // Non-seekable -> false
        state.UpdatePlaybackState(
            hasMedia: true,
            position: TimeSpan.FromSeconds(10),
            duration: TimeSpan.FromSeconds(100),
            chapters: [],
            out _,
            isSeekable: false);
        Assert.False(state.HasHeatmap);

        // Live stream -> false
        state.UpdatePlaybackState(
            hasMedia: true,
            position: TimeSpan.FromSeconds(10),
            duration: TimeSpan.FromSeconds(100),
            chapters: [],
            out _,
            isLive: true,
            isSeekable: true);
        Assert.False(state.HasHeatmap);

        // Back to seekable VOD -> true, then Reset() clears it
        state.UpdatePlaybackState(
            hasMedia: true,
            position: TimeSpan.FromSeconds(10),
            duration: TimeSpan.FromSeconds(100),
            chapters: [],
            out _,
            isLive: false,
            isSeekable: true);
        Assert.True(state.HasHeatmap);

        state.Reset();
        Assert.False(state.HasHeatmap);
        Assert.Empty(state.HeatmapSegments);
        Assert.Null(state.HeatmapCurve);
    }
}
