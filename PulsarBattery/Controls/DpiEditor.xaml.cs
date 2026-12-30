using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using PulsarBattery.Device;
using PulsarBattery.Insights;
using PulsarBattery.Tools;
using PulsarBattery.ViewModels;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Windows.System;

namespace PulsarBattery.Controls;

/// <summary>The DPI value in large, with a scale to drag, common values to pick and a box for an exact one.</summary>
public sealed partial class DpiEditor : UserControl
{
    private readonly Tween _number;
    private DpiScale? _scale;
    private int? _dpi;
    private int? _stage;
    private bool _isTextOutdated;
    private bool _isUpdating;

    public DpiEditor()
    {
        InitializeComponent();
        _number = new Tween(0, ShowNumber);
        ValueTitle.Text = SettingText.Name(DeviceSettingField.Dpi);
        StageTitle.Text = SettingText.Name(DeviceSettingField.DpiStage);
        ExactCaption.Text = Loc.T("Exact value");
        AutomationProperties.SetName(ExactBox, ValueTitle.Text);
        AutomationProperties.SetName(CommonPicker, Loc.T("Common values"));
        AutomationProperties.SetName(StagePicker, StageTitle.Text);
        AutomationProperties.SetHelpText(StagePicker, Loc.T("Each stage keeps its own DPI value."));
        ExactBox.AddHandler(KeyUpEvent, new KeyEventHandler(ExactBox_KeyUp), handledEventsToo: true);
        Unloaded += (_, _) => _number.JumpTo(_number.Target);
    }

    /// <summary>Raised with the value and the stage that was on screen when the user began to choose it.</summary>
    public event EventHandler<DeviceSettings>? DpiRequested;

    public event EventHandler<int>? StageRequested;

    /// <summary>Brings every part in line with the mouse. What the user is typing or dragging stays untouched.</summary>
    public void Show(DeviceSettings settings, DeviceSettingsCapabilities capabilities, bool canWriteDpi, bool canWriteStage)
    {
        _isUpdating = true;
        try
        {
            if (settings.DpiStage != _stage)
            {
                DiscardDpiInput();
                _stage = settings.DpiStage;
            }

            if (_scale?.Ranges.SequenceEqual(capabilities.DpiRanges) != true)
            {
                SetUpScale(capabilities.DpiRanges);
            }

            var hasValue = _scale is not null && capabilities.CanRead(DeviceSettingField.Dpi);
            CurrentValue.Visibility = ExactField.Visibility = ScaleArea.Visibility = hasValue ? Visibility.Visible : Visibility.Collapsed;
            ValueColumn.Width = hasValue ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
            ScaleSlider.IsEnabled = CommonPicker.IsEnabled = canWriteDpi;
            // Until the value of a new stage has arrived, the arrows would count on from the old one.
            ExactBox.IsEnabled = canWriteDpi && settings.Dpi is not null;
            VisualStateManager.GoToState(this, canWriteDpi ? "Editable" : "Fixed", useTransitions: false);
            StageField.Visibility = settings.DpiStage is null ? Visibility.Collapsed : Visibility.Visible;
            StagePicker.SetOptions([.. Enumerable.Range(1, capabilities.DpiStageCount).Select(stage => new SegmentOption(
                stage,
                Label(stage),
                StageName(stage)))]);
            StagePicker.SelectedValue = settings.DpiStage;
            StagePicker.IsEnabled = canWriteStage;
            ValueHint.Text = settings.DpiStage is int active
                ? $"{StageName(active)}. {Loc.T("Each stage keeps its own DPI value.")}"
                : Loc.T("The higher the value, the faster the pointer moves.");
            if (hasValue)
            {
                ShowDpi(settings.Dpi);
            }
        }
        finally
        {
            _isUpdating = false;
        }
    }

    /// <summary>To call when another mouse is about to be shown: what is half chosen was not meant for that one.</summary>
    public void DiscardInput()
    {
        StagePicker.CancelChoice();
        DiscardDpiInput();
    }

    // Typed text stays until it is committed, or the digits still to come would end up in the value of the new stage.
    private void DiscardDpiInput()
    {
        ScaleSlider.DiscardDrag();
        CommonPicker.CancelChoice();
        _isTextOutdated |= IsTyping;
    }

    public void ShowWrite(SettingWrite write) =>
        (write.Field == DeviceSettingField.Dpi ? ValueTitle : StageTitle).Show(write.Step);

    public bool FocusField(DeviceSettingField field) => field == DeviceSettingField.Dpi
        ? ExactBox.Focus(FocusState.Programmatic)
        : StagePicker.FocusSelection(FocusState.Programmatic);

    private void SetUpScale(IReadOnlyList<DeviceValueRange> ranges)
    {
        _scale = ranges.Count > 0 ? new DpiScale(ranges) : null;
        _dpi = null;
        _number.JumpTo(0);
        if (_scale is not null)
        {
            ExactBox.Minimum = _scale.Minimum;
            ExactBox.Maximum = _scale.Maximum;
            ExactBox.SmallChange = _scale.SpinStep;
            ScaleStartText.Text = Label(_scale.ScaleStart);
            ScaleEndText.Text = Label(_scale.Maximum);
            CommonPicker.SetOptions([.. _scale.CommonValues.Select(common => new SegmentOption(common, Label(common), $"{Label(common)} DPI"))]);
        }
    }

