using System;

namespace PulsarBattery.Insights;

/// <summary>What "today", "yesterday" and the clock times on a page refer to; once it changes, they are out of date.</summary>
internal readonly record struct LocalCalendar(DateTime Today, TimeZoneInfo Zone)
{
    public static LocalCalendar At(DateTimeOffset now) => new(now.ToLocalTime().Date, TimeZoneInfo.Local);
}
