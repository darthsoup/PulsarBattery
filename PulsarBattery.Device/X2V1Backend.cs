using System;
using System.Collections.Generic;
using System.Linq;
using HidSharp;

namespace PulsarBattery.Device;

public sealed class X2V1Backend : IHidBackend
{
    public string Name => "X2 V1";

    private const int Vid = 0x25A7;
    private const int PidWireless = 0xFA7C;
    private const int PidWired = 0xFA7B;
    private const byte OutputReportId = Legacy17Protocol.OutputReportId;
    private const byte DefaultInputReportId = 0x09;

    private static readonly HashSet<byte> InputReportIds = [0x08, 0x09];

    private static readonly byte[] Cmd03Packet = Legacy17Protocol.BuildPacket(OutputReportId, 0x03);
    private static readonly byte[] Cmd04Packet = Legacy17Protocol.BuildPacket(OutputReportId, Legacy17Protocol.CmdBattery);
    private static readonly byte[] Cmd0EPacket = Legacy17Protocol.BuildPacket(OutputReportId, 0x0E);
    private static readonly byte[] VersionPacket = Legacy17Protocol.BuildPacket(OutputReportId, Legacy17Protocol.CmdVersion);
    private static readonly byte[] DongleVersionPacket = Legacy17Protocol.BuildPacket(OutputReportId, Legacy17Protocol.CmdDongleVersion);
    private static readonly byte[] RssiPacket = Legacy17Protocol.BuildPacket(OutputReportId, Legacy17Protocol.CmdRssi);

    // Firmware is stable while connected and this path also serves the 5-second
    // BatteryMonitor loop, so successful answers are kept.
    private string? _cachedFirmware;
    private string? _cachedDongleFirmware;
    private string? _firmwareDevicePath;
    private Target? _lastTarget;
    private bool _lastTargetConfirmed;
    private Target? _lastSettingsTarget;
    private DeviceSettingField _lastSettingsWritable;

    // Pairs that gave no answer the last time they were asked; unplugging one forgets it.
    private readonly HashSet<Target> _silentTargets = [];

    private readonly Func<int, IEnumerable<HidDevice>> _enumerateDevices;

    public X2V1Backend()
        : this(HidHelpers.EnumerateDevices)
    {
    }

    internal X2V1Backend(Func<int, IEnumerable<HidDevice>> enumerateDevices)
    {
        _enumerateDevices = enumerateDevices;
    }

    public DeviceStatus? ReadBatteryStatus(bool debug, DeviceTarget? preferred = null)
    {
        var devices = GetDevices();
        if (devices.Count == 0)
        {
            _cachedFirmware = null;
            _cachedDongleFirmware = null;
            _firmwareDevicePath = null;
            _lastTarget = null;
            _lastTargetConfirmed = false;
            _silentTargets.Clear();
            ClearSettingsTarget();
            return null;
        }

        var endpoints = devices.Select(DescribeEndpoint).ToArray();
        var uniqueTarget = SelectSettingsTarget(endpoints);
        var first = preferred is null ? _lastTarget : new Target(preferred.WriterPath, preferred.ReaderPath);
        if (preferred is not null)
        {
            // It answered another reader since. Two readers that take each other's mouse for silent would never agree.
            _silentTargets.RemoveWhere(target => SameTarget(target, first));
        }

        var targets = OrderProbeTargets(endpoints, first, _silentTargets);
        _silentTargets.IntersectWith(targets);
        var answeredWriters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        (DeviceStatus Status, Target Target, bool Confirmed)? found = null;
        foreach (var target in targets)
        {
            // A receiver that answered has nothing more to say; its other readers would only time out.
            if (answeredWriters.Contains(target.WriterPath))
            {
                continue;
            }

            var askBriefly = found is not null && _silentTargets.Contains(target);
            var reading = TryReadPair(target, devices, uniqueTarget, askBriefly, debug, out var answered);
            if (answered)
            {
                answeredWriters.Add(target.WriterPath);
                _silentTargets.Remove(target);
            }
            else
            {
                _silentTargets.Add(target);
            }

            if (reading is not var (status, confirmed) || (found is not null && !status.IsMouseOnline))
            {
                continue;
            }

            found = (status, target, confirmed);
            if (status.IsMouseOnline)
            {
                break;
            }
        }

        if (found is null)
        {
            return null;
        }

        SetCurrentTarget(found.Value.Target, found.Value.Confirmed);
        return found.Value.Status;
    }

    private List<HidDevice> GetDevices() =>
        _enumerateDevices(Vid).Where(device => device.ProductID is PidWireless or PidWired).ToList();

