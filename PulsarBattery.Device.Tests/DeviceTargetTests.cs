using PulsarBattery.Device;

namespace PulsarBattery.Device.Tests;

public sealed class DeviceTargetTests
{
    private static readonly DeviceTarget Target = new("protocol", @"\\?\hid#writer", @"\\?\hid#reader", 1);

    [Fact]
    public void OnlyTheSameConnectionIsEqual()
    {
        Assert.Equal(Target, new DeviceTarget("protocol", @"\\?\HID#Writer", @"\\?\HID#Reader", 1));
        Assert.NotEqual(Target, new DeviceTarget("other", @"\\?\hid#writer", @"\\?\hid#reader", 1));
        Assert.NotEqual(Target, new DeviceTarget("protocol", @"\\?\hid#other", @"\\?\hid#reader", 1));
        Assert.NotEqual(Target, new DeviceTarget("protocol", @"\\?\hid#writer", @"\\?\hid#other", 1));
        Assert.NotEqual(Target, new DeviceTarget("protocol", @"\\?\hid#writer", @"\\?\hid#reader", 2));
    }

    [Fact]
    public void ItsPathsNeverReachALogThroughToString()
    {
        var status = new DeviceStatus(50, false, "Mouse", Target: Target);

        Assert.DoesNotContain("hid#", $"{Target} {status}", StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("cmouse")]
    [InlineData("x2")]
    [InlineData("sonix")]
    public void StatusAndSettingsNameTheirMouseAndTwoOfOneModelStayApart(string protocol)
    {
        var first = CreateBackend(protocol, "first");
        var second = CreateBackend(protocol, "second");

        var target = Read(first);

        Assert.Equal(target, Read(first));
        Assert.NotEqual(target, Read(second));

        static DeviceTarget Read(IHidBackend backend)
        {
            var status = backend.ReadBatteryStatus(debug: false);
            var snapshot = backend.ReadSettingsSnapshot(debug: false);
            Assert.NotNull(snapshot);
            Assert.Equal(snapshot.Target, status?.Target);
            return snapshot.Target;
        }
    }

    private static IHidBackend CreateBackend(string protocol, string path)
    {
        if (protocol == "sonix")
        {
            var device = new FakeHidDevice(0x3710, 0x5403, path, new FakeSonixMouse(), feature: 65);
            return new Sonix64Backend(new DeviceDescriptor("X2 V3 eS", 0x3710, [0x5403], [0x5403]), _ => [device]);
        }

        var mouse = new FakeLegacyMouse();
        mouse.Reader = protocol == "x2"
            ? new FakeHidDevice(0x25A7, 0xFA7C, path, mouse, input: 17, feature: 17)
            : new FakeHidDevice(0x3710, 0x5406, path, mouse, input: 17, output: 17);
        return protocol == "x2"
            ? new X2V1Backend(_ => [mouse.Reader])
            : new CmouseLegacyBackend(new CmouseSettingsBackupStore("unused: reads never save a backup"), _ => [mouse.Reader]);
    }
}
