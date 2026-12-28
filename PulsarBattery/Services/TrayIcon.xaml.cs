using H.NotifyIcon.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using PulsarBattery.Tools;
using PulsarBattery.ViewModels;
using System;
using System.ComponentModel;

namespace PulsarBattery.Services;

internal sealed partial class TrayIcon : UserControl, IDisposable
{
    private readonly TrayIconRenderer _renderer = new();

    private MainViewModel? _viewModel;
    private DispatcherQueue? _dispatcherQueue;
    private DispatcherQueueTimer? _refreshTimer;
    private MessageWindow? _messageWindow;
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

    public TrayIcon()
    {
        InitializeComponent();

        OpenMenuItem.Text = Loc.T("Open");
        RefreshMenuItem.Text = Loc.T("Refresh");
        SettingsMenuItem.Text = Loc.T("Settings");
        ExitMenuItem.Text = Loc.T("Exit");

        TaskbarIcon.LeftClickCommand = new RelayCommand(App.ShowMainWindow);
        OpenMenuItem.Command = new RelayCommand(App.ShowMainWindow);
        RefreshMenuItem.Command = new RelayCommand(RefreshBattery);
        SettingsMenuItem.Command = new RelayCommand(() => App.ShowMainWindow(openSettings: true));
        ExitMenuItem.Command = new RelayCommand(App.ExitApplication);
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
        TaskbarIcon.CloseContextMenu();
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
                _dispatcherQueue?.TryEnqueue(() => ShowMenu(e.Point));
                break;
        }
    }

    private void ShowMenu(System.Drawing.Point position)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            TaskbarIcon.ShowContextMenu(position);
        }
        catch (Exception ex)
        {
            Log.Error(nameof(TrayIcon), ex);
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
        }
        catch (Exception ex)
        {
            Log.Error(nameof(TrayIcon), $"tray icon re-create failed: {ex.Message}");
        }

        UpdateTrayIcon(force: true);
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.TrayIconState)
            or nameof(MainViewModel.TrayTooltipText)
            or nameof(MainViewModel.CanRefresh)
            or nameof(MainViewModel.ModelName)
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

        DeviceMenuItem.Text = viewModel.HasInitialData ? $"{viewModel.ModelName}: {viewModel.PercentageText}" : "Pulsar Battery";
        StatusMenuItem.Text = viewModel.HasInitialData ? viewModel.EstimateText
            : viewModel.NoDeviceFound ? Loc.T("No Pulsar mouse found")
            : Loc.T("Looking for your mouse");
        RefreshMenuItem.IsEnabled = viewModel.CanRefresh;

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

    private void RefreshBattery()
    {
        if (_viewModel is { CanRefresh: true } viewModel)
        {
            viewModel.RefreshNow();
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

        try
        {
            TaskbarIcon.Dispose();
        }
        finally
        {
            _renderer.Dispose();
        }
    }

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
