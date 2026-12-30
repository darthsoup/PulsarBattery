using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using PulsarBattery.Tools;
using System;
using System.IO;
using System.Threading.Tasks;

namespace PulsarBattery.Services;

/// <summary>Connects the low-battery warning to Windows notifications and audio.</summary>
internal static class NotificationHelper
{
    private const string ToastGroup = "low-battery";
    private static readonly TimeSpan WithdrawalTimeout = TimeSpan.FromSeconds(1);

    // Guards registration only. The notifier calls in here under its own lock, so never call it while holding this one.
    private static readonly object Gate = new();
    private static bool _initialized;
    private static bool _registered;
    private static bool _shuttingDown;
    private static Task _withdrawal = Task.CompletedTask;
    private static readonly AlarmSoundPlayer AlertSound = new(
        WindowsAlarmAudio.EnumerateOutputsAsync, WindowsAlarmAudio.CreateDefaultPlayback);
    private static readonly LowBatteryNotifier Notifier = new(
        AlertSound,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Media", "Alarm02.wav"),
        () => AppSettingsService.Current, ShowToast, WithdrawToasts, App.ShowMainWindow);

    /// <summary>Windows hides this app's notifications, so only the alarm sound can warn.</summary>
    public static bool AreNotificationsBlocked
    {
        get
        {
            try
            {
                return AppNotificationManager.Default.Setting != AppNotificationSetting.Enabled;
            }
            catch (Exception ex)
            {
                Log.Warn(nameof(NotificationHelper), $"Notification setting unavailable: {ex.Message}");
                return false;
            }
        }
    }

    /// <summary>A real warning sounds right now; the test from the settings page does not count.</summary>
    public static bool IsWarningSounding => Notifier.IsWarningSounding;

    /// <summary>The last real warning reached nobody, neither as a toast nor as a sound.</summary>
    public static bool WasWarningLost => Notifier.WasWarningLost;

    public static void Init()
    {
        lock (Gate)
        {
            EnsureRegistered();
        }

        // A warning left by a crashed run is out of date; the first battery check decides anew.
        WithdrawToasts();
    }

    /// <summary>Returns whether the toast or the sound reached the user.</summary>
    /// <param name="isTest">Shows what a warning is like, in words that nobody takes for a real one.</param>
    public static bool NotifyLowBattery(int batteryPercentage, int thresholdPercent, BatteryMonitor.Mouse? mouse, bool isTest = false) =>
        Notifier.Notify(batteryPercentage, thresholdPercent, mouse, isTest);

    /// <summary>Windows 11 hides new tray icons, so closing the window for the first time looks like an exit.</summary>
    public static void ShowTrayHint() => ShowToast(new LowBatteryToast(
        Loc.T("Pulsar Battery keeps running"),
        Loc.T("It stays next to the clock and warns you when the battery is low."),
        Loc.T("To exit, right-click its icon."),
        IsTest: true, IsMuted: true));

    /// <summary>The warning no longer applies: silences the alarm and withdraws the toast.</summary>
    public static void ClearLowBattery() => Notifier.Clear();

    /// <summary>This mouse charges now; the warning of another one stays.</summary>
    public static void ClearLowBattery(BatteryMonitor.Mouse mouse) => Notifier.Clear(mouse);

    public static void StopLowBatterySound() => Notifier.StopAlarm();

    /// <summary>The alarm sounds or is about to, whether as a real warning or as a test.</summary>
    public static bool IsLowBatterySoundPlaying => AlertSound.IsPlaying;

    /// <summary>What has reached the user from the last test; the alarm is only confirmed after a moment.</summary>
    public static (bool IsToastShown, AlarmProgress Alarm) TestResult => Notifier.TestResult;

    public static void Unregister()
    {
        lock (Gate)
        {
            _shuttingDown = true;
            AlertSound.Dispose();
            if (!_registered)
            {
                return;
            }

            try
            {
                // Once the app is gone, nobody could withdraw the warning when the mouse charges.
                WithdrawToasts();
                _withdrawal.Wait(WithdrawalTimeout);
                AppNotificationManager.Default.Unregister();
            }
            catch (Exception ex)
            {
                Log.Error(nameof(NotificationHelper), $"Notification unregister failed: {ex}");
            }
            finally
            {
                _registered = false;
            }
        }
    }

    private static bool EnsureRegistered()
    {
        if (_shuttingDown)
        {
            return false;
        }

        if (_registered)
        {
            return true;
        }

        try
        {
            var manager = AppNotificationManager.Default;
            if (!_initialized)
            {
                // Without a handler before Register, Windows starts a second process for every click.
                manager.NotificationInvoked += (_, args) => Notifier.OnToastInvoked(args.Argument);
                _initialized = true;
            }

            manager.Register();
            _registered = true;
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(nameof(NotificationHelper), $"Notification init/register failed: {ex}");
            return false;
        }
    }

    private static bool ShowToast(LowBatteryToast toast)
    {
        lock (Gate)
        {
            if (!EnsureRegistered())
            {
                return false;
            }

            try
            {
                var builder = new AppNotificationBuilder()
                    .AddText(toast.Title)
                    .AddText(toast.Message)
                    .AddText(toast.Detail)
                    .SetGroup(ToastGroup)
                    .SetTag(toast.IsTest ? "test" : "warning");
                if (toast.HasStopButton)
                {
                    builder.AddButton(new AppNotificationButton(Loc.T("Stop alarm")).AddArgument("action", "stop"));
                }

                if (toast.IsMuted)
                {
                    builder.MuteAudio();
                }

                var notification = builder.BuildNotification();
                notification.ExpiresOnReboot = true;

                // A withdrawal that is still on its way would take the new toast with it.
                _withdrawal.Wait(WithdrawalTimeout);
                AppNotificationManager.Default.Show(notification);
                var isBlocked = AreNotificationsBlocked;
                Log.Info(nameof(NotificationHelper), $"Low-battery toast submitted; muted={toast.IsMuted}, blocked={isBlocked}.");
                return !isBlocked;
            }
            catch (Exception ex)
            {
                Log.Error(nameof(NotificationHelper), $"Low-battery notification failed: {ex}");
                return false;
            }
        }
    }

    private static void WithdrawToasts()
    {
        lock (Gate)
        {
            if (_registered)
            {
                _withdrawal = WithdrawToastsAsync();
            }
        }
    }

    private static async Task WithdrawToastsAsync()
    {
        try
        {
            await AppNotificationManager.Default.RemoveByGroupAsync(ToastGroup).AsTask().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn(nameof(NotificationHelper), $"Withdrawing low-battery toasts failed: {ex.Message}");
        }
    }
}
