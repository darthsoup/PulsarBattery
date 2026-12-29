using PulsarBattery.Tools;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace PulsarBattery.Services;

/// <summary>What the command line asks for.</summary>
internal enum LaunchKind
{
    /// <summary>The user started the app and expects a window.</summary>
    Open,

    /// <summary>Windows started the app at sign-in.</summary>
    Background,

    /// <summary>The running copy started this process as its successor and is about to exit.</summary>
    Handover,
}

internal enum LaunchDecision
{
    Start,
    ShowRunningCopy,
    Quit,
    ReplaceRunningCopy,
    WaitThenStart,
}

/// <summary>
/// Keeps one copy of the app per user and data folder. The owning mutex is never released by hand:
/// Windows frees it when the process ends, so a successor starts only after the last save.
/// </summary>
internal sealed class SingleInstance
{
    internal const string RestartArgument = "--restart";

    private const int AnyProcess = -1;

    // Tells 0.0.0, the version of local builds, from memory that nobody has written yet.
    private const long PublishedMark = 1L << 48;

    private readonly Mutex _owner;
    private readonly EventWaitHandle _show;
    private readonly EventWaitHandle _shown;
    private readonly EventWaitHandle _exit;
    private readonly EventWaitHandle _stays;
    private readonly string _versionName;
    private readonly string _exitVersionName;
    private Version _version = new(0, 0, 0);
    private MemoryMappedFile? _publishedVersion;
    private bool _isOwner;

    /// <summary>
    /// How long a running copy may take to show its window or to exit before it counts as hung.
    /// Longer than App.ShutdownTimeout, so an orderly exit always gets to finish.
    /// </summary>
    internal TimeSpan ResponseTimeout { get; init; } = TimeSpan.FromSeconds(20);

    internal TimeSpan HandoverTimeout { get; init; } = TimeSpan.FromSeconds(60);

    internal SingleInstance(string dataFolder)
    {
        var name = GetName(dataFolder);
        // The default options limit access to this user and Windows session.
        var options = new NamedWaitHandleOptions();
        _owner = new Mutex(false, name + "-owner", options);
        _show = new EventWaitHandle(false, EventResetMode.AutoReset, name + "-show", options);
        _shown = new EventWaitHandle(false, EventResetMode.ManualReset, name + "-shown", options);
        _exit = new EventWaitHandle(false, EventResetMode.AutoReset, name + "-exit", options);
        _stays = new EventWaitHandle(false, EventResetMode.ManualReset, name + "-stays", options);
        _versionName = $@"Local\{name}-version";
        _exitVersionName = $@"Local\{name}-exit-version";
    }

    public static SingleInstance ForCurrentUser() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PulsarBattery"));

