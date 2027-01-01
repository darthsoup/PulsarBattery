using PulsarBattery.Tools;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;

namespace PulsarBattery.Services;

/// <summary>
/// Battery readout hosted as a child window of the primary taskbar, beside the tray. Unsupported by
/// Windows, so the tray icon has to show the level unless <see cref="Place"/> says that it is shown.
/// </summary>
internal sealed class TaskbarStrip : IDisposable
{
    private const int GapDip = 4;
    private const int SpareDip = 32;
    // A full left-aligned row leaves about 90 pixels, and it grows by whole buttons.
    private const int LeftAlignedSpareDip = 8;
    private const int TipGapDip = 12;
    private const int TipWidthDip = 320;
    private const uint ReconcileMs = 1000;
    private static int _classCounter;

    private readonly Thread _thread;
    private readonly WndProc _wndProc;
    private readonly WinEventProc _winEventProc;
    private readonly string _className = $"PulsarBatteryStrip{Interlocked.Increment(ref _classCounter)}";
    private readonly object _startGate = new();

    private volatile TaskbarStripState _state;
    private volatile bool _open;
    private volatile TaskbarStripPlace _place;
    private volatile bool _stopping;
    private nint _host;

    // Everything below belongs to the strip thread.
    private nint _strip;
    private nint _tip;
    private nint _tipFont;
    private float _tipPoints;
    private nint _tipText;
    private nint _taskbar;
    private nint _tray;
    private nint _startButton;
    private nint _taskButtons;
    private nint _hook;
    private TaskbarRowWatcher? _watcher;
    private bool _hover;
    private bool _lacksRoom;
    private MouseButton _pressed;
    private long _pressedAt;
    private Size _size;
    private (TaskbarStripState State, int Height, bool IsAtTop, uint Dpi, bool Light, TaskbarStripPointer Pointer, TaskbarStripContrast? Contrast)? _painted;

    /// <summary>Raised on the strip thread.</summary>
    public event Action? PlaceChanged;

    /// <summary>
    /// Raised on the strip thread with the strip's top center in screen pixels and the
    /// <see cref="Environment.TickCount64"/> at which the button went down.
    /// </summary>
    public event Action<int, int, long>? Clicked;

    /// <summary>Raised on the strip thread, after a <see cref="Clicked"/> for the first of both clicks.</summary>
    public event Action? DoubleClicked;

    /// <summary>Raised on the strip thread by a right click.</summary>
    public event Action? MenuRequested;

