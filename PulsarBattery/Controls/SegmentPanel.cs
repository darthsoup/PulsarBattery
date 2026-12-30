using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Linq;
using Windows.Foundation;

namespace PulsarBattery.Controls;

/// <summary>Lays out segments side by side: equally wide where that fits, otherwise each at least as wide as its label.</summary>
public sealed partial class SegmentPanel : Panel
{
    // Equal widths look calmer, unless one long label would blow up all the others.
    private const double LargestGrowth = 1.25;

    /// <summary>Raised after every layout pass, when the segments have their final place.</summary>
    public event Action? Arranged;

    /// <summary>The narrowest width that shows every label in full.</summary>
    public double NaturalWidth { get; private set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        var height = 0.0;
        foreach (var child in Children)
        {
            child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            height = Math.Max(height, child.DesiredSize.Height);
        }

        NaturalWidth = Children.Sum(child => child.DesiredSize.Width);
        var equalWidth = WidestSegment * Children.Count;
        var width = equalWidth <= NaturalWidth * LargestGrowth ? equalWidth : NaturalWidth;
        return new Size(Math.Min(width, availableSize.Width), height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var equalWidth = finalSize.Width / Math.Max(1, Children.Count);
        var isEqual = equalWidth >= WidestSegment;
        var spare = Math.Max(0, finalSize.Width - NaturalWidth) / Math.Max(1, Children.Count);
        var x = 0.0;
        foreach (var child in Children)
        {
            var width = isEqual ? equalWidth : child.DesiredSize.Width + spare;
            child.Arrange(new Rect(x, 0, width, finalSize.Height));
            x += width;
        }

        Arranged?.Invoke();
        return finalSize;
    }

    private double WidestSegment => Children.Count == 0 ? 0 : Children.Max(child => child.DesiredSize.Width);
}
