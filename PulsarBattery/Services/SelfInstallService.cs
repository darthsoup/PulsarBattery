using PulsarBattery.Tools;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Threading;

namespace PulsarBattery.Services;

internal readonly record struct SelfInstallResult(
    bool Success,
    bool RequiresRestart,
    string? ErrorMessage = null);

internal static class SelfInstallService
{
    internal const string AppUserModelId = "PulsarBattery.Desktop";
    internal const string CleanupSourceExeArgument = "--cleanup-source-exe";

    // Fixed, so a renamed download such as "PulsarBattery (1).exe" replaces the installed version.
    private const string InstalledExeName = "PulsarBattery.exe";
    private const string InstallFolderName = "PulsarBattery";

    // Name of the exe and the product in every release that lacks the single-instance handover.
    private const string OutdatedCopyName = "PulsarBattery";
    private static readonly Version FirstRelease = new(0, 4, 0);
    private static readonly Version LastReleaseWithoutHandover = new(0, 5, 4);

    private const string RetiredSuffix = ".old";
    private const int DiskFull = unchecked((int)0x80070070);
    private static int _installInProgress;

    public static string GetInstalledExecutablePath() => Path.Combine(GetInstallDirectory(), InstalledExeName);

    public static string GetInstallDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "Programs", InstallFolderName);
    }

    /// <summary>Set by the release workflow. Local builds are 0.0.0, so every release outranks them.</summary>
    public static Version CurrentVersion => typeof(SelfInstallService).Assembly.GetName().Version ?? new Version(0, 0, 0);

    public static bool IsRunningFromInstallDirectory()
    {
        var currentExe = GetCurrentExecutablePath();
        return !string.IsNullOrWhiteSpace(currentExe) && PathsEqual(currentExe, GetInstalledExecutablePath());
    }

    public static string? GetCurrentExecutablePath()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(Environment.ProcessPath))
            {
                return Environment.ProcessPath;
            }

            using var process = Process.GetCurrentProcess();
            return process.MainModule?.FileName;
        }
        catch
        {
            return null;
        }
    }

    public static bool IsCurrentExecutableBundled() =>
        BundleGuard.IsExtractionFolder(AppContext.BaseDirectory, Environment.ProcessPath);

    /// <summary>Windows would bring the older installed copy back at the next sign-in.</summary>
    public static bool IsUpdateForInstalledCopy()
    {
        var installedExePath = GetInstalledExecutablePath();
        if (!IsCurrentExecutableBundled() || IsRunningFromInstallDirectory() || !File.Exists(installedExePath) ||
            !StartupRegistrationService.IsEnabledForExecutable(installedExePath))
        {
            return false;
        }

        var file = FileVersionInfo.GetVersionInfo(installedExePath);
        return SingleInstance.Normalize(CurrentVersion) > new Version(file.FileMajorPart, file.FileMinorPart, file.FileBuildPart);
    }

    public static SelfInstallResult InstallCurrentBuildAndEnableAutostart()
    {
        if (Interlocked.CompareExchange(ref _installInProgress, 1, 0) != 0)
        {
            return Failure(Loc.T("Installation is already in progress."));
        }

        StartupRegistrationState previousStartupState = default;
        string? installedExePath = null;
        var restoreStartupOnFailure = false;
        try
        {
            var sourceExePath = GetCurrentExecutablePath();
            if (string.IsNullOrWhiteSpace(sourceExePath) || !File.Exists(sourceExePath))
            {
                return Failure(Loc.T("The app file was moved or deleted. Open Pulsar Battery from its current folder and try again."));
            }

            if (!IsCurrentExecutableBundled())
            {
                Log.Error(nameof(SelfInstallService), "Only the single-file build can be installed.");
                return Failure(UnexpectedFailureText);
            }

            installedExePath = GetInstalledExecutablePath();
            var isAlreadyInstalled = PathsEqual(sourceExePath, installedExePath);
            if (!StartupRegistrationService.TryGetRegistrationState(out previousStartupState))
            {
                return Failure(StartupFailureText);
            }

            // This process owns the app, so an installed copy that still runs cannot be asked to exit:
            // it predates the handover or hangs. It may keep running until its successor is ready.
            var outdatedCopies = isAlreadyInstalled ? [] : FindProcesses(installedExePath);
            if (!isAlreadyInstalled)
            {
                CopyExecutableOnly(sourceExePath, installedExePath);
                if (!File.Exists(installedExePath))
                {
                    return Failure(BlockedFailureText);
                }
            }

            restoreStartupOnFailure = true;
            var autostart = StartupRegistrationService.SetEnabled(enabled: true, executablePath: installedExePath);
            if (!autostart.Success || !autostart.IsEnabled)
            {
                return Failure(StartupFailureText);
            }

            if (!isAlreadyInstalled)
            {
                EndProcesses(outdatedCopies);
                LaunchInstalledExecutable(installedExePath, sourceExePath);
                AddToStartMenu(installedExePath);
            }

            restoreStartupOnFailure = false;
            return new SelfInstallResult(Success: true, RequiresRestart: !isAlreadyInstalled);
        }
        catch (Exception ex)
        {
            Log.Error(nameof(SelfInstallService), ex);
            return Failure(DescribeFailure(ex));
        }
        finally
        {
            if (restoreStartupOnFailure && installedExePath is not null)
            {
                if (!StartupRegistrationService.TryRestoreRegistrationState(previousStartupState, installedExePath))
                {
                    Log.Error(nameof(SelfInstallService), "Previous startup registration could not be restored.");
                }
            }

            Interlocked.Exchange(ref _installInProgress, 0);
        }
    }

    private static string StartupFailureText =>
        Loc.T("Windows did not accept the startup entry. Check Apps > Startup in Windows Settings and try again.");

    private static string BlockedFailureText =>
        Loc.T("The installed version could not be started. Your antivirus software may be blocking it.");

    private static string UnexpectedFailureText =>
        Loc.T("An unexpected problem stopped the installation. Restart Windows and try again.");

    private static SelfInstallResult Failure(string message) => new(Success: false, RequiresRestart: false, message);

    /// <summary>Exception messages are English and technical, so they go to the log only.</summary>
    internal static string DescribeFailure(Exception exception) => exception switch
    {
        IOException { HResult: DiskFull } => Loc.T("There is not enough free space on the Windows drive."),
        IOException or UnauthorizedAccessException =>
            Loc.T("Windows blocked access to the app file. Restart Windows and try again."),
        Win32Exception => BlockedFailureText,
        _ => UnexpectedFailureText,
    };

    /// <summary>
    /// Releases from before the single-instance handover know no exit request. One of them next to this newer
    /// copy would warn twice and overwrite the history, so it is ended wherever it was started from.
    /// </summary>
    public static void EndOutdatedCopies()
    {
        // A build started from an IDE or a test must not even look at the copies the user runs.
        if (!IsCurrentExecutableBundled())
        {
            return;
        }

        try
        {
            EndProcesses(FindProcesses(OutdatedCopyName, path =>
            {
                var file = FileVersionInfo.GetVersionInfo(path);
                return IsOutdatedCopy(
                    file.ProductName, new Version(file.FileMajorPart, file.FileMinorPart, file.FileBuildPart), CurrentVersion);
            }));
        }
        catch (Exception ex)
        {
            Log.Error(nameof(SelfInstallService), ex);
        }
    }

    /// <summary>Only a newer release ends a copy; local builds neither end a release nor are ended by one.</summary>
    internal static bool IsOutdatedCopy(string? productName, Version version, Version own) =>
        productName == OutdatedCopyName && version >= FirstRelease && version <= LastReleaseWithoutHandover &&
        own > LastReleaseWithoutHandover;

    /// <summary>Processes started from exactly this file; the same name alone never counts.</summary>
    internal static List<Process> FindProcesses(string executablePath) => File.Exists(executablePath)
        ? FindProcesses(Path.GetFileNameWithoutExtension(executablePath), path => PathsEqual(path, executablePath))
        : [];

    private static List<Process> FindProcesses(string name, Func<string, bool> isMatch)
    {
        var matches = new List<Process>();
        using var current = Process.GetCurrentProcess();
        foreach (var process in Process.GetProcessesByName(name))
        {
            if (process.Id != current.Id && process.SessionId == current.SessionId && IsRunningFrom(process, isMatch))
            {
                matches.Add(process);
            }
            else
            {
                process.Dispose();
            }
        }

        return matches;
    }

    private static bool IsRunningFrom(Process process, Func<string, bool> isMatch)
    {
        try
        {
            return process.MainModule?.FileName is { } path && isMatch(path);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            // Typical for a copy that runs as administrator: two of them may now warn twice.
            Log.Warn(nameof(SelfInstallService), $"Process {process.Id} cannot be checked: {ex.Message}");
            return false;
        }
    }

    internal static void EndProcesses(List<Process> processes)
    {
        foreach (var process in processes)
        {
            using (process)
            {
                try
                {
                    process.Kill();
                    process.WaitForExit(TimeSpan.FromSeconds(5));
                    Log.Info(nameof(SelfInstallService), "Ended an outdated copy.");
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                {
                    Log.Warn(nameof(SelfInstallService), $"An outdated copy keeps running: {ex.Message}");
                }
            }
        }
    }

    /// <summary>Deletes what replacing a running installation left behind.</summary>
    internal static void DeleteRetiredExecutables(string installDirectory)
    {
        if (!Directory.Exists(installDirectory))
        {
            return;
        }

        foreach (var path in Directory.EnumerateFiles(installDirectory, "*.exe.*" + RetiredSuffix))
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn(nameof(SelfInstallService), $"{path} is still in use.");
            }
        }
    }

    public static string? TryGetCleanupSourceExePath(string[] args)
    {
        if (args.Length < 3)
        {
            return null;
        }

        for (var i = 1; i < args.Length - 1; i++)
        {
            if (!string.Equals(args[i], CleanupSourceExeArgument, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var path = args[i + 1];
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            return ValidateCleanupSourceExePath(path, GetCurrentExecutablePath(), GetInstallDirectory());
        }

        return null;
    }

    internal static string? ValidateCleanupSourceExePath(string path, string? currentExe, string installDirectory)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(currentExe) ||
                !Path.IsPathFullyQualified(path) ||
                !PathsEqual(currentExe, Path.Combine(installDirectory, InstalledExeName)))
            {
                return null;
            }

            path = Path.GetFullPath(path);
            if (PathsEqual(path, currentExe) ||
                !File.Exists(path) ||
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                return null;
            }

            // Only identical contents authorize the deletion: the user may have renamed the download.
            using var source = File.OpenRead(path);
            using var installed = File.OpenRead(currentExe);
            if (source.Length != installed.Length ||
                !CryptographicOperations.FixedTimeEquals(SHA256.HashData(source), SHA256.HashData(installed)))
            {
                return null;
            }

            return path;
        }
        catch
        {
            return null;
        }
    }

    private static void LaunchInstalledExecutable(string installedExePath, string sourceExePath)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = installedExePath,
            WorkingDirectory = Path.GetDirectoryName(installedExePath) ?? string.Empty,
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add(CleanupSourceExeArgument);
        startInfo.ArgumentList.Add(sourceExePath);

        using var process = Process.Start(startInfo);
    }

    private static void AddToStartMenu(string installedExePath)
    {
        try
        {
            CreateShortcut(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Pulsar Battery.lnk"), installedExePath);
        }
        catch (Exception ex)
        {
            // The installation itself is complete.
            Log.Error(nameof(SelfInstallService), ex);
        }
    }

    /// <summary>Not through WScript.Shell, which fails for a folder name outside the ANSI code page.</summary>
    internal static void CreateShortcut(string shortcutPath, string targetPath)
    {
        var link = (IShellLinkW)new ShellLink();
        link.SetPath(targetPath);
        // Without the ID of the running app, a pinned entry and the open window become two taskbar buttons.
        ((IPropertyStore)link).SetValue(new PropertyKey(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 5), AppUserModelId);
        ((IPersistFile)link).Save(shortcutPath, fRemember: true);
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink;

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        // This name makes the runtime skip the 17 methods before SetPath.
        void _VtblGap1_17();

        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }

    private readonly record struct PropertyKey(Guid Format, int Id);

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void _VtblGap1_3();

        void SetValue(in PropertyKey key, [MarshalAs(UnmanagedType.Struct)] in object value);
    }

    internal static void CopyExecutableOnly(string sourceExePath, string installedExePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(installedExePath) ?? GetInstallDirectory());
        var temporaryPath = installedExePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var source = File.OpenRead(sourceExePath))
            using (var destination = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                source.CopyTo(destination);
                destination.Flush(flushToDisk: true);
            }

            // Keep the previous installation intact until a complete copy is ready to replace it.
            try
            {
                File.Move(temporaryPath, installedExePath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && File.Exists(installedExePath))
            {
                ReplaceRunningExecutable(temporaryPath, installedExePath);
            }
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch
            {
            }
        }
    }

    /// <summary>Windows refuses to overwrite the file of a running program but lets it be renamed.</summary>
    private static void ReplaceRunningExecutable(string newPath, string installedExePath)
    {
        var retiredPath = $"{installedExePath}.{Guid.NewGuid():N}{RetiredSuffix}";
        File.Move(installedExePath, retiredPath);
        try
        {
            File.Move(newPath, installedExePath);
        }
        catch
        {
            File.Move(retiredPath, installedExePath);
            throw;
        }
    }

    private static bool PathsEqual(string left, string right)
    {
        var fullLeft = Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullRight = Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(fullLeft, fullRight, StringComparison.OrdinalIgnoreCase);
    }
}
