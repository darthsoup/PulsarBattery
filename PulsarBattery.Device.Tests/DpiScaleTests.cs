using PulsarBattery.Device;
using PulsarBattery.Insights;

namespace PulsarBattery.Device.Tests;

public sealed class DpiScaleTests
{
    // The piecewise steps of the XS-1 sensor.
    private static readonly DpiScale Piecewise = new([new(10, 10_000, 10), new(10_050, 30_000, 50), new(30_100, 32_000, 100)]);
    private static readonly DpiScale Simple = new([new(50, 26_000, 50)]);

    [Theory]
    [InlineData(400)]
    [InlineData(800)]
    [InlineData(1250)]
    [InlineData(1600)]
    [InlineData(26_000)]
    public void Position_and_value_are_inverse(int dpi) => Assert.Equal(dpi, Simple.At(Simple.Position(dpi)));

    [Fact]
    public void Every_doubling_covers_the_same_distance() =>
        Assert.Equal(Simple.Position(800) - Simple.Position(400), Simple.Position(3200) - Simple.Position(1600), 10);

    [Fact]
    public void Values_below_the_scale_sit_at_its_left_end()
    {
        Assert.Equal(0, Simple.Position(50));
        Assert.Equal(100, Simple.At(0));
        Assert.Equal(26_000, Simple.At(1));
    }

    [Fact]
    public void Every_position_gives_a_value_the_mouse_accepts()
    {
        DeviceValueRange[] ranges = [new(10, 10_000, 10), new(10_050, 30_000, 50), new(30_100, 32_000, 100)];
        for (var position = 0.0; position <= 1; position += 0.001)
        {
            var dpi = Piecewise.At(position);
            Assert.Contains(ranges, range => range.Contains(dpi));
        }
    }

    [Theory]
    [InlineData(1610, 1600)]
    [InlineData(1640, 1650)]
    [InlineData(1, 50)]
    [InlineData(99_999, 26_000)]
    public void A_typed_value_goes_to_the_nearest_valid_one(int typed, int expected) =>
        Assert.Equal(expected, Simple.Round(typed, current: 800));

    [Theory]
    [InlineData(10_050, 10_000, 10_050)]
    [InlineData(10_000, 10_050, 10_000)]
    [InlineData(30_050, 30_000, 30_100)]
    [InlineData(30_050, 30_100, 30_000)]
    [InlineData(30_150, 30_200, 30_100)]
    public void A_spin_step_never_gets_stuck_between_ranges(int requested, int current, int expected) =>
        Assert.Equal(expected, Piecewise.Round(requested, current));

    [Theory]
    [InlineData(1, 50)]
    [InlineData(50, 50)]
    [InlineData(100, 100)]
    public void A_spin_step_is_worth_a_click(int step, int expected) =>
        Assert.Equal(expected, new DpiScale([new(step, 26_000, step)]).SpinStep);

    [Fact]
    public void Common_values_outside_the_range_are_left_out() =>
        Assert.Equal([400, 800], new DpiScale([new(100, 1200, 100)]).CommonValues);
}
