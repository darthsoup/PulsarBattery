namespace PulsarBattery.Tools;

internal enum FlyoutAction
{
    None,
    Open,
    Close,
}

/// <summary>Decides what a click on the icon or the strip does to the flyout. All times are values of Environment.TickCount64.</summary>
internal static class FlyoutClick
{
    /// <param name="deactivatedAt">When losing the activation closed it, otherwise 0.</param>
    /// <param name="clickedAt">When the click arrived from the icon, or the press on the strip; null if Windows names a key.</param>
    public static FlyoutAction Decide(bool isOpen, long openedAt, long deactivatedAt, long? clickedAt)
    {
        if (isOpen)
        {
            // Windows reports a button up and Enter twice at times; the second one must not close what the first has opened.
            return clickedAt > openedAt + 300 ? FlyoutAction.Close : FlyoutAction.None;
        }

        // Pressing the icon has closed the flyout, but Windows 11 tells of the click only after the release: the same click
        // must not open it again. Half a second is its time for a double click.
        return deactivatedAt > clickedAt - 500 ? FlyoutAction.None : FlyoutAction.Open;
    }
}
