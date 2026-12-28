using PulsarBattery.Device;

namespace PulsarBattery.Device.Tests;

public sealed class X2TargetSelectionTests
{
    private const int WirelessProductId = 0xFA7C;
    private const int WiredProductId = 0xFA7B;

    [Fact]
    public void BackendRequiresSettingsDiscoveryBeforeWriting()
    {
        var backend = new X2V1Backend();

        Assert.False(backend.SupportsSettingsWrite);
        Assert.False(backend.ApplySettings(new DeviceSettings(Dpi: 800), false));
    }

    [Theory]
    [InlineData(WirelessProductId, false)]
    [InlineData(WiredProductId, true)]
    public void NextToASleepingMouseASilentPairIsAskedBrieflyUntilItAnswersAgain(int productId, bool identifies)
    {
        var sleeping = new FakeLegacyMouse { Battery = 4, Online = false };
        sleeping.Reader = new FakeHidDevice(0x25A7, WirelessProductId, "a", sleeping, input: 17, feature: 17);
        var used = new FakeLegacyMouse { Battery = 80, Silent = true, Identifies = identifies };
        used.Reader = new FakeHidDevice(0x25A7, productId, "b", used, input: 17, feature: 17);
        var backend = new X2V1Backend(_ => [sleeping.Reader, used.Reader]);
        Assert.Equal(4, backend.ReadBatteryStatus(debug: false)?.Percentage);
        var requests = used.Requests;

        Assert.Equal(4, backend.ReadBatteryStatus(debug: false)?.Percentage);
        Assert.InRange(used.Requests - requests, 1, requests / 3);

        used.Silent = false;
        Assert.Equal(80, backend.ReadBatteryStatus(debug: false)?.Percentage);
    }

    [Fact]
    public void EmptyEnumerationHasNoTarget()
        => Assert.Null(X2V1Backend.SelectSettingsTarget([]));

    [Fact]
    public void OneEndpointCanSupplyBothReportDirections()
    {
        var target = X2V1Backend.SelectSettingsTarget([
            new("shared", WirelessProductId, 17, 17),
        ]);

        Assert.Equal(new X2V1Backend.Target("shared", "shared"), target);
    }

    [Fact]
    public void UniqueSplitEndpointsOfSameProductAreSelected()
    {
        var target = X2V1Backend.SelectSettingsTarget([
            new("reader", WirelessProductId, 0, 17),
            new("unrelated", WiredProductId, 64, 64),
            new("writer", WirelessProductId, 17, 0),
        ]);

        Assert.Equal(new X2V1Backend.Target("writer", "reader"), target);
    }

    [Fact]
    public void DuplicatePathsIgnoreCaseWithoutCreatingAmbiguity()
    {
        var target = X2V1Backend.SelectSettingsTarget([
            new("writer", WirelessProductId, 17, 0),
            new("WRITER", WirelessProductId, 17, 0),
            new("reader", WirelessProductId, 0, 17),
            new("READER", WirelessProductId, 0, 17),
        ]);

        Assert.NotNull(target);
        Assert.Equal("writer", target.WriterPath, ignoreCase: true);
        Assert.Equal("reader", target.ReaderPath, ignoreCase: true);
    }

    [Theory]
    [InlineData(17, 0)]
    [InlineData(0, 17)]
    [InlineData(17, 17)]
    public void AdditionalEligibleEndpointMakesDiscoveryAmbiguous(int featureLength, int inputLength)
    {
        var target = X2V1Backend.SelectSettingsTarget([
            new("writer", WirelessProductId, 17, 0),
            new("reader", WirelessProductId, 0, 17),
            new("additional", WirelessProductId, featureLength, inputLength),
        ]);

        Assert.Null(target);
    }

    [Fact]
    public void DifferentProductIdsCannotFormTarget()
    {
        var target = X2V1Backend.SelectSettingsTarget([
            new("writer", WirelessProductId, 17, 0),
            new("reader", WiredProductId, 0, 17),
        ]);

        Assert.Null(target);
    }

