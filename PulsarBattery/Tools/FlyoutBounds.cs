using System;
using Windows.Graphics;

namespace PulsarBattery.Tools;

/// <summary>Edge of the screen with the taskbar; order and values of the ABE_ constants.</summary>
internal enum TaskbarEdge
{
    Left,
    Top,
    Right,
    Bottom,
}

/// <summary>Works out where the tray flyout and the tray menu go, in physical pixels.</summary>
internal static class FlyoutBounds
{
    /// <summary>With auto-hide the work area is the whole monitor, so the bar that is on the screen right now is taken off.</summary>
    public static RectInt32 FreeArea(RectInt32 workArea, RectInt32 bar, TaskbarEdge edge, bool isAutoHidden)
    {
        if (!isAutoHidden)
        {
            return workArea;
        }

        // Only the thickness counts: a bar that is hidden may report a place outside the monitor.
        var (x, y, width, height) = (workArea.X, workArea.Y, workArea.Width, workArea.Height);
        return edge switch
        {
            TaskbarEdge.Left => new RectInt32(x + bar.Width, y, width - bar.Width, height),
            TaskbarEdge.Top => new RectInt32(x, y + bar.Height, width, height - bar.Height),
            TaskbarEdge.Right => new RectInt32(x, y, width - bar.Width, height),
            _ => new RectInt32(x, y, width, height - bar.Height),
        };
    }

    /// <summary>The host always touches the edges of the area; its own margin is the visible gap.</summary>
    public static RectInt32 Place(PointInt32 anchor, RectInt32 area, TaskbarEdge edge, SizeInt32 host)
    {
        var width = Math.Min(host.Width, area.Width);
        var height = Math.Min(host.Height, area.Height);
        var isLeft = edge == TaskbarEdge.Left || (edge != TaskbarEdge.Right && anchor.X < area.X + (area.Width / 2));
        return new RectInt32(
            isLeft ? area.X : area.X + area.Width - width,
            edge == TaskbarEdge.Top ? area.Y : area.Y + area.Height - height,
            width,
            height);
    }

    /// <summary>
    /// The library puts its window below the point of the menu, and WinUI opens the menu on the monitor under the middle of it.
    /// That middle is always in this part of the area below the screen.
    /// </summary>
    /// <param name="largerText">Text size of Windows above 100 %: 1.25 for 225 %.</param>
    public static RectInt32 BelowMenu(int x, RectInt32 screen, double scale, double largerText)
    {
        var halfWidth = (int)((200 + (50 * largerText)) * scale);
        return new RectInt32(x - halfWidth, screen.Y + screen.Height, 2 * halfWidth, (int)((72 + (32 * largerText)) * scale));
    }

    /// <summary>
    /// Inside the taskbar, the menu would jump sideways with the height of the click. From 8 above it, it always ends 12 above it.
    /// </summary>
    /// <param name="below">See <see cref="BelowMenu"/>.</param>
    /// <param name="nearest">Bounds of the monitor nearest to <paramref name="below"/>.</param>
    public static int MenuY(int y, RectInt32 workArea, RectInt32 below, RectInt32 nearest, double scale)
    {
        var lowest = workArea.Y + workArea.Height - (int)(8 * scale);
        return Math.Min(y, nearest.Y >= below.Y ? Math.Min(lowest, below.Y - below.Height) : lowest);
    }
}
