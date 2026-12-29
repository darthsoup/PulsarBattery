using PulsarBattery.Device;
using PulsarBattery.Insights;

namespace PulsarBattery.Device.Tests;

public sealed class DpiTargetStageTests
{
    [Theory]
    [InlineData(2, 2, 2)]
    [InlineData(2, 3, null)]
    [InlineData(2, null, null)]
    [InlineData(null, 2, null)]
    [InlineData(null, null, null)]
    public void TargetIsTheShownStageWhileItIsStillActive(int? shown, int? active, int? expected)
    {
        Assert.Equal(expected, new DeviceSettings(Dpi: 800, DpiStage: shown).GetDpiTargetStage(active));
    }
}

/// <summary>
/// The DPI button on the mouse can switch stages while the app still shows the old one. One class per
/// protocol, because their fixed waits add up unless xUnit runs them in parallel.
/// </summary>
public abstract class DpiStageWriteTests
{
    private protected abstract IHidBackend Backend { get; }

    private protected abstract void SwitchStage(byte stage);

    private protected abstract int ReadDpi(int stage);

    [Fact]
    public void EditIsWrittenToTheStageThatWasShown()
    {
        var before = ReadStages();
        var shown = ReadSettings();

        Assert.True(Backend.ApplySettings(new DeviceSettings(Dpi: 850, DpiStage: shown.DpiStage), debug: false));

        Assert.Equal([before[0], 850, before[2], before[3]], ReadStages());
    }

    [Fact]
    public void EditIsRefusedForAnUnknownStageAndOnceAnotherStageIsActive()
    {
        var before = ReadStages();
        var shown = ReadSettings();
        Assert.False(Backend.ApplySettings(new DeviceSettings(Dpi: 850), debug: false));

        SwitchStage(3);

        Assert.False(Backend.ApplySettings(new DeviceSettings(Dpi: 850, DpiStage: shown.DpiStage), debug: false));
        Assert.Equal(before, ReadStages());
        var current = Backend.ReadSettingsSnapshot(debug: false);
        Assert.Equal((3, before[2]), (current?.Values.DpiStage, current?.Values.Dpi));
    }

    [Fact]
    public void AStageOnItsOwnSwitchesTheMouseToIt()
    {
        var before = ReadStages();
        ReadSettings();

        Assert.True(Backend.ApplySettings(new DeviceSettings(DpiStage: 3), debug: false));

        Assert.Equal(before, ReadStages());
        Assert.Equal(3, Backend.ReadSettingsSnapshot(debug: false)?.Values.DpiStage);
    }

    [Fact]
    public void ARetryForTwoStagesReachesBothAndReturnsToTheActiveOne()
    {
        var before = ReadStages();
        var shown = ReadSettings();
        var target = Backend.ReadSettingsSnapshot(debug: false)!.Target;
        var edits = new SettingEdits();
        foreach (var change in new DeviceSettings[] { new(Dpi: 850, DpiStage: 1), new(Dpi: 900, DpiStage: 3) })
        {
            edits.Add(new SettingEdit(change, target));
            edits.Start();
            edits.Fail();
        }

        Assert.All(
            edits.TakeFailed(target, _ => true, shown.DpiStage),
            change => Assert.True(Backend.ApplySettings(change, debug: false)));

        Assert.Equal([850, before[1], 900, before[3]], ReadStages());
        Assert.Equal(shown.DpiStage, Backend.ReadSettingsSnapshot(debug: false)?.Values.DpiStage);
    }

    private protected DeviceSettings ReadSettings()
    {
        Assert.NotNull(Backend.ReadBatteryStatus(debug: false));
        var snapshot = Backend.ReadSettingsSnapshot(debug: false);
        Assert.NotNull(snapshot);
        Assert.True(snapshot.Capabilities.CanWrite(DeviceSettingField.Dpi));
        Assert.Equal((2, ReadDpi(2)), (snapshot.Values.DpiStage, snapshot.Values.Dpi));
        return snapshot.Values;
    }

