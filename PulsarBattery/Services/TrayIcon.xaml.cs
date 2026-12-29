using H.NotifyIcon.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using PulsarBattery.Tools;
using PulsarBattery.ViewModels;
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace PulsarBattery.Services;

internal sealed partial class TrayIcon : UserControl, IDisposable
{
    private readonly TrayIconRenderer _renderer = new();

    private MainViewModel? _viewModel;
    private DispatcherQueue? _dispatcherQueue;
    private DispatcherQueueTimer? _refreshTimer;
    private MessageWindow? _messageWindow;
    private TrayFlyoutWindow? _flyout;
    private TaskbarStrip? _strip;
    private bool _shellCreateRequested;
    private bool _disposed;

    public bool IsAvailable
    {
        get
        {
            try
            {
                return !_disposed && (_strip?.IsAvailable == true || TaskbarIcon.TrayIcon.IsCreated);
            }
            catch
            {
                return false;
            }
        }
    }

    public TrayIcon()
    {
        InitializeComponent();

        TaskbarIcon.LeftClickCommand = new RelayCommand(App.ShowMainWindow);
        TaskbarIcon.RightClickCommand = new RelayCommand(ShowFlyoutAtCursor);
    }

    public void ForceCreate(bool enablesEfficiencyMode = true)
    {
        if (_disposed)
        {
            return;
        }

        _shellCreateRequested = true;
        // The library's efficiency mode also lowers process priority, delaying HID reads and alarms.
        TaskbarIcon.ForceCreate(enablesEfficiencyMode: false);
        EfficiencyMode.Set(enablesEfficiencyMode);

        // Forced render as belt and braces, in case the library's stored-handle behaviour ever changes.
        UpdateTrayIcon(force: true);
        SyncStrip();
    }

    public void Initialize(DispatcherQueue dispatcherQueue, MainViewModel viewModel)
    {
        if (_disposed || _viewModel is not null)
        {
            return;
        }

        _dispatcherQueue = dispatcherQueue;
        _viewModel = viewModel;
        viewModel.PropertyChanged += ViewModel_PropertyChanged;
        UpdateTexts();
        UpdateTrayIcon(force: true);

        // Backstop for DPI/theme changes while asleep and for silent Shell_NotifyIcon failures (a commit
        // is never proof the shell shows the icon). Forced, because the dedupe cache cannot know about those.
        _refreshTimer = _dispatcherQueue.CreateTimer();
        _refreshTimer.Interval = TimeSpan.FromSeconds(60);
        _refreshTimer.Tick += RefreshTimer_Tick;
        _refreshTimer.Start();

        // TaskbarCreated MUST force a re-render: the library re-adds with a stored handle our bookkeeping
        // may already have destroyed, and the dedupe cache would otherwise leave the icon blank.
        try
        {
            _messageWindow = TaskbarIcon.TrayIcon.MessageWindow;
            _messageWindow.TaskbarCreated += MessageWindow_IconRefreshNeeded;
            _messageWindow.DpiChanged += MessageWindow_IconRefreshNeeded;
            _messageWindow.KeyboardEventReceived += MessageWindow_KeyboardEventReceived;
        }
        catch (Exception ex)
        {
            // Best effort: without these events the 60s timer still converges.
            _messageWindow = null;
            Log.Error(nameof(TrayIcon), $"MessageWindow events unavailable: {ex.Message}");
        }
    }

    /// <summary>Takes the icon off the taskbar at once, while the shutdown still saves its data.</summary>
    public void Hide()
    {
        if (_disposed)
        {
            return;
        }

        // Keeps the refresh timer from bringing the icon back.
        _shellCreateRequested = false;
        StopStrip();
        _flyout?.Hide();
        TaskbarIcon.TrayIcon.TryRemove();
    }

    private void MessageWindow_IconRefreshNeeded(object? sender, EventArgs e)
    {
        // Raised on the message-loop thread; only marshal, do no work here.
        _dispatcherQueue?.TryEnqueue(HealTrayIcon);
    }

    private void MessageWindow_KeyboardEventReceived(object? sender, MessageWindow.KeyboardEventReceivedEventArgs e)
    {
        switch (e.KeyboardEvent)
        {
            // Enter and Space. Select must stay unhandled: a mouse click raises it next to LeftClickCommand.
            case KeyboardEvent.KeySelect:
                App.ShowMainWindow();
                break;

            // H.NotifyIcon 2.5.0-beta.3 still only raises an event for WM_CONTEXTMENU; open the flyout here.
            case KeyboardEvent.ContextMenu:
                _dispatcherQueue?.TryEnqueue(() => ShowFlyout(e.Point.X, e.Point.Y, fromKeyboard: true));
                break;
        }
    }

    private void ShowFlyoutAtCursor()
    {
        if (GetCursorPos(out var point))
        {
            _dispatcherQueue?.TryEnqueue(() => ShowFlyout(point.X, point.Y, fromKeyboard: false));
        }
    }

    private void ShowFlyout(int x, int y, bool fromKeyboard)
    {
        if (_disposed || App.IsExitRequested || _viewModel is not { } viewModel)
        {
            return;
        }

        try
        {
            if (_flyout is { } flyout && flyout.IsLight != TrayIconRenderer.IsSystemLightTheme())
            {
                flyout.Shutdown();
                _flyout = null;
            }

            _flyout ??= new TrayFlyoutWindow(viewModel, RunFlyoutCommand);
            _flyout.ShowAt(x, y, fromKeyboard);
        }
        catch (Exception ex)
        {
            Log.Error(nameof(TrayIcon), ex);
        }
    }

