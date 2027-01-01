using PulsarBattery.Tools;
using Windows.Graphics;

namespace PulsarBattery.Device.Tests;

public sealed class FlyoutBoundsTests
{
    private static readonly RectInt32 Monitor = new(0, 0, 1920, 1080);
    private static readonly RectInt32 Screen = new(0, 0, 2560, 1440);

    // The panel with its margin of 12 on every side.
    private static readonly SizeInt32 Host = new(384, 178);

    [Theory]
    [InlineData((int)TaskbarEdge.Left, 48, 0, 1872, 1080, 20, 1000, 48, 902)]
    [InlineData((int)TaskbarEdge.Top, 0, 48, 1920, 1032, 1700, 20, 1536, 48)]
    [InlineData((int)TaskbarEdge.Right, 0, 0, 1872, 1080, 1900, 1000, 1488, 902)]
    [InlineData((int)TaskbarEdge.Bottom, 0, 0, 1920, 1032, 1700, 1060, 1536, 854)]
    public void HostTouchesTheTaskbarAndTheScreenEdge(int edge, int x, int y, int width, int height, int anchorX, int anchorY, int expectedX, int expectedY) =>
        Assert.Equal(
            new RectInt32(expectedX, expectedY, 384, 178),
            FlyoutBounds.Place(new PointInt32(anchorX, anchorY), new RectInt32(x, y, width, height), (TaskbarEdge)edge, Host));

    [Theory]
    [InlineData((int)TaskbarEdge.Bottom, 0, 0)]
    [InlineData((int)TaskbarEdge.Bottom, 959, 0)]
    [InlineData((int)TaskbarEdge.Bottom, 960, 1536)]
    [InlineData((int)TaskbarEdge.Bottom, 1919, 1536)]
    [InlineData((int)TaskbarEdge.Top, 959, 0)]
    [InlineData((int)TaskbarEdge.Top, 960, 1536)]
    [InlineData((int)TaskbarEdge.Left, 1919, 0)]
    [InlineData((int)TaskbarEdge.Right, 0, 1536)]
    public void SideFollowsTheHalfOfTheScreenOnlyForAHorizontalTaskbar(int edge, int anchorX, int expectedX) =>
        Assert.Equal(expectedX, FlyoutBounds.Place(new PointInt32(anchorX, 500), Monitor, (TaskbarEdge)edge, Host).X);

    [Theory]
    [InlineData(-2500, -2560)]
    [InlineData(-1281, -2560)]
    [InlineData(-1280, -384)]
    [InlineData(-10, -384)]
    public void MonitorWithNegativeCoordinatesIsRespected(int anchorX, int expectedX) =>
        Assert.Equal(
            new RectInt32(expectedX, 1014, 384, 178),
            FlyoutBounds.Place(new PointInt32(anchorX, 1230), new RectInt32(-2560, -200, 2560, 1392), TaskbarEdge.Bottom, Host));

    [Theory]
    [InlineData((int)TaskbarEdge.Left)]
    [InlineData((int)TaskbarEdge.Top)]
    [InlineData((int)TaskbarEdge.Right)]
    [InlineData((int)TaskbarEdge.Bottom)]
    public void HostNeverLeavesASmallArea(int edge)
    {
        var area = new RectInt32(100, 50, 300, 120);

        Assert.Equal(area, FlyoutBounds.Place(new PointInt32(390, 60), area, (TaskbarEdge)edge, new SizeInt32(384, 700)));
    }

