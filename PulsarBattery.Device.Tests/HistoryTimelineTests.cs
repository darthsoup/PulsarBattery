using System.Collections.ObjectModel;
using System.Collections.Specialized;
using PulsarBattery.Insights;
using PulsarBattery.Models;
using static PulsarBattery.Device.Tests.LocalConventions;

namespace PulsarBattery.Device.Tests;

[Collection(LocalConventionsCollection.Name)]
public sealed class HistoryTimelineTests : IDisposable
{
    private readonly LocalConventions _conventions = new();

    public void Dispose() => _conventions.Dispose();

    [Fact]
    public void ADischargeIsOneRowEvenIfTheLevelWobbles()
    {
        var day = Assert.Single(HistoryTimeline.Build(
        [
            Reading(At(2026, 5, 20, 15, 25), 75),
            Reading(At(2026, 5, 20, 15, 20), 77),
            Reading(At(2026, 5, 20, 14, 5), 78),
            Reading(At(2026, 5, 20, 14, 45), 76),
        ]));

        var entry = Assert.IsType<HistoryEntry>(Assert.Single(day));
        Assert.Equal("75%, Down from 78%, 14:05 to 15:25", entry.ToString());
        Assert.Equal("14:05 \u2013 15:25", entry.TimeText);
        Assert.Equal("3% used", day.Summary);
    }

    [Fact]
    public void AChargeBetweenTwoReadingsStartsANewRow()
    {
        var day = Assert.Single(HistoryTimeline.Build(
        [
            Reading(At(2026, 5, 20, 8, 0), 20), Reading(At(2026, 5, 20, 9, 0), 18),
            Reading(At(2026, 5, 20, 18, 0), 97), Reading(At(2026, 5, 20, 19, 0), 96),
        ]));

        Assert.Equal(["96%, Down from 97%, 18:00 to 19:00", "18%, Down from 20%, 08:00 to 09:00"], day.Select(entry => entry.ToString()));
    }

    [Fact]
    public void AChargeAcrossMidnightIsOneRowUntilTheBatteryIsFull()
    {
        var days = HistoryTimeline.Build(
        [
            Reading(At(2026, 5, 19, 22, 40), 14),
            Reading(At(2026, 5, 19, 22, 45), 16, isCharging: true),
            Reading(At(2026, 5, 19, 23, 45), 50, isCharging: true),
            Reading(At(2026, 5, 20, 0, 30), 80, isCharging: true),
            Reading(At(2026, 5, 20, 1, 15), 100, isCharging: true),
            Reading(At(2026, 5, 20, 1, 20), 100, isCharging: true),
            Reading(At(2026, 5, 20, 2, 0), 99, isCharging: true),
        ]);

        Assert.Equal(["100%, Fully charged, 01:20 to 02:00"], days[0].Select(entry => entry.ToString()));
        Assert.Equal(["100%, Charged from 14% in 2 h 30 min, 22:45 to 01:15", "14%, On battery, 22:40"], days[1].Select(entry => entry.ToString()));
    }

    [Fact]
    public void AMouseThatRestsOnTheCableBelowFullGetsARowEachDay()
    {
        var readings = new List<BatteryReading> { Reading(At(2026, 5, 18, 18, 0), 22) };
        for (var at = At(2026, 5, 18, 18, 30); at < At(2026, 5, 21); at = at.AddMinutes(30))
        {
            readings.Add(Reading(at, at < At(2026, 5, 18, 20, 0) ? 60 : 99, isCharging: true));
        }

        Assert.Equal(
            ["99%, Charging, 00:00 to 23:30", "99%, Charging, 06:30 to 23:30", "99%, Charged from 22% in 1 h 30 min, 18:30 to 06:00"],
            HistoryTimeline.Build(readings).Select(day => day[0].ToString()));
    }

    [Fact]
    public void NoReadingsGiveNoDays()
    {
        Assert.Empty(HistoryTimeline.Build([]));
    }