    private (DeviceStatus Status, bool Confirmed)? TryReadPair(Target target, List<HidDevice> devices, Target? uniqueTarget, bool askBriefly, bool debug, out bool answered)
    {
        answered = false;
        var writerDevice = devices.First(d => SamePath(d.DevicePath, target.WriterPath));
        var readerDevice = devices.First(d => SamePath(d.DevicePath, target.ReaderPath));
        HidStream? writer = null;
        HidStream? reader = null;
        try
        {
            if (!writerDevice.TryOpen(out writer))
            {
                return null;
            }

            if (string.Equals(writerDevice.DevicePath, readerDevice.DevicePath, StringComparison.OrdinalIgnoreCase))
            {
                reader = writer;
            }
            else if (!readerDevice.TryOpen(out reader))
            {
                writer.Dispose();
                writer = null;
                return null;
            }

            writer.ReadTimeout = 250;
            writer.WriteTimeout = 500;
            if (reader is not null && !ReferenceEquals(reader, writer))
            {
                reader.ReadTimeout = 250;
            }

            var transportForInfo = writer!.Device.GetMaxFeatureReportLength() > 0 ? "feature" : "output";
            var maxInfoLen = Math.Max(writer.Device.GetMaxInputReportLength(), (reader ?? writer).Device.GetMaxInputReportLength());
            var info = ReadDeviceInfo(writer, reader ?? writer, transportForInfo, maxInfoLen, debug);

            // Silence can be a single missed read of the mouse in use, so the pair is asked again, but without the
            // full timeouts. The battery question covers a mouse that does not answer the identification.
            if (askBriefly && info is null
                && Exchange(writer, reader ?? writer, Cmd04Packet, Legacy17Protocol.CmdBattery, transportForInfo, debug) is null)
            {
                return null;
            }

            // The device's own connection code beats guessing from the PID, and
            // it is the only source of the link rate on this protocol.
            var decoded = info is null ? null : Legacy17Protocol.DecodeConnection(info.Value.ConnectionCode);
            var connection = decoded?.Kind
                ?? (writerDevice.ProductID == PidWired ? ConnectionKind.Wired : ConnectionKind.Dongle);
            var linkRateHz = decoded?.LinkRateHz;
            var connectionName = connection == ConnectionKind.Dongle ? HidHelpers.GetProductName(writerDevice) : null;

            if (!string.Equals(_firmwareDevicePath, writerDevice.DevicePath, StringComparison.OrdinalIgnoreCase))
            {
                _cachedFirmware = null;
                _cachedDongleFirmware = null;
                _firmwareDevicePath = writerDevice.DevicePath;
            }

            // CmdVersion answers over the dongle too; bcdDevice is the fallback, and this model NAKs
            // CmdVersion, so the fallback is the usual path here.
            _cachedFirmware ??= ReadVersion(writer!, reader ?? writer!, VersionPacket, Legacy17Protocol.CmdVersion, transportForInfo, debug);
            var firmware = _cachedFirmware
                ?? (connection == ConnectionKind.Wired ? HidHelpers.GetFirmwareFromBcd(writerDevice) : null);

            // Radio-only values, gated on the same online check the settings read uses.
            var isOffline = false;
            int? signal = null;
            string? dongleFirmware = null;
            if (connection == ConnectionKind.Dongle)
            {
                var online = Exchange(writer!, reader ?? writer!, Cmd03Packet, Legacy17Protocol.CmdOnline, transportForInfo, debug);
                isOffline = online is not null && Legacy17Protocol.ParseOnlinePayload(online) == false;
                if (online is not null && online.Length > 6 && online[2] == 0x00 && online[6] == 0x01)
                {
                    var rssi = Exchange(writer!, reader ?? writer!, RssiPacket, Legacy17Protocol.CmdRssi, transportForInfo, debug);
                    signal = rssi is null ? null : Legacy17Protocol.ParseSignalPayload(rssi);

                    _cachedDongleFirmware ??= ReadVersion(writer!, reader ?? writer!, DongleVersionPacket, Legacy17Protocol.CmdDongleVersion, transportForInfo, debug);
                    dongleFirmware = _cachedDongleFirmware;
                }
            }

            var payload = ReadBatteryCmd04(writer!, reader ?? writer!, debug, transportForInfo);
            if (payload is null)
            {
                return null;
            }

            answered = true;
            if (Legacy17Protocol.ParseBatteryPayload(payload) is not var (battery, charging, voltageMv))
            {
                if (debug)
                {
                    System.Diagnostics.Debug.WriteLine($"cmd04 parse failed data={Convert.ToHexString(payload)}");
                }

                return null;
            }

            if (debug)
            {
                System.Diagnostics.Debug.WriteLine($"cmd04 raw={battery} charging={charging} mV={voltageMv} signal={signal} data={Convert.ToHexString(payload)}");
            }

            var confirmed = SamePath(target.WriterPath, target.ReaderPath)
                || SameTarget(target, uniqueTarget)
                || info is not null;
            return (
                new DeviceStatus(battery, charging, Name, connection, connectionName, firmware, linkRateHz, voltageMv, signal, dongleFirmware, IsMouseOnline: !isOffline, Target: CreateTarget(target)),
                confirmed);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (reader is not null && !ReferenceEquals(reader, writer))
            {
                reader.Dispose();
            }

            writer?.Dispose();
        }
    }

    // EEPROM addresses. Every entry is a value/check pair except the DPI blocks (4 bytes per stage).
    private const ushort AddrSysConfig = 0x0000;   // rate, stage count, active stage
    private const ushort AddrActiveStage = 0x0004;
    private const ushort AddrLod = 0x000A;
    private const ushort AddrDpiPair1 = 0x000C;    // stages 1+2; +8 per further pair
    private const int DpiRecordLength = 4;

    /// <summary>DPI step for this sensor: stage values are stored as (raw + 1) x step.</summary>
    private const int DpiBaseStep = 50;

    // 0xA9 debounce, 0xAB motion sync, 0xAD sleep delay (decaseconds), 0xAF angle snap, 0xB1 ripple control.
    private const ushort AddrAdvParams = 0x00A9;

