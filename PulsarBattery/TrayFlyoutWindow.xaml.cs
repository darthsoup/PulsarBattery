using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using PulsarBattery.Controls;
using PulsarBattery.Insights;
using PulsarBattery.Services;
using PulsarBattery.Tools;
using PulsarBattery.ViewModels;
using System;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using Windows.Graphics;
using WinRT.Interop;

namespace PulsarBattery;

/// <summary>Borderless popup next to the tray: device status plus the tray commands.</summary>
public sealed partial class TrayFlyoutWindow : Window
{
    private const int WidthDip = 328;
    private const int EdgeGapDip = 12;
    private const int ToggleGuardMs = 300;
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(1);

    private readonly MainViewModel _viewModel;
    private readonly Action<string> _command;
    private readonly DispatcherQueueTimer _ageTimer;
    private PointInt32 _anchor;
    private long _deactivatedAt = -ToggleGuardMs;
    private bool _isOpen;
    private bool _isClosing;
    private bool _updateQueued;
    private bool _isRefreshRequested;

    /// <summary>Fixed per window: hovered rows keep the old theme's text color across a live switch.</summary>
    internal bool IsLight { get; }

    internal bool IsOpen => _isOpen;

    /// <param name="command">Receives "open" or "exit".</param>
    internal TrayFlyoutWindow(MainViewModel viewModel, Action<string> command)
    {
        _viewModel = viewModel;
        _command = command;
        InitializeComponent();
        // Tray surfaces follow the system theme, not the app theme.
        IsLight = TrayIconRenderer.IsSystemLightTheme();
        Root.RequestedTheme = IsLight ? ElementTheme.Light : ElementTheme.Dark;

        var presenter = OverlappedPresenter.Create();
        presenter.SetBorderAndTitleBar(true, false);
        presenter.IsResizable = false;
        presenter.IsMaximizable = false;
        presenter.IsMinimizable = false;
        presenter.IsAlwaysOnTop = true;
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = false;
        Title = "Pulsar Battery";

        AutomationProperties.SetName(Commands, "Pulsar Battery");
        Commands.ContainerContentChanging += Commands_ContainerContentChanging;

        _ageTimer = DispatcherQueue.CreateTimer();
        _ageTimer.Interval = TimeSpan.FromSeconds(20);
        _ageTimer.Tick += (_, _) => _viewModel.RefreshRelativeTimes();

        Activated += Window_Activated;
        AppWindow.Closing += AppWindow_Closing;
        Panel.SizeChanged += (_, _) => Place();
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        _viewModel.ReadingReceived += ViewModel_ReadingReceived;
    }

