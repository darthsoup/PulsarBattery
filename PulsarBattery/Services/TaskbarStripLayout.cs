using System;
using System.Collections.Generic;
using System.Linq;

namespace PulsarBattery.Services;

/// <summary>Whether the strip is on the taskbar, and why not.</summary>
internal enum TaskbarStripPlace
{
    /// <summary>The taskbar has not answered yet, or it is gone or hidden.</summary>
    Unknown,
    Shown,
    NoRoom,
    AtSide,
}

/// <summary>A button of the taskbar in screen pixels. The ids of task buttons name programs: never log them.</summary>
internal readonly record struct TaskbarElement(string? Id, int Left, int Right);

/// <summary>Where the task buttons end and the Widgets button beside the tray begins, in taskbar pixels.</summary>
/// <param name="TrayLeft">Where the tray began at that time.</param>
internal sealed record TaskbarRow(int TasksRight, int WidgetsLeft = int.MaxValue, int TrayLeft = int.MaxValue)
{
    /// <summary>For a row that cannot be read.</summary>
    public static readonly TaskbarRow NoRoom = new(int.MaxValue / 2, 0, 0);

    /// <summary>The Widgets button moves with the tray. Before the next answer that only counts when it takes room.</summary>
    public int WidgetsLeftAt(int trayLeft) => WidgetsLeft - Math.Max(0, TrayLeft - trayLeft);

    /// <summary>For a strip without room: it wants some to spare, and the buttons may take what a narrower tray sets free.</summary>
    public TaskbarRow ForReturn(int spare) => this with { TasksRight = TasksRight + spare, WidgetsLeft = Math.Min(WidgetsLeft, TrayLeft) };

    /// <summary>What counts after a question: less room at once, more only when nothing has moved for a while.</summary>
    /// <param name="answer">Null when there was none.</param>
    /// <param name="isFirstTimeout">Explorer was only too slow, and not for the second time in a row.</param>
    public static TaskbarRow? After(TaskbarRow? known, TaskbarRow? answer, bool isSettled, bool isFirstTimeout)
    {
        if (answer is null)
        {
            // Without an event nothing has changed. After one, the new button is already on the taskbar.
            return isSettled && isFirstTimeout ? known : NoRoom;
        }

        return isSettled ? answer : known?.And(answer);
    }

    /// <summary>Only the room that is free in both.</summary>
    private TaskbarRow And(TaskbarRow newer) => new(
        Math.Max(TasksRight, newer.TasksRight),
        Math.Min(WidgetsLeftAt(newer.TrayLeft), newer.WidgetsLeft),
        Math.Min(TrayLeft, newer.TrayLeft));
}

internal static class TaskbarStripLayout
{
    /// <summary>
    /// Left edge of the free slot nearest the tray, skipping other apps' taskbar widgets, or null when
    /// the strip would cover the task buttons. All values are physical pixels in taskbar coordinates.
    /// </summary>
    public static int? FindLeft(int trayLeft, TaskbarRow row, int width, int gap, IReadOnlyList<(int Left, int Right)> widgets)
    {
        var x = Math.Min(trayLeft, row.WidgetsLeftAt(trayLeft)) - gap - width;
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

        return x >= row.TasksRight + gap ? x : null;
    }

    /// <summary>A centered row ends as far from the right as the Start button is from the left, all in screen pixels.</summary>
    public static TaskbarRow CenteredRow(int barRight, (int Left, int Right)? start) =>
        start is { } button && button.Right > button.Left ? new(barRight - button.Left) : TaskbarRow.NoRoom;

    /// <summary>
    /// Reads the children of the taskbar frame. Everything but the Widgets button counts as part of the row, so
    /// what nobody knows costs room instead of being covered. Null without any.
    /// </summary>
    public static TaskbarRow? ReadRow(int barLeft, int trayLeft, IEnumerable<TaskbarElement> elements)
    {
        // Windows parks unused buttons far outside the bar, and newer versions may list the tray in here too.
        var buttons = elements
            .Where(element => element.Left < element.Right && element.Right > barLeft && element.Left < trayLeft)
            .ToLookup(element => element.Id == "WidgetsButton");
        if (!buttons[false].Any())
        {
            return null;
        }

        var right = buttons[false].Max(button => button.Right);
        foreach (var widgets in buttons[true])
        {
            // Before an update of Windows 11 24H2 it stands in the row, not beside the tray.
            if (widgets.Left - right >= trayLeft - widgets.Right)
            {
                return new(right - barLeft, widgets.Left - barLeft, trayLeft - barLeft);
            }

            right = Math.Max(right, widgets.Right);
        }

        return new(right - barLeft, TrayLeft: trayLeft - barLeft);
    }

    /// <summary>
    /// The visible part of the taskbar. Its window can be taller than that (tablets); the Start button then
    /// has the visible height.
    /// </summary>
    public static (int Top, int Height) Band(int barHeight, int startHeight, bool isAtTop) =>
        !isAtTop && startHeight > 0 && startHeight < barHeight ? (barHeight - startHeight, startHeight) : (0, barHeight);

    /// <summary>What a widget of another program really covers; null for nothing.</summary>
    /// <param name="regionKind">Result of GetWindowRgnBox: 0 none, 1 empty, 2 a rectangle, 3 several.</param>
    public static (int Left, int Right)? VisiblePart(int left, int right, int regionKind, int boxLeft, int boxRight) =>
        regionKind switch { 2 or 3 => (left + boxLeft, left + boxRight), 1 => null, _ => (left, right) };
}
