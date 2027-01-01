using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using Windows.UI.ViewManagement;

namespace PulsarBattery.Services;

/// <param name="Percentage">Null until the first reading.</param>
/// <param name="IsStale">The device is unreachable and Percentage is the last known value.</param>
/// <param name="Title">One fact per line, as in the tooltip of the tray icon.</param>
internal sealed record TaskbarStripState(int? Percentage, bool IsCharging, bool IsLow, bool IsStale, string Title);

/// <summary>What pointer and flyout make of the strip, with the states of the clock and Quick Settings.</summary>
internal enum TaskbarStripPointer
{
    Rest,
    Hover,
    Pressed,
    Open,
    OpenHover,
    OpenPressed,
}

/// <summary>
/// The system colors of a contrast theme. Numbers, because two Color values of the same system color stay
/// equal when the theme changes.
/// </summary>
internal readonly record struct TaskbarStripContrast(int Window, int WindowText, int Highlight, int HighlightText, int GrayText);

/// <summary>Draws the strip at its exact physical size, so the shell never rescales it.</summary>
internal static class TaskbarStripRenderer
{
    private const string MouseGlyph = "\uE962";
    private const float BoltWidth = 7;

    // GDI knows no automatic optical size: "Small" is the cut that XAML takes for 12 px.
    private static readonly string TextFamily = PickFamily("Segoe UI Variable Small", "Segoe UI");
    private static readonly string IconFamily = PickFamily("Segoe Fluent Icons", "Segoe MDL2 Assets");

    /// <summary>The color of the mouse, which the number in the tray icon shares.</summary>
    public static Color Ink(TaskbarStripState state, bool lightTheme, TaskbarStripContrast? contrast) =>
        Colors.Choose(state, lightTheme, TaskbarStripPointer.Rest, contrast).Glyph;

    public static TaskbarStripContrast? ReadContrast()
    {
        try
        {
            return new AccessibilitySettings().HighContrast
                ? new(SystemColors.Window.ToArgb(), SystemColors.WindowText.ToArgb(), SystemColors.Highlight.ToArgb(),
                    SystemColors.HighlightText.ToArgb(), SystemColors.GrayText.ToArgb())
                : null;
        }
        catch
        {
            return null;
        }
    }

    /// <returns>A premultiplied bitmap; the caller disposes it.</returns>
    public static Bitmap Render(TaskbarStripState state, int height, bool isAtTop, float scale, bool lightTheme, TaskbarStripPointer pointer, TaskbarStripContrast? contrast)
    {
        int Px(float dip) => (int)MathF.Floor((dip * scale) + 0.5f);

        // The taskbar of 32 DIP has smaller glyphs and a plate that comes closer to its edges.
        var isSmall = height < 40 * scale;
        var glyphSize = isSmall ? 12f : 16f;
        using var iconFont = new GdiFont(IconFamily, glyphSize * scale);
        using var textFont = new GdiFont(TextFamily, 12 * scale);

        var hasLevel = state.Percentage is not null;
        var hasBolt = hasLevel && state.IsCharging && !state.IsStale;
        // The mouse fills the em from 2/16 to 13/16. Padding and gap count from its ink, as at the battery of Windows.
        var iconX = Px(8 - (glyphSize * 2 / 16));
        // Not the 3 of Windows: the mouse is taller than its battery and would seem to stick to the digit.
        // Counted from where the mouse really lands and rounded up, or the roundings can take a part of the gap.
        var textX = iconX + (int)MathF.Ceiling(((glyphSize * 13 / 16) + 5) * scale);
        // All digits but 1 are equally wide, so nothing moves while the level counts from 99 to 10.
        var textEnd = textX + textFont.Measure(state.Percentage switch { >= 100 => "100%", < 10 => "0%", _ => "00%" });
        // One less than beside the mouse: the bolt is slanted, so the same gap would look wider.
        var boltX = textEnd + Px(4);
        // Without a level there is only the mouse, in a cell as wide as the one of a tray icon.
        var width = !hasLevel ? Px(isSmall ? 28 : 32) : (hasBolt ? boltX + Px(BoltWidth) : textEnd) + Px(8);
        var glyphX = hasLevel ? iconX : (int)MathF.Round((width / 2f) - (glyphSize * scale * 7.5f / 16));

        var colors = Colors.Choose(state, lightTheme, pointer, contrast);
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            // Alpha 1 takes the clicks for the whole cell. The rows towards the desktop stay open: an auto-hidden taskbar
            // leaves them on the screen and opens only when the pointer hits its own window.
            using var hit = new SolidBrush(Color.FromArgb(1, 128, 128, 128));
            g.FillRectangle(hit, 0, isAtTop ? 0 : Px(2), width, height - Px(2));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            if (pointer != TaskbarStripPointer.Rest)
            {
                DrawPlate(g, colors, Px(isSmall ? 2 : 4), width, height, scale);
            }

            if (hasBolt)
            {
                DrawBolt(g, colors.Bolt, boltX, height / 2f, scale);
            }
        }

