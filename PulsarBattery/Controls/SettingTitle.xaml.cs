using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using PulsarBattery.Tools;
using PulsarBattery.ViewModels;
using System;
using System.Globalization;
using System.Numerics;

namespace PulsarBattery.Controls;

/// <summary>The name of a mouse setting, followed by quiet feedback while and after it is written to the mouse.</summary>
public sealed partial class SettingTitle : UserControl
{
    // Most writes are done sooner; a spinner for each of them would only flicker.
    private static readonly TimeSpan RingDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan MarkDuration = TimeSpan.FromSeconds(2);

    private readonly DispatcherTimer _timer = new();
    private SettingWriteStep _step = SettingWriteStep.Failed;

    public SettingTitle()
    {
        InitializeComponent();
        _timer.Tick += Timer_Tick;
        Unloaded += (_, _) =>
        {
            _timer.Stop();
            WritingRing.IsActive = false;
        };
    }

    public string Text
    {
        get => Label.Text;
        set => Label.Text = value;
    }

    public void Show(SettingWriteStep step)
    {
        _step = step;
        _timer.Stop();
        WritingRing.IsActive = false;
        SavedMark.OpacityTransition = Motion.IsEnabled
            ? new ScalarTransition { Duration = TimeSpan.FromMilliseconds(step == SettingWriteStep.Saved ? 120 : 400) }
            : null;
        SavedMark.Opacity = step == SettingWriteStep.Saved ? 1 : 0;
        SavedMark.ScaleTransition = Motion.IsEnabled ? new Vector3Transition { Duration = TimeSpan.FromMilliseconds(250) } : null;
        SavedMark.Scale = step == SettingWriteStep.Saved ? Vector3.One : new Vector3(0.4f, 0.4f, 1);
        if (step is SettingWriteStep.Started or SettingWriteStep.Saved)
        {
            _timer.Interval = step == SettingWriteStep.Started ? RingDelay : MarkDuration;
            _timer.Start();
        }

        if (step == SettingWriteStep.Saved)
        {
            FrameworkElementAutomationPeer.FromElement(Label)?.RaiseNotificationEvent(
                AutomationNotificationKind.ActionCompleted,
                AutomationNotificationProcessing.CurrentThenMostRecent,
                string.Format(CultureInfo.CurrentCulture, Loc.T("{0} saved"), Text),
                nameof(SettingTitle));
        }
    }

    private void Timer_Tick(object? sender, object e)
    {
        if (_step == SettingWriteStep.Started)
        {
            _timer.Stop();
            WritingRing.IsActive = true;
        }
        else
        {
            Show(SettingWriteStep.Failed);
        }
    }
}
