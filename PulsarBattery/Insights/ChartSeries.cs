using PulsarBattery.Models;
using PulsarBattery.Tools;
using System;
using System.Collections.Generic;
using System.Globalization;

namespace PulsarBattery.Insights;

/// <summary>One vertical grid line; the label may be empty when it would not fit its neighbours.</summary>
internal readonly record struct ChartTick(DateTimeOffset At, string Label);

/// <summary>Consecutive readings; <c>IsGap</c> marks a bridge across time without readings.</summary>
internal sealed record ChartSegment(IReadOnlyList<BatteryReading> Readings, bool IsGap);

/// <summary>Everything the chart draws that can be decided without pixels.</summary>
internal static class ChartSeries
{
    private static readonly int[] HourSteps = [1, 2, 3, 4, 6, 12, 24];
    private static readonly int[] DaySteps = [1, 2, 3, 5, 7, 14, 30, 60, 90, 180];

    /// <summary>The longest pause that still counts as continuous logging at the configured intervals.</summary>
    public static TimeSpan MaximumGap(double pollMinutes, double logMinutes)
    {
        var poll = double.IsFinite(pollMinutes) ? Math.Clamp(pollMinutes, 1, 120) : 1;
        var log = double.IsFinite(logMinutes) ? Math.Clamp(logMinutes, 1, 240) : 5;
        return TimeSpan.FromMinutes(Math.Max(15, Math.Ceiling(log / poll) * poll * 3));
    }

    /// <summary>
    /// Splits readings at pauses and model changes, bridges pauses of one model and drops points inside flat stretches.
    /// </summary>
    public static List<ChartSegment> Segments(IReadOnlyList<BatteryReading> chronological, TimeSpan maximumGap)
    {
        var segments = new List<ChartSegment>();
        var run = new List<BatteryReading>();
        foreach (var reading in chronological)
        {
            if (run.Count > 0)
            {
                var previous = run[^1];
                var sameModel = string.Equals(previous.Model, reading.Model, StringComparison.Ordinal);
                if (!sameModel || reading.Timestamp - previous.Timestamp > maximumGap)
                {
                    segments.Add(new ChartSegment(run, IsGap: false));
                    if (sameModel)
                    {
                        segments.Add(new ChartSegment([previous, reading], IsGap: true));
                    }

                    run = [];
                }
            }

            // Only the ends of a flat stretch shape the line; weeks of history shrink to a tenth without a visible change.
            if (run.Count > 1 && run[^1].Percentage == reading.Percentage && run[^2].Percentage == reading.Percentage)
            {
                run[^1] = reading;
            }
            else
            {
                run.Add(reading);
            }
        }

        if (run.Count > 0)
        {
            segments.Add(new ChartSegment(run, IsGap: false));
        }

        return segments;
    }

    /// <summary>
    /// The first, lowest, highest and last reading of every step. With a step of one pixel they draw the same line as all readings.
    /// </summary>
    public static List<BatteryReading> Thin(IReadOnlyList<BatteryReading> chronological, TimeSpan step)
    {
        var kept = new List<BatteryReading>();
        for (var start = 0; start < chronological.Count;)
        {
            var (lowest, highest, end) = (start, start, start + 1);
            for (; end < chronological.Count && chronological[end].Timestamp - chronological[start].Timestamp < step; end++)
            {
                lowest = chronological[end].Percentage < chronological[lowest].Percentage ? end : lowest;
                highest = chronological[end].Percentage > chronological[highest].Percentage ? end : highest;
            }

            for (var i = start; i < end; i++)
            {
                if (i == start || i == lowest || i == highest || i == end - 1)
                {
                    kept.Add(chronological[i]);
                }
            }

            start = end;
        }

        return kept;
    }

    /// <summary>
    /// Leaves out charges that end within one step of an earlier one and add no new level; a loose cable makes thousands of them.
    /// </summary>
    public static List<ChargeSession> ThinCharges(IReadOnlyList<ChargeSession> chronological, TimeSpan step)
    {
        var kept = new List<ChargeSession>();
        var drawn = new Dictionary<bool, ChargeSession>();
        foreach (var session in chronological)
        {
            var covered = session;
            if (drawn.TryGetValue(session.IsObserved, out var last) && session.End - last.End < step)
            {
                covered = last with
                {
                    FromPercentage = Math.Min(last.FromPercentage, session.FromPercentage),
                    ToPercentage = Math.Max(last.ToPercentage, session.ToPercentage),
                };
                if (covered == last)
                {
                    continue;
                }
            }

            drawn[session.IsObserved] = covered;
            kept.Add(session);
        }

        return kept;
    }

    /// <summary>
    /// The next reading at least <paramref name="distance"/> away; direction is -1 for earlier, 1 for later. Stops at either end.
    /// </summary>
    public static int Step(IReadOnlyList<BatteryReading> chronological, int index, int direction, TimeSpan distance)
    {
        var next = index;
        while (next + direction >= 0 && next + direction < chronological.Count)
        {
            next += direction;
            if ((chronological[next].Timestamp - chronological[index].Timestamp).Duration() >= distance)
            {
                break;
            }
        }

        return next;
    }

    /// <summary>Grid lines on round local times: hours up to four days, calendar days beyond that.</summary>
    public static List<ChartTick> Ticks(DateTimeOffset from, DateTimeOffset to, int maximum)
    {
        var ticks = new List<ChartTick>();
        var span = to - from;
        if (span <= TimeSpan.Zero || maximum < 1)
        {
            return ticks;
        }

        var hourly = span <= TimeSpan.FromDays(4);
        var step = hourly
            ? TimeSpan.FromHours(Pick(HourSteps, span.TotalHours, maximum))
            : TimeSpan.FromDays(Pick(DaySteps, span.TotalDays, maximum));
        var weekdays = span <= TimeSpan.FromDays(7);
        var culture = LocalizationService.TextCulture;
        var start = from.ToLocalTime();

        // Counting back from today keeps the newest midnight on the grid for every step size.
        var anchor = to.ToLocalTime().Date;
        while (anchor > start.DateTime)
        {
            anchor -= hourly ? TimeSpan.FromDays(1) : step;
        }

        for (var local = anchor; ; local += step)
        {
            // Building each tick from local wall time keeps midnight at midnight across clock changes.
            var at = new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Local)).ToLocalTime();
            if (at > to)
            {
                return ticks;
            }

            // The hour skipped in spring falls onto the following one, which already has its line.
            if (at < from || (ticks.Count > 0 && at <= ticks[^1].At))
            {
                continue;
            }

            var label = hourly && at.TimeOfDay != TimeSpan.Zero ? HourLabel(at.DateTime)
                : weekdays ? at.ToString("ddd", culture)
                : DurationText.ShortDate(at);
            ticks.Add(new ChartTick(at, label));
        }
    }

    private static int Pick(int[] steps, double span, int maximum)
    {
        foreach (var step in steps)
        {
            if (span / step <= maximum)
            {
                return step;
            }
        }

        return steps[^1];
    }

    private static string HourLabel(DateTime local)
    {
        var culture = CultureInfo.CurrentCulture;
        var uses12Hours = culture.DateTimeFormat.ShortTimePattern.Contains('t', StringComparison.Ordinal);
        return local.ToString(uses12Hours && local.Minute == 0 ? "h tt" : "t", culture);
    }
}
