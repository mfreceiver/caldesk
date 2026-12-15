using Avalonia;
using CalDesk.App.Windowing;

namespace CalDesk.App.Tests;

public sealed class WindowFrameInsetsTests
{
    [Fact]
    public void PaddingFor_ClampsEachSideBetweenZeroAndItsBase()
    {
        var padding = new Thickness(15, 13, 14, 12);
        var insets = new Thickness(-1, 1000, 3, 0);

        Assert.Equal(new Thickness(15, 0, 11, 12), WindowFrameInsets.PaddingFor(padding, insets));
    }

    [Fact]
    public void PaddingFor_TreatsNonFiniteInsetsAsZero()
    {
        var padding = new Thickness(15, 13, 14, 12);
        var insets = new Thickness(double.NaN, double.PositiveInfinity, double.NegativeInfinity, 2);

        Assert.Equal(new Thickness(15, 13, 14, 10), WindowFrameInsets.PaddingFor(padding, insets));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1_000_000)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Measure_InvalidSideKeepsTheWholeLastValidMeasurement(double invalidInset)
    {
        Thickness? lastValid = null;
        var pixels = new Thickness(12, 0, 10, 14);
        var invalidPixels = new Thickness(4, invalidInset, 8, 8);
        var expected = new Thickness(6, 0, 5, 7);

        Assert.Equal(new Thickness(0), WindowFrameInsets.Measure(invalidPixels, 2, ref lastValid));
        Assert.Null(lastValid);
        Assert.Equal(expected, WindowFrameInsets.Measure(pixels, 2, ref lastValid));
        Assert.Equal(expected, WindowFrameInsets.Measure(invalidPixels, 1, ref lastValid));
        Assert.Equal(expected, lastValid);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.Epsilon)]
    public void Measure_InvalidScalingKeepsTheLastValidMeasurement(double scaling)
    {
        Thickness? lastValid = new Thickness(4, 1, 4, 4);

        Assert.Equal(lastValid, WindowFrameInsets.Measure(new Thickness(8), scaling, ref lastValid));
        Assert.Equal(new Thickness(4, 1, 4, 4), lastValid);
    }

    [Fact]
    public void Measure_UnavailableSampleUsesLastValidThenBasePadding()
    {
        Thickness? lastValid = null;
        var padding = new Thickness(15);
        var initial = WindowFrameInsets.Measure(null, 1, ref lastValid);
        Assert.Equal(padding, WindowFrameInsets.PaddingFor(padding, initial));
        Assert.Null(lastValid);

        var first = WindowFrameInsets.Measure(new Thickness(8), 1.25, ref lastValid);
        var latest = WindowFrameInsets.Measure(new Thickness(12, 0, 12, 12), 1.5, ref lastValid);

        Assert.Equal(new Thickness(6.4), first);
        Assert.Equal(new Thickness(8, 0, 8, 8), latest);
        Assert.Equal(latest, WindowFrameInsets.Measure(null, 1, ref lastValid));
    }
}
