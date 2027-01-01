using PulsarBattery.Tools;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace PulsarBattery.Services;

/// <summary>
/// Asks UI Automation where the row of a left-aligned taskbar ends. Has its own thread without a window: Explorer
/// may take seconds to answer, and a question from the thread of a taskbar child can lock up both.
/// </summary>
internal sealed class TaskbarRowWatcher : IDisposable
{
    private const int AnswerLimitMs = 1000;
    // Keeps the questions few while many buttons come at once. A button that appears in this time is seen after it.
    private const int RestMs = 100;
    // Together with the rest: closing a button slides the others, which report wrong places for almost as long.
    private const int SettleMs = 600;
    private const int CheckMs = 30_000;

    private readonly Action _answered;
    private readonly ManualResetEventSlim _wake = new();
    private volatile bool _stopping;
    private volatile TaskbarRow? _row;
    private volatile nint _surface;
    private IUIAutomation2? _client;

    /// <param name="answered">Runs on the thread of the watcher after every answer, also after a missing one.</param>
    public TaskbarRowWatcher(Bar bar, Action answered)
    {
        Watched = bar;
        _answered = answered;
        new Thread(Run) { IsBackground = true, Name = nameof(TaskbarRowWatcher) }.Start();
    }

    /// <summary>What an answer is good for. When any of it changes, a new watcher has to ask.</summary>
    internal sealed record Bar(nint Taskbar, int Left, int Right, uint Dpi);

    public Bar Watched { get; }

    /// <summary>Null until the first answer.</summary>
    public TaskbarRow? Row => _row;

    /// <summary>The window that draws the buttons and raises an event for each that comes or goes.</summary>
    public nint Surface => _surface;

    /// <summary>The row may have changed: asks at once, and once more when nothing has called for a while.</summary>
    public void Wake() => _wake.Set();

    /// <summary>Does not wait for a question that is still open.</summary>
    public void Dispose()
    {
        _stopping = true;
        _wake.Set();
    }

    private void Run()
    {
        // The first answer waits for the rest too: what led to this watcher may have set the buttons in motion.
        var wait = RestMs + SettleMs;
        var failures = 0;
        while (true)
        {
            var isSettled = !_wake.Wait(wait);
            if (!isSettled)
            {
                _wake.Reset();
            }

            if (_stopping)
            {
                break;
            }

            TaskbarRow? row = null;
            var isBusy = false;
            try
            {
                row = Ask();
            }
            catch (Exception ex)
            {
                isBusy = ex.HResult == UiaTimeout;
                Log.Error(nameof(TaskbarRowWatcher), ex);
            }

            // An event during the question: the answer may be older than it.
            isSettled &= !_wake.IsSet;
            _row = TaskbarRow.After(_row, row, isSettled, isFirstTimeout: isBusy && failures == 0);
            if (row is not null)
            {
                wait = isSettled ? CheckMs : SettleMs;
                failures = 0;
            }
            else
            {
                wait = Math.Min(SettleMs << failures, CheckMs);
                failures = Math.Min(failures + 1, 6);
            }

            _answered();
            Thread.Sleep(RestMs);
        }

        if (_client is not null)
        {
            Marshal.ReleaseComObject(_client);
        }
    }

