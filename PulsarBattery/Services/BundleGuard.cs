using Microsoft.Win32.SafeHandles;
using PulsarBattery.Tools;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace PulsarBattery.Services;

/// <summary>
/// The single-file exe runs from files that .NET extracts to %TEMP%\.net\(exe name)\(bundle id), and many load late.
/// Open handles keep temp cleaners from deleting them under the running app.
/// </summary>
internal static class BundleGuard
{
    private const string ExtractionFolderName = "PulsarBattery";

    // A copy that is just being extracted has no open files between two writes.
    private static readonly TimeSpan MinimumAge = TimeSpan.FromHours(1);

    // Deleting hundreds of megabytes must not compete with the window that is just opening.
    private static readonly TimeSpan CleanupDelay = TimeSpan.FromMinutes(1);

    private static readonly EnumerationOptions AllFiles = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    // Lives as long as the process; closing a handle would expose its file again.
    private static List<SafeFileHandle>? _heldFiles;

    /// <summary>Does nothing for builds that run from an ordinary folder.</summary>
    public static void Start()
    {
        var folder = AppContext.BaseDirectory;
        if (!IsExtractionFolder(folder, Environment.ProcessPath))
        {
            return;
        }

        Task.Run(async () =>
        {
            try
            {
                _heldFiles = HoldFiles(folder);
                Log.Info(nameof(BundleGuard), $"Holding {_heldFiles.Count} extracted files.");
                await Task.Delay(CleanupDelay).ConfigureAwait(false);
                DeleteUnusedExtractions(Path.Combine(Path.GetTempPath(), ".net", ExtractionFolderName), folder, MinimumAge);
            }
            catch (Exception ex)
            {
                Log.Error(nameof(BundleGuard), ex);
            }
        });
    }

    internal static bool IsExtractionFolder(string baseDirectory, string? processPath)
    {
        var folder = Normalize(baseDirectory);
        return processPath is not null
            && !IsSamePath(folder, Path.GetDirectoryName(processPath))
            && string.Equals(
                Path.GetFileName(Path.GetDirectoryName(folder)),
                Path.GetFileNameWithoutExtension(processPath),
                StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Without FileShare.Delete nobody can remove the files, while Windows can still load them.</summary>
    internal static List<SafeFileHandle> HoldFiles(string folder)
    {
        var handles = new List<SafeFileHandle>();
        foreach (var path in Directory.EnumerateFiles(folder, "*", AllFiles))
        {
            try
            {
                handles.Add(File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn(nameof(BundleGuard), $"{path} stays unprotected: {ex.Message}");
            }
        }

        return handles;
    }

    /// <summary>Removes what older versions left behind, about 220 MB each.</summary>
    internal static void DeleteUnusedExtractions(string root, string ownFolder, TimeSpan minimumAge)
    {
        // Another location means a redirected extraction, whose neighbours may not be ours.
        if (!IsSamePath(Path.GetDirectoryName(Normalize(ownFolder)), root) ||
            IsLink(root) || IsLink(Path.GetDirectoryName(Normalize(root))!))
        {
            return;
        }

        foreach (var folder in Directory.GetDirectories(root))
        {
            try
            {
                if (IsSamePath(folder, ownFolder) || IsLink(folder) ||
                    DateTime.UtcNow - Directory.GetLastWriteTimeUtc(folder) < minimumAge || IsInUse(folder))
                {
                    continue;
                }

                // Renamed first, so an interrupted deletion never leaves a half-empty folder .NET would start from.
                var discarded = Path.Combine(root, Guid.NewGuid().ToString("N") + ".old");
                Directory.Move(folder, discarded);
                Directory.Delete(discarded, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn(nameof(BundleGuard), $"{folder} was not removed: {ex.Message}");
            }
        }
    }

    /// <summary>Exclusive access fails for open files and for libraries that are only mapped into a process.</summary>
    private static bool IsInUse(string folder)
    {
        foreach (var path in Directory.EnumerateFiles(folder, "*", AllFiles))
        {
            try
            {
                using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsLink(string folder) => (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0;

    private static bool IsSamePath(string? left, string? right) =>
        left is not null && right is not null &&
        string.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}
