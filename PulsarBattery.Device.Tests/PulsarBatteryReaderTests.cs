using PulsarBattery.Device;
using PulsarBattery.Services;

namespace PulsarBattery.Device.Tests;

public sealed class PulsarBatteryReaderTests : IDisposable
{
    private readonly string _backupDirectory = Path.Combine(Path.GetTempPath(), "PulsarBattery.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void TheMouseThatAnsweredLastIsAskedFirst()
    {
        var silent = new FakeBackend("silent");
        var used = new FakeBackend("used") { Status = Level(60) };
        var reader = new PulsarBatteryReader([silent, used]);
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
        var reader = new PulsarBatteryReader(cabledFirst ? [cabled, used] : [used, cabled]);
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
        var window = new PulsarBatteryReader(forWindow);
        var monitor = new PulsarBatteryReader(forMonitor);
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
        var reader = new PulsarBatteryReader([idle, used]);

        Assert.Equal(90, reader.ReadBatteryStatus()?.Percentage);

        used.Status = null;
        Assert.Equal(4, reader.ReadBatteryStatus()?.Percentage);
        Assert.Same(idle.Snapshot, reader.ReadDeviceSettingsSnapshot());
    }

    [Fact]
    public void AFailingBackendDoesNotHideTheOthers()
    {
        var broken = new FakeBackend("broken") { Failure = new IOException("unplugged") };
        var used = new FakeBackend("used") { Status = Level(60) };

        Assert.Equal(60, new PulsarBatteryReader([broken, used]).ReadBatteryStatus()?.Percentage);
    }

    [Fact]
    public void SettingsAreOnlyReadFromTheMouseThatWasFound()
    {
        var backend = new FakeBackend("mouse") { Status = Level(60) };
        var reader = new PulsarBatteryReader([backend]);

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
        var reader = new PulsarBatteryReader([backend]);
        reader.ReadBatteryStatus();
        reader.ReadDeviceSettingsSnapshot();
        backend.Status = null;
        Assert.Null(reader.ReadBatteryStatus());
        Assert.Null(reader.ApplyDeviceSettings(new DeviceSettings(MotionSync: true)));

        backend.Status = Level(59);

        Assert.True(reader.ApplyDeviceSettings(new DeviceSettings(MotionSync: true)));
        Assert.Equal(1, backend.Writes);
    }

    [Fact]
    public void AMouseFoundByAWriteIsNotUsedBeforeAStatusReadReportedIt()
    {
        var backend = new FakeBackend("receiver") { Status = Level(60) };
        var reader = new PulsarBatteryReader([backend]);
        reader.ReadBatteryStatus();
        reader.ReadDeviceSettingsSnapshot();
        backend.Status = null;
        reader.ReadBatteryStatus();
        backend.Status = Level(80) with { Model = "Other mouse" };

        Assert.Null(reader.ApplyDeviceSettings(new DeviceSettings(MotionSync: true)));
        Assert.Null(reader.ReadDeviceSettingsSnapshot());
        Assert.Null(reader.ApplyDeviceSettings(new DeviceSettings(MotionSync: true)));
        Assert.Equal(0, backend.Writes);
    }

    [Fact]
    public void AWriteNeverReachesAMouseWhoseSettingsWereNotTheLastOnesRead()
    {
        var other = new FakeBackend("other") { Status = Level(80) };
        var shown = new FakeBackend("shown");
        var reader = new PulsarBatteryReader([other, shown]);
        reader.ReadBatteryStatus();
        reader.ReadDeviceSettingsSnapshot();
        other.Status = null;
        shown.Status = Level(60);
        reader.ReadBatteryStatus();
        reader.ReadDeviceSettingsSnapshot();
        shown.Status = null;
        reader.ReadBatteryStatus();
        other.Status = Level(80);

        Assert.Null(reader.ApplyDeviceSettings(new DeviceSettings(MotionSync: true)));

        Assert.Equal(0, other.Writes + shown.Writes);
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
        Assert.False(reader.ReadDeviceSettingsSnapshot()?.Values.MotionSync);

        (mouse.Online, mouse.Battery) = (false, levelWhileAsleep);
        reader.ReadBatteryStatus();
        Assert.Null(reader.ReadDeviceSettingsSnapshot());
        (mouse.Online, mouse.Battery) = (true, 50);

        Assert.True(reader.ApplyDeviceSettings(new DeviceSettings(MotionSync: true)));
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
        Assert.NotNull(reader.ReadDeviceSettingsSnapshot());

        shown.Online = false;
        reader.ReadBatteryStatus();
        var requests = other.Requests;

        Assert.Null(reader.ApplyDeviceSettings(new DeviceSettings(MotionSync: true)));
        Assert.Equal(requests, other.Requests);
    }

    private PulsarBatteryReader CreateReader(string protocol, params FakeLegacyMouse[] mice)
    {
        var devices = mice.Select((mouse, index) => mouse.Reader = protocol == "x2"
            ? new FakeHidDevice(0x25A7, 0xFA7C, $"receiver{index}", mouse, input: 17, feature: 17)
            : new FakeHidDevice(0x3710, 0x5406, $"receiver{index}", mouse, input: 17, output: 17)).ToArray();
        return new PulsarBatteryReader([protocol == "x2"
            ? new X2V1Backend(_ => devices)
            : new CmouseLegacyBackend(new CmouseSettingsBackupStore(_backupDirectory), _ => devices)]);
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

        public DeviceSettingsSnapshot Snapshot { get; } = new(
            new DeviceSettings(MotionSync: false),
            new DeviceSettingsCapabilities(DeviceSettingField.MotionSync, DeviceSettingField.MotionSync, [], [], [], 0, 0, 0, []));

        public int StatusReads { get; private set; }

        public int SettingsReads { get; private set; }

        public int Writes { get; private set; }

        public bool SupportsSettingsWrite => true;

        public DeviceStatus? ReadBatteryStatus(bool debug)
        {
            StatusReads++;
            return Failure is null ? Status : throw Failure;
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