    [Theory]
    [InlineData(0, 17)]
    [InlineData(16, 17)]
    [InlineData(18, 17)]
    [InlineData(17, 0)]
    [InlineData(17, 16)]
    [InlineData(17, 18)]
    public void BothDirectionsRequireExactReportLength(int featureLength, int inputLength)
    {
        var target = X2V1Backend.SelectSettingsTarget([
            new("candidate", WirelessProductId, featureLength, inputLength),
        ]);

        Assert.Null(target);
    }

    [Fact]
    public void PinnedPathsRemainSelectedAmongOtherDevicesUsingEnumeratedCasing()
    {
        var target = X2V1Backend.SelectSettingsTarget([
            new("other", WiredProductId, 17, 17),
            new("WRITER", WirelessProductId, 17, 0),
            new("READER", WirelessProductId, 0, 17),
            new("another", WirelessProductId, 17, 17),
        ], new("writer", "reader"));

        Assert.Equal(new X2V1Backend.Target("WRITER", "READER"), target);
    }

    [Fact]
    public void PinnedSharedEndpointRemainsSelectedAmongOtherDevices()
    {
        var target = X2V1Backend.SelectSettingsTarget([
            new("other", WirelessProductId, 17, 17),
            new("SHARED", WirelessProductId, 17, 17),
        ], new("shared", "shared"));

        Assert.Equal(new X2V1Backend.Target("SHARED", "SHARED"), target);
    }

    [Theory]
    [InlineData("missing-writer", "reader")]
    [InlineData("writer", "missing-reader")]
    [InlineData("missing-writer", "missing-reader")]
    public void MissingPinnedEndpointNeverFallsBackToAvailableTarget(string writerPath, string readerPath)
    {
        var target = X2V1Backend.SelectSettingsTarget([
            new("writer", WirelessProductId, 17, 0),
            new("reader", WirelessProductId, 0, 17),
        ], new(writerPath, readerPath));

        Assert.Null(target);
    }

    [Theory]
    [InlineData(16, 17)]
    [InlineData(18, 17)]
    [InlineData(17, 16)]
    [InlineData(17, 18)]
    public void PinnedEndpointsMustRetainRequiredReportCapabilities(int featureLength, int inputLength)
    {
        var target = X2V1Backend.SelectSettingsTarget([
            new("writer", WirelessProductId, featureLength, 0),
            new("reader", WirelessProductId, 0, inputLength),
            new("replacement", WirelessProductId, 17, 17),
        ], new("writer", "reader"));

        Assert.Null(target);
    }

    [Fact]
    public void PinnedEndpointsWithDifferentProductIdsAreRejected()
    {
        var target = X2V1Backend.SelectSettingsTarget([
            new("writer", WirelessProductId, 17, 0),
            new("reader", WiredProductId, 0, 17),
        ], new("writer", "reader"));

        Assert.Null(target);
    }

    [Fact]
    public void ProbingStartsWithThePairThatAnsweredLast()
    {
        X2V1Backend.Endpoint[] endpoints =
        [
            new("shared", WirelessProductId, 17, 17),
            new("reader-a", WirelessProductId, 0, 17),
            new("reader-b", WirelessProductId, 0, 17),
        ];

        Assert.Equal(
            [new("shared", "shared"), new("shared", "reader-a"), new("shared", "reader-b")],
            X2V1Backend.OrderProbeTargets(endpoints, lastTarget: null, []));
        Assert.Equal(
            [new("shared", "reader-b"), new("shared", "shared"), new("shared", "reader-a")],
            X2V1Backend.OrderProbeTargets(endpoints, new("SHARED", "READER-B"), []));
        Assert.Equal(
            [new("shared", "shared"), new("shared", "reader-a"), new("shared", "reader-b")],
            X2V1Backend.OrderProbeTargets(endpoints, new("unplugged", "unplugged"), []));
    }

