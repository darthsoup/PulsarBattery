using PulsarBattery.Device;
using System;
using System.Collections.Generic;
using System.Linq;

namespace PulsarBattery.Insights;

/// <param name="Change">Holds exactly one setting; a DPI value also names the stage it was chosen for.</param>
/// <param name="Target">The mouse whose settings were on screen, the only one the change may be written to.</param>
internal sealed record SettingEdit(DeviceSettings Change, DeviceTarget Target)
{
    public DeviceSettingField Field => SettingEdits.Field(Change);

    /// <summary>Every stage has its own DPI, so values for two stages are two settings.</summary>
    public bool IsSameSetting(SettingEdit other) =>
        Field == other.Field && (Field != DeviceSettingField.Dpi || Change.DpiStage == other.Change.DpiStage);
}

/// <summary>
/// Changes of the mouse settings on their way to the mouse, oldest first. A newer edit replaces an older one of the
/// same setting, whether that one still waits, is being written or has failed.
/// </summary>
internal sealed class SettingEdits
{
    private readonly List<SettingEdit> _waiting = [];
    private readonly List<SettingEdit> _failed = [];
    private SettingEdit? _inFlight;

    /// <summary>What was not changed and has not been chosen anew since, latest last.</summary>
    public IReadOnlyList<SettingEdit> Failed => _failed;

    public void Add(SettingEdit edit)
    {
        _failed.RemoveAll(edit.IsSameSetting);

        // A waiting DPI value can only be written while its stage is active, so the switch to that stage must stay.
        if (edit.Field != DeviceSettingField.DpiStage || !_waiting.Exists(other => other.Field == DeviceSettingField.Dpi))
        {
            _waiting.RemoveAll(edit.IsSameSetting);
        }

        _waiting.Add(edit);
    }

    /// <summary>Hands out the oldest edit; it stays visible in <see cref="ApplyTo"/> until it is finished or has failed.</summary>
    public SettingEdit? Start()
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

    /// <summary>Ends the started edit without success. False when a newer choice made it pointless, so nobody needs to know.</summary>
    public bool Fail()
    {
        var edit = _inFlight!;
        _inFlight = null;

        // An older failure of this setting was forgotten when the edit was added, so one that is there now is newer.
        if (_waiting.Exists(edit.IsSameSetting) || _failed.Exists(edit.IsSameSetting))
        {
            return false;
        }

        _failed.Add(edit);
        return true;
    }

    /// <summary>Counts every waiting edit for another mouse than this one as failed, so it is never written here.</summary>
    public void GiveUpOthers(DeviceTarget? target)
    {
        foreach (var edit in _waiting.FindAll(edit => edit.Target != target))
        {
            _waiting.Remove(edit);
            _failed.RemoveAll(edit.IsSameSetting);
            _failed.Add(edit);
        }
    }

    /// <summary>Takes out the failed changes that this mouse can accept now, in the order in which it accepts them.</summary>
    /// <param name="canWrite">A change of any other setting stays failed, so its notice does not vanish unwritten.</param>
    /// <param name="activeStage">The stage to end with, unless switching to another one had failed as well.</param>
    public IReadOnlyList<DeviceSettings> TakeFailed(DeviceTarget target, Func<DeviceSettingField, bool> canWrite, int? activeStage)
    {
        var taken = _failed.FindAll(edit => edit.Target == target && canWrite(edit.Field));
        List<DeviceSettings> changes = [];
        foreach (var edit in taken.OrderBy(edit => edit.Field switch
        {
            DeviceSettingField.DpiStage => 2,
            DeviceSettingField.Dpi => 1,
            _ => 0,
        }))
        {
            // The mouse only takes a DPI value for its active stage.
            if (edit.Change is { Dpi: not null, DpiStage: int stage })
            {
                changes.Add(new DeviceSettings(DpiStage: stage));
            }

            changes.Add(edit.Change);
        }

        if (changes is [.., { Dpi: not null }] && activeStage is not null)
        {
            changes.Add(new DeviceSettings(DpiStage: activeStage));
        }

        _failed.RemoveAll(taken.Contains);
        return changes;
    }

    public void ForgetFailed() => _failed.Clear();

    public void Clear()
    {
        _waiting.Clear();
        _inFlight = null;
    }

    /// <summary>What the interface shows: the values the mouse confirmed, with every unfinished edit on top.</summary>
    public DeviceSettings ApplyTo(DeviceSettings confirmed)
    {
        var shown = _inFlight is null ? confirmed : Merge(confirmed, _inFlight.Change);
        foreach (var edit in _waiting)
        {
            shown = Merge(shown, edit.Change);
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

    /// <summary>Whether the mouse reports another value than the edit. A missing value or the DPI of another stage says nothing.</summary>
    public static bool IsContradictedBy(DeviceSettings reported, DeviceSettings edit) =>
        !IsAlreadyIn(Merge(edit, reported), edit) && (edit.Dpi is null || edit.DpiStage == reported.DpiStage);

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
