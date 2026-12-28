using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using PulsarBattery.Insights;
using PulsarBattery.Models;
using PulsarBattery.Tools;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace PulsarBattery.Controls;

/// <summary>Battery level over time on a real time axis, with charges marked and every reading inspectable.</summary>
public sealed partial class BatteryChart : UserControl
{
    /// <summary>Values of <see cref="RangeDays"/> offered by the pages; zero means everything recorded.</summary>
    public const int AllDays = 0;

    private const double PlotInset = 7;
    private const double MinimumBandWidth = 3;

    // Weeks of readings lie less than a pixel apart, so the arrow keys move by distance; Ctrl takes the larger step.
    private const double KeyStep = 3;
    private const double LargeKeyStep = 60;

    // A BatteryReading-typed DP makes XamlTypeInfo emit setters for the record's init-only properties.
    public static readonly DependencyProperty ReadingsProperty =
        DependencyProperty.Register(nameof(Readings), typeof(IEnumerable), typeof(BatteryChart), new PropertyMetadata(null, OnReadingsChanged));

    public static readonly DependencyProperty ModelNameProperty =
        DependencyProperty.Register(nameof(ModelName), typeof(string), typeof(BatteryChart), new PropertyMetadata(string.Empty, OnPlotOptionsChanged));

    public static readonly DependencyProperty LogIntervalMinutesProperty =
        DependencyProperty.Register(nameof(LogIntervalMinutes), typeof(double), typeof(BatteryChart), new PropertyMetadata(5.0, OnPlotOptionsChanged));

    public static readonly DependencyProperty PollIntervalMinutesProperty =
        DependencyProperty.Register(nameof(PollIntervalMinutes), typeof(double), typeof(BatteryChart), new PropertyMetadata(1.0, OnPlotOptionsChanged));

    public static readonly DependencyProperty RangeDaysProperty =
        DependencyProperty.Register(nameof(RangeDays), typeof(int), typeof(BatteryChart), new PropertyMetadata(1, OnRangeChanged));

    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    private readonly Tween _reveal;
    private INotifyCollectionChanged? _subscribed;
    private bool _redrawQueued;
    private List<BatteryReading> _visible = [];
    private DateTimeOffset _from;
    private DateTimeOffset _to;
    private int _inspectedIndex = -1;

    public BatteryChart()
    {
        InitializeComponent();
        _reveal = new Tween(1, ApplyReveal);
        FullLabel.Text = DurationText.Percent(100);
        HalfLabel.Text = DurationText.Percent(50);
        EmptyLabel.Text = DurationText.Percent(0);
        _refreshTimer.Tick += (_, _) => Redraw();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        LostFocus += (_, _) => Inspect(-1);
        ActualThemeChanged += (_, _) => Redraw();
    }

    public IEnumerable? Readings
    {
        get => (IEnumerable?)GetValue(ReadingsProperty);
        set => SetValue(ReadingsProperty, value);
    }

    public string ModelName
    {
        get => (string)GetValue(ModelNameProperty);
        set => SetValue(ModelNameProperty, value);
    }

    public double LogIntervalMinutes
    {
        get => (double)GetValue(LogIntervalMinutesProperty);
        set => SetValue(LogIntervalMinutesProperty, value);
    }

    public double PollIntervalMinutes
    {
        get => (double)GetValue(PollIntervalMinutesProperty);
        set => SetValue(PollIntervalMinutesProperty, value);
    }

    public int RangeDays
    {
        get => (int)GetValue(RangeDaysProperty);
        set => SetValue(RangeDaysProperty, value);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new BatteryChartAutomationPeer(this);

    protected override void OnKeyDown(KeyRoutedEventArgs e)
    {
        base.OnKeyDown(e);
        if (_visible.Count == 0)
        {
            return;
        }

        var last = _visible.Count - 1;
        int? target = e.Key switch
        {
            VirtualKey.Left => Step(-1),
            VirtualKey.Right => Step(1),
            VirtualKey.Home => 0,
            VirtualKey.End => last,
            VirtualKey.Escape when _inspectedIndex >= 0 => -1,
            _ => null,
        };
        if (target is int index)
        {
            Inspect(index);
            e.Handled = true;
        }
    }

    private int Step(int direction)
    {
        if (_inspectedIndex < 0)
        {
            return _visible.Count - 1;
        }

        var isLarge = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        var distance = (_to - _from) * ((isLarge ? LargeKeyStep : KeyStep) / PlotHost.ActualWidth);
        return ChartSeries.Step(_visible, _inspectedIndex, direction, distance);
    }

    private static void OnReadingsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var chart = (BatteryChart)d;
        if (chart.IsLoaded)
        {
            chart.Subscribe();
            chart.Redraw();
        }
    }