    [Fact]
    public void ProbingSkipsCollectionsTooShortForAFrame()
    {
        var targets = X2V1Backend.OrderProbeTargets([
            new("writer", WirelessProductId, 17, 0),
            new("mouse", WirelessProductId, 0, 8),
            new("consumer control", WirelessProductId, 0, 15),
            new("lighting", WirelessProductId, 8, 0),
            new("reader", WirelessProductId, 0, 17),
        ], lastTarget: null, []);

        Assert.Equal([new("writer", "reader")], targets);
    }

    [Theory]
    [InlineData(17, 0, 16)]
    [InlineData(64, 0, 64)]
    [InlineData(0, 17, 17)]
    [InlineData(2, 17, 17)]
    public void ProbingKeepsEveryCollectionThatCouldCarryAFrame(int featureLength, int outputLength, int inputLength)
    {
        var targets = X2V1Backend.OrderProbeTargets([
            new("candidate", WirelessProductId, featureLength, inputLength, outputLength),
        ], lastTarget: null, []);

        Assert.Equal([new("candidate", "candidate")], targets);
    }

    [Fact]
    public void ProbingAsksTheCableFirstUnlessItWasSilentAndNeverMixesItWithTheReceiver()
    {
        X2V1Backend.Endpoint[] endpoints =
        [
            new("receiver writer", WirelessProductId, 17, 0),
            new("receiver reader", WirelessProductId, 0, 17),
            new("cable writer", WiredProductId, 17, 0),
            new("cable reader", WiredProductId, 0, 17),
        ];
        X2V1Backend.Target receiver = new("receiver writer", "receiver reader");
        X2V1Backend.Target cable = new("cable writer", "cable reader");

        Assert.Equal([cable, receiver], X2V1Backend.OrderProbeTargets(endpoints, receiver, []));
        Assert.Equal([receiver, cable], X2V1Backend.OrderProbeTargets(endpoints, receiver, [cable]));
        Assert.Equal([cable, receiver], X2V1Backend.OrderProbeTargets(endpoints, receiver, [receiver, cable]));
    }

    [Fact]
    public void ACableThatStaysSilentCostsItsTimeoutsOnce()
    {
        var used = new FakeLegacyMouse { Battery = 30, ConnectionCode = Legacy17Protocol.Connection1K };
        used.Reader = new FakeHidDevice(0x25A7, WirelessProductId, "receiver", used, input: 17, feature: 17);
        var silent = new FakeHidDevice(0x25A7, WiredProductId, "cable", new FakeLegacyMouse { Silent = true }, input: 17, feature: 17);
        List<FakeHidDevice> devices = [silent, used.Reader];
        var backend = new X2V1Backend(_ => devices);
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(30, backend.ReadBatteryStatus(debug: false)?.Percentage);
            Assert.Equal(1, silent.OpenCount);
        }

        // Unplugging the cable forgets the silence, so a mouse that is plugged in later is asked first again.
        devices.Remove(silent);
        backend.ReadBatteryStatus(debug: false);
        var charging = new FakeLegacyMouse { Battery = 31, Charging = true, ConnectionCode = Legacy17Protocol.ConnectionWired };
        charging.Reader = new FakeHidDevice(0x25A7, WiredProductId, "cable", charging, input: 17, feature: 17);
        devices.Add(charging.Reader);

        Assert.Equal(31, backend.ReadBatteryStatus(debug: false)?.Percentage);
    }

    [Fact]
    public void WarmupPacketPreservesCapturedLengthAndZeroReservedBytes()
    {
        var builder = typeof(X2V1Backend).GetMethod(
            "BuildCmd01Packet",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);

        Assert.NotNull(builder);
        var packet = Assert.IsType<byte[]>(builder.Invoke(null, null));

        Assert.Equal(16, packet.Length);
        Assert.Equal(0x08, packet[0]);
        Assert.Equal(0x01, packet[1]);
        Assert.Equal(0x08, packet[5]);
        foreach (var index in new[] { 2, 3, 4, 10, 11, 12, 13, 14 })
        {
            Assert.Equal(0, packet[index]);
        }

        Assert.Equal(0x55, packet.Sum(value => (int)value) & 0xFF);
    }
}
