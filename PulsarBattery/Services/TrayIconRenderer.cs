using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Globalization;
using System.Runtime.InteropServices;

namespace PulsarBattery.Services;

/// <summary>
/// Everything the tray icon needs to render; value equality drives redraw
/// deduplication in <see cref="TrayIconRenderer.RenderIfChanged"/>.
/// </summary>
public readonly record struct TrayIconState(
    bool ShowBattery,
    bool HasData,
    bool IsStale,
    int Percentage,
    bool IsCharging,
    bool IsLow);

/// <summary>
/// Renders the tray icon at the exact physical tray size so the shell never rescales it; digits are
/// GraphicsPath outlines on whole pixels. Produced Icons are NON-owning wrappers.
/// </summary>
internal sealed class TrayIconRenderer : IDisposable
{
    private const int SmCxSmIcon = 49;
    private const uint MonitorDefaultToPrimary = 1;

    // Segoe UI Semibold in em. Its 1 is narrower than the other digits.
    private const float DigitWidth = 0.555f;
    private const float OneWidth = 0.402f;
    private const float DigitHeight = 0.7f;
    private const float SideBearing = 0.04f;

    // More than the strip has: at 100 % the dash without a mouse would be gone on a tinted taskbar.
    private const int StaleAlpha = 166;

    private (TrayIconState State, int SizePx, bool LightTheme, TaskbarStripContrast? Contrast)? _lastKey;
    private (TrayIconState State, int SizePx, bool LightTheme, TaskbarStripContrast? Contrast)? _pendingKey;

