using System;
using System.Collections.Generic;
using System.Linq;
using HidSharp;

namespace PulsarBattery.Device;

/// <summary>
/// Sonix 64-byte feature-report protocol (X2 V3/eS, X3, Xlite V4): [direction, category, register, sub, 0, 0,
/// values...] with a LE 16-bit sum of bytes 0..61 at 62..63. Reads set register bit 7; responses are async
/// (0x05 = pending), so exchanges poll until the category/register/sub echo matches.
/// </summary>
internal static class Sonix64Protocol
{
    // Wire-format packet length excluding the report ID byte.
    public const int PacketLength = 64;

    private static readonly byte[] FirmwareQuery = [0x01, 0x87, 0x04];
    private static readonly byte[] LivePollingRateQuery = [0x01, 0x89, 0x02];
    private static readonly byte[] BatteryQuery = [0x08, 0x81, 0x01];
    private static readonly byte[] ChargingStateQuery = [0x08, 0x82, 0x01];
    private static readonly byte[] ConnectionTypeQuery = [0x08, 0x83, 0x01];
    private static readonly byte[] PollingRateQuery = [0x08, 0x85, 0x03];
    private static readonly byte[] MotionSyncQuery = [0x07, 0x85, 0x02];
    private static readonly byte[] DebounceQuery = [0x04, 0x83, 0x03];
    private static readonly byte[] DpiQuery = [0x05, 0x82, 0x05];
    private static readonly byte[] DpiStageQuery = [0x05, 0x81, 0x02];
    private static readonly byte[] LodQuery = [0x07, 0x82, 0x03];
    private static readonly byte[] AngleSnapQuery = [0x07, 0x84, 0x02];
    private static readonly byte[] RippleControlQuery = [0x07, 0x83, 0x02];

    private static readonly byte[] DpiStageWrite = [0x05, 0x01, 0x02];
    private static readonly byte[] MotionSyncWrite = [0x07, 0x05, 0x02];
    private static readonly byte[] DebounceWrite = [0x04, 0x03, 0x03];
    private static readonly byte[] DpiWrite = [0x05, 0x02, 0x05];
    private static readonly byte[] LodWrite = [0x07, 0x02, 0x03];
    private static readonly byte[] AngleSnapWrite = [0x07, 0x04, 0x02];
    private static readonly byte[] RippleControlWrite = [0x07, 0x03, 0x02];
    private static readonly byte[] PollingRateWrite = [0x01, 0x09, 0x02];

    // Stored polling register (08 85 03) is about 30000 / Hz. It does NOT track the live rate: it keeps
    // the boot/profile value even after on-mouse or software switches.
    private static readonly Dictionary<byte, int> PollingRateByValue = new()
    {
        [240] = 125,
        [120] = 250,
        [60] = 500,
        [30] = 1000,
        [15] = 2000,
        [8] = 4000,
        [4] = 8000,
    };

    // Live-rate register (01 89 02) and write command (01 09 02) share an ascending power-of-two code per
    // rate: 0x01 is 125 Hz, applied instantly. The reversed table in older captures is wrong for this device.
    private static readonly Dictionary<int, byte> PollingRateCodeByHz = new()
    {
        [125] = 0x01,
        [250] = 0x02,
        [500] = 0x04,
        [1000] = 0x08,
        [2000] = 0x10,
        [4000] = 0x20,
        [8000] = 0x40,
    };

    private static readonly Dictionary<byte, int> PollingRateHzByCode = new()
    {
        [0x01] = 125,
        [0x02] = 250,
        [0x04] = 500,
        [0x08] = 1000,
        [0x10] = 2000,
        [0x20] = 4000,
        [0x40] = 8000,
    };

    public static IReadOnlyCollection<int> SupportedPollingRates => PollingRateCodeByHz.Keys;

