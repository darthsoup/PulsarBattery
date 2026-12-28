using PulsarBattery.Device;
using System;
using System.Collections.Generic;
using System.Linq;

namespace PulsarBattery.Insights;

/// <summary>
/// The DPI range of one mouse on a logarithmic scale, because every doubling feels like the same step.
/// </summary>
internal sealed class DpiScale(IReadOnlyList<DeviceValueRange> ranges)
{
    // Some sensors start at 1 DPI; giving those values room would squeeze the ones people use.
    private const int LowestOnScale = 100;
    private static readonly int[] UsualValues = [400, 800, 1600, 3200];
    // Many sensors accept every single DPI, but nobody wants to spin through them one by one.
    private const int SmallestSpinStep = 50;

    public IReadOnlyList<DeviceValueRange> Ranges { get; } = ranges;

    public int Minimum { get; } = ranges.Min(range => range.Minimum);

    public int Maximum { get; } = ranges.Max(range => range.Maximum);

    public int SpinStep { get; } = Math.Max(ranges.Min(range => range.Step), SmallestSpinStep);

    /// <summary>The value at the left end; lower ones are still valid, they just share that end.</summary>
    public int ScaleStart => Math.Clamp(LowestOnScale, Minimum, Maximum);

    public IReadOnlyList<int> CommonValues { get; } =
        UsualValues.Where(value => ranges.Any(range => range.Contains(value))).ToArray();

    /// <summary>Where a value sits between the left (0) and the right end (1).</summary>
    public double Position(int dpi) => Maximum <= ScaleStart
        ? 0
        : Math.Clamp(Math.Log((double)Math.Max(dpi, 1) / ScaleStart) / Math.Log((double)Maximum / ScaleStart), 0, 1);

    /// <summary>The value at a position, rounded to a number a person would pick.</summary>
    public int At(double position)
    {
        var exact = ScaleStart * Math.Pow((double)Maximum / ScaleStart, Math.Clamp(position, 0, 1));
        var step = exact < 5000 ? 50 : exact < 10_000 ? 100 : 500;
        return Nearest((int)(Math.Round(exact / step) * step));
    }

    /// <summary>
    /// The valid value for an entry. A spin button always moves by the same step, so where the mouse only
    /// accepts wider ones the result goes on to the next valid value instead of falling back to the current one.
    /// </summary>
    public int Round(int requested, int current)
    {
        var (below, above) = Neighbors(requested);
        if (Math.Abs(requested - current) == SpinStep)
        {
            return requested > current ? above : below;
        }

        return Nearest(requested);
    }

    private int Nearest(int requested)
    {
        var (below, above) = Neighbors(requested);
        return requested - below < above - requested ? below : above;
    }

    private (int Below, int Above) Neighbors(int requested)
    {
        var value = Math.Clamp(requested, Minimum, Maximum);
        var below = Ranges.Where(range => value >= range.Minimum)
            .Max(range => range.Minimum + ((Math.Min(value, range.Maximum) - range.Minimum) / range.Step * range.Step));
        var above = Ranges.Where(range => value <= range.Maximum)
            .Min(range => range.Minimum + ((Math.Max(value, range.Minimum) - range.Minimum + range.Step - 1) / range.Step * range.Step));
        return (below, above);
    }
}
