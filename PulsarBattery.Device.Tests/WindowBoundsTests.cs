using PulsarBattery.Services;
using PulsarBattery.Tools;
using Windows.Graphics;

namespace PulsarBattery.Device.Tests;

public sealed class WindowBoundsTests
{
    private static readonly RectInt32 FullHd = new(0, 0, 1920, 1032);

    // Bounds of snapped windows may overhang the work area by the invisible resize border.
    private const int Border = 8;

    [Fact]
    public void FirstStartIsCentredAtTheDefaultSize() =>
        Assert.Equal(new WindowPlacement(400, 116, 1120, 800), WindowBounds.Fit(null, FullHd, 96));

    [Fact]
    public void FirstStartScalesWithTheDisplay() =>
        Assert.Equal(
            new WindowPlacement(1080, 456, 1680, 1200, Dpi: 144),
            WindowBounds.Fit(null, new RectInt32(0, 0, 3840, 2112), 144));

    [Theory]
    [InlineData(1024, 720, 96)]
    [InlineData(1366, 720, 144)]
    [InlineData(400, 300, 96)]
    public void FirstStartNeverExceedsTheWorkArea(int width, int height, int dpi)
    {
        var workArea = new RectInt32(100, 50, width, height);

        var result = WindowBounds.Fit(null, workArea, dpi);

        Assert.InRange(result.X, workArea.X, workArea.X + width - result.Width);
        Assert.InRange(result.Y, workArea.Y, workArea.Y + height - result.Height);
    }

    [Theory]
    [InlineData(0, 0, 1120, 800)]
    [InlineData(700, 200, 1220, 832)]
    [InlineData(-Border, 0, 960 + (2 * Border), 1032 + Border)]
    [InlineData(-Border, 0, 1920 + (2 * Border), 1032 + Border)]
    public void PlacementThatFitsIsKept(int x, int y, int width, int height)
    {
        var saved = new WindowPlacement(x, y, width, height);

        Assert.Equal(saved, WindowBounds.Fit(saved, FullHd, 96));
    }

    [Theory]
    [InlineData(-2500, 100, -Border, 100)]
    [InlineData(4000, 100, 1920 + Border - 1000, 100)]
    [InlineData(100, -900, 100, 0)]
    [InlineData(100, 3000, 100, 1032 + Border - 700)]
    [InlineData(int.MinValue, int.MaxValue, -Border, 1032 + Border - 700)]
    public void WindowOfAMissingDisplayMovesIntoView(int x, int y, int expectedX, int expectedY) =>
        Assert.Equal(
            new WindowPlacement(expectedX, expectedY, 1000, 700),
            WindowBounds.Fit(new WindowPlacement(x, y, 1000, 700), FullHd, 96));

    [Fact]
    public void DisplayLeftOfThePrimaryOneIsRespected()
    {
        var left = new RectInt32(-2560, -200, 2560, 1392);
        var saved = new WindowPlacement(-2000, -100, 1120, 800);

        Assert.Equal(saved, WindowBounds.Fit(saved, left, 96));
        Assert.Equal(saved with { X = Border - 1120 }, WindowBounds.Fit(saved with { X = 500 }, left, 96));
    }

    [Fact]
    public void WindowShrinksToALowerResolution() =>
        Assert.Equal(
            new WindowPlacement(-Border, 0, 1280 + (2 * Border), 680 + Border),
            WindowBounds.Fit(new WindowPlacement(200, 100, 1600, 1000), new RectInt32(0, 0, 1280, 680), 96));

    [Theory]
    [InlineData(96, 144, 900, 700, 1350, 1050)]
    [InlineData(144, 96, 1350, 1050, 900, 700)]
    public void SizeFollowsAChangedScale(int from, int to, int width, int height, int expectedWidth, int expectedHeight) =>
        Assert.Equal(
            new WindowPlacement(100, 80, expectedWidth, expectedHeight, Dpi: to),
            WindowBounds.Fit(new WindowPlacement(100, 80, width, height, Dpi: from), new RectInt32(0, 0, 3840, 2112), to));

    [Fact]
    public void TinyWindowGrowsToTheMinimumSize()
    {
        var result = WindowBounds.Fit(new WindowPlacement(1900, 1000, 1, 1), FullHd, 96);

        Assert.Equal(WindowBounds.MinimumSize(FullHd, 96), new SizeInt32(result.Width, result.Height));
        Assert.Equal(1920 + Border, result.X + result.Width);
        Assert.Equal(1032 + Border, result.Y + result.Height);
    }

    [Fact]
    public void MinimumSizeScalesButNeverExceedsTheWorkArea()
    {
        Assert.Equal(new SizeInt32(480, 420), WindowBounds.MinimumSize(FullHd, 96));
        Assert.Equal(new SizeInt32(720, 630), WindowBounds.MinimumSize(FullHd, 144));
        Assert.Equal(new SizeInt32(800, 560), WindowBounds.MinimumSize(new RectInt32(0, 0, 800, 560), 192));
    }

    [Fact]
    public void MaximizedWindowKeepsItsStateAndGetsAVisibleSizeToGoBackTo() =>
        Assert.Equal(
            new WindowPlacement(1920 + Border - 1120, 100, 1120, 800, IsMaximized: true),
            WindowBounds.Fit(new WindowPlacement(2500, 100, 1120, 800, IsMaximized: true), FullHd, 96));

    [Fact]
    public void FittingTwiceChangesNothingMore()
    {
        var once = WindowBounds.Fit(new WindowPlacement(5000, -300, 3000, 200, Dpi: 120), FullHd, 144);

        Assert.Equal(once, WindowBounds.Fit(once, FullHd, 144));
    }
}
