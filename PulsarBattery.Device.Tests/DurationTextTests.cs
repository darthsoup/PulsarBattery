using System.Globalization;
using PulsarBattery.Insights;
using static PulsarBattery.Device.Tests.LocalConventions;

namespace PulsarBattery.Device.Tests;

[Collection(LocalConventionsCollection.Name)]
public sealed class DurationTextTests
{
    [Theory]
    [InlineData(0, "a few minutes", "wenige Minuten")]
    [InlineData(4.9, "a few minutes", "wenige Minuten")]
    [InlineData(5, "about 5 minutes", "etwa 5 Minuten")]
    [InlineData(54.9, "about 55 minutes", "etwa 55 Minuten")]
    [InlineData(55, "about 1 hour", "etwa 1 Stunde")]
    [InlineData(89, "about 1 hour", "etwa 1 Stunde")]
    [InlineData(91, "about 2 hours", "etwa 2 Stunden")]
    [InlineData(36 * 60 - 1, "about 36 hours", "etwa 36 Stunden")]
    [InlineData(36 * 60, "about 2 days", "etwa 2 Tage")]
    [InlineData(60 * 24 * 60, "about 60 days", "etwa 60 Tage")]
    [InlineData(61 * 24 * 60, "more than 2 months", "über 2 Monate")]
    public void EstimatesAreRounded(double minutes, string english, string german)
    {
        AssertBoth(english, german, () => DurationText.About(TimeSpan.FromMinutes(minutes)));
    }

    [Theory]
    [InlineData(0, "1 min", "1 Min.")]
    [InlineData(59.4, "59 min", "59 Min.")]
    [InlineData(59.6, "1 h", "1 Std.")]
    [InlineData(60, "1 h", "1 Std.")]
    [InlineData(61, "1 h 1 min", "1 Std. 1 Min.")]
    [InlineData(80, "1 h 20 min", "1 Std. 20 Min.")]
    [InlineData(35 * 60 + 59.4, "35 h 59 min", "35 Std. 59 Min.")]
    [InlineData(35 * 60 + 59.6, "2 days", "2 Tage")]
    [InlineData(72 * 60, "3 days", "3 Tage")]
    public void MeasuredLengthsAreExact(double minutes, string english, string german)
    {
        AssertBoth(english, german, () => DurationText.Exact(TimeSpan.FromMinutes(minutes)));
    }

    [Theory]
    [InlineData(0, "just now", "gerade eben")]
    [InlineData(59, "just now", "gerade eben")]
    [InlineData(60, "1 min ago", "vor 1 Min.")]
    [InlineData(59 * 60 + 59, "59 min ago", "vor 59 Min.")]
    [InlineData(60 * 60, "today at 11:00", "heute um 11:00")]
    [InlineData(12 * 60 * 60, "today at 00:00", "heute um 00:00")]
    [InlineData(12 * 60 * 60 + 1, "yesterday at 23:59", "gestern um 23:59")]
    [InlineData(36 * 60 * 60 + 1, "19 May at 23:59", "19. Mai um 23:59")]
    // The clock was set back after the reading.
    [InlineData(-90 * 60, "today at 13:30", "heute um 13:30")]
    public void PointsInTimeGetLessPreciseWithAge(int secondsAgo, string english, string german)
    {
        AssertBoth(english, german, () =>
        {
            var now = At(2026, 5, 21, 12);
            return DurationText.Ago(now.AddSeconds(-secondsAgo), now);
        });
    }

    [Fact]
    public void ARecentReadingStaysRecentAcrossMidnight()
    {
        using var conventions = new LocalConventions();
        var now = At(2026, 5, 21, 0, 10);

        Assert.Equal("15 min ago", DurationText.Ago(At(2026, 5, 20, 23, 55), now));
        Assert.Equal("yesterday", DurationText.DaysAgo(At(2026, 5, 20, 23, 55), now));
        Assert.Equal("yesterday at 23:05", DurationText.Ago(At(2026, 5, 20, 23, 5), now));
    }

    [Fact]
    public void ALevelWithoutAKnownTimeIsNotGivenOne()
    {
        var now = At(2026, 5, 21, 12);

        AssertBoth("Last seen 12 min ago", "Zuletzt gesehen: vor 12 Min.", () => DurationText.LastSeen(now.AddMinutes(-12), now));
        AssertBoth("Last known battery level", "Zuletzt bekannter Akkustand", () => DurationText.LastSeen(null, now));
    }

    [Theory]
    // 23 and 25 hours long.
    [InlineData(3, 29)]
    [InlineData(10, 25)]
    public void DaysWithAClockChangeCountAsOneDay(int month, int day)
    {
        using var conventions = new LocalConventions();
        var midnight = At(2026, month, day);
        var nextMidnight = At(2026, month, day + 1);
        Assert.NotEqual(TimeSpan.FromDays(1), nextMidnight - midnight);

        Assert.Equal("yesterday at 00:00", DurationText.Ago(midnight, nextMidnight));
        Assert.Equal("yesterday", DurationText.DaysAgo(midnight, nextMidnight));
        Assert.Equal("today", DurationText.DaysAgo(midnight, nextMidnight.AddSeconds(-1)));
        Assert.Equal("2 days ago", DurationText.DaysAgo(midnight.AddSeconds(-1), nextMidnight));
    }

    [Theory]
    [InlineData(0, "today", "heute")]
    [InlineData(-1, "today", "heute")]
    [InlineData(1, "yesterday", "gestern")]
    [InlineData(2, "2 days ago", "vor 2 Tagen")]
    public void DaysAreCountedOnTheCalendar(int days, string english, string german)
    {
        AssertBoth(english, german, () => DurationText.DaysAgo(At(2026, 5, 21 - days, 23), At(2026, 5, 21, 1)));
    }

    [Theory]
    [InlineData(21, "Today", "Heute")]
    [InlineData(20, "Yesterday", "Gestern")]
    [InlineData(19, "Tuesday, 19 May", "Dienstag, 19. Mai")]
    public void DaysAreNamed(int day, string english, string german)
    {
        AssertBoth(english, german, () => DurationText.Day(new DateTime(2026, 5, day), new DateTime(2026, 5, 21)));
    }

    [Fact]
    public void DaysOfAnotherYearNameTheYear()
    {
        using var conventions = new LocalConventions();

        Assert.Contains("2025", DurationText.Day(new DateTime(2025, 12, 30), new DateTime(2026, 1, 2)));
        Assert.Equal("Yesterday", DurationText.Day(new DateTime(2025, 12, 31), new DateTime(2026, 1, 1)));
    }

    [Fact]
    public void WordsFollowTheInterfaceAndClockTimesTheRegionalFormat()
    {
        using var conventions = new LocalConventions(language: "de-DE", regionalFormat: "en-US");

        Assert.Equal("19. Mai", DurationText.ShortDate(At(2026, 5, 19)));
        Assert.Equal(At(2026, 5, 19, 14, 5).ToString("t", CultureInfo.GetCultureInfo("en-US")), DurationText.Time(At(2026, 5, 19, 14, 5)));
    }

    [Fact]
    public void GermanPercentagesHaveANoBreakSpace()
    {
        AssertBoth("76%", "76\u00A0%", () => DurationText.Percent(76));
    }

    private static void AssertBoth(string english, string german, Func<string> text)
    {
        using (new LocalConventions())
        {
            Assert.Equal(english, text());
        }

        using (new LocalConventions(language: "de-DE", regionalFormat: "de-DE"))
        {
            Assert.Equal(german, text());
        }
    }
}