    /// <summary>Firmware register: b6 = minor, b7 = major, hex-formatted like bcdDevice ("01.25").</summary>
    public static string? ReadFirmwareVersion(HidStream stream, bool debug)
    {
        var wire = Query(stream, FirmwareQuery, debug);
        if (wire is null || (wire[6] == 0 && wire[7] == 0))
        {
            return null;
        }

        return $"{wire[7]:X2}.{wire[6]:X2}";
    }

    public static int? ReadBatteryPercent(HidStream stream, bool debug)
    {
        var wire = Query(stream, BatteryQuery, debug);
        if (wire is null || wire[6] > 100)
        {
            return null;
        }

        return wire[6];
    }

    /// <summary>
    /// Connection register: 2/3 = wired 1k/8k, 0/1/4/5 = wireless 1k/4k/2k/8k. Do NOT use for wired-vs-dongle:
    /// it reports the last-established radio link, staying "wireless 4k" on a genuinely wired eS with no dongle.
    /// </summary>
    public static int? ReadConnection(HidStream stream, bool debug)
    {
        var wire = Query(stream, ConnectionTypeQuery, debug);
        if (wire is null)
        {
            return null;
        }

        return wire[6] switch
        {
            0 => 1000,
            1 => 4000,
            4 => 2000,
            5 => 8000,
            2 => 1000,
            3 => 8000,
            _ => null,
        };
    }

    /// <summary>
    /// Not usable for charging detection: b6 stayed 0 on a wired eS while the percentage was visibly
    /// climbing, so it does not track charge current. Kept for future reverse-engineering.
    /// </summary>
    public static bool? ReadChargingState(HidStream stream, bool debug)
    {
        var wire = Query(stream, ChargingStateQuery, debug);
        if (wire is null || wire[6] > 1)
        {
            return null;
        }

        return wire[6] == 1;
    }

    /// <summary>
    /// Current polling rate: the live register (which tracks on-mouse switching) before the stored profile.
    /// </summary>
    public static int? ReadPollingRateHz(HidStream stream, bool debug)
    {
        var live = ReadLivePollingRateHz(stream, debug);
        if (live is not null)
        {
            return live;
        }

        var wire = Query(stream, PollingRateQuery, debug);
        if (wire is null)
        {
            return null;
        }

        return PollingRateByValue.TryGetValue(wire[7], out var hz) ? hz : null;
    }

    public static int? ReadLivePollingRateHz(HidStream stream, bool debug)
    {
        var wire = Query(stream, LivePollingRateQuery, debug);
        if (wire is null)
        {
            return null;
        }

        return PollingRateHzByCode.TryGetValue(wire[7], out var hz) ? hz : null;
    }

    public static bool? ReadMotionSync(HidStream stream, bool debug)
        => ReadBoolAt7(stream, MotionSyncQuery, debug);

    public static bool? ReadAngleSnap(HidStream stream, bool debug)
        => ReadBoolAt7(stream, AngleSnapQuery, debug);

    public static bool? ReadRippleControl(HidStream stream, bool debug)
        => ReadBoolAt7(stream, RippleControlQuery, debug);

    public static int? ReadDebounceMs(HidStream stream, bool debug)
    {
        var wire = Query(stream, DebounceQuery, debug);
        if (wire is null)
        {
            return null;
        }

        return wire[7];
    }

    public static int? ReadLodMm10(HidStream stream, bool debug)
    {
        var wire = Query(stream, LodQuery, debug);
        if (wire is null)
        {
            return null;
        }

        var value = wire[8];
        return value is > 0 and <= 30 ? value : null;
    }

    public static int? ReadDpi(HidStream stream, bool debug)
    {
        var wire = Query(stream, DpiQuery, debug);
        if (wire is null)
        {
            return null;
        }

        var dpi = wire[7] | (wire[8] << 8);
        return dpi is > 0 and <= 35000 ? dpi : null;
    }

    public static int? ReadDpiStage(HidStream stream, bool debug)
    {
        var wire = Query(stream, DpiStageQuery, debug);
        if (wire is null)
        {
            return null;
        }

        var stage = wire[7];
        return stage is >= 1 and <= 10 ? stage : null;
    }