    /// <summary>Null when the taskbar has no row or it cannot be found.</summary>
    private TaskbarRow? Ask()
    {
        // Every question would otherwise leave 50 KB until the next garbage collection, hours away in an idle app.
        var used = new List<object>();
        T Use<T>(T item)
        {
            if (item is not null)
            {
                used.Add(item);
            }

            return item;
        }

        try
        {
            if (_client is null)
            {
                _client = (IUIAutomation2)new CUIAutomation8();
                _client.SetConnectionTimeout(AnswerLimitMs);
                _client.SetTransactionTimeout(AnswerLimitMs);
            }

            // One round trip for the whole row instead of two for every button.
            var request = Use(_client.CreateCacheRequest());
            request.AddProperty(BoundingRectangleProperty);
            request.AddProperty(AutomationIdProperty);
            request.SetTreeScope(ScopeElementAndChildren);
            request.SetAutomationElementMode(ModeNone);
            var isFrame = Use(_client.CreatePropertyCondition(AutomationIdProperty, "TaskbarFrame"));

            GetWindowRect(FindWindowEx(Watched.Taskbar, 0, "TrayNotifyWnd", null), out var tray);
            for (nint bridge = 0; (bridge = FindWindowEx(Watched.Taskbar, bridge, "Windows.UI.Composition.DesktopWindowContentBridge", null)) != 0;)
            {
                // Starting below the taskbar is three times faster and leaves out the windows of other programs, the strip included.
                _surface = FindWindowEx(bridge, 0, "Windows.UI.Input.InputSite.WindowClass", null);
                if (_surface == 0
                    || Use(Use(_client.ElementFromHandle(_surface)).FindFirstBuildCache(ScopeDescendants, isFrame, request)) is not { } frame
                    || Use(frame.GetCachedChildren()) is not { } children)
                {
                    continue;
                }

                var elements = new List<TaskbarElement>();
                for (var i = 0; i < children.GetLength(); i++)
                {
                    var child = Use(children.GetElement(i));
                    var place = child.GetCachedBoundingRectangle();
                    elements.Add(new(child.GetCachedAutomationId(), place.Left, place.Right));
                }

                return TaskbarStripLayout.ReadRow(Watched.Left, tray.Left, elements);
            }

            return null;
        }
        finally
        {
            used.ForEach(item => Marshal.ReleaseComObject(item));
        }
    }

    private const int UiaTimeout = unchecked((int)0x80131505);
    private const int BoundingRectangleProperty = 30001;
    private const int AutomationIdProperty = 30011;
    private const int ScopeElementAndChildren = 3;
    private const int ScopeDescendants = 4;
    private const int ModeNone = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowEx(nint parent, nint after, string? className, string? title);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out Rect rect);

    [ComImport, Guid("E22AD333-B25F-460C-83D0-0581107395C9")]
    private class CUIAutomation8;

    // The gaps make the runtime skip that many methods of the interface.
    [ComImport, Guid("34723AFF-0C9D-49D0-9896-7AB52DF8CD8A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomation2
    {
        void _VtblGap1_3();

        IUIAutomationElement ElementFromHandle(nint window);

        void _VtblGap2_13();

        IUIAutomationCacheRequest CreateCacheRequest();

        void _VtblGap3_2();

        IUIAutomationCondition CreatePropertyCondition(int property, [MarshalAs(UnmanagedType.Struct)] object value);

        void _VtblGap4_37();

        void SetConnectionTimeout(int milliseconds);

        void _VtblGap5_1();

        void SetTransactionTimeout(int milliseconds);
    }

    [ComImport, Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationElement
    {
        void _VtblGap1_4();

        IUIAutomationElement? FindFirstBuildCache(int scope, IUIAutomationCondition condition, IUIAutomationCacheRequest request);

        void _VtblGap2_11();

        IUIAutomationElementArray? GetCachedChildren();

        void _VtblGap3_41();

        string? GetCachedAutomationId();

        void _VtblGap4_13();

        Rect GetCachedBoundingRectangle();
    }

    [ComImport, Guid("14314595-B4BC-4055-95F2-58F2E42C9855"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationElementArray
    {
        int GetLength();

        IUIAutomationElement GetElement(int index);
    }

    [ComImport, Guid("B32A92B5-BC25-4078-9C08-D7EE95C48E03"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationCacheRequest
    {
        void AddProperty(int property);

        void _VtblGap1_3();

        void SetTreeScope(int scope);

        void _VtblGap2_3();

        void SetAutomationElementMode(int mode);
    }

    [ComImport, Guid("352FFBA8-0973-437C-A61F-F64CAFD81DF9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationCondition;
}
