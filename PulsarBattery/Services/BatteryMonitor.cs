using Microsoft.Win32;
using PulsarBattery.Device;
using PulsarBattery.Tools;
using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace PulsarBattery.Services;

public sealed class BatteryMonitor : IDisposable
{
    private const int PostLockMonitoringWindowSeconds = 10;
    private const int MonitoringLoopDelaySeconds = 5;
    private const double MinimumPollIntervalMinutes = 0.1;
    private const int RecoveryMarginPercent = 3;

    // The window tries again this often too, so the warning comes when the dashboard turns red.
    private static readonly TimeSpan MaximumRetryDelay = TimeSpan.FromMinutes(1);

    private readonly Func<PulsarBatteryReader.BatteryStatus?> _readBatteryStatus;
    private readonly Func<AppSettings> _getSettings;
    private readonly Func<PulsarBatteryReader.BatteryStatus, int, bool> _notifyLowBattery;
    private readonly Action _stopLowBatterySound;
    private readonly Action _clearLowBattery;
    private readonly Func<bool> _isWarningSounding;
    private readonly Func<bool> _wasWarningLost;
    private readonly Func<bool?>? _readSessionLockState;
    private readonly bool _observeSessionEvents;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _loopDelay;
    private readonly CancellationTokenSource _cancellationTokenSource = new();
    private readonly SemaphoreSlim _sessionChanged = new(0, 1);
    private readonly object _lifecycleGate = new();
    private Task? _monitorTask;
    private bool _disposed;
    private bool _sessionEventsRegistered;
    private bool? _isWorkstationLocked;
    private bool _lockCheckPending;
    private long _sessionVersion;
    private long? _lockedTimestamp;
    private Warning? _lastWarning;
    private bool _lastCheckMissed;

    private readonly record struct Warning(long Timestamp, string Model, int Percentage, int Threshold, bool IsWithdrawn = false);

    public BatteryMonitor()
        : this(CreateBatteryReader(), () => AppSettingsService.Current,
            (status, threshold) => NotificationHelper.NotifyLowBattery(status.Percentage, threshold, status.Model),
            NotificationHelper.StopLowBatterySound, NotificationHelper.ClearLowBattery,
            () => NotificationHelper.IsWarningSounding, () => NotificationHelper.WasWarningLost,
            ReadSessionLockState, observeSessionEvents: true)
    {
    }

    /// <param name="notifyLowBattery">Returns false when nothing reached the user, so the next check tries again.</param>
    /// <param name="isWarningSounding">True only for a real warning, never for the test from the settings page.</param>
    /// <param name="wasWarningLost">An accepted warning failed later and reached nobody, so the next check tries again.</param>
    /// <param name="readSessionLockState">Null means unknown; without a reader only lock events count.</param>
    internal BatteryMonitor(
        Func<PulsarBatteryReader.BatteryStatus?> readBatteryStatus,
        Func<AppSettings> getSettings,
        Func<PulsarBatteryReader.BatteryStatus, int, bool> notifyLowBattery,
        Action stopLowBatterySound,
        Action clearLowBattery,
        Func<bool> isWarningSounding,
        Func<bool> wasWarningLost,
        Func<bool?>? readSessionLockState = null,
        bool observeSessionEvents = false,
        TimeProvider? timeProvider = null,
        TimeSpan? loopDelay = null)
    {
        _readBatteryStatus = readBatteryStatus;
        _getSettings = getSettings;
        _notifyLowBattery = notifyLowBattery;
        _stopLowBatterySound = stopLowBatterySound;
        _clearLowBattery = clearLowBattery;
        _isWarningSounding = isWarningSounding;
        _wasWarningLost = wasWarningLost;
        _readSessionLockState = readSessionLockState;
        _observeSessionEvents = observeSessionEvents;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _loopDelay = loopDelay ?? TimeSpan.FromSeconds(MonitoringLoopDelaySeconds);
    }

    internal Task Completion => _monitorTask ?? Task.CompletedTask;

    public void Start()
    {
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_monitorTask is not null)
            {
                return;
            }