    /// <summary>
    /// The DPI register holds the value of the active stage, and the button on the mouse can switch it between two reads.
    /// So a value only counts once two readings in a row agree; null when none did.
    /// </summary>
    public static int? ReadDpiWithStage(HidStream stream, bool debug, out int? stage)
    {
        int? dpi = null;
        stage = null;

        // Wherever a single switch falls, two of four readings follow it.
        for (var reading = 0; reading < 4; reading++)
        {
            var last = (dpi, stage);
            dpi = ReadDpi(stream, debug);
            stage = ReadDpiStage(stream, debug);
            if (dpi is null || (dpi, stage) == last)
            {
                return dpi;
            }
        }

        return null;
    }

    public static bool WriteDpiStage(HidStream stream, int stage, bool debug)
    {
        // The X2 V3 eS has 8 stages (stage 9 is rejected, verified live);
        // the stage byte is the plain 1-based stage number on read and write.
        if (stage is < 1 or > 8)
        {
            return false;
        }

        return Write(stream, DpiStageWrite, [(byte)stage], debug)
               && ReadDpiStage(stream, debug) == stage;
    }

    public static bool WriteMotionSync(HidStream stream, bool enabled, bool debug)
        => Write(stream, MotionSyncWrite, [(byte)(enabled ? 1 : 0)], debug)
           && ReadMotionSync(stream, debug) == enabled;

    public static bool WriteAngleSnap(HidStream stream, bool enabled, bool debug)
        => Write(stream, AngleSnapWrite, [(byte)(enabled ? 1 : 0)], debug)
           && ReadAngleSnap(stream, debug) == enabled;

    public static bool WriteRippleControl(HidStream stream, bool enabled, bool debug)
        => Write(stream, RippleControlWrite, [(byte)(enabled ? 1 : 0)], debug)
           && ReadRippleControl(stream, debug) == enabled;

    public static bool WriteDebounceMs(HidStream stream, int ms, bool debug)
    {
        if (ms is < 0 or > 30)
        {
            return false;
        }

        return Write(stream, DebounceWrite, [(byte)ms], debug)
               && ReadDebounceMs(stream, debug) == ms;
    }

    public static bool WriteLodMm10(HidStream stream, int mm10, bool debug)
    {
        if (mm10 is not (7 or 10 or 20))
        {
            return false;
        }

        return Write(stream, LodWrite, [0x02, (byte)mm10], debug)
               && ReadLodMm10(stream, debug) == mm10;
    }

    /// <summary>
    /// The write has no stage argument and lands on whichever stage is active when it arrives. A switch after the last
    /// read before it cannot be prevented, only noticed afterwards and reported as a failure.
    /// </summary>
    public static bool WriteDpi(HidStream stream, int dpi, int stage, bool debug)
    {
        if (dpi is < 50 or > 26000
            || ReadDpiWithStage(stream, debug, out var stageBefore) is not int before
            || stageBefore != stage)
        {
            return false;
        }

        // The check after the write would find this value even if the write had gone to another stage.
        if (before == dpi)
        {
            return true;
        }

        var lo = (byte)(dpi & 0xFF);
        var hi = (byte)(dpi >> 8);
        return Write(stream, DpiWrite, [lo, hi, lo, hi], debug)
               && ReadDpiWithStage(stream, debug, out var stageAfter) == dpi
               && stageAfter == stage;
    }

    public static bool WritePollingRateHz(HidStream stream, int hz, bool debug)
    {
        if (!PollingRateCodeByHz.TryGetValue(hz, out var code))
        {
            return false;
        }

        return Write(stream, PollingRateWrite, [code], debug)
               && ReadLivePollingRateHz(stream, debug) == hz;
    }

