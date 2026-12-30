using Microsoft.UI.Xaml;
using PulsarBattery.Device;
using PulsarBattery.Insights;
using PulsarBattery.Services;
using PulsarBattery.Tools;
using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

namespace PulsarBattery.ViewModels;

public enum MouseSettingsState
{
    /// <summary>The first read has not finished.</summary>
    Reading,
    NoMouse,
    /// <summary>The mouse reports its level but did not answer the settings read, usually because it sleeps.</summary>
    Unreadable,
    Unsupported,
    Ready,
    /// <summary>Values of the last read; the mouse is out of reach, so nothing can be written.</summary>
    LastKnown,
}

public enum SettingWriteStep
{
    Started,
    Saved,
    Failed,
    /// <summary>Not written either, but a newer choice for the same setting is already on its way.</summary>
    Superseded,
}

public sealed record SettingWrite(DeviceSettingField Field, SettingWriteStep Step);

/// <param name="Field">The setting that failed last.</param>
/// <param name="CanRetry">False when every failed change was made for another mouse than the one shown now.</param>
public sealed record MouseSettingsError(string Title, string Message, DeviceSettingField Field, bool CanRetry);

/// <summary>On-device settings: what the mouse reports, what it can change, and writing the changes one by one.</summary>
public sealed partial class MainViewModel
{
    // A model without settings support would otherwise cost a long wait on every poll.
    private const int MaximumAutomaticSettingsReads = 3;

    // Spinning or dragging through values must not wear out the memory of the mouse with a write for each.
    private static readonly TimeSpan EditSettleTime = TimeSpan.FromMilliseconds(300);

    private readonly SettingEdits _settingEdits = new();
    private DispatcherTimer? _editTimer;
    private Task _editWrites = Task.CompletedTask;
    private DeviceSettings? _deviceSettings;
    private DeviceSettingsCapabilities? _deviceSettingsCapabilities;
    private DeviceTarget? _deviceSettingsTarget;
    private DeviceTarget? _reportedTarget;
    private bool _settingsReadPending = true;
    private bool _settingsReadFailed;
    private int _automaticSettingsReads;
    private bool _isApplyingDeviceSetting;
    private bool _isReadingDeviceSettings;
    private bool _isMouseSettingsPageActive;
    private bool _hasUnansweredSettingsRead;
    private MouseSettingsError? _mouseSettingsError;

    /// <summary>Raised on the UI thread for every change that is written to the mouse.</summary>
    public event EventHandler<SettingWrite>? SettingWriteChanged;

    public MouseSettingsState MouseSettingsState =>
        _deviceSettings is not null
            ? !HasReadableSettings ? MouseSettingsState.Unsupported
            : IsDeviceConnected ? MouseSettingsState.Ready
            : MouseSettingsState.LastKnown
        : !IsDeviceConnected
            ? _hasCompletedRead ? MouseSettingsState.NoMouse : MouseSettingsState.Reading
        : _settingsReadFailed ? MouseSettingsState.Unreadable
        : MouseSettingsState.Reading;

    private bool HasReadableSettings => _deviceSettingsCapabilities is { Readable: not DeviceSettingField.None };

    /// <summary>The settings to show: what the mouse reported, with edits that are still on their way.</summary>
    public DeviceSettings? MouseSettings => _deviceSettings is null ? null : _settingEdits.ApplyTo(_deviceSettings);

    /// <summary>What the mouse itself reported last, without edits on their way.</summary>
    public DeviceSettings? ReportedMouseSettings => _deviceSettings;

    public DeviceSettingsCapabilities? SettingsCapabilities => _deviceSettingsCapabilities;

    /// <summary>The mouse these settings belong to. Another one of the same model, or another connection, is not equal.</summary>
    public DeviceTarget? MouseSettingsTarget => _deviceSettingsTarget;

    public MouseSettingsError? MouseSettingsError
    {
        get => _mouseSettingsError;
        private set => SetProperty(ref _mouseSettingsError, value);
    }

    /// <summary>The last requested read got no answer, although the mouse has not been given up as gone yet.</summary>
    public bool HasUnansweredSettingsRead
    {
        get => _hasUnansweredSettingsRead;
        private set => SetProperty(ref _hasUnansweredSettingsRead, value);
    }

