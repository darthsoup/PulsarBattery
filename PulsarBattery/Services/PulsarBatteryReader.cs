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
        int? ProtocolModelId = null);

    private static readonly object GlobalReadLock = new();

    // One for all readers, so the monitor warns about the same mouse the window shows.
    private static int _lastAnsweringBackend;

    private readonly IReadOnlyList<IHidBackend> _backends;
    private IHidBackend? _activeBackend;
    private IHidBackend? _settingsBackend;
    private (string Model, int? ProtocolModelId)? _reportedMouse;

    public PulsarBatteryReader()
        : this(DeviceRegistry.CreateBackends())
    {
    }

    internal PulsarBatteryReader(IReadOnlyList<IHidBackend> backends)
    {
        _backends = backends;
    }

    public BatteryStatus? ReadBatteryStatus(bool debug = false)
    {
        lock (GlobalReadLock)
        {
            if (FindMouse(debug) is not { } status)
            {
                return null;
            }

            _reportedMouse = (status.Model, status.ProtocolModelId);
            return new BatteryStatus(status.Percentage, status.IsCharging, status.Model, status.Connection, status.ConnectionName, status.FirmwareVersion, status.LinkRateHz, status.VoltageMv, status.SignalStrength, status.DongleFirmwareVersion, status.ProtocolModelId);
        }
    }

    /// <summary>
    /// Applies non-null fields to the mouse whose settings were read last. Null when it is gone or read-only,
    /// else whether every change was applied and confirmed.
    /// </summary>
    public bool? ApplyDeviceSettings(DeviceSettings changes, bool debug = false)
    {
        lock (GlobalReadLock)
        {
            // One missed read clears the active backend while the page still accepts edits.
            if (_activeBackend is null && FindMouse(debug) is { } found && (found.Model, found.ProtocolModelId) != _reportedMouse)
            {
                // Only a status read may introduce another mouse: the page still shows the old one, and its next edit would follow.
                _activeBackend = null;
                return null;
            }

            if (_settingsBackend is not { } backend || backend != _activeBackend)
            {
                return null;
            }

            try
            {
                return backend.SupportsSettingsWrite ? backend.ApplySettings(changes, debug) : null;
            }
            catch (Exception ex)
            {
                LogBackendFailure(backend, "settings write", ex);
                return false;
            }
        }
    }

    /// <summary>Settings of the mouse that answered the last battery read; null when none did.</summary>
    public DeviceSettingsSnapshot? ReadDeviceSettingsSnapshot(bool debug = false)
    {
        lock (GlobalReadLock)
        {
            // Status, settings and writes must stay on one backend: shared dongle PIDs make an
            // independent rescan unsafe when two Pulsar devices are connected.
            if (_activeBackend is not { } backend)
            {
                return null;
            }

            try
            {
                var snapshot = backend.ReadSettingsSnapshot(debug);

                // While the mouse sleeps the page keeps its last values editable, and an edit must still reach it.
                if (snapshot is not null)
                {
                    _settingsBackend = backend;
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

    /// <summary>
    /// Asks the backend that answered last first, so a dead receiver of another protocol cannot cost its timeouts
    /// on every read. Only a mouse in use ends the search: one on the cable always answers and would hide it for good.
    /// </summary>
    private DeviceStatus? FindMouse(bool debug)
    {
        DeviceStatus? found = null;
        _activeBackend = null;
        foreach (var index in Enumerable.Range(0, _backends.Count).OrderByDescending(index => index == _lastAnsweringBackend).ToArray())
        {
            var backend = _backends[index];
            DeviceStatus? status = null;
            try
            {
                status = backend.ReadBatteryStatus(debug);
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
            _lastAnsweringBackend = index;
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
