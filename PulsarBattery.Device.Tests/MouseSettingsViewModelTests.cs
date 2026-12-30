using PulsarBattery.Device;
using PulsarBattery.ViewModels;

namespace PulsarBattery.Device.Tests;

public sealed class MouseSettingsViewModelTests
{
    private readonly FakeConnection _receiver = new("receiver", ConnectionKind.Dongle);
    private readonly FakeConnection _cable = new("cable", ConnectionKind.Wired) { IsPresent = false };
    private readonly MainViewModel _viewModel;
    private readonly List<SettingWriteStep> _steps = [];

    public MouseSettingsViewModelTests()
    {
        _viewModel = new MainViewModel(_receiver, _cable);
        _viewModel.SettingWriteChanged += (_, write) => _steps.Add(write.Step);
    }

    [Fact]
    public async Task AnEditIsShownAtOnceAndSavedWhenTheMouseConfirmsIt()
    {
        await _viewModel.UpdateBatteryStatusAsync();
        Assert.Equal(MouseSettingsState.Ready, _viewModel.MouseSettingsState);

        _viewModel.ChangeMouseSetting(new DeviceSettings(PollingRateHz: 500));
        Assert.Equal((500, 1000), (_viewModel.MouseSettings?.PollingRateHz, _viewModel.ReportedMouseSettings?.PollingRateHz));
        await _viewModel.FinishEditsAsync();

        Assert.Equal(500, _receiver.Values.PollingRateHz);
        Assert.Equal(500, _viewModel.ReportedMouseSettings?.PollingRateHz);
        Assert.Equal([SettingWriteStep.Started, SettingWriteStep.Saved], _steps);
        Assert.Null(_viewModel.MouseSettingsError);
    }

    [Fact]
    public async Task ARefusedEditGivesWayToTheValueOfTheMouseAndCanBeRetried()
    {
        await _viewModel.UpdateBatteryStatusAsync();
        _receiver.RefusesWrites = true;
        _viewModel.ChangeMouseSetting(new DeviceSettings(PollingRateHz: 500));
        await _viewModel.FinishEditsAsync();
        Assert.Equal([SettingWriteStep.Started, SettingWriteStep.Failed], _steps);
        Assert.Equal(1000, _viewModel.MouseSettings?.PollingRateHz);
        Assert.True(_viewModel.MouseSettingsError?.CanRetry);

        _receiver.RefusesWrites = false;
        await _viewModel.RetryMouseSettingAsync();
        await _viewModel.FinishEditsAsync();

        Assert.Equal(500, _receiver.Values.PollingRateHz);
        Assert.Null(_viewModel.MouseSettingsError);
    }

    [Fact]
    public async Task AMouseThatReturnsOnItsConnectionKeepsItsLastValues()
    {
        await _viewModel.UpdateBatteryStatusAsync();
        _receiver.IsPresent = false;
        await _viewModel.UpdateBatteryStatusAsync();
        Assert.Equal(MouseSettingsState.LastKnown, _viewModel.MouseSettingsState);
        Assert.False(_viewModel.CanWrite(DeviceSettingField.PollingRate));

        (_receiver.IsPresent, _receiver.AnswersSettings) = (true, false);
        await _viewModel.UpdateBatteryStatusAsync();
        Assert.Equal(MouseSettingsState.Ready, _viewModel.MouseSettingsState);
        Assert.Equal(1000, _viewModel.MouseSettings?.PollingRateHz);
        _viewModel.ChangeMouseSetting(new DeviceSettings(PollingRateHz: 500));
        _receiver.AnswersSettings = true;
        await _viewModel.FinishEditsAsync();

        Assert.Equal(500, _receiver.Values.PollingRateHz);
    }

    [Fact]
    public async Task ACablePluggedInShowsItsOwnSettingsInTheSameUpdate()
    {
        await _viewModel.UpdateBatteryStatusAsync();
        (_receiver.IsPresent, _cable.IsPresent) = (false, true);
        _cable.Values = new DeviceSettings(PollingRateHz: 250, DebounceMs: 5);

        await _viewModel.UpdateBatteryStatusAsync();

        Assert.Equal(MouseSettingsState.Ready, _viewModel.MouseSettingsState);
        Assert.Equal((_cable.Target, _cable.Values), (_viewModel.MouseSettingsTarget, _viewModel.MouseSettings));
        _viewModel.ChangeMouseSetting(new DeviceSettings(PollingRateHz: 500));
        await _viewModel.FinishEditsAsync();
        Assert.Equal((1000, 500), (_receiver.Values.PollingRateHz, _cable.Values.PollingRateHz));
        Assert.Null(_viewModel.MouseSettingsError);
    }

    [Fact]
    public async Task SettingsOfOneConnectionAreNotEditableWhileAnotherOneCannotBeRead()
    {
        await _viewModel.UpdateBatteryStatusAsync();
        _viewModel.ChangeMouseSetting(new DeviceSettings(DebounceMs: 8));
        (_receiver.IsPresent, _cable.IsPresent, _cable.AnswersSettings) = (false, true, false);
        await _viewModel.UpdateBatteryStatusAsync();
        Assert.Equal(MouseSettingsState.Unreadable, _viewModel.MouseSettingsState);
        Assert.Null(_viewModel.MouseSettings);
        Assert.False(_viewModel.CanWrite(DeviceSettingField.PollingRate));
        Assert.False(_viewModel.MouseSettingsError?.CanRetry);
        _viewModel.ChangeMouseSetting(new DeviceSettings(PollingRateHz: 250));

        (_receiver.IsPresent, _cable.IsPresent) = (true, false);
        await _viewModel.UpdateBatteryStatusAsync();
        await _viewModel.FinishEditsAsync();

        Assert.Equal(MouseSettingsState.Ready, _viewModel.MouseSettingsState);
        Assert.Equal(new DeviceSettings(PollingRateHz: 1000, DebounceMs: 3), _receiver.Values);
        Assert.True(_viewModel.MouseSettingsError?.CanRetry);
    }

