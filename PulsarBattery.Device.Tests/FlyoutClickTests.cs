using PulsarBattery.Tools;

namespace PulsarBattery.Device.Tests;

public sealed class FlyoutClickTests
{
    private const long Opened = 10_000;

    [Theory]
    [InlineData(false, 0, 0, 9_900L, (int)FlyoutAction.Open)] // the first click
    [InlineData(true, Opened, 0, 9_910L, (int)FlyoutAction.None)] // its button up, reported twice
    [InlineData(true, Opened, 0, 10_050L, (int)FlyoutAction.None)] // the same, after the flyout is open
    [InlineData(true, Opened, 0, 12_000L, (int)FlyoutAction.Close)] // a click on the strip, which takes no activation
    [InlineData(false, Opened, 11_990, 12_000L, (int)FlyoutAction.None)] // the press on the icon has closed it
    [InlineData(false, Opened, 11_600, 12_000L, (int)FlyoutAction.None)] // the same with a button that is held
    [InlineData(false, Opened, 12_010, 12_000L, (int)FlyoutAction.None)] // the same, noticed after the click
    [InlineData(false, Opened, 10_400, 10_460L, (int)FlyoutAction.None)] // second button up of a double click: the main window has closed it
    [InlineData(false, Opened, 11_000, 12_000L, (int)FlyoutAction.Open)] // closed elsewhere before
    [InlineData(false, 0, 0, null, (int)FlyoutAction.Open)] // Enter
    [InlineData(true, Opened, 0, null, (int)FlyoutAction.None)] // Enter, reported twice
    [InlineData(false, Opened, 11_990, null, (int)FlyoutAction.Open)] // Win+B has closed it, Enter opens it again
    public void OneClickDoesOneThing(bool isOpen, long openedAt, long deactivatedAt, long? clickedAt, int expected) =>
        Assert.Equal((FlyoutAction)expected, FlyoutClick.Decide(isOpen, openedAt, deactivatedAt, clickedAt));
}
