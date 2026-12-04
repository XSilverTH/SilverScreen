using SilverScreen.Player.Controls;

namespace SilverScreen.Tests.Player;

public class PlayerControlsBarSpeedTests
{
    [Theory]
    [InlineData(0.25, 0.25)]
    [InlineData(0.5, 0.5)]
    [InlineData(1.0, 1.0)]
    [InlineData(1.25, 1.25)]
    [InlineData(4.0, 4.0)]
    [InlineData(1.05, 1.0)]
    [InlineData(1.12, 1.0)]
    [InlineData(1.13, 1.25)]
    [InlineData(1.2, 1.25)]
    [InlineData(1.37, 1.25)]
    [InlineData(1.38, 1.5)]
    [InlineData(0.1, 0.25)]
    [InlineData(5.0, 4.0)]
    [InlineData(double.NaN, 1.0)]
    [InlineData(double.PositiveInfinity, 1.0)]
    public void SnapSpeed_QuantizesToQuarterStepsWithinBounds(double raw, double expected)
    {
        Assert.Equal(expected, PlayerControlsBarView.SnapSpeed(raw));
    }
}