        DrawText(bitmap, MouseGlyph, iconFont, colors.Glyph, glyphX, (height - iconFont.Height) / 2);
        if (state.Percentage is { } level)
        {
            // As Windows writes its own battery here: no space in any language, the baseline 4 DIP below the middle.
            var baseline = (int)MathF.Round((height / 2f) + (4 * scale));
            DrawText(bitmap, $"{level.ToString(CultureInfo.CurrentCulture)}%", textFont, colors.Text, textX, baseline - textFont.Ascent);
        }

        return bitmap;
    }

    /// <summary>The plate of clock and Quick Settings: a fill inside a line that is brighter or darker on its lit edge.</summary>
    private static void DrawPlate(Graphics g, Colors colors, int inset, int width, int height, float scale)
    {
        var line = Math.Max(1, (int)(scale + 0.5f));
        var radius = 4 * scale;
        var tall = height - (2 * inset);
        using var inner = RoundedRectangle(line, inset + line, width - (2 * line), tall - (2 * line), radius - line);
        using var fill = new SolidBrush(colors.Fill);
        g.FillPath(fill, inner);

        using var ring = RoundedRectangle(0, inset, width, tall, radius);
        ring.AddPath(inner, false);
        // One more pixel on both ends, because GDI+ repeats a gradient from its last line on.
        using var brush = new LinearGradientBrush(new Rectangle(0, inset - 1, width, tall + 2), colors.EdgeTop, colors.EdgeBottom, LinearGradientMode.Vertical);
        float At(float dip) => (1 + (dip * scale)) / (tall + 2);
        brush.InterpolationColors = colors.IsLitFromBelow
            ? new ColorBlend { Colors = [colors.EdgeTop, colors.EdgeTop, colors.EdgeBottom, colors.EdgeBottom], Positions = [0, 1 - At(3), 1 - At(1), 1] }
            : new ColorBlend { Colors = [colors.EdgeTop, colors.EdgeTop, colors.EdgeBottom, colors.EdgeBottom], Positions = [0, At(1), At(3), 1] };
        g.FillPath(brush, ring);
    }

    /// <summary>Solid, because the outlined one of the icon font falls apart at this size.</summary>
    private static void DrawBolt(Graphics g, Color color, int x, float middle, float scale)
    {
        PointF At(float right, float down) => new(x + (right * scale), middle + ((down - 5) * scale));
        using var brush = new SolidBrush(color);
        g.FillPolygon(brush, [At(2, 0), At(6, 0), At(4.6f, 3.6f), At(7, 3.6f), At(1.6f, 10), At(2.6f, 5.8f), At(0, 5.8f)]);
    }

    private readonly record struct Colors(Color Text, Color Glyph, Color Bolt, Color Fill, Color EdgeTop, Color EdgeBottom, bool IsLitFromBelow)
    {
        /// <summary>The values of the taskbar's own XAML, except for low: its dark red is too weak for a number.</summary>
        public static Colors Choose(TaskbarStripState state, bool lightTheme, TaskbarStripPointer pointer, TaskbarStripContrast? contrast)
        {
            var isDim = state.IsStale || state.Percentage is null;
            if (contrast is { } system)
            {
                var ink = Color.FromArgb(pointer != TaskbarStripPointer.Rest ? system.Highlight : isDim ? system.GrayText : system.WindowText);
                var plate = Color.FromArgb(pointer is TaskbarStripPointer.Hover or TaskbarStripPointer.OpenHover ? system.HighlightText : system.Window);
                var line = Color.FromArgb(system.Highlight);
                return new(ink, state.IsLow && !isDim ? line : ink, ink, plate, line, line, false);
            }

            Color Ink(int dark, int light) => lightTheme ? Color.FromArgb(light, 0, 0, 0) : Color.FromArgb(dark, 255, 255, 255);
            Color Plate(int dark, int light) => Color.FromArgb(lightTheme ? light : dark, 255, 255, 255);
            var isPressed = pointer is TaskbarStripPointer.Pressed or TaskbarStripPointer.OpenPressed;
            var low = lightTheme ? Color.FromArgb(0xC4, 0x2B, 0x1C) : Color.FromArgb(0xFF, 0x99, 0xA4);
            var charging = lightTheme ? Color.FromArgb(0x10, 0x7C, 0x10) : Color.FromArgb(0x9F, 0xD8, 0x9F);
            var text = isDim ? Ink(0x87, 0x9E) : state.IsLow ? low : isPressed ? Ink(0xC5, 0x9E) : Ink(0xFF, 0xE4);
            var (fill, edge, faded) = pointer switch
            {
                TaskbarStripPointer.Pressed => (Plate(0x0A, 0x4C), Ink(0x1A, 0x0F), Ink(0x0F, 0x05)),
                TaskbarStripPointer.OpenHover => (Plate(0x15, 0xB3), Ink(0x20, 0x17), Ink(0x15, 0x07)),
                TaskbarStripPointer.OpenPressed => (Plate(0x0A, 0x4C), Ink(0x0A, 0x05), Ink(0x0A, 0x05)),
                _ => (Plate(0x0F, 0x80), Ink(0x1A, 0x0F), Ink(0x0F, 0x05)),
            };
            return new(text, state.IsCharging && !isDim ? charging : text, charging, fill, lightTheme ? faded : edge, lightTheme ? edge : faded, lightTheme);
        }
    }

    /// <summary>
    /// GDI hints stems to whole pixels where GDI+ smears them, but it writes no alpha. So draw white on
    /// black and use the result as the coverage mask for <paramref name="color"/>.
    /// </summary>
    private static void DrawText(Bitmap target, string text, GdiFont font, Color color, int x, int y)
    {
        using var mask = new Bitmap(target.Width, target.Height, PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(mask))
        {
            g.Clear(Color.Black);
            var dc = g.GetHdc();
            var previous = SelectObject(dc, font.Handle);
            SetBkMode(dc, Transparent);
            SetTextColor(dc, 0xFFFFFF);
            TextOut(dc, x, y, text, text.Length);
            SelectObject(dc, previous);
            g.ReleaseHdc(dc);
        }

        var bounds = new Rectangle(Point.Empty, target.Size);
        var coverage = new int[target.Width * target.Height];
        var pixels = new int[coverage.Length];
        var maskData = mask.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        Marshal.Copy(maskData.Scan0, coverage, 0, coverage.Length);
        mask.UnlockBits(maskData);

        var targetData = target.LockBits(bounds, ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
        Marshal.Copy(targetData.Scan0, pixels, 0, pixels.Length);
        // GDI brightens the edges for white on black, so light text is heavier than the clock and dark text looks semibold.
        // With 1.4 the digits have as much ink as the same ones in the clock of Windows 11 at 100 %.
        var gamma = color.GetBrightness() < 0.5f ? 2.4f : 1.4f;
        for (var i = 0; i < pixels.Length; i++)
        {
            var alpha = (int)MathF.Round(MathF.Pow((coverage[i] & 0xFF) / 255f, gamma) * color.A);
            if (alpha == 0)
            {
                continue;
            }

            int Blend(int shift, int source) => ((source * alpha) + (((pixels[i] >> shift) & 0xFF) * (255 - alpha)) + 127) / 255;
            pixels[i] = (Blend(24, 255) << 24) | (Blend(16, color.R) << 16) | (Blend(8, color.G) << 8) | Blend(0, color.B);
        }

        Marshal.Copy(pixels, 0, targetData.Scan0, pixels.Length);
        target.UnlockBits(targetData);
    }

    private static GraphicsPath RoundedRectangle(float x, float y, float width, float height, float radius)
    {
        var d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + width - d, y, d, d, 270, 90);
        path.AddArc(x + width - d, y + height - d, d, d, 0, 90);
        path.AddArc(x, y + height - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static string PickFamily(string preferred, string fallback)
    {
        using var fonts = new InstalledFontCollection();
        return fonts.Families.Any(family => string.Equals(family.Name, preferred, StringComparison.OrdinalIgnoreCase)) ? preferred : fallback;
    }

    private sealed class GdiFont : IDisposable
    {
        public nint Handle { get; }

        public int Ascent { get; }

        public int Height { get; }

        public GdiFont(string family, float pixels)
        {
            Handle = CreateFont(-(int)MathF.Round(pixels), 0, 0, 0, 400, 0, 0, 0, DefaultCharset, 0, 0, AntialiasedQuality, 0, family);
            var metrics = WithDc(dc => GetTextMetrics(dc, out var result) ? result : default);
            Ascent = metrics.Ascent;
            Height = metrics.Height;
        }

        public int Measure(string text) =>
            WithDc(dc => GetTextExtentPoint32(dc, text, text.Length, out var size) ? size.Width : 0);

        public void Dispose() => DeleteObject(Handle);

        private T WithDc<T>(Func<nint, T> action)
        {
            var dc = CreateCompatibleDC(0);
            var previous = SelectObject(dc, Handle);
            try
            {
                return action(dc);
            }
            finally
            {
                SelectObject(dc, previous);
                DeleteDC(dc);
            }
        }
    }

    private const int Transparent = 1;
    private const uint DefaultCharset = 1;
    private const uint AntialiasedQuality = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize
    {
        public int Width;
        public int Height;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TextMetric
    {
        public int Height;
        public int Ascent;
        public int Descent;
        public int InternalLeading;
        public int ExternalLeading;
        public int AverageCharWidth;
        public int MaxCharWidth;
        public int Weight;
        public int Overhang;
        public int DigitizedAspectX;
        public int DigitizedAspectY;
        public char FirstChar;
        public char LastChar;
        public char DefaultChar;
        public char BreakChar;
        public byte Italic;
        public byte Underlined;
        public byte StruckOut;
        public byte PitchAndFamily;
        public byte Charset;
    }

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateFont(int height, int width, int escapement, int orientation, int weight, uint italic,
        uint underline, uint strikeOut, uint charset, uint outputPrecision, uint clipPrecision, uint quality, uint pitchAndFamily, string family);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetTextMetrics(nint dc, out TextMetric metrics);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetTextExtentPoint32(nint dc, string text, int length, out NativeSize size);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern bool TextOut(nint dc, int x, int y, string text, int length);

    [DllImport("gdi32.dll")]
    private static extern int SetBkMode(nint dc, int mode);

    [DllImport("gdi32.dll")]
    private static extern uint SetTextColor(nint dc, uint color);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint dc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint dc);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint dc, nint handle);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint handle);
}
