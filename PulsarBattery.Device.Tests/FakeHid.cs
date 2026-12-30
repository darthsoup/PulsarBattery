using HidSharp;
using PulsarBattery.Device;

namespace PulsarBattery.Device.Tests;

/// <summary>A HID collection that exists only in memory; the backends get it through their enumerator parameter.</summary>
internal sealed class FakeHidDevice(int vendorId, int productId, string path, FakeMouse mouse, int input = 0, int output = 0, int feature = 0)
    : HidDevice
{
    public FakeMouse Mouse => mouse;

    public List<FakeHidStream> OpenStreams { get; } = [];

    public int OpenCount { get; private set; }

    public override string DevicePath => path;

    public override int VendorID => vendorId;

    public override int ProductID => productId;

    public override int ReleaseNumberBcd => 0x0125;

    public override int GetMaxInputReportLength() => input;

    public override int GetMaxOutputReportLength() => output;

    public override int GetMaxFeatureReportLength() => feature;

    public override string GetProductName(GetStringFlags flags) => "Test receiver";

    public override string GetFileSystemName() => path;

    protected override DeviceStream OpenDeviceDirectly(OpenConfiguration openConfig)
    {
        OpenCount++;
        var stream = new FakeHidStream(this);
        OpenStreams.Add(stream);
        return stream;
    }

    protected override DeviceStream OpenDeviceAndRestrictAccess(OpenConfiguration openConfig) => OpenDeviceDirectly(openConfig);
}

internal sealed class FakeHidStream(FakeHidDevice device) : HidStream(device)
{
    private readonly Queue<byte[]> _reports = new();
    private byte[]? _featureReply;

    public override int ReadTimeout { get; set; } = 3000;

    public override int WriteTimeout { get; set; } = 3000;

    public void PushReport(byte[] report) => _reports.Enqueue(report);

    public void SetFeatureReply(byte[] reply) => _featureReply = reply;

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (!_reports.TryDequeue(out var report))
        {
            Thread.Sleep(ReadTimeout);
            throw new TimeoutException();
        }

        var length = Math.Min(count, report.Length);
        Array.Copy(report, 0, buffer, offset, length);
        return length;
    }

    public override void Write(byte[] buffer, int offset, int count) => device.Mouse.Receive(buffer.AsSpan(offset, count), this);

    public override void SetFeature(byte[] buffer, int offset, int count)
    {
        _featureReply = null;
        device.Mouse.Receive(buffer.AsSpan(offset, count), this);
    }

    public override void GetFeature(byte[] buffer, int offset, int count) => _featureReply?.AsSpan(0, count).CopyTo(buffer.AsSpan(offset));

    protected override void Dispose(bool disposing)
    {
        device.OpenStreams.Remove(this);
        base.Dispose(disposing);
    }
}

internal abstract class FakeMouse
{
    public abstract void Receive(ReadOnlySpan<byte> packet, FakeHidStream stream);
}

/// <summary>A mouse on the 17-byte protocol, with its receiver when the connection code is a wireless one.</summary>
internal sealed class FakeLegacyMouse : FakeMouse
{
    private const int DpiAddress = 0x000C;
    private const int StageAddress = 0x0004;

    private readonly byte[] _eeprom = new byte[0x2000];

    public FakeLegacyMouse()
    {
        SetPair(0x0000, 0x01);
        StageCount = 4;
        ActiveStage = 2;
        SetPair(0x000A, 0x01);
        foreach (var address in new[] { 0x00A9, 0x00AB, 0x00AF, 0x00B1 })
        {
            SetPair(address, 0);
        }

        SetPair(0x00AD, 6);
        SetPair(0x00B7, 6);
        for (var stage = 1; stage <= 6; stage++)
        {
            var raw = (byte)((stage * 8) - 1);
            byte[] record = [raw, raw, 0, unchecked((byte)(0x55 - (2 * raw)))];
            record.CopyTo(_eeprom, DpiAddress + ((stage - 1) * 4));
        }
    }

    public byte ModelId { get; init; } = 1;

    public byte ConnectionCode { get; init; } = Legacy17Protocol.Connection8K;

    public byte Battery { get; set; } = 50;

    public bool Charging { get; init; }

    /// <summary>False: the receiver still answers for itself, but nothing reaches the mouse.</summary>
    public bool Online { get; set; } = true;

    /// <summary>False: the receiver does not answer the question whether it reaches the mouse.</summary>
    public bool TellsOnline { get; init; } = true;

    /// <summary>Nothing answers at all, not even a receiver.</summary>
    public bool Silent { get; set; }

    /// <summary>False: the identification request gets no answer, everything else does.</summary>
    public bool Identifies { get; init; } = true;

    /// <summary>The receiver says who it belongs to, but passes nothing on.</summary>
    public bool OnlyIdentifies { get; init; }

    public int Requests { get; private set; }

    /// <summary>The collection that delivers the answers; X2 V1 splits it from the one that takes requests.</summary>
    public FakeHidDevice? Reader { get; set; }

    public byte StageCount
    {
        set => SetPair(0x0002, value);
    }

    /// <summary>Counted from 1 as in the app; the memory counts from 0.</summary>
    public byte ActiveStage
    {
        set => StageRegister = (byte)(value - 1);
    }

    public byte StageRegister
    {
        get => _eeprom[StageAddress];
        set => SetPair(StageAddress, value);
    }