    public bool IsApplyingDeviceSetting => _isApplyingDeviceSetting;

    public bool IsReadingDeviceSettings => _isReadingDeviceSettings;

    public string PollingRateText => (_deviceSettings?.PollingRateHz ?? _linkRateHz) is int hz ? $"{hz} Hz" : "–";

    public string DpiText => _deviceSettings?.Dpi is int dpi
        ? _deviceSettings.DpiStage is int stage
            ? $"{dpi} ({string.Format(CultureInfo.CurrentCulture, Loc.T("Stage {0}"), stage)})"
            : dpi.ToString(CultureInfo.CurrentCulture)
        : "–";

    /// <summary>Neither a poll nor a running write gates this, so no control is disabled while someone uses it.</summary>
    public bool CanWrite(DeviceSettingField field) =>
        _isRunning && IsDeviceConnected && _deviceSettingsCapabilities?.CanWrite(field) == true;

    /// <summary>Shows the change at once and writes it as soon as the user pauses and the mouse is free.</summary>
    /// <param name="change">Holds the one setting to change. A DPI value names the stage it was chosen for.</param>
    public void ChangeMouseSetting(DeviceSettings change)
    {
        if (MouseSettings is not { } shown
            || _deviceSettingsTarget is not { } target
            || !CanWrite(SettingEdits.Field(change))
            || SettingEdits.IsAlreadyIn(shown, change))
        {
            return;
        }

        _settingEdits.Add(new SettingEdit(change, target));
        ShowFailedEdits();
        OnPropertyChanged(nameof(MouseSettings));

        if (_editTimer is null)
        {
            _editTimer = new DispatcherTimer { Interval = EditSettleTime };
            _editTimer.Tick += (_, _) => _ = WriteWaitingEditsAsync();
        }

        _editTimer.Stop();
        _editTimer.Start();
    }

    public async Task RetryMouseSettingAsync()
    {
        var clickedFor = _deviceSettingsTarget;

        // Out of reach nothing can be written, and the last read can have missed a single setting or the whole mouse.
        if (_settingsReadPending || _settingEdits.Failed.Any(edit => !CanWrite(edit.Field)))
        {
            await RefreshDeviceSettingsAsync();
        }

        // Another mouse that answers instead can have failed edits of its own, which nobody asked to repeat now.
        // Without a fresh read, a change back to the last known value would be dropped as already made.
        if (_deviceSettingsTarget is { } target && target == clickedFor && !_settingsReadPending)
        {
            var changes = _settingEdits.TakeFailed(target, CanWrite, MouseSettings?.DpiStage);
            ShowFailedEdits();
            foreach (var change in changes)
            {
                ChangeMouseSetting(change);
            }
        }
    }

    public void ClearMouseSettingsError()
    {
        _settingEdits.ForgetFailed();
        MouseSettingsError = null;
    }

    public void DismissMouseSettingsNotice()
    {
        ClearMouseSettingsError();
        HasUnansweredSettingsRead = false;
    }

    public void SetMouseSettingsPageActive(bool active)
    {
        _isMouseSettingsPageActive = active;
        if (!active)
        {
            ClearMouseSettingsError();
        }
    }

    public async Task RefreshDeviceSettingsAsync()
    {
        // The search below gives up at once while a poll is running, and a click would go without an answer.
        await _batteryUpdateLock.WaitAsync();
        _batteryUpdateLock.Release();
        if (IsDeviceConnected && await TryRefreshSettingsAsync())
        {
            return;
        }

        // Settings reads stay on the last HID path; a full scan finds a mouse that moved to the cable or another port.
        _settingsReadPending = true;
        await UpdateBatteryStatusAsync(refreshSettings: true);
        HasUnansweredSettingsRead = IsDeviceConnected && _settingsReadPending;
    }

