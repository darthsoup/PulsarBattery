using System;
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
/// GraphicsPath outlines rasterized at 4x and bicubic-downscaled. Produced Icons are NON-owning wrappers.
/// </summary>
internal sealed class TrayIconRenderer : IDisposable
{
    private const int SmCxSmIcon = 49;
    private const uint MonitorDefaultToPrimary = 1;

    // Contrast halo keeps digits readable over tinted taskbars; the em factors below leave room for it.
    private const int OutlinePx = 1;

    // Supersampling factor: halo stroke and glyph curves rasterize at this scale, then bicubic-downscale.
    private const int TextScale = 4;

    // The last known level of a sleeping mouse stays readable but clearly is not a live value.
    private const float StaleOpacity = 0.55f;

    private static readonly Color ChargingColor = Color.FromArgb(76, 201, 76);
    private static readonly Color ChargingColorLightTheme = Color.FromArgb(23, 125, 45);
    private static readonly Color LowColor = Color.FromArgb(255, 99, 105);
    private static readonly Color LowColorLightTheme = Color.FromArgb(196, 43, 28);

    private (TrayIconState State, int SizePx, bool LightTheme)? _lastKey;
    private (TrayIconState State, int SizePx, bool LightTheme)? _pendingKey;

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
        var key = (state, sizePx, IsSystemLightTheme());
        if (!force && _lastKey is { } last && last == key)
        {
            return null;
        }

        using var bitmap = state.ShowBattery
            ? RenderBatteryText(state, sizePx, key.Item3)
            : RenderGearIcon(sizePx);

        var hicon = bitmap.GetHicon();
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

    private static Bitmap RenderBatteryText(TrayIconState state, int sizePx, bool lightTheme)
    {
        var text = state.HasData ? state.Percentage.ToString(CultureInfo.InvariantCulture) : "–";
        var color = state switch
        {
            { HasData: true, IsStale: false, IsCharging: true } => lightTheme ? ChargingColorLightTheme : ChargingColor,
            { HasData: true, IsLow: true } => lightTheme ? LowColorLightTheme : LowColor,
            _ => lightTheme ? Color.Black : Color.White,
        };

        // Fixed em per digit count (tuned offline with HidProbe icon-preview);
        // a shrink-to-fit loop would make the glyphs pulse at 99 <-> 100.
        var em = (float)Math.Round(sizePx * (text.Length >= 3 ? 0.56f : 0.86f), 1);

        var big = sizePx * TextScale;
        using var supersampled = new Bitmap(big, big, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(supersampled))
        {
            graphics.Clear(Color.Transparent);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;

            using var path = new GraphicsPath();
            using var family = new FontFamily("Segoe UI");
            using var format = StringFormat.GenericTypographic;
            path.AddString(text, family, (int)FontStyle.Bold, em * TextScale, PointF.Empty, format);

            // Center the ink box; digits have no descenders, so ink centering equals cap-height centering.
            var bounds = path.GetBounds();
            using var move = new Matrix();
            move.Translate((big - bounds.Width) / 2f - bounds.X, (big - bounds.Height) / 2f - bounds.Y);
            path.Transform(move);

            // Stroke first, fill on top: the pen straddles the glyph edge, so
            // the fill covers its inner half and OutlinePx remains outside.
            using var pen = new Pen(lightTheme ? Color.White : Color.Black, 2f * OutlinePx * TextScale)
            {
                LineJoin = LineJoin.Round,
            };
            graphics.DrawPath(pen, path);

            using var brush = new SolidBrush(color);
            graphics.FillPath(brush, path);
        }

        var bitmap = new Bitmap(sizePx, sizePx, PixelFormat.Format32bppArgb);
        try
        {
            using var graphics = Graphics.FromImage(bitmap);
            graphics.Clear(Color.Transparent);
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;

            // TileFlipXY keeps the sampler from blending transparent
            // out-of-bounds pixels into the border (visible edge ring).
            using var attrs = new ImageAttributes();
            attrs.SetWrapMode(WrapMode.TileFlipXY);
            if (state.IsStale)
            {
                attrs.SetColorMatrix(new ColorMatrix { Matrix33 = StaleOpacity });
            }

            graphics.DrawImage(supersampled, new Rectangle(0, 0, sizePx, sizePx), 0, 0, big, big, GraphicsUnit.Pixel, attrs);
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
