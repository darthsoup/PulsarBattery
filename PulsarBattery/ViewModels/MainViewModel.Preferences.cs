using PulsarBattery.Services;
using System;

namespace PulsarBattery.ViewModels;

/// <summary>User preferences: every setter validates, notifies and persists.</summary>
public sealed partial class MainViewModel
{
    private const double MinimumPollIntervalMinutes = 1.0;

    private double _pollIntervalMinutes;
    private double _logIntervalMinutes;
    private int _alertThresholdUnlockedPercent;
    private int _alertThresholdLockedPercent;
    private bool _enableBeeps;
    private bool _playAlarmOnAllAudioDevices;
    private double _alertCooldownMinutes;
    private bool _minimizeToTrayOnClose;
    private bool _showBatteryInTray;
    private bool _useTaskbarStrip;
    private bool _startWithWindows;
    private string? _lowBatterySoundPath;
    private string? _theme;

    private void LoadPreferences(AppSettings settings)
    {
        // Settings are sanitized on load, so every value is already in range.
        _pollIntervalMinutes = Math.Max(MinimumPollIntervalMinutes, settings.PollIntervalMinutes);
        _logIntervalMinutes = settings.LogIntervalMinutes;
        _alertThresholdUnlockedPercent = settings.AlertThresholdUnlockedPercent;
        _alertThresholdLockedPercent = settings.AlertThresholdLockedPercent;
        _enableBeeps = settings.EnableBeeps;
        _playAlarmOnAllAudioDevices = settings.PlayAlarmOnAllAudioDevices;
        _alertCooldownMinutes = settings.AlertCooldownMinutes;
        _minimizeToTrayOnClose = settings.MinimizeToTrayOnClose;
        _showBatteryInTray = settings.ShowBatteryInTray;
        _useTaskbarStrip = settings.UseTaskbarStrip;
        _lowBatterySoundPath = settings.LowBatterySoundPath;
        _theme = settings.Theme;

        RefreshStartWithWindows();
    }

    /// <summary>Windows Settings and Task Manager can change the startup entry while the app runs.</summary>
    public void RefreshStartWithWindows()
    {
        var isInstalled = SelfInstallService.IsRunningFromInstallDirectory() && SelfInstallService.IsCurrentExecutableBundled();
        var isEnabled = isInstalled
            && StartupRegistrationService.IsEnabledForExecutable(SelfInstallService.GetCurrentExecutablePath());
        SetProperty(ref _startWithWindows, isEnabled, nameof(StartWithWindows));
    }

    public double PollIntervalMinutes
    {
        get => _pollIntervalMinutes;
        set
        {
            if (!double.IsFinite(value))
            {
                return;
            }

            var clampedMinutes = Math.Clamp(value, MinimumPollIntervalMinutes, 120);
            if (SetProperty(ref _pollIntervalMinutes, clampedMinutes))
            {
                SchedulePoll();
                AppSettingsService.Update(settings => settings with { PollIntervalMinutes = clampedMinutes });
            }
        }
    }

    public double LogIntervalMinutes
    {
        get => _logIntervalMinutes;
        set
        {
            if (!double.IsFinite(value))
            {
                return;
            }

            var clampedMinutes = Math.Clamp(value, 1.0, 240);
            if (SetProperty(ref _logIntervalMinutes, clampedMinutes))
            {
                AppSettingsService.Update(settings => settings with { LogIntervalMinutes = clampedMinutes });
            }
        }
    }

    public int AlertThresholdUnlockedPercent
    {
        get => _alertThresholdUnlockedPercent;
        set
        {
            var clamped = Math.Clamp(value, 0, 100);
            if (SetProperty(ref _alertThresholdUnlockedPercent, clamped))
            {
                AppSettingsService.Update(settings => settings with { AlertThresholdUnlockedPercent = clamped });
                // The threshold feeds TrayIconState.IsLow and RingState, so recolor promptly.
                NotifyTrayProperties();
                OnPropertyChanged(nameof(RingState));
            }
        }
    }

