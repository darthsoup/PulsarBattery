using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using PulsarBattery.Controls;
using PulsarBattery.Device;
using PulsarBattery.Insights;
using PulsarBattery.Services;
using PulsarBattery.Tools;
using PulsarBattery.ViewModels;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Windows.Foundation;

namespace PulsarBattery.Pages;

public sealed partial class MouseSettingsPage : Page
{
    private readonly List<Row> _rows = [];
    private readonly Tween _noticeReveal;
    private MainViewModel? _viewModel;
    private MouseSettingsState? _shownState;
    private DeviceTarget? _shownTarget;
    private (Control Control, FocusState State)? _parkedFocus;

    // Templating, range updates and teardown can raise input events without a user edit.
    private bool _isUpdating = true;

    public MouseSettingsPage()
    {
        InitializeComponent();
        _noticeReveal = new Tween(1, RevealNotice);
        FadeOutNotice();
        ApplyLocalization();
        Loaded += MouseSettingsPage_Loaded;
        Unloaded += MouseSettingsPage_Unloaded;
    }

    private void MouseSettingsPage_Loaded(object sender, RoutedEventArgs e)
    {
        Unsubscribe();
        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        _viewModel = viewModel;
        viewModel.PropertyChanged += ViewModel_PropertyChanged;
        viewModel.SettingWriteChanged += ViewModel_SettingWriteChanged;
        viewModel.SetMouseSettingsPageActive(true);
        ApplyLayout();
        ApplyState();
        Motion.FadeInWhenShown(StateCard, SettingsPanel);
        _isUpdating = false;
        _ = viewModel.RefreshDeviceSettingsAsync();
    }