    [Fact]
    public void DaysEndAtLocalMidnightNewestFirst()
    {
        var days = HistoryTimeline.Build(
        [
            Reading(At(2026, 5, 19, 23, 59), 76),
            Reading(At(2026, 5, 20, 0, 0), 76),
            Reading(At(2026, 5, 20, 0, 5), 76),
        ]);

        Assert.Equal([new DateTime(2026, 5, 20), new DateTime(2026, 5, 19)], days.Select(day => day.Date));
        Assert.Equal("76%, On battery, 00:00 to 00:05", Assert.Single(days[0]).ToString());
        Assert.Equal("76%, On battery, 23:59", Assert.Single(days[1]).ToString());
    }

    [Theory]
    // 23 and 25 hours long.
    [InlineData(3, 29)]
    [InlineData(10, 25)]
    public void ADayWithAClockChangeStaysOneDay(int month, int day)
    {
        var readings = new List<BatteryReading>();
        for (var at = At(2026, month, day); at < At(2026, month, day + 1); at = at.AddMinutes(30))
        {
            readings.Add(Reading(at, 60));
        }

        var entry = Assert.IsType<HistoryEntry>(Assert.Single(Assert.Single(HistoryTimeline.Build(readings))));

        Assert.Equal("60%, On battery, 00:00 to 23:30", entry.ToString());
    }

    [Fact]
    public void AChargeIsOneRowEvenIfTheLevelWobbles()
    {
        var day = Assert.Single(HistoryTimeline.Build(
        [
            Reading(At(2026, 5, 20, 14, 0), 41),
            Reading(At(2026, 5, 20, 14, 5), 44, isCharging: true),
            Reading(At(2026, 5, 20, 14, 45), 81, isCharging: true),
            Reading(At(2026, 5, 20, 15, 0), 80, isCharging: true),
            Reading(At(2026, 5, 20, 15, 25), 100, isCharging: true),
            Reading(At(2026, 5, 20, 15, 30), 100),
        ]));

        Assert.Equal(
            ["100%, On battery, 15:30", "100%, Charged from 41% in 1 h 20 min, 14:05 to 15:25", "41%, On battery, 14:00"],
            day.Select(entry => entry.ToString()));
        Assert.Empty(day.Summary);
    }

    [Fact]
    public void AFullBatteryThatSettlesOnTheCableStaysCharged()
    {
        BatteryReading[] readings =
        [
            Reading(At(2026, 5, 20, 8, 0), 41),
            Reading(At(2026, 5, 20, 8, 5), 44, isCharging: true),
            Reading(At(2026, 5, 20, 9, 0), 100, isCharging: true),
            Reading(At(2026, 5, 20, 9, 30), 99, isCharging: true),
            Reading(At(2026, 5, 20, 10, 0), 98, isCharging: true),
            Reading(At(2026, 5, 20, 10, 30), 97, isCharging: true),
        ];

        var row = Assert.IsType<HistoryEntry>(Assert.Single(HistoryTimeline.Build(readings))[0]);

        Assert.Equal("100%, Charged from 41% in 55 min, 08:05 to 10:30", row.ToString());
        Assert.Equal(row.Percentage, Assert.Single(BatteryInsights.ChargeSessions(readings)).ToPercentage);
    }

    [Fact]
    public void ASlowDeclineOnTheCableDoesNotStayInsideTheCharge()
    {
        var day = Assert.Single(HistoryTimeline.Build(
        [
            Reading(At(2026, 5, 20, 8, 0), 98, isCharging: true),
            Reading(At(2026, 5, 20, 8, 30), 100, isCharging: true),
            Reading(At(2026, 5, 20, 9, 0), 98, isCharging: true),
            Reading(At(2026, 5, 20, 9, 30), 96, isCharging: true),
            Reading(At(2026, 5, 20, 10, 0), 95, isCharging: true),
        ]));

        Assert.Equal(
            ["96%, Charging, 09:30 to 10:00", "100%, Charged from 98% in 30 min, 08:00 to 09:00"],
            day.Select(entry => entry.ToString()));
    }

