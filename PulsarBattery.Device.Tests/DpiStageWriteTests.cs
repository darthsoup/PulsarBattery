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

    /// <summary>What the pointer runs on.</summary>
    private protected abstract int LiveDpi { get; }

    [Fact]
    public void EditIsWrittenToTheStageThatWasShown()
    {
        var before = ReadStages();
        var shown = ReadSettings();

        Assert.True(Backend.ApplySettings(new DeviceSettings(Dpi: 850, DpiStage: shown.DpiStage), debug: false));

        Assert.Equal([before[0], 850, before[2], before[3]], ReadStages());
        Assert.Equal(850, LiveDpi);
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
        Assert.Equal(before[2], LiveDpi);
        Assert.Equal(3, Backend.ReadSettingsSnapshot(debug: false)?.Values.DpiStage);
    }

    [Fact]
    public void EveryStageIsShownWithTheDpiThePointerRunsOn()
    {
        ReadSettings();
        foreach (byte stage in new byte[] { 1, 2, 3, 4 })
        {
            SwitchStage(stage);
            var shown = Backend.ReadSettingsSnapshot(debug: false)?.Values;
            Assert.Equal((stage, LiveDpi), (shown?.DpiStage, shown?.Dpi));
        }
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

/// <summary>Both protocols with 17-byte frames keep the stages in the same places.</summary>
public abstract class LegacyDpiStageWriteTests : DpiStageWriteTests
{
    private protected FakeLegacyMouse Mouse { get; } = new();

    private protected abstract int Step { get; }

    private protected override void SwitchStage(byte stage) => Mouse.ActiveStage = stage;

    private protected override int ReadDpi(int stage) => Mouse.ReadDpi(stage, Step);

    private protected override int LiveDpi => Mouse.ReadLiveDpi(Step);

    /// <summary>Writing the stage as well would undo a press of the DPI button.</summary>
    [Fact]
    public void ANewValueIsTheOnlyThingThatIsWritten()
    {
        var shown = ReadSettings();

        Assert.True(Backend.ApplySettings(new DeviceSettings(Dpi: 850, DpiStage: shown.DpiStage), debug: false));

        Assert.Equal([0x0010], Mouse.Writes);
    }

    /// <summary>Releases up to 0.5.4 left the mouse like this when somebody chose its last stage.</summary>
    [Fact]
    public void AMouseBehindItsLastStageShowsThatStageAndTheNextEditBringsItBack()
    {
        ReadSettings();
        Mouse.StageRegister = 4;
        var shown = Backend.ReadSettingsSnapshot(debug: false);
        Assert.Equal((4, ReadDpi(4)), (shown?.Values.DpiStage, shown?.Values.Dpi));
        Assert.True(shown?.Capabilities.CanWrite(DeviceSettingField.Dpi | DeviceSettingField.DpiStage));
        Assert.Empty(Mouse.Writes);

        Assert.True(Backend.ApplySettings(new DeviceSettings(Dpi: 850, DpiStage: 4), debug: false));

        Assert.Equal((3, 850, 850), (Mouse.StageRegister, ReadDpi(4), LiveDpi));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(1)]
    public void AMouseBehindItsLastStageCanBeSwitchedToAnyStage(int stage)
    {
        ReadSettings();
        Mouse.StageRegister = 4;

        Assert.True(Backend.ApplySettings(new DeviceSettings(DpiStage: stage), debug: false));

        Assert.Equal((stage - 1, ReadDpi(stage)), (Mouse.StageRegister, LiveDpi));
    }

    [Theory]
    [InlineData("015404510550")]
    [InlineData("0154045101FF")]
    [InlineData("0154074E0154")]
    [InlineData("015404FF0154")]
    public void AStageOrCountThatMakesNoSenseIsNeitherShownNorWritten(string memory)
    {
        ReadSettings();
        Mouse.Load(memory);

        Assert.All(
            new DeviceSettings[] { new(Dpi: 850, DpiStage: 2), new(Dpi: 850, DpiStage: 4), new(DpiStage: 5) },
            change => Assert.False(Backend.ApplySettings(change, debug: false)));
        var shown = Backend.ReadSettingsSnapshot(debug: false);

        Assert.Equal((null, null), (shown?.Values.DpiStage, shown?.Values.Dpi));
        Assert.Empty(Mouse.Writes);
    }

    [Theory]
    [InlineData(0x0004, 4)]
    [InlineData(0x0018, 3)]
    public void AFailedEditOfAMouseBehindItsLastStageKeepsItsValues(int lost, byte register)
    {
        ReadSettings();
        Mouse.StageRegister = 4;
        Assert.Equal(4, Backend.ReadSettingsSnapshot(debug: false)?.Values.DpiStage);
        var before = ReadStages();
        Mouse.BrokenAddress = lost;

        Assert.False(Backend.ApplySettings(new DeviceSettings(Dpi: 850, DpiStage: 4), debug: false));

        Assert.Equal(before, ReadStages());
        Assert.Equal(register, Mouse.StageRegister);
        Assert.DoesNotContain(0x0018, Mouse.Writes);
    }
}

public sealed class CmouseDpiStageWriteTests : LegacyDpiStageWriteTests, IDisposable
{
    private readonly string _backupDirectory = Path.Combine(Path.GetTempPath(), "PulsarBattery.Tests", Guid.NewGuid().ToString("N"));

    public CmouseDpiStageWriteTests()
    {
        Mouse.Reader = new FakeHidDevice(0x3710, 0x5406, "receiver", Mouse, input: 17, output: 17);
        Backend = new CmouseLegacyBackend(new CmouseSettingsBackupStore(_backupDirectory), _ => [Mouse.Reader]);
    }

    private protected override IHidBackend Backend { get; }

    private protected override int Step => 10;

    [Fact]
    public void TheMemoryOfARealX2CrazyLightShowsItsSecondStage()
    {
        Mouse.Load("0154064F0154005500550352" + "27270007" + "4F4F00B7" + "9F9F0017" + "3F3F4493" + "7F7F88CF" + "373722C5");
        Assert.NotNull(Backend.ReadBatteryStatus(debug: false));

        var shown = Backend.ReadSettingsSnapshot(debug: false);

        Assert.Equal((6, 2, 800), (shown?.Capabilities.DpiStageCount, shown?.Values.DpiStage, shown?.Values.Dpi));
    }

    public void Dispose()
    {
        if (Directory.Exists(_backupDirectory))
        {
            Directory.Delete(_backupDirectory, recursive: true);
        }
    }
}

public sealed class X2DpiStageWriteTests : LegacyDpiStageWriteTests
{
    public X2DpiStageWriteTests()
    {
        Mouse.Reader = new FakeHidDevice(0x25A7, 0xFA7C, "receiver", Mouse, input: 17, feature: 17);
        Backend = new X2V1Backend(_ => [Mouse.Reader]);
    }

    private protected override IHidBackend Backend { get; }

    private protected override int Step => 50;

    [Fact]
    public void TheMemoryOfARealX2V1ShowsItsFirstStage()
    {
        Mouse.Load("01540451005500550055");
        Assert.NotNull(Backend.ReadBatteryStatus(debug: false));

        var shown = Backend.ReadSettingsSnapshot(debug: false);

        Assert.Equal((4, 1, ReadDpi(1)), (shown?.Capabilities.DpiStageCount, shown?.Values.DpiStage, shown?.Values.Dpi));
    }

    [Fact]
    public void TheLastStageThatFitsIsWrittenLikeEveryOther()
    {
        (Mouse.StageCount, Mouse.ActiveStage) = (6, 6);
        Assert.NotNull(Backend.ReadBatteryStatus(debug: false));
        var shown = Backend.ReadSettingsSnapshot(debug: false);
        Assert.Equal((6, 6, ReadDpi(6)), (shown?.Capabilities.DpiStageCount, shown?.Values.DpiStage, shown?.Values.Dpi));

        Assert.True(Backend.ApplySettings(new DeviceSettings(Dpi: 850, DpiStage: 6), debug: false));

        Assert.Equal((850, 850), (ReadDpi(6), LiveDpi));
    }

    [Theory]
    [InlineData(7, 2)]
    [InlineData(7, 7)]
    [InlineData(40, 40)]
    public void MoreStagesThanTheMemoryHoldsAreNeitherShownNorWritten(byte count, byte active)
    {
        ReadSettings();
        (Mouse.StageCount, Mouse.ActiveStage) = (count, active);
        var before = Mouse.CopyEeprom();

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
            Assert.Equal(before, Mouse.CopyEeprom());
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

    private protected override int LiveDpi => _mouse.ReadDpi(_mouse.ActiveStage);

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
