using H.NotifyIcon;
using H.NotifyIcon.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Win32;
using PulsarBattery.Tools;
using PulsarBattery.ViewModels;
using System;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Graphics;
using Windows.UI.ViewManagement;
using Point = System.Drawing.Point;

namespace PulsarBattery.Services;

internal sealed partial class TrayIcon : UserControl, IDisposable
{
    private readonly TrayIconRenderer _renderer = new();

    private MainViewModel? _viewModel;
    private DispatcherQueue? _dispatcherQueue;
    private DispatcherQueueTimer? _refreshTimer;
    private MessageWindow? _messageWindow;
    private TrayFlyoutWindow? _flyout;
    // The one for the other theme of the taskbar: a window that is replaced instead would stay in memory for good.
    private TrayFlyoutWindow? _otherFlyout;
    private TaskbarStrip? _strip;
    private AppWindow? _menuWindow;
    private bool _isMenuFromKeyboard;
    private bool _shellCreateRequested;
    private bool _disposed;

    public bool IsAvailable
    {
        get
        {
            try
            {
                return !_disposed && TaskbarIcon.TrayIcon.IsCreated;
            }
            catch
            {
                return false;
            }
        }
    }

    private MenuFlyoutItem[] MenuItems => [OpenMenuItem, RefreshMenuItem, SettingsMenuItem, ExitMenuItem];

    public TrayIcon()
    {
        InitializeComponent();

        OpenMenuItem.Text = Loc.T("Open Pulsar Battery");
        RefreshMenuItem.Text = Loc.T("Refresh battery status");
        SettingsMenuItem.Text = Loc.T("Settings");
        ExitMenuItem.Text = Loc.T("Exit");

        OpenMenuItem.Command = new RelayCommand(App.ShowMainWindow);
        // Never disabled while busy, so that the keyboard focus does not jump to the next item.
        RefreshMenuItem.Command = new RelayCommand(() =>
        {
            if (_viewModel is { CanRefresh: true } viewModel)
            {
                viewModel.RefreshNow();
            }

            if (_isMenuFromKeyboard)
            {
                SetFocusToTray();
            }
        });
        SettingsMenuItem.Command = new RelayCommand(() => App.ShowMainWindow(openSettings: true));
        ExitMenuItem.Command = new RelayCommand(App.ExitApplication);
        foreach (var item in MenuItems)
        {
            item.AddHandler(KeyDownEvent, new KeyEventHandler(MenuItem_KeyDown), handledEventsToo: true);
        }

        TaskbarIcon.DoubleClickCommand = new RelayCommand(App.ShowMainWindow);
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
        PrepareMenu();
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
        _messageWindow = TaskbarIcon.TrayIcon.MessageWindow;
        _messageWindow.TaskbarCreated += MessageWindow_IconRefreshNeeded;
        _messageWindow.DpiChanged += MessageWindow_IconRefreshNeeded;
        _messageWindow.MouseEventReceived += MessageWindow_MouseEventReceived;
        _messageWindow.KeyboardEventReceived += MessageWindow_KeyboardEventReceived;

        // Subscribe on a worker: SystemEvents answers through Send of the subscribing thread, which WinUI refuses.
        _ = Task.Run(() => SystemEvents.UserPreferenceChanged += SystemEvents_UserPreferenceChanged);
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
        TaskbarIcon.CloseContextMenu();
        StopStrip();
        _flyout?.Hide(animate: false);
        TaskbarIcon.TrayIcon.TryRemove();
    }

    private void MessageWindow_IconRefreshNeeded(object? sender, EventArgs e)
    {
        // Raised on the message-loop thread; only marshal, do no work here.
        _dispatcherQueue?.TryEnqueue(HealTrayIcon);
    }

