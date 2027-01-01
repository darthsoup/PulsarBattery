using PulsarBattery.Services;

namespace PulsarBattery.Device.Tests;

public sealed class TaskbarStripLayoutTests
{
    private static int? Find(int tasksRight, params (int, int)[] widgets) =>
        TaskbarStripLayout.FindLeft(trayLeft: 1000, new(tasksRight), width: 80, gap: 4, widgets);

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

    [Theory]
    [InlineData(2560, 1126, 1434)]
    // A taskbar that begins at 1920 has its middle at 3200.
    [InlineData(4480, 3046, 1434)]
    public void ACenteredRowEndsAsFarFromTheRightAsItBegins(int barRight, int startLeft, int expected) =>
        Assert.Equal(new(expected), TaskbarStripLayout.CenteredRow(barRight, (startLeft, startLeft + 44)));

    [Fact]
    public void WithoutAStartButtonACenteredRowLeavesNoRoom()
    {
        Assert.Equal(TaskbarRow.NoRoom, TaskbarStripLayout.CenteredRow(2560, null));
        Assert.Equal(TaskbarRow.NoRoom, TaskbarStripLayout.CenteredRow(2560, (0, 0)));
        Assert.Null(Place(TaskbarRow.NoRoom));
    }

    // Windows 11 26H2 at 100 %: a bar of 2560 with 33 task buttons, the tray begins at 2350.
    private static readonly TaskbarElement[] RealRow =
    [
        new("StartButton", 0, 55),
        .. Enumerable.Range(0, 33).Select(i => new TaskbarElement("Appid: x", 55 + 44 * i, 99 + 44 * i)),
    ];

    private static TaskbarRow? Read(params TaskbarElement[] more) => TaskbarStripLayout.ReadRow(0, 2350, [.. RealRow, .. more]);

    private static int? Place(TaskbarRow? row, int trayLeft = 2350) => TaskbarStripLayout.FindLeft(trayLeft, row!, 72, 4, []);

    [Fact]
    public void ALeftAlignedRowEndsWithItsLastButton()
    {
        Assert.Equal(1507, Read()!.TasksRight);
        Assert.Equal(2274, Place(Read()));
    }

    [Fact]
    public void WidgetsStandBetweenTheRowAndTheTray()
    {
        var row = Read(new TaskbarElement("WidgetsButton", 2198, 2350));

        Assert.Equal(new(1507, 2198, 2350), row);
        Assert.Equal(2122, Place(row));
    }

    [Theory]
    [InlineData(2310, 2082, 2234)]
    // A narrower tray: Widgets may still be where it was.
    [InlineData(2390, 2122, 2314)]
    public void UntilTheNextAnswerAMovedTrayTakesWidgetsAlongOnlyToTheLeft(int trayLeft, int withWidgets, int without)
    {
        Assert.Equal(withWidgets, Place(Read(new TaskbarElement("WidgetsButton", 2198, 2350)), trayLeft));
        Assert.Equal(without, Place(Read(), trayLeft));
    }

    [Theory]
    [InlineData(2350, 2262, 2274)]
    [InlineData(2350, 2263, null)]
    // The buttons may take what a narrower tray sets free, and a wider one leaves less.
    [InlineData(2390, 2262, 2274)]
    [InlineData(2390, 2263, null)]
    [InlineData(2349, 2262, null)]
    public void WithoutRoomItWantsSomeToSpareInFrontOfTheOldPlaceOfTheTray(int trayLeft, int tasksRight, int? expected) =>
        Assert.Equal(expected, Place(new TaskbarRow(tasksRight, TrayLeft: 2350).ForReturn(8), trayLeft));

    [Theory]
    [InlineData(2110, 2122)]
    [InlineData(2111, null)]
    public void WithoutRoomItNeverComesOutOnWidgets(int tasksRight, int? expected) =>
        Assert.Equal(expected, Place(new TaskbarRow(tasksRight, 2198, 2350).ForReturn(8)));

    [Fact]
    public void ACenteredRowFollowsTheTrayAlsoWithoutRoom() => Assert.Equal(2314, Place(new TaskbarRow(1507).ForReturn(32), 2390));

    [Theory]
    [InlineData(99, 251, 1507)]
    [InlineData(1507, 1551, 1551)]
    public void WidgetsInTheRowTakeNoRoomBesideTheTray(int left, int right, int expected) =>
        Assert.Equal(new(expected, TrayLeft: 2350), Read(new TaskbarElement("WidgetsButton", left, right)));

