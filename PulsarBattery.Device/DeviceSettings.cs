namespace PulsarBattery.Device;

/// <summary>
/// On-device configuration. Null means the protocol does not expose the value; in
/// <c>ApplySettings</c> requests it means "leave unchanged".
/// </summary>
/// <param name="DpiStage">The active stage, counted from 1. In a write request that also has a Dpi: the stage this value was shown for.</param>
/// <param name="SleepSeconds">Idle delay before sleep; stored on-device in 10-second units.</param>
public sealed record DeviceSettings(
    int? PollingRateHz = null,
    int? DebounceMs = null,
    bool? MotionSync = null,
    int? Dpi = null,
    int? DpiStage = null,
    int? LodMm10 = null,
    bool? AngleSnap = null,
    bool? RippleControl = null,
    int? SleepSeconds = null)
{
    /// <summary>
    /// The stage a DPI change may be written to, or null to refuse it: the DPI button on the mouse can switch
    /// stages after the last read, and the write would then overwrite a stage nobody was looking at.
    /// </summary>
    internal int? GetDpiTargetStage(int? activeStage) => DpiStage == activeStage ? activeStage : null;
}
