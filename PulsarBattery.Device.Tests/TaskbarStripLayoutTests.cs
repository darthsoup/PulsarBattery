using PulsarBattery.Services;

namespace PulsarBattery.Device.Tests;

public sealed class TaskbarStripLayoutTests
{
    private static int? Find(int tasksRight, params (int, int)[] widgets) =>
        TaskbarStripLayout.FindLeft(trayLeft: 1000, tasksRight, width: 80, gap: 4, widgets);

    [Fact]
    public void SitsBesideTheTray() => Assert.Equal(916, Find(500));

    [Fact]
    public void MovesPastOtherWidgetsInAnyOrder() =>
        Assert.Equal(716, Find(500, (800, 898), (900, 996)));

    [Fact]
    public void IgnoresWidgetsThatDoNotOverlap() => Assert.Equal(916, Find(500, (600, 700), (950, 950)));

    [Theory]
    [InlineData(912, 916)]
    [InlineData(913, null)]
    public void NeverCoversTaskButtons(int tasksRight, int? expected) => Assert.Equal(expected, Find(tasksRight));
}
