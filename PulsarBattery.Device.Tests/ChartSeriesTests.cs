using PulsarBattery.Insights;
using PulsarBattery.Models;
using static PulsarBattery.Device.Tests.LocalConventions;

namespace PulsarBattery.Device.Tests;

[Collection(LocalConventionsCollection.Name)]
public sealed class ChartSeriesTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan MaximumGap = TimeSpan.FromMinutes(15);

    private readonly LocalConventions _conventions = new();

    public void Dispose() => _conventions.Dispose();

    [Theory]
    [InlineData(1, 5, 15)]
    [InlineData(1, 30, 90)]
    [InlineData(10, 5, 30)]
    [InlineData(10, 15, 60)]
    [InlineData(120, 240, 720)]
    [InlineData(double.NaN, double.PositiveInfinity, 15)]
    [InlineData(-5, 100_000, 720)]
    public void APauseIsJudgedByTheConfiguredIntervals(double pollMinutes, double logMinutes, double expectedMinutes)
    {
        Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), ChartSeries.MaximumGap(pollMinutes, logMinutes));
    }

    [Theory]
    // Readings closer than the step are skipped, a longer pause is one step.
    [InlineData(1, 1, 8, 3)]
    [InlineData(3, -1, 8, 1)]
    [InlineData(4, -1, 8, 3)]
    // A step shorter than the log interval reaches every reading.
    [InlineData(0, 1, 1, 1)]
    [InlineData(2, -1, 1, 1)]
    // The ends are never passed.
    [InlineData(1, 1, 500, 4)]
    [InlineData(3, -1, 500, 0)]
    [InlineData(4, 1, 1, 4)]
    [InlineData(0, -1, 1, 0)]
    public void AKeyboardStepCoversAVisibleDistance(int index, int direction, double minutes, int expected)
    {
        List<BatteryReading> readings = [Reading(0, 80), Reading(5, 80), Reading(10, 79), Reading(15, 79), Reading(120, 70)];

        Assert.Equal(expected, ChartSeries.Step(readings, index, direction, TimeSpan.FromMinutes(minutes)));
    }

    [Fact]
    public void ReadingsWithinOnePixelShrinkToTheirEndsAndExtremes()
    {
        List<BatteryReading> readings = [Reading(0, 60), Reading(1, 62), Reading(2, 40), Reading(3, 90), Reading(4, 61), Reading(5, 59), Reading(20, 58)];

        Assert.Equal([60, 40, 90, 59, 58], ChartSeries.Thin(readings, TimeSpan.FromMinutes(10)).Select(reading => reading.Percentage));
        Assert.Equal(readings, ChartSeries.Thin(readings, TimeSpan.FromMinutes(1)));
        Assert.Equal(readings, ChartSeries.Thin(readings, TimeSpan.Zero));
        Assert.Empty(ChartSeries.Thin([], TimeSpan.FromMinutes(10)));
    }

    [Fact]
    public void AFullHistoryKeepsAtMostFourReadingsPerPixel()
    {
        var readings = Enumerable.Range(0, 12_000).Select(i => Reading(i, i % 2 == 0 ? 45 : 75)).ToList();

        var kept = ChartSeries.Thin(readings, TimeSpan.FromMinutes(12));

        Assert.InRange(kept.Count, 1_000, 4_000);
        Assert.Equal((readings[0], readings[^1]), (kept[0], kept[^1]));
    }

    [Fact]
    public void ChargesWithinOnePixelStayWhenTheyReachNewLevels()
    {
        ChargeSession Charge(double start, double end, int from, int to, bool isObserved = true) =>
            new(Reading(start, from).Timestamp, Reading(end, to).Timestamp, from, to, isObserved);
        var first = Charge(0, 20, 20, 48);
        var second = Charge(30, 70, 48, 100);
        var unseen = Charge(70, 75, 30, 40, isObserved: false);
        var repeated = Charge(76, 78, 50, 60);
        var later = Charge(200, 210, 50, 60);

        Assert.Equal([first, second, unseen, later], ChartSeries.ThinCharges([first, second, unseen, repeated, later], TimeSpan.FromMinutes(80)));
        Assert.Equal([first, second, repeated], ChartSeries.ThinCharges([first, second, repeated], TimeSpan.Zero));
    }

    [Fact]
    public void AFlickeringChargeIsDrawnOncePerPixel()
    {
        var readings = Enumerable.Range(0, 12_000).Select(i => Reading(i, i % 2 == 0 ? 45 : 75) with { IsCharging = i % 2 == 1 }).ToList();
        var charges = BatteryInsights.ChargeSessions(readings);

        Assert.Equal(6_000, charges.Count);
        Assert.InRange(ChartSeries.ThinCharges(charges, TimeSpan.FromMinutes(12)).Count, 900, 1_000);
    }

    [Fact]
    public void ContinuousReadingsFormOneSegment()
    {
        Assert.Empty(ChartSeries.Segments([], MaximumGap));

        List<BatteryReading> readings = [Reading(0, 80), Reading(15, 79), Reading(20, 78)];

        var segment = Assert.Single(ChartSeries.Segments(readings, MaximumGap));
        Assert.False(segment.IsGap);
        Assert.Equal(readings, segment.Readings);
    }

    [Fact]
    public void APauseIsBridgedByAGap()
    {
        List<BatteryReading> readings = [Reading(0, 80), Reading(5, 79), Reading(21, 70), Reading(26, 69)];

        var segments = ChartSeries.Segments(readings, MaximumGap);

        Assert.Equal([false, true, false], segments.Select(segment => segment.IsGap));
        Assert.Equal(readings[..2], segments[0].Readings);
        Assert.Equal(readings[1..3], segments[1].Readings);
        Assert.Equal(readings[2..], segments[2].Readings);
    }

    [Fact]
    public void TwoMiceAreNeverConnected()
    {
        List<BatteryReading> readings = [Reading(0, 80), Reading(5, 80) with { Model = "Xlite" }, Reading(10, 80)];

        var segments = ChartSeries.Segments(readings, MaximumGap);

        Assert.Equal(3, segments.Count);
        Assert.All(segments, segment => Assert.False(segment.IsGap));
        Assert.Equal(readings, segments.Select(segment => Assert.Single(segment.Readings)));
    }

    [Fact]
    public void FlatStretchesKeepOnlyTheirEnds()
    {
        List<BatteryReading> readings =
        [
            Reading(0, 80), Reading(5, 80), Reading(10, 80), Reading(15, 80), Reading(20, 79), Reading(25, 80), Reading(30, 80), Reading(35, 80),
        ];

        var segment = Assert.Single(ChartSeries.Segments(readings, MaximumGap));

        Assert.Equal([readings[0], readings[3], readings[4], readings[5], readings[7]], segment.Readings);
    }

    [Fact]
    public void ADayGetsRoundHoursAndTheNameOfTheNewDay()
    {
        var ticks = ChartSeries.Ticks(At(2026, 5, 20, 15, 10), At(2026, 5, 21, 15, 10), maximum: 6);

        Assert.Equal(["16:00", "20:00", "Thu", "04:00", "08:00", "12:00"], ticks.Select(tick => tick.Label));
        Assert.Equal(At(2026, 5, 21), ticks[2].At);
    }

    [Fact]
    public void HoursFollowATwelveHourClock()
    {
        using var conventions = new LocalConventions(regionalFormat: "en-US");

        var ticks = ChartSeries.Ticks(At(2026, 5, 21, 8, 30), At(2026, 5, 21, 13, 30), maximum: 6);

        Assert.Equal(["9 AM", "10 AM", "11 AM", "12 PM", "1 PM"], ticks.Select(tick => tick.Label));
    }

    [Fact]
    public void AWeekGetsWeekdaysAndLongerRangesGetDates()
    {
        var to = At(2026, 5, 21, 15);

        Assert.Equal(["Fri", "Sat", "Sun", "Mon", "Tue", "Wed", "Thu"],
            ChartSeries.Ticks(to.AddDays(-7), to, maximum: 7).Select(tick => tick.Label));
        Assert.Equal(["6 May", "11 May", "16 May", "21 May"],
            ChartSeries.Ticks(to.AddDays(-20), to, maximum: 4).Select(tick => tick.Label));
    }

    [Fact]
    public void ThreeDaysGetHoursBetweenTheNamesOfTheDays()
    {
        var to = At(2026, 5, 21, 15);

        Assert.Equal(["Tue", "12:00", "Wed", "12:00", "Thu", "12:00"],
            ChartSeries.Ticks(to.AddDays(-2.8), to, maximum: 7).Select(tick => tick.Label));
        Assert.Equal(["Tue", "Wed", "Thu"],
            ChartSeries.Ticks(to.AddDays(-2.8), to, maximum: 4).Select(tick => tick.Label));
    }

    [Theory]
    [InlineData(0.05)]
    [InlineData(1)]
    [InlineData(1.5)]
    [InlineData(1.6)]
    [InlineData(9)]
    [InlineData(45)]
    [InlineData(400)]
    public void TheGridNeverGetsCrowded(double days)
    {
        var to = At(2026, 12, 24, 15, 10);
        var from = to.AddDays(-days);
        for (var maximum = 3; maximum <= 12; maximum++)
        {
            var ticks = ChartSeries.Ticks(from, to, maximum);

            Assert.InRange(ticks.Count, 0, maximum + 1);
            Assert.All(ticks, tick => Assert.InRange(tick.At, from, to));
        }
    }

    [Fact]
    public void AnEmptyRangeHasNoGrid()
    {
        Assert.Empty(ChartSeries.Ticks(Start, Start, maximum: 6));
        Assert.Empty(ChartSeries.Ticks(Start, Start.AddHours(-1), maximum: 6));
        Assert.Empty(ChartSeries.Ticks(Start, Start.AddHours(1), maximum: 0));
    }

    [Theory]
    // At 02:00 the clock jumps to 03:00: there is no 02:00 to label.
    [InlineData(3, 29, "Sun,01:00,03:00,04:00,05:00")]
    // At 03:00 it goes back to 02:00: the second 02:00 gets the line.
    [InlineData(10, 25, "Sun,01:00,02:00,03:00,04:00,05:00")]
    public void HoursOfAClockChangeAreLabelledOnce(int month, int day, string expected)
    {
        var ticks = ChartSeries.Ticks(At(2026, month, day), At(2026, month, day, 5, 30), maximum: 12);

        Assert.Equal(expected, string.Join(',', ticks.Select(tick => tick.Label)));
        Assert.All(ticks.Zip(ticks.Skip(1)), pair => Assert.True(pair.First.At < pair.Second.At));
    }

    [Theory]
    [InlineData(3, 31)]
    [InlineData(10, 27)]
    public void DaysStayAtMidnightAcrossAClockChange(int month, int day)
    {
        var to = At(2026, month, day, 12);

        var ticks = ChartSeries.Ticks(to.AddDays(-5), to, maximum: 6);

        Assert.Equal(5, ticks.Count);
        Assert.All(ticks, tick => Assert.Equal(TimeSpan.Zero, tick.At.ToLocalTime().TimeOfDay));
    }

    private static BatteryReading Reading(double minutes, int percentage) => LocalConventions.Reading(Start.AddMinutes(minutes), percentage);
}