    /// <param name="dpi">Null between the switch to another stage and the answer of the mouse about its value.</param>
    private void ShowDpi(int? dpi)
    {
        // The last value stays readable but faded, so the card does not look empty in the meantime.
        foreach (UIElement part in new UIElement[] { NumberText, ScaleArea })
        {
            part.OpacityTransition = Motion.IsEnabled ? new ScalarTransition { Duration = TimeSpan.FromMilliseconds(150) } : null;
            part.Opacity = dpi is null ? 0.4 : 1;
        }

        if (dpi is int value && value != _dpi)
        {
            var glides = _number.Target > 0 && IsLoaded;
            _number.To(value, glides ? TimeSpan.FromMilliseconds(280) : TimeSpan.Zero);
        }
        else
        {
            ShowNumber(_number.Value);
        }

        _dpi = dpi;
        if (!ScaleSlider.IsDragging)
        {
            CommonPicker.SelectedValue = dpi;
            ShowInBox(_number.Target);
        }
    }

    // Runs for every frame of the roll, so number and thumb always arrive together.
    private void ShowNumber(double dpi)
    {
        if (!ScaleSlider.IsDragging)
        {
            NumberText.Text = dpi > 0 ? Label((int)Math.Round(dpi)) : string.Empty;
            ScaleSlider.Show(_scale?.Position((int)Math.Round(dpi)) ?? 0);
        }
    }

    private void ShowInBox(double dpi)
    {
        if (!IsTyping)
        {
            SetBox(dpi);
        }
    }

    private void SetBox(double dpi)
    {
        var wasUpdating = _isUpdating;
        _isUpdating = true;
        ExactBox.Value = dpi > 0 ? dpi : double.NaN;
        _isUpdating = wasUpdating;
        if (_isTextOutdated)
        {
            // A spin button commits the text and steps on from it in one call, and that step must not count either.
            DispatcherQueue.TryEnqueue(() => _isTextOutdated = false);
        }
    }

    // The slider takes no focus, so a number typed before would be committed later and undo the choice made on the scale.
    private void ReplaceInBox(double dpi)
    {
        SetBox(dpi);
        if (IsTyping)
        {
            FindInput(ExactBox)!.Text = ExactBox.Text;
        }
    }

    private bool IsTyping =>
        FindInput(ExactBox) is { } input && input.FocusState != FocusState.Unfocused && input.Text != ExactBox.Text;

    private static TextBox? FindInput(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if ((child as TextBox ?? FindInput(child)) is { } input)
            {
                return input;
            }
        }

        return null;
    }

    private void Request(int dpi)
    {
        if (dpi != _dpi)
        {
            DpiRequested?.Invoke(this, new DeviceSettings(Dpi: dpi, DpiStage: _stage));
        }
    }

    private void ScaleSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (ScaleSlider.IsDragging && _scale is not null)
        {
            var dpi = _scale.At(e.NewValue);
            NumberText.Text = Label(dpi);
            CommonPicker.SelectedValue = dpi;
            ReplaceInBox(dpi);
        }
    }

    private void ScaleSlider_ValueRequested(object? sender, double position)
    {
        if (_scale is not null)
        {
            // Start the glide to the exact place where the user let go, not at the previous value.
            var dpi = _scale.At(position);
            _number.JumpTo(dpi);
            ReplaceInBox(dpi);
            Request(dpi);
        }
    }

    private void ScaleSlider_DragEnded(object? sender, EventArgs e) => ShowDpi(_dpi);

    private void ExactBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_isUpdating || _scale is null)
        {
            return;
        }

        if (double.IsFinite(args.NewValue) && !_isTextOutdated)
        {
            var entered = (int)Math.Round(args.NewValue);
            Request(_scale.Round(entered, _dpi ?? entered));
        }

        // An empty box, a value between two valid ones or one for another stage must not stay on screen.
        SetBox(_number.Target);
    }

    private void ExactBox_LostFocus(object sender, RoutedEventArgs e) => ShowInBox(_number.Target);

    // Escape brings back the last value of the box, which got no updates while the user was typing.
    private void ExactBox_KeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is VirtualKey.Escape or VirtualKey.Enter)
        {
            ShowInBox(_number.Target);
        }
    }

    private void StagePicker_SelectionRequested(object? sender, int stage) => StageRequested?.Invoke(this, stage);

    private void CommonPicker_SelectionRequested(object? sender, int dpi) => Request(dpi);

    private static string StageName(int stage) => string.Format(CultureInfo.CurrentCulture, Loc.T("Stage {0}"), stage);

    private static string Label(int value) => value.ToString(CultureInfo.CurrentCulture);
}