    private protected int[] ReadStages() => [ReadDpi(1), ReadDpi(2), ReadDpi(3), ReadDpi(4)];
}

public sealed class CmouseDpiStageWriteTests : DpiStageWriteTests, IDisposable
{
    private readonly string _backupDirectory = Path.Combine(Path.GetTempPath(), "PulsarBattery.Tests", Guid.NewGuid().ToString("N"));
    private readonly FakeLegacyMouse _mouse = new();

    public CmouseDpiStageWriteTests()
    {
        _mouse.Reader = new FakeHidDevice(0x3710, 0x5406, "receiver", _mouse, input: 17, output: 17);
        Backend = new CmouseLegacyBackend(new CmouseSettingsBackupStore(_backupDirectory), _ => [_mouse.Reader]);
    }

    private protected override IHidBackend Backend { get; }

    private protected override void SwitchStage(byte stage) => _mouse.ActiveStage = stage;

    private protected override int ReadDpi(int stage) => _mouse.ReadDpi(stage, step: 10);

    public void Dispose()
    {
        if (Directory.Exists(_backupDirectory))
        {
            Directory.Delete(_backupDirectory, recursive: true);
        }
    }
}

public sealed class X2DpiStageWriteTests : DpiStageWriteTests
{
    private readonly FakeLegacyMouse _mouse = new();

    public X2DpiStageWriteTests()
    {
        _mouse.Reader = new FakeHidDevice(0x25A7, 0xFA7C, "receiver", _mouse, input: 17, feature: 17);
        Backend = new X2V1Backend(_ => [_mouse.Reader]);
    }

    private protected override IHidBackend Backend { get; }

    private protected override void SwitchStage(byte stage) => _mouse.ActiveStage = stage;

    private protected override int ReadDpi(int stage) => _mouse.ReadDpi(stage, step: 50);

    [Fact]
    public void TheLastStageThatFitsIsWrittenLikeEveryOther()
    {
        (_mouse.StageCount, _mouse.ActiveStage) = (6, 6);
        Assert.NotNull(Backend.ReadBatteryStatus(debug: false));
        var shown = Backend.ReadSettingsSnapshot(debug: false);
        Assert.Equal((6, 6, ReadDpi(6)), (shown?.Capabilities.DpiStageCount, shown?.Values.DpiStage, shown?.Values.Dpi));

        Assert.True(Backend.ApplySettings(new DeviceSettings(Dpi: 850, DpiStage: 6), debug: false));

        Assert.Equal(850, ReadDpi(6));
    }

    [Theory]
    [InlineData(7, 2)]
    [InlineData(7, 7)]
    [InlineData(40, 40)]
    public void MoreStagesThanTheMemoryHoldsAreNeitherShownNorWritten(byte count, byte active)
    {
        ReadSettings();
        (_mouse.StageCount, _mouse.ActiveStage) = (count, active);
        var before = _mouse.CopyEeprom();

        // The mouse can also report the impossible count after a settings read that was still fine.
        AssertNothingIsWritten();
        var shown = Backend.ReadSettingsSnapshot(debug: false);

        Assert.Equal((null, null), (shown?.Values.DpiStage, shown?.Values.Dpi));
        Assert.Equal(0, shown?.Capabilities.DpiStageCount);
        Assert.True(shown?.Capabilities.CanWrite(DeviceSettingField.PollingRate | DeviceSettingField.Debounce));
        AssertNothingIsWritten();

        void AssertNothingIsWritten()
        {
            Assert.False(Backend.ApplySettings(new DeviceSettings(Dpi: 850, DpiStage: active), debug: false));
            Assert.False(Backend.ApplySettings(new DeviceSettings(DpiStage: count), debug: false));
            Assert.Equal(before, _mouse.CopyEeprom());
        }
    }

    [Theory]
    [InlineData(0x000C, 4, true)]
    [InlineData(0x0020, 4, true)]
    [InlineData(0x001C, 8, true)]
    [InlineData(0x0008, 4, false)]
    [InlineData(0x0022, 4, false)]
    [InlineData(0x0024, 4, false)]
    [InlineData(0x00A8, 4, false)]
    public void DpiAddressesStayInsideTheirRegion(int address, int length, bool expected) =>
        Assert.Equal(expected, X2V1Backend.IsInDpiRegion(address, length));
}

