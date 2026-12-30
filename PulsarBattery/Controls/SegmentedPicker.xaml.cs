using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using PulsarBattery.Tools;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Windows.Foundation;
using Windows.System;

namespace PulsarBattery.Controls;

/// <summary>A choice of a segmented picker; <paramref name="Description"/> is read aloud when the label is terse.</summary>
public sealed record SegmentOption(int Value, string Label, string? Description = null);

/// <summary>
/// A few exclusive choices side by side, with the behavior and accessibility of a radio group.
/// Too many choices, or too little room for their labels, turn it into a drop-down.
/// </summary>
public sealed partial class SegmentedPicker : UserControl
{
    private const int MaximumSegments = 8;

    private readonly string _groupName = Guid.NewGuid().ToString("N");
    private readonly List<RadioButton> _buttons = [];
    private readonly Tween _glide;
    private IReadOnlyList<SegmentOption> _options = [];
    private int? _selectedValue;
    private bool _isUpdating;
    private bool _isListOpen;
    private IReadOnlyList<SegmentOption>? _waitingOptions;
    private (double X, double Width) _thumbFrom;
    private (double X, double Width) _thumbTo;

    public SegmentedPicker()
    {
        InitializeComponent();
        _glide = new Tween(1, ApplyThumb);
        Segments.Arranged += () => MoveThumb(animate: false);
        Segments.PreviewKeyDown += Segments_PreviewKeyDown;
        DropDown.DropDownOpened += (_, _) => _isListOpen = true;
        DropDown.DropDownClosed += DropDown_DropDownClosed;
        IsEnabledChanged += (_, _) => ShowEnabled();
        Loaded += (_, _) => ShowEnabled();
        Unloaded += (_, _) => _glide.JumpTo(1);
    }

    /// <summary>Raised only for choices made by the user, never for assignments to <see cref="SelectedValue"/>.</summary>
    public event EventHandler<int>? SelectionRequested;

    /// <summary>The highlighted choice; null, or a value without a segment, highlights nothing.</summary>
    public int? SelectedValue
    {
        get => _selectedValue;
        set
        {
            if (_selectedValue != value)
            {
                _selectedValue = value;
                ApplySelection(animate: IsLoaded);
            }
        }
    }

    public void SetOptions(IReadOnlyList<SegmentOption> options)
    {
        // WinUI ends the app when the items of an open list change, so new ones wait until it has closed.
        _waitingOptions = _isListOpen ? options : null;
        if (_isListOpen || _options.SequenceEqual(options))
        {
            return;
        }

        var hadFocus = _buttons.Any(button => button.FocusState != FocusState.Unfocused);
        _options = options;
        _buttons.Clear();
        Segments.Children.Clear();
        _isUpdating = true;
        DropDown.Items.Clear();
        foreach (var option in options)
        {
            var button = new RadioButton
            {
                Content = option.Label,
                GroupName = _groupName,
                Style = (Style)Resources["SegmentStyle"],
                Tag = option.Value,
            };
            AutomationProperties.SetName(button, option.Description ?? option.Label);
            AutomationProperties.SetPositionInSet(button, _buttons.Count + 1);
            AutomationProperties.SetSizeOfSet(button, options.Count);
            button.Checked += Segment_Checked;
            Segments.Children.Add(button);
            _buttons.Add(button);
            DropDown.Items.Add(new ComboBoxItem { Content = option.Description ?? option.Label, Tag = option.Value });
        }

        _isUpdating = false;
        InvalidateMeasure();
        ApplySelection(animate: false);
        if (hadFocus)
        {
            FocusSelection(FocusState.Programmatic);
        }
    }

    /// <summary>Ends a press or an open list without a choice, because what it was meant for is gone.</summary>
    public void CancelChoice()
    {
        DropDown.IsDropDownOpen = false;
        _buttons.ForEach(button => button.ReleasePointerCaptures());
    }

    public bool FocusSelection(FocusState state) => DropDown.Visibility == Visibility.Visible
        ? DropDown.Focus(state)
        : _buttons.Find(button => button.IsTabStop)?.Focus(state) == true;

