using PulsarBattery.Device;
using PulsarBattery.Services;

namespace PulsarBattery.Device.Tests;

/// <summary>Which collection the backends ask, and which mouse wins when more than one receiver is plugged in.</summary>
public sealed class MouseDiscoveryTests
{
    private const int CmouseReceiverPid = 0x5406;
    private const int CmouseCablePid = 0x3508;
    private const byte OtherModelId = 7;

    [Fact]
    public void CmouseReceiverWithoutItsMouseGivesWayToTheMouseInUse()
    {
        var idle = CreateCmouse("a", CmouseReceiverPid, new() { Battery = 4 });
        var used = CreateCmouse("b", CmouseReceiverPid, new() { Battery = 90, ModelId = OtherModelId });
        var backend = CreateCmouseBackend(idle, used);
        Assert.Equal(4, backend.ReadBatteryStatus(debug: false)?.Percentage);

        idle.Online = false;

        Assert.Equal(90, backend.ReadBatteryStatus(debug: false)?.Percentage);
        var opened = idle.Reader!.OpenCount;
        Assert.Equal(90, backend.ReadBatteryStatus(debug: false)?.Percentage);
        Assert.Equal(opened, idle.Reader.OpenCount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(9)]
    public void CmouseInUseIsShownAgainAfterAnotherOneOnTheCable(byte levelWhileAsleep)
    {
        var used = CreateCmouse("a", CmouseReceiverPid, new() { Battery = 9 });
        var charging = CreateCmouse("b", CmouseCablePid, new()
        {
            Battery = 60,
            Charging = true,
            ModelId = OtherModelId,
            ConnectionCode = Legacy17Protocol.ConnectionWired,
        });
        var backend = CreateCmouseBackend(used, charging);
        Assert.Equal(9, backend.ReadBatteryStatus(debug: false)?.Percentage);

        (used.Online, used.Battery) = (false, levelWhileAsleep);
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(60, backend.ReadBatteryStatus(debug: false)?.Percentage);
            Assert.Equal("Tenz", backend.Name);
        }

        (used.Online, used.Battery) = (true, 4);
        Assert.Equal(4, backend.ReadBatteryStatus(debug: false)?.Percentage);
        Assert.Equal("X2 CrazyLight", backend.Name);
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 3)]
    public void CmouseOnTheCableHardlyWaitsForItsReceiverAndOtherCollections(bool receiverIdentifies, int requests)
    {
        var mouse = CreateCmouse("a", CmouseCablePid, new() { Battery = 60, ConnectionCode = Legacy17Protocol.ConnectionWired });
        var otherCollection = CreateCmouse("b", CmouseCablePid, new() { Silent = true });
        var receiver = CreateCmouse("c", CmouseReceiverPid, new() { Silent = !receiverIdentifies, OnlyIdentifies = true });

        Assert.Equal(60, CreateCmouseBackend(mouse, otherCollection, receiver).ReadBatteryStatus(debug: false)?.Percentage);

        Assert.Equal((0, requests), (otherCollection.Requests, receiver.Requests));
    }

    [Fact]
    public void SleepingCmouseHardlyWaitsForCollectionsThatStaySilent()
    {
        var mouse = CreateCmouse("a", CmouseReceiverPid, new() { Battery = 40, Online = false });
        var silent = CreateCmouse("b", CmouseReceiverPid, new() { Silent = true });

        Assert.Equal(40, CreateCmouseBackend(mouse, silent).ReadBatteryStatus(debug: false)?.Percentage);

        Assert.Equal(2, silent.Requests);
    }

    [Fact]
    public void CmouseThatMovedToTheCableIsFoundInTheSameRead()
    {
        var receiver = CreateCmouse("receiver", CmouseReceiverPid, new() { Battery = 4 });
        var devices = new List<FakeLegacyMouse> { receiver };
        var backend = CreateCmouseBackend(devices);
        Assert.Equal(ConnectionKind.Dongle, backend.ReadBatteryStatus(debug: false)?.Connection);

        receiver.Online = false;
        devices.Add(CreateCmouse("cable", CmouseCablePid, new()
        {
            Battery = 12,
            Charging = true,
            ConnectionCode = Legacy17Protocol.ConnectionWired,
        }));

        var status = backend.ReadBatteryStatus(debug: false);
        Assert.NotNull(status);
        Assert.Equal((12, true, ConnectionKind.Wired), (status.Percentage, status.IsCharging, status.Connection));
    }

    [Fact]
    public void LevelOfASleepingCmouseIsStillReportedWhenNothingElseAnswers()
    {
        var first = CreateCmouse("a", CmouseReceiverPid, new() { Battery = 40 });
        var second = CreateCmouse("b", CmouseReceiverPid, new() { Battery = 70, ModelId = OtherModelId });
        var backend = CreateCmouseBackend(first, second);
        Assert.True(backend.ReadBatteryStatus(debug: false)?.IsMouseOnline);

        first.Online = second.Online = false;

        for (var i = 0; i < 2; i++)
        {
            var status = backend.ReadBatteryStatus(debug: false);
            Assert.NotNull(status);
            Assert.Equal((40, false), (status.Percentage, status.IsMouseOnline));
            Assert.Equal("X2 CrazyLight", backend.Name);
        }
    }

    [Fact]
    public void X2ReceiverThatFindsNoMouseIsNotAskedAgainThroughOtherReaders()
    {
        var mouse = new FakeLegacyMouse { Battery = 0, Online = false };
        mouse.Reader = CreateX2Device("receiver&col05", mouse, input: 17, feature: 17);
        var other = CreateX2Device("receiver&col06", mouse, input: 17);
        var consumerControl = CreateX2Device("receiver&col02", mouse, input: 5);
        var backend = new X2V1Backend(_ => [consumerControl, mouse.Reader, other]);

        Assert.Null(backend.ReadBatteryStatus(debug: false));

        Assert.Equal(1, mouse.Reader.OpenCount);
        Assert.Equal(0, other.OpenCount);
        Assert.Equal(0, consumerControl.OpenCount);
    }

    [Fact]
    public void X2OnTheCableIsReadWithoutWaitingForItsReceiver()
    {
        var onReceiver = new FakeLegacyMouse { Battery = 30, ConnectionCode = Legacy17Protocol.Connection1K };
        onReceiver.Reader = CreateX2Device("a-receiver", onReceiver, input: 17, feature: 17);
        var devices = new List<FakeHidDevice> { onReceiver.Reader };
        var backend = new X2V1Backend(_ => devices);
        Assert.Equal(ConnectionKind.Dongle, backend.ReadBatteryStatus(debug: false)?.Connection);
        var opened = onReceiver.Reader.OpenCount;

        var onCable = new FakeLegacyMouse { Battery = 31, Charging = true, ConnectionCode = Legacy17Protocol.ConnectionWired };
        onCable.Reader = new FakeHidDevice(0x25A7, 0xFA7B, "b-cable", onCable, input: 17, feature: 17);
        devices.Add(onCable.Reader);

        var status = backend.ReadBatteryStatus(debug: false);
        Assert.NotNull(status);
        Assert.Equal((31, true, ConnectionKind.Wired), (status.Percentage, status.IsCharging, status.Connection));
        Assert.Equal(opened, onReceiver.Reader.OpenCount);
    }

    [Fact]
    public void LevelOfASleepingX2IsMarkedAndGivesWayToTheMouseInUse()
    {
        var idle = CreateX2("a", new() { Battery = 8 });
        var used = CreateX2("b", new() { Battery = 70 });
        var backend = new X2V1Backend(_ => [idle.Reader!, used.Reader!]);
        Assert.Equal((8, true), Describe(backend.ReadBatteryStatus(debug: false)));

        idle.Online = false;
        Assert.Equal((70, true), Describe(backend.ReadBatteryStatus(debug: false)));

        used.Online = false;
        Assert.Equal((70, false), Describe(backend.ReadBatteryStatus(debug: false)));

        static (int?, bool?) Describe(DeviceStatus? status) => (status?.Percentage, status?.IsMouseOnline);
    }

    [Fact]
    public void AnX2ThatAnsweredAnotherReaderIsNoLongerTakenForSilent()
    {
        var missed = CreateX2("a", new() { Battery = 30, Silent = true });
        var used = CreateX2("b", new() { Battery = 80 });
        var backend = new X2V1Backend(_ => [missed.Reader!, used.Reader!]);
        Assert.Equal(80, backend.ReadBatteryStatus(debug: false)?.Percentage);

        missed.Silent = false;
        var target = new X2V1Backend(_ => [missed.Reader!]).ReadBatteryStatus(debug: false)?.Target;

        Assert.Equal(30, backend.ReadBatteryStatus(debug: false, target)?.Percentage);
    }

    [Fact]
    public void SonixMouseThatMovedToTheCableIsFoundInTheSameRead()
    {
        var onReceiver = new FakeSonixMouse();
        var devices = new List<FakeHidDevice> { new(0x3710, 0x5403, "b-receiver", onReceiver, feature: 65) };
        var backend = new Sonix64Backend(new DeviceDescriptor("X2 V3 eS", 0x3710, [0x3406, 0x5403], [0x5403]), _ => devices);
        Assert.Equal(ConnectionKind.Dongle, backend.ReadBatteryStatus(debug: false)?.Connection);

        onReceiver.Asleep = true;
        devices.Add(new(0x3710, 0x3406, "a-cable", new FakeSonixMouse(), feature: 65));
        Assert.Equal(ConnectionKind.Wired, backend.ReadBatteryStatus(debug: false)?.Connection);
        onReceiver.Requests.Clear();
        Assert.Equal(ConnectionKind.Wired, backend.ReadBatteryStatus(debug: false)?.Connection);
        Assert.Empty(onReceiver.Requests);
    }

    [Fact]
    public void SonixInUseIsShownAgainAfterAnotherOneOnTheCable()
    {
        var used = new FakeSonixMouse { Asleep = true };
        var cabled = new FakeSonixMouse();
        var clock = new ManualClock();
        var backend = CreateSonixBackend(used, cabled, clock);
        Assert.Equal(ConnectionKind.Wired, backend.ReadBatteryStatus(debug: false)?.Connection);

        used.Asleep = false;
        used.Requests.Clear();
        Assert.Equal(ConnectionKind.Wired, backend.ReadBatteryStatus(debug: false)?.Connection);
        Assert.NotNull(backend.ReadSettingsSnapshot(debug: false));
        Assert.True(backend.ApplySettings(new DeviceSettings(DpiStage: 3), debug: false));
        Assert.Equal(3, cabled.ActiveStage);
        Assert.Empty(used.Requests);

        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(ConnectionKind.Dongle, backend.ReadBatteryStatus(debug: false)?.Connection);
    }

    [Fact]
    public void SonixThatOneReaderMissedIsFoundAgainByTheOther()
    {
        var used = new FakeSonixMouse();
        var cabled = new FakeSonixMouse();
        var choice = new PulsarBatteryReader.MouseChoice();
        var window = new PulsarBatteryReader([CreateSonixBackend(used, cabled)], choice);
        var monitor = new PulsarBatteryReader([CreateSonixBackend(used, cabled)], choice);
        Assert.Equal(ConnectionKind.Dongle, monitor.ReadBatteryStatus()?.Connection);

        used.Asleep = true;
        Assert.Equal(ConnectionKind.Wired, window.ReadBatteryStatus()?.Connection);
        used.Asleep = false;

        Assert.Equal(ConnectionKind.Dongle, monitor.ReadBatteryStatus()?.Connection);
        Assert.Equal(ConnectionKind.Dongle, window.ReadBatteryStatus()?.Connection);
    }

    [Fact]
    public void SonixAsksTheMouseAnotherReaderUsesBeforeItsOwn()
    {
        FakeHidDevice own = new(0x3710, 0x5403, "b", new FakeSonixMouse(), feature: 65);
        FakeHidDevice shared = new(0x3710, 0x5403, "a", new FakeSonixMouse(), feature: 65);
        var descriptor = new DeviceDescriptor("X2 V3 eS", 0x3710, [0x5403], [0x5403]);
        var target = new Sonix64Backend(descriptor, _ => [shared]).ReadBatteryStatus(debug: false)?.Target;
        var backend = new Sonix64Backend(descriptor, _ => [own, shared]);
        Assert.NotEqual(target, backend.ReadBatteryStatus(debug: false)?.Target);

        Assert.Equal(target, backend.ReadBatteryStatus(debug: false, target)?.Target);
        Assert.Equal(target, backend.ReadBatteryStatus(debug: false)?.Target);
    }

    [Fact]
    public void SleepingSonixMouseEndsTheSettingsReadAfterOneRegister()
    {
        var mouse = new FakeSonixMouse();
        var device = new FakeHidDevice(0x3710, 0x5403, "receiver", mouse, feature: 65);
        var backend = new Sonix64Backend(new DeviceDescriptor("X2 V3 eS", 0x3710, [0x5403], [0x5403]), _ => [device]);
        Assert.NotNull(backend.ReadBatteryStatus(debug: false));
        Assert.NotNull(backend.ReadSettingsSnapshot(debug: false));
        Assert.True(backend.SupportsSettingsWrite);

        mouse.Asleep = true;
        mouse.Requests.Clear();

        Assert.Null(backend.ReadSettingsSnapshot(debug: false));
        Assert.Single(mouse.Requests.Distinct());

        mouse.Asleep = false;
        Assert.True(backend.SupportsSettingsWrite);
        Assert.True(backend.ApplySettings(new DeviceSettings(DpiStage: 3), debug: false));
        Assert.Equal(3, mouse.ActiveStage);
    }

    private static FakeLegacyMouse CreateCmouse(string path, int productId, FakeLegacyMouse mouse)
    {
        mouse.Reader = new FakeHidDevice(CmouseDeviceCatalog.VendorId, productId, path, mouse, input: 17, output: 17);
        return mouse;
    }

    private static FakeLegacyMouse CreateX2(string path, FakeLegacyMouse mouse)
    {
        mouse.Reader = CreateX2Device(path, mouse, input: 17, feature: 17);
        return mouse;
    }

    private static CmouseLegacyBackend CreateCmouseBackend(params IReadOnlyList<FakeLegacyMouse> mice) =>
        new(new CmouseSettingsBackupStore("unused: battery reads never save a backup"), _ => mice.Select(mouse => mouse.Reader!));

    private static Sonix64Backend CreateSonixBackend(FakeSonixMouse onReceiver, FakeSonixMouse onCable, TimeProvider? clock = null) =>
        new(
            new DeviceDescriptor("X2 V3 eS", 0x3710, [0x3406, 0x5403], [0x5403]),
            _ => [new FakeHidDevice(0x3710, 0x5403, "b-receiver", onReceiver, feature: 65), new FakeHidDevice(0x3710, 0x3406, "a-cable", onCable, feature: 65)],
            clock);

    private static FakeHidDevice CreateX2Device(string path, FakeLegacyMouse mouse, int input, int feature = 0) =>
        new(0x25A7, 0xFA7C, path, mouse, input, feature: feature);

    private sealed class ManualClock : TimeProvider
    {
        private long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _timestamp;

        public void Advance(TimeSpan elapsed) => _timestamp += elapsed.Ticks;
    }
}