    public int AlertThresholdLockedPercent
    {
        get => _alertThresholdLockedPercent;
        set
        {
            var clamped = Math.Clamp(value, 0, 100);
            if (SetProperty(ref _alertThresholdLockedPercent, clamped))
            {
                AppSettingsService.Update(settings => settings with { AlertThresholdLockedPercent = clamped });
            }
        }
    }

    public bool EnableBeeps
    {
        get => _enableBeeps;
        set
        {
            if (SetProperty(ref _enableBeeps, value))
            {
                AppSettingsService.Update(settings => settings with { EnableBeeps = value });
                if (!value)
                {
                    NotificationHelper.StopLowBatterySound();
                }
            }
        }
    }

    public bool PlayAlarmOnAllAudioDevices
    {
        get => _playAlarmOnAllAudioDevices;
        set
        {
            if (SetProperty(ref _playAlarmOnAllAudioDevices, value))
            {
                AppSettingsService.Update(settings => settings with { PlayAlarmOnAllAudioDevices = value });
            }
        }
    }

    public double AlertCooldownMinutes
    {
        get => _alertCooldownMinutes;
        set
        {
            if (!double.IsFinite(value))
            {
                return;
            }

            var clampedMinutes = Math.Clamp(value, 0, 24 * 60);
            if (SetProperty(ref _alertCooldownMinutes, clampedMinutes))
            {
                AppSettingsService.Update(settings => settings with { AlertCooldownMinutes = clampedMinutes });
            }
        }
    }

    public bool MinimizeToTrayOnClose
    {
        get => _minimizeToTrayOnClose;
        set
        {
            if (SetProperty(ref _minimizeToTrayOnClose, value))
            {
                AppSettingsService.Update(settings => settings with { MinimizeToTrayOnClose = value });
            }
        }
    }

    /// <summary>What the taskbar shows: 0 the logo, 1 the percentage in the icon, 2 the strip.</summary>
    public int TaskbarDisplay
    {
        get => _useTaskbarStrip ? 2 : _showBatteryInTray ? 1 : 0;
        set
        {
            if (value == TaskbarDisplay || value is < 0 or > 2)
            {
                return;
            }

            _useTaskbarStrip = value == 2;
            _showBatteryInTray = value == 2 ? _showBatteryInTray : value == 1;
            AppSettingsService.Update(settings => settings with
            {
                ShowBatteryInTray = _showBatteryInTray,
                UseTaskbarStrip = _useTaskbarStrip,
            });
            OnPropertyChanged(nameof(TaskbarDisplay));
            OnPropertyChanged(nameof(UseTaskbarStrip));
            NotifyTrayProperties();
        }
    }

    public bool UseTaskbarStrip => _useTaskbarStrip;

    /// <summary>Falls back to the real state when Windows rejects the change, so callers compare after setting.</summary>
    public bool StartWithWindows
    {
        get => _startWithWindows;
        set
        {
            if (!SetProperty(ref _startWithWindows, value))
            {
                return;
            }

            var result = StartupRegistrationService.SetEnabled(value);
            if (!result.Success)
            {
                SetProperty(ref _startWithWindows, result.IsEnabled);
            }
        }
    }

    public string? LowBatterySoundPath
    {
        get => _lowBatterySoundPath;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? null : value;
            if (SetProperty(ref _lowBatterySoundPath, normalized))
            {
                AppSettingsService.Update(settings => settings with { LowBatterySoundPath = normalized });
                NotificationHelper.StopLowBatterySound();
            }
        }
    }

    /// <summary>"light", "dark", or null to follow Windows; applied by the main window.</summary>
    public string? Theme
    {
        get => _theme;
        set
        {
            var normalized = AppSettings.NormalizeTheme(value);
            if (SetProperty(ref _theme, normalized))
            {
                AppSettingsService.Update(settings => settings with { Theme = normalized });
            }
        }
    }
}
