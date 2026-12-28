using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using System;
using System.Diagnostics;
using Windows.UI.ViewManagement;

namespace PulsarBattery.Tools;

/// <summary>Shared motion rules: every animation in the app asks here whether Windows allows it.</summary>
internal static class Motion
{
    private static UISettings? _settings;

    /// <summary>Mirrors "Animation effects" in the Windows accessibility settings, read live.</summary>
    public static bool IsEnabled
    {
        get
        {
            try
            {
                return (_settings ??= new UISettings()).AnimationsEnabled;
            }
            catch (Exception ex)
            {
                Log.Error(nameof(Motion), ex);
                return false;
            }
        }
    }

    /// <summary>Fades elements in whenever they become visible; call it after the page itself has appeared.</summary>
    public static void FadeInWhenShown(params UIElement[] elements)
    {
        if (!IsEnabled)
        {
            return;
        }

        // Not ElementCompositionPreview.GetElementVisual: it throws for elements with an OpacityTransition.
        var fade = CompositionTarget.GetCompositorForCurrentThread().CreateScalarKeyFrameAnimation();
        fade.Target = nameof(Visual.Opacity);
        fade.InsertKeyFrame(0, 0);
        fade.InsertKeyFrame(1, 1);
        fade.Duration = TimeSpan.FromMilliseconds(200);
        foreach (var element in elements)
        {
            ElementCompositionPreview.SetImplicitShowAnimation(element, fade);
        }
    }
}

/// <summary>Eases one number on the render clock and always lands exactly on its target.</summary>
internal sealed class Tween
{
    private readonly Action<double> _apply;
    private readonly DispatcherTimer _deadline = new();
    private double _from;
    private long _startedAt;
    private TimeSpan _duration;
    private bool _running;

    public Tween(double initial, Action<double> apply)
    {
        Value = initial;
        Target = initial;
        _apply = apply;
        // Rendering stops for hidden windows, so a timer guarantees the final value.
        _deadline.Tick += (_, _) => JumpTo(Target);
    }

    public double Value { get; private set; }

    public double Target { get; private set; }

    public void To(double target, TimeSpan duration)
    {
        if (!Motion.IsEnabled || duration <= TimeSpan.Zero || !double.IsFinite(target))
        {
            JumpTo(target);
            return;
        }

        Target = target;
        _from = Value;
        _duration = duration;
        _startedAt = Stopwatch.GetTimestamp();
        _deadline.Stop();
        _deadline.Interval = duration + TimeSpan.FromMilliseconds(150);
        _deadline.Start();
        if (!_running)
        {
            _running = true;
            CompositionTarget.Rendering += OnRendering;
        }
    }

    public void JumpTo(double target)
    {
        Stop();
        Target = target;
        Value = target;
        _apply(target);
    }

    /// <summary>Must run when the owner unloads: the render event is static and would keep it alive.</summary>
    public void Stop()
    {
        _deadline.Stop();
        if (_running)
        {
            _running = false;
            CompositionTarget.Rendering -= OnRendering;
        }
    }

    private void OnRendering(object? sender, object e)
    {
        var progress = Stopwatch.GetElapsedTime(_startedAt) / _duration;
        if (progress >= 1)
        {
            JumpTo(Target);
            return;
        }

        Value = _from + ((Target - _from) * (1 - Math.Pow(1 - progress, 4)));
        _apply(Value);
    }
}
