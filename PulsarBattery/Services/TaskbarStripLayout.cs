using System.Collections.Generic;

namespace PulsarBattery.Services;

internal static class TaskbarStripLayout
{
    /// <summary>
    /// Left edge of the free slot nearest the tray, skipping other apps' taskbar widgets, or null when
    /// the strip would cover the task buttons. All values are physical pixels in taskbar coordinates.
    /// </summary>
    public static int? FindLeft(int trayLeft, int tasksRight, int width, int gap, IReadOnlyList<(int Left, int Right)> widgets)
    {
        var x = trayLeft - gap - width;
        for (var moved = true; moved;)
        {
            moved = false;
            foreach (var (left, right) in widgets)
            {
                if (left < right && left < x + width && right > x)
                {
                    x = left - gap - width;
                    moved = true;
                }
            }
        }

        return x >= tasksRight + gap ? x : null;
    }
}
