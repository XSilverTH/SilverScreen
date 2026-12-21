using SilverScreen.Player.Surface;
using Xunit;

namespace SilverScreen.Tests.Player;

public sealed class PlayerFrameTimingTests
{
    [Fact]
    public void ComputeFrameSchedule_30FpsOn60Hz_WaitsForNearestVsync()
    {
        const long nowUs = 100_000;
        const long refreshUs = 16_667;
        const long nextPresUs = 110_000; // Vsyncs at 110.0ms, 126.667ms, 143.334ms
        const long targetUs = 132_000;   // Nearest is 126.667ms (k = 1)

        var decision = PlayerSurfaceView.ComputeFrameSchedule(nowUs, targetUs, refreshUs, nextPresUs);

        Assert.Equal(PlayerSurfaceView.FrameScheduleKind.WaitTimeout, decision.Kind);
        // Wakes just after the 110.0ms vsync (~10.5ms from now) so GTK paints for 126.667ms.
        Assert.Equal(10u, decision.DelayMs);
    }

    [Fact]
    public void ComputeFrameSchedule_30FpsOn120Hz_SleepsUntilNearestVsyncWindow()
    {
        const long nowUs = 100_000;
        const long refreshUs = 8_333;
        const long nextPresUs = 108_333; // Vsyncs at 108.33, 116.67, 125.00, 133.33ms
        const long targetUs = 132_000;   // Nearest is 133.33ms (k = 3)

        var decision = PlayerSurfaceView.ComputeFrameSchedule(nowUs, targetUs, refreshUs, nextPresUs);

        Assert.Equal(PlayerSurfaceView.FrameScheduleKind.WaitTimeout, decision.Kind);
        // Wakes just after 125.00ms (~25.5ms from now) so GTK paints for 133.33ms without idle 120Hz ticks.
        Assert.Equal(25u, decision.DelayMs);
    }

    [Fact]
    public void ComputeFrameSchedule_TargetWithinHalfRefreshOfNextVsync_RendersNow()
    {
        const long nowUs = 100_000;
        const long refreshUs = 16_667;
        const long nextPresUs = 110_000;
        const long targetUs = 116_700; // Within 110.0 + 8.333ms -> nextPres is nearest

        var decision = PlayerSurfaceView.ComputeFrameSchedule(nowUs, targetUs, refreshUs, nextPresUs);

        Assert.Equal(PlayerSurfaceView.FrameScheduleKind.RenderNow, decision.Kind);
    }

    [Fact]
    public void ComputeFrameSchedule_OverdueTarget_RendersNow()
    {
        var decision = PlayerSurfaceView.ComputeFrameSchedule(100_000, 95_000, 16_667, 110_000);

        Assert.Equal(PlayerSurfaceView.FrameScheduleKind.RenderNow, decision.Kind);
    }

    [Fact]
    public void ComputeFrameSchedule_VeryShortWaitBeforeVsyncBoundary_UsesNextTickFallback()
    {
        const long nowUs = 100_000;
        const long refreshUs = 16_667;
        const long nextPresUs = 100_200; // Next vsync is 0.2ms away, target is for the following vsync (116.87ms)
        const long targetUs = 115_000;

        var decision = PlayerSurfaceView.ComputeFrameSchedule(nowUs, targetUs, refreshUs, nextPresUs);

        Assert.Equal(PlayerSurfaceView.FrameScheduleKind.WaitNextTick, decision.Kind);
    }

    [Fact]
    public void ComputeFrameSchedule_MissingRefreshAndPresentation_FallsBackTo60Hz()
    {
        const long nowUs = 100_000;
        const long targetUs = 135_000; // 35ms ahead; fallback nextPres = 116.667ms, nearest = 133.334ms (k = 1)

        var decision = PlayerSurfaceView.ComputeFrameSchedule(nowUs, targetUs, 0, 0);

        Assert.Equal(PlayerSurfaceView.FrameScheduleKind.WaitTimeout, decision.Kind);
        Assert.Equal(17u, decision.DelayMs);
    }

    [Fact]
    public void ShouldRenderOnTick_ReturnsTrueOnlyWhenCurrentTickIsNearestOrPast()
    {
        const long refreshUs = 8_333;
        const long targetUs = 132_000;

        Assert.False(PlayerSurfaceView.ShouldRenderOnTick(117_000, targetUs, refreshUs, 125_000));
        Assert.True(PlayerSurfaceView.ShouldRenderOnTick(125_500, targetUs, refreshUs, 133_333));
        Assert.True(PlayerSurfaceView.ShouldRenderOnTick(133_000, targetUs, refreshUs, 141_666));
    }
}
