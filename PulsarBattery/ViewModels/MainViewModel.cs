using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Win32;
using PulsarBattery.Controls;
using PulsarBattery.Device;
using PulsarBattery.Insights;
using PulsarBattery.Models;
using PulsarBattery.Services;
using PulsarBattery.Tools;
using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace PulsarBattery.ViewModels;

public sealed partial class MainViewModel : INotifyPropertyChanged
{
    // Windows waits about five seconds for an app before it ends the session anyway.
    private static readonly TimeSpan HistoryFlushTimeout = TimeSpan.FromSeconds(3);
    private const string DefaultModelName = "-";
    private static readonly TimeSpan FirstRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaximumRetryDelay = TimeSpan.FromMinutes(1);

    private readonly PulsarBatteryReader _batteryReader;
    private readonly HistoryStore _historyStore;
    private readonly DispatcherTimer _pollTimer;
    private readonly DispatcherTimer _historySaveTimer;
    private readonly SemaphoreSlim _historySaveLock;
    private readonly SemaphoreSlim _batteryUpdateLock;

    private DateTimeOffset _lastLoggedTime;
    private bool _isHistoryLoaded;
    private Task? _historyLoadTask;
    // A snapshot, because the last save before Windows shuts down cannot wait for the UI thread.
    private BatteryReading[]? _unsavedHistory;
    private bool _isRunning;
    private int _lifecycleVersion;
    private bool _isLoading;
    private bool _hasInitialData;
    private bool _noDeviceFound;
    private bool _hasCompletedRead;
    private int _missedReads;
    private bool _isWindowActive;
    private TaskbarStripPlace _taskbarStripPlace;
    private int _batteryPercentage;
    private bool _isCharging;
    private string _modelName;

    // Null until the first reading of a run, because the history stores no protocol model id.
    private BatteryMonitor.Mouse? _shownMouse;
    private DateTimeOffset? _lastUpdated;
    private TimeSpan? _timeRemaining;
    private ConnectionKind _connection;
    private string? _connectionName;
    private string? _firmwareVersion;
    private int? _linkRateHz;
    private int? _voltageMv;
    private int? _signalStrength;
    private string? _dongleFirmwareVersion;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised on the UI thread for a reading somebody asked for or that brings news; routine polls stay silent.</summary>
    public event EventHandler? ReadingReceived;

    public ObservableCollection<BatteryReading> History { get; }

    public bool IsLoading
    {
        get => _isLoading;
        private set => SetProperty(ref _isLoading, value);
    }

    public bool HasInitialData
    {
        get => _hasInitialData;
        private set => SetProperty(ref _hasInitialData, value);
    }

    public bool NoDeviceFound
    {
        get => _noDeviceFound;
        private set => SetProperty(ref _noDeviceFound, value);
    }

    public Visibility LoadingVisibility => !HasInitialData && !NoDeviceFound ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ContentVisibility => HasInitialData ? Visibility.Visible : Visibility.Collapsed;

    public Visibility NoDeviceVisibility => NoDeviceFound && !HasInitialData ? Visibility.Visible : Visibility.Collapsed;

    public bool IsDeviceConnected => HasInitialData && !NoDeviceFound;

    /// <summary>Looking for a mouse the app has never seen, as opposed to refreshing a known one.</summary>
    public bool IsSearching => IsLoading && !HasInitialData;

    public bool CanRefresh => _isRunning && _isHistoryLoaded && !IsLoading && !IsReadingDeviceSettings && !IsApplyingDeviceSetting;

    public bool HasStaleData => HasInitialData && NoDeviceFound;

    private bool HasCompletedRead
    {
        get => _hasCompletedRead;
        set => SetProperty(ref _hasCompletedRead, value);
    }

