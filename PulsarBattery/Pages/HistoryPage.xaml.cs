using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PulsarBattery.Controls;
using PulsarBattery.Insights;
using PulsarBattery.Models;
using PulsarBattery.Tools;
using PulsarBattery.ViewModels;
using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace PulsarBattery.Pages;

public sealed partial class HistoryPage : Page
{
    private const double GaugeTrackWidth = 48;

    // Pages are rebuilt on every visit; the chosen range should survive that within a session.
    private static int _rangeDays = BatteryChart.AllDays;

    private readonly ObservableCollection<HistoryDay> _days = [];

    // Neither midnight nor a journey to another time zone brings a reading that would refresh the names of the days.
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(20) };
    private LocalCalendar _shownCalendar;
    private MainViewModel? _subscribedViewModel;
    private bool _isPerformingAction;
    private bool _isRefreshQueued;

    public HistoryPage()
    {
        InitializeComponent();
        AutomationProperties.SetName(ClearButton, Loc.T("Clear history"));
        ToolTipService.SetToolTip(ClearButton, Loc.T("Clear history"));
        AutomationProperties.SetName(ExportButton, Loc.T("Export all battery readings as CSV"));
        ToolTipService.SetToolTip(ExportButton, Loc.T("Export all battery readings as CSV"));
        AutomationProperties.SetName(HistoryList, Loc.T("Battery history"));
        AutomationProperties.SetName(RangePicker, Loc.T("Time range"));
        RangePicker.SetOptions(
        [
            new SegmentOption(1, Loc.T("24 hours")),
            new SegmentOption(7, Loc.T("7 days")),
            new SegmentOption(BatteryChart.AllDays, Loc.T("All")),
        ]);
        RangePicker.SelectedValue = _rangeDays;
        TrendChart.RangeDays = _rangeDays;
        DaysSource.Source = _days;
        _clock.Tick += (_, _) => RefreshCalendar();
        Loaded += HistoryPage_Loaded;
        Unloaded += HistoryPage_Unloaded;
    }

    private MainViewModel? ViewModel => DataContext as MainViewModel;

    public static double GaugeWidth(int percentage) => Math.Max(3, percentage / 100.0 * GaugeTrackWidth);

    public static Visibility VisibleUnless(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    private void HistoryPage_Loaded(object sender, RoutedEventArgs e)
    {
        Unsubscribe();
        _subscribedViewModel = ViewModel;
        if (_subscribedViewModel is not null)
        {
            _subscribedViewModel.History.CollectionChanged += History_CollectionChanged;
        }

        RefreshHistory();
        _clock.Start();
        Motion.FadeInWhenShown(ActionInfoBar, Facts, ChartCard, EmptyState);
    }

    private void HistoryPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _clock.Stop();
        Unsubscribe();
    }

    private void Unsubscribe()
    {
        if (_subscribedViewModel is not null)
        {
            _subscribedViewModel.History.CollectionChanged -= History_CollectionChanged;
            _subscribedViewModel = null;
        }
    }

    // One reading inserts and trims, and the first load adds hundreds; rebuild once per batch.
    private void History_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!_isRefreshQueued)
        {
            _isRefreshQueued = DispatcherQueue.TryEnqueue(() =>
            {
                _isRefreshQueued = false;
                RefreshHistory();
            });
        }
    }

    private void RefreshCalendar()
    {
        // .NET would keep the zone it has read first.
        TimeZoneInfo.ClearCachedData();
        if (_shownCalendar != LocalCalendar.At(DateTimeOffset.Now))
        {
            RefreshHistory();
        }
    }

    private void RefreshHistory()
    {
        if (_subscribedViewModel is not { } viewModel)
        {
            return;
        }

        _shownCalendar = LocalCalendar.At(DateTimeOffset.Now);
        HistoryTimeline.Merge(_days, HistoryTimeline.Build(viewModel.History));
        var hasHistory = _days.Count > 0;
        ChartCard.Visibility = hasHistory ? Visibility.Visible : Visibility.Collapsed;
        EmptyState.Visibility = hasHistory ? Visibility.Collapsed : Visibility.Visible;
        UpdateFacts(viewModel);
        ExportButton.IsEnabled = ClearButton.IsEnabled = hasHistory;
    }

    private void UpdateFacts(MainViewModel viewModel)
    {
        var now = DateTimeOffset.Now;
        var readings = BatteryInsights.Chronological(viewModel.History, viewModel.ModelName, now);
        var rate = BatteryInsights.DischargePerHour(readings, now);
        var sessions = BatteryInsights.ChargeSessions(readings);
        if (viewModel.IsCharging)
        {
            // The charge still runs, so it is not the last one yet; a sleeping PC splits it into several sessions.
            var unplugged = readings.FindLast(reading => !reading.IsCharging)?.Timestamp ?? DateTimeOffset.MinValue;
            while (sessions.Count > 0 && sessions[^1].ToPercentage < 100 && sessions[^1].End > unplugged)
            {
                sessions.RemoveAt(sessions.Count - 1);
            }
        }

        // Facts and chart cover the connected mouse only, while the list below covers every mouse.
        ModelText.Text = viewModel.ModelName;
        ModelText.Visibility = viewModel.History.Any(reading => reading.Model != viewModel.ModelName) ? Visibility.Visible : Visibility.Collapsed;

        ChargeFact.Visibility = sessions.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        Facts.Visibility = rate is null && sessions.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        // An estimate takes a day; dashes hold its place, or the last charge would stand alone at the right edge.
        UsageValue.Text = DurationValue.Text = "\u2013";
        if (rate is double perHour)
        {
            var perDay = perHour * 24;
            UsageValue.Text = string.Format(LocalizationService.TextCulture, Loc.T("{0:0.#}%"), perDay < 1 ? perDay : Math.Round(perDay));
            DurationValue.Text = DurationText.About(TimeSpan.FromHours(100 / perHour));
        }

        if (sessions.Count > 0)
        {
            var last = sessions[^1];
            ChargeLabel.Text = string.Format(CultureInfo.CurrentCulture, Loc.T("Last charged to {0}"), DurationText.Percent(last.ToPercentage));
            ChargeValue.Text = DurationText.DaysAgo(last.End, now);
        }
    }

    private void RangePicker_SelectionRequested(object? sender, int days)
    {
        _rangeDays = days;
        TrendChart.RangeDays = days;
    }

    private async void ExportHistory_Click(object sender, RoutedEventArgs e)
    {
        if (_isPerformingAction || ViewModel is not { } viewModel || App.MainWindow is not { } window)
        {
            return;
        }

        var readings = viewModel.History.ToArray();
        if (readings.Length == 0)
        {
            return;
        }

        _isPerformingAction = true;
        try
        {
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = $"PulsarBattery-history-{DateTime.Now:yyyy-MM-dd-HHmmss}"
            };
            picker.FileTypeChoices.Add(Loc.T("CSV file"), new[] { ".csv" });
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));

            var file = await picker.PickSaveFileAsync();
            if (file is null)
            {
                return;
            }

            await File.WriteAllTextAsync(file.Path, CreateCsv(readings), new UTF8Encoding(true));
            ShowActionMessage(InfoBarSeverity.Success,
                string.Format(CultureInfo.CurrentCulture, Loc.T("All readings exported to {0}."), file.Name));
        }
        catch (Exception ex)
        {
            Log.Error(nameof(HistoryPage), ex);
            ShowActionMessage(InfoBarSeverity.Error, Loc.T("History could not be exported. Try a different location."));
        }
        finally
        {
            _isPerformingAction = false;
        }
    }

    private static string CreateCsv(BatteryReading[] readings)
    {
        // Spreadsheets split a file only at the separator of the regional settings.
        var separator = CultureInfo.CurrentCulture.TextInfo.ListSeparator;
        var csv = new StringBuilder(string.Join(separator, "timestamp", "battery_percent", "is_charging", "model")).Append("\r\n");
        foreach (var reading in readings)
        {
            csv.Append(reading.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append(separator)
                .Append(reading.Percentage.ToString(CultureInfo.InvariantCulture)).Append(separator)
                .Append(reading.IsCharging ? "true" : "false").Append(separator)
                .Append(EscapeCsvText(reading.Model)).Append("\r\n");
        }

        return csv.ToString();
    }

    private static string EscapeCsvText(string? value)
    {
        value ??= string.Empty;
        // Spreadsheet applications interpret formula prefixes even inside quoted CSV cells.
        var trimmed = value.AsSpan().TrimStart();
        if (!trimmed.IsEmpty && trimmed[0] is '=' or '+' or '-' or '@')
        {
            value = "'" + value;
        }

        return "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    private async void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        if (_isPerformingAction || ViewModel is not { } viewModel || viewModel.History.Count == 0)
        {
            return;
        }

        _isPerformingAction = true;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                // Dialogs open outside the page and would otherwise ignore the chosen app theme.
                RequestedTheme = ActualTheme,
                Title = Loc.T("Clear history?"),
                Content = Loc.T("All recorded battery readings will be permanently deleted."),
                PrimaryButtonText = Loc.T("Clear history"),
                CloseButtonText = Loc.T("Cancel"),
                DefaultButton = ContentDialogButton.Close,
            };

            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }

            await viewModel.ClearHistoryAsync();
            ShowActionMessage(InfoBarSeverity.Success, Loc.T("History cleared."));
            // Both buttons turn off now, which would move the focus to the first item of the navigation.
            (App.MainWindow as MainWindow)?.FocusSelectedPage();
        }
        catch (Exception ex)
        {
            Log.Error(nameof(HistoryPage), ex);
            ShowActionMessage(InfoBarSeverity.Error, Loc.T("History could not be cleared. Please try again."));
        }
        finally
        {
            _isPerformingAction = false;
        }
    }

    private void ShowActionMessage(InfoBarSeverity severity, string message)
    {
        if (!IsLoaded)
        {
            return;
        }

        // The bar tells screen readers about its text when it opens, so a second message opens it anew.
        ActionInfoBar.IsOpen = false;
        ActionInfoBar.Severity = severity;
        ActionInfoBar.Message = message;
        ActionInfoBar.Visibility = Visibility.Visible;
        ActionInfoBar.IsOpen = true;
    }

    private void ActionInfoBar_CloseButtonClick(InfoBar sender, object args)
    {
        if (!ExportButton.Focus(FocusState.Programmatic))
        {
            (App.MainWindow as MainWindow)?.FocusSelectedPage();
        }
    }

    private void ActionInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
        => ActionInfoBar.Visibility = Visibility.Collapsed;
}
