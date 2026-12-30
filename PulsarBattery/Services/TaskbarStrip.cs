using PulsarBattery.Tools;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;

namespace PulsarBattery.Services;

/// <summary>
/// Battery readout hosted as a child window of the primary taskbar, beside the tray. Unsupported by
/// Windows, so callers must keep the tray icon whenever <see cref="IsAvailable"/> is false.
/// </summary>
internal sealed class TaskbarStrip : IDisposable
{
    private const int GapDip = 4;
    private const uint ReconcileMs = 1000;
    private static int _classCounter;

    private readonly Thread _thread;
    private readonly WndProc _wndProc;
    private readonly WinEventProc _winEventProc;
    private readonly string _className = $"PulsarBatteryStrip{Interlocked.Increment(ref _classCounter)}";
    private readonly object _startGate = new();

    private volatile TaskbarStripState _state;
    private volatile bool _available;
    private volatile bool _stopping;
    private nint _host;

    // Everything below belongs to the strip thread.
    private nint _strip;
    private nint _taskbar;
    private nint _tray;
    private nint _hook;
    private bool _hover;
    private Size _size;
    private (TaskbarStripState State, int Height, uint Dpi, bool Light, bool Hover)? _painted;

    /// <summary>Raised on the strip thread.</summary>
    public event Action? AvailabilityChanged;

    /// <summary>Raised on the strip thread with the strip's top center in screen pixels.</summary>
    public event Action<int, int>? Clicked;

    public bool IsAvailable => _available;

    public TaskbarStrip(TaskbarStripState state)
    {
        _state = state;
        _wndProc = WindowProc;
        _winEventProc = OnWinEvent;
        // A child of Explorer's window shares its input queue, so a busy UI thread must never own it.
        _thread = new Thread(Run) { IsBackground = true, Name = nameof(TaskbarStrip) };
        _thread.SetApartmentState(ApartmentState.STA);
    }

    public void Start() => _thread.Start();

    public void Update(TaskbarStripState state)
    {
        _state = state;
        lock (_startGate)
        {
            if (_host != 0)
            {
                PostMessage(_host, WmReconcile, 0, 0);
            }
        }
    }

    public void Dispose()
    {
        lock (_startGate)
        {
            _stopping = true;
            if (_host != 0)
            {
                PostMessage(_host, WmStop, 0, 0);
            }
        }

        if (_thread.IsAlive && _thread != Thread.CurrentThread)
        {
            _thread.Join(TimeSpan.FromSeconds(1));
        }
    }

    private void Run()
    {
        var instance = GetModuleHandle(null);
        try
        {
            var windowClass = new WndClassEx
            {
                Size = (uint)Marshal.SizeOf<WndClassEx>(),
                WndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                Instance = instance,
                Cursor = LoadCursor(0, IdcArrow),
                ClassName = _className,
            };
            if (RegisterClassEx(ref windowClass) == 0)
            {
                Log.Error(nameof(TaskbarStrip), $"RegisterClassEx failed: {Marshal.GetLastPInvokeError()}");
                return;
            }

            var host = CreateWindowEx(0, _className, null, 0, 0, 0, 0, 0, HwndMessage, 0, instance, 0);
            if (host == 0)
            {
                Log.Error(nameof(TaskbarStrip), $"host window failed: {Marshal.GetLastPInvokeError()}");
                return;
            }

            lock (_startGate)
            {
                if (_stopping)
                {
                    DestroyWindow(host);
                    return;
                }

                _host = host;
            }

            SetTimer(host, 1, ReconcileMs, 0);
            Reconcile();
            while (GetMessage(out var message, 0, 0, 0) > 0)
            {
                TranslateMessage(ref message);
                DispatchMessage(ref message);
            }
        }
        catch (Exception ex)
        {
            Log.Error(nameof(TaskbarStrip), ex);
        }
        finally
        {
            nint host;
            lock (_startGate)
            {
                host = _host;
                _host = 0;
            }

            Unhook();
            DestroyStrip();
            if (host != 0)
            {
                DestroyWindow(host);
            }

            UnregisterClass(_className, instance);
            SetAvailable(false);
        }
    }

    private nint WindowProc(nint hwnd, uint message, nint wParam, nint lParam)
    {
        // An exception must not cross the native boundary.
        try
        {
            switch (message)
            {
                case WmTimer:
                case WmReconcile:
                    Reconcile();
                    return 0;
                case WmStop:
                    PostQuitMessage(0);
                    return 0;
                case WmMouseActivate:
                    return MaNoActivate;
                case WmMouseMove when !_hover:
                    var track = new TrackMouseEventArgs { Size = (uint)Marshal.SizeOf<TrackMouseEventArgs>(), Flags = TmeLeave, Window = hwnd };
                    TrackMouseEvent(ref track);
                    _hover = true;
                    Reconcile();
                    return 0;
                case WmMouseLeave:
                    _hover = false;
                    Reconcile();
                    return 0;
                case WmLButtonUp:
                case WmRButtonUp:
                    if (GetWindowRect(hwnd, out var rect))
                    {
                        Clicked?.Invoke((rect.Left + rect.Right) / 2, rect.Top);
                    }

                    return 0;
                case WmDestroy when hwnd == _strip:
                    _strip = 0;
                    return 0;
            }
        }
        catch (Exception ex)
        {
            Log.Error(nameof(TaskbarStrip), ex);
            return 0;
        }

        return DefWindowProc(hwnd, message, wParam, lParam);
    }