    protected override Size MeasureOverride(Size availableSize)
    {
        // Measured directly, because the track around the segments has no size while the drop-down is shown.
        Segments.Measure(new Size(double.PositiveInfinity, availableSize.Height));
        var narrowestTrack = Segments.NaturalWidth
            + Track.Padding.Left + Track.Padding.Right
            + Track.BorderThickness.Left + Track.BorderThickness.Right;
        ShowAsDropDown(_options.Count > MaximumSegments || narrowestTrack > availableSize.Width + 0.5);
        return base.MeasureOverride(availableSize);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new GroupPeer(this);

    // The change event stays silent for a control that is disabled before it is loaded.
    private void ShowEnabled() => ThumbMark.Opacity = IsEnabled ? 1 : 0;

    private void ShowAsDropDown(bool value)
    {
        if (value == (DropDown.Visibility == Visibility.Visible))
        {
            return;
        }

        var hadFocus = DropDown.FocusState != FocusState.Unfocused
            || _buttons.Exists(button => button.FocusState != FocusState.Unfocused);
        DropDown.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        Track.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(DropDown, AutomationProperties.GetName(this));
        if (hadFocus)
        {
            FocusSelection(FocusState.Programmatic);
        }
    }

    private void Segment_Checked(object sender, RoutedEventArgs e)
    {
        if (!_isUpdating && sender is RadioButton { Tag: int value } button)
        {
            RequestSelection(value);
            button.Focus(FocusState.Pointer);
        }
    }

    private void DropDown_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DropDown.SelectedItem is ComboBoxItem { Tag: int value })
        {
            RequestSelection(value);
        }
    }

    private void DropDown_DropDownClosed(object? sender, object e)
    {
        _isListOpen = false;
        if (_waitingOptions is { } options)
        {
            SetOptions(options);
        }
    }

    // Loose radio buttons are one tab stop each and ignore the arrow keys, unlike a real radio group.
    private void Segments_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var current = _buttons.FindIndex(button => button.IsTabStop);
        var target = e.Key switch
        {
            VirtualKey.Left or VirtualKey.Up => current - 1,
            VirtualKey.Right or VirtualKey.Down => current + 1,
            VirtualKey.Home => 0,
            VirtualKey.End => _buttons.Count - 1,
            _ => -2,
        };
        if (target == -2)
        {
            return;
        }

        e.Handled = true;
        if (target >= 0 && target < _buttons.Count && target != current)
        {
            RequestSelection((int)_buttons[target].Tag);
            FocusSelection(FocusState.Keyboard);
        }
    }

    private void RequestSelection(int value)
    {
        if (_isUpdating || value == _selectedValue)
        {
            return;
        }

        SelectedValue = value;
        SelectionRequested?.Invoke(this, value);
    }

    private void ApplySelection(bool animate)
    {
        _isUpdating = true;
        try
        {
            var selected = _buttons.Find(IsSelected);
            var tabStop = selected ?? _buttons.FirstOrDefault();
            if (tabStop is not null)
            {
                // Set before the others are cleared, so the focus always has a place to stay.
                tabStop.IsTabStop = true;
            }

            var hadFocus = _buttons.Exists(button => button != tabStop && button.FocusState != FocusState.Unfocused);
            if (hadFocus)
            {
                tabStop?.Focus(FocusState.Programmatic);
            }

            foreach (var button in _buttons)
            {
                button.IsChecked = button == selected;
                button.IsTabStop = button == tabStop;
            }

            DropDown.SelectedIndex = selected is null ? -1 : _buttons.IndexOf(selected);
        }
        finally
        {
            _isUpdating = false;
        }

        MoveThumb(animate);
    }

    private bool IsSelected(RadioButton button) => button.Tag is int value && value == _selectedValue;

    private void MoveThumb(bool animate)
    {
        var selected = _buttons.Find(IsSelected);
        var slot = selected is null ? Rect.Empty : LayoutInformation.GetLayoutSlot(selected);
        if (slot.IsEmpty || slot.Width <= 0)
        {
            Thumb.Visibility = Visibility.Collapsed;
            return;
        }

        var target = (slot.X, slot.Width);
        if (target == _thumbTo && Thumb.Visibility == Visibility.Visible)
        {
            return;
        }

        var glides = animate && Thumb.Visibility == Visibility.Visible;
        _thumbFrom = Thumb.Visibility == Visibility.Visible ? (Thumb.Translation.X, Thumb.Width) : target;
        _thumbTo = target;
        Thumb.Visibility = Visibility.Visible;
        _glide.JumpTo(glides ? 0 : 1);
        if (glides)
        {
            _glide.To(1, TimeSpan.FromMilliseconds(220));
        }
    }

    private void ApplyThumb(double progress)
    {
        Thumb.Width = _thumbFrom.Width + ((_thumbTo.Width - _thumbFrom.Width) * progress);
        Thumb.Translation = new Vector3((float)(_thumbFrom.X + ((_thumbTo.X - _thumbFrom.X) * progress)), 0, 0);
    }

    private sealed partial class GroupPeer(SegmentedPicker owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;

        protected override string GetClassNameCore() => nameof(SegmentedPicker);
    }
}
