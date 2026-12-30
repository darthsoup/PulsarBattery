using PulsarBattery.Models;
using PulsarBattery.Tools;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;

namespace PulsarBattery.Insights;

/// <summary>One discharge within a day, or one whole charge, instead of a row per reading.</summary>
public sealed partial class HistoryEntry : INotifyPropertyChanged
{
    private DateTimeOffset _reachedAt;

    internal HistoryEntry(BatteryReading first, int fromPercentage)
    {
        Start = first.Timestamp;
        End = first.Timestamp;
        _reachedAt = first.Timestamp;
        FromPercentage = fromPercentage;
        Percentage = first.Percentage;
        IsCharging = first.IsCharging;
        Model = first.Model;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public DateTimeOffset Start { get; }

    public DateTimeOffset End { get; private set; }

    public int FromPercentage { get; }

    /// <summary>The latest level; for a charge the highest one, because a full battery settles on the cable.</summary>
    public int Percentage { get; private set; }

    public bool IsCharging { get; }

    public string Model { get; }

    /// <summary>Set while the history covers more than one device, so a single mouse is not named on every row.</summary>
    public bool ShowsModel { get; internal set; }

    public string LevelText => DurationText.Percent(Percentage);

    public string TimeText
    {
        get
        {
            var start = DurationText.Time(Start);
            var end = DurationText.Time(End);
            return start == end ? start : $"{start} \u2013 {end}";
        }
    }

    // Screen readers skip the dash between two times or call it by its name.
    private string SpokenTimeText
    {
        get
        {
            var start = DurationText.Time(Start);
            var end = DurationText.Time(End);
            return start == end ? start : string.Format(CultureInfo.CurrentCulture, Loc.T("{0} to {1}"), start, end);
        }
    }

    public string Description
    {
        get
        {
            var from = DurationText.Percent(FromPercentage);
            var text = IsCharging
                ? Percentage > FromPercentage
                    ? string.Format(CultureInfo.CurrentCulture, Loc.T("Charged from {0} in {1}"), from, DurationText.Exact(_reachedAt - Start))
                    : Loc.T(Percentage >= 100 ? "Fully charged" : "Charging")
                : Percentage < FromPercentage
                    ? string.Format(CultureInfo.CurrentCulture, Loc.T("Down from {0}"), from)
                    : Loc.T("On battery");
            return ShowsModel ? $"{Model}, {text}" : text;
        }
    }

    /// <summary>The name of the list item for screen readers, for example "76%, Down from 81%, 14:05 to 18:20".</summary>
    public override string ToString() => $"{LevelText}, {Description}, {SpokenTimeText}";

    internal void Extend(BatteryReading reading)
    {
        End = reading.Timestamp;
        if (!IsCharging || reading.Percentage > Percentage)
        {
            Percentage = reading.Percentage;
            _reachedAt = reading.Timestamp;
        }
    }

    internal bool IsSameStretch(HistoryEntry other) =>
        Start == other.Start
        && IsCharging == other.IsCharging
        && FromPercentage == other.FromPercentage
        && string.Equals(Model, other.Model, StringComparison.Ordinal);

    internal void UpdateFrom(HistoryEntry other)
    {
        if (End == other.End && Percentage == other.Percentage && _reachedAt == other._reachedAt && ShowsModel == other.ShowsModel)
        {
            return;
        }

        End = other.End;
        Percentage = other.Percentage;
        _reachedAt = other._reachedAt;
        ShowsModel = other.ShowsModel;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }
}

/// <summary>One local calendar day of history, newest entry first.</summary>
public sealed partial class HistoryDay : ObservableCollection<object>
{
    private string _summary = string.Empty;

    internal HistoryDay(DateTime date)
    {
        Date = date;
    }

    public DateTime Date { get; }

    internal TimeZoneInfo Zone { get; } = TimeZoneInfo.Local;

    public string Title => DurationText.Day(Date, LocalCalendar.At(DateTimeOffset.Now).Today);

    public string Summary
    {
        get => _summary;
        internal set
        {
            if (_summary != value)
            {
                _summary = value;
                OnPropertyChanged(new PropertyChangedEventArgs(nameof(Summary)));
            }
        }
    }

    /// <summary>The name of the group for screen readers.</summary>
    public override string ToString() => Title;

    internal void RefreshTitle() => OnPropertyChanged(new PropertyChangedEventArgs(nameof(Title)));
}

/// <summary>Groups readings into days, discharges and charges, so weeks of polling read like a diary.</summary>
internal static class HistoryTimeline
{
    // A longer pause between two charging readings is a second charge, not one very slow one.
    private static readonly TimeSpan MaximumChargeGap = TimeSpan.FromHours(1);

