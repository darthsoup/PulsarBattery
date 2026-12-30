using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using PulsarBattery.Controls;
using PulsarBattery.Insights;
using PulsarBattery.Tools;
using PulsarBattery.ViewModels;
using System;
using System.ComponentModel;

namespace PulsarBattery.Pages;

public sealed partial class DashboardPage : Page
{
    // Pages are rebuilt on every visit; the chosen range should survive that within a session.
    private static int _rangeDays = 7;

    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(20) };
    private MainViewModel? _subscribedViewModel;
    private bool _isRefreshRequested;

    public DashboardPage()
    {
        InitializeComponent();
        RetryButton.Content = Loc.T("Search again");
        SupportedMiceLink.Content = Loc.T("Supported mice");
        ViewHistoryLink.Content = Loc.T("View history");
        RangePicker.SetOptions(
        [
            new SegmentOption(1, Loc.T("24 hours")),
            new SegmentOption(7, Loc.T("7 days")),
            new SegmentOption(BatteryChart.AllDays, Loc.T("All")),
        ]);
        RangePicker.SelectedValue = _rangeDays;
        TrendChart.RangeDays = _rangeDays;
        AutomationProperties.SetName(RangePicker, Loc.T("Time range"));
        ApplyRefreshState();

        _clock.Tick += (_, _) => ViewModel?.RefreshRelativeTimes();
        Loaded += DashboardPage_Loaded;
        Unloaded += DashboardPage_Unloaded;
    }

    private MainViewModel? ViewModel => DataContext as MainViewModel;

    private void DashboardPage_Loaded(object sender, RoutedEventArgs e)
    {
        UnsubscribeViewModel();
        if (ViewModel is { } viewModel)
        {
            viewModel.PropertyChanged += ViewModel_PropertyChanged;
            viewModel.ReadingReceived += ViewModel_ReadingReceived;
            _subscribedViewModel = viewModel;
        }

        _clock.Start();
        ApplyDevice();
        ApplyBatteryState();
        ApplyRefreshState();
        Motion.FadeInWhenShown(LevelText, NoDeviceText, DeviceFacts, TrendCard);
    }

    // The view model outlives this page (rebuilt on every navigation), so unhooking here prevents leaks.
    private void DashboardPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _clock.Stop();
        RefreshProgress.IsActive = false;
        UnsubscribeViewModel();
    }

    private void UnsubscribeViewModel()
    {
        if (_subscribedViewModel is { } viewModel)
        {
            viewModel.PropertyChanged -= ViewModel_PropertyChanged;
            viewModel.ReadingReceived -= ViewModel_ReadingReceived;
            _subscribedViewModel = null;
        }
    }

    private void ViewModel_ReadingReceived(object? sender, EventArgs e) => Ring.Pulse();

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.IsLoading):
                ApplyRefreshState();
                break;
            case nameof(MainViewModel.RingState):
            case nameof(MainViewModel.BatteryPercentage):
                ApplyBatteryState();
                break;
            case nameof(MainViewModel.ModelName):
            case nameof(MainViewModel.HasInitialData):
            case nameof(MainViewModel.ConnectionText):
                ApplyDevice();
                break;
        }
    }

    private void ApplyDevice()
    {
        var viewModel = ViewModel;
        DeviceTitle.Text = viewModel?.HasInitialData == true ? viewModel.ModelName : Loc.T("Dashboard");
        ConnectionIcon.Glyph = viewModel?.IsWired == true ? "\uE88E" : "\uE701";
    }

    // Routine readings stay silent; only a refresh the user asked for shows its progress.
    private void ApplyRefreshState()
    {
        _isRefreshRequested &= ViewModel?.IsLoading == true;
        var busy = _isRefreshRequested;
        RefreshProgress.IsActive = busy;
        RefreshIcon.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        var description = Loc.T(busy ? "Updating..." : "Refresh battery status");
        AutomationProperties.SetName(RefreshButton, description);
        ToolTipService.SetToolTip(RefreshButton, busy ? description : $"{description} (F5)");
    }

    private void ApplyBatteryState()
    {
        if (ViewModel is not { } viewModel)
        {
            return;
        }

        var state = viewModel.RingState;
        if (BatteryStates.CurrentState is { } shown && shown.Name != state + "Battery" && Motion.IsEnabled)
        {
            EstimateStoryboard.Begin();
        }

        VisualStateManager.GoToState(this, state + "Battery", useTransitions: true);
        var label = Loc.T(state switch
        {
            BatteryRingState.Stale => "Last known battery level",
            BatteryRingState.Low => "Low battery",
            _ => "Battery level",
        });
        AutomationProperties.SetName(PercentageText, $"{label}: {viewModel.PercentageText}");
    }

    // The ring owns the timing; the number only follows, so both always arrive together.
    private void Ring_LevelAnimated(object? sender, double level) =>
        PercentageText.Text = DurationText.Percent((int)Math.Round(level));

    private void RangePicker_SelectionRequested(object? sender, int days)
    {
        _rangeDays = days;
        TrendChart.RangeDays = days;
    }

    private async void RetryConnection_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _isRefreshRequested = true;
            if (ViewModel is not { CanRefresh: true } viewModel)
            {
                ApplyRefreshState();
                return;
            }

            await viewModel.RefreshAsync();
            FrameworkElementAutomationPeer.FromElement(RefreshButton)?.RaiseNotificationEvent(
                AutomationNotificationKind.ActionCompleted,
                AutomationNotificationProcessing.CurrentThenMostRecent,
                viewModel.HasInitialData
                    ? $"{AutomationProperties.GetName(PercentageText)}, {viewModel.ConnectionStatusText}. {viewModel.UpdatedText}"
                    : Loc.T("No Pulsar mouse found"),
                nameof(DashboardPage));
        }
        catch (Exception ex)
        {
            Log.Error(nameof(DashboardPage), ex);
        }
    }

    private void ViewHistory_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is MainWindow mainWindow)
        {
            mainWindow.SelectHistoryTab();
        }
    }
}
