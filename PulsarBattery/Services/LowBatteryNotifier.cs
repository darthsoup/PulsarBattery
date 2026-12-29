using PulsarBattery.Tools;
using System;
using System.IO;

namespace PulsarBattery.Services;

/// <param name="IsMuted">The alarm already sounds or the user wants silence, so Windows adds no sound of its own.</param>
internal sealed record LowBatteryToast(
    string Title, string Message, string Detail, bool IsTest, bool IsMuted = false, bool HasStopButton = false);

/// <summary>Decides how the alarm sound and the toast work together. Windows is injected, so tests stay silent.</summary>
internal sealed class LowBatteryNotifier
{
    /// <summary>How Windows returns the "Stop alarm" button's argument; a click anywhere else has another or none.</summary>
    internal const string StopAlarmArgument = "action=stop";

    private readonly object _gate = new();
    private readonly AlarmSoundPlayer _alarm;
    private readonly string _defaultSoundPath;
    private readonly Func<AppSettings> _getSettings;
    private readonly Func<LowBatteryToast, bool> _showToast;
    private readonly Action _withdrawToasts;
    private readonly Action _openWindow;
    private LowBatteryToast? _soundingToast;
    private bool _wasWarningLost;
    private BatteryMonitor.Mouse? _warnedMouse;
    private bool _isTest;
    private bool _isTestToastShown;

    /// <param name="showToast">Returns false when the user cannot see the toast.</param>
    public LowBatteryNotifier(
        AlarmSoundPlayer alarm,
        string defaultSoundPath,
        Func<AppSettings> getSettings,
        Func<LowBatteryToast, bool> showToast,
        Action withdrawToasts,
        Action openWindow)
    {
        _alarm = alarm;
        _defaultSoundPath = defaultSoundPath;
        _getSettings = getSettings;
        _showToast = showToast;
        _withdrawToasts = withdrawToasts;
        _openWindow = openWindow;
        _alarm.Silent += OnAlarmSilent;
    }

    /// <summary>A real warning sounds right now; the test from the settings page does not count.</summary>
    public bool IsWarningSounding
    {
        get { lock (_gate) return _soundingToast is { IsTest: false } && _alarm.IsPlaying; }
    }

    /// <summary>The last real warning reached nobody, neither as a toast nor as a sound.</summary>
    public bool WasWarningLost
    {
        get { lock (_gate) return _wasWarningLost; }
    }

    /// <summary>What has reached the user from the last test; stopping it or a real warning ends its alarm.</summary>
    public (bool IsToastShown, AlarmProgress Alarm) TestResult
    {
        get { lock (_gate) return (_isTestToastShown, _isTest ? _alarm.Progress : AlarmProgress.None); }
    }

    /// <summary>Returns whether the toast or the sound reached the user.</summary>
    public bool Notify(int percentage, int threshold, BatteryMonitor.Mouse? mouse, bool isTest)
    {
        lock (_gate)
        {
            StopAlarm();
            var settings = _getSettings();
            // The alarm does not depend on the toast, which Windows can hide while the session is locked.
            var isSounding = settings.EnableBeeps && StartAlarm(settings);
            var isReminder = percentage >= settings.AlertThresholdUnlockedPercent;
            var toast = (isTest ? CreateTest(threshold) : CreateWarning(percentage, mouse?.Model, isReminder)) with
            {
                IsMuted = isSounding || !settings.EnableBeeps,
                HasStopButton = isSounding,
            };
            _soundingToast = isSounding ? toast : null;
            var isToastShown = _showToast(toast);
            var isNoticed = isToastShown || isSounding;
            _isTest = isTest;
            if (isTest)
            {
                _isTestToastShown = isToastShown;
            }
            else
            {
                _wasWarningLost = !isNoticed;
                _warnedMouse = mouse;
            }

            return isNoticed;
        }
    }

    public void StopAlarm()
    {
        lock (_gate)
        {
            _soundingToast = null;
            _alarm.Stop();
        }
    }

    public void Clear()
    {
        StopAlarm();
        _withdrawToasts();
    }

    /// <summary>Withdraws the warning only if it is about this mouse.</summary>
    public void Clear(BatteryMonitor.Mouse mouse)
    {
        lock (_gate)
        {
            if (_warnedMouse != mouse)
            {
                return;
            }
        }

        Clear();
    }

    public void OnToastInvoked(string argument)
    {
        StopAlarm();
        if (argument != StopAlarmArgument)
        {
            _openWindow();
        }
    }

    // The toast went out muted for an alarm nobody heard: show it again with the normal Windows sound.
    private void OnAlarmSilent(object? sender, EventArgs e)
    {
        lock (_gate)
        {
            if (_soundingToast is not { } toast || _alarm.IsPlaying)
            {
                return;
            }

            _soundingToast = null;
            var isToastShown = _showToast(toast with { IsMuted = false, HasStopButton = false });
            if (toast.IsTest)
            {
                _isTestToastShown |= isToastShown;
            }
            else if (!isToastShown)
            {
                _wasWarningLost = true;
            }
        }
    }

    private bool StartAlarm(AppSettings settings)
    {
        var fallback = ToSoundUri(_defaultSoundPath);
        var sound = ToSoundUri(settings.LowBatterySoundPath) ?? fallback;
        if (sound is null)
        {
            Log.Warn(nameof(LowBatteryNotifier), "The default low-battery sound file is unavailable.");
            return false;
        }

        return _alarm.Play(sound, settings.PlayAlarmOnAllAudioDevices, fallback);
    }

    private static Uri? ToSoundUri(string? path) =>
        !string.IsNullOrWhiteSpace(path) && File.Exists(path) &&
        Uri.TryCreate(Path.GetFullPath(path), UriKind.Absolute, out var uri) && uri.IsFile
            ? uri
            : null;

    private static LowBatteryToast CreateWarning(int percentage, string? model, bool isReminder) => new(
        Loc.T(isReminder ? "Time to charge your mouse" : "Mouse battery low"),
        string.Format(Loc.T("{0} has {1}% left."), string.IsNullOrWhiteSpace(model) ? Loc.T("Your mouse") : model, percentage),
        Loc.T("Connect the USB cable to charge."),
        IsTest: false);

    private static LowBatteryToast CreateTest(int threshold) => new(
        Loc.T("Test: mouse battery low"),
        Loc.T("A real warning looks and sounds like this."),
        threshold > 0
            ? string.Format(Loc.T("It appears when the mouse battery drops below {0}% and is not charging."), threshold)
            : Loc.T("The low battery warning is currently turned off."),
        IsTest: true);
}