    /// <param name="fromKeyboard">Shows the focus rectangle, as Windows does for keyboard-opened menus.</param>
    internal void ShowAt(int x, int y, bool fromKeyboard)
    {
        // Pressing the tray icon deactivates an open flyout first, so that same click must not reopen it.
        if (_isOpen || (!fromKeyboard && Environment.TickCount64 - _deactivatedAt < ToggleGuardMs))
        {
            return;
        }

        _anchor = new PointInt32(x, y);
        _isOpen = true;
        ClearHover();
        Update();
        Place();
        AnimateIn();
        AppWindow.Show();
        Activate();
        _ = SetForegroundWindow(WindowNative.GetWindowHandle(this));
        _ageTimer.Start();

        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isOpen && Commands.ContainerFromIndex(0) is Control first)
            {
                first.Focus(fromKeyboard ? FocusState.Keyboard : FocusState.Pointer);
            }
        });

        if (_viewModel.CanRefresh && (_viewModel.LastUpdated is not { } updated || DateTimeOffset.Now - updated > StaleAfter))
        {
            _viewModel.RefreshNow();
        }
    }

    internal void Hide()
    {
        if (!_isOpen)
        {
            return;
        }

        _isOpen = false;
        _ageTimer.Stop();
        RefreshRing.IsActive = false;
        AppWindow.Hide();
    }

    internal void Shutdown()
    {
        _isClosing = true;
        _isOpen = false;
        _ageTimer.Stop();
        _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
        _viewModel.ReadingReceived -= ViewModel_ReadingReceived;
        Close();
    }

    private void Update()
    {
        var hasReading = _viewModel.HasInitialData;
        ModelText.Text = hasReading ? _viewModel.ModelName : "Pulsar Battery";
        ConnectionStatus.Text = _viewModel.ConnectionStatusText;
        ConnectionStatus.Visibility = hasReading ? Visibility.Visible : Visibility.Collapsed;
        ApplyRefreshState();

        var state = _viewModel.RingState;
        Ring.DeviceImage = _viewModel.DeviceImage;
        Ring.State = state;
        Ring.IsSearching = _viewModel.IsSearching;
        Ring.Level = _viewModel.BatteryPercentage;
        LevelPanel.Visibility = hasReading ? Visibility.Visible : Visibility.Collapsed;
        SearchPanel.Visibility = hasReading ? Visibility.Collapsed : Visibility.Visible;
        if (!hasReading)
        {
            SearchTitle.Text = Loc.T(_viewModel.NoDeviceFound ? "No Pulsar mouse found" : "Looking for your mouse");
            SearchHint.Visibility = _viewModel.NoDeviceFound ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        var isLow = state == BatteryRingState.Low;
        PercentText.Style = (Style)Root.Resources[state switch
        {
            BatteryRingState.Low => "PercentLowStyle",
            BatteryRingState.Stale => "PercentStaleStyle",
            _ => "PercentNormalStyle",
        }];
        AutomationProperties.SetName(PercentText, $"{Loc.T(state switch
        {
            BatteryRingState.Stale => "Last known battery level",
            BatteryRingState.Low => "Low battery",
            _ => "Battery level",
        })}: {_viewModel.PercentageText}");

        EstimateLabel.Text = _viewModel.EstimateText;
        EstimateLabel.Style = (Style)Root.Resources[$"Estimate{state}Style"];
        ChargingGlyph.Visibility = state == BatteryRingState.Charging ? Visibility.Visible : Visibility.Collapsed;

        // The color must not carry the warning alone, so a low level is also named.
        var updated = _viewModel.UpdatedText;
        UpdatedLabel.Text = isLow ? $"{Loc.T("Low battery")} \u00B7 {updated}" : updated;
        UpdatedLabel.Visibility = updated.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // Routine readings stay silent; only a refresh the user asked for shows its progress.
    private void ApplyRefreshState()
    {
        _isRefreshRequested &= _viewModel.IsLoading;
        RefreshRing.IsActive = _isRefreshRequested;
        RefreshIcon.Visibility = _isRefreshRequested ? Visibility.Collapsed : Visibility.Visible;
        var description = Loc.T(_isRefreshRequested ? "Updating..." : "Refresh battery status");
        AutomationProperties.SetName(RefreshButton, description);
        ToolTipService.SetToolTip(RefreshButton, _isRefreshRequested ? description : $"{description} (F5)");
    }

    // The ring owns the timing; the number only follows, so both always arrive together.
    private void Ring_LevelAnimated(object? sender, double level) =>
        PercentText.Text = DurationText.Percent((int)Math.Round(level));

    private void ViewModel_ReadingReceived(object? sender, EventArgs e)
    {
        if (_isOpen)
        {
            Ring.Pulse();
        }
    }

    // Anchored to the work area edge nearest the click, so it sits just off the taskbar.
    private void Place()
    {
        if (!_isOpen)
        {
            return;
        }

        var display = DisplayArea.GetFromPoint(_anchor, DisplayAreaFallback.Nearest);
        var work = display.WorkArea;
        var monitor = Microsoft.UI.Win32Interop.GetMonitorFromDisplayId(display.DisplayId);
        var scale = GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 ? dpi / 96.0 : 1.0;

        // Move first: a resize on another monitor would be rescaled by the DPI change.
        AppWindow.Move(new PointInt32(work.X, work.Y));

        // ResizeClient reserves room for a caption this window does not have, so add the real frame instead.
        var frameWidth = AppWindow.Size.Width - AppWindow.ClientSize.Width;
        var frameHeight = AppWindow.Size.Height - AppWindow.ClientSize.Height;
        Panel.Measure(new Windows.Foundation.Size(WidthDip, double.PositiveInfinity));
        var width = (int)Math.Ceiling(WidthDip * scale);
        var height = (int)Math.Ceiling(Panel.DesiredSize.Height * scale);
        var gap = (int)Math.Round(EdgeGapDip * scale);

        var x = Math.Clamp(_anchor.X - width / 2, work.X + gap, Math.Max(work.X + gap, work.X + work.Width - width - gap));
        var y = _anchor.Y < work.Y + work.Height / 2
            ? work.Y + gap
            : work.Y + work.Height - height - gap;
        // The side and bottom frame is an invisible resize border, so align the visible client area instead.
        AppWindow.MoveAndResize(new RectInt32(x - frameWidth / 2, y, width + frameWidth, height + frameHeight));
    }

    // Hiding the window under the pointer raises no PointerExited, so the clicked row would reopen highlighted.
    private void ClearHover()
    {
        for (var i = 0; i < Commands.Items.Count; i++)
        {
            if (Commands.ContainerFromIndex(i) is ListViewItem row)
            {
                VisualStateManager.GoToState(row, "Normal", false);
            }
        }
    }

    private void AnimateIn()
    {
        if (!Motion.IsEnabled)
        {
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var slide = new DoubleAnimation { From = 24, To = 0, Duration = TimeSpan.FromMilliseconds(200), EasingFunction = ease };
        Storyboard.SetTarget(slide, PanelOffset);
        Storyboard.SetTargetProperty(slide, "Y");
        var fade = new DoubleAnimation { From = 0, To = 1, Duration = TimeSpan.FromMilliseconds(120) };
        Storyboard.SetTarget(fade, Panel);
        Storyboard.SetTargetProperty(fade, "Opacity");
        var storyboard = new Storyboard();
        storyboard.Children.Add(slide);
        storyboard.Children.Add(fade);
        storyboard.Begin();
    }

    private void Commands_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is StackPanel row && row.Children.OfType<TranslatedTextBlock>().FirstOrDefault() is { } label)
        {
            AutomationProperties.SetName(args.ItemContainer, Loc.T(label.Text));
        }
    }

    private void Commands_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is FrameworkElement { Tag: string command })
        {
            Hide();
            _command(command);
        }
    }

    // The button stays enabled while busy so keyboard focus does not jump; RefreshNow ignores overlapping calls.
    private void Refresh_Click(object sender, RoutedEventArgs e) => RequestRefresh();

    private void Refresh_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        RequestRefresh();
    }

    private void RequestRefresh()
    {
        _isRefreshRequested = true;
        if (_viewModel.CanRefresh)
        {
            _viewModel.RefreshNow();
        }

        ApplyRefreshState();
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // One refresh raises dozens of notifications; redraw once.
        if (!_isOpen || _updateQueued)
        {
            return;
        }

        _updateQueued = DispatcherQueue.TryEnqueue(() =>
        {
            _updateQueued = false;
            if (_isOpen)
            {
                Update();
            }
        });
    }

    private void Window_Activated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated && _isOpen)
        {
            _deactivatedAt = Environment.TickCount64;
            Hide();
        }
    }

    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!_isClosing)
        {
            args.Cancel = true;
            Hide();
        }
    }

    private void Escape_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        Hide();
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);
}