    // Stored polling code -> Hz. Low nibble is inverted relative to the high one; X2 V1 tops out at 1000 Hz.
    private static readonly Dictionary<byte, int> PollingRateHzByCode = new()
    {
        [0x01] = 1000,
        [0x02] = 500,
        [0x04] = 250,
        [0x08] = 125,
        [0x10] = 2000,
        [0x20] = 4000,
        [0x40] = 8000,
    };

    // 2000/4000/8000 decode on paper but are unreachable on real X2 V1 hardware, so they are not writable.
    private static readonly IReadOnlyDictionary<int, byte> PollingRateCodeByHz = new Dictionary<int, byte>
    {
        [1000] = 0x01,
        [500] = 0x02,
        [250] = 0x04,
        [125] = 0x08,
    };

    private static readonly IReadOnlyList<int> WritablePollingRatesHz = [125, 250, 500, 1000];

    // Only the two LOD codes that round-trip safely; code 0 is left unmapped.
    private static readonly IReadOnlyDictionary<int, byte> LodCodeByMm10 = new Dictionary<int, byte>
    {
        [10] = 0x01,
        [20] = 0x02,
    };

    private static readonly IReadOnlyList<int> WritableLodValuesMm10 = [10, 20];

    // Hardware-verified value set from the Pulsar cMouse V1.31 driver at the same address (0x00AD).
    private static readonly IReadOnlyList<int> WritableSleepValuesSeconds = [10, 30, 60, 300, 600, 1800];

    // Plain low-byte encoding only, until exponent scaling is confirmed for this sensor family.
    // Stored DPIs that do use the exponent bits still read back fine; this only caps writes.
    private static readonly DeviceValueRange WritableDpiRange = new(50, 12_800, 50);

    /// <summary>
    /// Reads EEPROM settings plus editor capabilities. The EEPROM is on the mouse, not the dongle, so an
    /// idle X2 V1 (it sleeps within seconds) times out every block and reports no settings, not partial data.
    /// </summary>
    public DeviceSettingsSnapshot? ReadSettingsSnapshot(bool debug)
    {
        if (_lastTarget is not null && !_lastTargetConfirmed)
        {
            return null;
        }

        var devices = GetDevices();
        var target = SelectSettingsTarget(devices.Select(DescribeEndpoint), _lastTarget);
        if (target is null)
        {
            return null;
        }

        var writerDevice = devices.First(d => SamePath(d.DevicePath, target.WriterPath));
        var readerDevice = devices.First(d => SamePath(d.DevicePath, target.ReaderPath));
        HidStream? writer = null;
        HidStream? reader = null;
        try
        {
            if (!writerDevice.TryOpen(out writer))
            {
                return null;
            }

            if (string.Equals(writerDevice.DevicePath, readerDevice.DevicePath, StringComparison.OrdinalIgnoreCase))
            {
                reader = writer;
            }
            else if (!readerDevice.TryOpen(out reader))
            {
                return null;
            }

            writer.WriteTimeout = 500;
            reader.ReadTimeout = 250;
            var transport = writerDevice.GetMaxFeatureReportLength() > 0 ? "feature" : "output";

            // Fail fast while the mouse is asleep: the EEPROM would time out
            // block by block and cost several seconds under the global lock.
            var online = Exchange(writer, reader, Legacy17Protocol.BuildPacket(OutputReportId, Legacy17Protocol.CmdOnline), Legacy17Protocol.CmdOnline, transport, debug);
            if (online is null || online[2] != 0x00 || online[6] != 0x01)
            {
                if (debug)
                {
                    System.Diagnostics.Debug.WriteLine("x2v1 settings: mouse offline, skipping EEPROM read");
                }

                return null;
            }

            var sys = ReadEepromPairs(writer, reader, transport, AddrSysConfig, 3, debug);
            var adv = ReadEepromPairs(writer, reader, transport, AddrAdvParams, 5, debug);
            var lod = ReadEepromPairs(writer, reader, transport, AddrLod, 1, debug);

            var stageCount = GetDpiStageCount(sys);
            var activeStage = Legacy17DpiCodec.DecodeActiveStage(sys?[2], stageCount);
            int? dpi = null;
            if (activeStage is int stage)
            {
                // Stages are stored two per block, four bytes each.
                var block = (ushort)(AddrDpiPair1 + (((stage - 1) / 2) * 8));
                var response = IsInDpiRegion(block, 8)
                    ? Exchange(writer, reader, Legacy17Protocol.BuildEepromReadPacket(OutputReportId, block, 8), Legacy17Protocol.CmdGetEeprom, transport, debug)
                    : null;
                if (response is not null
                    && Legacy17Protocol.TryParseEepromResponse(
                        response,
                        Legacy17Protocol.CmdGetEeprom,
                        block,
                        8,
                        out _))
                {
                    dpi = Legacy17Protocol.ParseDpiStage(response, (stage - 1) % 2, DpiBaseStep);
                }
            }

            var settings = new DeviceSettings(
                PollingRateHz: sys is not null && PollingRateHzByCode.TryGetValue(sys[0], out var hz) ? hz : null,
                DebounceMs: adv?[0] is <= 15 and byte debounce ? debounce : null,
                MotionSync: adv?[1] switch { 0 => false, 1 => true, _ => null },
                Dpi: dpi,
                DpiStage: activeStage,
                LodMm10: lod?[0] switch { 1 => 10, 2 => 20, _ => null },
                AngleSnap: adv?[3] switch { 0 => false, 1 => true, _ => null },
                RippleControl: adv?[4] switch { 0 => false, 1 => true, _ => null },
                SleepSeconds: adv?[2] is > 0 and byte sleepUnits ? sleepUnits * 10 : null);

            if (debug)
            {
                System.Diagnostics.Debug.WriteLine($"x2v1 settings: rate={settings.PollingRateHz} dpi={settings.Dpi} stage={settings.DpiStage} lod={settings.LodMm10} debounce={settings.DebounceMs} msync={settings.MotionSync} snap={settings.AngleSnap} ripple={settings.RippleControl}");
            }

            if (settings == new DeviceSettings())
            {
                return null;
            }

            var readable = DeviceSettingField.None;
            if (settings.PollingRateHz is not null) readable |= DeviceSettingField.PollingRate;
            if (settings.DebounceMs is not null) readable |= DeviceSettingField.Debounce;
            if (settings.MotionSync is not null) readable |= DeviceSettingField.MotionSync;
            if (settings.Dpi is not null) readable |= DeviceSettingField.Dpi;
            if (settings.DpiStage is not null) readable |= DeviceSettingField.DpiStage;
            if (settings.LodMm10 is not null) readable |= DeviceSettingField.Lod;
            if (settings.AngleSnap is not null) readable |= DeviceSettingField.AngleSnap;
            if (settings.RippleControl is not null) readable |= DeviceSettingField.RippleControl;
            if (settings.SleepSeconds is not null) readable |= DeviceSettingField.Sleep;

            // Gated per EEPROM sub-block, not mirroring Readable: a field is only writable when the block
            // a rollback would restore it from was itself just read successfully.
            var writable = DeviceSettingField.None;
            if (sys is not null)
            {
                writable |= DeviceSettingField.PollingRate | DeviceSettingField.DpiStage;
                if (settings.Dpi is not null)
                {
                    writable |= DeviceSettingField.Dpi;
                }
            }

            if (adv is not null)
            {
                writable |= DeviceSettingField.Debounce
                    | DeviceSettingField.MotionSync
                    | DeviceSettingField.AngleSnap
                    | DeviceSettingField.RippleControl
                    | DeviceSettingField.Sleep;
            }

            if (lod is not null)
            {
                writable |= DeviceSettingField.Lod;
            }

            writable &= readable;
            var capabilities = new DeviceSettingsCapabilities(
                readable,
                writable,
                WritablePollingRatesHz,
                WritableLodValuesMm10,
                [WritableDpiRange],
                DpiStageCount: stageCount,
                DebounceMinimumMs: 0,
                DebounceMaximumMs: 15,
                SleepValuesSeconds: WritableSleepValuesSeconds,
                WriteTrust: DeviceSettingsWriteTrust.VendorDerived,
                HasPersistentBackup: false);

            SetCurrentTarget(target, confirmed: true);
            _lastSettingsTarget = target;
            _lastSettingsWritable = writable;
            return new DeviceSettingsSnapshot(settings, capabilities, CreateTarget(target));
        }
        catch
        {
            return null;
        }
        finally
        {
            if (reader is not null && !ReferenceEquals(reader, writer))
            {
                reader.Dispose();
            }

            writer?.Dispose();
        }
    }

