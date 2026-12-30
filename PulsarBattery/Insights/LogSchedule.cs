using System;

namespace PulsarBattery.Insights;

/// <summary>Decides when a routine reading belongs into the history.</summary>
internal static class LogSchedule
{
    /// <summary>
    /// Reads take a varying time, so a poll can arrive slightly early; an exact comparison would skip to the next poll.
    /// </summary>
    public static bool IsDue(TimeSpan sinceLastLog, double logIntervalMinutes, double pollIntervalMinutes)
    {
        var tolerance = TimeSpan.FromSeconds(Math.Min(30, pollIntervalMinutes * 30));
        return sinceLastLog < TimeSpan.Zero || sinceLastLog >= TimeSpan.FromMinutes(logIntervalMinutes) - tolerance;
    }
}
