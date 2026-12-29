using PulsarBattery.Device;
using PulsarBattery.Services;

namespace PulsarBattery.Device.Tests;

public sealed class PulsarBatteryReaderTests : IDisposable
{
    private readonly string _backupDirectory = Path.Combine(Path.GetTempPath(), "PulsarBattery.Tests", Guid.NewGuid().ToString("N"));

    // xUnit creates the class anew for every test, so readers only share a mouse within one.
    private readonly PulsarBatteryReader.MouseChoice _choice = new();

    [Fact]
    public void TheMouseThatAnsweredLastIsAskedFirst()
    {
        var silent = new FakeBackend("silent");
        var used = new FakeBackend("used") { Status = Level(60) };
        var reader = new PulsarBatteryReader([silent, used], _choice);
        Assert.Equal(60, reader.ReadBatteryStatus()?.Percentage);
        var asked = silent.StatusReads;

        Assert.Equal(60, reader.ReadBatteryStatus()?.Percentage);
        Assert.Equal(asked, silent.StatusReads);

        used.Status = null;
        silent.Status = Level(80);
        Assert.Equal(80, reader.ReadBatteryStatus()?.Percentage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AMouseOnTheCableOnlyCountsWhileNoMouseIsInUse(bool cabledFirst)
    {
        var used = new FakeBackend("used") { Status = Level(9) };
        var cabled = new FakeBackend("cabled") { Status = Level(60) with { Connection = ConnectionKind.Wired } };
        var reader = new PulsarBatteryReader(cabledFirst ? [cabled, used] : [used, cabled], _choice);
        Assert.Equal(9, reader.ReadBatteryStatus()?.Percentage);

        used.Status = null;
        Assert.Equal(60, reader.ReadBatteryStatus()?.Percentage);
        used.Status = Level(9) with { IsMouseOnline = false };
        Assert.Equal(60, reader.ReadBatteryStatus()?.Percentage);
        Assert.Same(cabled.Snapshot, reader.ReadDeviceSettingsSnapshot());

        used.Status = Level(4);
        Assert.Equal(4, reader.ReadBatteryStatus()?.Percentage);
        Assert.Same(used.Snapshot, reader.ReadDeviceSettingsSnapshot());
    }

    [Fact]
    public void AllReadersFollowTheSameMouse()
    {
        FakeBackend[] forWindow = [new("first") { Status = Level(90) }, new("second") { Status = Level(5) }];
        FakeBackend[] forMonitor = [new("first") { Status = Level(90) }, new("second") { Status = null }];
        var window = new PulsarBatteryReader(forWindow, _choice);
        var monitor = new PulsarBatteryReader(forMonitor, _choice);
        Assert.Equal(90, monitor.ReadBatteryStatus()?.Percentage);
        Assert.Equal(90, window.ReadBatteryStatus()?.Percentage);

        (forMonitor[0].Status, forMonitor[1].Status) = (null, Level(5));
        Assert.Equal(5, monitor.ReadBatteryStatus()?.Percentage);
        forMonitor[0].Status = Level(90);

        Assert.Equal(5, window.ReadBatteryStatus()?.Percentage);
        Assert.Equal(5, monitor.ReadBatteryStatus()?.Percentage);
    }

    [Fact]
    public void ALevelRepeatedByAReceiverOnlyCountsWhenNoMouseAnswers()
    {
        var idle = new FakeBackend("idle") { Status = Level(4) with { IsMouseOnline = false } };
        var used = new FakeBackend("used") { Status = Level(90) };
        var reader = new PulsarBatteryReader([idle, used], _choice);

        Assert.Equal(90, reader.ReadBatteryStatus()?.Percentage);

        used.Status = null;
        Assert.Equal(4, reader.ReadBatteryStatus()?.Percentage);
        Assert.Null(reader.ReadDeviceSettingsSnapshot());
    }

    [Theory]
    [InlineData("cmouse")]
    [InlineData("x2")]
    public void ALevelRepeatedForAMouseOutOfReachIsMarked(string protocol)
    {
        var mouse = new FakeLegacyMouse();
        var reader = CreateReader(protocol, mouse);
        Assert.True(reader.ReadBatteryStatus()?.IsMouseOnline);

        mouse.Online = false;

        Assert.Equal((50, false), reader.ReadBatteryStatus() is { } status ? (status.Percentage, status.IsMouseOnline) : default);
    }

    [Theory]
    [InlineData("cmouse")]
    [InlineData("x2")]
    public void AMouseCountsAsReachedUnlessItsReceiverDeniesIt(string protocol)
    {
        var reader = CreateReader(protocol, new FakeLegacyMouse { TellsOnline = false });

        Assert.True(reader.ReadBatteryStatus()?.IsMouseOnline);
    }

    [Fact]
    public void AFailingBackendDoesNotHideTheOthers()
    {
        var broken = new FakeBackend("broken") { Failure = new IOException("unplugged") };
        var used = new FakeBackend("used") { Status = Level(60) };

        Assert.Equal(60, new PulsarBatteryReader([broken, used], _choice).ReadBatteryStatus()?.Percentage);
    }

    [Fact]
    public void SettingsAreOnlyReadFromTheMouseThatWasFound()
    {
        var backend = new FakeBackend("mouse") { Status = Level(60) };
        var reader = new PulsarBatteryReader([backend], _choice);

        Assert.Null(reader.ReadDeviceSettingsSnapshot());
        reader.ReadBatteryStatus();
        Assert.Same(backend.Snapshot, reader.ReadDeviceSettingsSnapshot());
        backend.Status = null;
        reader.ReadBatteryStatus();
        Assert.Null(reader.ReadDeviceSettingsSnapshot());
        Assert.Equal(1, backend.SettingsReads);
    }

    [Fact]
    public void AWriteAfterOneMissedReadLooksForTheMouseAgain()
    {
        var backend = new FakeBackend("mouse") { Status = Level(60) };
        var reader = new PulsarBatteryReader([backend], _choice);
        reader.ReadBatteryStatus();
        reader.ReadDeviceSettingsSnapshot();
        backend.Status = null;
        Assert.Null(reader.ReadBatteryStatus());
        Assert.Null(reader.ApplyDeviceSettings(new DeviceSettings(MotionSync: true), backend.Target));

        backend.Status = Level(59);

        Assert.True(reader.ApplyDeviceSettings(new DeviceSettings(MotionSync: true), backend.Target));
        Assert.Equal(1, backend.Writes);
    }

    [Fact]
    public void AMouseFoundByAWriteIsNotUsedBeforeAStatusReadReportedIt()
    {
        var backend = new FakeBackend("receiver") { Status = Level(60) };
        var reader = new PulsarBatteryReader([backend], _choice);
        reader.ReadBatteryStatus();
        reader.ReadDeviceSettingsSnapshot();
        backend.Status = null;
        reader.ReadBatteryStatus();
        backend.Status = Level(80) with { Target = new DeviceTarget("fake", "other", "other") };

        Assert.Null(reader.ApplyDeviceSettings(new DeviceSettings(MotionSync: true), backend.Target));
        Assert.Null(reader.ReadDeviceSettingsSnapshot());
        Assert.Null(reader.ApplyDeviceSettings(new DeviceSettings(MotionSync: true), backend.Target));
        Assert.Equal(0, backend.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AMouseThatAReceiverOnlyRepeatedIsNotUsedBeforeItAnswers(bool sameProtocol)
    {
        var shown = new FakeBackend("shown") { Status = Level(60) };
        var other = sameProtocol ? shown : new FakeBackend("other");
        var reader = new PulsarBatteryReader(sameProtocol ? [shown] : [shown, other], _choice);
        reader.ReadBatteryStatus();
        reader.ReadDeviceSettingsSnapshot();
        shown.Status = null;
        other.Status = Level(80) with { Model = "Other mouse", IsMouseOnline = false, Target = new DeviceTarget("fake", "other", "other") };
        Assert.Equal("Other mouse", reader.ReadBatteryStatus()?.Model);

        other.Status = other.Status with { IsMouseOnline = true };

        Assert.Null(reader.ReadDeviceSettingsSnapshot());
        Assert.Null(reader.ApplyDeviceSettings(new DeviceSettings(MotionSync: true), shown.Target));
        Assert.Null(reader.ReadDeviceSettingsSnapshot());
        Assert.Null(reader.ApplyDeviceSettings(new DeviceSettings(MotionSync: true), shown.Target));
        Assert.Equal(0, other.Writes);

        reader.ReadBatteryStatus();
        Assert.Same(other.Snapshot, reader.ReadDeviceSettingsSnapshot());
        Assert.True(reader.ApplyDeviceSettings(new DeviceSettings(MotionSync: true), other.Snapshot.Target));
    }

    [Fact]
    public void AnEditStillReachesItsMouseAfterAReceiverRepeatedTheLevelOfAnother()
    {
        var shown = new FakeBackend("shown") { Status = Level(60) };
        var other = new FakeBackend("other") { Status = Level(80) with { Model = "Other mouse", IsMouseOnline = false } };
        var reader = new PulsarBatteryReader([shown, other], _choice);
        reader.ReadBatteryStatus();
        reader.ReadDeviceSettingsSnapshot();
        shown.Status = null;
        Assert.Equal("Other mouse", reader.ReadBatteryStatus()?.Model);

        shown.Status = Level(59);

        Assert.True(reader.ApplyDeviceSettings(new DeviceSettings(MotionSync: true), shown.Target));
        Assert.Equal((1, 0), (shown.Writes, other.Writes));
    }

    [Theory]
    [InlineData("cmouse")]
    [InlineData("x2")]
    public void AnEditStillReachesItsMouseAfterAnotherReceiverOfItsProtocolRepeatedALevel(string protocol)
    {
        var shown = new FakeLegacyMouse();
        var other = new FakeLegacyMouse { ModelId = 7, Online = false };
        var reader = CreateReader(protocol, shown, other);
        reader.ReadBatteryStatus();
        var target = reader.ReadDeviceSettingsSnapshot()!.Target;
        shown.Silent = true;
        Assert.False(reader.ReadBatteryStatus()?.IsMouseOnline);

        shown.Silent = false;

        Assert.True(reader.ApplyDeviceSettings(new DeviceSettings(MotionSync: true), target));
    }

    [Theory]
    [InlineData("cmouse")]
    [InlineData("x2")]
    public void SettingsCanBeReadAgainAfterOneMissedRead(string protocol)
    {
        var mouse = new FakeLegacyMouse();
        var reader = CreateReader(protocol, mouse);
        reader.ReadBatteryStatus();
        var target = reader.ReadDeviceSettingsSnapshot()?.Target;
        mouse.Silent = true;
        Assert.Null(reader.ReadBatteryStatus());
        Assert.Null(reader.ReadDeviceSettingsSnapshot());

        mouse.Silent = false;

        Assert.NotNull(target);
        Assert.Equal(target, reader.ReadDeviceSettingsSnapshot()?.Target);
    }

    [Fact]
    public void AWriteNeverReachesAMouseWhoseSettingsWereNotTheLastOnesRead()
    {
        var other = new FakeBackend("other") { Status = Level(80) };
        var shown = new FakeBackend("shown");
        var reader = new PulsarBatteryReader([other, shown], _choice);
        reader.ReadBatteryStatus();
        reader.ReadDeviceSettingsSnapshot();
        other.Status = null;
        shown.Status = Level(60);
        reader.ReadBatteryStatus();
        reader.ReadDeviceSettingsSnapshot();
        shown.Status = null;
        reader.ReadBatteryStatus();
        other.Status = Level(80);

        Assert.Null(reader.ApplyDeviceSettings(new DeviceSettings(MotionSync: true), other.Target));

        Assert.Equal(0, other.Writes + shown.Writes);
    }

    [Fact]
    public void AWriteLooksForItsOwnMouseEvenWhenTheMonitorMovedOnToAnother()
    {
        FakeBackend[] forWindow = [new("first") { Status = Level(60) }, new("second")];
        var window = new PulsarBatteryReader(forWindow, _choice);
        window.ReadBatteryStatus();
        window.ReadDeviceSettingsSnapshot();
        forWindow[0].Status = null;
        window.ReadBatteryStatus();
        new PulsarBatteryReader([new FakeBackend("first"), new FakeBackend("second") { Status = Level(80) }], _choice).ReadBatteryStatus();
        (forWindow[0].Status, forWindow[1].Status) = (Level(60), Level(80));

        Assert.True(window.ApplyDeviceSettings(new DeviceSettings(MotionSync: true), forWindow[0].Target));

        Assert.Equal((1, 0), (forWindow[0].Writes, forWindow[1].Writes));
    }

    [Theory]
    [InlineData("cmouse", 50)]
    [InlineData("x2", 50)]
    [InlineData("x2", 0)]
    public void TheFirstEditAfterTheMouseSleptThroughAPollIsWritten(string protocol, byte levelWhileAsleep)
    {
        var mouse = new FakeLegacyMouse();
        var reader = CreateReader(protocol, mouse);
        reader.ReadBatteryStatus();
        var shown = reader.ReadDeviceSettingsSnapshot();
        Assert.False(shown?.Values.MotionSync);

        (mouse.Online, mouse.Battery) = (false, levelWhileAsleep);
        reader.ReadBatteryStatus();
        Assert.Null(reader.ReadDeviceSettingsSnapshot());
        (mouse.Online, mouse.Battery) = (true, 50);

        Assert.True(reader.ApplyDeviceSettings(new DeviceSettings(MotionSync: true), shown!.Target));
        Assert.True(reader.ReadDeviceSettingsSnapshot()?.Values.MotionSync);
    }

    [Theory]
    [InlineData("cmouse")]
    [InlineData("x2")]
    public void AnEditIsRefusedOnceAnotherMouseOfTheSameModelAnswers(string protocol)
    {
        var shown = new FakeLegacyMouse();
        var other = new FakeLegacyMouse();
        var reader = CreateReader(protocol, shown, other);
        reader.ReadBatteryStatus();
        var target = reader.ReadDeviceSettingsSnapshot()!.Target;

        shown.Online = false;
        reader.ReadBatteryStatus();
        var requests = other.Requests;

        Assert.Null(reader.ApplyDeviceSettings(new DeviceSettings(MotionSync: true), target));
        Assert.Equal(requests, other.Requests);
    }

    [Theory]
    [InlineData("cmouse")]
    [InlineData("x2")]
    public void AWaitingEditStaysWithItsMouseAfterTheSettingsOfAnotherOneOfTheSameModelWereRead(string protocol)
    {
        var shown = new FakeLegacyMouse();
        var other = new FakeLegacyMouse();
        var reader = CreateReader(protocol, shown, other);
        var before = reader.ReadBatteryStatus()!;
        var snapshot = reader.ReadDeviceSettingsSnapshot()!;
        var edit = new DeviceSettings(Dpi: 850, DpiStage: snapshot.Values.DpiStage);

        shown.Online = false;
        var after = reader.ReadBatteryStatus()!;
        var current = reader.ReadDeviceSettingsSnapshot()!;
        Assert.Equal((before.Model, before.ProtocolModelId), (after.Model, after.ProtocolModelId));
        Assert.Equal((snapshot.Target, current.Target), (before.Target, after.Target));
        var (requests, memory) = (other.Requests, other.CopyEeprom());

        Assert.Null(reader.ApplyDeviceSettings(edit, snapshot.Target));

        Assert.Equal(requests, other.Requests);
        Assert.Equal(memory, other.CopyEeprom());
        Assert.True(reader.ApplyDeviceSettings(edit, current.Target));
        Assert.NotEqual(memory, other.CopyEeprom());
    }

    [Theory]
    [InlineData("cmouse")]
    [InlineData("x2")]
    public void ReadersAgreeAfterOnlyOneOfThemFoundAMouseAsleep(string protocol)
    {
        var first = new FakeLegacyMouse { Battery = 4 };
        var second = new FakeLegacyMouse { Battery = 91, ModelId = 7 };
        var window = CreateReader(protocol, first, second);
        var monitor = CreateReader(protocol, first, second);
        Assert.Equal((4, 4), (window.ReadBatteryStatus()?.Percentage, monitor.ReadBatteryStatus()?.Percentage));

        first.Online = false;
        Assert.Equal(91, monitor.ReadBatteryStatus()?.Percentage);
        first.Online = true;

        Assert.Equal((91, 91), (window.ReadBatteryStatus()?.Percentage, monitor.ReadBatteryStatus()?.Percentage));
    }

    [Theory]
    [InlineData("cmouse")]
    [InlineData("x2")]
    public void ReadersAgreeAgainOnceTheirMouseIsUnplugged(string protocol)
    {
        var mice = new List<FakeLegacyMouse> { new() { Battery = 20 }, new() { Battery = 40 }, new() { Battery = 60 } };
        var window = CreateReader(protocol, mice);
        var monitor = CreateReader(protocol, mice);
        (mice[0].Online, mice[1].Online) = (false, false);
        Assert.Equal(60, window.ReadBatteryStatus()?.Percentage);
        (mice[1].Online, mice[2].Online) = (true, false);
        Assert.Equal(40, monitor.ReadBatteryStatus()?.Percentage);
        (mice[0].Online, mice[2].Online) = (true, true);
        mice.RemoveAt(1);

        var level = window.ReadBatteryStatus()?.Percentage;

        Assert.NotNull(level);
        Assert.Equal((level, level), (monitor.ReadBatteryStatus()?.Percentage, window.ReadBatteryStatus()?.Percentage));
    }

    private PulsarBatteryReader CreateReader(string protocol, params IReadOnlyList<FakeLegacyMouse> mice)
    {
        for (var index = 0; index < mice.Count; index++)
        {
            mice[index].Reader ??= protocol == "x2"
                ? new FakeHidDevice(0x25A7, 0xFA7C, $"receiver{index}", mice[index], input: 17, feature: 17)
                : new FakeHidDevice(0x3710, 0x5406, $"receiver{index}", mice[index], input: 17, output: 17);
        }

        IEnumerable<FakeHidDevice> Enumerate(int vendorId) => mice.Select(mouse => mouse.Reader!);
        return new PulsarBatteryReader(
            [protocol == "x2" ? new X2V1Backend(Enumerate) : new CmouseLegacyBackend(new CmouseSettingsBackupStore(_backupDirectory), Enumerate)],
            _choice);
    }

    public void Dispose()
    {
        if (Directory.Exists(_backupDirectory))
        {
            Directory.Delete(_backupDirectory, recursive: true);
        }
    }

    private static DeviceStatus Level(int percentage) => new(percentage, false, "Mouse");

    private sealed class FakeBackend(string name) : IHidBackend
    {
        public string Name => name;

        public DeviceStatus? Status { get; set; }

        public Exception? Failure { get; init; }

        public DeviceTarget Target { get; } = new("fake", name, name);

        /// <summary>New with another mouse only, as each read of a real one is about the mouse that answered.</summary>
        public DeviceSettingsSnapshot Snapshot => field is { } known && known.Target == (Status?.Target ?? Target) ? known : field = new(
            new DeviceSettings(MotionSync: false),
            new DeviceSettingsCapabilities(DeviceSettingField.MotionSync, DeviceSettingField.MotionSync, [], [], [], 0, 0, 0, []),
            Status?.Target ?? Target);

        public int StatusReads { get; private set; }

        public int SettingsReads { get; private set; }

        public int Writes { get; private set; }

        public bool SupportsSettingsWrite => true;

        public DeviceStatus? ReadBatteryStatus(bool debug, DeviceTarget? preferred)
        {
            StatusReads++;
            return Failure is null ? Status is null ? null : Status with { Target = Status.Target ?? Target } : throw Failure;
        }

        public DeviceSettingsSnapshot? ReadSettingsSnapshot(bool debug)
        {
            SettingsReads++;
            return Snapshot;
        }

        public bool ApplySettings(DeviceSettings changes, bool debug)
        {
            Writes++;
            return true;
        }
    }
}
