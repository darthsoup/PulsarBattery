using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using PulsarBattery.Controls;
using PulsarBattery.Services;
using PulsarBattery.Tools;
using PulsarBattery.ViewModels;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Media.Core;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace PulsarBattery.Pages;

public sealed partial class SettingsPage : Page
{
    // A non-null tag distinguishes the system-language choice from an absent selection.
    private const string AutoLanguageTag = "auto";

    // The theme picker selects by index into this list.
    private static readonly string?[] Themes = [null, AppSettings.LightTheme, AppSettings.DarkTheme];

    // Static, because every visit builds a new page.
    private static bool _wasUpdateOffered;

    // Guards stay armed through template creation and teardown, which also raise change events.
    private bool _isUpdatingStartWithWindowsToggle = true;

    private bool _isUpdatingLanguageSelection = true;
    private bool _isUpdatingSettings = true;
    private bool _isChangingAutostart;
    private bool _isChoosingSound;
    private bool _isSoundPlaying;
    private (bool IsToastShown, AlarmProgress Alarm) _shownTestResult;
    private string? _knownTaskbarHint;

    // The player does not report the end of a sound, so this runs while one plays.
    private readonly DispatcherTimer _soundTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };

    // The inherited DataContext and the window may already be gone when Unloaded fires.
    private MainViewModel? _subscribedViewModel;
    private Window? _subscribedWindow;

    private static string GetAppVersion()
    {
        // The SDK appends "+commit" to the version.
        var version = typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        return version.Split('+')[0];
    }

    public SettingsPage()
    {
        InitializeComponent();
        ApplyLocalization();
        Motion.FadeInWhenShown(NotificationsBlockedInfoBar, TestResultInfoBar, RestartInfoBar, StartupInfoBar);

        _soundTimer.Tick += (_, _) => UpdateTestWarningButton();
        Loaded += SettingsPage_Loaded;
        Unloaded += SettingsPage_Unloaded;
    }

    private MainViewModel? ViewModel => DataContext as MainViewModel;

    private void SettingsPage_Loaded(object sender, RoutedEventArgs e)
    {
        _isUpdatingSettings = true;
        _isUpdatingStartWithWindowsToggle = true;
        _isUpdatingLanguageSelection = true;
        Unsubscribe();
        if (ViewModel is { } viewModel)
        {
            viewModel.RefreshStartWithWindows();
            ApplyStartWithWindowsToggleState(viewModel.StartWithWindows);
            SyncSettingsControls(viewModel);
            _knownTaskbarHint = AutomationProperties.GetHelpText(TaskbarDisplayPicker);

            // Last: an event before the first sync would read the placeholder of the taskbar card aloud.
            _subscribedViewModel = viewModel;
            viewModel.PropertyChanged += ViewModel_PropertyChanged;
        }

        _subscribedWindow = App.MainWindow;
        if (_subscribedWindow is not null)
        {
            _subscribedWindow.Activated += MainWindow_Activated;
        }

        SyncLanguageSelection();
        UpdateRestartHint();
        UpdateTestWarningButton();
        RemoveChevronTooltip(AlarmSoundExpander);
        RemoveChevronTooltip(AboutExpander);

        // Cleared last: everything above mutates controls that raise change events.
        _isUpdatingLanguageSelection = false;
        _isUpdatingStartWithWindowsToggle = false;
        _isUpdatingSettings = false;

        if (!_wasUpdateOffered && SelfInstallService.IsUpdateForInstalledCopy())
        {
            // Opens the same dialog as a click on the switch.
            _wasUpdateOffered = true;
            StartWithWindowsToggle.IsOn = true;
        }
    }

    private void SettingsPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _isUpdatingSettings = true;
        _isUpdatingStartWithWindowsToggle = true;
        _isUpdatingLanguageSelection = true;
        _soundTimer.Stop();
        Unsubscribe();
    }

    private void Unsubscribe()
    {
        if (_subscribedViewModel is not null)
        {
            _subscribedViewModel.PropertyChanged -= ViewModel_PropertyChanged;
            _subscribedViewModel = null;
        }

        if (_subscribedWindow is not null)
        {
            _subscribedWindow.Activated -= MainWindow_Activated;
            _subscribedWindow = null;
        }
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (ViewModel is not { } viewModel || !ReferenceEquals(sender, _subscribedViewModel))
        {
            return;
        }

        if (e.PropertyName is nameof(MainViewModel.StartWithWindows))
        {
            ApplyStartWithWindowsToggleState(viewModel.StartWithWindows);
        }

        SyncSettingsControls(viewModel, e.PropertyName);
        AnnounceTaskbarDisplay(viewModel);
    }

    /// <summary>The text changes by itself or while the focus is already inside the group, so nothing else would read it.</summary>
    private void AnnounceTaskbarDisplay(MainViewModel viewModel)
    {
        var hint = AutomationProperties.GetHelpText(TaskbarDisplayPicker);
        // Silent until the taskbar has answered: a screen reader would read a first guess to its end before the truth.
        if (hint == _knownTaskbarHint || (viewModel.TaskbarDisplay == 2 && viewModel.TaskbarStripPlace == TaskbarStripPlace.Unknown))
        {
            return;
        }

        _knownTaskbarHint = hint;
        // The page lives on while the window is closed to the tray, and the strip comes and goes without anybody here.
        if (viewModel.IsWindowActive)
        {
            FrameworkElementAutomationPeer.FromElement(TaskbarDisplayPicker)?.RaiseNotificationEvent(
                AutomationNotificationKind.ActionCompleted,
                AutomationNotificationProcessing.CurrentThenMostRecent,
                hint,
                nameof(SettingsPage));
        }
    }

    // Users come back from the Windows notification settings, so the hint must follow.
    private void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != WindowActivationState.Deactivated)
        {
            UpdateNotificationsBlockedHint();
            UpdateTestWarningButton();
        }
    }

    private void SyncSettingsControls(MainViewModel viewModel, string? propertyName = null)
    {
        bool Changed(string name) => propertyName is null || propertyName == name;

        var wasUpdating = _isUpdatingSettings;
        _isUpdatingSettings = true;
        try
        {
            if (Changed(nameof(MainViewModel.AlertThresholdUnlockedPercent)))
                AlertThresholdUnlockedNumberBox.Value = viewModel.AlertThresholdUnlockedPercent;
            if (Changed(nameof(MainViewModel.AlertThresholdLockedPercent)))
                AlertThresholdLockedNumberBox.Value = viewModel.AlertThresholdLockedPercent;
            if (Changed(nameof(MainViewModel.AlertCooldownMinutes)))
                AlertCooldownNumberBox.Value = viewModel.AlertCooldownMinutes;
            if (Changed(nameof(MainViewModel.EnableBeeps)))
            {
                EnableBeepsToggle.IsOn = viewModel.EnableBeeps;
                AlertSoundCard.IsEnabled = viewModel.EnableBeeps;
                PlayAlarmOnAllAudioDevicesCard.IsEnabled = viewModel.EnableBeeps;
                UpdateNotificationsBlockedHint();
            }
            if (Changed(nameof(MainViewModel.LowBatterySoundPath)))
                UpdateAlertSound(viewModel);
            if (Changed(nameof(MainViewModel.PlayAlarmOnAllAudioDevices)))
                PlayAlarmOnAllAudioDevicesToggle.IsOn = viewModel.PlayAlarmOnAllAudioDevices;
            if (Changed(nameof(MainViewModel.PollIntervalMinutes)))
                PollIntervalNumberBox.Value = viewModel.PollIntervalMinutes;
            if (Changed(nameof(MainViewModel.LogIntervalMinutes)))
                LogIntervalNumberBox.Value = viewModel.LogIntervalMinutes;
            if (Changed(nameof(MainViewModel.Theme)))
                ThemePicker.SelectedValue = Array.IndexOf(Themes, viewModel.Theme);
            if (Changed(nameof(MainViewModel.MinimizeToTrayOnClose)))
                MinimizeToTrayToggle.IsOn = viewModel.MinimizeToTrayOnClose;
            if (Changed(nameof(MainViewModel.TaskbarDisplay)) || Changed(nameof(MainViewModel.TaskbarStripPlace)))
            {
                TaskbarDisplayPicker.SelectedValue = viewModel.TaskbarDisplay;
                LabelTaskbarDisplay(viewModel.TaskbarDisplay, viewModel.TaskbarStripPlace);
            }
        }
        finally
        {
            _isUpdatingSettings = wasUpdating;
        }
    }

    private void SettingsNumberBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        // Leaving the page commits a typed value on LostFocus, when the inherited DataContext is already null.
        if (_isUpdatingSettings || _subscribedViewModel is not { } viewModel)
        {
            return;
        }

        // An empty NumberBox yields NaN; keep the saved value instead of persisting it.
        if (double.IsFinite(args.NewValue))
        {
            var value = Math.Clamp(args.NewValue, sender.Minimum, sender.Maximum);
            if (sender == PollIntervalNumberBox)
                viewModel.PollIntervalMinutes = value;
            else if (sender == LogIntervalNumberBox)
                viewModel.LogIntervalMinutes = value;
            else if (sender == AlertThresholdUnlockedNumberBox)
                viewModel.AlertThresholdUnlockedPercent = (int)Math.Round(value);
            else if (sender == AlertThresholdLockedNumberBox)
                viewModel.AlertThresholdLockedPercent = (int)Math.Round(value);
            else if (sender == AlertCooldownNumberBox)
                viewModel.AlertCooldownMinutes = value;
        }

        SyncSettingsControls(viewModel);
    }

    private void SettingsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingSettings || ViewModel is not { } viewModel)
        {
            return;
        }

        if (ReferenceEquals(sender, EnableBeepsToggle))
        {
            viewModel.EnableBeeps = EnableBeepsToggle.IsOn;
            TestResultInfoBar.IsOpen = false;
        }
        else if (ReferenceEquals(sender, PlayAlarmOnAllAudioDevicesToggle) && viewModel.EnableBeeps)
            viewModel.PlayAlarmOnAllAudioDevices = PlayAlarmOnAllAudioDevicesToggle.IsOn;
        else if (ReferenceEquals(sender, MinimizeToTrayToggle))
            viewModel.MinimizeToTrayOnClose = MinimizeToTrayToggle.IsOn;
    }

    private void ThemePicker_SelectionRequested(object? sender, int index)
    {
        if (!_isUpdatingSettings && ViewModel is { } viewModel)
        {
            viewModel.Theme = Themes[index];
        }
    }

    private void TaskbarDisplayPicker_SelectionRequested(object? sender, int index)
    {
        if (!_isUpdatingSettings && ViewModel is { } viewModel)
        {
            viewModel.TaskbarDisplay = index;
        }
    }

    // Runs only while Loaded holds the language-selection guard.
    private void SyncLanguageSelection()
    {
        var language = AppSettingsService.Current.Language ?? AutoLanguageTag;
        var index = 0;

        for (var i = 0; i < LanguageComboBox.Items.Count; i++)
        {
            if (LanguageComboBox.Items[i] is ComboBoxItem { Tag: string tag }
                && string.Equals(tag, language, StringComparison.OrdinalIgnoreCase))
            {
                index = i;
                break;
            }
        }

        if (LanguageComboBox.SelectedIndex != index)
        {
            LanguageComboBox.SelectedIndex = index;
        }
    }

    private void LanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingLanguageSelection)
        {
            return;
        }

        // A cleared or untagged selection is never user intent. WinUI raises SelectionChanged with a null
        // SelectedItem on both realize and teardown, and persisting that wiped the saved language.
        if (LanguageComboBox.SelectedItem is not ComboBoxItem { Tag: string tag })
        {
            return;
        }

        var language = string.Equals(tag, AutoLanguageTag, StringComparison.Ordinal) ? null : tag;
        if (string.Equals(language, AppSettingsService.Current.Language, StringComparison.Ordinal))
        {
            return;
        }

        AppSettingsService.Update(s => s with { Language = language });
        UpdateRestartHint();
        if (RestartInfoBar.IsOpen)
        {
            BringIntoView(RestartInfoBar);
        }
    }

    private void UpdateRestartHint() => RestartInfoBar.IsOpen =
        LocalizationService.LocaleFor(AppSettingsService.Current.Language) != LocalizationService.Locale;

    private void Restart_Click(object sender, RoutedEventArgs e) => App.RestartApplication();

    private void ApplyLocalization()
    {
        AutomationProperties.SetName(RootScrollViewer, Loc.T("Settings"));

        Label(AlertThresholdUnlockedCard, AlertThresholdUnlockedNumberBox, Loc.T("Low battery warning"),
            Loc.T("Warns you when the battery drops below this level and the mouse is not charging. 0 turns this off."), "%");
        Label(AlertThresholdLockedCard, AlertThresholdLockedNumberBox, Loc.T("Warning when you lock Windows"),
            Loc.T("Warns you if the battery is below this level at that moment. 0 turns this off."), "%");
        Label(AlertCooldownCard, AlertCooldownNumberBox, Loc.T("Repeat the warning after"),
            Loc.T("Applies while the battery stays low. 0 repeats the warning at every battery check."), Loc.T("min"));

        AlarmSoundExpander.Header = Loc.T("Play alarm sound");
        AlarmSoundExpander.Description = Loc.T("Sounds with every warning, even when Windows hides notifications.");
        LabelToggle(EnableBeepsToggle, Loc.T("Play alarm sound"), Loc.T("Sounds with every warning, even when Windows hides notifications."));
        AlertSoundCard.Header = Loc.T("Alarm sound");
        ChooseSoundButton.Content = Loc.T("Choose");
        AutomationProperties.SetName(ChooseSoundButton, Loc.T("Choose alarm sound file"));
        ResetSoundButton.Content = Loc.T("Reset");
        AutomationProperties.SetName(ResetSoundButton, Loc.T("Reset alarm sound to default"));
        Label(PlayAlarmOnAllAudioDevicesCard, PlayAlarmOnAllAudioDevicesToggle, Loc.T("Play on all audio outputs"),
            Loc.T("Speakers, headphones and monitors at the same time. Each one keeps its own volume."));

        Label(TestWarningCard, SendTestWarningButton, Loc.T("Test warning"),
            Loc.T("Shows you what a low battery warning looks and sounds like."));
        SendTestWarningButton.Content = Loc.T("Send test warning");
        AutomationProperties.SetName(SendTestWarningButton, Loc.T("Send test warning"));
        OpenNotificationSettingsButton.Content = Loc.T("Open Windows settings");

        Label(PollIntervalCard, PollIntervalNumberBox, Loc.T("Check the battery every"),
            Loc.T("Shorter intervals show changes and warn you sooner."), Loc.T("min"));
        Label(LogIntervalCard, LogIntervalNumberBox, Loc.T("Save to history every"),
            Loc.T("How often a reading is added to your history, at most once per battery check."), Loc.T("min"));
        AlertCooldownUnit.Text = PollIntervalUnit.Text = LogIntervalUnit.Text = Loc.T("min");

        Label(ThemeCard, ThemePicker, Loc.T("App theme"), Loc.T("System follows the light or dark mode set in Windows."));
        ThemePicker.SetOptions(
        [
            new SegmentOption(0, Loc.T("System")),
            new SegmentOption(1, Loc.T("Light")),
            new SegmentOption(2, Loc.T("Dark")),
        ]);
        Label(LanguageCard, LanguageComboBox, Loc.T("Language"), Loc.T("Used in the app and in its notifications."));
        LanguageAutoItem.Content = Loc.T("Same as Windows");
        RestartInfoBar.Message = Loc.T("The language changes when the app restarts.");
        RestartButton.Content = Loc.T("Restart now");

        Label(StartWithWindowsCard, StartWithWindowsToggle, Loc.T("Start with Windows"),
            Loc.T("Runs in the background as soon as you sign in."));
        Label(MinimizeToTrayCard, MinimizeToTrayToggle, Loc.T("Keep running when the window is closed"),
            Loc.T("The app stays next to the clock and keeps warning you. When this is off, closing the window exits the app."));
        LabelTaskbarDisplay(0, TaskbarStripPlace.Unknown);
        TaskbarDisplayPicker.SetOptions(
        [
            new SegmentOption(0, Loc.T("Off")),
            new SegmentOption(1, Loc.T("Percentage")),
            new SegmentOption(2, Loc.T("Mouse and percentage")),
        ]);

        AboutExpander.Description = Loc.T("Watches the battery of your Pulsar mouse and warns you before it runs out.");
        VersionText.Text = string.Format(CultureInfo.CurrentCulture, Loc.T("Version {0}"), GetAppVersion());
        GitHubCard.Header = Loc.T("Project on GitHub");
        GitHubCard.Description = Loc.T("New versions and source code.") + " \u00A9 2026 darthsoup, Elehiggle";
        SupportedMiceCard.Header = Loc.T("Supported mice");
        ReportProblemCard.Header = Loc.T("Report a problem");
        DataFolderCard.Header = Loc.T("Open data folder");
        DataFolderCard.Description = Loc.T("Contains your settings and the battery history.");
    }

    private void LabelTaskbarDisplay(int display, TaskbarStripPlace place) =>
        Label(TaskbarDisplayCard, TaskbarDisplayPicker, Loc.T("Battery level on the taskbar"), (display, place) switch
        {
            (0, _) => Loc.T("The icon next to the clock shows the app logo. Point to it for the battery level."),
            // Also true for the strip until the taskbar has answered.
            (1, _) or (_, TaskbarStripPlace.Unknown) => Loc.T("Shown in the icon next to the clock. Hidden? Drag it out from behind the arrow."),
            (_, TaskbarStripPlace.NoRoom) => Loc.T("No free space found on the taskbar. The icon shows the percentage."),
            (_, TaskbarStripPlace.AtSide) => Loc.T("Not possible with the taskbar at the side. The icon shows the percentage."),
            _ => Loc.T("Shown on the taskbar. Click it to see more, double-click it to open the app."),
        });

    private static void Label(SettingsCard card, FrameworkElement input, string header, string description, string? unit = null)
    {
        card.Header = header;
        card.Description = description;
        if (input is ToggleSwitch toggle)
        {
            LabelToggle(toggle, header, description);
            return;
        }

        AutomationProperties.SetName(input, unit is null ? header : $"{header} ({unit})");
        AutomationProperties.SetHelpText(input, description);
    }

    private static void LabelToggle(ToggleSwitch toggle, string name, string description)
    {
        toggle.OnContent = Loc.T("On");
        toggle.OffContent = Loc.T("Off");
        AutomationProperties.SetName(toggle, name);
        AutomationProperties.SetHelpText(toggle, description);
    }

    /// <summary>Clicking empty space leaves the number box and commits the edit.</summary>
    private void RootGrid_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        for (var node = e.OriginalSource as DependencyObject; node is not null && node != RootGrid; node = VisualTreeHelper.GetParent(node))
        {
            if (node is Control { IsTabStop: true })
            {
                return;
            }
        }

        // The page can hold the focus, but must not be an extra stop for everyone who tabs through it.
        RootScrollViewer.IsTabStop = true;
        e.Handled = RootScrollViewer.Focus(FocusState.Programmatic);
    }

    private void RootScrollViewer_LostFocus(object sender, RoutedEventArgs e) => RootScrollViewer.IsTabStop =
        XamlRoot is not null && ReferenceEquals(FocusManager.GetFocusedElement(XamlRoot), RootScrollViewer);

    // A path on a sleeping network drive can block for seconds, so the check leaves the UI thread.
    private async void UpdateAlertSound(MainViewModel viewModel)
    {
        var path = viewModel.LowBatterySoundPath;
        ResetSoundButton.IsEnabled = path is not null;
        var isAvailable = path is null || await Task.Run(() => CanPlayAsync(path));
        if (path != viewModel.LowBatterySoundPath)
        {
            return;
        }

        var name = path is null ? Loc.T("Default (Windows alarm sound)") : Path.GetFileName(path);
        AlertSoundText.Text = isAvailable
            ? name
            : string.Format(CultureInfo.CurrentCulture, Loc.T("{0} cannot be played. The Windows alarm sound plays instead."), name);
        ToolTipService.SetToolTip(AlertSoundText, path);
        AutomationProperties.SetHelpText(ChooseSoundButton, AlertSoundText.Text);
    }

    private static async Task<bool> CanPlayAsync(string path)
    {
        try
        {
            using var source = MediaSource.CreateFromUri(new Uri(path));
            await source.OpenAsync();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async void ChooseSound_Click(object sender, RoutedEventArgs e)
    {
        if (_isChoosingSound || _isUpdatingSettings || ViewModel is not { } viewModel || App.MainWindow is not { } window)
        {
            return;
        }

        _isChoosingSound = true;
        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.MusicLibrary
            };
            picker.FileTypeFilter.Add(".mp3");
            picker.FileTypeFilter.Add(".wav");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));

            var file = await picker.PickSingleFileAsync();
            if (file is not null && IsLoaded && ReferenceEquals(ViewModel, viewModel))
            {
                viewModel.LowBatterySoundPath = file.Path;
            }
        }
        catch (Exception ex)
        {
            Log.Error(nameof(SettingsPage), ex);
        }
        finally
        {
            _isChoosingSound = false;
        }
    }

    private void ResetSound_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            // The reset button disables itself, which would drop keyboard focus.
            ChooseSoundButton.Focus(FocusState.Programmatic);
            viewModel.LowBatterySoundPath = null;
        }
    }

    private void UpdateNotificationsBlockedHint()
    {
        if (NotificationHelper.AreNotificationsBlocked)
        {
            NotificationsBlockedInfoBar.Title = Loc.T("Windows blocks notifications from this app");
            NotificationsBlockedInfoBar.Message = ViewModel?.EnableBeeps == true
                ? Loc.T("Only the alarm sound can warn you about a low battery.")
                : Loc.T("Nothing warns you about a low battery.");
            NotificationsBlockedInfoBar.IsOpen = true;
            return;
        }

        if (NotificationsBlockedInfoBar.IsOpen)
        {
            // An earlier test result says that Windows blocks notifications, which is no longer true.
            CloseMessage(NotificationsBlockedInfoBar);
            CloseMessage(TestResultInfoBar);
        }
    }

    private void CloseMessage(InfoBar infoBar)
    {
        if (!infoBar.IsOpen)
        {
            return;
        }

        // Hiding the focused button moves focus to a number box, where the next key press changes the setting.
        for (var node = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node == infoBar)
            {
                SendTestWarningButton.Focus(FocusState.Programmatic);
                break;
            }
        }

        infoBar.IsOpen = false;
    }

    private void OpenNotificationSettings_Click(object sender, RoutedEventArgs e) => OpenUri("ms-settings:notifications");

    private void SendTestWarning_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } viewModel)
        {
            return;
        }

        // The button shows "Stop alarm" at this moment.
        if (_isSoundPlaying)
        {
            NotificationHelper.StopLowBatterySound();
            UpdateTestWarningButton();
            return;
        }

        CloseMessage(TestResultInfoBar);
        var threshold = viewModel.AlertThresholdUnlockedPercent;
        NotificationHelper.NotifyLowBattery(threshold, threshold, mouse: null, isTest: true);
        UpdateNotificationsBlockedHint();
        UpdateTestWarningButton();
        ShowTestResult(viewModel);
    }

    private void ShowTestResult(MainViewModel viewModel)
    {
        _shownTestResult = NotificationHelper.TestResult;
        var isToastShown = _shownTestResult.IsToastShown;
        var silence = viewModel.EnableBeeps ? Loc.T("No alarm sound is available.") : Loc.T("The alarm sound is off.");
        var (severity, message) = _shownTestResult switch
        {
            (true, AlarmProgress.None or AlarmProgress.Failed) when viewModel.EnableBeeps => (InfoBarSeverity.Warning, silence),
            (true, _) => (InfoBarSeverity.Success, Loc.T("Nothing on the screen? Turn off \"Do not disturb\" in Windows.")),
            (false, AlarmProgress.Starting) => (InfoBarSeverity.Informational, Loc.T("Starting the alarm sound...")),
            (false, AlarmProgress.Heard) => (InfoBarSeverity.Warning, Loc.T("Only the alarm sound got through.")),
            _ => (InfoBarSeverity.Error, silence),
        };
        if (TestResultInfoBar.IsOpen && TestResultInfoBar.Severity == severity && TestResultInfoBar.Message == message)
        {
            return;
        }

        ShowMessage(TestResultInfoBar, severity, isToastShown ? Loc.T("Test warning sent")
            : NotificationHelper.AreNotificationsBlocked ? Loc.T("Windows blocked the notification")
            : Loc.T("The test warning could not be sent"), message);
    }

    /// <summary>Whether an output really plays the alarm turns out only after the click, so the open result follows it.</summary>
    private void UpdateTestResult()
    {
        var result = NotificationHelper.TestResult;
        if (!TestResultInfoBar.IsOpen || result == _shownTestResult || ViewModel is not { } viewModel)
        {
            return;
        }

        if (result.Alarm != AlarmProgress.None)
        {
            ShowTestResult(viewModel);
        }
        else if (_shownTestResult.Alarm == AlarmProgress.Starting)
        {
            // Stopped before anybody could hear it.
            CloseMessage(TestResultInfoBar);
        }
    }

    // One button for both actions: nothing moves and focus stays put when the sound ends.
    private void UpdateTestWarningButton()
    {
        var wasSoundPlaying = _isSoundPlaying;
        _isSoundPlaying = NotificationHelper.IsLowBatterySoundPlaying;
        if (_isSoundPlaying)
        {
            _soundTimer.Start();
        }
        else if (!wasSoundPlaying)
        {
            // Not at once: the toast that replaces a failed alarm comes a moment after its end.
            _soundTimer.Stop();
        }

        var text = _isSoundPlaying ? Loc.T("Stop alarm") : Loc.T("Send test warning");
        if (!text.Equals(SendTestWarningButton.Content))
        {
            SendTestWarningButton.MinWidth = SendTestWarningButton.ActualWidth;
            SendTestWarningButton.Content = text;
            AutomationProperties.SetName(SendTestWarningButton, text);
        }

        UpdateTestResult();
    }

    private void TestResultInfoBar_CloseButtonClick(InfoBar sender, object args)
        => SendTestWarningButton.Focus(FocusState.Programmatic);

    private void StartupInfoBar_CloseButtonClick(InfoBar sender, object args)
        => StartWithWindowsToggle.Focus(FocusState.Programmatic);

    private async void StartWithWindowsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingStartWithWindowsToggle || _isChangingAutostart || ViewModel is not { } viewModel)
        {
            return;
        }

        _isChangingAutostart = true;
        StartupInfoBar.IsOpen = false;
        try
        {
            await ChangeStartWithWindowsAsync(viewModel, StartWithWindowsToggle.IsOn);
        }
        catch (Exception ex)
        {
            Log.Error(nameof(SettingsPage), ex);
            ShowStartWithWindowsFailed(Loc.T("Try again later."));
        }
        finally
        {
            // Also undoes clicks made while the change was running.
            ApplyStartWithWindowsToggleState(viewModel.StartWithWindows);
            _isChangingAutostart = false;
        }
    }

    private async Task ChangeStartWithWindowsAsync(MainViewModel viewModel, bool isWanted)
    {
        if (isWanted == viewModel.StartWithWindows)
        {
            return;
        }

        if (isWanted && !SelfInstallService.IsCurrentExecutableBundled())
        {
            ShowMessage(StartupInfoBar, InfoBarSeverity.Informational, Loc.T("Not available in this build"),
                Loc.T("Download the released version from GitHub to start Pulsar Battery with Windows."));
            return;
        }

        if (isWanted && !SelfInstallService.IsRunningFromInstallDirectory())
        {
            if (SelfInstallService.DescribeDowngrade() is { } downgrade)
            {
                ShowMessage(StartupInfoBar, InfoBarSeverity.Warning, Loc.T("A newer version is installed"), downgrade);
                return;
            }

            if (!await ConfirmInstallationAsync() || !IsLoaded || !ReferenceEquals(ViewModel, viewModel))
            {
                return;
            }

            ShowMessage(StartupInfoBar, InfoBarSeverity.Informational, Loc.T("Installing..."), Loc.T("Pulsar Battery restarts in a moment."));
            var result = await Task.Run(SelfInstallService.InstallCurrentBuildAndEnableAutostart);
            if (!result.Success)
            {
                ShowMessage(StartupInfoBar, InfoBarSeverity.Error, Loc.T("Installation failed"),
                    result.ErrorMessage ?? Loc.T("Try again later."));
                return;
            }

            if (result.RequiresRestart)
            {
                App.ExitApplication();
                return;
            }

            StartupInfoBar.IsOpen = false;
        }

        // The setter falls back to the real state when Windows rejects the change.
        viewModel.StartWithWindows = isWanted;
        if (viewModel.StartWithWindows != isWanted)
        {
            ShowStartWithWindowsFailed(Loc.T("Windows rejected it. Security software or a company policy may be the reason."));
        }
    }

    private void ShowStartWithWindowsFailed(string reason) =>
        ShowMessage(StartupInfoBar, InfoBarSeverity.Error, Loc.T("The setting could not be changed"), reason);

    private async Task<bool> ConfirmInstallationAsync()
    {
        var source = SelfInstallService.GetCurrentExecutablePath() ?? "PulsarBattery.exe";
        var target = SelfInstallService.GetInstalledExecutablePath();
        // Whoever deletes the installed version to go back to an older one leaves its startup entry behind.
        var current = StartupRegistrationService.TryGetRegistrationState(out var startup) && startup.IsEnabled &&
            File.Exists(startup.ExecutablePath) ? startup.ExecutablePath : null;
        var isUpdate = SelfInstallService.IsInstalledCopy(current);

        var (title, message, action) = current is null
            ? (Loc.T("Install Pulsar Battery?"),
                Loc.T("To start with Windows, the app needs a permanent place on your PC. It moves there and restarts."),
                Loc.T("Install"))
            : isUpdate
                ? (Loc.T("Update the installed version?"),
                    Loc.T("An installed version already starts with Windows. This one replaces it and restarts."),
                    Loc.T("Update"))
                : (Loc.T("Replace the current startup version?"),
                    Loc.T("Windows already starts another copy of Pulsar Battery. This one takes its place, moves to a permanent folder and restarts."),
                    Loc.T("Replace"));

        var content = new StackPanel { Spacing = 16 };
        content.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        if (current is not null && !isUpdate)
        {
            content.Children.Add(CreatePathFact(Loc.T("Current startup version"), current));
        }

        content.Children.Add(CreatePathFact(Loc.T("Moves from"), source));
        content.Children.Add(CreatePathFact(Loc.T("Moves to"), target));

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            // Dialogs open outside the page and would otherwise ignore the chosen app theme.
            RequestedTheme = ActualTheme,
            Title = title,
            Content = content,
            PrimaryButtonText = action,
            CloseButtonText = Loc.T("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
        };

        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private static StackPanel CreatePathFact(string label, string path)
    {
        var fact = new StackPanel { Spacing = 2 };
        fact.Children.Add(new TextBlock { Text = label, Style = (Style)Application.Current.Resources["DetailLabelStyle"] });
        fact.Children.Add(new TextBlock { Text = path, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        return fact;
    }

    private void ApplyStartWithWindowsToggleState(bool value)
    {
        // Save/restore rather than clear: this runs while the page-level latch may already be
        // armed (during Loaded, or after Unloaded), and must not disarm it.
        var wasUpdating = _isUpdatingStartWithWindowsToggle;
        _isUpdatingStartWithWindowsToggle = true;
        try
        {
            StartWithWindowsToggle.IsOn = value;
        }
        finally
        {
            _isUpdatingStartWithWindowsToggle = wasUpdating;
        }
    }

    private void ShowMessage(InfoBar infoBar, InfoBarSeverity severity, string title, string message)
    {
        if (!IsLoaded)
        {
            return;
        }

        // Reopening makes screen readers announce a repeated result.
        infoBar.IsOpen = false;
        infoBar.Severity = severity;
        infoBar.Title = title;
        infoBar.Message = message;
        infoBar.IsOpen = true;
        BringIntoView(infoBar);
    }

    private static void BringIntoView(InfoBar infoBar)
    {
        // A bar that was collapsed until now has no size to scroll to yet.
        infoBar.UpdateLayout();
        infoBar.StartBringIntoView(new BringIntoViewOptions
        {
            TargetRect = new Rect(0, 0, infoBar.ActualWidth, infoBar.ActualHeight + 24),
        });
    }

    // The toolkit hardcodes this tooltip in English, and a chevron explains itself.
    private static void RemoveChevronTooltip(DependencyObject node)
    {
        if (node is ContentControl { Name: "ExpandCollapseChevronBorder" } chevron)
        {
            ToolTipService.SetToolTip(chevron, null);
            return;
        }

        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            RemoveChevronTooltip(VisualTreeHelper.GetChild(node, i));
        }
    }

    private void LinkCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string uri })
        {
            OpenUri(uri);
        }
    }

    private static async void OpenUri(string uri)
    {
        try
        {
            if (!await Launcher.LaunchUriAsync(new Uri(uri)))
            {
                Log.Warn(nameof(SettingsPage), $"Windows did not open {uri}");
            }
        }
        catch (Exception ex)
        {
            Log.Error(nameof(SettingsPage), ex);
        }
    }

    private void DataFolderCard_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PulsarBattery");
            Directory.CreateDirectory(folder);
            using var process = Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error(nameof(SettingsPage), ex);
        }
    }
}
