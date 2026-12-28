using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PulsarBattery.Tools;
using System;

namespace PulsarBattery.Controls;

/// <summary>Placeholder while the mouse settings are read; it stays invisible for reads that are done quickly.</summary>
public sealed partial class SettingsSkeleton : UserControl
{
    private readonly DispatcherTimer _delay = new() { Interval = TimeSpan.FromMilliseconds(300) };

    public SettingsSkeleton()
    {
        InitializeComponent();
        Visibility = Visibility.Collapsed;
        _delay.Tick += Delay_Tick;
        Unloaded += (_, _) => IsWaiting = false;
    }

    public bool IsWaiting
    {
        get;
        set
        {
            if (field == value)
            {
                return;
            }

            field = value;
            if (value)
            {
                _delay.Start();
            }
            else
            {
                _delay.Stop();
                Breathing.Stop();
                Visibility = Visibility.Collapsed;
            }
        }
    }

    private void Delay_Tick(object? sender, object e)
    {
        _delay.Stop();
        Visibility = Visibility.Visible;
        if (Motion.IsEnabled)
        {
            Breathing.Begin();
        }
    }
}