public sealed class SonixDpiStageWriteTests : DpiStageWriteTests
{
    private readonly FakeSonixMouse _mouse = new();

    public SonixDpiStageWriteTests()
    {
        var device = new FakeHidDevice(0x3710, 0x5403, "receiver", _mouse, feature: 65);
        Backend = new Sonix64Backend(new DeviceDescriptor("X2 V3 eS", 0x3710, [0x5403], [0x5403]), _ => [device]);
    }

    private protected override IHidBackend Backend { get; }

    private protected override void SwitchStage(byte stage) => _mouse.ActiveStage = stage;

    private protected override int ReadDpi(int stage) => _mouse.ReadDpi(stage);

    [Fact]
    public void RefusedDpiEditLeavesTheRestOfTheBatchUnwritten()
    {
        Assert.NotNull(Backend.ReadBatteryStatus(debug: false));
        Assert.NotNull(Backend.ReadSettingsSnapshot(debug: false));
        _mouse.Requests.Clear();

        Assert.False(Backend.ApplySettings(new DeviceSettings(MotionSync: true, Dpi: 850, DpiStage: 3), debug: false));

        AssertOnlyReads();
    }

    [Theory]
    [InlineData(new byte[] { 0x81 })]
    [InlineData(new byte[] { 0x81, 0x81 })]
    [InlineData(new byte[] { 0x82 })]
    public void ASwitchWhileTheStageIsStillBeingCheckedKeepsEveryStage(byte[] answersUntilTheSwitch)
    {
        var shown = ReadSettings();
        var before = ReadStages();
        PressButton(answersUntilTheSwitch, stage: 3);
        _mouse.Requests.Clear();

        Assert.False(Backend.ApplySettings(new DeviceSettings(Dpi: 850, DpiStage: shown.DpiStage), debug: false));

        Assert.Empty(_mouse.ButtonPresses);
        Assert.Equal(before, ReadStages());
        AssertOnlyReads();
    }

    [Theory]
    [InlineData(new byte[] { 0x81, 0x81, 0x81 }, null)]
    [InlineData(new byte[] { 0x81, 0x81, 0x81 }, 0x82)]
    [InlineData(new byte[] { 0x02, 0x82 }, null)]
    public void ASwitchThatNoCheckCouldPreventIsNeverReportedAsSuccess(byte[] answersUntilTheSwitch, int? switchedBackAfter)
    {
        var shown = ReadSettings();
        PressButton(answersUntilTheSwitch, stage: 3);
        if (switchedBackAfter is int register)
        {
            _mouse.ButtonPresses.Enqueue(((byte)register, 2));
        }

        Assert.False(Backend.ApplySettings(new DeviceSettings(Dpi: 850, DpiStage: shown.DpiStage), debug: false));
        Assert.Empty(_mouse.ButtonPresses);
    }

    [Fact]
    public void AValueThatItsStageAlreadyHasIsNotWrittenAgain()
    {
        var shown = ReadSettings();
        var before = ReadStages();
        PressButton([0x81, 0x81, 0x81], stage: 3);
        _mouse.Requests.Clear();

        Assert.True(Backend.ApplySettings(new DeviceSettings(Dpi: shown.Dpi, DpiStage: shown.DpiStage), debug: false));

        Assert.Empty(_mouse.ButtonPresses);
        Assert.Equal(before, ReadStages());
        AssertOnlyReads();
    }