    // Handle lifetime lags one generation: H.NotifyIcon swallows Shell_NotifyIcon failures, so either the
    // new or the previous handle may be the stored one. Destroying only the grandparent keeps both alive.
    private nint _currentHicon;
    private nint _retiredHicon;
    private nint _pendingHicon;
    private bool _disposed;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindow(string className, string? windowName);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(POINT pt, uint flags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint monitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint CreateIconFromResourceEx(byte[] bits, uint size, bool isIcon, uint version, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint hIcon);

    /// <summary>
    /// Fresh Icon when the result would differ, else null; callers must then Commit or Abandon.
    /// Never cached: H.NotifyIcon's setter disposes the outgoing instance, so reuse is use-after-dispose.
    /// </summary>
    public Icon? RenderIfChanged(TrayIconState state, bool force = false)
    {
        if (_disposed)
        {
            return null;
        }

        state = state with { Percentage = Math.Clamp(state.Percentage, 0, 100) };
        var sizePx = GetTrayIconSizePx();
        var key = (state, sizePx, IsSystemLightTheme(), TaskbarStripRenderer.ReadContrast());
        if (!force && _lastKey is { } last && last == key)
        {
            return null;
        }

        using var bitmap = state.ShowBattery
            ? RenderBatteryText(state, sizePx, key.Item3, key.Item4)
            : RenderGearIcon(sizePx);

        var hicon = CreateHicon(bitmap);
        Icon icon;
        try
        {
            icon = Icon.FromHandle(hicon);
        }
        catch
        {
            DestroyIcon(hicon);
            throw;
        }

        // A previous pending handle means the last assignment was never
        // confirmed; treat it as abandoned.
        if (_pendingHicon != 0)
        {
            DestroyIcon(_pendingHicon);
        }

        _pendingHicon = hicon;
        _pendingKey = key;
        return icon;
    }

    /// <summary>
    /// Not <see cref="Bitmap.GetHicon"/>: it multiplies the colors by their alpha and Windows does so once more,
    /// which darkens every soft edge. White digits look thin on a dark taskbar then.
    /// </summary>
    private static nint CreateHicon(Bitmap bitmap)
    {
        using var png = new MemoryStream();
        bitmap.Save(png, ImageFormat.Png);
        var hicon = CreateIconFromResourceEx(png.ToArray(), (uint)png.Length, isIcon: true, version: 0x00030000, 0, 0, 0);
        return hicon != 0 ? hicon : throw new Win32Exception();
    }

    /// <summary>
    /// Assignment succeeded. The superseded handle is only retired (a silent NIM_MODIFY failure would
    /// leave it stored by the library); the previously retired one is destroyed.
    /// </summary>
    public void CommitAssignment()
    {
        if (_pendingHicon == 0)
        {
            return;
        }

        if (_retiredHicon != 0)
        {
            DestroyIcon(_retiredHicon);
        }

        _retiredHicon = _currentHicon;
        _currentHicon = _pendingHicon;
        _pendingHicon = 0;
        _lastKey = _pendingKey;
        _pendingKey = null;
    }

    /// <summary>
    /// Assignment threw. The library may already have stored the new handle, so it is retired rather
    /// than destroyed. Clear the dedupe key so returning to the previous state also retries.
    /// </summary>
    public void AbandonAssignment()
    {
        if (_pendingHicon != 0)
        {
            if (_retiredHicon != 0)
            {
                DestroyIcon(_retiredHicon);
            }

            _retiredHicon = _pendingHicon;
            _pendingHicon = 0;
        }

        _pendingKey = null;
        _lastKey = null;
    }

    private static Bitmap RenderBatteryText(TrayIconState state, int sizePx, bool lightTheme, TaskbarStripContrast? contrast)
    {
        var text = state.HasData ? state.Percentage.ToString(CultureInfo.InvariantCulture) : "–";
        int? level = state.HasData ? state.Percentage : null;
        var color = TaskbarStripRenderer.Ink(new(level, state.IsCharging, state.IsLow, state.IsStale, ""), lightTheme, contrast);
        if (state.IsStale && contrast is null)
        {
            color = Color.FromArgb(StaleAlpha, color);
        }

        // Every digit gets a cell of whole pixels, so all are equally sharp. Fixed per digit count;
        // a shrink-to-fit loop would make the glyphs pulse at 99 <-> 100.
        var em = (text.Length >= 3 ? sizePx * 3 / 8 : sizePx / 2) / DigitWidth;

        var bitmap = new Bitmap(sizePx, sizePx, PixelFormat.Format32bppArgb);
        try
        {
            using var graphics = Graphics.FromImage(bitmap);
            graphics.Clear(Color.Transparent);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;

            using var family = new FontFamily("Segoe UI Semibold");
            using var format = StringFormat.GenericTypographic;
            using var path = new GraphicsPath();
            var ascent = em * family.GetCellAscent(FontStyle.Regular) / family.GetEmHeight(FontStyle.Regular);
            var top = MathF.Round((sizePx + (DigitHeight * em)) / 2f) - ascent;
            var x = -SideBearing * em;
            foreach (var digit in text)
            {
                using var glyph = new GraphicsPath();
                glyph.AddString(digit.ToString(), family, (int)FontStyle.Regular, em, new PointF(x, top), format);
                // Every digit starts on a whole pixel and the 1 ends on one: between two pixels its stem would turn gray.
                var ink = glyph.GetBounds();
                var edge = digit == '1' ? ink.Right : ink.Left;
                using var snap = new Matrix(1, 0, 0, 1, MathF.Round(edge) - edge, 0);
                glyph.Transform(snap);
                path.AddPath(glyph, connect: false);
                x += (digit == '1' ? OneWidth : DigitWidth) * em;
            }

            var bounds = path.GetBounds();
            using var center = new Matrix(1, 0, 0, 1, MathF.Round(((sizePx - bounds.Width) / 2f) - bounds.X), 0);
            path.Transform(center);

            using var brush = new SolidBrush(color);
            graphics.FillPath(brush, path);
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    private static Bitmap RenderGearIcon(int sizePx)
    {
        using var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Assets", "icon.ico"));

        int frame;
        try
        {
            frame = PickFrameSize(stream, sizePx);
        }
        catch
        {
            // Malformed ICONDIR: let GDI+ pick a frame instead of failing
            // every render while gear mode is active.
            frame = sizePx;
        }

        stream.Position = 0;
        using var frameIcon = new Icon(stream, frame, frame);
        using var frameBitmap = frameIcon.ToBitmap();

        // Same non-owning HICON pipeline as text mode: draw the frame onto our
        // own canvas (1:1 for exact frames; high-quality downscale otherwise).
        var bitmap = new Bitmap(sizePx, sizePx, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            using var graphics = Graphics.FromImage(bitmap);
            graphics.Clear(Color.Transparent);
            graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
            graphics.DrawImage(frameBitmap, new Rectangle(0, 0, sizePx, sizePx));
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Smallest embedded frame at least <paramref name="sizePx"/>, else the largest. Chosen explicitly
    /// because Icon(stream, size) closest-match can pick a smaller frame and force a shell upscale.
    /// </summary>
    private static int PickFrameSize(Stream stream, int sizePx)
    {
        Span<byte> header = stackalloc byte[6];
        stream.ReadExactly(header);
        if (header[0] != 0 || header[1] != 0 || header[2] != 1 || header[3] != 0)
        {
            throw new InvalidDataException("not an ICO stream");
        }

        var count = header[4] | (header[5] << 8);

        var best = int.MaxValue;
        var largest = 0;
        Span<byte> entry = stackalloc byte[16];
        for (var i = 0; i < count; i++)
        {
            stream.ReadExactly(entry);
            var width = entry[0] == 0 ? 256 : entry[0];
            var height = entry[1] == 0 ? 256 : entry[1];
            if (width != height)
            {
                continue; // non-square frames would render stretched
            }

            largest = Math.Max(largest, width);
            if (width >= sizePx && width < best)
            {
                best = width;
            }
        }

        if (largest == 0)
        {
            throw new InvalidDataException("no square frames");
        }

        return best == int.MaxValue ? largest : best;
    }

    private static int GetTrayIconSizePx()
    {
        uint dpi = 0;
        try
        {
            var taskbar = FindWindow("Shell_TrayWnd", null);
            if (taskbar != 0)
            {
                dpi = GetDpiForWindow(taskbar);
            }
        }
        catch
        {
        }

        if (dpi == 0)
        {
            dpi = 96;
            try
            {
                var monitor = MonitorFromPoint(default, MonitorDefaultToPrimary);
                if (monitor != 0 && GetDpiForMonitor(monitor, 0 /* MDT_EFFECTIVE_DPI */, out var dpiX, out _) == 0)
                {
                    dpi = dpiX;
                }
            }
            catch
            {
            }
        }

        var size = 0;
        try
        {
            size = GetSystemMetricsForDpi(SmCxSmIcon, dpi);
        }
        catch
        {
        }

        if (size <= 0)
        {
            size = (int)Math.Round(16.0 * dpi / 96.0);
        }

        return size > 0 ? size : 16;
    }

    internal static bool IsSystemLightTheme()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            // The taskbar follows the *system* theme, not the app theme.
            return key?.GetValue("SystemUsesLightTheme") is int value && value == 1;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_pendingHicon != 0)
        {
            DestroyIcon(_pendingHicon);
            _pendingHicon = 0;
        }

        if (_currentHicon != 0)
        {
            DestroyIcon(_currentHicon);
            _currentHicon = 0;
        }

        if (_retiredHicon != 0)
        {
            DestroyIcon(_retiredHicon);
            _retiredHicon = 0;
        }
    }
}
