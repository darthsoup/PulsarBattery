using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using PulsarBattery.Pages;
using PulsarBattery.Services;
using PulsarBattery.Tools;
using PulsarBattery.ViewModels;
using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.System;
using WinRT.Interop;

namespace PulsarBattery;

public sealed partial class MainWindow : Window
{
    private const double PageSlideDistance = 24;

    // In menu order, so page transitions can follow the direction of the move.
    private static readonly Type[] MenuPages =
        [typeof(DashboardPage), typeof(MouseSettingsPage), typeof(HistoryPage), typeof(SettingsPage)];

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private readonly MainViewModel _viewModel = new();
    private readonly WindowPlacementKeeper _placement;
    private bool _isStopping;

    internal MainViewModel ViewModel => _viewModel;

    public MainWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppWindow.TitleBar.BackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.InactiveBackgroundColor = Colors.Transparent;
        TrySetWindowIcon();
        ApplyTheme();

        _placement = new WindowPlacementKeeper(AppWindow, DispatcherQueue);

        RootGrid.DataContext = _viewModel;
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        _viewModel.Start();

        ConfigureNavigationItem(DashboardItem, "Dashboard", "Ctrl+1");
        ConfigureNavigationItem(MouseItem, "Mouse", "Ctrl+2");
        ConfigureNavigationItem(HistoryItem, "History", "Ctrl+3");

        AppWindow.Closing += AppWindow_Closing;
        Activated += MainWindow_Activated;
        Closed += MainWindow_Closed;