    /// <summary>The address of every write that reached the memory, in order.</summary>
    public List<int> Writes { get; } = [];

    /// <summary>Writes to this address get lost.</summary>
    public int? BrokenAddress { get; set; }

    public byte[] CopyEeprom() => [.. _eeprom];

    public void Load(string hex) => Convert.FromHexString(hex).CopyTo(_eeprom, 0);

    public int ReadDpi(int stage, int step) => (_eeprom[DpiAddress + ((stage - 1) * 4)] + 1) * step;

    /// <summary>What the pointer runs on: a real X2 CrazyLight follows a new value of its active stage at once.</summary>
    public int ReadLiveDpi(int step) => ReadDpi(StageRegister + 1, step);

    public override void Receive(ReadOnlySpan<byte> packet, FakeHidStream stream)
    {
        Requests++;

        // The X2 V1 warmup packet is one byte short on purpose and gets no answer.
        if (Silent || packet.Length < 17 || (packet[1] == Legacy17Protocol.CmdInfo ? !Identifies : OnlyIdentifies)
            || (packet[1] == Legacy17Protocol.CmdOnline && !TellsOnline))
        {
            return;
        }

        var reply = new byte[17];
        packet[..6].CopyTo(reply);
        var address = (packet[3] << 8) | packet[4];
        switch (packet[1])
        {
            case Legacy17Protocol.CmdInfo:
                byte[] identity = [CmouseDeviceCatalog.Cid, ModelId, 0, 0];
                for (var i = 0; i < 4; i++)
                {
                    reply[6 + i] = (byte)((packet[6 + i] * (i + 1)) + packet[6 + ((i + 1) % 4)] + identity[i]);
                }

                reply[10] = CmouseDeviceCatalog.Cid;
                reply[11] = ModelId;
                reply[12] = ConnectionCode;
                break;
            case Legacy17Protocol.CmdBattery:
                reply[6] = Battery;
                reply[7] = Charging ? (byte)1 : (byte)0;
                break;
            case Legacy17Protocol.CmdOnline:
                reply[6] = Online ? (byte)1 : (byte)0;
                break;
            case Legacy17Protocol.CmdGetEeprom when Online:
                _eeprom.AsSpan(address, packet[5]).CopyTo(reply.AsSpan(6));
                break;
            case Legacy17Protocol.CmdSetEeprom when Online && address != BrokenAddress:
                Writes.Add(address);
                packet.Slice(6, packet[5]).CopyTo(_eeprom.AsSpan(address));
                packet[..16].CopyTo(reply);
                break;
            case Legacy17Protocol.CmdGetEeprom or Legacy17Protocol.CmdSetEeprom:
                return;
            case Legacy17Protocol.CmdVersion or Legacy17Protocol.CmdDongleVersion:
                reply[6] = 1;
                reply[7] = 0x25;
                break;
            case Legacy17Protocol.CmdRssi:
                reply[6] = 3;
                break;
        }

        reply[16] = Legacy17Protocol.Checksum(reply.AsSpan(0, 16));
        foreach (var open in Reader!.OpenStreams)
        {
            open.PushReport(reply);
        }
    }

    private void SetPair(int address, byte value) => Legacy17Protocol.EncodeCheckedValue(value).CopyTo(_eeprom, address);
}

/// <summary>A mouse on the Sonix protocol: feature reports only, one DPI register for whichever stage is active.</summary>
internal sealed class FakeSonixMouse : FakeMouse
{
    private readonly int[] _dpiByStage = [400, 800, 1600, 3200, 6400, 12800, 25600, 26000];

    public bool Asleep { get; set; }

    public byte ActiveStage { get; set; } = 2;

    /// <summary>Category and register of every request, in order.</summary>
    public List<(byte Category, byte Register)> Requests { get; } = [];

    /// <summary>The DPI button: right after the answer to the next request for this DPI register, this stage becomes active.</summary>
    public Queue<(byte Register, byte Stage)> ButtonPresses { get; } = [];

    public int ReadDpi(int stage) => _dpiByStage[stage - 1];

    public override void Receive(ReadOnlySpan<byte> packet, FakeHidStream stream)
    {
        var request = (packet[2], packet[3]);
        Requests.Add(request);
        if (Asleep)
        {
            return;
        }

        var reply = packet.ToArray();
        reply[1] = 0x01;
        var values = reply.AsSpan(1);
        switch (request)
        {
            case (0x08, 0x81):
                values[6] = 60;
                break;
            case (0x01, 0x89):
                values[7] = 0x08;
                break;
            case (0x05, 0x81):
                values[7] = ActiveStage;
                break;
            case (0x05, 0x01):
                ActiveStage = values[7];
                break;
            case (0x05, 0x82):
                values[7] = (byte)ReadDpi(ActiveStage);
                values[8] = (byte)(ReadDpi(ActiveStage) >> 8);
                break;
            case (0x05, 0x02):
                _dpiByStage[ActiveStage - 1] = values[7] | (values[8] << 8);
                break;
            case (0x07, 0x82):
                values[8] = 10;
                break;
        }

        stream.SetFeatureReply(reply);
        if (request.Item1 == 0x05 && ButtonPresses.TryPeek(out var press) && press.Register == request.Item2)
        {
            ActiveStage = ButtonPresses.Dequeue().Stage;
        }
    }
}