    public bool SupportsSettingsWrite => _lastTargetConfirmed
        && SameTarget(_lastTarget, _lastSettingsTarget)
        && _lastSettingsWritable != DeviceSettingField.None;

    /// <summary>
    /// Writes EEPROM fields, verifies each by reading back, and rolls back if any step fails.
    /// Not yet exercised on X2 V1 hardware, hence <see cref="DeviceSettingsWriteTrust.VendorDerived"/>.
    /// </summary>
    public bool ApplySettings(DeviceSettings changes, bool debug)
    {
        if (!SupportsSettingsWrite || !ValidateChanges(changes, _lastSettingsWritable))
        {
            return false;
        }

        var devices = GetDevices();
        var target = SelectSettingsTarget(devices.Select(DescribeEndpoint), _lastSettingsTarget);
        if (target is null)
        {
            ClearSettingsTarget();
            return false;
        }

        var writerDevice = devices.First(d => SamePath(d.DevicePath, target.WriterPath));
        var readerDevice = devices.First(d => SamePath(d.DevicePath, target.ReaderPath));
        HidStream? writer = null;
        HidStream? reader = null;
        try
        {
            if (!writerDevice.TryOpen(out writer))
            {
                return false;
            }

            if (SamePath(writerDevice.DevicePath, readerDevice.DevicePath))
            {
                reader = writer;
            }
            else if (!readerDevice.TryOpen(out reader))
            {
                return false;
            }

            writer.WriteTimeout = 500;
            reader.ReadTimeout = 250;
            var transport = writerDevice.GetMaxFeatureReportLength() > 0 ? "feature" : "output";

            var online = Exchange(writer, reader, Legacy17Protocol.BuildPacket(OutputReportId, Legacy17Protocol.CmdOnline), Legacy17Protocol.CmdOnline, transport, debug);
            if (online is null || online[2] != 0x00 || online[6] != 0x01)
            {
                if (debug)
                {
                    System.Diagnostics.Debug.WriteLine("x2v1 settings: mouse offline, refusing write");
                }

                return false;
            }

            var sys = ReadEepromPairs(writer, reader, transport, AddrSysConfig, 3, debug);
            var adv = ReadEepromPairs(writer, reader, transport, AddrAdvParams, 5, debug);
            var lod = ReadEepromPairs(writer, reader, transport, AddrLod, 1, debug);

            var operations = BuildOperations(writer, reader, transport, sys, adv, lod, changes, debug);
            if (operations is null)
            {
                return false;
            }

            var applied = new List<WriteOperation>();
            WriteOperation? attempted = null;
            foreach (var operation in operations)
            {
                if (operation.Desired.SequenceEqual(operation.Original))
                {
                    continue;
                }

                attempted = operation;
                if (!WriteRawBlock(writer, reader, transport, operation.Address, operation.Desired, debug))
                {
                    RollBack(writer, reader, transport, attempted, applied, debug);
                    return false;
                }

                // A corrected stage stays when the value after it fails, as in CmouseLegacyBackend.
                if (operation.Address != AddrActiveStage)
                {
                    applied.Add(operation);
                }

                attempted = null;
            }

            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (reader is not null && !ReferenceEquals(reader, writer))
            {
                reader.Dispose();
            }

            writer?.Dispose();
        }
    }