    // The second bar of each edge is slid out: only a line of 2 px stays on the screen.
    [Theory]
    [InlineData((int)TaskbarEdge.Left, 0, 0, 62, 1080, 62, 0, 1858, 1080)]
    [InlineData((int)TaskbarEdge.Left, -60, 0, 62, 1080, 62, 0, 1858, 1080)]
    [InlineData((int)TaskbarEdge.Top, 0, 0, 1920, 48, 0, 48, 1920, 1032)]
    [InlineData((int)TaskbarEdge.Top, 0, -46, 1920, 48, 0, 48, 1920, 1032)]
    [InlineData((int)TaskbarEdge.Right, 1858, 0, 62, 1080, 0, 0, 1858, 1080)]
    [InlineData((int)TaskbarEdge.Right, 1918, 0, 62, 1080, 0, 0, 1858, 1080)]
    [InlineData((int)TaskbarEdge.Bottom, 0, 1032, 1920, 48, 0, 0, 1920, 1032)]
    [InlineData((int)TaskbarEdge.Bottom, 0, 1078, 1920, 48, 0, 0, 1920, 1032)]
    public void AutoHiddenTaskbarKeepsItsThicknessFree(int edge, int x, int y, int width, int height, int expectedX, int expectedY, int expectedWidth, int expectedHeight) =>
        Assert.Equal(
            new RectInt32(expectedX, expectedY, expectedWidth, expectedHeight),
            FlyoutBounds.FreeArea(Monitor, new RectInt32(x, y, width, height), (TaskbarEdge)edge, isAutoHidden: true));

    [Fact]
    public void TaskbarThatStaysIsAlreadyOutsideTheWorkArea()
    {
        var workArea = new RectInt32(0, 0, 1920, 1032);

        Assert.Equal(workArea, FlyoutBounds.FreeArea(workArea, new RectInt32(0, 1032, 1920, 48), TaskbarEdge.Bottom, isAutoHidden: false));
    }

    [Theory]
    [InlineData(1.0, 0, 2184, 400, 72)]
    [InlineData(1.5, 0, 2084, 600, 108)]
    [InlineData(1.0, 1.25, 2122, 524, 112)]
    public void MiddleOfTheMenuGrowsWithScaleAndTextSize(double scale, double largerText, int x, int width, int height) =>
        Assert.Equal(new RectInt32(x, 1440, width, height), FlyoutBounds.BelowMenu(2384, Screen, scale, largerText));

    [Theory]
    [InlineData(1.0, 1394, 1384)]
    [InlineData(1.0, 1438, 1384)]
    [InlineData(1.25, 1410, 1370)]
    [InlineData(1.5, 1400, 1356)]
    [InlineData(2.0, 1400, 1328)]
    public void MenuStartsAboveTheTaskbarWhateverPartOfItWasClicked(double scale, int y, int expected) =>
        Assert.Equal(expected, MenuY(y, new RectInt32(0, 0, 2560, 1440 - (int)(48 * scale)), Screen, scale));

    [Theory]
    [InlineData(0, 48, 2560, 1392, 20)] // at the top
    [InlineData(62, 0, 2498, 1440, 1400)] // at the left
    [InlineData(0, 0, 2498, 1440, 1400)] // at the right
    public void MenuStaysAtTheIconOfOtherTaskbars(int x, int y, int width, int height, int clickY) =>
        Assert.Equal(clickY, MenuY(clickY, new RectInt32(x, y, width, height), Screen, 1.0));

    // Otherwise the menu would open on the monitor below, far away from the icon.
    [Theory]
    [InlineData(0, 1440, 1368)]
    [InlineData(0, 1500, 1368)]
    [InlineData(2560, 0, 1384)] // to the right and higher than the own one: it is never below the menu
    public void MenuKeepsItsMiddleOffTheMonitorBelow(int nearestX, int nearestY, int expected) =>
        Assert.Equal(expected, MenuY(1416, new RectInt32(0, 0, 2560, 1392), new RectInt32(nearestX, nearestY, 1920, 2160), 1.0));

    private static int MenuY(int y, RectInt32 workArea, RectInt32 nearest, double scale) =>
        FlyoutBounds.MenuY(y, workArea, FlyoutBounds.BelowMenu(2384, Screen, scale, 0), nearest, scale);
}