    public Visibility StaleDataVisibility => HasStaleData && _hasCompletedRead ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>One calm line under the device name; it does not flicker while a routine reading is in progress.</summary>
    public string ConnectionStatusText =>
        !_hasCompletedRead ? Loc.T("Connecting...")
        : !IsDeviceConnected ? Loc.T("Asleep or out of range")
        : _connection == ConnectionKind.Wired ? Loc.T("Connected by cable")
        : _connection == ConnectionKind.Dongle ? Loc.T("Connected wirelessly")
        : Loc.T("Connected");

    public int BatteryPercentage
    {
        get => _batteryPercentage;
        private set => SetProperty(ref _batteryPercentage, value);
    }

    public string PercentageText => DurationText.Percent(BatteryPercentage);

    /// <summary>What a screen reader says for the bare number.</summary>
    public string LevelDescription => $"{Loc.T(RingState switch
    {
        BatteryRingState.Stale => "Last known battery level",
        BatteryRingState.Low => "Low battery",
        BatteryRingState.Charging => BatteryPercentage >= 100 ? "Fully charged" : "Charging",
        _ => "Battery level",
    })}: {PercentageText}";

    public bool IsCharging
    {
        get => _isCharging;
        private set => SetProperty(ref _isCharging, value);
    }

    public string ModelName
    {
        get => _modelName;
        private set => SetProperty(ref _modelName, value);
    }

    /// <summary>The answer to "do I need to charge": time left, time to full, or when the mouse was last seen.</summary>
    public string EstimateText
    {
        get
        {
            if (!IsDeviceConnected)
            {
                return HasInitialData
                    ? DurationText.LastSeen(_lastUpdated, DateTimeOffset.Now)
                    : string.Empty;
            }

            if (IsCharging)
            {
                return BatteryPercentage >= 100 ? Loc.T("Fully charged")
                    : _timeRemaining is { } toFull ? Sentence(Loc.T("{0} until full"), toFull)
                    : Loc.T("Charging");
            }

            return _timeRemaining is { } left ? Sentence(Loc.T("{0} left"), left) : Loc.T("On battery");
        }
    }

    /// <summary>State and pack voltage below the estimate, without repeating it, or when a first estimate can be expected.</summary>
    public string BatteryDetailText
    {
        get
        {
            var isLow = RingState == BatteryRingState.Low;
            if (IsDeviceConnected && !IsCharging && !isLow && _timeRemaining is null)
            {
                return Loc.T("The time left appears after about a day.");
            }

            var state = isLow ? Loc.T("Low battery")
                : _timeRemaining is null ? string.Empty
                : IsCharging ? Loc.T("Charging") : Loc.T("On battery");
            var voltage = _voltageMv is int mv ? $"{(mv / 1000.0).ToString("0.00", LocalizationService.TextCulture)} V" : string.Empty;
            return string.Join(", ", new[] { state, voltage }.Where(part => part.Length > 0));
        }
    }

    /// <summary>"Updated 3 min ago". Relative, so pages refresh it through <see cref="RefreshRelativeTimes"/>.</summary>
    public string UpdatedText => _lastUpdated is { } updated && IsDeviceConnected
        ? string.Format(CultureInfo.CurrentCulture, Loc.T("Updated {0}"), DurationText.Ago(updated, DateTimeOffset.Now))
        : string.Empty;

    public void RefreshRelativeTimes()
    {
        // The next poll, which does the same, can be hours away.
        TimeZoneInfo.ClearCachedData();
        OnPropertyChanged(nameof(EstimateText));
        OnPropertyChanged(nameof(UpdatedText));
    }

    private static string Sentence(string format, TimeSpan duration)
    {
        var text = string.Format(CultureInfo.CurrentCulture, format, DurationText.About(duration));
        return char.ToUpper(text[0], CultureInfo.CurrentCulture) + text[1..];
    }

    /// <summary>Drives every state color, in the window as in the taskbar.</summary>
    public BatteryRingState RingState =>
        !IsDeviceConnected && (_hasCompletedRead || !HasInitialData) ? BatteryRingState.Stale
        : IsCharging ? BatteryRingState.Charging
        : BatteryPercentage < AlertThresholdUnlockedPercent ? BatteryRingState.Low
        : BatteryRingState.Normal;

    /// <summary>Snapshot for <see cref="Services.TrayIconRenderer"/>, which draws the icon in code.</summary>
    public TrayIconState TrayIconState => new(
        ShowBattery: _showBatteryInTray || _useTaskbarStrip,
        HasData: HasInitialData,
        IsStale: RingState == BatteryRingState.Stale,
        Percentage: BatteryPercentage,
        IsCharging: IsCharging,
        IsLow: RingState == BatteryRingState.Low);

    /// <summary>One fact per line; also the name of the icon for screen readers.</summary>
    public string TrayTooltipText
    {
        get
        {
            if (!HasInitialData)
            {
                return "Pulsar Battery\n" + Loc.T(NoDeviceFound ? "No Pulsar mouse found" : "Looking for your mouse");
            }

            var low = RingState == BatteryRingState.Low ? Loc.T("Low battery") + "\n" : string.Empty;
            // Without an estimate the other text is only "On battery", which says nothing about a mouse.
            var state = IsDeviceConnected && !IsCharging && !HasEstimate ? ConnectionStatusText : EstimateText;
            return $"{ModelName}: {PercentageText}\n{low}{state}";
        }
    }

    internal DateTimeOffset? LastUpdated => _lastUpdated;

    internal bool HasEstimate => _timeRemaining is not null;

    /// <summary>Until the first answer of a run, only the stored level is known.</summary>
    internal bool IsConnecting => !_hasCompletedRead;

    /// <summary>The strip shows the same facts as the tray icon.</summary>
    internal TaskbarStripState TaskbarStripState
    {
        get
        {
            var icon = TrayIconState;
            return new(
                Percentage: icon.HasData ? icon.Percentage : null,
                IsCharging: icon.IsCharging,
                IsLow: icon.IsLow,
                IsStale: icon.IsStale,
                Title: TrayTooltipText);
        }
    }

    /// <summary>Told by the tray icon, for the settings page.</summary>
    internal TaskbarStripPlace TaskbarStripPlace
    {
        get => _taskbarStripPlace;
        set => SetProperty(ref _taskbarStripPlace, value);
    }

    private void NotifyTrayProperties()
    {
        OnPropertyChanged(nameof(TrayIconState));
        OnPropertyChanged(nameof(TrayTooltipText));
    }

    public bool IsWired => _connection == ConnectionKind.Wired;

    /// <summary>The transport itself: the receiver's name, or the cable.</summary>
    public string ConnectionText => _connection switch
    {
        ConnectionKind.Wired => Loc.T("Wired"),
        ConnectionKind.Dongle => _connectionName ?? Loc.T("Wireless"),
        _ => "–",
    };

    /// <summary>What the transport and the polling rate do not already say: signal quality, or the radio band.</summary>
    public string ConnectionDetailText =>
        SignalText.Length > 0 ? SignalText
        : _connection == ConnectionKind.Dongle ? 2.4.ToString("0.0", LocalizationService.TextCulture) + " GHz"
        : string.Empty;

    public Visibility ConnectionDetailVisibility =>
        ConnectionDetailText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>A bar count, not a percentage, so it shows as a word; an unreachable mouse has no signal.</summary>
    public string SignalText => (IsDeviceConnected ? _signalStrength : null) switch
    {
        null => string.Empty,
        >= 4 => Loc.T("Excellent signal"),
        3 => Loc.T("Good signal"),
        2 => Loc.T("Fair signal"),
        _ => Loc.T("Weak signal"),
    };

    public string ConnectionToolTip => _dongleFirmwareVersion is { Length: > 0 } version
        ? string.Format(CultureInfo.CurrentCulture, Loc.T("Receiver firmware {0}"), version)
        : ConnectionText;

    public string FirmwareText => _firmwareVersion ?? "–";

    /// <summary>Holds its place with dashes until the mouse answers; only a mouse that reports no details has none.</summary>
    public Visibility DeviceFactsVisibility =>
        HasInitialData && (_connection != ConnectionKind.Unknown || !IsDeviceConnected) ? Visibility.Visible : Visibility.Collapsed;

    public MainViewModel()
    {
        _batteryReader = new PulsarBatteryReader();
        _historyStore = new HistoryStore();
        _ = DispatcherQueue.GetForCurrentThread()
            ?? throw new InvalidOperationException($"{nameof(MainViewModel)} must be constructed on the UI thread.");
        _historySaveLock = new SemaphoreSlim(1, 1);
        _batteryUpdateLock = new SemaphoreSlim(1, 1);
        _lastLoggedTime = DateTimeOffset.MinValue;
        _modelName = DefaultModelName;

        LoadPreferences(AppSettingsService.Current);
        History = new ObservableCollection<BatteryReading>();

        _pollTimer = CreatePollTimer();
        _historySaveTimer = CreateHistorySaveTimer();

        ObserveProcessEnd();
    }

    /// <summary>A shutdown, sign-out or sleep does not wait for the save timer or an orderly exit.</summary>
    private void ObserveProcessEnd()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => FlushHistory();

        // Subscribe on a worker, so these events do not need the UI thread to answer in time.
        _ = Task.Run(() =>
        {
            try
            {
                SystemEvents.SessionEnding += (_, _) => FlushHistory();
                SystemEvents.PowerModeChanged += (_, args) =>
                {
                    if (args.Mode == PowerModes.Suspend)
                    {
                        FlushHistory();
                    }
                };
            }
            catch (Exception ex)
            {
                Log.Error(nameof(MainViewModel), ex);
            }
        });
    }

    public void Start()
    {
        if (_isRunning)
        {
            return;
        }

        _isRunning = true;
        var lifecycleVersion = ++_lifecycleVersion;
        IsLoading = true;
        _ = InitializeAsync(lifecycleVersion);
    }

    public void Stop() => _ = StopAsync();

    public async Task StopAsync()
    {
        // The page already shows waiting edits as set. The history goes first, because the mouse may never answer.
        await SaveHistoryAsync();
        await WriteWaitingEditsAsync();
        if (_isRunning)
        {
            _isRunning = false;
            _lifecycleVersion++;
        }

        _pollTimer.Stop();
        _historySaveTimer.Stop();
        _deviceImageLoadCancellation?.Cancel();
        IsLoading = false;
        NotifyMouseSettingsAvailability();
        // Nothing adds readings any more, and a mouse that never answers must not cost the last ones.
        await SaveHistoryAsync();
        await _batteryUpdateLock.WaitAsync();
        _batteryUpdateLock.Release();
    }

    private async Task InitializeAsync(int lifecycleVersion)
    {
        await EnsureHistoryLoadedAsync();
        if (!IsCurrentLifecycle(lifecycleVersion))
        {
            return;
        }

        _pollTimer.Start();
        _historySaveTimer.Start();
        await _batteryUpdateLock.WaitAsync();
        _batteryUpdateLock.Release();
        if (!IsCurrentLifecycle(lifecycleVersion))
        {
            return;
        }

        await UpdateBatteryStatusAsync();
    }

    private bool IsCurrentLifecycle(int lifecycleVersion) => _isRunning && _lifecycleVersion == lifecycleVersion;

    public void SetWindowActive(bool active) => _isWindowActive = active;

    internal bool IsWindowActive => _isWindowActive;

    /// <summary>A refresh outside the routine; includes the mouse settings while someone can see them.</summary>
    /// <param name="isRequested">False when nobody asked for it, so the ring does not answer.</param>
    public Task RefreshAsync(bool isRequested = true) => UpdateBatteryStatusAsync(refreshSettings: _isWindowActive, isRequested);

    public void RefreshNow(bool isRequested = true) => _ = RefreshAsync(isRequested);

    public async Task ClearHistoryAsync()
    {
        await EnsureHistoryLoadedAsync();
        await _historySaveLock.WaitAsync();
        try
        {
            // Keep the visible history intact until the durable clear succeeds.
            await _historyStore.SaveAsync(Array.Empty<BatteryReading>());
            History.Clear();
            _lastLoggedTime = DateTimeOffset.MinValue;
            _unsavedHistory = null;
            UpdateTimeRemaining();
        }
        catch
        {
            // The store undoes a failed clear, but not the deletion of a file. What stays visible is saved again.
            _unsavedHistory = [.. History];
            _ = SaveHistoryAsync();
            throw;
        }
        finally
        {
            _historySaveLock.Release();
        }
    }

    private DispatcherTimer CreatePollTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(PollIntervalMinutes) };
        timer.Tick += async (_, _) => await UpdateBatteryStatusAsync();
        return timer;
    }

    private DispatcherTimer CreateHistorySaveTimer()
    {
        var timer = new DispatcherTimer { Interval = HistoryStore.SaveInterval(0) };
        timer.Tick += async (_, _) =>
        {
            timer.Interval = HistoryStore.SaveInterval(History.Count);
            await SaveHistoryAsync();
        };
        return timer;
    }

    private Task EnsureHistoryLoadedAsync() => _historyLoadTask ??= LoadHistoryAsync();

    private async Task LoadHistoryAsync()
    {
        try
        {
            foreach (var reading in await _historyStore.LoadAsync())
            {
                History.Add(reading);
            }
        }
        catch (Exception ex)
        {
            Log.Error(nameof(MainViewModel), ex);
        }
        finally
        {
            _isHistoryLoaded = true;
            SeedFromHistory();
            OnPropertyChanged(nameof(CanRefresh));
        }
    }

    /// <summary>
    /// Starts from the last recorded level, so a sleeping mouse shows its last state instead of "nothing found".
    /// </summary>
    private void SeedFromHistory()
    {
        if (HasInitialData || History.Count == 0)
        {
            return;
        }

        var latest = History[0];
        _batteryPercentage = latest.Percentage;
        _isCharging = latest.IsCharging;
        _modelName = latest.Model;
        _lastUpdated = latest.Timestamp;
        BeginDeviceImageUpdate(latest.Model);
        OnPropertyChanged(nameof(BatteryPercentage));
        OnPropertyChanged(nameof(ModelName));
        NoDeviceFound = true;
        HasInitialData = true;
    }

    private void UpdateTimeRemaining()
    {
        var now = DateTimeOffset.Now;
        var readings = BatteryInsights.Chronological(History, ModelName, now);
        _timeRemaining = IsCharging
            ? BatteryInsights.TimeToFull(readings, BatteryPercentage)
            : BatteryInsights.TimeToEmpty(readings, BatteryPercentage, now);
        OnPropertyChanged(nameof(EstimateText));
        OnPropertyChanged(nameof(BatteryDetailText));
        OnPropertyChanged(nameof(TrayTooltipText));
    }

    /// <summary>Works from any thread; the readings stay queued if the save fails.</summary>
    private async Task SaveHistoryAsync()
    {
        await _historySaveLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Interlocked.Exchange(ref _unsavedHistory, null) is not { } readings)
            {
                return;
            }

            try
            {
                await _historyStore.SaveAsync(readings).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Error(nameof(MainViewModel), ex);
                Interlocked.CompareExchange(ref _unsavedHistory, readings, null);
            }
        }
        finally
        {
            _historySaveLock.Release();
        }
    }

    private void FlushHistory() => SaveHistoryAsync().Wait(HistoryFlushTimeout);

    private async Task UpdateBatteryStatusAsync(bool refreshSettings = false, bool isRequested = false)
    {
        if (!_isRunning || !_isHistoryLoaded || !await _batteryUpdateLock.WaitAsync(0))
        {
            return;
        }

        var lifecycleVersion = _lifecycleVersion;
        var wasWindowActive = _isWindowActive;
        try
        {
            // .NET caches the zone for the life of the process; a laptop that travels would keep the old offset.
            TimeZoneInfo.ClearCachedData();
            IsLoading = true;
            var status = await ReadBatteryStatusAsync();
            if (!IsCurrentLifecycle(lifecycleVersion))
            {
                return;
            }

            if (status is not { IsMouseOnline: true })
            {
                HandleMissedRead(status);
                return;
            }

            HandleReading(status, isRequested);
            // A window that opened meanwhile asked for them too, but found this read running.
            await ReadSettingsWithStatusAsync(refreshSettings || (_isWindowActive && !wasWindowActive), lifecycleVersion);
        }
        catch (Exception ex)
        {
            Log.Error(nameof(MainViewModel), ex);
            if (IsCurrentLifecycle(lifecycleVersion))
            {
                HandleMissedRead();
            }
        }
        finally
        {
            if (IsCurrentLifecycle(lifecycleVersion))
            {
                IsLoading = false;
            }

            _batteryUpdateLock.Release();
        }
    }

    private void HandleReading(PulsarBatteryReader.BatteryStatus status, bool isRequested)
    {
        var isReconnect = !IsDeviceConnected;
        TrackSettingsIdentity(status, isReconnect);
        _missedReads = 0;
        SchedulePoll();
        _lastUpdated = DateTimeOffset.Now;
        UpdateBatteryProperties(status);
        NoDeviceFound = false;
        HasInitialData = true;
        HasCompletedRead = true;

        var isNewState = IsNewState(status);
        if (isNewState || LogSchedule.IsDue(DateTimeOffset.Now - _lastLoggedTime, LogIntervalMinutes, PollIntervalMinutes))
        {
            LogBatteryReading(status);
        }

        if (isNewState)
        {
            _ = SaveHistoryAsync();
        }

        UpdateTimeRemaining();
        if (isRequested || isReconnect || isNewState)
        {
            ReadingReceived?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>One dropped exchange is common, so a connected mouse only counts as gone after a second miss.</summary>
    /// <param name="repeated">What a receiver last heard of a mouse out of reach: no reading, but better than showing nothing.</param>
    private void HandleMissedRead(PulsarBatteryReader.BatteryStatus? repeated = null)
    {
        _missedReads++;
        SchedulePoll(isReceiverAnswering: repeated is not null);
        if (_missedReads > 1 || !IsDeviceConnected)
        {
            NoDeviceFound = true;
        }

        if (repeated is not null && _lastUpdated is null)
        {
            UpdateBatteryProperties(repeated);
            HasInitialData = true;
        }

        HasCompletedRead = true;
    }

    /// <summary>After a miss the next try comes soon, so a mouse that wakes up is not missing for a whole interval.</summary>
    /// <param name="isReceiverAnswering">Then asking costs no timeouts, so an open window notices the mouse at once.</param>
    private void SchedulePoll(bool isReceiverAnswering = false)
    {
        var configured = TimeSpan.FromMinutes(PollIntervalMinutes);
        var interval = _missedReads switch
        {
            0 => configured,
            _ when _missedReads == 1 || (isReceiverAnswering && _isWindowActive) => FirstRetryDelay,
            _ => configured < MaximumRetryDelay ? configured : MaximumRetryDelay,
        };
        if (_pollTimer.Interval == interval)
        {
            return;
        }

        _pollTimer.Interval = interval;
        if (_pollTimer.IsEnabled)
        {
            _pollTimer.Stop();
            _pollTimer.Start();
        }
    }

    private Task<PulsarBatteryReader.BatteryStatus?> ReadBatteryStatusAsync() =>
        Task.Run(() => _batteryReader.ReadBatteryStatus());

    private void UpdateBatteryProperties(PulsarBatteryReader.BatteryStatus status)
    {
        var mouse = new BatteryMonitor.Mouse(status.Model, status.ProtocolModelId);
        if (status.IsCharging && !IsCharging && mouse == (_shownMouse ?? mouse))
        {
            NotificationHelper.ClearLowBattery(mouse);
        }

        _shownMouse = mouse;
        BatteryPercentage = status.Percentage;
        IsCharging = status.IsCharging;
        ModelName = status.Model;
        BeginDeviceImageUpdate(status.Model, status.ProtocolModelId);
        _connection = status.Connection;
        _connectionName = status.ConnectionName;
        _firmwareVersion = status.FirmwareVersion;
        _linkRateHz = status.LinkRateHz;
        _voltageMv = status.VoltageMv;
        _signalStrength = status.SignalStrength;
        _dongleFirmwareVersion = status.DongleFirmwareVersion;

        OnPropertyChanged(nameof(BatteryDetailText));
        OnPropertyChanged(nameof(SignalText));
        OnPropertyChanged(nameof(ConnectionDetailText));
        OnPropertyChanged(nameof(ConnectionDetailVisibility));
        OnPropertyChanged(nameof(ConnectionToolTip));
        OnPropertyChanged(nameof(RingState));
        OnPropertyChanged(nameof(ConnectionText));
        OnPropertyChanged(nameof(DeviceFactsVisibility));
        OnPropertyChanged(nameof(ConnectionStatusText));
        OnPropertyChanged(nameof(FirmwareText));
        OnPropertyChanged(nameof(PollingRateText));
        OnPropertyChanged(nameof(DpiText));
        OnPropertyChanged(nameof(UpdatedText));
        NotifyTrayProperties();
    }

    /// <summary>The first reading of a run, a plugged or unplugged cable or another mouse; none of these waits for the interval.</summary>
    private bool IsNewState(PulsarBatteryReader.BatteryStatus status) =>
        _lastLoggedTime == DateTimeOffset.MinValue
        || History.Count == 0
        || History[0].IsCharging != status.IsCharging
        || !string.Equals(History[0].Model, status.Model, StringComparison.Ordinal);

    private void LogBatteryReading(PulsarBatteryReader.BatteryStatus status)
    {
        _lastLoggedTime = DateTimeOffset.Now;
        var reading = new BatteryReading(_lastLoggedTime, status.Percentage, status.IsCharging, status.Model);
        History.Insert(0, reading);
        TrimHistoryToMaxEntries();
        _unsavedHistory = [.. History];
    }

    private void TrimHistoryToMaxEntries()
    {
        while (History.Count > HistoryStore.MaxEntries)
        {
            History.RemoveAt(History.Count - 1);
        }
    }

    private bool SetProperty<T>(ref T storage, T value, [CallerMemberName] string? propertyName = null)
    {
        if (Equals(storage, value))
        {
            return false;
        }

        storage = value;
        OnPropertyChanged(propertyName);
        switch (propertyName)
        {
            case nameof(IsLoading):
                OnPropertyChanged(nameof(CanRefresh));
                OnPropertyChanged(nameof(IsSearching));
                break;
            case nameof(HasInitialData):
            case nameof(NoDeviceFound):
            case nameof(HasCompletedRead):
                NotifyConnectionState();
                break;
        }

        return true;
    }

    private void NotifyConnectionState()
    {
        OnPropertyChanged(nameof(LoadingVisibility));
        OnPropertyChanged(nameof(ContentVisibility));
        OnPropertyChanged(nameof(NoDeviceVisibility));
        OnPropertyChanged(nameof(DeviceFactsVisibility));
        OnPropertyChanged(nameof(IsDeviceConnected));
        OnPropertyChanged(nameof(HasStaleData));
        OnPropertyChanged(nameof(StaleDataVisibility));
        OnPropertyChanged(nameof(ConnectionStatusText));
        OnPropertyChanged(nameof(SignalText));
        OnPropertyChanged(nameof(ConnectionDetailText));
        OnPropertyChanged(nameof(ConnectionDetailVisibility));
        OnPropertyChanged(nameof(IsSearching));
        OnPropertyChanged(nameof(RingState));
        OnPropertyChanged(nameof(EstimateText));
        OnPropertyChanged(nameof(BatteryDetailText));
        OnPropertyChanged(nameof(UpdatedText));
        NotifyMouseSettingsAvailability();
        NotifyTrayProperties();
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