    public TaskbarStripPlace Place => _place;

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
        RequestReconcile();
    }

    /// <summary>Keeps the strip marked while its flyout is open, as Windows does for the clock and Quick Settings.</summary>
    public void SetOpen(bool isOpen)
    {
        _open = isOpen;
        RequestReconcile();
    }

    private void RequestReconcile()
    {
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
                Style = CsDblClks,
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
            // Not a direct call: an exception in there would end the strip for the whole session.
            PostMessage(host, WmReconcile, 0, 0);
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

            Watch(null);
            Unhook();
            DestroyStrip();
            if (host != 0)
            {
                DestroyWindow(host);
            }

            UnregisterClass(_className, instance);
            SetPlace(TaskbarStripPlace.NoRoom);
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
                case WmPointerActivate:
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
                    _pressed = MouseButton.None;
                    Reconcile();
                    return 0;
                case WmLButtonDown:
                    _pressedAt = Environment.TickCount64;
                    Press(MouseButton.Left);
                    return 0;
                case WmLButtonUp:
                    if (Release(MouseButton.Left) && GetWindowRect(hwnd, out var rect))
                    {
                        Clicked?.Invoke((rect.Left + rect.Right) / 2, rect.Top, _pressedAt);
                    }

                    return 0;
                case WmLButtonDblClk:
                    DoubleClicked?.Invoke();
                    return 0;
                case WmRButtonDown:
                case WmRButtonDblClk:
                    Press(MouseButton.Right);
                    return 0;
                case WmRButtonUp:
                    if (Release(MouseButton.Right))
                    {
                        MenuRequested?.Invoke();
                    }

                    return 0;
                // Without an answer these two run through Explorer, and it opens the menu of the taskbar.
                case WmContextMenu:
                    return 0;
                case WmSetCursor:
                    SetCursor(LoadCursor(0, IdcArrow));
                    return 1;
                // DefWindowProc hands the wheel, the side buttons and the start of a touch to the taskbar and waits for its answer.
                case WmGestureNotify:
                case >= WmMouseMove and <= WmMouseHWheel:
                    return 0;
                case WmNotify when Marshal.PtrToStructure<NotifyHeader>(lParam).Code == TtnShow:
                    return PlaceTip() ? 1 : 0;
                case WmNotify when Marshal.PtrToStructure<NotifyHeader>(lParam).Code == TtnGetDispInfo:
                    Marshal.WriteIntPtr(lParam, Marshal.SizeOf<NotifyHeader>(), ReadTipText());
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

    private void Press(MouseButton button)
    {
        _pressed = button;
        SendMessage(_tip, TtmPop, 0, 0);
        Reconcile();
    }

    /// <summary>False if the button went down elsewhere, which is no click.</summary>
    private bool Release(MouseButton button)
    {
        if (_pressed != button)
        {
            return false;
        }

        _pressed = MouseButton.None;
        Reconcile();
        return true;
    }

    private void OnWinEvent(nint hook, uint eventId, nint hwnd, int objectId, int childId, uint thread, uint time)
    {
        // The pointer comes without a window, all the time.
        if (hwnd != 0
            && ((eventId == EventObjectLocationChange && objectId == 0 && (hwnd == _tray || hwnd == _startButton || hwnd == _taskButtons))
                || (eventId is IsOffscreenChanged or (>= EventObjectCreate and <= EventObjectHide) && hwnd == _watcher?.Surface)))
        {
            PostMessage(_host, WmReconcile, 0, 0);
            _watcher?.Wake();
        }
    }

    /// <summary>Brings window, pixels and position in line with the taskbar; safe to call at any time.</summary>
    private void Reconcile()
    {
        if (_stopping)
        {
            return;
        }

        var place = TaskbarStripPlace.NoRoom;
        try
        {
            place = TryPlace();
        }
        catch (Exception ex)
        {
            // Not left to the window procedure: the old number would stay on the taskbar and count as shown.
            Log.Error(nameof(TaskbarStrip), ex);
            HideStrip();
        }

        SetPlace(place);
    }

    private TaskbarStripPlace TryPlace()
    {
        if (_strip != 0 && !IsWindow(_strip))
        {
            _strip = 0;
        }

        var taskbar = FindWindow("Shell_TrayWnd", null);
        if (taskbar != _taskbar)
        {
            // Explorer restarted: the old child went down with its parent.
            DestroyStrip();
            Unhook();
            _taskbar = taskbar;
        }

        _tray = taskbar == 0 ? 0 : FindWindowEx(taskbar, 0, "TrayNotifyWnd", null);
        _startButton = taskbar == 0 ? 0 : FindWindowEx(taskbar, 0, "Start", null);
        _taskButtons = taskbar == 0 ? 0 : FindWindowEx(FindWindowEx(taskbar, 0, "ReBarWindow32", null), 0, "MSTaskSwWClass", null);
        GetWindowRect(taskbar, out var bar);
        GetWindowRect(_tray, out var tray);
        var isAtSide = bar.Right - bar.Left < bar.Bottom - bar.Top;
        if (isAtSide || tray.Right <= tray.Left)
        {
            Watch(null);
            HideStrip();
            // Nobody knows the room of a taskbar that is not there, as while Explorer restarts.
            return isAtSide ? TaskbarStripPlace.AtSide : TaskbarStripPlace.Unknown;
        }

        if (_hook == 0)
        {
            var thread = GetWindowThreadProcessId(_tray, out var process);
            _hook = SetWinEventHook(IsOffscreenChanged, EventObjectLocationChange, 0, _winEventProc, process, thread, 0);
        }

        (int Left, int Right)? startEdges = GetWindowRect(_startButton, out var start) ? (start.Left, start.Right) : null;
        var dpi = Math.Max(96, GetDpiForWindow(taskbar));
        Watch(IsCentered() ? null : new(taskbar, bar.Left, bar.Right, dpi));
        if ((_watcher is null ? TaskbarStripLayout.CenteredRow(bar.Right, startEdges) : _watcher.Row) is not { } row)
        {
            HideStrip();
            // Nobody knows more yet, so the reason from before stays.
            return _place == TaskbarStripPlace.Shown ? TaskbarStripPlace.Unknown : _place;
        }

        if (_strip == 0)
        {
            // Clears what the last window left behind.
            DestroyStrip();
            _painted = null;
            // Without NoParentNotify, creating and destroying the window waits for a busy Explorer, up to seconds.
            _strip = CreateWindowEx(WsExLayered | WsExNoActivate | WsExNoParentNotify, _className, null, WsChild | WsClipSiblings,
                0, 0, 1, 1, taskbar, 0, GetModuleHandle(null), 0);
            if (_strip == 0)
            {
                Log.Error(nameof(TaskbarStrip), $"strip window failed: {Marshal.GetLastPInvokeError()}");
                return TaskbarStripPlace.NoRoom;
            }
        }

        // The main monitor begins at 0, and a bar at the top that has slid out begins above that.
        var isAtTop = bar.Top <= 0;
        var band = TaskbarStripLayout.Band(bar.Bottom - bar.Top, start.Bottom - start.Top, isAtTop);
        var gap = (int)Math.Round(GapDip * dpi / 96.0);
        if (!Paint(band.Height, isAtTop, dpi))
        {
            HideStrip();
            return TaskbarStripPlace.NoRoom;
        }

        // Comes back only with room to spare; at the limit, a few pixels of the tray would switch it on and off.
        var spare = (int)Math.Round((_watcher is null ? SpareDip : LeftAlignedSpareDip) * dpi / 96.0);
        var slot = TaskbarStripLayout.FindLeft(tray.Left - bar.Left, _lacksRoom ? row.ForReturn(spare) : row, _size.Width, gap,
            OtherWidgets(taskbar, bar, out var isCovered));
        if (row != TaskbarRow.NoRoom)
        {
            // A row that cannot be read says nothing about the room.
            _lacksRoom = slot is null;
        }

        if (slot is not { } left)
        {
            HideStrip();
            return TaskbarStripPlace.NoRoom;
        }

        // The taskbar's XAML surface is a sibling that covers the whole bar, so stay above it.
        if (!GetWindowRect(_strip, out var current) || current.Left != bar.Left + left || current.Top != bar.Top + band.Top
            || !IsWindowVisible(_strip) || isCovered)
        {
            SetWindowPos(_strip, 0, left, band.Top, 0, 0, SwpNoSize | SwpNoActivate | SwpShowWindow);
        }

        // Also false while the taskbar itself is hidden, as some programs do. There is room then, so that is not the reason.
        return IsWindowVisible(_strip) ? TaskbarStripPlace.Shown : TaskbarStripPlace.Unknown;
    }

    /// <summary>Only a left-aligned row has to be asked for its end.</summary>
    private void Watch(TaskbarRowWatcher.Bar? bar)
    {
        if (_watcher?.Watched != bar)
        {
            _watcher?.Dispose();
            _watcher = bar is null ? null : new TaskbarRowWatcher(bar, RequestReconcile);
        }
    }

    /// <param name="isCovered">A window of Explorer lies above the strip. Those of other programs may, because the strip keeps clear of them.</param>
    private List<(int Left, int Right)> OtherWidgets(nint taskbar, Rect bar, out bool isCovered)
    {
        isCovered = false;
        var isBelow = false;
        GetWindowThreadProcessId(taskbar, out var explorer);
        var widgets = new List<(int, int)>();
        for (var child = FindWindowEx(taskbar, 0, null, null); child != 0; child = FindWindowEx(taskbar, child, null, null))
        {
            GetWindowThreadProcessId(child, out var process);
            isBelow |= child == _strip;
            isCovered |= !isBelow && process == explorer && IsWindowVisible(child);
            if (child != _strip && process != explorer && IsWindowVisible(child) && GetWindowRect(child, out var rect))
            {
                var kind = GetWindowRgnBox(child, out var box);
                if (TaskbarStripLayout.VisiblePart(rect.Left - bar.Left, rect.Right - bar.Left, kind, box.Left, box.Right) is { } widget)
                {
                    widgets.Add(widget);
                }
            }
        }

        return widgets;
    }

    private bool Paint(int height, bool isAtTop, uint dpi)
    {
        var state = _state;
        var pointer = (_open, _pressed != MouseButton.None, _hover) switch
        {
            (false, false, false) => TaskbarStripPointer.Rest,
            (false, false, true) => TaskbarStripPointer.Hover,
            (false, true, _) => TaskbarStripPointer.Pressed,
            (true, false, false) => TaskbarStripPointer.Open,
            (true, false, true) => TaskbarStripPointer.OpenHover,
            (true, true, _) => TaskbarStripPointer.OpenPressed,
        };
        var light = TrayIconRenderer.IsSystemLightTheme();
        var contrast = TaskbarStripRenderer.ReadContrast();
        var key = (state, height, isAtTop, dpi, light, pointer, contrast);
        if (_painted == key)
        {
            return true;
        }

        using var bitmap = TaskbarStripRenderer.Render(state, height, isAtTop, dpi / 96f, light, pointer, contrast);
        var screen = GetDC(0);
        var memory = CreateCompatibleDC(screen);
        nint handle = 0;
        nint previous = 0;
        try
        {
            handle = bitmap.GetHbitmap(Color.FromArgb(0));
            previous = SelectObject(memory, handle);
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
            if (handle != 0)
            {
                SelectObject(memory, previous);
                DeleteObject(handle);
            }

            DeleteDC(memory);
            ReleaseDC(0, screen);
        }

        UpdateTip(state.Title, dpi, light, contrast);
        SetWindowText(_strip, state.Title.Replace("\n", ". ", StringComparison.Ordinal));
        _size = bitmap.Size;
        _painted = key;
        return true;
    }

    private void UpdateTip(string title, uint dpi, bool light, TaskbarStripContrast? contrast)
    {
        var tool = new ToolInfo
        {
            Size = (uint)Marshal.SizeOf<ToolInfo>(),
            Flags = TtfIdIsHwnd | TtfSubclass,
            Window = _strip,
            Id = _strip,
            Text = TextCallback,
        };
        using var status = SystemFonts.StatusFont ?? SystemFonts.DefaultFont;
        if (_tip == 0 || _tipPoints != status.SizeInPoints || _painted is not { } old || (old.Dpi, old.Light, old.Contrast) != (dpi, light, contrast))
        {
            DestroyTip();
            _tipPoints = status.SizeInPoints;
            // No parent: with the strip as one, Windows would make the taskbar the owner.
            _tip = CreateWindowEx(WsExTopmost, "tooltips_class32", null, WsPopup | TtsAlwaysTip | TtsNoPrefix,
                0, 0, 0, 0, 0, 0, GetModuleHandle(null), 0);
            using var font = new Font(status.FontFamily, status.SizeInPoints * dpi / 72, GraphicsUnit.Pixel);
            _tipFont = font.ToHfont();
            SendMessage(_tip, TtmAddTool, 0, ref tool);
            SendMessage(_tip, TtmSetMaxTipWidth, 0, (nint)(TipWidthDip * dpi / 96));
            SetWindowTheme(_tip, light || contrast is not null ? "Explorer" : "DarkMode_Explorer", null);
        }
        else if (old.State.Title != title && IsWindowVisible(_tip))
        {
            // Only while it is open: after its time is up, this message would open it again without a move of the pointer.
            SendMessage(_tip, TtmUpdateTipText, 0, ref tool);
        }

        // The control starts with the font for the scale at sign-in and goes back to it with every change of the theme.
        if (SendMessage(_tip, WmGetFont, 0, 0) != _tipFont)
        {
            SendMessage(_tip, WmSetFont, _tipFont, 0);
        }

        SendMessage(_tip, TtmActivate, _open ? 0 : 1, 0);
    }

    /// <summary>Asked for by the control whenever it opens; the text lives until the next question.</summary>
    private nint ReadTipText()
    {
        var text = Marshal.StringToHGlobalUni(_state.Title.Replace("\n", "\r\n", StringComparison.Ordinal));
        Marshal.FreeHGlobal(_tipText);
        return _tipText = text;
    }

    /// <summary>Puts the tooltip where Windows shows those of the tray; by itself it would hang below the pointer.</summary>
    private bool PlaceTip()
    {
        if (!GetWindowRect(_tip, out var tip) || !GetWindowRect(_strip, out var strip))
        {
            return false;
        }

        var monitor = MonitorOf(strip);
        var gap = (int)Math.Round(TipGapDip * Math.Max(96, GetDpiForWindow(_taskbar)) / 96.0);
        var width = tip.Right - tip.Left;
        var left = Math.Max(monitor.Left, Math.Min(monitor.Right - width, (strip.Left + strip.Right - width) / 2));
        var top = strip.Top <= monitor.Top ? strip.Bottom + gap : strip.Top - gap - (tip.Bottom - tip.Top);
        return SetWindowPos(_tip, 0, left, top, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
    }

    private void HideStrip()
    {
        if (_strip != 0)
        {
            ShowWindow(_strip, 0);
            SendMessage(_tip, TtmPop, 0, 0);
        }

        ForgetPointer();
    }

    private void DestroyStrip()
    {
        DestroyTip();
        if (_strip != 0)
        {
            DestroyWindow(_strip);
            _strip = 0;
        }

        ForgetPointer();
    }

    private void DestroyTip()
    {
        if (_tip != 0)
        {
            DestroyWindow(_tip);
            _tip = 0;
        }

        DeleteObject(_tipFont);
        _tipFont = 0;
        Marshal.FreeHGlobal(_tipText);
        _tipText = 0;
    }

    /// <summary>A window that goes away under the pointer hears nothing more of it.</summary>
    private void ForgetPointer()
    {
        _hover = false;
        _pressed = MouseButton.None;
    }

    private void Unhook()
    {
        if (_hook != 0)
        {
            UnhookWinEvent(_hook);
            _hook = 0;
        }
    }

    private void SetPlace(TaskbarStripPlace value)
    {
        if (_place != value)
        {
            _place = value;
            PlaceChanged?.Invoke();
        }
    }

    private static bool IsCentered()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
            return key?.GetValue("TaskbarAl") is not int alignment || alignment == 1;
        }
        catch
        {
            return true;
        }
    }

    private static Rect MonitorOf(Rect window)
    {
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        GetMonitorInfo(MonitorFromRect(ref window, MonitorDefaultToNearest), ref info);
        return info.Monitor;
    }

    private enum MouseButton
    {
        None,
        Left,
        Right,
    }

    private const uint WmDestroy = 0x0002;
    private const uint WmSetCursor = 0x0020;
    private const uint WmMouseActivate = 0x0021;
    private const uint WmSetFont = 0x0030;
    private const uint WmGetFont = 0x0031;
    private const uint WmNotify = 0x004E;
    private const uint WmContextMenu = 0x007B;
    private const uint WmTimer = 0x0113;
    private const uint WmGestureNotify = 0x011A;
    private const uint WmMouseMove = 0x0200;
    private const uint WmLButtonDown = 0x0201;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmLButtonDblClk = 0x0203;
    private const uint WmRButtonDown = 0x0204;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmRButtonDblClk = 0x0206;
    private const uint WmMouseHWheel = 0x020E;
    private const uint WmPointerActivate = 0x024B;
    private const uint WmMouseLeave = 0x02A3;
    private const uint WmReconcile = 0x8001;
    private const uint WmStop = 0x8002;
    private const nint MaNoActivate = 3;
    private const nint HwndMessage = -3;
    private const nint IdcArrow = 32512;
    private const uint TmeLeave = 2;
    private const uint CsDblClks = 0x0008;
    private const uint WsPopup = 0x80000000;
    private const uint WsChild = 0x40000000;
    private const uint WsClipSiblings = 0x04000000;
    private const uint WsExNoParentNotify = 0x00000004;
    private const uint WsExTopmost = 0x00000008;
    private const uint WsExLayered = 0x00080000;
    private const uint WsExNoActivate = 0x08000000;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private const uint MonitorDefaultToNearest = 2;
    // UI Automation's own event. Windows keeps buttons for reuse, and such a one appears without any of the others.
    private const uint IsOffscreenChanged = 0x7546;
    private const uint EventObjectCreate = 0x8000;
    private const uint EventObjectHide = 0x8003;
    private const uint EventObjectLocationChange = 0x800B;
    private const uint TtsAlwaysTip = 0x01;
    private const uint TtsNoPrefix = 0x02;
    private const uint TtfIdIsHwnd = 0x0001;
    private const uint TtfSubclass = 0x0010;
    private const uint TtmActivate = 0x0401;
    private const uint TtmSetMaxTipWidth = 0x0418;
    private const uint TtmPop = 0x041C;
    private const uint TtmAddTool = 0x0432;
    private const uint TtmUpdateTipText = 0x0439;
    private const int TtnShow = -521;
    private const int TtnGetDispInfo = -530;
    private const nint TextCallback = -1;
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
    private struct MonitorInfo
    {
        public uint Size;
        public Rect Monitor;
        public Rect WorkArea;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyHeader
    {
        public nint From;
        public nint Id;
        public int Code;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ToolInfo
    {
        public uint Size;
        public uint Flags;
        public nint Window;
        public nint Id;
        public Rect Area;
        public nint Instance;
        public nint Text;
        public nint Data;
        public nint Reserved;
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

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessage(nint window, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessage(nint window, uint message, nint wParam, ref ToolInfo tool);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int exitCode);

    [DllImport("user32.dll")]
    private static extern nint SetTimer(nint window, nint id, uint milliseconds, nint callback);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint LoadCursor(nint instance, nint name);

    [DllImport("user32.dll")]
    private static extern nint SetCursor(nint cursor);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindow(string className, string? title);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowEx(nint parent, nint after, string? className, string? title);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint process);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out Rect rect);

    [DllImport("user32.dll")]
    private static extern int GetWindowRgnBox(nint window, out Rect box);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromRect(ref Rect rect, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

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

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(nint window, string application, string? ids);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint dc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint dc);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint dc, nint handle);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint handle);
}