    private static bool ValidateChanges(DeviceSettings changes, DeviceSettingField writable)
    {
        var requested = DeviceSettingField.None;
        if (changes.PollingRateHz is not null) requested |= DeviceSettingField.PollingRate;
        if (changes.DebounceMs is not null) requested |= DeviceSettingField.Debounce;
        if (changes.MotionSync is not null) requested |= DeviceSettingField.MotionSync;
        if (changes.Dpi is not null) requested |= DeviceSettingField.Dpi;
        if (changes.DpiStage is not null) requested |= DeviceSettingField.DpiStage;
        if (changes.LodMm10 is not null) requested |= DeviceSettingField.Lod;
        if (changes.AngleSnap is not null) requested |= DeviceSettingField.AngleSnap;
        if (changes.RippleControl is not null) requested |= DeviceSettingField.RippleControl;
        if (changes.SleepSeconds is not null) requested |= DeviceSettingField.Sleep;
        if (requested == DeviceSettingField.None || (writable & requested) != requested)
        {
            return false;
        }

        if (changes.PollingRateHz is int rate && !PollingRateCodeByHz.ContainsKey(rate))
        {
            return false;
        }

        if (changes.DebounceMs is < 0 or > 15)
        {
            return false;
        }

        if (changes.LodMm10 is int lod && !LodCodeByMm10.ContainsKey(lod))
        {
            return false;
        }

        if (changes.SleepSeconds is int sleep && !WritableSleepValuesSeconds.Contains(sleep))
        {
            return false;
        }

        if (changes.Dpi is int dpi && !WritableDpiRange.Contains(dpi))
        {
            return false;
        }

        if (changes.DpiStage is < 1)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Reads each requested field's current pair/block so writes can be verified and rolled back exactly.
    /// </summary>
    private static List<WriteOperation>? BuildOperations(
        HidStream writer,
        HidStream reader,
        string transport,
        byte[]? sys,
        byte[]? adv,
        byte[]? lod,
        DeviceSettings changes,
        bool debug)
    {
        var operations = new List<WriteOperation>();

        if (changes.PollingRateHz is int rate)
        {
            if (sys is null)
            {
                return null;
            }

            operations.Add(new WriteOperation(
                AddrSysConfig,
                Legacy17Protocol.EncodeCheckedValue(PollingRateCodeByHz[rate]),
                Legacy17Protocol.EncodeCheckedValue(sys[0])));
        }

        if (changes.DebounceMs is int debounce)
        {
            if (adv is null)
            {
                return null;
            }

            operations.Add(new WriteOperation(
                AddrAdvParams,
                Legacy17Protocol.EncodeCheckedValue((byte)debounce),
                Legacy17Protocol.EncodeCheckedValue(adv[0])));
        }

        if (changes.MotionSync is bool motionSync)
        {
            if (adv is null)
            {
                return null;
            }

            operations.Add(new WriteOperation(
                (ushort)(AddrAdvParams + 2),
                Legacy17Protocol.EncodeCheckedValue((byte)(motionSync ? 1 : 0)),
                Legacy17Protocol.EncodeCheckedValue(adv[1])));
        }

        if (changes.SleepSeconds is int sleep)
        {
            if (adv is null)
            {
                return null;
            }

            operations.Add(new WriteOperation(
                (ushort)(AddrAdvParams + 4),
                Legacy17Protocol.EncodeCheckedValue((byte)(sleep / 10)),
                Legacy17Protocol.EncodeCheckedValue(adv[2])));
        }

        if (changes.AngleSnap is bool angleSnap)
        {
            if (adv is null)
            {
                return null;
            }

            operations.Add(new WriteOperation(
                (ushort)(AddrAdvParams + 6),
                Legacy17Protocol.EncodeCheckedValue((byte)(angleSnap ? 1 : 0)),
                Legacy17Protocol.EncodeCheckedValue(adv[3])));
        }

        if (changes.RippleControl is bool ripple)
        {
            if (adv is null)
            {
                return null;
            }

            operations.Add(new WriteOperation(
                (ushort)(AddrAdvParams + 8),
                Legacy17Protocol.EncodeCheckedValue((byte)(ripple ? 1 : 0)),
                Legacy17Protocol.EncodeCheckedValue(adv[4])));
        }

        if (changes.LodMm10 is int lodMm10)
        {
            if (lod is null)
            {
                return null;
            }

            operations.Add(new WriteOperation(
                AddrLod,
                Legacy17Protocol.EncodeCheckedValue(LodCodeByMm10[lodMm10]),
                Legacy17Protocol.EncodeCheckedValue(lod[0])));
        }

        if (changes.Dpi is null && changes.DpiStage is int stage)
        {
            if (sys is null || stage > GetDpiStageCount(sys))
            {
                return null;
            }

            operations.Add(new WriteOperation(
                AddrActiveStage,
                Legacy17DpiCodec.EncodeActiveStage(stage),
                Legacy17Protocol.EncodeCheckedValue(sys[2])));
        }

        if (changes.Dpi is int dpi)
        {
            if (sys is null
                || changes.GetDpiTargetStage(Legacy17DpiCodec.DecodeActiveStage(sys[2], GetDpiStageCount(sys))) is not int targetStage)
            {
                return null;
            }

            var stageIndex = targetStage - 1;
            var blockAddress = (ushort)(AddrDpiPair1 + ((stageIndex / 2) * 8) + ((stageIndex % 2) * 4));
            if (!IsInDpiRegion(blockAddress, DpiRecordLength))
            {
                return null;
            }

            var original = ReadRawBlock(writer, reader, transport, blockAddress, DpiRecordLength, debug);
            if (original is null)
            {
                return null;
            }

            // Plain low-byte encoding only, matching WritableDpiRange (no exponent bits).
            var raw = (byte)((dpi / DpiBaseStep) - 1);
            var desired = new byte[DpiRecordLength];
            desired[0] = raw;
            desired[1] = raw;
            desired[2] = 0x00;
            desired[3] = Legacy17Protocol.Checksum(desired.AsSpan(0, 3));

            // Only for a register that is one behind the last stage, see DecodeActiveStage.
            if (sys[2] != stageIndex)
            {
                operations.Add(new WriteOperation(
                    AddrActiveStage,
                    Legacy17DpiCodec.EncodeActiveStage(targetStage),
                    Legacy17Protocol.EncodeCheckedValue(sys[2])));
            }

            operations.Add(new WriteOperation(blockAddress, desired, original));
        }

        return operations;
    }

    /// <summary>Zero when the mouse reports more stages than the DPI region holds: the count cannot be trusted then.</summary>
    private static int GetDpiStageCount(byte[]? sys) => sys?[1] is <= Legacy17DpiCodec.StageCount and var count ? count : 0;

    /// <summary>What follows the last stage belongs to other settings and must never be taken for a DPI value.</summary>
    internal static bool IsInDpiRegion(int address, int length) =>
        address >= AddrDpiPair1 && address + length <= AddrDpiPair1 + (Legacy17DpiCodec.StageCount * DpiRecordLength);

    private static byte[]? ReadRawBlock(HidStream writer, HidStream reader, string transport, ushort address, int length, bool debug)
    {
        var response = Exchange(
            writer,
            reader,
            Legacy17Protocol.BuildEepromReadPacket(OutputReportId, address, (byte)length),
            Legacy17Protocol.CmdGetEeprom,
            transport,
            debug);
        return response is not null
            && Legacy17Protocol.TryParseEepromResponse(response, Legacy17Protocol.CmdGetEeprom, address, length, out var data)
            ? data
            : null;
    }

    private static bool WriteRawBlock(HidStream writer, HidStream reader, string transport, ushort address, byte[] desired, bool debug)
    {
        var packet = Legacy17Protocol.BuildEepromWritePacket(OutputReportId, address, desired);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var response = Exchange(writer, reader, packet, Legacy17Protocol.CmdSetEeprom, transport, debug);
            if (response is null || !Legacy17Protocol.MatchesWriteAck(response, address, desired))
            {
                continue;
            }

            var readBack = ReadRawBlock(writer, reader, transport, address, desired.Length, debug);
            if (readBack is not null && readBack.SequenceEqual(desired))
            {
                return true;
            }
        }

        return false;
    }

