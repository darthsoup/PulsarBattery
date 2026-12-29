using PulsarBattery.Device;
using PulsarBattery.Tools;
using System;
using System.Globalization;

namespace PulsarBattery.Insights;

/// <summary>Names and values of the mouse settings in the words of the interface.</summary>
internal static class SettingText
{
    public static string Name(DeviceSettingField field) => field switch
    {
        DeviceSettingField.PollingRate => Loc.T("Polling rate"),
        DeviceSettingField.Debounce => Loc.T("Debounce time"),
        DeviceSettingField.MotionSync => Loc.T("Motion sync"),
        DeviceSettingField.Dpi => Loc.T("DPI"),
        DeviceSettingField.DpiStage => Loc.T("DPI stage"),
        DeviceSettingField.Lod => Loc.T("Lift-off distance (LOD)"),
        DeviceSettingField.AngleSnap => Loc.T("Angle snapping"),
        DeviceSettingField.RippleControl => Loc.T("Ripple control"),
        DeviceSettingField.Sleep => Loc.T("Sleep timer"),
        _ => throw new ArgumentOutOfRangeException(nameof(field)),
    };

    /// <summary>The setting a change is about. Every stage has its own DPI, so there the stage is part of the name.</summary>
    public static string Name(DeviceSettings change)
    {
        var name = Name(SettingEdits.Field(change));
        return change is { Dpi: not null, DpiStage: int stage } ? $"{name} ({Format("Stage {0}", stage)})" : name;
    }

    /// <summary>"30 s", "2 min" or "1 min 30 s": some mice store any multiple of ten seconds.</summary>
    public static string Duration(int seconds) =>
        seconds < 60 ? Format("{0} s", seconds)
        : seconds % 60 == 0 ? Format("{0} min", seconds / 60)
        : Format("{0} min {1} s", seconds / 60, seconds % 60);

    public static string Millimeters(int tenths) => $"{(tenths / 10.0).ToString("0.0", LocalizationService.TextCulture)} mm";

    private static string Format(string key, params object[] values) =>
        string.Format(CultureInfo.CurrentCulture, Loc.T(key), values);
}
