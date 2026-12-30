using PulsarBattery.Insights;
using PulsarBattery.Models;

namespace PulsarBattery.Device.Tests;

public sealed class BatteryInsightsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 12, 0, 0, TimeSpan.FromHours(1));

    [Fact]
    public void SteadyDrainPredictsTheRemainingTime()
    {
        var readings = Drain(from: 90, hours: 48, hoursPerPercent: 2);

        Assert.Equal(0.5, BatteryInsights.DischargePerHour(readings, Now)!.Value, precision: 6);
        Assert.Equal(TimeSpan.FromHours(120), BatteryInsights.TimeToEmpty(readings, 60, Now));
    }

    [Fact]
    public void AnEmptyBatteryHasNoRemainingTime()
    {
        Assert.Null(BatteryInsights.TimeToEmpty(Drain(from: 24, hours: 48, hoursPerPercent: 2), 0, Now));
    }

    [Theory]
    [InlineData(23, 1, false)]
    [InlineData(24, 1, true)]
    [InlineData(48, 24, false)]
    [InlineData(72, 24, true)]
    public void AnEstimateNeedsAWholeDayAndThreePercent(int hours, int hoursPerPercent, bool isKnown)
    {
        var readings = Drain(from: 90, hours, hoursPerPercent);

        Assert.Equal(isKnown, BatteryInsights.DischargePerHour(readings, Now) is not null);
    }

    [Fact]
    public void NoOrOneReadingGivesNoEstimate()
    {
        Assert.Null(BatteryInsights.DischargePerHour([], Now));
        Assert.Null(BatteryInsights.DischargePerHour([Reading(-1, 50)], Now));
        Assert.Null(BatteryInsights.TimeToFull([], 50));
        Assert.Null(BatteryInsights.TimeToFull([Reading(-1, 50, true)], 50));
        Assert.Empty(BatteryInsights.ChargeSessions([]));
        Assert.Empty(BatteryInsights.ChargeSessions([Reading(-1, 50, true)]));
    }

    [Fact]
    public void ANightWithoutReadingsCountsButAWeekWithoutReadingsDoesNot()
    {
        List<BatteryReading> night = [Reading(-24, 80), Reading(-16, 76), Reading(0, 68)];
        List<BatteryReading> week = [Reading(-200, 99), .. night];

        Assert.Equal(0.5, BatteryInsights.DischargePerHour(night, Now)!.Value, precision: 6);
        Assert.Equal(0.5, BatteryInsights.DischargePerHour(week, Now)!.Value, precision: 6);
    }

    [Fact]
    public void ChargesDoNotSlowDownTheMeasuredDrain()
    {
        List<BatteryReading> readings =
        [
            Reading(-40, 30), Reading(-30, 25),
            Reading(-30.5 + 1, 40, true), Reading(-29, 100, true),
            Reading(-28, 100), Reading(-18, 95),
            // Charged while the PC was off: only the higher level shows it.
            Reading(-10, 100), Reading(0, 95),
        ];

        Assert.Equal(0.5, BatteryInsights.DischargePerHour(readings, Now)!.Value, precision: 6);
    }

    [Fact]
    public void SmallRisesCancelOutInsteadOfRaisingTheDrain()
    {
        List<BatteryReading> readings = [Reading(-24, 80), Reading(-18, 77), Reading(-12, 80), Reading(-6, 74), Reading(0, 68)];

        Assert.Equal(0.5, BatteryInsights.DischargePerHour(readings, Now)!.Value, precision: 6);
    }

    [Fact]
    public void OldReadingsAndOtherMiceDoNotAffectTheEstimate()
    {
        List<BatteryReading> readings =
        [
            Reading(-15 * 24 - 1, 100), Reading(-15 * 24, 10),
            Reading(-26, 90), Reading(-25, 20, model: "Xlite"), Reading(-24, 80), Reading(0, 68),
        ];

        Assert.Equal(0.5, BatteryInsights.DischargePerHour(readings, Now)!.Value, precision: 6);
    }

    [Fact]
    public void ReadingsAreOrderedFilteredAndUniquePerInstant()
    {
        var now = new DateTimeOffset(2026, 10, 25, 12, 0, 0, TimeSpan.FromHours(1));
        // The clock goes back at 03:00 summer time, so 02:30 happens twice.
        var first = new BatteryReading(new(2026, 10, 25, 2, 30, 0, TimeSpan.FromHours(2)), 60, false, "X2");
        var second = new BatteryReading(new(2026, 10, 25, 2, 30, 0, TimeSpan.FromHours(1)), 59, false, "X2");
        List<BatteryReading> readings =
        [
            second with { Timestamp = now.AddMinutes(1) },
            second,
            second with { Percentage = 101 },
            second with { Percentage = -1 },
            second with { Timestamp = second.Timestamp.ToUniversalTime(), Percentage = 12 },
            second with { Model = "Xlite", Timestamp = now },
            first,
        ];

        Assert.Equal([first, second], BatteryInsights.Chronological(readings, "X2", now));
        Assert.Equal("Xlite", BatteryInsights.Chronological(readings, model: null, now)[^1].Model);
    }

    [Fact]
    public void DrainAcrossAClockChangeCountsRealHours()
    {
        // 24 hours on the clock face, 25 in reality.
        List<BatteryReading> readings =
        [
            new(new(2026, 10, 24, 18, 0, 0, TimeSpan.FromHours(2)), 80, false, "X2"),
            new(new(2026, 10, 25, 18, 0, 0, TimeSpan.FromHours(1)), 55, false, "X2"),
        ];

        Assert.Equal(1, BatteryInsights.DischargePerHour(readings, readings[^1].Timestamp)!.Value, precision: 6);
    }

    [Fact]
    public void ARunningChargePredictsItsOwnEnd()
    {
        // An older, much slower charge must not matter any more.
        List<BatteryReading> readings =
        [
            Reading(-50, 10, true), Reading(-49.5, 20, true), Reading(-40, 20),
            ChargingReading(-10, 45), ChargingReading(-5, 50), ChargingReading(0, 55),
        ];

        Assert.Equal(TimeSpan.FromMinutes(45), BatteryInsights.TimeToFull(readings, 55));
    }

    [Fact]
    public void ANewChargeStartsWithTheSpeedOfEarlierOnes()
    {
        List<BatteryReading> readings =
        [
            Reading(-50, 10, true), Reading(-49.5, 25, true), Reading(-49, 40, true),
            Reading(-1, 20), ChargingReading(-1, 20), ChargingReading(0, 21),
        ];

        // 31 % in 61 minutes so far.
        Assert.Equal(61.0 / 31 * 79, BatteryInsights.TimeToFull(readings, 21)!.Value.TotalMinutes, precision: 3);
        Assert.Null(BatteryInsights.TimeToFull(readings[^2..], 21));
    }

    [Fact]
    public void AFullBatteryOnTheCableNeitherHasAnEndNorSlowsDownTheSpeed()
    {
        List<BatteryReading> readings =
        [
            Reading(-30, 50, true), Reading(-29.5, 75, true), Reading(-29, 100, true), Reading(-28.5, 100, true), Reading(-28, 100, true),
            Reading(-1, 40), ChargingReading(-1, 40), ChargingReading(0, 40),
        ];

        Assert.Null(BatteryInsights.TimeToFull(readings, 100));
        Assert.Equal(61.0 / 50 * 60, BatteryInsights.TimeToFull(readings, 40)!.Value.TotalMinutes, precision: 3);
    }

    [Theory]
    // One percent a minute, every fifth reading two percent too low.
    [InlineData(1.0, 5, 2, 20)]
    // Half a percent a minute, every second reading one percent too low.
    [InlineData(0.5, 2, 1, 40)]
    public void AWobblingLevelDoesNotSpeedUpARunningCharge(double percentPerMinute, int lowEvery, int lowBy, int expectedMinutes)
    {
        var minutes = (int)(40 / percentPerMinute);
        var readings = Enumerable.Range(0, minutes + 1)
            .Select(minute => ChargingReading(minute - minutes,
                40 + (int)(minute * percentPerMinute) - (minute % lowEvery == lowEvery - 1 ? lowBy : 0)))
            .ToList();

        Assert.Equal(80, readings[^1].Percentage);
        Assert.Equal(expectedMinutes, BatteryInsights.TimeToFull(readings, 80)!.Value.TotalMinutes, precision: 3);
    }

    [Fact]
    public void AFullBatteryThatSettlesOnTheCableDoesNotSlowDownTheNextCharge()
    {
        List<BatteryReading> readings =
        [
            Reading(-30, 50, true), Reading(-29, 100, true), Reading(-28, 99, true), Reading(-27, 98, true), Reading(-26, 99, true),
            ChargingReading(0, 40),
        ];

        Assert.Equal(TimeSpan.FromMinutes(72), BatteryInsights.TimeToFull(readings, 40));
        Assert.Null(BatteryInsights.TimeToFull(readings[..^1], 99));
    }

    [Fact]
    public void AMuchLowerLevelStartsANewCharge()
    {
        List<BatteryReading> readings =
        [
            ChargingReading(-60, 70), ChargingReading(-30, 90),
            ChargingReading(-10, 40), ChargingReading(-5, 45), ChargingReading(0, 50),
        ];

        Assert.Equal(TimeSpan.FromMinutes(50), BatteryInsights.TimeToFull(readings, 50));
    }

    [Fact]
    public void AChargeStartsAtTheLevelBeforePluggingInAndEndsAtTheHighestOne()
    {
        List<BatteryReading> readings =
        [
            Reading(-3, 41), Reading(-2.9, 44, true), Reading(-2.5, 80, true), Reading(-2, 100, true), Reading(-1.5, 99, true), Reading(-1, 99),
        ];

        Assert.Equal(
            new ChargeSession(readings[1].Timestamp, readings[4].Timestamp, 41, 100, IsObserved: true),
            Assert.Single(BatteryInsights.ChargeSessions(readings)));
    }

    [Fact]
    public void APauseSeparatesTwoChargesAndPluggingInWithoutGainIsNone()
    {
        List<BatteryReading> readings =
        [
            Reading(-20, 40, true), Reading(-19.5, 60, true),
            Reading(-10, 55, true), Reading(-9.5, 70, true),
            Reading(-5, 70), Reading(-4.9, 70, true), Reading(-4.8, 70),
        ];

        Assert.Equal([(40, 60), (55, 70)],
            BatteryInsights.ChargeSessions(readings).Select(session => (session.FromPercentage, session.ToPercentage)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALevelThatRoseWithoutReadingsProvesACharge(bool isStillCharging)
    {
        List<BatteryReading> readings = [Reading(-10, 20), Reading(-2, 90, isStillCharging)];

        Assert.Equal(
            new ChargeSession(readings[0].Timestamp, readings[1].Timestamp, 20, 90, IsObserved: false),
            Assert.Single(BatteryInsights.ChargeSessions(readings)));
    }

    [Fact]
    public void ALevelThatWobblesIsNoCharge()
    {
        Assert.Empty(BatteryInsights.ChargeSessions([Reading(-2, 70), Reading(-1, 73), Reading(0, 71)]));
    }

    private static BatteryReading Reading(double hours, int percentage, bool isCharging = false, string model = "X2") =>
        new(Now.AddHours(hours), percentage, isCharging, model);

    private static BatteryReading ChargingReading(double minutes, int percentage) =>
        new(Now.AddMinutes(minutes), percentage, true, "X2");

    private static List<BatteryReading> Drain(int from, int hours, int hoursPerPercent) =>
        Enumerable.Range(0, hours + 1).Select(hour => Reading(hour - hours, from - hour / hoursPerPercent)).ToList();
}
