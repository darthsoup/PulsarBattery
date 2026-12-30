using PulsarBattery.Tools;
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;

namespace PulsarBattery.Services;

/// <param name="Percentage">Null until the first reading.</param>
/// <param name="IsStale">The device is unreachable and Percentage is the last known value.</param>
internal sealed record TaskbarStripState(int? Percentage, bool IsCharging, bool IsLow, bool IsStale, string Title);

/// <summary>Draws the strip at its exact physical size, so the shell never rescales it.</summary>
internal static class TaskbarStripRenderer
{
    private const string MouseGlyph = "\uE962";
    private const string BoltGlyph = "\uE945";
    private static readonly string TextFamily = PickFamily("Segoe UI Variable Text Semibold", "Segoe UI Semibold");
    private static readonly string IconFamily = PickFamily("Segoe Fluent Icons", "Segoe MDL2 Assets");

    /// <returns>A premultiplied bitmap; the caller disposes it.</returns>
    public static Bitmap Render(TaskbarStripState state, int height, float scale, bool lightTheme, bool hover)
    {
        using var iconFont = new GdiFont(IconFamily, 18 * scale);
        using var boltFont = new GdiFont(IconFamily, 12 * scale);
        using var numberFont = new GdiFont(TextFamily, 17 * scale);
        using var unitFont = new GdiFont(TextFamily, 12 * scale);

        var number = state.Percentage?.ToString(CultureInfo.CurrentCulture) ?? "\u2013";
        var hasUnit = state.Percentage is not null;
        var showBolt = state.IsCharging && !state.IsStale;
        int Px(float dip) => (int)MathF.Round(dip * scale);

        var iconX = Px(8);
        var numberX = iconX + iconFont.Measure(MouseGlyph) + Px(5);
        // German separates the percent sign with a space.
        var unitGap = Loc.T("{0}%").Contains('\u00A0') ? 3 : 1;
        var unitX = numberX + numberFont.Measure(number) + Px(unitGap);
        var boltX = (hasUnit ? unitX + unitFont.Measure("%") : unitX) + Px(2);
        var width = (showBolt ? boltX + boltFont.Measure(BoltGlyph) : boltX - Px(2)) + Px(8);

        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            // Fully transparent layered pixels let clicks through to the taskbar, so keep alpha at 1.
            g.Clear(Color.FromArgb(1, 128, 128, 128));
            if (hover)
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                using var path = RoundedRectangle(0, 4 * scale, width, height - (8 * scale), 4 * scale);
                using var fill = new SolidBrush(lightTheme ? Color.FromArgb(160, 255, 255, 255) : Color.FromArgb(22, 255, 255, 255));
                g.FillPath(fill, path);
            }
        }

        var dim = state.IsStale || !hasUnit;
        // The colors of PulsarLevelLowBrush and PulsarLevelChargingBrush in App.xaml.
        var foreground = lightTheme ? Color.FromArgb(dim ? 125 : 228, 0, 0, 0) : Color.FromArgb(dim ? 140 : 255, 255, 255, 255);
        var secondary = lightTheme ? Color.FromArgb(dim ? 110 : 158, 0, 0, 0) : Color.FromArgb(dim ? 110 : 200, 255, 255, 255);
        var low = lightTheme ? Color.FromArgb(196, 43, 28) : Color.FromArgb(255, 153, 164);
        var good = lightTheme ? Color.FromArgb(15, 123, 15) : Color.FromArgb(108, 203, 95);
        var isLow = state.IsLow && !dim;

        // Both text sizes share one baseline; Segoe UI digits are 0.7 em tall.
        var baseline = (int)MathF.Round((height / 2f) + (17 * scale * 0.35f));
        DrawText(bitmap, MouseGlyph, iconFont, foreground, iconX, (height - iconFont.Height) / 2);
        DrawText(bitmap, number, numberFont, isLow ? low : foreground, numberX, baseline - numberFont.Ascent);
        if (hasUnit)
        {
            DrawText(bitmap, "%", unitFont, isLow ? low : secondary, unitX, baseline - unitFont.Ascent);
        }

        if (showBolt)
        {
            DrawText(bitmap, BoltGlyph, boltFont, good, boltX, (height - boltFont.Height) / 2);
        }

        return bitmap;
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
        for (var i = 0; i < pixels.Length; i++)
        {
            var alpha = (coverage[i] & 0xFF) * color.A / 255;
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