    private void OnWinEvent(nint hook, uint eventId, nint hwnd, int objectId, int childId, uint thread, uint time)
    {
        if (hwnd == _tray && hwnd != 0 && objectId == 0)
        {
            PostMessage(_host, WmReconcile, 0, 0);
        }
    }

    /// <summary>Brings window, pixels and position in line with the taskbar; safe to call at any time.</summary>
    private void Reconcile()
    {
        if (!_stopping)
        {
            SetAvailable(TryPlace());
        }
    }

    private bool TryPlace()
    {
        var taskbar = FindWindow("Shell_TrayWnd", null);
        if (taskbar != _taskbar)
        {
            // Explorer restarted: the old child went down with its parent.
            DestroyStrip();
            Unhook();
            _taskbar = taskbar;
        }

        _tray = taskbar == 0 ? 0 : FindWindowEx(taskbar, 0, "TrayNotifyWnd", null);
        if (_tray == 0 || !GetWindowRect(taskbar, out var bar) || !GetWindowRect(_tray, out var tray)
            || bar.Right - bar.Left <= bar.Bottom - bar.Top || tray.Right <= tray.Left)
        {
            HideStrip();
            return false;
        }

        if (_hook == 0)
        {
            var thread = GetWindowThreadProcessId(_tray, out var process);
            _hook = SetWinEventHook(EventObjectLocationChange, EventObjectLocationChange, 0, _winEventProc, process, thread, 0);
        }

        var dpi = Math.Max(96, GetDpiForWindow(taskbar));
        if (_strip == 0)
        {
            _painted = null;
            _hover = false;
            _strip = CreateWindowEx(WsExLayered | WsExNoActivate, _className, null, WsChild | WsClipSiblings,
                0, 0, 1, 1, taskbar, 0, GetModuleHandle(null), 0);
            if (_strip == 0)
            {
                Log.Error(nameof(TaskbarStrip), $"strip window failed: {Marshal.GetLastPInvokeError()}");
                return false;
            }
        }

        if (!Paint(bar.Bottom - bar.Top, dpi))
        {
            HideStrip();
            return false;
        }

        var gap = (int)Math.Round(GapDip * dpi / 96.0);
        if (TasksRight(taskbar, bar) is not { } tasksRight
            || TaskbarStripLayout.FindLeft(tray.Left - bar.Left, tasksRight, _size.Width, gap, OtherWidgets(taskbar, bar)) is not { } left)
        {
            HideStrip();
            return false;
        }

        // The taskbar's XAML surface is a sibling that covers the whole bar, so stay above it.
        if (!GetWindowRect(_strip, out var current) || current.Left != bar.Left + left || current.Top != bar.Top
            || !IsWindowVisible(_strip) || GetWindow(_strip, GwHwndPrev) != 0)
        {
            SetWindowPos(_strip, 0, left, 0, 0, 0, SwpNoSize | SwpNoActivate | SwpShowWindow);
        }

        return IsWindow(_strip);
    }

    /// <summary>Right edge of the task buttons in taskbar pixels, or null when the free area is unknown.</summary>
    private static int? TasksRight(nint taskbar, Rect bar)
    {
        var centered = ReadExplorerFlag("TaskbarAl", 1) == 1;
        // On a left-aligned bar the Widgets button sits beside the tray and exposes no window to measure.
        if (!centered && ReadExplorerFlag("TaskbarDa", 1) == 1)
        {
            return null;
        }

        var right = 0;
        var tasks = FindWindowEx(taskbar, 0, "ReBarWindow32", null);
        if (tasks != 0 && GetWindowRect(tasks, out var tasksRect))
        {
            right = tasksRect.Right - bar.Left;
        }

        // The legacy task window under-reports on Windows 11; a centered bar is symmetric around Start.
        var start = FindWindowEx(taskbar, 0, "Start", null);
        if (centered && start != 0 && GetWindowRect(start, out var startRect) && startRect.Right > startRect.Left)
        {
            right = Math.Max(right, bar.Right - startRect.Left);
        }

        return right;
    }

    private List<(int Left, int Right)> OtherWidgets(nint taskbar, Rect bar)
    {
        GetWindowThreadProcessId(taskbar, out var explorer);
        var widgets = new List<(int, int)>();
        for (var child = FindWindowEx(taskbar, 0, null, null); child != 0; child = FindWindowEx(taskbar, child, null, null))
        {
            GetWindowThreadProcessId(child, out var process);
            if (child != _strip && process != explorer && IsWindowVisible(child) && GetWindowRect(child, out var rect))
            {
                widgets.Add((rect.Left - bar.Left, rect.Right - bar.Left));
            }
        }

        return widgets;
    }

