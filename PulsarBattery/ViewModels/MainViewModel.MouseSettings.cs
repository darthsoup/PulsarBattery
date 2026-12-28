using Microsoft.UI.Xaml;
using PulsarBattery.Device;
using PulsarBattery.Insights;
using PulsarBattery.Services;
using PulsarBattery.Tools;
using System;
using System.Collections.Generic;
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
}

public sealed record SettingWrite(DeviceSettingField Field, SettingWriteStep Step);

/// <param name="Edits">The changes that did not reach the mouse, latest last, so they can be tried again.</param>
public sealed record MouseSettingsError(string Title, string Message, IReadOnlyList<DeviceSettings> Edits);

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
    private string? _deviceSettingsModel;
    private int? _deviceSettingsProtocolModelId;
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
    /// <param name="edit">Holds the one setting to change.</param>
    public void ChangeMouseSetting(DeviceSettings edit)
    {
        // Name the stage on screen: the button on the mouse may have switched to another one since the last read.
        if (edit.Dpi is not null && edit.DpiStage is null && CanWrite(DeviceSettingField.DpiStage))
        {
            edit = edit with { DpiStage = MouseSettings?.DpiStage };
        }

        if (MouseSettings is not { } shown || !CanWrite(SettingEdits.Field(edit)) || SettingEdits.IsAlreadyIn(shown, edit))
        {
            return;
        }

        _settingEdits.Add(edit);
        ShowFailedEdits(FailedEditsExcept(SettingEdits.Field(edit)), _mouseSettingsError?.Message);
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
        var error = _mouseSettingsError;
        if (!IsDeviceConnected)
        {
            await RefreshDeviceSettingsAsync();
        }

        if (error is not null && IsDeviceConnected && ReferenceEquals(error, _mouseSettingsError))
        {
            ClearMouseSettingsError();
            // The mouse only takes a DPI value for its active stage, so a switch to another stage goes last.
            foreach (var edit in error.Edits.OrderBy(edit => SettingEdits.Field(edit) == DeviceSettingField.DpiStage))
            {
                if (edit is { Dpi: not null, DpiStage: int stage })
                {
                    ChangeMouseSetting(new DeviceSettings(DpiStage: stage));
                }

                ChangeMouseSetting(edit);
            }
        }
    }

    public void ClearMouseSettingsError() => MouseSettingsError = null;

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
        var sameDevice = string.Equals(_deviceSettingsModel, status.Model, StringComparison.Ordinal)
            && _deviceSettingsProtocolModelId == status.ProtocolModelId;
        if (sameDevice && !isReconnect)
        {
            return;
        }

        _settingsReadPending = true;
        _settingsReadFailed = false;
        _automaticSettingsReads = 0;
        HasUnansweredSettingsRead = false;
        if (!sameDevice)
        {
            _deviceSettingsModel = status.Model;
            _deviceSettingsProtocolModelId = status.ProtocolModelId;
            _settingEdits.Clear();
            UpdateDeviceSettings(null);
            ClearMouseSettingsError();
        }

        OnPropertyChanged(nameof(MouseSettingsState));
    }

    private Task<DeviceSettingsSnapshot?> ReadDeviceSettingsAsync() =>
        Task.Run(() => _batteryReader.ReadDeviceSettingsSnapshot());

    private void UpdateDeviceSettings(DeviceSettingsSnapshot? snapshot)
    {
        var settings = snapshot?.Values;
        var capabilities = snapshot?.Capabilities;
        if (Equals(_deviceSettings, settings) && Equals(_deviceSettingsCapabilities, capabilities))
        {
            return;
        }

        _deviceSettings = settings;
        _deviceSettingsCapabilities = capabilities;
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

    private async Task WriteEditAsync(DeviceSettings edit, int lifecycleVersion)
    {
        var field = SettingEdits.Field(edit);
        SettingWriteChanged?.Invoke(this, new SettingWrite(field, SettingWriteStep.Started));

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

        var saved = _deviceSettings is { } known && SettingEdits.IsAlreadyIn(known, edit);
        var confirmed = false;
        if (!saved && IsDeviceConnected && !_settingsReadPending)
        {
            confirmed = await Task.Run(() => _batteryReader.ApplyDeviceSettings(edit)) == true;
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
                    SettingEdits.Merge(_deviceSettings, edit),
                    _deviceSettingsCapabilities!));
            }

            saved = confirmed && _deviceSettings is { } reported && SettingEdits.IsAlreadyIn(reported, edit);
        }

        _settingEdits.Finish();
        OnPropertyChanged(nameof(MouseSettings));
        if (!saved)
        {
            ShowFailedEdits(
                [.. FailedEditsExcept(field), edit],
                Loc.T(!IsDeviceConnected ? "The mouse is asleep or out of range. Move it, then try again."
                    : confirmed ? "The mouse still reports the old value. Reconnect it, then try again."
                    : "The mouse did not accept the new value. Move it to wake it up, close other mouse software, then try again."));
        }

        SettingWriteChanged?.Invoke(this, new SettingWrite(field, saved ? SettingWriteStep.Saved : SettingWriteStep.Failed));
    }

    private IEnumerable<DeviceSettings> FailedEditsExcept(DeviceSettingField field) =>
        _mouseSettingsError?.Edits.Where(edit => SettingEdits.Field(edit) != field) ?? [];

    private void ShowFailedEdits(IEnumerable<DeviceSettings> failed, string? message)
    {
        DeviceSettings[] edits = [.. failed];
        MouseSettingsError = edits.Length == 0 ? null : new MouseSettingsError(
            string.Format(
                CultureInfo.CurrentCulture,
                Loc.T("Not changed: {0}"),
                string.Join(", ", edits.Select(edit => SettingText.Name(SettingEdits.Field(edit))))),
            message!,
            edits);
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