    private static void RollBack(
        HidStream writer,
        HidStream reader,
        string transport,
        WriteOperation? attempted,
        IReadOnlyList<WriteOperation> applied,
        bool debug)
    {
        if (attempted is not null)
        {
            TryRestore(writer, reader, transport, attempted, debug);
        }

        for (var i = applied.Count - 1; i >= 0; i--)
        {
            TryRestore(writer, reader, transport, applied[i], debug);
        }
    }

    private static void TryRestore(HidStream writer, HidStream reader, string transport, WriteOperation operation, bool debug)
    {
        if (!WriteRawBlock(writer, reader, transport, operation.Address, operation.Original, debug) && debug)
        {
            System.Diagnostics.Debug.WriteLine($"x2v1 rollback verification failed address=0x{operation.Address:X4}");
        }
    }

    private sealed record WriteOperation(ushort Address, byte[] Desired, byte[] Original);

    private static byte[]? ReadEepromPairs(HidStream writer, HidStream reader, string transport, ushort address, int pairs, bool debug)
    {
        var length = pairs * 2;
        var response = Exchange(
            writer,
            reader,
            Legacy17Protocol.BuildEepromReadPacket(OutputReportId, address, (byte)length),
            Legacy17Protocol.CmdGetEeprom,
            transport,
            debug);
        if (response is null
            || !Legacy17Protocol.TryParseEepromResponse(
                response,
                Legacy17Protocol.CmdGetEeprom,
                address,
                length,
                out var data))
        {
            return null;
        }

        var values = new byte[pairs];
        for (var i = 0; i < pairs; i++)
        {
            var value = data[i * 2];
            var check = data[(i * 2) + 1];
            if (((value + check) & 0xFF) != 0x55)
            {
                return null;
            }

            values[i] = value;
        }

        return values;
    }