    private void MouseSettingsPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _isUpdating = true;
        RefreshProgress.IsActive = false;
        _noticeReveal.JumpTo(1);
        Unsubscribe();
    }

    // The view model outlives this page (rebuilt on every navigation), so unhooking here prevents leaks.
    private void Unsubscribe()
    {
        if (_viewModel is { } viewModel)
        {
            viewModel.PropertyChanged -= ViewModel_PropertyChanged;
            viewModel.SettingWriteChanged -= ViewModel_SettingWriteChanged;
            viewModel.SetMouseSettingsPageActive(false);
            _viewModel = null;
        }
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.MouseSettingsState):
            case nameof(MainViewModel.SettingsCapabilities):
            case nameof(MainViewModel.MouseSettings):
            case nameof(MainViewModel.DeviceImage):
                ApplyState();
                break;
            case nameof(MainViewModel.ModelName):
            case nameof(MainViewModel.ConnectionStatusText):
            case nameof(MainViewModel.HasInitialData):
                ApplyDevice();
                break;
            case nameof(MainViewModel.MouseSettingsError):
            case nameof(MainViewModel.HasUnansweredSettingsRead):
                ApplyNotice();
                break;
        }
    }

    private void ViewModel_SettingWriteChanged(object? sender, SettingWrite write)
    {
        if (write.Field is DeviceSettingField.Dpi or DeviceSettingField.DpiStage)
        {
            Dpi.ShowWrite(write);
        }
        else
        {
            _rows.Find(row => row.Field == write.Field)?.Title.Show(write.Step);
        }

        if (write.Step == SettingWriteStep.Failed)
        {
            RevealAboveNotice(write.Field);
        }
    }

    private void ApplyState()
    {
        if (_viewModel is not { } viewModel)
        {
            return;
        }

        var wasUpdating = _isUpdating;
        _isUpdating = true;
        try
        {
            if (viewModel.MouseSettingsTarget != _shownTarget)
            {
                DiscardInput();
                _shownTarget = viewModel.MouseSettingsTarget;
            }

            var state = viewModel.MouseSettingsState;
            var hasValues = state is MouseSettingsState.Ready or MouseSettingsState.LastKnown;
            if (state != _shownState)
            {
                ParkFocus();
                _shownState = state;
            }

            Skeleton.IsWaiting = state == MouseSettingsState.Reading;
            SettingsPanel.Visibility = ToVisibility(hasValues);
            StateCard.Visibility = ToVisibility(!hasValues && state != MouseSettingsState.Reading);
            ApplyDevice();
            if (hasValues)
            {
                ApplySettings(viewModel, viewModel.MouseSettings!, viewModel.SettingsCapabilities!);
            }
            else
            {
                ApplyStateCard(state);
            }

            ApplyNotice();
            RestoreFocus();
        }
        finally
        {
            _isUpdating = wasUpdating;
        }
    }

    /// <summary>What the user is just choosing was meant for the mouse on screen, not for the one that takes its place.</summary>
    private void DiscardInput()
    {
        Dpi.DiscardInput();
        DebounceSlider.DiscardDrag();
        PollingRatePicker.CancelChoice();
        LodPicker.CancelChoice();
        SleepPicker.CancelChoice();
    }

    private void ApplySettings(MainViewModel viewModel, DeviceSettings settings, DeviceSettingsCapabilities capabilities)
    {
        foreach (var row in _rows)
        {
            row.Card.Visibility = ToVisibility(capabilities.CanRead(row.Field) && row.HasValue(settings));
            row.Editor.IsEnabled = viewModel.CanWrite(row.Field);
        }

        PerformanceSection.Visibility = SectionVisibility(PollingRateCard, DebounceCard);
        SensorSection.Visibility = SectionVisibility(LodCard, MotionSyncCard, AngleSnapCard, RippleControlCard);
        PowerSection.Visibility = SectionVisibility(SleepCard);

        DpiCard.Visibility = ToVisibility(settings.Dpi is not null || settings.DpiStage is not null);
        Dpi.Show(
            settings,
            capabilities,
            viewModel.CanWrite(DeviceSettingField.Dpi),
            viewModel.CanWrite(DeviceSettingField.DpiStage));

        var reported = viewModel.ReportedMouseSettings!;
        ShowChoice(PollingRatePicker, capabilities.PollingRatesHz, reported.PollingRateHz, settings.PollingRateHz,
            hz => new SegmentOption(hz, hz.ToString(CultureInfo.CurrentCulture), $"{hz} Hz"));
        ShowChoice(LodPicker, capabilities.LodValuesMm10, reported.LodMm10, settings.LodMm10,
            tenths => new SegmentOption(tenths, SettingText.Millimeters(tenths)));
        ShowChoice(SleepPicker, capabilities.SleepValuesSeconds, reported.SleepSeconds, settings.SleepSeconds,
            seconds => new SegmentOption(seconds, SettingText.Duration(seconds)));

        DebounceSlider.Minimum = capabilities.DebounceMinimumMs;
        DebounceSlider.Maximum = Math.Max(capabilities.DebounceMaximumMs, settings.DebounceMs ?? 0);
        DebounceSlider.Show(settings.DebounceMs ?? 0);
        MotionSyncToggle.IsOn = settings.MotionSync == true;
        AngleSnapToggle.IsOn = settings.AngleSnap == true;
        RippleControlToggle.IsOn = settings.RippleControl == true;
        ApplyModelNotice(capabilities);
    }

    /// <summary>
    /// Offers what the mouse supports plus the value it has, which another tool may have set to anything.
    /// That one stays a choice until a new value has arrived, since the mouse does not take it back afterwards.
    /// </summary>
    private static void ShowChoice(
        SegmentedPicker picker, IReadOnlyList<int> options, int? reported, int? shown, Func<int, SegmentOption> describe)
    {
        int?[] current = [reported, shown];
        picker.SetOptions([.. options.Union(current.OfType<int>()).Order().Select(describe)]);
        picker.SelectedValue = shown;
    }

    private void ApplyModelNotice(DeviceSettingsCapabilities capabilities)
    {
        var isReadOnly = capabilities.Writable == DeviceSettingField.None;
        var isUntested = !isReadOnly
            && capabilities.WriteTrust == DeviceSettingsWriteTrust.VendorDerived
            && AppSettingsService.Current.UntestedNoticeClosedFor != _viewModel!.ModelName;
        ModelNotice.IsClosable = isUntested;
        ModelNotice.Title = Loc.T(isReadOnly ? "View only" : "Not tested with this model yet");
        ModelNotice.Message = isReadOnly
            ? Loc.T("Pulsar Battery can show the settings of this mouse, but not change them yet.")
            : Loc.T(capabilities.HasPersistentBackup
                ? "Changing settings should work. The current settings are saved before the first change, and a change that fails is undone."
                : "Changing settings should work. Every change is checked, and undone if it fails.");
        ModelNotice.IsOpen = isReadOnly || isUntested;
        ModelNotice.Visibility = ToVisibility(ModelNotice.IsOpen);
    }

    private void ModelNotice_CloseButtonClick(InfoBar sender, object args)
    {
        FocusPage();
        AppSettingsService.Update(settings => settings with { UntestedNoticeClosedFor = _viewModel!.ModelName });
        ApplyState();
    }

    private void ApplyStateCard(MouseSettingsState state)
    {
        var model = _viewModel?.HasInitialData == true ? _viewModel.ModelName : null;
        (StateTitle.Text, StateText.Text, StateButton.Content) = state switch
        {
            MouseSettingsState.NoMouse when model is not null => (
                Format("{0} is asleep or out of range", model),
                Loc.T("Move the mouse to wake it up. If nothing happens, switch it on, check the receiver or connect the USB cable.") + " "
                    + Loc.T("Its settings appear here as soon as it answers."),
                Loc.T("Search again")),
            MouseSettingsState.Unreadable => (
                Loc.T("The settings could not be read"),
                Loc.T("The mouse is connected but did not answer. Move it to wake it up, close other mouse software, then try again."),
                Loc.T("Try again")),
            MouseSettingsState.Unsupported => (
                Loc.T("This mouse has no settings here yet"),
                Loc.T("Pulsar Battery can show its battery level, but does not know how to read its settings."),
                null),
            _ => (
                Loc.T("No Pulsar mouse found"),
                Loc.T("Switch the mouse on and move it once.") + " "
                    + Loc.T("Check that the receiver is plugged in, or connect the USB cable."),
                Loc.T("Search again")),
        };
        StatePicture.ImageSource = model is null ? null : _viewModel!.DeviceImage;
        StateIcon.Visibility = ToVisibility(StatePicture.ImageSource is null);
        StateButton.Visibility = ToVisibility(state != MouseSettingsState.Unsupported);
        SupportedMiceLink.Visibility = ToVisibility(state == MouseSettingsState.Unsupported || model is null);
    }

    // The toolkit's own triggers throw when a visual state sets ContentAlignment, so code does it.
    private void ApplyLayout()
    {
        var isWide = LayoutStates.CurrentState == WideLayout;
        PollingRateCard.ContentAlignment = isWide ? ContentAlignment.Right : ContentAlignment.Vertical;
        SleepCard.ContentAlignment = isWide ? ContentAlignment.Right : ContentAlignment.Vertical;
        LodCard.ContentAlignment = DebounceCard.ContentAlignment =
            LayoutStates.CurrentState == NarrowLayout ? ContentAlignment.Vertical : ContentAlignment.Right;
    }

    private void LayoutStates_CurrentStateChanged(object sender, VisualStateChangedEventArgs e) => ApplyLayout();

    private void ApplyDevice()
    {
        DeviceText.Text = _viewModel is not { HasInitialData: true } viewModel ? string.Empty
            : viewModel.MouseSettingsState == MouseSettingsState.NoMouse ? viewModel.ModelName
            : $"{viewModel.ModelName} · {viewModel.ConnectionStatusText}";
    }

    /// <summary>One notice at a time: a failed change matters more than the reminder that the mouse sleeps.</summary>
    private void ApplyNotice()
    {
        var error = _viewModel?.MouseSettingsError;
        var isLastKnown = _viewModel?.MouseSettingsState == MouseSettingsState.LastKnown;
        var isUnanswered = _viewModel is { MouseSettingsState: MouseSettingsState.Ready, HasUnansweredSettingsRead: true };
        if (error is null && !isLastKnown && !isUnanswered)
        {
            // The bar inside stays open, or only an empty frame would fade out.
            NoticeHost.Visibility = Visibility.Collapsed;
            NoticeRoom.Height = new GridLength(0);
            return;
        }

        NoticeButton.Visibility = ToVisibility(error is not { CanRetry: false });
        var title = error?.Title ?? string.Empty;
        var message = error?.Message ?? Loc.T(
            !isLastKnown ? "The mouse did not answer, so these are its last known settings. Move it, then try again."
            : _viewModel?.SettingsCapabilities?.Writable == DeviceSettingField.None
                ? "The mouse is asleep or out of range. These are its last known settings."
                : "The mouse is asleep or out of range. Move it to change its settings again.");
        if (NoticeHost.Visibility == Visibility.Visible && Notice.Title == title && Notice.Message == message)
        {
            return;
        }

        Notice.Severity = error is null ? InfoBarSeverity.Informational : InfoBarSeverity.Error;
        Notice.IsClosable = error is not null || !isLastKnown;
        Notice.Title = title;
        Notice.Message = message;
        NoticeButton.Content = Loc.T(isLastKnown && error is null ? "Search again" : "Try again");

        // The bar tells screen readers about its text when it opens, so new text opens it anew.
        Notice.IsOpen = false;
        Notice.IsOpen = true;
        if (NoticeHost.Visibility == Visibility.Collapsed)
        {
            NoticeHost.Visibility = Visibility.Visible;
            _noticeReveal.JumpTo(0);
            _noticeReveal.To(1, TimeSpan.FromMilliseconds(240));
        }
    }

    private void RevealNotice(double progress)
    {
        NoticeHost.Opacity = progress;
        NoticeHost.Translation = new Vector3(0, (float)(16 * (1 - progress)), 32);
    }

    private void FadeOutNotice()
    {
        if (Motion.IsEnabled)
        {
            var fade = CompositionTarget.GetCompositorForCurrentThread().CreateScalarKeyFrameAnimation();
            fade.Target = nameof(Visual.Opacity);
            fade.InsertKeyFrame(0, 1);
            fade.InsertKeyFrame(1, 0);
            fade.Duration = TimeSpan.FromMilliseconds(150);
            ElementCompositionPreview.SetImplicitHideAnimation(NoticeHost, fade);
        }
    }

    private void NoticeHost_SizeChanged(object sender, SizeChangedEventArgs e) => MakeRoomForNotice();

    private void MakeRoomForNotice() => NoticeRoom.Height =
        new GridLength(NoticeHost.Visibility == Visibility.Visible ? NoticeHost.ActualHeight : 0);

    /// <summary>The setting that just jumped back to its old value must not hide behind the notice about it.</summary>
    private void RevealAboveNotice(DeviceSettingField field)
    {
        FrameworkElement card = _rows.Find(row => row.Field == field)?.Card ?? (FrameworkElement)DpiCard;
        UpdateLayout();
        MakeRoomForNotice();
        UpdateLayout();
        var bottom = card.TransformToVisual(PageScroll).TransformPoint(new Point(0, card.ActualHeight)).Y;
        var hidden = bottom - (PageScroll.ActualHeight - NoticeHost.ActualHeight - NoticeHost.Margin.Bottom - 12);
        if (hidden > 0)
        {
            PageScroll.ChangeView(null, PageScroll.VerticalOffset + hidden, null);
        }
    }

    private async void NoticeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel?.MouseSettingsError is null)
        {
            await RefreshAsync();
            return;
        }

        LeaveNotice();
        await ShowProgressAsync(_viewModel.RetryMouseSettingAsync());
    }

    private void Notice_Closing(InfoBar sender, InfoBarClosingEventArgs args)
    {
        if (args.Reason != InfoBarCloseReason.CloseButton)
        {
            return;
        }

        // ApplyNotice closes the bar, or fills it with the next notice that is already waiting.
        args.Cancel = true;
        LeaveNotice();
        _viewModel?.DismissMouseSettingsNotice();
    }

    /// <summary>Returns to the setting the error was about before the bar disappears with the focus in it.</summary>
    private void LeaveNotice()
    {
        // With the pointer a focused number box would only pop its spin buttons open.
        if (_viewModel?.MouseSettingsError is { } error
            && FocusManager.GetFocusedElement(XamlRoot) is Control { FocusState: FocusState.Keyboard }
            && FocusEditor(error.Field))
        {
            return;
        }

        FocusPage();
    }

    private bool FocusEditor(DeviceSettingField field) =>
        field is DeviceSettingField.Dpi or DeviceSettingField.DpiStage ? Dpi.FocusField(field)
        : _rows.Find(row => row.Field == field)?.Editor is { } editor
            && (editor is SegmentedPicker picker ? picker.FocusSelection(FocusState.Keyboard) : editor.Focus(FocusState.Keyboard));

    // Focus in a control that gets disabled or hidden would fall to the title bar; the page keeps it for later.
    private void ParkFocus()
    {
        if (XamlRoot is not null
            && FocusManager.GetFocusedElement(XamlRoot) is Control focused
            && focused != PageScroll
            && focused != RefreshButton
            && IsInside(focused, this))
        {
            // The buttons of a notice or of the state card are gone for good; only a setting comes back.
            _parkedFocus = IsInside(focused, SettingsPanel) ? (focused, focused.FocusState) : null;
            FocusPage();
        }
    }

    // The page can hold the focus, but must not be an extra stop for everyone who tabs through it.
    private bool FocusPage()
    {
        PageScroll.IsTabStop = true;
        return PageScroll.Focus(FocusState.Programmatic);
    }

    private bool IsPageFocused => XamlRoot is not null && ReferenceEquals(FocusManager.GetFocusedElement(XamlRoot), PageScroll);

    private void PageScroll_LostFocus(object sender, RoutedEventArgs e) => PageScroll.IsTabStop = IsPageFocused;

    private void RestoreFocus()
    {
        if (_parkedFocus is not { } parked)
        {
            return;
        }

        if (!IsPageFocused || parked.Control.Focus(parked.State))
        {
            _parkedFocus = null;
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    internal async Task RefreshAsync()
    {
        if (_viewModel is { } viewModel && !RefreshProgress.IsActive)
        {
            await ShowProgressAsync(viewModel.RefreshDeviceSettingsAsync());
        }
    }

    // Only for reads the user asked for: on every routine read the button would just flicker.
    private async Task ShowProgressAsync(Task read)
    {
        RefreshProgress.IsActive = true;
        RefreshIcon.Visibility = Visibility.Collapsed;
        await read;
        RefreshProgress.IsActive = false;
        RefreshIcon.Visibility = Visibility.Visible;
    }

    private void Dpi_DpiRequested(object? sender, DeviceSettings change) => Change(change);

    private void Dpi_StageRequested(object? sender, int stage) => Change(new DeviceSettings(DpiStage: stage));

    private void PollingRatePicker_SelectionRequested(object? sender, int hz) => Change(new DeviceSettings(PollingRateHz: hz));

    private void LodPicker_SelectionRequested(object? sender, int tenths) => Change(new DeviceSettings(LodMm10: tenths));

    private void SleepPicker_SelectionRequested(object? sender, int seconds) => Change(new DeviceSettings(SleepSeconds: seconds));

    private void DebounceSlider_ValueRequested(object? sender, double value) =>
        Change(new DeviceSettings(DebounceMs: (int)Math.Round(value)));

    private void DebounceSlider_DragEnded(object? sender, EventArgs e) => ApplyState();

    private void DebounceSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e) =>
        DebounceText.Text = $"{Math.Round(e.NewValue)} ms";

    private void MotionSyncToggle_Toggled(object sender, RoutedEventArgs e) =>
        Change(new DeviceSettings(MotionSync: MotionSyncToggle.IsOn));

    private void AngleSnapToggle_Toggled(object sender, RoutedEventArgs e) =>
        Change(new DeviceSettings(AngleSnap: AngleSnapToggle.IsOn));

    private void RippleControlToggle_Toggled(object sender, RoutedEventArgs e) =>
        Change(new DeviceSettings(RippleControl: RippleControlToggle.IsOn));

    private void Change(DeviceSettings edit)
    {
        if (!_isUpdating)
        {
            _viewModel?.ChangeMouseSetting(edit);
        }
    }

    // A click beside the controls takes the focus out of a number box, which commits what was typed.
    private void ContentRoot_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        for (var node = e.OriginalSource as DependencyObject; node is not null && node != ContentRoot; node = VisualTreeHelper.GetParent(node))
        {
            if (node is Control { IsTabStop: true })
            {
                return;
            }
        }

        e.Handled = FocusPage();
    }

    private void ApplyLocalization()
    {
        PageTitle.Text = Loc.T("Mouse settings");
        AutomationProperties.SetName(PageScroll, PageTitle.Text);
        var refresh = Loc.T("Refresh mouse settings");
        AutomationProperties.SetName(RefreshButton, refresh);
        ToolTipService.SetToolTip(RefreshButton, $"{refresh} (F5)");
        SupportedMiceLink.Content = Loc.T("Supported mice");

        Describe(PollingRateCard, DeviceSettingField.PollingRate, PollingRatePicker, settings => settings.PollingRateHz is not null,
            "How many times per second (Hz) the mouse reports its position. High rates use more battery and may need the cable or an 8K receiver.");
        Describe(DebounceCard, DeviceSettingField.Debounce, DebounceSlider, settings => settings.DebounceMs is not null,
            "How long the mouse ignores a second click. Raise it if single clicks register twice.");
        Describe(LodCard, DeviceSettingField.Lod, LodPicker, settings => settings.LodMm10 is not null,
            "How far you can lift the mouse before the pointer stops moving.");
        Describe(MotionSyncCard, DeviceSettingField.MotionSync, MotionSyncToggle, settings => settings.MotionSync is not null,
            "Times the sensor to the polling rate, so the pointer moves more evenly.");
        Describe(AngleSnapCard, DeviceSettingField.AngleSnap, AngleSnapToggle, settings => settings.AngleSnap is not null,
            "Turns almost straight movements into straight lines.");
        Describe(RippleControlCard, DeviceSettingField.RippleControl, RippleControlToggle, settings => settings.RippleControl is not null,
            "Smooths out pointer jitter at high DPI values.");
        Describe(SleepCard, DeviceSettingField.Sleep, SleepPicker, settings => settings.SleepSeconds is not null,
            "How long the mouse waits without movement before it sleeps to save battery.");

        foreach (var toggle in new[] { MotionSyncToggle, AngleSnapToggle, RippleControlToggle })
        {
            toggle.OnContent = Loc.T("On");
            toggle.OffContent = Loc.T("Off");
        }
    }

    private void Describe(
        SettingsCard card, DeviceSettingField field, Control editor, Func<DeviceSettings, bool> hasValue, string description)
    {
        var title = new SettingTitle { Text = SettingText.Name(field) };
        var help = Loc.T(description);
        card.Header = title;
        card.Description = help;
        AutomationProperties.SetName(card, title.Text);
        AutomationProperties.SetName(editor, title.Text);
        AutomationProperties.SetHelpText(editor, help);
        _rows.Add(new Row(field, card, editor, title, hasValue));
    }

    private static string Format(string key, object value) => string.Format(CultureInfo.CurrentCulture, Loc.T(key), value);

    private static Visibility ToVisibility(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private static Visibility SectionVisibility(params SettingsCard[] cards) =>
        ToVisibility(cards.Any(card => card.Visibility == Visibility.Visible));

    private static bool IsInside(DependencyObject? node, DependencyObject ancestor)
    {
        while (node is not null && node != ancestor)
        {
            node = VisualTreeHelper.GetParent(node);
        }

        return node is not null;
    }

    private sealed record Row(
        DeviceSettingField Field, SettingsCard Card, Control Editor, SettingTitle Title, Func<DeviceSettings, bool> HasValue);
}