    public static byte[]? Query(HidStream stream, IReadOnlyList<byte> command, bool debug)
    {
        var request = BuildPacket(command);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            stream.SetFeature(request);

            for (var read = 0; read < 6; read++)
            {
                System.Threading.Thread.Sleep(50);

                var response = new byte[PacketLength + 1];
                stream.GetFeature(response);

                if (TryParseResponse(response, command, writeAcknowledgement: false, out var wire))
                {
                    return wire;
                }

                if (debug)
                {
                    System.Diagnostics.Debug.WriteLine($"sonix64 pending cmd={Convert.ToHexString(command.ToArray())} resp={Convert.ToHexString(response.AsSpan(1, 16))}");
                }
            }
        }

        return null;
    }

    private static bool Write(HidStream stream, byte[] catRegSub, byte[] values, bool debug)
    {
        stream.SetFeature(BuildWritePacket(catRegSub, values));

        for (var read = 0; read < 6; read++)
        {
            System.Threading.Thread.Sleep(60);

            var response = new byte[PacketLength + 1];
            stream.GetFeature(response);

            if (TryParseResponse(response, catRegSub, writeAcknowledgement: true, out _))
            {
                return true;
            }

            if (debug)
            {
                System.Diagnostics.Debug.WriteLine($"sonix64 write pending cmd={Convert.ToHexString(catRegSub)} resp={Convert.ToHexString(response.AsSpan(1, 16))}");
            }
        }

        return false;
    }

    private static bool? ReadBoolAt7(HidStream stream, byte[] query, bool debug)
    {
        var wire = Query(stream, query, debug);
        if (wire is null)
        {
            return null;
        }

        return ParseBoolean(wire[7]);
    }

    internal static bool? ParseBoolean(byte value) => value switch
    {
        0 => false,
        1 => true,
        _ => null,
    };

    internal static bool TryParseResponse(
        ReadOnlySpan<byte> response,
        IReadOnlyList<byte> command,
        bool writeAcknowledgement,
        out byte[] wire)
    {
        wire = [];
        if (command is null || command.Count != 3 || response.Length < PacketLength + 1)
        {
            return false;
        }

        var packet = response.Slice(1, PacketLength);
        if ((packet[0] != 0x01 && (!writeAcknowledgement || packet[0] != 0x02))
            || packet[1] != command[0]
            || packet[2] != command[1]
            || packet[3] != command[2])
        {
            return false;
        }

        wire = packet.ToArray();
        return true;
    }

    public static byte[] BuildPacket(IReadOnlyList<byte> command)
    {
        ValidateCommand(command);
        var wire = new byte[PacketLength];
        for (var i = 0; i < command.Count; i++)
        {
            wire[1 + i] = command[i];
        }

        FinalizePacket(wire, out var buffer);
        return buffer;
    }

    internal static byte[] BuildWritePacket(IReadOnlyList<byte> command, ReadOnlySpan<byte> values)
    {
        ValidateCommand(command);
        if (values.Length is < 1 or > 55)
        {
            throw new ArgumentOutOfRangeException(nameof(values));
        }

        var wire = new byte[PacketLength];
        wire[1] = command[0];
        wire[2] = command[1];
        wire[3] = command[2];
        wire[6] = 0x01; // profile 1 (captured layout)
        values.CopyTo(wire.AsSpan(7));
        FinalizePacket(wire, out var buffer);
        return buffer;
    }

    private static void ValidateCommand(IReadOnlyList<byte> command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Count != 3)
        {
            throw new ArgumentException("A Sonix command must contain category, register and subregister.", nameof(command));
        }
    }

    private static void FinalizePacket(byte[] wire, out byte[] buffer)
    {
        var sum = 0;
        for (var i = 0; i < 62; i++)
        {
            sum += wire[i];
        }

        wire[62] = (byte)(sum & 0xFF);
        wire[63] = (byte)((sum >> 8) & 0xFF);

        // HidD_SetFeature buffers are prefixed with the report ID (0x00).
        buffer = new byte[PacketLength + 1];
        wire.CopyTo(buffer, 1);
    }
}
