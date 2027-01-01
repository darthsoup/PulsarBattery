using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using PulsarBattery.Tools;
using System;
using Windows.Foundation;

namespace PulsarBattery.Controls;

/// <summary>What the ring says about the battery; the color never carries it alone, the page adds words.</summary>
public enum BatteryRingState
{
    Normal,
    Charging,
    Low,
    Stale,
}

/// <summary>
/// The mouse inside its own battery gauge. Every reading sends out one pulse; charging sweeps a beam around the ring.
/// </summary>
public sealed partial class BatteryRing : UserControl
{
    private const double Center = 124;
    private const double Radius = 108;
    private static bool _hasPlayedEntrance;

    public static readonly DependencyProperty LevelProperty =
        DependencyProperty.Register(nameof(Level), typeof(int), typeof(BatteryRing), new PropertyMetadata(0, OnLevelChanged));

    public static readonly DependencyProperty StateProperty =
        DependencyProperty.Register(nameof(State), typeof(BatteryRingState), typeof(BatteryRing), new PropertyMetadata(BatteryRingState.Normal, OnStateChanged));

    public static readonly DependencyProperty IsSearchingProperty =
        DependencyProperty.Register(nameof(IsSearching), typeof(bool), typeof(BatteryRing), new PropertyMetadata(false, OnStateChanged));

    public static readonly DependencyProperty DeviceImageProperty =
        DependencyProperty.Register(nameof(DeviceImage), typeof(ImageSource), typeof(BatteryRing), new PropertyMetadata(null, OnDeviceImageChanged));

    private readonly Tween _level;
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private XamlRoot? _observedRoot;
    private bool _isBeaming;

    public BatteryRing()
    {
        InitializeComponent();
        _level = new Tween(0, ApplyLevel);
        _searchTimer.Tick += (_, _) => Pulse();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        ApplyLevel(0);
    }

    /// <summary>Raised for every animated frame, so the page's number counts in step with the arc.</summary>
    public event EventHandler<double>? LevelAnimated;

    public int Level
    {
        get => (int)GetValue(LevelProperty);
        set => SetValue(LevelProperty, value);
    }

    public BatteryRingState State
    {
        get => (BatteryRingState)GetValue(StateProperty);
        set => SetValue(StateProperty, value);
    }

    /// <summary>Repeats the pulse while the app looks for a mouse.</summary>
    public bool IsSearching
    {
        get => (bool)GetValue(IsSearchingProperty);
        set => SetValue(IsSearchingProperty, value);
    }

    public ImageSource? DeviceImage
    {
        get => (ImageSource?)GetValue(DeviceImageProperty);
        set => SetValue(DeviceImageProperty, value);
    }

    /// <summary>How far a pulse grows, as a multiple of the ring. Close to a text or an edge it must end earlier.</summary>
    public double PulseReach
    {
        get => PulseGrowthX.To ?? 1;
        set
        {
            PulseGrowthX.To = PulseGrowthY.To = value;
            EchoGrowthX.To = EchoGrowthY.To = 1 + ((value - 1) * 2 / 3);
        }
    }

    private bool CanAnimate => IsLoaded && Motion.IsEnabled && XamlRoot?.IsHostVisible == true;

    // What changed before anybody can see it is there at once, so that a window opens with a finished picture.
    private TimeSpan FadeTime(int milliseconds) => TimeSpan.FromMilliseconds(CanAnimate ? milliseconds : 0);

    public void Pulse()
    {
        if (CanAnimate)
        {
            PulseStoryboard.Begin();
        }
    }

    /// <summary>Shows the level at once; for a window that opens with a finished picture.</summary>
    public void Settle() => _level.JumpTo(Level);

    // The page around the ring states the level in text; a second announcement would only repeat it.
    protected override AutomationPeer? OnCreateAutomationPeer() => null;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _observedRoot = XamlRoot;
        if (_observedRoot is not null)
        {
            _observedRoot.Changed += OnXamlRootChanged;
        }