    /// <summary>Builds the days newest first from readings in any order.</summary>
    public static List<HistoryDay> Build(IEnumerable<BatteryReading> readings)
    {
        var chronological = BatteryInsights.Chronological(readings, model: null, DateTimeOffset.MaxValue);
        var showsModel = chronological.Exists(reading => !string.Equals(reading.Model, chronological[0].Model, StringComparison.Ordinal));
        var days = new List<HistoryDay>();
        HistoryDay? day = null;
        HistoryEntry? entry = null;
        BatteryReading? previous = null;
        var used = 0;

        foreach (var reading in chronological)
        {
            var date = reading.Timestamp.ToLocalTime().Date;

            // A charge across midnight stays one row. A mouse on the cable that is full, or there longer than any charge takes, gets one a day.
            var isSameCharge = entry is { IsCharging: true, Percentage: < 100 } && Continues(entry, reading)
                && reading.Timestamp - entry.Start < TimeSpan.FromHours(12);
            if (day is null || (day.Date != date && !isSameCharge))
            {
                Complete(day, showsModel ? 0 : used);
                day = new HistoryDay(date);
                days.Insert(0, day);
                entry = null;
                used = 0;
            }

            // Overnight drain belongs to the day on which it was noticed. Small rises are jitter and cancel out small drops.
            if (previous is { IsCharging: false } && !reading.IsCharging
                && reading.Percentage - previous.Percentage <= BatteryInsights.MaximumJitterPercent
                && string.Equals(previous.Model, reading.Model, StringComparison.Ordinal))
            {
                used += previous.Percentage - reading.Percentage;
            }

            if (entry is not null && Continues(entry, reading))
            {
                entry.Extend(reading);
            }
            else
            {
                entry = new HistoryEntry(reading, StartingLevel(previous, reading)) { ShowsModel = showsModel };
                day.Insert(0, entry);
            }

            previous = reading;
        }

        Complete(day, showsModel ? 0 : used);
        return days;
    }

    /// <summary>Applies a rebuilt timeline in place, so new readings neither flicker nor lose the scroll position.</summary>
    public static void Merge(ObservableCollection<HistoryDay> target, IReadOnlyList<HistoryDay> source)
    {
        // Another time zone changes every row, and can take the newest day away: removing the first group of a long
        // scrolled list crashes WinUI, so the list starts over.
        if (source.Count > 0 && target.Count > 0 && (target[0].Date > source[0].Date || !target[0].Zone.Equals(source[0].Zone)))
        {
            target.Clear();
        }

        for (var i = 0; i < source.Count; i++)
        {
            var day = source[i];
            while (i < target.Count && target[i].Date != day.Date && !source.Any(other => other.Date == target[i].Date))
            {
                target.RemoveAt(i);
            }

            if (i >= target.Count || target[i].Date != day.Date)
            {
                target.Insert(i, day);
                continue;
            }

            MergeEntries(target[i], day);
            target[i].Summary = day.Summary;
            target[i].RefreshTitle();
        }

        while (target.Count > source.Count)
        {
            target.RemoveAt(target.Count - 1);
        }
    }

    private static void MergeEntries(HistoryDay target, HistoryDay source)
    {
        for (var i = 0; i < source.Count; i++)
        {
            var entry = (HistoryEntry)source[i];
            var match = -1;
            for (var j = i; j < target.Count && match < 0; j++)
            {
                match = ((HistoryEntry)target[j]).IsSameStretch(entry) ? j : -1;
            }

            if (match < 0)
            {
                target.Insert(i, entry);
                continue;
            }

            while (match-- > i)
            {
                target.RemoveAt(i);
            }

            ((HistoryEntry)target[i]).UpdateFrom(entry);
        }

        while (target.Count > source.Count)
        {
            target.RemoveAt(target.Count - 1);
        }
    }

    private static bool Continues(HistoryEntry entry, BatteryReading reading)
    {
        if (entry.IsCharging != reading.IsCharging || !string.Equals(entry.Model, reading.Model, StringComparison.Ordinal))
        {
            return false;
        }

        return entry.IsCharging
            ? reading.Timestamp - entry.End <= MaximumChargeGap
                && entry.Percentage - reading.Percentage <= BatteryInsights.MaximumJitterPercent
            : reading.Percentage - entry.Percentage <= BatteryInsights.MaximumJitterPercent;
    }

    // A charge starts at the level before plugging in, a day at the level of the evening before, as in its total.
    private static int StartingLevel(BatteryReading? previous, BatteryReading reading) =>
        previous is { IsCharging: false }
        && (reading.IsCharging
            ? previous.Percentage < reading.Percentage && reading.Timestamp - previous.Timestamp <= MaximumChargeGap
            : reading.Percentage - previous.Percentage <= BatteryInsights.MaximumJitterPercent)
        && string.Equals(previous.Model, reading.Model, StringComparison.Ordinal)
            ? previous.Percentage
            : reading.Percentage;

    private static void Complete(HistoryDay? day, int used)
    {
        if (day is not null)
        {
            day.Summary = used > 0
                ? string.Format(CultureInfo.CurrentCulture, Loc.T("{0} used"), DurationText.Percent(used))
                : string.Empty;
        }
    }
}