    /// <summary>Copies with separate data folders, such as test builds, never see each other.</summary>
    internal static string GetName(string dataFolder)
    {
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataFolder)).ToUpperInvariant();
        return "PulsarBattery-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(folder)).AsSpan(0, 8));
    }

    internal static LaunchKind GetLaunchKind(IReadOnlyCollection<string> args)
    {
        bool Has(string name) => args.Contains(name, StringComparer.OrdinalIgnoreCase);

        return Has(RestartArgument) || Has(SelfInstallService.CleanupSourceExeArgument) ? LaunchKind.Handover
            : Has("--background") || Has("--tray") ? LaunchKind.Background
            : LaunchKind.Open;
    }

    /// <summary>
    /// The newest version wins, wherever it was started from; an older or equal one only opens the running window.
    /// </summary>
    internal static LaunchDecision Decide(LaunchKind launch, bool isRunning, Version own, Version? running) => launch switch
    {
        _ when !isRunning => LaunchDecision.Start,
        LaunchKind.Handover => LaunchDecision.WaitThenStart,
        _ when running is not null && own > running => LaunchDecision.ReplaceRunningCopy,
        LaunchKind.Background => LaunchDecision.Quit,
        _ => LaunchDecision.ShowRunningCopy,
    };

    /// <summary>True when this process should run the app; false when the running copy serves the user.</summary>
    public bool TryClaim(LaunchKind launch, Version version)
    {
        _version = version = Normalize(version);
        var isRunning = !TryOwn(TimeSpan.Zero);
        var running = isRunning ? ReadVersion(_versionName) : null;
        var decision = Decide(launch, isRunning, version, running);
        Log.Info(nameof(SingleInstance), $"{launch}, version {version}, running {running?.ToString() ?? (isRunning ? "unknown" : "none")}: {decision}.");
        switch (decision)
        {
            case LaunchDecision.Quit:
                return false;

            case LaunchDecision.ReplaceRunningCopy:
                // The copy that stays runs next to a hung one and is at least as new as this start.
                if (RequestExit() && launch == LaunchKind.Background)
                {
                    return false;
                }

                break;

            case LaunchDecision.WaitThenStart:
                TryOwn(HandoverTimeout);
                break;
        }

        // Also after a wait in vain: a copy that answers is healthy and must stay the only one.
        if (!_isOwner && ShowRunningCopy())
        {
            return false;
        }

        if (_isOwner)
        {
            _publishedVersion = Publish(_versionName);
        }
        else
        {
            // Without publishing: later starts compare themselves with the owner of the mutex.
            Log.Warn(nameof(SingleInstance), "The running copy does not respond. Starting next to it.");
        }

        return true;
    }

    /// <summary>Answers later starts. Both callbacks run on a background thread.</summary>
    public void Listen(Action show, Action exit)
    {
        new Thread(() =>
        {
            while (true)
            {
                // Started next to a hung copy, this one takes over as soon as that copy is gone.
                switch (Wait(_isOwner ? [_exit, _show] : [_exit, _show, _owner], Timeout.InfiniteTimeSpan))
                {
                    case 0 when ReadVersion(_exitVersionName) > _version:
                        exit();
                        // Further requests belong to the copy that starts instead, in case this exit hangs.
                        // But the end of this thread would free an inherited mutex before the last save.
                        Thread.Sleep(Timeout.Infinite);
                        break;
                    // A copy next to a hung one can be newer than the start that wants to replace the hung one.
                    case 0:
                        _stays.Set();
                        break;
                    case 1:
                        show();
                        break;
                    case 2:
                        _isOwner = true;
                        _publishedVersion = Publish(_versionName);
                        break;
                }
            }
        })
        {
            IsBackground = true,
            Name = nameof(SingleInstance),
        }.Start();
    }

    /// <summary>Tells a waiting second start that the user sees the window.</summary>
    public void ConfirmShown() => _shown.Set();

    /// <summary>Waits for the exit of the running copy. True when a copy answers that it stays.</summary>
    private bool RequestExit()
    {
        using var version = Publish(_exitVersionName);
        _stays.Reset();
        _exit.Set();
        var signal = Wait([_owner, _stays], ResponseTimeout);
        _isOwner = signal == 0;
        // A request nobody took would otherwise reach this process once it listens itself.
        _exit.Reset();
        if (signal != 1)
        {
            return false;
        }

        Log.Info(nameof(SingleInstance), "The older copy hangs, and one that is new enough already runs next to it.");
        return true;
    }

    private bool ShowRunningCopy()
    {
        _shown.Reset();
        // Only the process the user just started may pass on the right to take the foreground.
        _ = AllowSetForegroundWindow(AnyProcess);
        _show.Set();

        // The running copy may be exiting; then this start becomes the new owner instead.
        var signal = Wait([_shown, _owner], ResponseTimeout);
        _isOwner = signal == 1;
        if (signal == 0)
        {
            return true;
        }

        // Unanswered, it would open the window of this copy, even after a start in the background.
        _show.Reset();
        return false;
    }

    private bool TryOwn(TimeSpan timeout) => _isOwner = Wait([_owner], timeout) == 0;

    /// <summary>Index of the signaled handle, or <see cref="WaitHandle.WaitTimeout"/>.</summary>
    private static int Wait(WaitHandle[] handles, TimeSpan timeout)
    {
        try
        {
            return WaitHandle.WaitAny(handles, timeout);
        }
        catch (AbandonedMutexException ex)
        {
            // The normal way to inherit the mutex: its owner ended without releasing it.
            return ex.MutexIndex;
        }
    }

    /// <summary>Other processes read the version of this one until the result is closed.</summary>
    private MemoryMappedFile? Publish(string name)
    {
        try
        {
            var map = MemoryMappedFile.CreateOrOpen(name, sizeof(long));
            using var view = map.CreateViewAccessor(0, sizeof(long));
            view.Write(0, PublishedMark | ((long)_version.Major << 32) | ((long)_version.Minor << 16) | (long)_version.Build);
            return map;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error(nameof(SingleInstance), ex);
            return null;
        }
    }

    private static Version? ReadVersion(string name)
    {
        try
        {
            using var map = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read);
            using var view = map.CreateViewAccessor(0, sizeof(long), MemoryMappedFileAccess.Read);
            var value = view.ReadInt64(0);
            return value == 0 ? null : new Version((int)(value >> 32) & 0xFFFF, (int)(value >> 16) & 0xFFFF, (int)value & 0xFFFF);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Releases have three components of at most 16 bits, see Set-ReleaseVersion.ps1.</summary>
    internal static Version Normalize(Version version) =>
        new(version.Major & 0xFFFF, version.Minor & 0xFFFF, Math.Max(0, version.Build) & 0xFFFF);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int processId);
}
