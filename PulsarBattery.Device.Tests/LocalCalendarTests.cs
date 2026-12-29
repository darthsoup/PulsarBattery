using PulsarBattery.Insights;
using static PulsarBattery.Device.Tests.LocalConventions;

namespace PulsarBattery.Device.Tests;

[Collection(LocalConventionsCollection.Name)]
public sealed class LocalCalendarTests : IDisposable
{
    private readonly LocalConventions _conventions = new();

    public void Dispose() => _conventions.Dispose();

    [Theory]
    [InlineData(5, 20)]
    // 23 and 25 hours long.
    [InlineData(3, 29)]
    [InlineData(10, 25)]
    public void TheCalendarChangesAtLocalMidnightOnly(int month, int day)
    {
        var shown = LocalCalendar.At(At(2026, month, day));

        Assert.Equal(shown, LocalCalendar.At(At(2026, month, day, 23, 59, 59)));
        Assert.NotEqual(shown, LocalCalendar.At(At(2026, month, day).AddSeconds(-1)));
        Assert.NotEqual(shown, LocalCalendar.At(At(2026, month, day + 1)));
    }

    [Fact]
    public void AnotherTimeZoneChangesTheCalendarButReadingTheSameOneAgainDoesNot()
    {
        var now = At(2026, 5, 20, 12);
        var shown = LocalCalendar.At(now);

        SetLocalTimeZone(TimeZoneInfo.FromSerializedString(TimeZoneInfo.Local.ToSerializedString()));
        Assert.True(shown == LocalCalendar.At(now));

        SetLocalTimeZone(TimeZoneInfo.FindSystemTimeZoneById("FLE Standard Time"));
        Assert.True(shown != LocalCalendar.At(now));
    }
}
