using PulsarBattery.Tools;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace PulsarBattery.Services;

/// <summary>File access for the stores, which share their files with backup and antivirus tools.</summary>
internal static class SafeFile
{
    private const int Attempts = 20;
    private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(100);

    /// <summary>Waits for files that another program holds for a moment, often right after sign-in.</summary>
    public static async Task<T> ReadAsync<T>(Func<Task<T>> read, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await read().ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < Attempts
                && ex is IOException or UnauthorizedAccessException
                && ex is not (FileNotFoundException or DirectoryNotFoundException))
            {
                await Task.Delay(Delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Moves a finished temporary file into place; the replaced file becomes the backup if a path is given.</summary>
    public static void Replace(string temporaryPath, string path, string? backupPath)
    {
        if (backupPath is not null && File.Exists(path))
        {
            try
            {
                // Unlike File.Replace, two moves neither pass on the old file's access rights nor fail with the backup.
                File.Move(path, backupPath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Error(nameof(SafeFile), ex);
            }
        }

        // Copy + Delete could leave a torn file on a crash.
        File.Move(temporaryPath, path, overwrite: true);
    }
}