    [Fact]
    public void ALongPauseOrALowerLevelSeparatesTwoCharges()
    {
        var day = Assert.Single(HistoryTimeline.Build(
        [
            Reading(At(2026, 5, 20, 8, 0), 50, isCharging: true),
            Reading(At(2026, 5, 20, 8, 30), 60, isCharging: true),
            Reading(At(2026, 5, 20, 10, 0), 60, isCharging: true),
            Reading(At(2026, 5, 20, 10, 30), 40, isCharging: true),
        ]));

        Assert.Equal(
            ["40%, Charging, 10:30", "60%, Charging, 10:00", "60%, Charged from 50% in 30 min, 08:00 to 08:30"],
            day.Select(entry => entry.ToString()));
    }

    [Fact]
    public void DailyUseIncludesTheNightBeforeAndIgnoresWobblesAndCharges()
    {
        var days = HistoryTimeline.Build(
        [
            Reading(At(2026, 5, 19, 22, 0), 50),
            Reading(At(2026, 5, 20, 8, 0), 47),
            Reading(At(2026, 5, 20, 9, 0), 48),
            Reading(At(2026, 5, 20, 10, 0), 47),
            // Charged with the PC off.
            Reading(At(2026, 5, 20, 12, 0), 90),
            Reading(At(2026, 5, 20, 13, 0), 88),
            Reading(At(2026, 5, 20, 13, 5), 88, isCharging: true),
            Reading(At(2026, 5, 20, 13, 30), 99, isCharging: true),
            Reading(At(2026, 5, 20, 13, 35), 98),
        ]);

        Assert.Equal("5% used", days[0].Summary);
        Assert.Empty(days[1].Summary);
    }

    [Fact]
    public void RowsNameTheirMouseOnlyWhenThereAreSeveral()
    {
        BatteryReading[] readings = [Reading(At(2026, 5, 20, 8, 0), 50), Reading(At(2026, 5, 20, 9, 0), 50, model: "Xlite")];

        Assert.Equal(["50%, Xlite, On battery, 09:00", "50%, X2, On battery, 08:00"],
            Assert.Single(HistoryTimeline.Build(readings)).Select(entry => entry.ToString()));
        Assert.Equal("50%, On battery, 08:00",
            Assert.Single(Assert.Single(HistoryTimeline.Build(readings[..1]))).ToString());
    }

    [Fact]
    public void TheDailyUseOfSeveralMiceIsNotAddedUp()
    {
        BatteryReading[] readings =
        [
            Reading(At(2026, 5, 20, 8, 0), 50), Reading(At(2026, 5, 20, 9, 0), 48),
            Reading(At(2026, 5, 20, 10, 0), 80, model: "Xlite"), Reading(At(2026, 5, 20, 11, 0), 77, model: "Xlite"),
        ];

        Assert.Empty(Assert.Single(HistoryTimeline.Build(readings)).Summary);
        Assert.Equal("2% used", Assert.Single(HistoryTimeline.Build(readings[..2])).Summary);
    }

    [Fact]
    public void NewReadingsUpdateExistingRowsInPlace()
    {
        List<BatteryReading> readings = [Reading(At(2026, 5, 19, 23, 0), 51), Reading(At(2026, 5, 20, 8, 0), 50)];
        var shown = new ObservableCollection<HistoryDay>(HistoryTimeline.Build(readings));
        var today = shown[0];
        var yesterday = shown[1];
        var row = (HistoryEntry)today[0];
        var changes = 0;
        row.PropertyChanged += (_, _) => changes++;

        HistoryTimeline.Merge(shown, HistoryTimeline.Build(readings));
        Assert.Equal(0, changes);

        readings.Add(Reading(At(2026, 5, 20, 8, 5), 50));
        HistoryTimeline.Merge(shown, HistoryTimeline.Build(readings));
        Assert.Equal(1, changes);
        Assert.Same(row, Assert.Single(today));
        Assert.Equal("50%, Down from 51%, 08:00 to 08:05", row.ToString());

        readings.Add(Reading(At(2026, 5, 20, 8, 10), 49));
        readings.Add(Reading(At(2026, 5, 20, 8, 15), 52, isCharging: true));
        readings.Add(Reading(At(2026, 5, 21, 8, 0), 48));
        HistoryTimeline.Merge(shown, HistoryTimeline.Build(readings));
        Assert.Equal(3, shown.Count);
        Assert.Same(today, shown[1]);
        Assert.Same(yesterday, shown[2]);
        Assert.Same(row, today[1]);
        Assert.Equal("49%, Down from 51%, 08:00 to 08:10", row.ToString());
        Assert.Equal("2% used", today.Summary);
    }