    private static void OnPlotOptionsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((BatteryChart)d).Redraw();

    private static void OnRangeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var chart = (BatteryChart)d;
        chart.Redraw();
        chart.PlayReveal(TimeSpan.FromMilliseconds(450));
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Subscribe();
        _refreshTimer.Start();
        Redraw();
        PlayReveal(TimeSpan.FromMilliseconds(900));
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        // History outlives pages, so detach every source of updates when navigation removes the control.
        Unsubscribe();
        _refreshTimer.Stop();
        _reveal.JumpTo(1);
        _redrawQueued = false;
    }

    private void Subscribe()
    {
        Unsubscribe();
        if (Readings is INotifyCollectionChanged observable)
        {
            observable.CollectionChanged += OnReadingsCollectionChanged;
            _subscribed = observable;
        }
    }

    private void Unsubscribe()
    {
        if (_subscribed is { } observable)
        {
            observable.CollectionChanged -= OnReadingsCollectionChanged;
            _subscribed = null;
        }
    }

    private void OnReadingsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // History seeding adds thousands of items individually; render the completed batch once.
        if (_redrawQueued)
        {
            return;
        }

        _redrawQueued = DispatcherQueue.TryEnqueue(() =>
        {
            _redrawQueued = false;
            var wasEmpty = _visible.Count == 0;
            Redraw();
            if (wasEmpty)
            {
                PlayReveal(TimeSpan.FromMilliseconds(900));
            }
        });
    }

    private void PlayReveal(TimeSpan duration)
    {
        if (!IsLoaded || _visible.Count == 0)
        {
            return;
        }

        _reveal.JumpTo(0);
        _reveal.To(1, duration);
    }

    // Growing the clip instead of the geometry lets the line draw itself without rebuilding any path.
    private void ApplyReveal(double progress)
    {
        DataLayer.Clip = new RectangleGeometry
        {
            Rect = new Rect(0, 0, Math.Max(0, PlotHost.ActualWidth * progress), Math.Max(0, PlotHost.ActualHeight)),
        };
        var overlayOpacity = Math.Clamp((progress - 0.85) / 0.15, 0, 1);
        LatestDot.Opacity = overlayOpacity;
        ChargeGlyphs.Opacity = overlayOpacity;
    }

    private void PlotHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        Redraw();
        if (e.PreviousSize.Width == 0)
        {
            // In the header of a list the chart is loaded before it has a size.
            PlayReveal(TimeSpan.FromMilliseconds(900));
        }
    }

    private void Redraw()
    {
        var width = PlotHost.ActualWidth;
        var height = PlotHost.ActualHeight;
        if (!IsLoaded || width <= PlotInset * 2 || height <= PlotInset * 2)
        {
            return;
        }

        var inspected = _inspectedIndex < 0 ? null : _visible[_inspectedIndex];
        var now = DateTimeOffset.Now;
        var all = Readings is { } readings
            ? BatteryInsights.Chronological(readings.OfType<BatteryReading>(), ModelName, now)
            : [];
        _to = now;
        _from = RangeDays > 0 ? now - TimeSpan.FromDays(RangeDays)
            : all.Count > 0 && now - all[0].Timestamp > TimeSpan.FromDays(1) ? all[0].Timestamp
            : now - TimeSpan.FromDays(1);

        // The last reading before the window lets the line enter from the left edge instead of starting mid-air.
        var firstVisible = all.FindIndex(reading => reading.Timestamp >= _from);
        _visible = firstVisible < 0 ? [] : all.GetRange(firstVisible, all.Count - firstVisible);
        var plotted = firstVisible > 0 ? all.GetRange(firstVisible - 1, all.Count - firstVisible + 1) : _visible;

        DrawGrid(width, height);
        DrawData(plotted, width, height);
        ApplyReveal(_reveal.Value);
        UpdateSummary();
        _inspectedIndex = inspected is null ? -1 : _visible.IndexOf(inspected);
        ShowInspected();
    }

    private void DrawGrid(double width, double height)
    {
        var levels = new GeometryGroup();
        foreach (var level in (int[])[0, 50, 100])
        {
            var y = Math.Round(Y(level, height)) + 0.5;
            levels.Children.Add(new LineGeometry { StartPoint = new Point(0, y), EndPoint = new Point(width, y) });
        }

        LevelGrid.Data = levels;

        var times = new GeometryGroup();
        TimeLabels.Children.Clear();
        var labelStyle = (Style)Root.Resources["AxisLabelStyle"];
        var occupied = double.NegativeInfinity;
        foreach (var tick in ChartSeries.Ticks(_from, _to, Math.Max(2, (int)(width / 72))))
        {
            var x = Math.Round(X(tick.At, width)) + 0.5;
            times.Children.Add(new LineGeometry { StartPoint = new Point(x, Y(100, height)), EndPoint = new Point(x, Y(0, height)) });

            var label = new TextBlock { Text = tick.Label, Style = labelStyle };
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var labelWidth = label.DesiredSize.Width;
            var left = Math.Clamp(x - (labelWidth / 2), 0, Math.Max(0, width - labelWidth));
            if (left < occupied + 8)
            {
                continue;
            }

            occupied = left + labelWidth;
            Canvas.SetLeft(label, left);
            Canvas.SetTop(label, 6);
            TimeLabels.Children.Add(label);
        }

        TimeGrid.Data = times;
    }

    private void DrawData(List<BatteryReading> plotted, double width, double height)
    {
        ChargeGlyphs.Children.Clear();
        var isYoung = plotted.Count > 0 && plotted[^1].Timestamp - plotted[0].Timestamp < (_to - _from) / 24;
        EmptyText.Visibility = plotted.Count == 0 || isYoung ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = isYoung ? Loc.T("The curve builds up while you use your mouse.") : EmptyMessage();
        // Centered in the half that the first readings leave free, off the line at 50%.
        EmptyText.Margin = isYoung && plotted[^1].Percentage >= 50 ? new Thickness(32, height / 2, 32, 0) : new Thickness(32, 0, 32, height / 2);
        if (plotted.Count == 0)
        {
            FillPath.Data = TrendLine.Data = GapLine.Data = ChargeLine.Data = ChargeBands.Data = null;
            LatestDot.Visibility = Visibility.Collapsed;
            return;
        }

        Point ToPoint(BatteryReading reading) => new(X(reading.Timestamp, width), Y(reading.Percentage, height));

        var lines = new PathGeometry();
        var gaps = new PathGeometry();
        var fills = new PathGeometry();
        PolyLineSegment? fill = null;
        void CloseFill()
        {
            if (fill is not null)
            {
                fill.Points.Add(new Point(fill.Points[^1].X, Y(0, height)));
            }
        }

        // Over several days every night is a pause, and a line that thins out each time looks dashed.
        var maximumGap = _to - _from > TimeSpan.FromDays(2) ? TimeSpan.FromDays(1) : ChartSeries.MaximumGap(PollIntervalMinutes, LogIntervalMinutes);
        var pixel = (_to - _from) / width;
        foreach (var segment in ChartSeries.Segments(plotted, maximumGap))
        {
            var points = ChartSeries.Thin(segment.Readings, pixel).Select(ToPoint).ToList();
            if (fill is null || (!segment.IsGap && Math.Abs(fill.Points[^1].X - points[0].X) > 0.001))
            {
                CloseFill();
                fill = new PolyLineSegment();
                var figure = new PathFigure { StartPoint = new Point(points[0].X, Y(0, height)), IsClosed = true };
                figure.Segments.Add(fill);
                fills.Figures.Add(figure);
            }

            foreach (var point in points)
            {
                fill.Points.Add(point);
            }

            (segment.IsGap ? gaps : lines).Figures.Add(Polyline(points));
        }

        CloseFill();
        FillPath.Data = fills;
        GapLine.Data = gaps;
        TrendLine.Data = lines;
        DrawCharges(plotted, pixel, width, height, ToPoint);

        var latest = ToPoint(plotted[^1]);
        LatestDot.Fill = (plotted[^1].IsCharging ? ChargeLine : TrendLine).Stroke;
        LatestDot.Visibility = _visible.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Place(LatestDot, latest);
    }

    private void DrawCharges(List<BatteryReading> plotted, TimeSpan pixel, double width, double height, Func<BatteryReading, Point> toPoint)
    {
        // Neighboring bands overlap, and the default rule would cut the overlap out again.
        var bands = new GeometryGroup { FillRule = FillRule.Nonzero };
        var chargeLines = new PathGeometry();
        var glyphStyle = (Style)Root.Resources["ChargeGlyphStyle"];
        var lastGlyph = double.NegativeInfinity;
        var next = 0;
        foreach (var session in ChartSeries.ThinCharges(BatteryInsights.ChargeSessions(plotted), pixel))
        {
            var left = X(session.Start, width);
            var bandWidth = Math.Max(MinimumBandWidth, X(session.End, width) - left);
            // Nobody saw when a charge between two readings began and ended, so it gets no band.
            if (session.IsObserved)
            {
                bands.Children.Add(new RectangleGeometry { Rect = new Rect(left, Y(100, height), bandWidth, Y(0, height) - Y(100, height)) });
            }

            // Charges come in order, so the search goes on where the last one ended; that reading may also start the next.
            var first = plotted.FindIndex(next, reading => reading.Timestamp >= session.Start);
            next = plotted.FindIndex(first, reading => reading.Timestamp >= session.End);
            chargeLines.Figures.Add(Polyline(ChartSeries.Thin(plotted.GetRange(first, next - first + 1), pixel).Select(toPoint).ToList()));

            var center = left + (bandWidth / 2);
            if (center - lastGlyph < 18 || center < 8 || center > width - 8)
            {
                continue;
            }

            lastGlyph = center;
            var glyph = new FontIcon { Style = glyphStyle };
            Canvas.SetLeft(glyph, center - 6);
            Canvas.SetTop(glyph, Y(0, height) - 18);
            ChargeGlyphs.Children.Add(glyph);
        }

        ChargeBands.Data = bands;
        ChargeLine.Data = chargeLines;
    }

    private static PathFigure Polyline(List<Point> points)
    {
        var line = new PolyLineSegment();
        foreach (var point in points)
        {
            line.Points.Add(point);
        }

        // A lone reading becomes a dot: the round caps need a segment of non-zero length.
        if (points.Count == 1)
        {
            line.Points.Add(new Point(points[0].X + 0.1, points[0].Y));
        }

        var figure = new PathFigure { StartPoint = points[0], IsFilled = false };
        figure.Segments.Add(line);
        return figure;
    }

    private double X(DateTimeOffset moment, double width) => (moment - _from) / (_to - _from) * (width - PlotInset);

    private static double Y(int percentage, double height) => PlotInset + ((1 - (percentage / 100.0)) * (height - (PlotInset * 2)));

    private static void Place(FrameworkElement dot, Point point)
    {
        Canvas.SetLeft(dot, point.X - (dot.Width / 2));
        Canvas.SetTop(dot, point.Y - (dot.Height / 2));
    }

    private void PlotHost_PointerMoved(object sender, PointerRoutedEventArgs e) =>
        InspectAt(e.GetCurrentPoint(PlotHost).Position.X);

    private void PlotHost_PointerExited(object sender, PointerRoutedEventArgs e) => Inspect(-1);

    private void InspectAt(double x)
    {
        var nearest = -1;
        var distance = double.PositiveInfinity;
        for (var i = 0; i < _visible.Count; i++)
        {
            var candidate = Math.Abs(X(_visible[i].Timestamp, PlotHost.ActualWidth) - x);
            if (candidate < distance)
            {
                nearest = i;
                distance = candidate;
            }
        }

        Inspect(nearest);
    }

    private void Inspect(int index)
    {
        if (index == _inspectedIndex)
        {
            return;
        }

        _inspectedIndex = index;
        ShowInspected();
        if (index >= 0)
        {
            (FrameworkElementAutomationPeer.FromElement(this) as BatteryChartAutomationPeer)?.Announce(
                $"{CalloutLevel.Text}, {CalloutTime.Text}{(_visible[index].IsCharging ? ", " + CalloutState.Text : string.Empty)}");
        }
    }

    private void ShowInspected()
    {
        CrosshairLine.Visibility = CrosshairDot.Visibility = Callout.Visibility = _inspectedIndex < 0 ? Visibility.Collapsed : Visibility.Visible;
        if (_inspectedIndex < 0)
        {
            return;
        }

        var reading = _visible[_inspectedIndex];
        var height = PlotHost.ActualHeight;
        var point = new Point(X(reading.Timestamp, PlotHost.ActualWidth), Y(reading.Percentage, height));
        Canvas.SetLeft(CrosshairLine, point.X - 0.5);
        Canvas.SetTop(CrosshairLine, Y(100, height));
        CrosshairLine.Height = Y(0, height) - Y(100, height);
        Place(CrosshairDot, point);

        CalloutLevel.Text = DurationText.Percent(reading.Percentage);
        CalloutTime.Text = _to - _from <= TimeSpan.FromDays(1)
            ? DurationText.Time(reading.Timestamp)
            : DateAndTime(reading.Timestamp);
        CalloutState.Text = Loc.T(reading.Percentage >= 100 ? "Fully charged" : "Charging");
        CalloutState.Visibility = reading.IsCharging ? Visibility.Visible : Visibility.Collapsed;
        PlaceCallout();
    }

    private static string DateAndTime(DateTimeOffset moment) =>
        string.Format(CultureInfo.CurrentCulture, Loc.T("{0} at {1}"), DurationText.ShortDate(moment), DurationText.Time(moment));

    private void Callout_SizeChanged(object sender, SizeChangedEventArgs e) => PlaceCallout();

    private void PlaceCallout()
    {
        if (_inspectedIndex < 0)
        {
            return;
        }

        var reading = _visible[_inspectedIndex];
        Callout.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = Callout.DesiredSize;
        var x = X(reading.Timestamp, PlotHost.ActualWidth);
        var y = Y(reading.Percentage, PlotHost.ActualHeight);
        var left = x + 14 + size.Width <= PlotHost.ActualWidth ? x + 14 : x - 14 - size.Width;
        Canvas.SetLeft(Callout, Math.Max(0, left));
        Canvas.SetTop(Callout, Math.Clamp(y - size.Height - 10, 0, Math.Max(0, PlotHost.ActualHeight - size.Height)));
    }

    private string EmptyMessage() => RangeDays switch
    {
        1 => Loc.T("No readings in the last 24 hours"),
        7 => Loc.T("No readings in the last 7 days"),
        _ => Loc.T("No readings yet"),
    };

    private void UpdateSummary()
    {
        string summary;
        if (_visible.Count == 0)
        {
            summary = EmptyMessage();
        }
        else
        {
            var latest = _visible[^1];
            summary = string.Format(CultureInfo.CurrentCulture,
                Loc.T("Latest {0}%, {1}. Lowest {2}%, highest {3}%."),
                latest.Percentage,
                DateAndTime(latest.Timestamp),
                _visible.Min(reading => reading.Percentage),
                _visible.Max(reading => reading.Percentage));
        }

        AutomationProperties.SetName(this, $"{Loc.T("Battery level")}. {summary}");
    }
}

/// <summary>Presents the chart as one image with a spoken summary and announces inspected readings.</summary>
internal sealed partial class BatteryChartAutomationPeer(BatteryChart owner) : FrameworkElementAutomationPeer(owner)
{
    public void Announce(string text) =>
        RaiseNotificationEvent(
            AutomationNotificationKind.ActionCompleted,
            AutomationNotificationProcessing.MostRecent,
            text,
            nameof(BatteryChart));

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;

    protected override string GetClassNameCore() => nameof(BatteryChart);

    protected override IList<AutomationPeer> GetChildrenCore() => [];
}
