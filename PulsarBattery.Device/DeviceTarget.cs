namespace PulsarBattery.Device;

/// <summary>
/// The one mouse connection something was read from. Equal only for the same protocol, HID collections and model,
/// so two mice of one model stay apart. The members are internal because device paths are never shown or logged.
/// </summary>
public sealed record DeviceTarget
{
    internal DeviceTarget(string protocol, string writerPath, string readerPath, int? modelId = null)
    {
        Protocol = protocol;
        // Windows does not promise one spelling of a device path.
        WriterPath = writerPath.ToUpperInvariant();
        ReaderPath = readerPath.ToUpperInvariant();
        ModelId = modelId;
    }

    internal string Protocol { get; }

    internal string WriterPath { get; }

    internal string ReaderPath { get; }

    internal int? ModelId { get; }
}
