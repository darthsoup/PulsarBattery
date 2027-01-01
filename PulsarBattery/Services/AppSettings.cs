using PulsarBattery.Models;
using PulsarBattery.Tools;
using System;

namespace PulsarBattery.Services;

/// <summary>Window bounds in physical pixels at the given display DPI, as last left by the user.</summary>
/// <param name="IsMaximized">The bounds are then the ones to go back to when the user restores the window.</param>
internal sealed record WindowPlacement(int X, int Y, int Width, int Height, bool IsMaximized = false, int Dpi = 96);

/// <summary>
/// Defaults are constructor parameters because source-generated JSON ignores property initializers for missing fields.
/// </summary>
/// <param name="ShowBatteryInTray">True shows the percentage in the tray icon; false shows the app icon.</param>
/// <param name="Language">Locale override (e.g. "de-DE"); null means follow the system language.</param>
/// <param name="Theme">"light" or "dark"; null means follow the Windows app mode.</param>
/// <param name="UntestedNoticeClosedFor">Model whose notice on the mouse page the user has closed.</param>
/// <param name="UseTaskbarStrip">True shows the taskbar strip; the tray icon then shows the logo, or the percentage while the strip cannot be shown.</param>
internal sealed record AppSettings(
    double PollIntervalMinutes = 1.0,
    double LogIntervalMinutes = 5.0,
    int AlertThresholdUnlockedPercent = 5,
    int AlertThresholdLockedPercent = 30,
    bool EnableBeeps = true,
    bool PlayAlarmOnAllAudioDevices = false,
    string? LowBatterySoundPath = null,
    double AlertCooldownMinutes = 20.0,
    bool MinimizeToTrayOnClose = true,
    bool HasShownTrayHint = false,
    bool ShowBatteryInTray = true,
    string? Language = null,
    string? Theme = null,
    WindowPlacement? Window = null,
    string? UntestedNoticeClosedFor = null,
    bool UseTaskbarStrip = false)
{
    public const string LightTheme = "light";
    public const string DarkTheme = "dark";

    public static AppSettings CreateDefaultsFromEnvironment()
    {
        return new AppSettings
        {
            AlertThresholdUnlockedPercent = ReadIntFromEnvironment(
                "BATTERY_LEVEL_ALERT_THRESHOLD",
                fallback: 5),
            AlertThresholdLockedPercent = ReadIntFromEnvironment(
                "BATTERY_LEVEL_ALERT_THRESHOLD_LOCKED",
                fallback: 30),
        };
    }

    public static AppSettings Sanitize(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        return settings with
        {
            PollIntervalMinutes = ClampFinite(settings.PollIntervalMinutes, 1, 120, 1),
            LogIntervalMinutes = ClampFinite(settings.LogIntervalMinutes, 1, 240, 5),
            AlertThresholdUnlockedPercent = Math.Clamp(settings.AlertThresholdUnlockedPercent, 0, 100),
            AlertThresholdLockedPercent = Math.Clamp(settings.AlertThresholdLockedPercent, 0, 100),
            AlertCooldownMinutes = ClampFinite(settings.AlertCooldownMinutes, 0, 24 * 60, 20),
            LowBatterySoundPath = string.IsNullOrWhiteSpace(settings.LowBatterySoundPath)
                ? null
                : settings.LowBatterySoundPath,
            Language = LocalizationService.NormalizeLocale(settings.Language),
            Theme = NormalizeTheme(settings.Theme),
            Window = settings.Window is { Width: > 0, Height: > 0, Dpi: > 0 } ? settings.Window : null,
            UntestedNoticeClosedFor = settings.UntestedNoticeClosedFor is { } model ? ModelName.Correct(model) : null,
        };
    }

    internal static string? NormalizeTheme(string? theme) => theme?.Trim().ToLowerInvariant() switch
    {
        LightTheme => LightTheme,
        DarkTheme => DarkTheme,
        _ => null,
    };

    private static double ClampFinite(double value, double minimum, double maximum, double fallback)
    {
        return double.IsFinite(value) ? Math.Clamp(value, minimum, maximum) : fallback;
    }

    private static int ReadIntFromEnvironment(string name, int fallback)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        return int.TryParse(raw, out var parsed) ? parsed : fallback;
    }

}