    private bool Paint(int height, uint dpi)
    {
        var state = _state;
        var key = (state, height, dpi, TrayIconRenderer.IsSystemLightTheme(), _hover);
        if (_painted == key)
        {
            return true;
        }

        using var bitmap = TaskbarStripRenderer.Render(state, height, dpi / 96f, key.Item4, _hover);
        var screen = GetDC(0);
        var memory = CreateCompatibleDC(screen);
        var handle = bitmap.GetHbitmap(Color.FromArgb(0));
        var previous = SelectObject(memory, handle);
        try
        {
            var size = new NativeSize { Width = bitmap.Width, Height = bitmap.Height };
            var source = default(NativePoint);
            var blend = new BlendFunction { SourceConstantAlpha = 255, AlphaFormat = AcSrcAlpha };
            if (!UpdateLayeredWindow(_strip, screen, 0, ref size, memory, ref source, 0, ref blend, UlwAlpha))
            {
                Log.Error(nameof(TaskbarStrip), $"UpdateLayeredWindow failed: {Marshal.GetLastPInvokeError()}");
                return false;
            }
        }
        finally
        {
            SelectObject(memory, previous);
            DeleteObject(handle);
            DeleteDC(memory);
            ReleaseDC(0, screen);
        }

        _size = bitmap.Size;
        _painted = key;
        SetWindowText(_strip, state.Title);
        return true;
    }

    private void HideStrip()
    {
        if (_strip != 0)
        {
            ShowWindow(_strip, 0);
        }
    }

    private void DestroyStrip()
    {
        if (_strip != 0)
        {
            DestroyWindow(_strip);
            _strip = 0;
        }
    }

    private void Unhook()
    {
        if (_hook != 0)
        {
            UnhookWinEvent(_hook);
            _hook = 0;
        }
    }

    private void SetAvailable(bool value)
    {
        if (_available != value)
        {
            _available = value;
            AvailabilityChanged?.Invoke();
        }
    }

    private static int ReadExplorerFlag(string name, int fallback)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
            return key?.GetValue(name) is int value ? value : fallback;
        }
        catch
        {
            return fallback;
        }
    }

    private const uint WmDestroy = 0x0002;
    private const uint WmMouseActivate = 0x0021;
    private const uint WmTimer = 0x0113;
    private const uint WmMouseMove = 0x0200;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmMouseLeave = 0x02A3;
    private const uint WmReconcile = 0x8001;
    private const uint WmStop = 0x8002;
    private const nint MaNoActivate = 3;
    private const nint HwndMessage = -3;
    private const nint IdcArrow = 32512;
    private const uint TmeLeave = 2;
    private const uint WsChild = 0x40000000;
    private const uint WsClipSiblings = 0x04000000;
    private const uint WsExLayered = 0x00080000;
    private const uint WsExNoActivate = 0x08000000;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private const uint GwHwndPrev = 3;
    private const uint EventObjectLocationChange = 0x800B;
    private const uint UlwAlpha = 2;
    private const byte AcSrcAlpha = 1;

    private delegate nint WndProc(nint hwnd, uint message, nint wParam, nint lParam);

    private delegate void WinEventProc(nint hook, uint eventId, nint hwnd, int objectId, int childId, uint thread, uint time);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx
    {
        public uint Size;
        public uint Style;
        public nint WndProc;
        public int ClassExtra;
        public int WindowExtra;
        public nint Instance;
        public nint Icon;
        public nint Cursor;
        public nint Background;
        public string? MenuName;
        public string ClassName;
        public nint SmallIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize
    {
        public int Width;
        public int Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public nint Window;
        public uint Message;
        public nint WParam;
        public nint LParam;
        public uint Time;
        public NativePoint Point;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrackMouseEventArgs
    {
        public uint Size;
        public uint Flags;
        public nint Window;
        public uint HoverTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlendFunction
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? name);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WndClassEx windowClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClass(string className, nint instance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint exStyle, string className, string? title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint DefWindowProc(nint window, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetMessage(out NativeMessage message, nint window, uint minimum, uint maximum);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref NativeMessage message);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint DispatchMessage(ref NativeMessage message);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int exitCode);

    [DllImport("user32.dll")]
    private static extern nint SetTimer(nint window, nint id, uint milliseconds, nint callback);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint LoadCursor(nint instance, nint name);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindow(string className, string? title);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowEx(nint parent, nint after, string? className, string? title);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint process);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out Rect rect);

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint window, uint command);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint window);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint window, int command);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetWindowText(nint window, string text);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);

    [DllImport("user32.dll")]
    private static extern bool TrackMouseEvent(ref TrackMouseEventArgs args);

    [DllImport("user32.dll")]
    private static extern nint SetWinEventHook(uint minimum, uint maximum, nint module, WinEventProc callback, uint process, uint thread, uint flags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(nint hook);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateLayeredWindow(nint window, nint screen, nint position, ref NativeSize size,
        nint source, ref NativePoint sourcePosition, uint colorKey, ref BlendFunction blend, uint flags);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint window);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint window, nint dc);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint dc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint dc);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint dc, nint handle);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint handle);
}