    [Theory]
    [InlineData(new byte[] { 0x81 })]
    [InlineData(new byte[] { 0x82 })]
    [InlineData(new byte[] { 0x82, 0x82 })]
    public void ASwitchDuringTheSettingsReadStillShowsTheValueOfTheShownStage(byte[] answersUntilTheSwitch)
    {
        Assert.NotNull(Backend.ReadBatteryStatus(debug: false));
        PressButton(answersUntilTheSwitch, stage: 3);

        var snapshot = Backend.ReadSettingsSnapshot(debug: false);

        Assert.Empty(_mouse.ButtonPresses);
        Assert.Equal((3, ReadDpi(3)), (snapshot?.Values.DpiStage, snapshot?.Values.Dpi));
        Assert.True(snapshot?.Capabilities.CanWrite(DeviceSettingField.Dpi));
    }

    [Theory]
    [InlineData((byte)0x81, (byte)0x82)]
    [InlineData((byte)0x82, (byte)0x81)]
    public void TheValueOfAStageThatWasOnlyActiveForAMomentIsNotShown(byte switchedAfter, byte switchedBackAfter)
    {
        Assert.NotNull(Backend.ReadBatteryStatus(debug: false));
        _mouse.ButtonPresses.Enqueue((switchedAfter, 3));
        _mouse.ButtonPresses.Enqueue((switchedBackAfter, 2));

        var values = Backend.ReadSettingsSnapshot(debug: false)?.Values;

        Assert.Empty(_mouse.ButtonPresses);
        Assert.Equal((2, ReadDpi(2)), (values?.DpiStage, values?.Dpi));
    }

    [Fact]
    public void AStageThatKeepsSwitchingIsShownWithoutADpiValue()
    {
        Assert.NotNull(Backend.ReadBatteryStatus(debug: false));
        _mouse.ButtonPresses.Enqueue((0x82, 3));
        _mouse.ButtonPresses.Enqueue((0x82, 4));
        _mouse.ButtonPresses.Enqueue((0x82, 5));

        var snapshot = Backend.ReadSettingsSnapshot(debug: false);

        Assert.Empty(_mouse.ButtonPresses);
        Assert.Equal((5, null), (snapshot?.Values.DpiStage, snapshot?.Values.Dpi));
        Assert.False(snapshot?.Capabilities.CanRead(DeviceSettingField.Dpi));
        Assert.False(Backend.ApplySettings(new DeviceSettings(Dpi: 850, DpiStage: 5), debug: false));
        Assert.True(Backend.ReadSettingsSnapshot(debug: false)?.Capabilities.CanWrite(DeviceSettingField.Dpi));
    }

    [Fact]
    public void AFailedDpiEditWaitsUntilTheStageStopsSwitching()
    {
        var shown = ReadSettings();
        var target = Backend.ReadSettingsSnapshot(debug: false)!.Target;
        var edits = new SettingEdits();
        edits.Add(new SettingEdit(new DeviceSettings(Dpi: 850, DpiStage: shown.DpiStage), target));
        PressButton([0x81], stage: 3);
        Assert.False(Backend.ApplySettings(edits.Start()!.Change, debug: false));
        edits.Fail();

        _mouse.ButtonPresses.Enqueue((0x82, 4));
        _mouse.ButtonPresses.Enqueue((0x82, 5));
        _mouse.ButtonPresses.Enqueue((0x82, 6));
        Assert.Empty(TakeFailed());
        Assert.Single(edits.Failed);

        Assert.All(TakeFailed(), change => Assert.True(Backend.ApplySettings(change, debug: false)));
        Assert.Empty(edits.Failed);
        Assert.Equal((6, 850), (_mouse.ActiveStage, ReadDpi(2)));

        IReadOnlyList<DeviceSettings> TakeFailed()
        {
            var current = Backend.ReadSettingsSnapshot(debug: false)!;
            return edits.TakeFailed(target, current.Capabilities.CanWrite, current.Values.DpiStage);
        }
    }

    private void PressButton(byte[] answersBefore, byte stage)
    {
        foreach (var register in answersBefore[..^1])
        {
            _mouse.ButtonPresses.Enqueue((register, _mouse.ActiveStage));
        }

        _mouse.ButtonPresses.Enqueue((answersBefore[^1], stage));
    }

    private void AssertOnlyReads() =>
        Assert.All(_mouse.Requests, request => Assert.True(request.Register >= 0x80, "reads carry the high bit"));
}
