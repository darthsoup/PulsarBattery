using PulsarBattery.Device;
using PulsarBattery.Services;

namespace Microsoft.UI.Xaml
{
    // The WinUI timer needs a dispatcher. This one never ticks, so a test decides when the user has paused.
    internal sealed class DispatcherTimer
    {
        public event EventHandler<object> Tick { add { } remove { } }

        public TimeSpan Interval { get; set; }

        public bool IsEnabled { get; private set; }

        public void Start() => IsEnabled = true;

        public void Stop() => IsEnabled = false;
    }
}

namespace PulsarBattery.ViewModels
{
    // The source-linked mouse settings need these members of the other parts, which only run with WinUI.
    public sealed partial class MainViewModel
    {
        private readonly PulsarBatteryReader _batteryReader;
        private readonly SemaphoreSlim _batteryUpdateLock = new(1, 1);
        private readonly bool _isRunning = true;
        private readonly bool _isHistoryLoaded = true;
        private readonly bool _isWindowActive = true;
        private readonly bool _hasCompletedRead = true;
        private readonly int _lifecycleVersion = 1;
        private readonly int? _linkRateHz = null;

        internal MainViewModel(params IReadOnlyList<IHidBackend> backends) =>
            _batteryReader = new PulsarBatteryReader(backends, new PulsarBatteryReader.MouseChoice());

        public bool IsDeviceConnected { get; private set; }

        public bool CanRefresh => true;

        /// <summary>One missed read is enough here; the app forgives the first one.</summary>
        internal async Task UpdateBatteryStatusAsync(bool refreshSettings = false)
        {
            await _batteryUpdateLock.WaitAsync();
            try
            {
                if (_batteryReader.ReadBatteryStatus() is not { IsMouseOnline: true } status)
                {
                    IsDeviceConnected = false;
                    return;
                }

                TrackSettingsIdentity(status, isReconnect: !IsDeviceConnected);
                IsDeviceConnected = true;
                await ReadSettingsWithStatusAsync(refreshSettings, _lifecycleVersion);
            }
            finally
            {
                _batteryUpdateLock.Release();
            }
        }

        internal Task FinishEditsAsync() => WriteWaitingEditsAsync();

        private bool IsCurrentLifecycle(int lifecycleVersion) => _lifecycleVersion == lifecycleVersion;

        private static void SetProperty<T>(ref T storage, T value) => storage = value;

        private static void OnPropertyChanged(string propertyName)
        {
        }
    }
}
