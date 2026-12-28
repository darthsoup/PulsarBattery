using Microsoft.UI.Xaml;
using Microsoft.Windows.Globalization;
using PulsarBattery.Services;
using PulsarBattery.Tools;
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace PulsarBattery;

public partial class App : Application
{
    internal const string VerboseArgument = "--verbose";

    // An app that hides at once must not live on unseen because a mouse never answers.
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(15);

    // An old shortcut in the Startup folder can start its copy after this one.
    private static readonly TimeSpan LateStartupDelay = TimeSpan.FromMinutes(1);

    private static volatile bool _showRequested;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appID);

    internal static bool IsExitRequested { get; private set; }
    internal static bool IsShutdownComplete { get; private set; }
    internal static bool IsTrayAvailable => Current is App app && app._trayIcon?.IsAvailable == true;
    internal static Window? MainWindow { get; private set; }

    private Window? _window;
    private readonly BatteryMonitor _monitor = new();
    private TrayIcon? _trayIcon;
    private bool _shutdownStarted;
    private bool _resourcesDisposed;

    public App()
    {
        TrySetAppUserModelId();
        InitializeComponent();
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            NotificationHelper.Unregister();
            // Process termination can bypass the orderly window-close path.
            AppSettingsService.Flush();
        };
    }

    private static void TrySetAppUserModelId()
    {
        try
        {
            _ = SetCurrentProcessExplicitAppUserModelID(SelfInstallService.AppUserModelId);
        }
        catch
        {
        }
    }

    internal static void RequestExit()
    {
        IsExitRequested = true;
    }

    internal static async void ExitApplication()
    {
        if (MainWindow?.DispatcherQueue is { HasThreadAccess: false } dispatcher)
        {
            dispatcher.TryEnqueue(ExitApplication);
            return;
        }

        if (Current is not App app || app._shutdownStarted)
        {
            return;
        }

        app._shutdownStarted = true;
        RequestExit();
        app.HideFromUser();

        try
        {
            // In this order, because the monitor could otherwise start the next alarm.
            app._monitor.Dispose();
            NotificationHelper.StopLowBatterySound();
        }
        catch (Exception ex)
        {
            Log.Error(nameof(App), ex);
        }

        try
        {
            if (MainWindow is global::PulsarBattery.MainWindow mainWindow)
            {
                await mainWindow.StopAsync().WaitAsync(ShutdownTimeout);
            }
        }
        catch (Exception ex)
        {
            Log.Error(nameof(App), ex);
        }

        AppSettingsService.Flush();
        app.DisposeResources();
        IsShutdownComplete = true;

        try
        {
            MainWindow?.Close();
        }
        catch (Exception ex)
        {
            Log.Error(nameof(App), ex);
        }

        app.Exit();
    }

    /// <summary>The last battery read can take seconds; the user already sees the app gone.</summary>
    private void HideFromUser()
    {
        try
        {
            MainWindow?.AppWindow.Hide();
            _trayIcon?.Hide();
        }
        catch (Exception ex)
        {
            Log.Error(nameof(App), ex);
        }
    }

    /// <summary>Brings the window to the front from any thread, for example after a toast click.</summary>
    internal static void ShowMainWindow() => ShowMainWindow(openSettings: false);

    internal static void ShowMainWindow(bool openSettings)
    {
        // Kept for OnLaunched, because a toast click can arrive before the window exists.
        _showRequested = true;
        if (MainWindow is not MainWindow window)
        {
            return;
        }

        window.DispatcherQueue.TryEnqueue(() =>
        {
            if (IsExitRequested)
            {
                return;
            }

            NotificationHelper.StopLowBatterySound();
            window.ShowAndActivate();
            if (openSettings)
            {
                window.SelectSettingsTab();
            }

            Program.Instance?.ConfirmShown();
        });
    }

    /// <summary>
    /// Starts the same executable again and exits in the usual order. The successor waits for this process
    /// to end; starting it first keeps the app running if that fails.
    /// </summary>
    internal static void RestartApplication()
    {
        if (MainWindow?.DispatcherQueue is { HasThreadAccess: false } dispatcher)
        {
            dispatcher.TryEnqueue(RestartApplication);
            return;
        }

        if (IsExitRequested)
        {
            return;
        }

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = SelfInstallService.GetCurrentExecutablePath()
                    ?? throw new InvalidOperationException("The executable path is unknown."),
                UseShellExecute = false,
            };
            startInfo.ArgumentList.Add(SingleInstance.RestartArgument);
            if (Log.IsVerbose)
            {
                startInfo.ArgumentList.Add(VerboseArgument);
            }

            using var successor = Process.Start(startInfo);
        }
        catch (Exception ex)
        {
            Log.Error(nameof(App), ex);
            return;
        }

        ExitApplication();
    }

    private void DisposeResources()
    {
        if (_resourcesDisposed)
        {
            return;
        }

        _resourcesDisposed = true;
        try
        {
            _monitor.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error(nameof(App), ex);
        }

        try
        {
            _trayIcon?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error(nameof(App), ex);
        }

        NotificationHelper.Unregister();
    }

    protected override async void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        try
        {
            await AppSettingsService.InitializeAsync();
        }
        catch (Exception ex)
        {
            // The app still starts with default settings, but leave a trace.
            Log.Error(nameof(App), ex);
        }

        // Initialize after settings are loaded so a saved language override applies.
        LocalizationService.Initialize(AppSettingsService.Current.Language);
        ApplyLanguageToFramework();

        NotificationHelper.Init();

        _window = new MainWindow();
        MainWindow = _window;
        _window.Closed += (_, _) =>
        {
            RequestExit();
            try
            {
                if (!IsShutdownComplete && _window is MainWindow mw)
                {
                    mw.Stop();
                }
            }
            catch (Exception ex)
            {
                Log.Error(nameof(App), ex);
            }

            AppSettingsService.Flush();
            DisposeResources();
            MainWindow = null;
        };

        _monitor.Start();

        var startInTray = Program.Launch == LaunchKind.Background && !_showRequested;
        if (!startInTray)
        {
            ((MainWindow)_window).ShowAndActivate();
            // Next to a hung copy, a second double-click may already wait for an answer.
            Program.Instance?.ConfirmShown();
            if (SelfInstallService.IsUpdateForInstalledCopy())
            {
                // This page offers the update as soon as it opens.
                ((MainWindow)_window).SelectSettingsTab();
            }
        }

        try
        {
            _trayIcon = new TrayIcon();
            _trayIcon.Initialize(_window.DispatcherQueue, ((MainWindow)_window).ViewModel);
            _trayIcon.ForceCreate(enablesEfficiencyMode: startInTray);
        }
        catch (Exception ex)
        {
            Log.Error(nameof(App), ex);
        }

        // A hidden window must remain reachable even when Explorer rejects the tray icon.
        if (startInTray && !IsTrayAvailable)
        {
            ((MainWindow)_window).ShowAndActivate();
        }

        Program.Instance?.Listen(show: ShowMainWindow, exit: ExitApplication);

        _ = Task.Run(async () =>
        {
            SelfInstallService.DeleteRetiredExecutables(SelfInstallService.GetInstallDirectory());
            var sourceExeToDelete = SelfInstallService.TryGetCleanupSourceExePath(Environment.GetCommandLineArgs());
            if (!string.IsNullOrWhiteSpace(sourceExeToDelete))
            {
                await DeleteWhenUnlockedAsync(sourceExeToDelete);
            }

            await Task.Delay(LateStartupDelay);
            SelfInstallService.EndOutdatedCopies();
        });
    }

    /// <summary>
    /// Gives WinUI's own texts, such as "Close" or a text box menu, the language of the app.
    /// Windows does not remember this for unpackaged apps, so nothing needs a reset.
    /// </summary>
    private static void ApplyLanguageToFramework()
    {
        try
        {
            ApplicationLanguages.PrimaryLanguageOverride = LocalizationService.Locale;
        }
        catch (Exception ex)
        {
            Log.Error(nameof(App), ex);
        }
    }

    /// <summary>The process that started this one can still run from the file.</summary>
    private static async Task DeleteWhenUnlockedAsync(string path)
    {
        for (var attempt = 0; attempt < 60; attempt++)
        {
            try
            {
                File.Delete(path);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(500).ConfigureAwait(false);
            }
        }
    }
}