    private static void RunFlyoutCommand(string command)
    {
        if (command == "exit")
        {
            App.ExitApplication();
            return;
        }

        App.ShowMainWindow();
    }

    private void RefreshTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        HealTrayIcon();
        // "Last seen 5 min ago" ages without any change in the view model.
        UpdateTexts();
    }

    /// <summary>
    /// Re-creates the shell icon if a NIM_ADD was lost. The library swallows those errors and nothing
    /// else ever retries Create.
    /// </summary>
    private void HealTrayIcon()
    {
        if (_disposed || !_shellCreateRequested)
        {
            return;
        }

        var stripAvailable = _strip?.IsAvailable == true;
        try
        {
            var trayIcon = TaskbarIcon.TrayIcon;
            if (stripAvailable && trayIcon.IsCreated)
            {
                trayIcon.TryRemove();
            }
            else if (!stripAvailable && !trayIcon.IsCreated)
            {
                trayIcon.Create();
            }
        }
        catch (Exception ex)
        {
            Log.Error(nameof(TrayIcon), $"tray icon re-create failed: {ex.Message}");
        }

        if (!stripAvailable)
        {
            UpdateTrayIcon(force: true);
        }
    }

    /// <summary>Starts or stops the strip per the setting; the tray icon stays until the strip is on screen.</summary>
    private void SyncStrip()
    {
        if (_disposed || !_shellCreateRequested || _viewModel is not { } viewModel || viewModel.UseTaskbarStrip == _strip is not null)
        {
            return;
        }

        if (viewModel.UseTaskbarStrip)
        {
            _strip = new TaskbarStrip(viewModel.TaskbarStripState);
            _strip.AvailabilityChanged += Strip_AvailabilityChanged;
            _strip.Clicked += Strip_Clicked;
            _strip.Start();
            return;
        }

        StopStrip();
        HealTrayIcon();
    }

    private void StopStrip()
    {
        if (_strip is { } strip)
        {
            _strip = null;
            strip.AvailabilityChanged -= Strip_AvailabilityChanged;
            strip.Clicked -= Strip_Clicked;
            strip.Dispose();
        }
    }

    private void Strip_AvailabilityChanged() => _dispatcherQueue?.TryEnqueue(HealTrayIcon);

    private void Strip_Clicked(int x, int y) => _dispatcherQueue?.TryEnqueue(() =>
    {
        // The strip never takes activation, so clicking it does not dismiss an open flyout by itself.
        if (_flyout is { IsOpen: true } flyout)
        {
            flyout.Hide();
            return;
        }

        ShowFlyout(x, y, fromKeyboard: false);
    });

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.UseTaskbarStrip))
        {
            _dispatcherQueue?.TryEnqueue(SyncStrip);
            return;
        }

        if (e.PropertyName is nameof(MainViewModel.TrayIconState)
            or nameof(MainViewModel.TrayTooltipText)
            or null or "")
        {
            if (_dispatcherQueue?.HasThreadAccess == true)
            {
                UpdateTrayPresentation();
            }
            else
            {
                _dispatcherQueue?.TryEnqueue(UpdateTrayPresentation);
            }
        }
    }

    private void UpdateTrayPresentation()
    {
        UpdateTexts();
        UpdateTrayIcon();
    }

    private void UpdateTexts()
    {
        if (_disposed || _viewModel is not { } viewModel)
        {
            return;
        }

        _strip?.Update(viewModel.TaskbarStripState);
        try
        {
            TaskbarIcon.ToolTipText = viewModel.TrayTooltipText;
        }
        catch (Exception ex)
        {
            // Explorer can be gone for a moment; the next changed text gets through again.
            Log.Error(nameof(TrayIcon), $"tooltip update failed: {ex.Message}");
        }
    }

    private void UpdateTrayIcon(bool force = false)
    {
        if (_disposed || _viewModel is not { } viewModel)
        {
            return;
        }

        try
        {
            var icon = _renderer.RenderIfChanged(viewModel.TrayIconState, force);
            if (icon is null)
            {
                return;
            }

            try
            {
                TaskbarIcon.Icon = icon;
                _renderer.CommitAssignment();
            }
            catch
            {
                _renderer.AbandonAssignment();
                throw;
            }
        }
        catch (Exception ex)
        {
            Log.Error(nameof(TrayIcon), ex);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
            _viewModel = null;
        }

        if (_messageWindow is not null)
        {
            _messageWindow.TaskbarCreated -= MessageWindow_IconRefreshNeeded;
            _messageWindow.DpiChanged -= MessageWindow_IconRefreshNeeded;
            _messageWindow.KeyboardEventReceived -= MessageWindow_KeyboardEventReceived;
            _messageWindow = null;
        }

        if (_refreshTimer is not null)
        {
            _refreshTimer.Stop();
            _refreshTimer.Tick -= RefreshTimer_Tick;
            _refreshTimer = null;
        }

        StopStrip();
        _flyout?.Shutdown();
        _flyout = null;
        try
        {
            TaskbarIcon.Dispose();
        }
        finally
        {
            _renderer.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    private sealed class RelayCommand(Action execute) : System.Windows.Input.ICommand
    {
        public bool CanExecute(object? parameter) => true;

        public void Execute(object? parameter) => execute();

        event EventHandler? System.Windows.Input.ICommand.CanExecuteChanged
        {
            add { }
            remove { }
        }
    }
}