        // The sweep belongs to the first look at the app; on later visits it would only show wrong levels.
        _level.JumpTo(_hasPlayedEntrance ? Level : 0);
        _level.To(Level, TimeSpan.FromMilliseconds(1200));
        _hasPlayedEntrance |= Level > 0;
        ApplyState(useTransitions: false);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_observedRoot is not null)
        {
            _observedRoot.Changed -= OnXamlRootChanged;
            _observedRoot = null;
        }

        _level.Stop();
        PulseStoryboard.Stop();
        SetBeam(false);
        BeamStoryboard.Stop();
        _searchTimer.Stop();
    }

    // Endless animations keep the compositor awake, so a hidden window must not run any.
    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => ApplyContinuousMotion();

    private static void OnLevelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var ring = (BatteryRing)d;
        if (!ring.IsLoaded)
        {
            return;
        }

        ring._level.To((int)e.NewValue, TimeSpan.FromMilliseconds(_hasPlayedEntrance ? 700 : 1200));
        _hasPlayedEntrance = true;
        ring.ApplyContinuousMotion();
    }

    private static void OnStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((BatteryRing)d).ApplyState(useTransitions: true);

    private static void OnDeviceImageChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var ring = (BatteryRing)d;
        var image = (ImageSource?)e.NewValue;
        var (next, brush, former) = ring.FirstPicture.Opacity == 0
            ? (ring.FirstPicture, ring.FirstBrush, ring.SecondPicture)
            : (ring.SecondPicture, ring.SecondBrush, ring.FirstPicture);
        brush.ImageSource = image;
        next.OpacityTransition.Duration = ring.DeviceGlyph.OpacityTransition.Duration = ring.FadeTime(450);
        next.Opacity = image is null ? 0 : 1;
        // Slower, because the next picture is only drawn once it has been decoded.
        former.OpacityTransition.Duration = ring.FadeTime(900);
        former.Opacity = 0;
        ring.DeviceGlyph.Opacity = image is null ? 1 : 0;
    }

    private void ApplyState(bool useTransitions)
    {
        var level = State + "Level";
        if (LevelStates.CurrentState is { } shown && shown.Name != level && CanAnimate)
        {
            FormerArc.Stroke = LevelArc.Stroke;
            FormerGlow.Fill = Glow.Fill;
            RelightStoryboard.Begin();
        }

        VisualStateManager.GoToState(this, level, useTransitions);
        // A setter in the visual state would stay in force after it, because of the OpacityTransition.
        DeviceHost.OpacityTransition.Duration = FadeTime(300);
        DeviceHost.Opacity = State == BatteryRingState.Stale ? 0.55 : 1;
        ApplyContinuousMotion();
    }

    private void ApplyContinuousMotion()
    {
        var animate = CanAnimate;
        SetBeam(animate && State == BatteryRingState.Charging && Level < 100);
        if (animate && IsSearching)
        {
            if (!_searchTimer.IsEnabled)
            {
                _searchTimer.Start();
                Pulse();
            }
        }
        else
        {
            _searchTimer.Stop();
        }
    }

    private void SetBeam(bool on)
    {
        if (_isBeaming == on)
        {
            return;
        }

        _isBeaming = on;
        Beam.Opacity = on ? 1 : 0;
        if (on)
        {
            BeamStoryboard.Begin();
        }
        else
        {
            // Stop would throw the light back to the top while it still fades out.
            BeamStoryboard.Pause();
        }
    }

    private void ApplyLevel(double level)
    {
        // A full circle would collapse an arc whose start and end coincide.
        var angle = Math.Clamp(level, 0, 99.99) / 100 * 2 * Math.PI;
        LevelArc.Visibility = FormerArc.Visibility = level < 0.5 ? Visibility.Collapsed : Visibility.Visible;
        LevelSegment.Point = FormerSegment.Point = new Point(Center + (Radius * Math.Sin(angle)), Center - (Radius * Math.Cos(angle)));
        LevelSegment.IsLargeArc = FormerSegment.IsLargeArc = angle > Math.PI;
        LevelAnimated?.Invoke(this, level);
    }
}