    private static byte[]? Exchange(HidStream writer, HidStream reader, byte[] packet, byte expectedCmd, string transport, bool debug)
    {
        try
        {
            var maxLength = reader.Device.GetMaxInputReportLength();
            HidHelpers.DrainInput(reader, 4, maxLength);
            HidHelpers.SendReport(writer, packet, transport);
            System.Threading.Thread.Sleep(15);

            var response = Legacy17Protocol.ReadResponse(
                reader,
                expectedCmd,
                timeoutSeconds: 0.6,
                InputReportIds,
                normalizeReportId: DefaultInputReportId,
                bareReportFilter: b => b == expectedCmd,
                debug,
                maxLength,
                idleSleepMs: 10,
                responseFilter: response => expectedCmd != Legacy17Protocol.CmdGetEeprom
                    || (response[3] == packet[3] && response[4] == packet[4] && response[5] == packet[5]));
            return response is not null && Legacy17Protocol.HasValidChecksum(response)
                ? response
                : null;
        }
        catch
        {
            return null;
        }
    }

    internal sealed record Endpoint(string Path, int ProductId, int FeatureLength, int InputLength, int OutputLength = 0);

    internal sealed record Target(string WriterPath, string ReaderPath);

    /// <summary>
    /// Pairs that can carry a frame, best guess first and silent ones last, because those cost seconds of timeouts.
    /// A wired product id means the mouse itself is plugged in, so its receiver has nothing left to report.
    /// </summary>
    internal static IReadOnlyList<Target> OrderProbeTargets(
        IEnumerable<Endpoint> endpoints,
        Target? lastTarget,
        IReadOnlyCollection<Target> silentTargets)
    {
        var available = GetDistinctEndpoints(endpoints);
        return available
            .Where(writer => Math.Max(writer.FeatureLength, writer.OutputLength) >= MinimumFrameLength)
            .SelectMany(writer => available
                .Where(reader => reader.ProductId == writer.ProductId && reader.InputLength >= MinimumFrameLength)
                .OrderBy(reader => reader.Path)
                .Select(reader => (writer.ProductId, Target: new Target(writer.Path, reader.Path))))
            .OrderBy(pair => silentTargets.Contains(pair.Target))
            .ThenByDescending(pair => pair.ProductId == PidWired)
            .ThenByDescending(pair => SameTarget(pair.Target, lastTarget))
            .ThenByDescending(pair => SamePath(pair.Target.WriterPath, pair.Target.ReaderPath))
            .Select(pair => pair.Target)
            .ToArray();
    }

    private static Endpoint[] GetDistinctEndpoints(IEnumerable<Endpoint> endpoints) => endpoints
        .Where(endpoint => !string.IsNullOrWhiteSpace(endpoint.Path))
        .DistinctBy(endpoint => endpoint.Path, StringComparer.OrdinalIgnoreCase)
        .ToArray();

    internal static Target? SelectSettingsTarget(IEnumerable<Endpoint> endpoints, Target? requiredTarget = null)
    {
        var available = GetDistinctEndpoints(endpoints);
        var writers = available.Where(endpoint => endpoint.FeatureLength == PacketLength).ToArray();
        var readers = available.Where(endpoint => endpoint.InputLength == PacketLength).ToArray();

        Endpoint? writer;
        Endpoint? reader;
        if (requiredTarget is not null)
        {
            writer = writers.FirstOrDefault(endpoint => SamePath(endpoint.Path, requiredTarget.WriterPath));
            reader = readers.FirstOrDefault(endpoint => SamePath(endpoint.Path, requiredTarget.ReaderPath));
        }
        else
        {
            // HID paths do not identify which separate collections belong to one physical mouse.
            // Discover only an unambiguous pair; subsequent operations keep those exact paths.
            writer = writers.Length == 1 ? writers[0] : null;
            reader = readers.Length == 1 ? readers[0] : null;
        }

        return writer is not null && reader is not null && writer.ProductId == reader.ProductId
            ? new Target(writer.Path, reader.Path)
            : null;
    }

    private static Endpoint DescribeEndpoint(HidDevice device) => new(
        device.DevicePath,
        device.ProductID,
        SafeLength(device.GetMaxFeatureReportLength),
        SafeLength(device.GetMaxInputReportLength),
        SafeLength(device.GetMaxOutputReportLength));

    private DeviceTarget CreateTarget(Target target) => new(Name, target.WriterPath, target.ReaderPath);

    private static bool SamePath(string left, string right)
        => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static bool SameTarget(Target? left, Target? right)
        => left is not null && right is not null
            && SamePath(left.WriterPath, right.WriterPath)
            && SamePath(left.ReaderPath, right.ReaderPath);

