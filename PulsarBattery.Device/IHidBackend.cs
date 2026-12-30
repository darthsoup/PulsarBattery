namespace PulsarBattery.Device;

public interface IHidBackend
{
    string Name { get; }

    /// <param name="preferred">Asked first; null for the mouse this backend found last. Any other one still counts.</param>
    DeviceStatus? ReadBatteryStatus(bool debug, DeviceTarget? preferred = null);

    /// <summary>
    /// Reads settings plus the ranges and capabilities needed for a safe editor. Null when the mouse does
    /// not answer or its protocol has no settings.
    /// </summary>
    DeviceSettingsSnapshot? ReadSettingsSnapshot(bool debug) => null;

    bool SupportsSettingsWrite => false;

    /// <summary>
    /// Applies every non-null field and verifies it by reading back; true only when all were confirmed.
    /// A Dpi must come with its <see cref="DeviceSettings.DpiStage"/> and is refused once another stage is active.
    /// </summary>
    bool ApplySettings(DeviceSettings changes, bool debug) => false;
}