            var cancellationToken = _cancellationTokenSource.Token;
            _monitorTask = Task.Run(() => MonitorBatteryAsync(cancellationToken));
        }
    }

    public void Dispose()
    {
        lock (_lifecycleGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_sessionEventsRegistered)
            {
                SystemEvents.SessionSwitch -= OnSessionSwitch;
                _sessionEventsRegistered = false;
            }

            _cancellationTokenSource.Cancel();
            if (_monitorTask is null)
            {
                DisposeWaitResources();
            }
            else
            {
                // A synchronous HID read can outlive shutdown; release wait resources after the loop exits.
                _ = _monitorTask.ContinueWith(
                    _ => DisposeWaitResources(), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }

    private void DisposeWaitResources()
    {
        _sessionChanged.Dispose();
        _cancellationTokenSource.Dispose();
    }

    private async Task MonitorBatteryAsync(CancellationToken cancellationToken)
    {
        if (_observeSessionEvents)
        {
            SubscribeToSessionChanges();
        }

        long? lastCheckTimestamp = null;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                // SystemEvents can miss WTS registration during Windows startup; reconcile on the normal tick.
                ReconcileSessionState();

                var isDue = IsCheckDue(lastCheckTimestamp);
                if (isDue || _isWarningSounding())
                {
                    CheckBatteryStatus(isDue, cancellationToken);
                }

                if (isDue)
                {
                    lastCheckTimestamp = _timeProvider.GetTimestamp();
                }

                await _sessionChanged.WaitAsync(_loopDelay, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Error(nameof(BatteryMonitor), $"Battery monitor iteration failed: {ex}");
                try
                {
                    await _sessionChanged.WaitAsync(_loopDelay, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    private bool IsCheckDue(long? lastCheckTimestamp)
    {
        lock (_lifecycleGate)
        {
            if (_isWorkstationLocked == true)
            {
                return _lockCheckPending || (_lockedTimestamp is long lockedAt &&
                    _timeProvider.GetElapsedTime(lockedAt) < TimeSpan.FromSeconds(PostLockMonitoringWindowSeconds));
            }

            if (lastCheckTimestamp is not long lastCheck)
            {
                return true;
            }

            var elapsed = _timeProvider.GetElapsedTime(lastCheck);
            return elapsed >= GetCurrentPollInterval() || (_lastCheckMissed && elapsed >= MaximumRetryDelay);
        }
    }

    private void SubscribeToSessionChanges()
    {
        lock (_lifecycleGate)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                // Subscribe on the worker so session delivery does not wait for the UI dispatcher.
                SystemEvents.SessionSwitch += OnSessionSwitch;
                _sessionEventsRegistered = true;
            }
            catch (Exception ex)
            {
                Log.Error(nameof(BatteryMonitor), $"Session event registration failed: {ex}");
            }
        }
    }

    private void ReconcileSessionState()
    {
        if (_readSessionLockState is null)
        {
            return;
        }

        long version;
        lock (_lifecycleGate)
        {
            version = _sessionVersion;
        }

        if (_readSessionLockState() is not bool isLocked)
        {
            return;
        }

        lock (_lifecycleGate)
        {
            if (version != _sessionVersion)
            {
                return;
            }

            // Nobody just locked a session that was locked before the app started, so it gets no lock reminder.
            if (_isWorkstationLocked is null)
            {
                _isWorkstationLocked = isLocked;
                Log.Info(nameof(BatteryMonitor), $"Session was already {(isLocked ? "locked" : "unlocked")} at start.");
                return;
            }

            OnWorkstationLockChanged(isLocked);
        }
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs args)
    {
        if (args.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionUnlock)
        {
            OnWorkstationLockChanged(args.Reason == SessionSwitchReason.SessionLock);
        }
    }

    internal void OnWorkstationLockChanged(bool isLocked)
    {
        lock (_lifecycleGate)
        {
            if (_disposed)
            {
                return;
            }

            _sessionVersion++;
            if (_isWorkstationLocked == isLocked)
            {
                return;
            }

            _isWorkstationLocked = isLocked;
            _lockedTimestamp = isLocked ? _timeProvider.GetTimestamp() : null;
            _lockCheckPending = isLocked;
            if (!isLocked)
            {
                StopSoundingWarning();
            }

            if (_sessionChanged.CurrentCount == 0)
            {
                _sessionChanged.Release();
            }

            Log.Info(nameof(BatteryMonitor), isLocked ? "Session locked; battery check requested." : "Session unlocked.");
        }
    }

    private TimeSpan GetCurrentPollInterval()
    {
        var configuredMinutes = _getSettings().PollIntervalMinutes;
        var intervalMinutes = double.IsFinite(configuredMinutes)
            ? Math.Clamp(configuredMinutes, MinimumPollIntervalMinutes, 24 * 60)
            : MinimumPollIntervalMinutes;
        return TimeSpan.FromMinutes(intervalMinutes);
    }

    /// <param name="isDue">False for the extra checks while a warning sounds: they only silence it, never repeat it.</param>
    private void CheckBatteryStatus(bool isDue, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var started = _timeProvider.GetTimestamp();
        var status = _readBatteryStatus();
        cancellationToken.ThrowIfCancellationRequested();

        lock (_lifecycleGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var canWarn = isDue || _lockCheckPending;
            _lockCheckPending = false;
            _sessionChanged.Wait(0);
            var settings = _getSettings();
            // A lock/unlock may arrive during HID I/O; choose the threshold only after the fresh read.
            var threshold = _isWorkstationLocked == true
                ? settings.AlertThresholdLockedPercent
                : settings.AlertThresholdUnlockedPercent;
            Log.Info(nameof(BatteryMonitor), $"Battery check completed in {_timeProvider.GetElapsedTime(started).TotalMilliseconds:F0} ms; locked={_isWorkstationLocked == true}, threshold={threshold}, level={status?.Percentage.ToString() ?? "unavailable"}.");

            // Without an answer nothing warns, even if the window still shows a low level. A receiver that repeats
            // the level of a mouse it cannot reach counts as an answer.
            if (status is null || status.Percentage is < 0 or > 100)
            {
                _lastCheckMissed = true;

                // The mouse sleeps once its user has walked away, and that must not cut off the alarm calling them back.
                if (isDue && _isWorkstationLocked != true)
                {
                    StopSoundingWarning();
                }

                return;
            }

            _lastCheckMissed = false;
            HandleBatteryLevel(status, threshold, canWarn, settings);
        }
    }

    private void HandleBatteryLevel(PulsarBatteryReader.BatteryStatus status, int threshold, bool canWarn, AppSettings settings)
    {
        // Another mouse on the cable answers while the warned one sleeps, and says nothing about its battery.
        if (_lastWarning is { } warned && warned.Model != status.Model && status.Connection == ConnectionKind.Wired)
        {
            return;
        }

        if (_lastWarning is { } last)
        {
            // Leaving the lower threshold behind withdraws its toast, but must not bring a lock reminder early.
            var endsCooldown = HasRecovered(
                status, Math.Max(settings.AlertThresholdUnlockedPercent, settings.AlertThresholdLockedPercent));
            if (!last.IsWithdrawn && (endsCooldown || HasRecovered(status, last.Threshold)))
            {
                last = last with { IsWithdrawn = true };
                _clearLowBattery();
            }

            _lastWarning = endsCooldown ? null : last;
        }

        if (status.IsCharging || status.Percentage >= threshold)
        {
            StopSoundingWarning();
            return;
        }

        if (canWarn && !IsCoolingDown(status.Percentage, settings) && _notifyLowBattery(status, threshold))
        {
            _lastWarning = new Warning(_timeProvider.GetTimestamp(), status.Model, status.Percentage, threshold);
            Log.Info(nameof(BatteryMonitor), "Low-battery notification submitted.");
        }
    }

    // The margin keeps a level that wavers around the threshold from repeating the warning.
    private static bool HasRecovered(PulsarBatteryReader.BatteryStatus status, int threshold) =>
        status.IsCharging || status.Percentage >= Math.Min(100, threshold + RecoveryMarginPercent);

    private bool IsCoolingDown(int percentage, AppSettings settings)
    {
        if (_lastWarning is not { } last || _wasWarningLost())
        {
            return false;
        }

        // An early reminder at the higher threshold must not delay the first warning below the lower one.
        var criticalLevel = Math.Min(settings.AlertThresholdUnlockedPercent, settings.AlertThresholdLockedPercent);
        if (percentage < criticalLevel && (last.Percentage >= criticalLevel || last.IsWithdrawn))
        {
            return false;
        }

        var cooldown = TimeSpan.FromMinutes(double.IsFinite(settings.AlertCooldownMinutes)
            ? Math.Clamp(settings.AlertCooldownMinutes, 0, 24 * 60)
            : 20);
        return _timeProvider.GetElapsedTime(last.Timestamp) < cooldown;
    }

    private void StopSoundingWarning()
    {
        if (_isWarningSounding())
        {
            _stopLowBatterySound();
        }
    }

    private static Func<PulsarBatteryReader.BatteryStatus?> CreateBatteryReader()
    {
        var reader = new PulsarBatteryReader();
        return () => reader.ReadBatteryStatus();
    }

    private static bool? ReadSessionLockState()
    {
        const int WtsSessionInfoEx = 25;
        if (!WTSQuerySessionInformationW(IntPtr.Zero, -1, WtsSessionInfoEx, out var buffer, out var size))
        {
            return null;
        }

        try
        {
            // WTSINFOEXW: level at 0, eight-byte-aligned union at 8, SessionFlags at 16 (x64).
            if (size < 20 || Marshal.ReadInt32(buffer) != 1)
            {
                return null;
            }

            return Marshal.ReadInt32(buffer, 16) switch { 0 => true, 1 => false, _ => null };
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    [DllImport("wtsapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, int sessionId, int infoClass, out IntPtr buffer, out int bytesReturned);

    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    private static extern void WTSFreeMemory(IntPtr buffer);
}