    [Theory]
    [InlineData("OverflowButton", 2211, 2258, 2274)]
    [InlineData("OverflowButton", 2224, 2271, null)]
    [InlineData("SomethingNew", 2198, 2350, null)]
    public void WhateverElseStandsThereBelongsToTheRow(string id, int left, int right, int? expected) =>
        Assert.Equal(expected, Place(Read(new TaskbarElement(id, left, right))));

    [Fact]
    public void TheTrayAndParkedButtonsAreNotPartOfTheRow() =>
        Assert.Equal(1507, Read(
            new("SystemTrayIcon", 2350, 2382), new("Appid: x", -10000, -9956), new("Appid: x", 9000, 9044), new("SearchButton", 2000, 2000))!.TasksRight);

    [Fact]
    public void ARowIsReadInPixelsOfItsTaskbar()
    {
        var row = TaskbarStripLayout.ReadRow(2560, 4270, [new("StartButton", 2560, 2615), new("WidgetsButton", 4118, 4270)]);

        Assert.Equal(new(55, 1558, 1710), row);
    }

    [Fact]
    public void WithoutAnyButtonThereIsNoAnswer()
    {
        Assert.Null(TaskbarStripLayout.ReadRow(0, 2350, []));
        Assert.Null(TaskbarStripLayout.ReadRow(0, 2350, [new("WidgetsButton", 2198, 2350)]));
    }

    [Fact]
    public void LessRoomCountsAtOnceAndMoreOnlyOnceTheRowHasSettled()
    {
        TaskbarRow wide = new(1507, TrayLeft: 2350), narrow = new(1551, 2198, 2350);
        TaskbarRow? After(TaskbarRow? known, TaskbarRow answer, bool isSettled) =>
            TaskbarRow.After(known, answer, isSettled, isFirstTimeout: false);

        Assert.Equal(narrow, After(wide, narrow, isSettled: false));
        Assert.Equal(narrow, After(narrow, wide, isSettled: false));
        Assert.Equal(wide, After(narrow, wide, isSettled: true));
        Assert.Equal(TaskbarRow.NoRoom, After(TaskbarRow.NoRoom, wide, isSettled: false));
        Assert.Null(After(null, wide, isSettled: false));
        Assert.Equal(wide, After(null, wide, isSettled: true));
    }

    [Theory]
    [InlineData(2238, 2390, 2198, 2350)]
    [InlineData(2158, 2310, 2158, 2310)]
    // The tray is already wider, Widgets still at its old place.
    [InlineData(2198, 2310, 2158, 2310)]
    public void BeforeTheRowHasSettledWidgetsOnlyMovesToTheLeft(int widgetsLeft, int trayLeft, int expectedWidgetsLeft, int expectedTrayLeft) =>
        Assert.Equal(
            new(1507, expectedWidgetsLeft, expectedTrayLeft),
            TaskbarRow.After(new(1507, 2198, 2350), new(1507, widgetsLeft, trayLeft), isSettled: false, isFirstTimeout: false));

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public void OnlyOneLateAnswerWithoutAnEventLeavesTheRowAsItWas(bool isSettled, bool isFirstTimeout, bool isKept)
    {
        var known = new TaskbarRow(1507);

        Assert.Equal(isKept ? known : TaskbarRow.NoRoom, TaskbarRow.After(known, null, isSettled, isFirstTimeout));
    }

    [Theory]
    [InlineData(48, 48, false, 0, 48)]
    [InlineData(72, 48, false, 24, 48)]
    [InlineData(72, 48, true, 0, 72)]
    [InlineData(32, 48, false, 0, 32)]
    [InlineData(48, 0, false, 0, 48)]
    public void TakesTheVisiblePartOfATallTaskbar(int barHeight, int startHeight, bool isAtTop, int top, int height) =>
        Assert.Equal((top, height), TaskbarStripLayout.Band(barHeight, startHeight, isAtTop));

    [Fact]
    public void AWidgetCoversItsRegionOnly()
    {
        (int, int)? Visible(int regionKind) => TaskbarStripLayout.VisiblePart(100, 900, regionKind, 40, 160);

        Assert.Equal((100, 900), Visible(0));
        Assert.Null(Visible(1));
        Assert.Equal((140, 260), Visible(2));
        Assert.Equal((140, 260), Visible(3));
    }
}
