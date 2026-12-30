using PulsarBattery.Services;
using System;
using Windows.Graphics;

namespace PulsarBattery.Tools;

/// <summary>Works out where the main window goes. Input and output are physical pixels, the constants are at 100 % scale.</summary>
internal static class WindowBounds
{
    private const int DefaultWidth = 1120;
    private const int DefaultHeight = 800;

    // Page layouts become unreadable below this size.
    private const int MinimumWidth = 480;
    private const int MinimumHeight = 420;

    // Window bounds include this invisible resize border, so snapped windows reach past the work area by it.
    private const int ResizeBorder = 8;

    public static SizeInt32 MinimumSize(RectInt32 workArea, int dpi) => new(
        Math.Min(Scale(MinimumWidth, dpi), workArea.Width),
        Math.Min(Scale(MinimumHeight, dpi), workArea.Height));

    /// <summary>Moves and shrinks a remembered window until all of it is visible; null gives the centred default.</summary>
    public static WindowPlacement Fit(WindowPlacement? saved, RectInt32 workArea, int dpi)
    {
        if (saved is null)
        {
            var defaultWidth = Math.Min(Scale(DefaultWidth, dpi), workArea.Width);
            var defaultHeight = Math.Min(Scale(DefaultHeight, dpi), workArea.Height);
            return new WindowPlacement(
                workArea.X + ((workArea.Width - defaultWidth) / 2),
                workArea.Y + ((workArea.Height - defaultHeight) / 2),
                defaultWidth,
                defaultHeight,
                Dpi: dpi);
        }

        var border = Scale(ResizeBorder, dpi);
        var left = workArea.X - border;
        var right = workArea.X + workArea.Width + border;
        var bottom = workArea.Y + workArea.Height + border;
        var minimum = MinimumSize(workArea, dpi);
        var width = Resize(saved.Width, saved.Dpi, dpi, minimum.Width, right - left);
        var height = Resize(saved.Height, saved.Dpi, dpi, minimum.Height, bottom - workArea.Y);
        return saved with
        {
            X = Math.Clamp(saved.X, left, right - width),
            Y = Math.Clamp(saved.Y, workArea.Y, bottom - height),
            Width = width,
            Height = height,
            Dpi = dpi,
        };
    }

    private static int Scale(int length, int dpi) => (int)Math.Round(length * dpi / 96.0);

    private static int Resize(int length, int fromDpi, int toDpi, int minimum, int maximum) =>
        (int)Math.Clamp(Math.Round(length * (double)toDpi / fromDpi), minimum, maximum);
}
