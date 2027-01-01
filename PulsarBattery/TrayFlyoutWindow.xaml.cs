using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using PulsarBattery.Controls;
using PulsarBattery.Insights;
using PulsarBattery.Services;
using PulsarBattery.Tools;
using PulsarBattery.ViewModels;
using System;
using System.ComponentModel;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using Windows.Graphics;
using Windows.UI.ViewManagement;
using WinRT.Interop;

namespace PulsarBattery;

/// <summary>Popup next to the taskbar: a transparent window that never moves, with the visible surface sliding inside it.</summary>
public sealed partial class TrayFlyoutWindow : Window
{
    private const int ImageWidthDip = 68;
    private const float Elevation = 36;
    // Half of an icon with the space around it.
    private const int IconReachDip = 20;
    private static readonly TimeSpan FirstFrameTimeout = TimeSpan.FromMilliseconds(100);

    private readonly MainViewModel _viewModel;
    private readonly Action<string> _command;
    private readonly DispatcherQueueTimer _ageTimer;
    private readonly DispatcherQueueTimer _busyTimer;
    private readonly TransparentHost _host;
    private readonly nint _handle;
    private PointInt32 _anchor;
    private RectInt32 _area;
    private TaskbarEdge _edge;
    private double _scale = 1;
    // Counts openings and closings, so that the end of an animation or a wait knows whether it still matters.
    private int _generation;
    private bool _openedByKeyboard;
    private bool _isClosing;
    private bool _updateQueued;
    private bool _isRefreshRequested;
    private bool _isLeftPress;
    private (BatteryRingState State, string Model) _spoken;
    private bool _isHighContrast;
    private ImageSource? _shownImage;

    /// <summary>Theme of the taskbar. Fixed per window: hovered buttons keep the old text color across a live switch.</summary>
    internal bool IsLight { get; }

    /// <summary>False from the first moment of closing, while the flyout still slides out.</summary>
    internal bool IsOpen { get; private set; }

    /// <summary><see cref="Environment.TickCount64"/> of the last opening.</summary>
    internal long OpenedAt { get; private set; }

    /// <summary><see cref="Environment.TickCount64"/> of the moment when losing the activation closed it, otherwise 0.</summary>
    internal long DeactivatedAt { get; private set; }

    internal event Action? OpenChanged;

