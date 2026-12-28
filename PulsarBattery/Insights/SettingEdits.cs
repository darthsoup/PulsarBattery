using PulsarBattery.Device;
using System.Collections.Generic;

namespace PulsarBattery.Insights;

/// <summary>
/// Changes of the mouse settings on their way to the mouse, oldest first. A newer value for the same setting
/// replaces the waiting one, and every edit holds exactly one setting (a DPI value also names its stage).
/// </summary>
internal sealed class SettingEdits
{
    private readonly List<DeviceSettings> _waiting = [];
    private DeviceSettings? _inFlight;

    public void Add(DeviceSettings edit)
    {
        // A waiting DPI value can only be written while its stage is active, so the switch to that stage must stay.
        if (Field(edit) != DeviceSettingField.DpiStage || !_waiting.Exists(other => other.Dpi is not null))
        {
            _waiting.RemoveAll(other => Field(other) == Field(edit) && (edit.Dpi is null || other.DpiStage == edit.DpiStage));
        }

        _waiting.Add(edit);
    }

    /// <summary>Hands out the oldest edit; it stays visible in <see cref="ApplyTo"/> until <see cref="Finish"/>.</summary>
    public DeviceSettings? Start()
    {
        if (_waiting.Count == 0)
        {
            return null;
        }

        _inFlight = _waiting[0];
        _waiting.RemoveAt(0);
        return _inFlight;
    }

    public void Finish() => _inFlight = null;

    public void Clear()
    {
        _waiting.Clear();
        _inFlight = null;
    }

    /// <summary>What the interface shows: the values the mouse confirmed, with every unfinished edit on top.</summary>
    public DeviceSettings ApplyTo(DeviceSettings confirmed)
    {
        var shown = _inFlight is null ? confirmed : Merge(confirmed, _inFlight);
        foreach (var edit in _waiting)
        {
            shown = Merge(shown, edit);
        }

        return shown;
    }

    /// <summary>Every stage has its own DPI, so after a switch the value is unknown until the mouse reports it.</summary>
    public static DeviceSettings Merge(DeviceSettings values, DeviceSettings edit) => new(
        edit.PollingRateHz ?? values.PollingRateHz,
        edit.DebounceMs ?? values.DebounceMs,
        edit.MotionSync ?? values.MotionSync,
        edit.Dpi ?? (edit.DpiStage is null || edit.DpiStage == values.DpiStage ? values.Dpi : null),
        edit.DpiStage ?? values.DpiStage,
        edit.LodMm10 ?? values.LodMm10,
        edit.AngleSnap ?? values.AngleSnap,
        edit.RippleControl ?? values.RippleControl,
        edit.SleepSeconds ?? values.SleepSeconds);

    public static bool IsAlreadyIn(DeviceSettings values, DeviceSettings edit) => Merge(values, edit) == values;

    public static DeviceSettingField Field(DeviceSettings edit) =>
        edit.PollingRateHz is not null ? DeviceSettingField.PollingRate
        : edit.DebounceMs is not null ? DeviceSettingField.Debounce
        : edit.MotionSync is not null ? DeviceSettingField.MotionSync
        : edit.Dpi is not null ? DeviceSettingField.Dpi
        : edit.DpiStage is not null ? DeviceSettingField.DpiStage
        : edit.LodMm10 is not null ? DeviceSettingField.Lod
        : edit.AngleSnap is not null ? DeviceSettingField.AngleSnap
        : edit.RippleControl is not null ? DeviceSettingField.RippleControl
        : edit.SleepSeconds is not null ? DeviceSettingField.Sleep
        : DeviceSettingField.None;
}
