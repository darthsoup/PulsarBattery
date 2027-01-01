using Microsoft.UI.Xaml;
using System.Runtime.InteropServices;
using WinRT.Interop;

namespace PulsarBattery.Tools;

/// <summary>The native side of a window without frame and background, of which only the XAML content shows.</summary>
internal sealed class TransparentHost
{
    private const uint WmClose = 0x0010;
    private const uint WmEraseBackground = 0x0014;
    private const uint WmSettingChange = 0x001A;
    private const uint WmDisplayChange = 0x007E;
    private const uint WmNcDestroy = 0x0082;
    private const uint WmNcCalcSize = 0x0083;
    private const int SpiSetWorkArea = 0x002F;
    private const int BlackBrush = 4;
    private const uint DwmBlurEnableAndRegion = 3;
    private const uint DwmTransitionsForceDisabled = 3;
    private const uint DwmCloak = 13;
    private const uint DwmCornerPreference = 33;
    private const uint DwmBorderColor = 34;
    private const uint DoNotRound = 1;
    private const uint NoBorder = 0xFFFFFFFE;
    private const uint SwpNoSizeMoveOrderActivateFrameChanged = 0x0037;

    // Static, because Windows calls it until the window is destroyed, which can be after this object is gone.
    private static readonly SubclassProc Procedure = HandleMessage;

    private readonly nint _window;

    internal TransparentHost(Window window)
    {
        _window = WindowNative.GetWindowHandle(window);
        SetWindowSubclass(_window, Procedure, 0, 0);
        Apply();
        SetWindowPos(_window, 0, 0, 0, 0, 0, SwpNoSizeMoveOrderActivateFrameChanged);
    }

    /// <summary>
    /// Turns off what Windows adds to a window. Repeated at every opening, because a change of DPI can reset it and a
    /// restarted DWM has forgotten it.
    /// </summary>
    internal void Apply()
    {
        // Blurs a region without a pixel: all it leaves is the alpha of every pixel.
        var none = CreateRectRgn(-2, -2, -1, -1);
        var blur = new BlurBehind { Flags = DwmBlurEnableAndRegion, Enable = 1, Region = none };
        _ = DwmEnableBlurBehindWindow(_window, ref blur);
        DeleteObject(none);

        Set(DwmCornerPreference, DoNotRound);
        Set(DwmBorderColor, NoBorder);
        Set(DwmTransitionsForceDisabled, 1);
    }

    /// <summary>A cloaked window is shown and drawn, but not visible.</summary>
    internal void Cloak(bool isCloaked) => Set(DwmCloak, isCloaked ? 1u : 0u);

    private void Set(uint attribute, uint value) => _ = DwmSetWindowAttribute(_window, attribute, ref value, sizeof(uint));

    private static nint HandleMessage(nint window, uint message, nint wParam, nint lParam, nuint id, nuint data)
    {
        switch (message)
        {
            // The client area takes the whole window.
            case WmNcCalcSize when wParam != 0:
                return 0;

            // Black without alpha is nothing; the default is a white surface that would show through.
            case WmEraseBackground:
                GetClientRect(window, out var client);
                _ = FillRect(wParam, ref client, GetStockObject(BlackBrush));
                return 1;

            // Its place no longer fits. The flyout answers a close by hiding, and the next opening measures again.
            case WmDisplayChange:
            case WmSettingChange when wParam == SpiSetWorkArea:
                PostMessage(window, WmClose, 0, 0);
                break;

            case WmNcDestroy:
                RemoveWindowSubclass(window, Procedure, id);
                break;
        }

        return DefSubclassProc(window, message, wParam, lParam);
    }

    private delegate nint SubclassProc(nint window, uint message, nint wParam, nint lParam, nuint id, nuint data);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlurBehind
    {
        public uint Flags;
        public int Enable;
        public nint Region;
        public int TransitionOnMaximized;
    }

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(nint window, SubclassProc procedure, nuint id, nuint data);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(nint window, SubclassProc procedure, nuint id);

    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint window, uint message, nint wParam, nint lParam);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, uint attribute, ref uint value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmEnableBlurBehindWindow(nint window, ref BlurBehind blur);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(nint window, out Rect rect);

    [DllImport("user32.dll")]
    private static extern int FillRect(nint context, ref Rect rect, nint brush);

    [DllImport("gdi32.dll")]
    private static extern nint GetStockObject(int index);

    [DllImport("gdi32.dll")]
    private static extern nint CreateRectRgn(int left, int top, int right, int bottom);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint handle);
}
