using PulsarBattery.Insights;

namespace PulsarBattery.Device.Tests;

public sealed class LogScheduleTests
{
    [Theory]
    // A read that is slightly faster than the last one must not cost a whole poll.
    [InlineData(59.95, 1, 1, true)]
    [InlineData(299.5, 5, 1, true)]
    [InlineData(7199.9, 120, 120, true)]
    [InlineData(300, 5, 1, true)]
    // The poll before the due one stays out.
    [InlineData(240, 5, 1, false)]
    [InlineData(29, 1, 1, false)]
    [InlineData(1800, 240, 120, false)]
    [InlineData(0, 1, 1, false)]
    // A clock that was set back must not stop the history until it has caught up.
    [InlineData(-1, 5, 1, true)]
    [InlineData(-86400, 240, 1, true)]
    public void ReadingsAreLoggedOncePerInterval(double secondsSinceLastLog, double logMinutes, double pollMinutes, bool isDue)
    {
        Assert.Equal(isDue, LogSchedule.IsDue(TimeSpan.FromSeconds(secondsSinceLastLog), logMinutes, pollMinutes));
    }
}
