using System.Globalization;
using System.Reflection;
using PulsarBattery.Models;
using PulsarBattery.Tools;

namespace PulsarBattery.Device.Tests;

/// <summary>For tests that replace the interface language or the time zone, which belong to the whole process.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LocalConventionsCollection
{
    public const string Name = "Local conventions";
}

/// <summary>Runs a test in a fixed language and regional format, and in the time zone of Berlin with its clock changes.</summary>
internal sealed class LocalConventions : IDisposable
{
    private readonly CultureInfo _originalCulture = CultureInfo.CurrentCulture;

    public LocalConventions(string language = "en-US", string regionalFormat = "en-GB")
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(regionalFormat);
        LocalizationService.Initialize(language);
        SetLocalTimeZone(TimeZoneInfo.FindSystemTimeZoneById("W. Europe Standard Time"));
        Assert.Equal(TimeSpan.FromHours(2), new DateTimeOffset(new DateTime(2026, 7, 1)).Offset);
    }

    /// <summary>A local wall-clock time.</summary>
    public static DateTimeOffset At(int year, int month, int day, int hour = 0, int minute = 0, int second = 0) =>
        new(new DateTime(year, month, day, hour, minute, second, DateTimeKind.Local));

    public static BatteryReading Reading(DateTimeOffset at, int percentage, bool isCharging = false, string model = "X2") =>
        new(at, percentage, isCharging, model);

    public void Dispose()
    {
        TimeZoneInfo.ClearCachedData();
        CultureInfo.CurrentCulture = _originalCulture;
        LocalizationService.Initialize("en-US");
    }

    // .NET has no public way to replace the local zone, and build servers run in UTC, which never changes its clock.
    private static void SetLocalTimeZone(TimeZoneInfo zone)
    {
        TimeZoneInfo.ClearCachedData();
        var cache = typeof(TimeZoneInfo).GetField("s_cachedData", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
        var local = cache?.GetType().GetField("_localTimeZone", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.True(local is not null, "This .NET version keeps the local time zone elsewhere.");
        local.SetValue(cache, zone);
    }
}
