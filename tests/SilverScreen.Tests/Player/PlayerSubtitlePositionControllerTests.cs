namespace SilverScreen.Tests.Player;

public sealed class PlayerSubtitlePositionControllerTests
{
    [Fact]
    public void ComputeTargetPosition_ReturnsDefault_WhenControlsHiddenOrInvalidGeometry()
    {
        Assert.Equal(100.0, PlayerSubtitlePositionController.ComputeTargetPosition(false, 1080, 120));
        Assert.Equal(100.0, PlayerSubtitlePositionController.ComputeTargetPosition(true, 0, 120));
        Assert.Equal(100.0, PlayerSubtitlePositionController.ComputeTargetPosition(true, 1080, 0));
    }

    [Fact]
    public void ComputeTargetPosition_LiftsByControlsHeightRatio_AndClampsAtMinimum()
    {
        Assert.Equal(88.0, PlayerSubtitlePositionController.ComputeTargetPosition(true, 1000, 120), 3);
        Assert.Equal(85.0, PlayerSubtitlePositionController.ComputeTargetPosition(true, 800, 120), 3);
        Assert.Equal(
            PlayerSubtitlePositionController.MinSubtitlePosition,
            PlayerSubtitlePositionController.ComputeTargetPosition(true, 150, 120),
            3);
    }

    [Fact]
    public void InterpolateEaseOut_AppliesCubicEaseOutAcrossDuration()
    {
        Assert.Equal(100.0, PlayerSubtitlePositionController.InterpolateEaseOut(100.0, 86.0, 0.0), 3);
        Assert.Equal(86.0, PlayerSubtitlePositionController.InterpolateEaseOut(100.0, 86.0, 250.0), 3);
        Assert.Equal(86.0, PlayerSubtitlePositionController.InterpolateEaseOut(100.0, 86.0, 400.0), 3);

        // At t = 0.5, cubic ease-out is 1 - 0.5^3 = 0.875 of the way to target.
        var half = PlayerSubtitlePositionController.InterpolateEaseOut(100.0, 84.0, 125.0);
        Assert.Equal(86.0, half, 3);

        // Also eases smoothly back down when controls hide.
        var returning = PlayerSubtitlePositionController.InterpolateEaseOut(84.0, 100.0, 125.0);
        Assert.Equal(98.0, returning, 3);
    }
}