    private void SetCurrentTarget(Target target, bool confirmed)
    {
        if (!confirmed || !SameTarget(_lastTarget, target))
        {
            ClearSettingsTarget();
        }

        _lastTarget = target;
        _lastTargetConfirmed = confirmed;
    }

    private void ClearSettingsTarget()
    {
        _lastSettingsTarget = null;
        _lastSettingsWritable = DeviceSettingField.None;
    }

    private static int SafeLength(Func<int> get)
    {
        try { return get(); }
        catch { return 0; }
    }

    private const int PacketLength = 17;

    // Some collections deliver the frame without its report ID.
    private const int MinimumFrameLength = PacketLength - 1;

    /// <summary>
    /// Queries device identification with a fresh random challenge; null on no answer or a failed
    /// cross-check, so callers fall back to PID-based guessing.
    /// </summary>
    private static (int ModelId, byte ConnectionCode, byte DongleType)? ReadDeviceInfo(
        HidStream writer,
        HidStream reader,
        string transport,
        int maxLength,
        bool debug)
    {
        Span<byte> challenge = stackalloc byte[4];
        System.Random.Shared.NextBytes(challenge);

        try
        {
            HidHelpers.DrainInput(reader, 4, maxLength);
            HidHelpers.SendReport(writer, Legacy17Protocol.BuildInfoPacket(OutputReportId, challenge), transport);
            System.Threading.Thread.Sleep(20);

            var payload = Legacy17Protocol.ReadResponse(
                reader,
                Legacy17Protocol.CmdInfo,
                timeoutSeconds: 0.6,
                InputReportIds,
                normalizeReportId: DefaultInputReportId,
                bareReportFilter: static b => b == Legacy17Protocol.CmdInfo,
                debug,
                maxLength,
                idleSleepMs: 10);

            if (payload is null || !Legacy17Protocol.HasValidChecksum(payload))
            {
                return null;
            }

            var info = Legacy17Protocol.ParseInfoPayload(payload, challenge);
            if (debug)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"cmd01 info model=0x{info?.ModelId:X4} conn=0x{info?.ConnectionCode:X2} data={Convert.ToHexString(payload)}");
            }

            return info;
        }
        catch
        {
            return null;
        }
    }

    private static byte[]? ReadBatteryCmd04(HidStream writer, HidStream reader, bool debug, string transport)
    {
        var maxLen = Math.Max(writer.Device.GetMaxInputReportLength(), reader.Device.GetMaxInputReportLength());
        HidHelpers.DrainInput(reader, 6, maxLen);

        byte[]? Attempt(double timeoutSeconds)
        {
            HidHelpers.SendReport(writer, Cmd04Packet, transport);
            System.Threading.Thread.Sleep(20);
            return ReadCmd04Response(reader, timeoutSeconds, debug, maxLen);
        }

        byte[]? payload;
        try
        {
            payload = Attempt(0.8);
        }
        catch
        {
            payload = null;
        }

        if (payload is null)
        {
            foreach (var warmup in BuildWarmupSequence())
            {
                try
                {
                    HidHelpers.SendReport(writer, warmup, transport);
                }
                catch
                {
                    break;
                }

                System.Threading.Thread.Sleep(10);
            }

            try
            {
                payload = Attempt(1.2);
            }
            catch
            {
                payload = null;
            }
        }

        return payload;
    }

    /// <summary>
    /// Reads firmware over the wire; unlike bcdDevice this answers behind the dongle, where the
    /// descriptor would only expose the receiver's own version.
    /// </summary>
    private static string? ReadVersion(HidStream writer, HidStream reader, byte[] packet, byte expectedCmd, string transport, bool debug)
    {
        try
        {
            var response = Exchange(writer, reader, packet, expectedCmd, transport, debug);
            return response is null ? null : Legacy17Protocol.ParseVersionPayload(response);
        }
        catch
        {
            return null;
        }
    }

    private static byte[]? ReadCmd04Response(HidStream reader, double timeoutSeconds, bool debug, int maxLen)
    {
        return Legacy17Protocol.ReadResponse(
            reader,
            Legacy17Protocol.CmdBattery,
            timeoutSeconds,
            InputReportIds,
            normalizeReportId: DefaultInputReportId,
            bareReportFilter: static b => b == Legacy17Protocol.CmdBattery,
            debug,
            maxLen,
            idleSleepMs: 10);
    }

    private static IEnumerable<byte[]> BuildWarmupSequence()
    {
        yield return BuildCmd01Packet();
        yield return Cmd03Packet;
        yield return Cmd0EPacket;
    }

    private static byte[] BuildCmd01Packet()
    {
        // Deliberately 16 bytes (not 17 like the other packets). This
        // preserves the byte-exact captured warmup packet.
        var nonce = (uint)(DateTime.UtcNow.Ticks & 0xFFFFFFFF);
        Span<byte> body = stackalloc byte[15];
        body.Clear();
        body[0] = OutputReportId;
        body[1] = 0x01;
        body[5] = 0x08;
        BitConverter.TryWriteBytes(body[6..10], nonce);

        var result = new byte[16];
        body.CopyTo(result);
        result[15] = Legacy17Protocol.Checksum(body);
        return result;
    }
}