    /// <param name="command">Receives "open", "settings", or "escape" after Escape in a flyout opened by keyboard.</param>
    internal TrayFlyoutWindow(MainViewModel viewModel, Action<string> command)
    {
        _viewModel = viewModel;
        _command = command;
        _handle = WindowNative.GetWindowHandle(this);
        InitializeComponent();
        IsLight = TrayIconRenderer.IsSystemLightTheme();
        Root.RequestedTheme = IsLight ? ElementTheme.Light : ElementTheme.Dark;

        var presenter = OverlappedPresenter.Create();
        presenter.SetBorderAndTitleBar(false, false);
        presenter.IsResizable = false;
        presenter.IsMaximizable = false;
        presenter.IsMinimizable = false;
        presenter.IsAlwaysOnTop = true;
        AppWindow.SetPresenter(presenter);
        try
        {
            AppWindow.IsShownInSwitchers = false;
        }
        catch (Exception ex)
        {
            // Needs a running Explorer; the flyout is worth more than its absence from Alt+Tab.
            Log.Error(nameof(TrayFlyoutWindow), ex);
        }

        SystemBackdrop = new ClearBackdrop();
        _host = new TransparentHost(this);

        LowText.Text = Loc.T("Low battery");
        OpenButton.Content = Loc.T("Open app");
        AutomationProperties.SetName(SettingsButton, Loc.T("Settings"));
        ToolTipService.SetToolTip(SettingsButton, Loc.T("Settings"));

        _ageTimer = DispatcherQueue.CreateTimer();
        _ageTimer.Interval = TimeSpan.FromSeconds(20);
        _ageTimer.Tick += (_, _) =>
        {
            _viewModel.RefreshRelativeTimes();
            // The flyout has just asked for the mouse to be switched on, and the next poll can be a minute away.
            if (!_viewModel.IsDeviceConnected && _viewModel.CanRefresh)
            {
                _viewModel.RefreshNow(isRequested: false);
            }
        };

        // Most mice answer so fast that the progress would only flicker.
        _busyTimer = DispatcherQueue.CreateTimer();
        _busyTimer.Interval = TimeSpan.FromMilliseconds(500);
        _busyTimer.IsRepeating = false;
        _busyTimer.Tick += (_, _) => UpdateFooter();

        ModelText.IsTextTrimmedChanged += (_, _) => UpdateModelTip();

        // The handler of the ring runs first and would start its sweep from 0.
        Ring.Loaded += (_, _) => Ring.Settle();
        // Handled ones too: the second half of a double click can land on a button.
        Root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(Root_PointerPressed), handledEventsToo: true);
        // Not the surface: it cannot outgrow the window, so it would never report that it needs more room.
        Panel.SizeChanged += Panel_SizeChanged;
        Activated += Window_Activated;
        AppWindow.Closing += AppWindow_Closing;
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        _viewModel.ReadingReceived += ViewModel_ReadingReceived;
    }

    /// <param name="fromKeyboard">Shows the focus rectangle, as Windows does for keyboard-opened menus.</param>
    internal void ShowAt(int x, int y, bool fromKeyboard)
    {
        if (IsOpen)
        {
            return;
        }

        IsOpen = true;
        OpenedAt = Environment.TickCount64;
        DeactivatedAt = 0;
        _openedByKeyboard = fromKeyboard;
        // A refresh that ended while the flyout was closed is no news any more. The first reading of a run always is.
        _isRefreshRequested = _viewModel.IsLoading && (_isRefreshRequested || _viewModel.IsConnecting);
        _spoken = (_viewModel.RingState, _viewModel.ModelName);
        _ageTimer.Start();
        var generation = ++_generation;
        OpenChanged?.Invoke();

        // Still sliding out: it turns round and keeps its place.
        var isVisible = AppWindow.IsVisible;
        var animate = isVisible || Motion.IsEnabled;
        if (isVisible)
        {
            Update();
        }
        else
        {
            Prepare(new PointInt32(x, y));
            // The first frame of a window is empty, so it is shown and drawn before anybody can see it.
            _host.Cloak(true);
            Surface.Translation = animate ? HiddenOffset : new Vector3(0, 0, Elevation);
            AppWindow.Show();
        }

        Activate();
        _ = SetForegroundWindow(_handle);
        if (isVisible)
        {
            RevealIfCurrent();
        }
        else
        {
            AfterNextFrame(RevealIfCurrent);
        }

        void RevealIfCurrent()
        {
            if (generation == _generation)
            {
                Reveal(animate);
            }
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (IsOpen)
            {
                // The first opening has no layout yet, and nothing in it would take the focus.
                Root.UpdateLayout();
                OpenButton.Focus(fromKeyboard ? FocusState.Keyboard : FocusState.Pointer);
            }
        });

        // However fresh the last reading is: many look here because they have just plugged in the cable.
        if (_viewModel.CanRefresh)
        {
            _viewModel.RefreshNow(isRequested: false);
        }
    }

    internal void Hide(bool animate = true)
    {
        if (!IsOpen)
        {
            return;
        }

        IsOpen = false;
        _ageTimer.Stop();
        _busyTimer.Stop();
        RefreshRing.IsActive = false;
        RefreshIcon.Visibility = Visibility.Visible;
        var generation = ++_generation;
        OpenChanged?.Invoke();
        if (!animate || !Motion.IsEnabled)
        {
            AppWindow.Hide();
            return;
        }

        Slide(HiddenOffset, TimeSpan.FromMilliseconds(167), new Vector2(1, 0), new Vector2(1, 1), () =>
        {
            if (generation == _generation)
            {
                AppWindow.Hide();
            }
        });
    }

    internal void Shutdown()
    {
        Hide(animate: false);
        _isClosing = true;
        _generation++;
        _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
        _viewModel.ReadingReceived -= ViewModel_ReadingReceived;
        Close();
    }

    private void Prepare(PointInt32 anchor)
    {
        _anchor = anchor;
        var display = DisplayArea.GetFromPoint(anchor, DisplayAreaFallback.Nearest);
        _scale = WindowPlacementKeeper.GetDpi(display) / 96.0;
        (_area, _edge) = ReadArea(display);
        // Move first: a resize on another monitor would be rescaled by the DPI change.
        AppWindow.Move(new PointInt32(_area.X, _area.Y));

        // Hiding the window under the pointer raises no PointerExited, so the clicked button would reopen highlighted.
        foreach (var button in new[] { RefreshButton, OpenButton, SettingsButton })
        {
            VisualStateManager.GoToState(button, "Normal", false);
        }

        _isHighContrast = new AccessibilitySettings().HighContrast;
        Surface.BorderThickness = new Thickness(_isHighContrast ? 2 : 1);
        // The shadow reaches 27 down. Only below a taskbar at the top would its cut lie on the open desktop.
        Surface.Margin = new Thickness(12, 12, 12, _edge == TaskbarEdge.Top ? 27 : 12);
        Update();
        Ring.Settle();
        _host.Apply();
        Place();
    }

    // Read once per opening, because a taskbar that hides itself may slide away meanwhile.
    internal static (RectInt32 Area, TaskbarEdge Edge) ReadArea(DisplayArea display)
    {
        var work = display.WorkArea;
        var bar = new AppBarData { Size = Marshal.SizeOf<AppBarData>() };
        if (SHAppBarMessage(AbmGetTaskbarPos, ref bar) == 0)
        {
            return (work, TaskbarEdge.Bottom);
        }

        var place = new RectInt32(bar.Left, bar.Top, bar.Right - bar.Left, bar.Bottom - bar.Top);
        if (DisplayArea.GetFromRect(place, DisplayAreaFallback.Nearest).DisplayId.Value != display.DisplayId.Value)
        {
            return (work, TaskbarEdge.Bottom);
        }

        var edge = (TaskbarEdge)bar.Edge;
        var isAutoHidden = (SHAppBarMessage(AbmGetState, ref bar) & AbsAutoHide) != 0;
        return (FlyoutBounds.FreeArea(work, place, edge, isAutoHidden), edge);
    }

    private void Panel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (IsOpen)
        {
            // Again: before the very first layout the buttons have no width yet.
            UpdateFooter();
            Place();
        }
    }

    private void Place()
    {
        var (margin, border) = (Surface.Margin, Surface.BorderThickness);
        Scroller.MaxHeight = (_area.Height / _scale) - margin.Top - margin.Bottom - border.Top - border.Bottom;
        Surface.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        var host = new SizeInt32((int)Math.Ceiling(Surface.DesiredSize.Width * _scale), (int)Math.Ceiling(Surface.DesiredSize.Height * _scale));
        AppWindow.MoveAndResize(FlyoutBounds.Place(_anchor, _area, _edge, host));
    }

    /// <summary>Behind the edge of the window with the taskbar, which cuts the surface off there.</summary>
    private Vector3 HiddenOffset
    {
        get
        {
            // The desired size includes both margins; one of them is room that the surface has to cross.
            var width = (float)(Surface.DesiredSize.Width - Surface.Margin.Left);
            var height = (float)(Surface.DesiredSize.Height - Surface.Margin.Top);
            return _edge switch
            {
                TaskbarEdge.Left => new Vector3(-width, 0, Elevation),
                TaskbarEdge.Top => new Vector3(0, -height, Elevation),
                TaskbarEdge.Right => new Vector3(width, 0, Elevation),
                _ => new Vector3(0, height, Elevation),
            };
        }
    }

    private void Reveal(bool animate)
    {
        _host.Cloak(false);
        if (animate)
        {
            Slide(new Vector3(0, 0, Elevation), TimeSpan.FromMilliseconds(250), new Vector2(0, 0), new Vector2(0, 1));
        }

        // Without the activation it would never hear that it lost it, and stay on top for ever.
        if (GetForegroundWindow() != _handle && !SetForegroundWindow(_handle))
        {
            Hide(animate: false);
        }
    }

    private void AfterNextFrame(Action action)
    {
        // Without a frame, such as with the monitor off, the flyout must still appear.
        var timeout = DispatcherQueue.CreateTimer();
        timeout.Interval = FirstFrameTimeout;
        timeout.IsRepeating = false;
        timeout.Tick += OnTick;
        CompositionTarget.Rendered += OnRendered;
        timeout.Start();

        void OnRendered(object? sender, RenderedEventArgs e) => Run();
        void OnTick(DispatcherQueueTimer sender, object e) => Run();

        void Run()
        {
            timeout.Stop();
            // The handler holds the timer, and the timer its handler: neither would ever be freed.
            timeout.Tick -= OnTick;
            CompositionTarget.Rendered -= OnRendered;
            action();
        }
    }

    // On the compositor, so that nothing the UI thread does can make it stutter. Starts wherever the surface is right now.
    private void Slide(Vector3 to, TimeSpan duration, Vector2 firstControl, Vector2 secondControl, Action? completed = null)
    {
        var compositor = CompositionTarget.GetCompositorForCurrentThread();
        var isSideways = _edge is TaskbarEdge.Left or TaskbarEdge.Right;
        var slide = compositor.CreateScalarKeyFrameAnimation();
        slide.Target = isSideways ? "Translation.X" : "Translation.Y";
        slide.InsertKeyFrame(1, isSideways ? to.X : to.Y, compositor.CreateCubicBezierEasingFunction(firstControl, secondControl));
        slide.Duration = duration;
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += (_, _) => completed?.Invoke();
        Surface.StartAnimation(slide);
        batch.End();
    }

    private void Update()
    {
        // No caption shows it: a screen reader says it when the flyout opens.
        Title = _viewModel.TrayTooltipText.Replace("\n", ". ", StringComparison.Ordinal);
        var state = _viewModel.RingState;
        ApplyImage();
        Ring.State = state;
        Ring.IsSearching = _viewModel.IsSearching;
        Ring.Level = _viewModel.BatteryPercentage;

        PercentText.Visibility = _viewModel.HasInitialData ? Visibility.Visible : Visibility.Collapsed;
        PercentText.Style = FindStyle(state switch
        {
            BatteryRingState.Low => "PercentLowStyle",
            BatteryRingState.Stale => "PercentStaleStyle",
            _ => "PercentNormalStyle",
        });
        AutomationProperties.SetName(PercentText, _viewModel.LevelDescription);
        Bolt.Visibility = state == BatteryRingState.Charging ? Visibility.Visible : Visibility.Collapsed;

        var (headline, style, detail) = Describe();
        // The color must not carry the warning alone.
        LowText.Visibility = state == BatteryRingState.Low && headline != LowText.Text ? Visibility.Visible : Visibility.Collapsed;
        HeadlineText.Style = FindStyle(style);
        HeadlineText.Text = headline;
        DetailText.Text = detail;
        DetailText.Visibility = detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ModelText.Text = _viewModel.ModelName;
        ModelText.Visibility = PercentText.Visibility;
        UpdateModelTip();
        UpdateFooter();
    }

    private (string Headline, string Style, string Detail) Describe()
    {
        var estimate = _viewModel.EstimateText;
        var connection = _viewModel.ConnectionStatusText;
        if (!_viewModel.HasInitialData)
        {
            return _viewModel.NoDeviceFound
                ? (Loc.T("No Pulsar mouse found"), "HeadlineNormalStyle",
                    $"{Loc.T("Switch the mouse on and move it once.")} {Loc.T("Check that the receiver is plugged in, or connect the USB cable.")}")
                : (Loc.T("Looking for your mouse"), "HeadlineNormalStyle", string.Empty);
        }

        if (!_viewModel.IsDeviceConnected)
        {
            // A stored level at the start is not connected either, but only until the first answer.
            var isGone = !_viewModel.IsConnecting;
            // Its battery is most likely empty, and then no search brings it back.
            return isGone && _viewModel.BatteryPercentage < _viewModel.AlertThresholdUnlockedPercent
                ? (connection, "HeadlineStaleStyle", Loc.T("Connect the USB cable to charge."))
                : (connection, isGone ? "HeadlineStaleStyle" : "HeadlineNormalStyle", estimate);
        }

        if (_viewModel.RingState == BatteryRingState.Low)
        {
            return (_viewModel.HasEstimate ? estimate : Loc.T("Low battery"), "HeadlineNormalStyle", Loc.T("Connect the USB cable to charge."));
        }

        return _viewModel.IsCharging || _viewModel.HasEstimate
            ? (estimate, "HeadlineNormalStyle", connection)
            : (connection, "HeadlineNormalStyle", Loc.T("The time left appears after about a day."));
    }

    // Also from Update: the event stays silent when one cut name follows another.
    private void UpdateModelTip() => ToolTipService.SetToolTip(ModelText, ModelText.IsTextTrimmed ? ModelText.Text : null);

    // Routine readings stay silent; only a refresh the user asked for, or the first reading, shows its progress.
    private void UpdateFooter()
    {
        var wasRequested = _isRefreshRequested;
        _isRefreshRequested &= _viewModel.IsLoading || _busyTimer.IsRunning;
        var isBusy = _isRefreshRequested || _viewModel.IsConnecting;
        RefreshRing.IsActive = isBusy;
        RefreshIcon.Visibility = isBusy ? Visibility.Collapsed : Visibility.Visible;

        var age = _viewModel is { IsDeviceConnected: true, LastUpdated: { } updated } ? DurationText.Ago(updated, DateTimeOffset.Now) : string.Empty;
        var description = Loc.T(isBusy ? (_viewModel.HasInitialData ? "Updating..." : "Searching...")
            : age.Length > 0 ? "Refresh battery status" : "Search again");
        // In a contrast theme only the color of the button itself is sure to be readable while the pointer is on it.
        UpdatedLabel.Style = FindStyle((isBusy || age.Length > 0) && !_isHighContrast ? "FooterAgeStyle" : "FooterCommandStyle");
        UpdatedLabel.Text = _viewModel.IsConnecting ? description : age.Length > 0 ? _viewModel.UpdatedText : Loc.T("Search again");
        UpdatedLabel.MinWidth = 0;
        UpdatedLabel.Visibility = Visibility.Visible;
        // Large text leaves room for the time alone, or only for the icon, which says more than a few first letters.
        var isShortened = age.Length > 0 && !FooterFits();
        if (isShortened)
        {
            UpdatedLabel.Text = char.ToUpper(age[0], CultureInfo.CurrentCulture) + age[1..];
        }
        else if (isBusy && age.Length > 0)
        {
            // Shorter than the text it replaces: the button keeps its width, or its highlight would jump.
            UpdatedLabel.MinWidth = UpdatedLabel.DesiredSize.Width - UpdatedLabel.Margin.Left;
            UpdatedLabel.Text = description;
        }

        // "Just now" beside the ring would contradict it, and "Updating..." is longer: hidden, it keeps the width.
        UpdatedLabel.Opacity = isBusy && isShortened ? 0 : 1;
        UpdatedLabel.Visibility = FooterFits() ? Visibility.Visible : Visibility.Collapsed;

        AutomationProperties.SetName(RefreshButton, description);
        AutomationProperties.SetHelpText(RefreshButton, _viewModel.UpdatedText);
        ToolTipService.SetToolTip(RefreshButton, isBusy ? description : $"{(isShortened ? _viewModel.UpdatedText + "\n" : "")}{description} (F5)");

        // A mouse that comes, goes or starts to charge is news: the texts change far from the focus.
        var current = (_viewModel.RingState, _viewModel.ModelName);
        if (!_isRefreshRequested && (wasRequested || current != _spoken))
        {
            _spoken = current;
            FrameworkElementAutomationPeer.FromElement(RefreshButton)?.RaiseNotificationEvent(
                AutomationNotificationKind.ActionCompleted,
                AutomationNotificationProcessing.CurrentThenMostRecent,
                _viewModel.HasInitialData
                    ? $"{_viewModel.ModelName}. {_viewModel.LevelDescription}, {_viewModel.ConnectionStatusText}. {_viewModel.UpdatedText}"
                    : Loc.T("No Pulsar mouse found"),
                nameof(TrayFlyoutWindow));
        }
    }

    private bool FooterFits()
    {
        Footer.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        // One less: at 150 % a border of 1 takes two pixels.
        return Footer.DesiredSize.Width <= Surface.Width - Surface.BorderThickness.Left - Surface.BorderThickness.Right - 1;
    }

    // Decoded at the size of the ring: scaled down by the window it would have jagged edges.
    private void ApplyImage()
    {
        if (ReferenceEquals(_shownImage, _viewModel.DeviceImage))
        {
            return;
        }

        _shownImage = _viewModel.DeviceImage;
        Ring.DeviceImage = _shownImage is BitmapImage { UriSource: { } uri }
            ? new BitmapImage { DecodePixelType = DecodePixelType.Logical, DecodePixelWidth = ImageWidthDip, UriSource = uri }
            : _shownImage;
    }

    private Style FindStyle(string key) => (Style)Root.Resources[key];

    // The ring owns the timing; the number only follows, so both always arrive together.
    private void Ring_LevelAnimated(object? sender, double level) =>
        PercentText.Text = DurationText.Percent((int)Math.Round(level));

    private void ViewModel_ReadingReceived(object? sender, EventArgs e)
    {
        if (IsOpen)
        {
            Ring.Pulse();
        }
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // The request ends with its read. Otherwise the next opening takes a routine reading for it.
        if (!IsOpen && e.PropertyName == nameof(MainViewModel.IsLoading))
        {
            _isRefreshRequested = false;
        }

        // One refresh raises dozens of notifications; redraw once.
        if (!IsOpen || _updateQueued)
        {
            return;
        }

        _updateQueued = DispatcherQueue.TryEnqueue(() =>
        {
            _updateQueued = false;
            if (IsOpen)
            {
                Update();
            }
        });
    }

    // While it slides out the window still has the keyboard, so every handler asks IsOpen.
    private void Command_Click(object sender, RoutedEventArgs e)
    {
        if (IsOpen && sender is FrameworkElement { Tag: string command })
        {
            Hide();
            _command(command);
        }
    }

    private void Card_Tapped(object sender, TappedRoutedEventArgs e)
    {
        // WinUI also calls it a tap when the wheel or a side button was pressed.
        if (_isLeftPress)
        {
            Command_Click(sender, e);
        }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => RequestRefresh();

    private void Refresh_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        RequestRefresh();
    }

    // The button stays enabled while busy, so that the keyboard focus does not jump.
    private void RequestRefresh()
    {
        if (!IsOpen)
        {
            return;
        }

        if (_viewModel.CanRefresh)
        {
            _viewModel.RefreshNow();
        }

        _isRefreshRequested = _viewModel.IsLoading;
        if (_isRefreshRequested)
        {
            _busyTimer.Start();
        }

        UpdateFooter();
    }

    private void Escape_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (IsOpen)
        {
            Hide();
            if (_openedByKeyboard)
            {
                _command("escape");
            }
        }
    }

    private void Root_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        // True for a finger and the tip of a pen too.
        _isLeftPress = e.GetCurrentPoint(Root).Properties.IsLeftButtonPressed;
        if (IsOpen && IsSecondClickOnIcon(e.GetCurrentPoint(Root).Position))
        {
            Hide();
            _command("open");
        }
        else if (ReferenceEquals(e.OriginalSource, Root))
        {
            Hide();
        }
    }

    // The flyout covers an icon in the popup of the hidden icons, and with it takes the second half of a double click.
    private bool IsSecondClickOnIcon(Windows.Foundation.Point position)
    {
        if (Environment.TickCount64 - OpenedAt > new UISettings().DoubleClickTime)
        {
            return false;
        }

        var x = AppWindow.Position.X + (position.X * _scale) - _anchor.X;
        var y = AppWindow.Position.Y + (position.Y * _scale) - _anchor.Y;
        return Math.Max(Math.Abs(x), Math.Abs(y)) <= IconReachDip * _scale;
    }

    private void Window_Activated(object sender, WindowActivatedEventArgs args)
    {
        if (IsOpen && args.WindowActivationState == WindowActivationState.Deactivated)
        {
            DeactivatedAt = Environment.TickCount64;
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

    private const uint AbmGetState = 4;
    private const uint AbmGetTaskbarPos = 5;
    private const nuint AbsAutoHide = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct AppBarData
    {
        public int Size;
        public nint Window;
        public uint CallbackMessage;
        public uint Edge;
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
        public nint Parameter;
    }

    [DllImport("shell32.dll")]
    private static extern nuint SHAppBarMessage(uint message, ref AppBarData data);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint window);
}
