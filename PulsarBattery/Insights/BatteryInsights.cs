using PulsarBattery.Models;
using System;
using System.Collections.Generic;
using System.Linq;

namespace PulsarBattery.Insights;

/// <summary>One charge. Unless it was observed, only a higher level in the next reading proves that it happened.</summary>
internal sealed record ChargeSession(DateTimeOffset Start, DateTimeOffset End, int FromPercentage, int ToPercentage, bool IsObserved);

/// <summary>Turns logged readings into the answers people look for: how long it lasts and when it was charged.</summary>
internal static class BatteryInsights
{
    /// <summary>Levels are derived from voltage, so they wobble slightly up and down.</summary>
    internal const int MaximumJitterPercent = 3;

    /// <summary>Two readings further apart may hide a charge and a discharge, so they say nothing about the rate.</summary>
    private static readonly TimeSpan MaximumDischargeGap = TimeSpan.FromDays(3);
    private static readonly TimeSpan MaximumChargeGap = TimeSpan.FromHours(1);
    private static readonly TimeSpan DischargeWindow = TimeSpan.FromDays(14);

    // A whole day always contains a night; shorter samples overstate the daily drain.
    private static readonly TimeSpan MinimumDischargeTime = TimeSpan.FromHours(24);
    private const int MinimumDischargePercent = 3;

    /// <summary>Valid readings of one device, oldest first, one per instant.</summary>
    public static List<BatteryReading> Chronological(IEnumerable<BatteryReading> readings, string? model, DateTimeOffset now) =>
        readings
            .Where(reading => reading.Timestamp <= now
                && reading.Percentage is >= 0 and <= 100
                && (string.IsNullOrWhiteSpace(model) || string.Equals(reading.Model, model, StringComparison.Ordinal)))
            .OrderBy(reading => reading.Timestamp)
            .DistinctBy(reading => reading.Timestamp)
            .ToList();

    /// <summary>Percent lost per hour of wall-clock time, sleeping hours included; null without enough evidence.</summary>
    public static double? DischargePerHour(IReadOnlyList<BatteryReading> chronological, DateTimeOffset now)
    {
        var elapsed = TimeSpan.Zero;
        var dropped = 0;
        for (var i = 1; i < chronological.Count; i++)
        {
            var previous = chronological[i - 1];
            var current = chronological[i];
            var gap = current.Timestamp - previous.Timestamp;
            if (previous.Timestamp < now - DischargeWindow
                || previous.IsCharging
                || current.IsCharging
                || gap > MaximumDischargeGap
                || current.Percentage - previous.Percentage > MaximumJitterPercent
                || !string.Equals(previous.Model, current.Model, StringComparison.Ordinal))
            {
                continue;
            }

            elapsed += gap;
            dropped += previous.Percentage - current.Percentage;
        }

        return elapsed >= MinimumDischargeTime && dropped >= MinimumDischargePercent
            ? dropped / elapsed.TotalHours
            : null;
    }

    public static TimeSpan? TimeToEmpty(IReadOnlyList<BatteryReading> chronological, int percentage, DateTimeOffset now) =>
        percentage > 0 && DischargePerHour(chronological, now) is double rate
            ? TimeSpan.FromHours(percentage / rate)
            : null;

    /// <summary>
    /// Uses the running charge once it has moved enough, before that earlier ones; null once it was full, even if the level settles.
    /// </summary>
    public static TimeSpan? TimeToFull(IReadOnlyList<BatteryReading> chronological, int percentage)
    {
        if (percentage >= 100)
        {
            return null;
        }

        var allRise = 0;
        var allTime = TimeSpan.Zero;
        for (var i = 0; i < chronological.Count; i++)
        {
            var first = chronological[i];
            if (!first.IsCharging)
            {
                continue;
            }

            var peak = first;
            while (i + 1 < chronological.Count && IsSameCharge(chronological[i], chronological[i + 1]))
            {
                i++;
                peak = chronological[i].Percentage > peak.Percentage ? chronological[i] : peak;
            }

            var isRunning = i == chronological.Count - 1;
            if (isRunning && peak.Percentage >= 100)
            {
                return null;
            }

            // A full battery may rest on the cable for days, so only the way up to the highest level says how fast it charges.
            var last = isRunning ? chronological[i] : peak;
            var rise = last.Percentage - first.Percentage;
            var time = last.Timestamp - first.Timestamp;
            if (isRunning && rise >= 5 && time >= TimeSpan.FromMinutes(3))
            {
                return time * ((100 - percentage) / (double)rise);
            }

            allRise += rise;
            allTime += time;
        }

        return allRise >= 10 && allTime > TimeSpan.Zero
            ? allTime * ((100 - percentage) / (double)allRise)
            : null;
    }

    private static bool IsSameCharge(BatteryReading previous, BatteryReading current) =>
        previous.IsCharging
        && current.IsCharging
        && current.Timestamp - previous.Timestamp <= MaximumChargeGap
        && previous.Percentage - current.Percentage <= MaximumJitterPercent;

    /// <summary>Charges in chronological order. Plugging in without gaining any charge does not count.</summary>
    public static List<ChargeSession> ChargeSessions(IReadOnlyList<BatteryReading> chronological)
    {
        var sessions = new List<ChargeSession>();
        for (var i = 0; i < chronological.Count; i++)
        {
            var reading = chronological[i];
            var previous = i > 0 ? chronological[i - 1] : null;
            var wasJustPluggedIn = reading.IsCharging
                && previous is { IsCharging: false }
                && reading.Timestamp - previous.Timestamp <= MaximumChargeGap;

            // Charges also happen while the PC is off, or entirely between two readings at a long log interval.
            if (previous is not null && !wasJustPluggedIn && reading.Percentage - previous.Percentage > MaximumJitterPercent)
            {
                sessions.Add(new ChargeSession(previous.Timestamp, reading.Timestamp, previous.Percentage, reading.Percentage, IsObserved: false));
            }

            if (!reading.IsCharging)
            {
                continue;
            }

            // The level right before plugging in is the honest starting point.
            var from = wasJustPluggedIn ? Math.Min(previous!.Percentage, reading.Percentage) : reading.Percentage;
            var start = reading.Timestamp;
            var to = reading.Percentage;
            while (i + 1 < chronological.Count
                && chronological[i + 1].IsCharging
                && chronological[i + 1].Timestamp - chronological[i].Timestamp <= MaximumChargeGap)
            {
                i++;
                to = Math.Max(to, chronological[i].Percentage);
            }

            if (to > from)
            {
                sessions.Add(new ChargeSession(start, chronological[i].Timestamp, from, to, IsObserved: true));
            }
        }

        return sessions;
    }
}