    // Raised by SystemEvents, for example when Windows switches between light and dark.
    private void SystemEvents_UserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e) =>
        _dispatcherQueue?.TryEnqueue(UpdateTrayPresentation);

    // Raised on the message-loop thread. Windows 11 sends button down and up together after the release, and the same
    // pair for a tap, Enter and Space. Only the point of the message is always on the icon.
    private void MessageWindow_MouseEventReceived(object? sender, MessageWindow.MouseEventReceivedEventArgs e)
    {
        if (e.MouseEvent == MouseEvent.IconLeftMouseUp)
        {
            var (fromKeyboard, clickedAt) = (IsPointerAway(e.Point), Environment.TickCount64);
            _dispatcherQueue?.TryEnqueue(() => ToggleFlyout(e.Point.X, e.Point.Y, fromKeyboard, clickedAt));
        }
    }

    private void MessageWindow_KeyboardEventReceived(object? sender, MessageWindow.KeyboardEventReceivedEventArgs e)
    {
        switch (e.KeyboardEvent)
        {
            // Enter and Space as documented, but not in Windows 11. Select must stay unhandled: every click raises it too.
            case KeyboardEvent.KeySelect:
                _dispatcherQueue?.TryEnqueue(() => ToggleFlyout(e.Point.X, e.Point.Y, fromKeyboard: true, clickedAt: null));
                break;

            // The menu key, Shift+F10 and every right click.
            case KeyboardEvent.ContextMenu:
                var fromKeyboard = IsPointerAway(e.Point);
                _dispatcherQueue?.TryEnqueue(() => ShowMenu(e.Point, fromKeyboard));
                break;
        }
    }

    private static bool IsPointerAway(Point icon) =>
        GetCursorPos(out var pointer) && Math.Max(Math.Abs(pointer.X - icon.X), Math.Abs(pointer.Y - icon.Y)) > 48;

    private void ToggleFlyout(int x, int y, bool fromKeyboard, long? clickedAt)
    {
        if (_disposed || App.IsExitRequested || _viewModel is not { } viewModel)
        {
            return;
        }

        switch (FlyoutClick.Decide(_flyout?.IsOpen == true, _flyout?.OpenedAt ?? 0, _flyout?.DeactivatedAt ?? 0, clickedAt))
        {
            case FlyoutAction.None:
                return;
            case FlyoutAction.Close:
                _flyout?.Hide();
                return;
        }

        try
        {
            if (_flyout is { } flyout && flyout.IsLight != TrayIconRenderer.IsSystemLightTheme())
            {
                (_flyout, _otherFlyout) = (_otherFlyout, _flyout);
            }

            if (_flyout is null)
            {
                _flyout = new TrayFlyoutWindow(viewModel, RunFlyoutCommand);
                _flyout.OpenChanged += () => _strip?.SetOpen(_flyout is { IsOpen: true });
            }

            _flyout.ShowAt(x, y, fromKeyboard);
            NotificationHelper.StopLowBatterySound();
        }
        catch (Exception ex)
        {
            Log.Error(nameof(TrayIcon), ex);
            DropFlyouts();
            App.ShowMainWindow();
        }
    }

    private void DropFlyouts()
    {
        foreach (var flyout in new[] { _flyout, _otherFlyout })
        {
            try
            {
                flyout?.Shutdown();
            }
            catch (Exception ex)
            {
                Log.Error(nameof(TrayIcon), $"flyout shutdown failed: {ex.Message}");
            }
        }

        _flyout = _otherFlyout = null;
    }

    private void RunFlyoutCommand(string command)
    {
        if (command == "escape")
        {
            SetFocusToTray();
            return;
        }

        App.ShowMainWindow(openSettings: command == "settings");
    }

    /// <summary>
    /// The library builds a window for the menu, which throws without a taskbar and then stays for good, so it is only
    /// asked once the icon is there. Until then the plain menu of Windows stands in.
    /// </summary>
    private void PrepareMenu()
    {
        if (TaskbarIcon.ContextMenuMode == ContextMenuMode.SecondWindow)
        {
            return;
        }

        try
        {
            TaskbarIcon.ContextMenuMode = ContextMenuMode.SecondWindow;
        }
        catch (Exception ex)
        {
            Log.Error(nameof(TrayIcon), $"menu window failed: {ex.Message}");
            // The library keeps the new value in spite of the exception.
            TaskbarIcon.ContextMenuMode = ContextMenuMode.PopupMenu;
        }
    }

    private void ShowMenu(Point point, bool fromKeyboard)
    {
        if (_disposed || App.IsExitRequested)
        {
            return;
        }

        try
        {
            _flyout?.Hide();
            NotificationHelper.StopLowBatterySound();
            _isMenuFromKeyboard = fromKeyboard;
            // The library makes every row 32 high, which cuts the larger text of Windows, and measures the first opening too narrow.
            var largerText = new UISettings().TextScaleFactor - 1;
            foreach (var item in MenuItems)
            {
                item.MinHeight = 32 + (16 * largerText);
                item.MinWidth = 216 + (112 * largerText);
            }

            // Left to itself, the menu follows the theme of the app instead of the taskbar.
            TaskbarIcon.ContextMenuThemeMode = TrayIconRenderer.IsSystemLightTheme() ? PopupMenuThemeMode.Light : PopupMenuThemeMode.Dark;
            TaskbarIcon.ShowContextMenu(PlaceMenu(point, largerText));
        }
        catch (Exception ex)
        {
            Log.Error(nameof(TrayIcon), ex);
        }
    }

    private static Point PlaceMenu(Point point, double largerText)
    {
        var display = DisplayArea.GetFromPoint(new PointInt32(point.X, point.Y), DisplayAreaFallback.Nearest);
        var scale = WindowPlacementKeeper.GetDpi(display) / 96.0;
        var below = FlyoutBounds.BelowMenu(point.X, display.OuterBounds, scale, largerText);
        var nearest = DisplayArea.GetFromRect(below, DisplayAreaFallback.Nearest).OuterBounds;
        return point with { Y = FlyoutBounds.MenuY(point.Y, TrayFlyoutWindow.ReadArea(display).Area, below, nearest, scale) };
    }

    private void OpenMenuItem_Loaded(object sender, RoutedEventArgs e)
    {
        if (_menuWindow is null)
        {
            _menuWindow = AppWindow.GetFromWindowId(OpenMenuItem.XamlRoot.ContentIslandEnvironment.AppWindowId);
            // For screen readers, which would say "WinUI Desktop".
            _menuWindow.Title = "Pulsar Battery";
            // Alt+F4 would end the only window that the library ever makes, and with it the menu and Exit.
            _menuWindow.Closing += (_, args) =>
            {
                args.Cancel = true;
                TaskbarIcon.CloseContextMenu();
            };
        }

        // The library opens the menu without any focus, and then neither the arrow keys nor Escape work.
        OpenMenuItem.Focus(_isMenuFromKeyboard ? FocusState.Keyboard : FocusState.Pointer);
    }

    // After a right click the first item has the focus without showing it. The first Down goes to it, not past it.
    private void OpenMenuItem_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Down && OpenMenuItem.FocusState == FocusState.Pointer)
        {
            e.Handled = OpenMenuItem.Focus(FocusState.Keyboard);
        }
    }

    private void MenuItem_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_isMenuFromKeyboard && e.Key == Windows.System.VirtualKey.Escape)
        {
            SetFocusToTray();
        }

        // WinUI knows no letters in a menu. The texts begin with four different ones in both languages.
        if (MenuItems.FirstOrDefault(item => item.Text[0] == (char)e.Key) is { } chosen)
        {
            e.Handled = true;
            TaskbarIcon.CloseContextMenu();
            chosen.Command.Execute(null);
        }
    }

    /// <summary>
    /// Whoever came by keyboard goes on from the icon after Escape, as with the panels of Windows, and after a refresh
    /// from the menu, which opens no window.
    /// </summary>
    private void SetFocusToTray()
    {
        try
        {
            if (TaskbarIcon.TrayIcon.IsCreated)
            {
                TaskbarIcon.TrayIcon.SetFocus();
            }
        }
        catch (Exception ex)
        {
            Log.Error(nameof(TrayIcon), $"focus on the tray icon failed: {ex.Message}");
        }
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

        try
        {
            var trayIcon = TaskbarIcon.TrayIcon;
            if (!trayIcon.IsCreated)
            {
                trayIcon.Create();
            }

            PrepareMenu();
            // The property has the text already, so a call that Explorer has missed would never be repeated.
            if (trayIcon.ToolTip != TaskbarIcon.ToolTipText)
            {
                trayIcon.UpdateToolTip(TaskbarIcon.ToolTipText);
            }
        }
        catch (Exception ex)
        {
            Log.Error(nameof(TrayIcon), $"tray icon re-create failed: {ex.Message}");
        }

        UpdateTrayIcon(force: true);
        // Without a taskbar, ForceCreate has thrown before it could start the strip.
        SyncStrip();
    }

    /// <summary>Starts or stops the strip per the setting.</summary>
    private void SyncStrip()
    {
        if (_disposed || !_shellCreateRequested || _viewModel is not { } viewModel || viewModel.UseTaskbarStrip == _strip is not null)
        {
            return;
        }

        if (viewModel.UseTaskbarStrip)
        {
            _strip = new TaskbarStrip(viewModel.TaskbarStripState);
            _strip.PlaceChanged += Strip_PlaceChanged;
            _strip.Clicked += Strip_Clicked;
            _strip.DoubleClicked += App.ShowMainWindow;
            _strip.MenuRequested += Strip_MenuRequested;
            _strip.SetOpen(_flyout is { IsOpen: true });
            _strip.Start();
            return;
        }

        StopStrip();
        UpdateTrayIcon(force: true);
    }

    private void StopStrip()
    {
        if (_strip is { } strip)
        {
            _strip = null;
            strip.PlaceChanged -= Strip_PlaceChanged;
            strip.Clicked -= Strip_Clicked;
            strip.DoubleClicked -= App.ShowMainWindow;
            strip.MenuRequested -= Strip_MenuRequested;
            strip.Dispose();
        }
    }

    private void Strip_PlaceChanged() => _dispatcherQueue?.TryEnqueue(() => UpdateTrayIcon());

    private void Strip_Clicked(int x, int y, long pressedAt) =>
        _dispatcherQueue?.TryEnqueue(() => ToggleFlyout(x, y, fromKeyboard: false, pressedAt));

    private void Strip_MenuRequested()
    {
        _ = GetCursorPos(out var pointer);
        _dispatcherQueue?.TryEnqueue(() => ShowMenu(pointer, fromKeyboard: false));
    }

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
            // Explorer can be gone for a moment; HealTrayIcon sends the text again.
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
            viewModel.TaskbarStripPlace = _strip?.Place ?? TaskbarStripPlace.Unknown;
            // The strip already shows the number beside the icon.
            var state = viewModel.TaskbarStripPlace == TaskbarStripPlace.Shown ? viewModel.TrayIconState with { ShowBattery = false } : viewModel.TrayIconState;
            var icon = _renderer.RenderIfChanged(state, force);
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
        SystemEvents.UserPreferenceChanged -= SystemEvents_UserPreferenceChanged;

        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
            _viewModel = null;
        }

        if (_messageWindow is not null)
        {
            _messageWindow.TaskbarCreated -= MessageWindow_IconRefreshNeeded;
            _messageWindow.DpiChanged -= MessageWindow_IconRefreshNeeded;
            _messageWindow.MouseEventReceived -= MessageWindow_MouseEventReceived;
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
        DropFlyouts();
        try
        {
            TaskbarIcon.Dispose();
        }
        finally
        {
            _renderer.Dispose();
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Point point);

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