    private async Task<bool> TryRefreshSettingsAsync()
    {
        if (!_isRunning || !_isHistoryLoaded)
        {
            return false;
        }

        await _batteryUpdateLock.WaitAsync();
        var lifecycleVersion = _lifecycleVersion;
        SetReadingDeviceSettings(true);
        try
        {
            var snapshot = _isRunning ? await ReadDeviceSettingsAsync() : null;
            if (snapshot is null || !IsCurrentLifecycle(lifecycleVersion))
            {
                return false;
            }

            AcceptSettingsSnapshot(snapshot);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(nameof(MainViewModel), ex);
            return false;
        }
        finally
        {
            SetReadingDeviceSettings(false);
            _batteryUpdateLock.Release();
        }
    }

    /// <summary>Runs inside a status update, right after the mouse answered.</summary>
    private async Task ReadSettingsWithStatusAsync(bool requested, int lifecycleVersion)
    {
        var retry = _settingsReadPending && _automaticSettingsReads < MaximumAutomaticSettingsReads;
        if (!requested && !retry && !(_isWindowActive && _isMouseSettingsPageActive))
        {
            return;
        }

        _automaticSettingsReads++;
        var snapshot = await ReadDeviceSettingsAsync();
        if (IsCurrentLifecycle(lifecycleVersion))
        {
            AcceptSettingsSnapshot(snapshot);
        }
    }

    /// <summary>A sleeping mouse still reports its level but no settings, so a miss keeps the last known values.</summary>
    private void AcceptSettingsSnapshot(DeviceSettingsSnapshot? snapshot)
    {
        _settingsReadPending = snapshot is null;
        _settingsReadFailed = snapshot is null;
        if (snapshot is not null)
        {
            HasUnansweredSettingsRead = false;
            UpdateDeviceSettings(snapshot);
        }

        OnPropertyChanged(nameof(MouseSettingsState));
    }

    private void TrackSettingsIdentity(PulsarBatteryReader.BatteryStatus status, bool isReconnect)
    {
        var isSameMouse = _reportedTarget == status.Target;
        if (isSameMouse && !isReconnect)
        {
            return;
        }

        _settingsReadPending = true;
        _settingsReadFailed = false;
        _automaticSettingsReads = 0;
        HasUnansweredSettingsRead = false;
        if (!isSameMouse)
        {
            // Another connection may be another mouse of the same model, and nobody knows yet whether it can be read.
            _reportedTarget = status.Target;
            UpdateDeviceSettings(null);
        }

        OnPropertyChanged(nameof(MouseSettingsState));
    }

    private Task<DeviceSettingsSnapshot?> ReadDeviceSettingsAsync() =>
        Task.Run(() => _batteryReader.ReadDeviceSettingsSnapshot());

    private void UpdateDeviceSettings(DeviceSettingsSnapshot? snapshot)
    {
        var settings = snapshot?.Values;
        var capabilities = snapshot?.Capabilities;
        var target = snapshot?.Target;
        if (Equals(_deviceSettings, settings) && Equals(_deviceSettingsCapabilities, capabilities) && _deviceSettingsTarget == target)
        {
            return;
        }

        _deviceSettings = settings;
        _deviceSettingsCapabilities = capabilities;
        _deviceSettingsTarget = target;
        _settingEdits.GiveUpOthers(target);
        ShowFailedEdits();
        OnPropertyChanged(nameof(MouseSettingsState));
        OnPropertyChanged(nameof(SettingsCapabilities));
        OnPropertyChanged(nameof(MouseSettings));
        OnPropertyChanged(nameof(PollingRateText));
        OnPropertyChanged(nameof(DpiText));
    }

    /// <summary>Writes without waiting for the user to pause; ends when no edit is left.</summary>
    private Task WriteWaitingEditsAsync()
    {
        if (_editTimer is { IsEnabled: true })
        {
            _editTimer.Stop();
            if (_editWrites.IsCompleted)
            {
                _editWrites = RunEditWritesAsync();
            }
        }

        return _editWrites;
    }

    private async Task RunEditWritesAsync()
    {
        SetApplyingDeviceSetting(true);
        await _batteryUpdateLock.WaitAsync();
        try
        {
            // A running timer means the user is still choosing; its tick comes back here.
            while (_isRunning && _editTimer?.IsEnabled == false && _settingEdits.Start() is { } edit)
            {
                await WriteEditAsync(edit, _lifecycleVersion);
            }
        }
        catch (Exception ex)
        {
            Log.Error(nameof(MainViewModel), ex);
            _settingEdits.Clear();
            OnPropertyChanged(nameof(MouseSettings));
        }
        finally
        {
            SetApplyingDeviceSetting(false);
            _batteryUpdateLock.Release();
        }
    }

