using PulsarBattery.Tools;
using System;
using System.Globalization;

namespace PulsarBattery.Insights;

/// <summary>Words for estimates and points in time, rounded to the precision they actually have.</summary>
internal static class DurationText
{
    public static string Percent(int value) => string.Format(CultureInfo.CurrentCulture, Loc.T("{0}%"), value);

    /// <summary>"about 9 days": estimates never pretend to know the minute.</summary>
    public static string About(TimeSpan duration)
    {
        if (duration < TimeSpan.FromMinutes(5))
        {
            return Loc.T("a few minutes");
        }

        if (duration < TimeSpan.FromMinutes(55))
        {
            return Format("about {0} minutes", (int)(Math.Round(duration.TotalMinutes / 5) * 5));
        }

        if (duration < TimeSpan.FromHours(36))
        {
            var hours = Math.Max(1, (int)Math.Round(duration.TotalHours));
            return hours == 1 ? Loc.T("about 1 hour") : Format("about {0} hours", hours);
        }

        var days = (int)Math.Round(duration.TotalDays);
        return days > 60 ? Loc.T("more than 2 months") : Format("about {0} days", days);
    }

    /// <summary>A measured length such as "35 min", "1 h 20 min" or "3 days".</summary>
    public static string Exact(TimeSpan duration)
    {
        var minutes = Math.Max(1, (int)Math.Round(duration.TotalMinutes));
        if (minutes < 60)
        {
            return Format("{0} min", minutes);
        }

        if (minutes < 36 * 60)
        {
            return minutes % 60 == 0
                ? Format("{0} h", minutes / 60)
                : string.Format(CultureInfo.CurrentCulture, Loc.T("{0} h {1} min"), minutes / 60, minutes % 60);
        }

        return Format("{0} days", (int)Math.Round(minutes / (24.0 * 60)));
    }

    /// <summary>"just now", "12 min ago", "today at 14:05", "yesterday at 14:05", then the date.</summary>
    public static string Ago(DateTimeOffset moment, DateTimeOffset now)
    {
        var elapsed = now - moment;
        if (elapsed >= TimeSpan.Zero && elapsed < TimeSpan.FromMinutes(1))
        {
            return Loc.T("just now");
        }

        if (elapsed >= TimeSpan.Zero && elapsed < TimeSpan.FromHours(1))
        {
            return Format("{0} min ago", (int)elapsed.TotalMinutes);
        }

        var local = moment.ToLocalTime();
        var time = Time(local);
        var days = (now.ToLocalTime().Date - local.Date).Days;
        return days switch
        {
            0 => string.Format(CultureInfo.CurrentCulture, Loc.T("today at {0}"), time),
            1 => string.Format(CultureInfo.CurrentCulture, Loc.T("yesterday at {0}"), time),
            _ => string.Format(CultureInfo.CurrentCulture, Loc.T("{0} at {1}"), ShortDate(local), time),
        };
    }

    /// <summary>"Last seen 12 min ago"; a level without a known time is only called the last known one.</summary>
    public static string LastSeen(DateTimeOffset? moment, DateTimeOffset now) => moment is { } seen
        ? string.Format(CultureInfo.CurrentCulture, Loc.T("Last seen {0}"), Ago(seen, now))
        : Loc.T("Last known battery level");

    /// <summary>"today", "yesterday" or "6 days ago", counted in calendar days.</summary>
    public static string DaysAgo(DateTimeOffset moment, DateTimeOffset now)
    {
        var days = (now.ToLocalTime().Date - moment.ToLocalTime().Date).Days;
        return days <= 0 ? Loc.T("today") : days == 1 ? Loc.T("yesterday") : Format("{0} days ago", days);
    }

    /// <summary>"Today", "Yesterday" or "Thursday, December 24" in the language of the interface.</summary>
    public static string Day(DateTime date, DateTime today)
    {
        var days = (today - date).Days;
        if (days is 0 or 1)
        {
            return Loc.T(days == 0 ? "Today" : "Yesterday");
        }

        var culture = LocalizationService.TextCulture;
        var pattern = culture.DateTimeFormat.MonthDayPattern;
        return date.Year == today.Year
            ? date.ToString("dddd, " + pattern, culture)
            : date.ToString("D", culture);
    }

    public static string Time(DateTimeOffset moment) => moment.ToLocalTime().ToString("t", CultureInfo.CurrentCulture);

    /// <summary>"Dec 24" or "24. Dez": the culture's own order with a short month.</summary>
    public static string ShortDate(DateTimeOffset moment)
    {
        var culture = LocalizationService.TextCulture;
        var pattern = culture.DateTimeFormat.MonthDayPattern.Replace("MMMM", "MMM", StringComparison.Ordinal);
        return moment.ToLocalTime().ToString(pattern, culture);
    }

    private static string Format(string key, int value) =>
        string.Format(CultureInfo.CurrentCulture, Loc.T(key), value);
}