    [Fact]
    public void RemovedReadingsDisappearFromTheShownDays()
    {
        List<BatteryReading> readings =
        [
            Reading(At(2026, 5, 18, 8, 0), 60), Reading(At(2026, 5, 19, 8, 0), 55), Reading(At(2026, 5, 19, 9, 0), 54), Reading(At(2026, 5, 20, 8, 0), 50),
        ];
        var shown = new ObservableCollection<HistoryDay>(HistoryTimeline.Build(readings));

        HistoryTimeline.Merge(shown, HistoryTimeline.Build(readings[2..]));
        Assert.Equal(["50%, Down from 54%, 08:00", "54%, On battery, 09:00"], shown.Select(day => Assert.Single(day).ToString()));

        HistoryTimeline.Merge(shown, HistoryTimeline.Build(readings[..1]));
        Assert.Equal("60%, On battery, 08:00", Assert.Single(Assert.Single(shown)).ToString());

        HistoryTimeline.Merge(shown, []);
        Assert.Empty(shown);
    }

    [Fact]
    public void AVanishedNewestDayResetsTheListInsteadOfRemovingItsFirstGroup()
    {
        List<BatteryReading> readings = [Reading(At(2026, 5, 18, 8, 0), 60), Reading(At(2026, 5, 19, 8, 0), 55), Reading(At(2026, 5, 20, 1, 0), 50)];
        var shown = new ObservableCollection<HistoryDay>(HistoryTimeline.Build(readings));
        var changes = new List<NotifyCollectionChangedAction>();
        shown.CollectionChanged += (_, e) => changes.Add(e.Action);

        HistoryTimeline.Merge(shown, HistoryTimeline.Build(readings[..2]));

        Assert.Equal([NotifyCollectionChangedAction.Reset, NotifyCollectionChangedAction.Add, NotifyCollectionChangedAction.Add], changes);
        Assert.Equal([new DateTime(2026, 5, 19), new DateTime(2026, 5, 18)], shown.Select(day => day.Date));
    }

    [Theory]
    // The day stays the same, or an evening moves into the next one.
    [InlineData(8, "09:00", 20)]
    [InlineData(23, "00:00", 21)]
    public void AnotherTimeZoneStartsTheListOverWithItsOwnTimes(int hour, string expectedTime, int expectedDay)
    {
        BatteryReading[] readings = [Reading(At(2026, 5, 18, 8), 60), Reading(At(2026, 5, 20, hour), 50)];
        var shown = new ObservableCollection<HistoryDay>(HistoryTimeline.Build(readings));
        var changes = new List<NotifyCollectionChangedAction>();
        shown.CollectionChanged += (_, e) => changes.Add(e.Action);

        SetLocalTimeZone(TimeZoneInfo.FindSystemTimeZoneById("FLE Standard Time"));
        HistoryTimeline.Merge(shown, HistoryTimeline.Build(readings));

        Assert.Equal([NotifyCollectionChangedAction.Reset, NotifyCollectionChangedAction.Add, NotifyCollectionChangedAction.Add], changes);
        Assert.Equal((new DateTime(2026, 5, expectedDay), expectedTime), (shown[0].Date, ((HistoryEntry)shown[0][0]).TimeText));
    }

    [Theory]
    // 26 hours apart, so one of them always has another date than the clock of the PC.
    [InlineData("Dateline Standard Time")]
    [InlineData("Line Islands Standard Time")]
    public void DaysAreNamedForScreenReaders(string zone)
    {
        SetLocalTimeZone(TimeZoneInfo.FindSystemTimeZoneById(zone));
        var now = DateTimeOffset.Now;

        Assert.Equal("Today", Assert.Single(HistoryTimeline.Build([Reading(now, 50)])).ToString());
    }
}
