using PulsarBattery.Device;
using PulsarBattery.Tools;
using System;
using System.Collections.Generic;
using System.Linq;

namespace PulsarBattery.Services;

public sealed class PulsarBatteryReader
{
    public record BatteryStatus(
        int Percentage,
        bool IsCharging,
        string Model,
        ConnectionKind Connection = ConnectionKind.Unknown,
        string? ConnectionName = null,
        string? FirmwareVersion = null,
        int? LinkRateHz = null,
        int? VoltageMv = null,
        int? SignalStrength = null,
        string? DongleFirmwareVersion = null,
        int? ProtocolModelId = null,
        bool IsMouseOnline = true,
        DeviceTarget? Target = null);

    /// <summary>The mouse that answered last. Readers that share it settle on one mouse, wherever each of them looked before.</summary>
    internal sealed class MouseChoice
    {
        public int Backend { get; set; }

        public DeviceTarget? Target { get; set; }
    }

    private static readonly object GlobalReadLock = new();

    // One for all readers of the app, so the monitor warns about the same mouse the window shows.
    private static readonly MouseChoice AppChoice = new();

    private readonly IReadOnlyList<IHidBackend> _backends;
    private readonly MouseChoice _choice;
    private IHidBackend? _activeBackend;
    private (IHidBackend Backend, DeviceTarget Target)? _settingsMouse;
    private DeviceTarget? _reportedMouse;

    public PulsarBatteryReader()
        : this(DeviceRegistry.CreateBackends(), AppChoice)
    {
    }

    internal PulsarBatteryReader(IReadOnlyList<IHidBackend> backends, MouseChoice choice)
    {
        _backends = backends;
        _choice = choice;
    }

    public BatteryStatus? ReadBatteryStatus(bool debug = false)
    {
        lock (GlobalReadLock)
        {
            if (FindMouse(_backends[_choice.Backend], _choice.Target, debug) is not { } status)
            {
                return null;
            }

            if (status.IsMouseOnline)
            {
                _reportedMouse = status.Target;
            }
            else if (status.Target != _reportedMouse)
            {
                // A repeated level counts as a missed read of the mouse on the page, so settings must not move on to this one.
                _activeBackend = null;
            }

            return new BatteryStatus(status.Percentage, status.IsCharging, status.Model, status.Connection, status.ConnectionName, status.FirmwareVersion, status.LinkRateHz, status.VoltageMv, status.SignalStrength, status.DongleFirmwareVersion, status.ProtocolModelId, status.IsMouseOnline, status.Target);
        }
    }

    /// <summary>
    /// Applies non-null fields and returns whether every change was confirmed. Null when nothing was sent: the mouse is
    /// gone or read-only, or the status or settings read last came from another one.
    /// </summary>
    /// <param name="target">The mouse the change was made for, from the snapshot that was shown then.</param>
    public bool? ApplyDeviceSettings(DeviceSettings changes, DeviceTarget target, bool debug = false)
    {
        lock (GlobalReadLock)
        {
            // A change can wait while another mouse of the same model takes over; only the connection tells them apart.
            if (_settingsMouse is not var (backend, settingsTarget)
                || settingsTarget != target
                || _reportedMouse != target
                || FindReportedMouse(debug) != backend)
            {
                return null;
            }

            try
            {
                // A backend forgets what it may write as soon as it has met another mouse, even one that only sleeps.
                if (!backend.SupportsSettingsWrite && backend.ReadSettingsSnapshot(debug)?.Target != target)
                {
                    return null;
                }

                return backend.SupportsSettingsWrite ? backend.ApplySettings(changes, debug) : null;
            }
            catch (Exception ex)
            {
                LogBackendFailure(backend, "settings write", ex);
                return false;
            }
        }
    }

    /// <summary>Settings of the mouse that the last battery read reported; null when it does not answer.</summary>
    public DeviceSettingsSnapshot? ReadDeviceSettingsSnapshot(bool debug = false)
    {
        lock (GlobalReadLock)
        {
            // Status, settings and writes must stay on one backend: shared dongle PIDs make an
            // independent rescan unsafe when two Pulsar devices are connected.
            if (FindReportedMouse(debug) is not { } backend)
            {
                return null;
            }

            try
            {
                var snapshot = backend.ReadSettingsSnapshot(debug);

                // While the mouse sleeps the page keeps its last values editable, and an edit must still reach it.
                if (snapshot is not null)
                {
                    _settingsMouse = (backend, snapshot.Target);
                }

                return snapshot;
            }
            catch (Exception ex)
            {
                LogBackendFailure(backend, "settings read", ex);
                return null;
            }
        }
    }

    /// <summary>One missed read clears the active backend while the page still accepts edits, so its mouse is looked for again.</summary>
    private IHidBackend? FindReportedMouse(bool debug)
    {
        if (_activeBackend is null
            && _settingsMouse is var (backend, target)
            && FindMouse(backend, target, debug) is { } found
            && found.Target != _reportedMouse)
        {
            // Only a status read may introduce another mouse: the page still shows the old one, and its next edit would follow.
            _activeBackend = null;
        }

        return _activeBackend;
    }

    /// <summary>
    /// Asks the given mouse first, so a dead receiver of another protocol cannot cost its timeouts on every read.
    /// Only a mouse in use ends the search: one on the cable always answers and would hide it for good.
    /// </summary>
    private DeviceStatus? FindMouse(IHidBackend firstBackend, DeviceTarget? firstTarget, bool debug)
    {
        DeviceStatus? found = null;
        _activeBackend = null;
        foreach (var (index, backend) in _backends.Index().OrderByDescending(entry => entry.Item == firstBackend))
        {
            DeviceStatus? status = null;
            try
            {
                status = backend.ReadBatteryStatus(debug, backend == firstBackend ? firstTarget : null);
            }
            catch (Exception ex)
            {
                LogBackendFailure(backend, "battery read", ex);
            }

            if (status is null || status.Presence <= found?.Presence)
            {
                continue;
            }

            found = status;
            _activeBackend = backend;
            (_choice.Backend, _choice.Target) = (index, status.Target);
            if (status.Presence == MousePresence.InUse)
            {
                break;
            }
        }

        return found;
    }

    private static void LogBackendFailure(IHidBackend backend, string operation, Exception exception)
    {
        Log.Error(
            nameof(PulsarBatteryReader),
            $"{operation} failed in {backend.GetType().Name}: {exception}");
    }
}