        NavView.SelectedItem = DashboardItem;
        NavigateTo("dashboard");
    }

    internal void Stop()
    {
        _isStopping = true;
        _viewModel.Stop();
    }

    internal Task StopAsync()
    {
        _isStopping = true;
        return _viewModel.StopAsync();
    }

    internal void ShowAndActivate()
    {
        if (_isStopping || App.IsExitRequested)
        {
            return;
        }

        EfficiencyMode.Set(false);
        _placement.Show();
        Activate();
        // Activate alone can leave the window behind the foreground app after a tray menu click.
        _ = SetForegroundWindow(WindowNative.GetWindowHandle(this));
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.Theme))
        {
            ApplyTheme();
        }
    }

    // The caption buttons are drawn by Windows, so the title bar needs the choice as well.
    private void ApplyTheme() =>
        (RootGrid.RequestedTheme, AppWindow.TitleBar.PreferredTheme) = _viewModel.Theme switch
        {
            AppSettings.LightTheme => (ElementTheme.Light, TitleBarTheme.Light),
            AppSettings.DarkTheme => (ElementTheme.Dark, TitleBarTheme.Dark),
            _ => (ElementTheme.Default, TitleBarTheme.UseDefaultAppMode),
        };

    private static void ConfigureNavigationItem(NavigationViewItem item, string label, string shortcut)
    {
        var text = Loc.T(label);
        item.Content = text;
        AutomationProperties.SetName(item, text);
        AutomationProperties.SetAcceleratorKey(item, shortcut);
    }

    // Auto always starts as a rail, and its opening pane would push the first page aside.
    private void NavView_Loading(FrameworkElement sender, object args)
    {
        if (NavView.XamlRoot.Size.Width >= NavView.ExpandedModeThresholdWidth)
        {
            NavView.PaneDisplayMode = NavigationViewPaneDisplayMode.Left;
        }
    }

    private void NavView_Loaded(object sender, RoutedEventArgs e)
    {
        NavView.PaneDisplayMode = NavigationViewPaneDisplayMode.Auto;

        // The framework creates the settings item together with the template.
        if (NavView.SettingsItem is NavigationViewItem settingsItem)
        {
            ConfigureNavigationItem(settingsItem, "Settings", "Ctrl+4");
        }

        UpdateNavigationToolTips();

        // Without any input yet, WinUI would focus the first item as if by keyboard and draw a focus ring at start.
        (NavView.SelectedItem as Control)?.Focus(FocusState.Pointer);
    }

    private void NavView_DisplayModeChanged(NavigationView sender, NavigationViewDisplayModeChangedEventArgs args) =>
        UpdateNavigationToolTips();

    // Tooltips name the icons of the narrow rail; next to a visible label they would only repeat it.
    private void UpdateNavigationToolTips()
    {
        var isRail = NavView.DisplayMode != NavigationViewDisplayMode.Expanded;
        foreach (var entry in new[] { DashboardItem, MouseItem, HistoryItem, NavView.SettingsItem })
        {
            if (entry is NavigationViewItem item)
            {
                var toolTip = $"{AutomationProperties.GetName(item)} ({AutomationProperties.GetAcceleratorKey(item)})";
                ToolTipService.SetToolTip(item, isRail ? toolTip : null);
            }
        }
    }

    private void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        if (_isStopping || App.IsExitRequested)
        {
            return;
        }

        var isActive = args.WindowActivationState != WindowActivationState.Deactivated;
        _viewModel.SetWindowActive(isActive);
        if (isActive)
        {
            EfficiencyMode.Set(false);
            _viewModel.RefreshNow();
        }
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        Activated -= MainWindow_Activated;
        _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
        _placement.Dispose();
    }

    private void TrySetWindowIcon()
    {
        try
        {
            AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "icon.ico"));
        }
        catch (Exception ex)
        {
            Log.Error(nameof(MainWindow), ex);
        }
    }

    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (App.IsShutdownComplete)
        {
            return;
        }

        args.Cancel = true;
        if (App.IsExitRequested)
        {
            return;
        }

        _placement.Save();
        if (AppSettingsService.Current.MinimizeToTrayOnClose && App.IsTrayAvailable)
        {
            try
            {
                _viewModel.SetWindowActive(false);
                sender.Hide();
                EfficiencyMode.Set(true);
                if (!AppSettingsService.Current.HasShownTrayHint)
                {
                    AppSettingsService.Update(settings => settings with { HasShownTrayHint = true });
                    // Submitting a toast can block for a second.
                    Task.Run(NotificationHelper.ShowTrayHint);
                }
            }
            catch (Exception ex)
            {
                Log.Error(nameof(MainWindow), ex);
            }

            return;
        }

        // Keep the dispatcher alive until the final history snapshot is persisted.
        DispatcherQueue.TryEnqueue(App.ExitApplication);
    }

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_isStopping || App.IsExitRequested)
        {
            return;
        }

        if (args.IsSettingsSelected)
        {
            NavigateTo("settings");
            return;
        }

        if (args.SelectedItemContainer?.Tag is string tag)
        {
            NavigateTo(tag);
        }
    }

    private void NavigationAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (_isStopping || App.IsExitRequested)
        {
            return;
        }

        NavView.SelectedItem = sender.Key switch
        {
            VirtualKey.Number1 => DashboardItem,
            VirtualKey.Number2 => MouseItem,
            VirtualKey.Number3 => HistoryItem,
            VirtualKey.Number4 => NavView.SettingsItem,
            _ => NavView.SelectedItem
        };
        args.Handled = true;
    }

    private void RefreshAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!_isStopping && !App.IsExitRequested)
        {
            if (ContentFrame.Content is MouseSettingsPage page)
            {
                _ = page.RefreshAsync();
            }
            else
            {
                _viewModel.RefreshNow();
            }
        }

        args.Handled = true;
    }

    /// <summary>Selecting the item also updates the navigation highlight.</summary>
    internal void SelectHistoryTab() => NavView.SelectedItem = HistoryItem;

    internal void SelectSettingsTab()
    {
        // The dialog wants its answer first, and the page behind it would take its focus.
        if (Content.XamlRoot is { } root && VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(popup => popup.Child is ContentDialog))
        {
            return;
        }

        if (NavView.SettingsItem is { } settingsItem)
        {
            NavView.SelectedItem = settingsItem;
            return;
        }

        // After a start in the tray, the item exists only once the window has been shown.
        void SelectOnceLoaded(object sender, RoutedEventArgs e)
        {
            NavView.Loaded -= SelectOnceLoaded;
            NavView.SelectedItem = NavView.SettingsItem;
        }

        NavView.Loaded += SelectOnceLoaded;
    }

    private void NavigateTo(string tag)
    {
        var pageType = tag switch
        {
            "mouse" => typeof(MouseSettingsPage),
            "history" => typeof(HistoryPage),
            "settings" => typeof(SettingsPage),
            _ => typeof(DashboardPage)
        };

        // Without a navigation stack the frame does not report its current page type.
        var previousType = ContentFrame.Content?.GetType();
        if (previousType == pageType)
        {
            return;
        }

        PageEntrance.Stop();
        // The built-in slide travels sideways and draws the old page across the navigation pane.
        ContentFrame.Navigate(pageType, null, new SuppressNavigationTransitionInfo());
        if (previousType is not null && Motion.IsEnabled && ContentFrame.Content is Page page)
        {
            var isMovingDown = Array.IndexOf(MenuPages, pageType) > Array.IndexOf(MenuPages, previousType);
            PageSlide.From = isMovingDown ? PageSlideDistance : -PageSlideDistance;

            // Building a page can take longer than the motion, so the clock starts after the first layout.
            ContentFrame.Opacity = 0;
            page.Loaded += (_, _) => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (ReferenceEquals(ContentFrame.Content, page))
                {
                    ContentFrame.Opacity = 1;
                    PageEntrance.Begin();
                }
            });
        }

        FocusSelectedPage();
    }

    /// <summary>Where the focus goes when its control is gone; WinUI would restart at the top of the window.</summary>
    internal void FocusSelectedPage()
    {
        if (NavView.SelectedItem is Control { FocusState: FocusState.Unfocused } item)
        {
            item.Focus(FocusState.Programmatic);
        }
    }
}