    private async Task WriteEditAsync(SettingEdit edit, int lifecycleVersion)
    {
        SettingWriteChanged?.Invoke(this, new SettingWrite(edit.Field, SettingWriteStep.Started));

        // Edits only go to a mouse that has answered a settings read since it connected or last missed one, so ask first.
        if (_settingsReadPending && IsDeviceConnected)
        {
            var current = await ReadDeviceSettingsAsync();
            if (!IsCurrentLifecycle(lifecycleVersion))
            {
                return;
            }

            AcceptSettingsSnapshot(current);
        }

        // Values of another mouse, or from before a write without an answer, say nothing about this edit.
        var isCurrent = edit.Target == _deviceSettingsTarget && !_settingsReadPending;
        var saved = isCurrent && _deviceSettings is { } known && SettingEdits.IsAlreadyIn(known, edit.Change);
        var confirmed = false;
        if (isCurrent && !saved && IsDeviceConnected)
        {
            confirmed = await Task.Run(() => _batteryReader.ApplyDeviceSettings(edit.Change, edit.Target)) == true;
            var snapshot = IsCurrentLifecycle(lifecycleVersion) ? await ReadDeviceSettingsAsync() : null;
            if (!IsCurrentLifecycle(lifecycleVersion))
            {
                return;
            }

            AcceptSettingsSnapshot(snapshot);
            if (snapshot is null && confirmed && _deviceSettings is not null)
            {
                // The write itself was verified; the mouse only fell asleep before the second read.
                UpdateDeviceSettings(new DeviceSettingsSnapshot(
                    SettingEdits.Merge(_deviceSettings, edit.Change),
                    _deviceSettingsCapabilities!,
                    edit.Target));
            }

            saved = confirmed && _deviceSettings is { } reported && !SettingEdits.IsContradictedBy(reported, edit.Change);
        }

        var step = SettingWriteStep.Superseded;
        if (saved)
        {
            step = SettingWriteStep.Saved;
            _settingEdits.Finish();
        }
        else if (_settingEdits.Fail())
        {
            step = SettingWriteStep.Failed;
            ShowFailedEdits(Loc.T(!IsDeviceConnected ? "The mouse is asleep or out of range. Move it, then try again."
                : confirmed ? "The mouse still reports the old value. Reconnect it, then try again."
                : "The mouse did not accept the new value. Move it to wake it up, close other mouse software, then try again."));
        }

        OnPropertyChanged(nameof(MouseSettings));
        SettingWriteChanged?.Invoke(this, new SettingWrite(edit.Field, step));
    }

    /// <param name="reason">Why the last edit failed; null keeps the text of the notice that is already there.</param>
    private void ShowFailedEdits(string? reason = null)
    {
        var failed = _settingEdits.Failed;
        var canRetry = failed.Any(edit => edit.Target == _deviceSettingsTarget);
        MouseSettingsError = failed.Count == 0 ? null : new MouseSettingsError(
            string.Format(
                CultureInfo.CurrentCulture,
                Loc.T("Not changed: {0}"),
                string.Join(", ", failed.Select(edit => SettingText.Name(edit.Change)))),
            canRetry
                ? reason ?? _mouseSettingsError!.Message
                : Loc.T("Another mouse, or the same one on another connection, answered before the change was made. Set the value again if you still want it."),
            failed[^1].Field,
            canRetry);
    }

    private void SetApplyingDeviceSetting(bool value)
    {
        _isApplyingDeviceSetting = value;
        OnPropertyChanged(nameof(IsApplyingDeviceSetting));
        OnPropertyChanged(nameof(CanRefresh));
    }

    private void SetReadingDeviceSettings(bool value)
    {
        _isReadingDeviceSettings = value;
        OnPropertyChanged(nameof(CanRefresh));
    }

    private void NotifyMouseSettingsAvailability()
    {
        OnPropertyChanged(nameof(MouseSettingsState));
        OnPropertyChanged(nameof(CanRefresh));
    }
}