    [Fact]
    public async Task ARetryDoesNotRepeatTheEditsOfAnotherMouseThatAnswersInstead()
    {
        await _viewModel.UpdateBatteryStatusAsync();
        _viewModel.ChangeMouseSetting(new DeviceSettings(PollingRateHz: 250));
        (_receiver.IsPresent, _cable.IsPresent) = (false, true);
        await _viewModel.UpdateBatteryStatusAsync();
        _viewModel.ChangeMouseSetting(new DeviceSettings(DebounceMs: 8));
        _cable.AnswersWrites = _cable.AnswersSettings = false;
        await _viewModel.FinishEditsAsync();
        Assert.True(_viewModel.MouseSettingsError?.CanRetry);
        var listed = _viewModel.MouseSettingsError?.Title;

        (_receiver.IsPresent, _cable.IsPresent) = (true, false);
        await _viewModel.RetryMouseSettingAsync();
        await _viewModel.FinishEditsAsync();

        Assert.Equal(_receiver.Target, _viewModel.MouseSettingsTarget);
        Assert.Equal(1000, _receiver.Values.PollingRateHz);
        Assert.Equal((listed, true), (_viewModel.MouseSettingsError?.Title, _viewModel.MouseSettingsError?.CanRetry));

        await _viewModel.RetryMouseSettingAsync();
        await _viewModel.FinishEditsAsync();
        Assert.Equal(new DeviceSettings(PollingRateHz: 250, DebounceMs: 3), _receiver.Values);
        Assert.False(_viewModel.MouseSettingsError?.CanRetry);
    }

    [Fact]
    public async Task AChangeBackAfterAWriteWithoutAnAnswerFailsUntilTheMouseCanTellItsValue()
    {
        await _viewModel.UpdateBatteryStatusAsync();
        _receiver.AnswersWrites = false;
        _receiver.WriteReceived = () =>
        {
            _receiver.AnswersSettings = false;
            _viewModel.ChangeMouseSetting(new DeviceSettings(PollingRateHz: 1000));
        };
        _viewModel.ChangeMouseSetting(new DeviceSettings(PollingRateHz: 500));
        await _viewModel.FinishEditsAsync();
        await _viewModel.FinishEditsAsync();
        Assert.Equal(500, _receiver.Values.PollingRateHz);
        Assert.Equal(
            [SettingWriteStep.Started, SettingWriteStep.Superseded, SettingWriteStep.Started, SettingWriteStep.Failed],
            _steps);

        await _viewModel.RetryMouseSettingAsync();
        await _viewModel.FinishEditsAsync();
        Assert.True(_viewModel.MouseSettingsError?.CanRetry);

        (_receiver.AnswersWrites, _receiver.AnswersSettings, _receiver.WriteReceived) = (true, true, null);
        await _viewModel.RetryMouseSettingAsync();
        await _viewModel.FinishEditsAsync();
        Assert.Equal(1000, _receiver.Values.PollingRateHz);
        Assert.Null(_viewModel.MouseSettingsError);
    }

    [Fact]
    public async Task AConfirmedEditIsSavedAlthoughTheMouseFallsAsleepRightAfterIt()
    {
        await _viewModel.UpdateBatteryStatusAsync();
        _receiver.WriteReceived = () => _receiver.AnswersSettings = false;
        _viewModel.ChangeMouseSetting(new DeviceSettings(PollingRateHz: 500));
        await _viewModel.FinishEditsAsync();

        Assert.Equal([SettingWriteStep.Started, SettingWriteStep.Saved], _steps);
        Assert.Equal(500, _viewModel.MouseSettings?.PollingRateHz);
    }

    /// <summary>One way to reach a mouse. Both connections of a test stand for the same model.</summary>
    private sealed class FakeConnection(string name, ConnectionKind kind) : IHidBackend
    {
        public string Name => "Mouse";

        public DeviceTarget Target { get; } = new("fake", name, name);

        public DeviceSettings Values { get; set; } = new(PollingRateHz: 1000, DebounceMs: 3);

        public bool IsPresent { get; set; } = true;

        public bool AnswersSettings { get; set; } = true;

        /// <summary>False: a write arrives, but its acknowledgement gets lost.</summary>
        public bool AnswersWrites { get; set; } = true;

        public bool RefusesWrites { get; set; }

        public Action? WriteReceived { get; set; }

        public bool SupportsSettingsWrite => true;

        public DeviceStatus? ReadBatteryStatus(bool debug, DeviceTarget? preferred) =>
            IsPresent ? new DeviceStatus(50, false, Name, kind, Target: Target) : null;

        public DeviceSettingsSnapshot? ReadSettingsSnapshot(bool debug)
        {
            const DeviceSettingField Fields = DeviceSettingField.PollingRate | DeviceSettingField.Debounce;
            return IsPresent && AnswersSettings
                ? new DeviceSettingsSnapshot(Values, new DeviceSettingsCapabilities(Fields, Fields, [250, 500, 1000], [], [], 0, 0, 15, []), Target)
                : null;
        }

        public bool ApplySettings(DeviceSettings changes, bool debug)
        {
            if (RefusesWrites)
            {
                return false;
            }

            Values = Values with
            {
                PollingRateHz = changes.PollingRateHz ?? Values.PollingRateHz,
                DebounceMs = changes.DebounceMs ?? Values.DebounceMs,
            };
            WriteReceived?.Invoke();
            return AnswersWrites;
        }
    }
}
