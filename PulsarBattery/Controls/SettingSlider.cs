using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using System;

namespace PulsarBattery.Controls;

/// <summary>A slider that reports a choice only when the user lets go, since every choice is written to the mouse.</summary>
public sealed partial class SettingSlider : Slider
{
    private bool _isShowing;
    private bool _hasDraggedValue;
    private bool _isDragDiscarded;

    public SettingSlider()
    {
        // A slider that is locked in the middle of a drag never hears about the end of it.
        IsEnabledChanged += (_, _) => IsDragging = _hasDraggedValue = false;
    }

    /// <summary>Raised with the final value of a drag or click, and for every step with the keyboard.</summary>
    public event EventHandler<double>? ValueRequested;

    /// <summary>Raised after every drag, so the owner can show what <see cref="Show"/> ignored in the meantime.</summary>
    public event EventHandler? DragEnded;

    public bool IsDragging { get; private set; }

    /// <summary>Lets the user finish a drag without reporting its value, because what it was meant for is gone.</summary>
    public void DiscardDrag() => _isDragDiscarded = IsDragging;

    /// <summary>Moves the thumb without reporting it; a drag of the user goes first.</summary>
    public void Show(double value)
    {
        if (IsDragging)
        {
            return;
        }

        _isShowing = true;
        Value = value;
        _isShowing = false;
    }

    // Hooked up before the slider does the same: its own handler moves the thumb as soon as the track is pressed.
    protected override void OnApplyTemplate()
    {
        if (GetTemplateChild("SliderContainer") is UIElement container)
        {
            container.AddHandler(PointerPressedEvent, new PointerEventHandler(Container_PointerPressed), handledEventsToo: true);
            container.AddHandler(PointerReleasedEvent, new PointerEventHandler(Container_PointerReleased), handledEventsToo: true);
            container.AddHandler(PointerCanceledEvent, new PointerEventHandler(Container_PointerReleased), handledEventsToo: true);
            container.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(Container_PointerReleased), handledEventsToo: true);
        }

        base.OnApplyTemplate();
    }

    private void Container_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        IsDragging = e.GetCurrentPoint(null).Properties.IsLeftButtonPressed;
        _isDragDiscarded = false;
    }

    private void Container_PointerReleased(object sender, PointerRoutedEventArgs e) => FinishDrag();

    protected override void OnValueChanged(double oldValue, double newValue)
    {
        base.OnValueChanged(oldValue, newValue);
        if (_isShowing)
        {
            return;
        }

        if (IsDragging)
        {
            _hasDraggedValue = true;
        }
        else
        {
            ValueRequested?.Invoke(this, newValue);
        }
    }

    private void FinishDrag()
    {
        if (!IsDragging)
        {
            return;
        }

        IsDragging = false;
        if (_hasDraggedValue)
        {
            _hasDraggedValue = false;
            if (!_isDragDiscarded)
            {
                ValueRequested?.Invoke(this, Value);
            }
        }

        DragEnded?.Invoke(this, EventArgs.Empty);
    }
}
