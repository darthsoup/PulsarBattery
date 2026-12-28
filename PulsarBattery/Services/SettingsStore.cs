using PulsarBattery.Tools;
using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PulsarBattery.Services;

internal sealed class SettingsStore
{
    private const string SettingsFileName = "settings.json";
    private const string ApplicationFolderName = "PulsarBattery";
    private const string TemporaryFileExtension = ".tmp";
    private const string BackupFileExtension = ".bak";

    // Concurrent MoveFileEx replacements can fail on Windows, even with unique source files.
    private static readonly SemaphoreSlim FileAccessLock = new(1, 1);
    private readonly string _filePath;
    private bool _hasUnreadSettings;

    public SettingsStore(string? filePath = null)
    {
        _filePath = filePath ?? GetDefaultSettingsFilePath();
    }

    /// <summary>Null when there are no settings yet or the file is unusable; the latter survives as a .bak copy.</summary>
    public async Task<AppSettings?> TryLoadAsync(CancellationToken cancellationToken = default)
    {
        await FileAccessLock.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            _hasUnreadSettings = false;
            return await SafeFile.ReadAsync(() => ReadAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Error(nameof(SettingsStore), ex);
            _hasUnreadSettings = true;
            return null;
        }
        finally
        {
            FileAccessLock.Release();
        }
    }

    private async Task<AppSettings> ReadAsync(CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            _filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            bufferSize: 4096, options: FileOptions.Asynchronous | FileOptions.SequentialScan);
        var settings = await JsonSerializer.DeserializeAsync(
            stream,
            SettingsJsonContext.Default.AppSettings,
            cancellationToken).ConfigureAwait(false);
        return AppSettings.Sanitize(settings ?? throw new InvalidDataException("The settings file contains no settings."));
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        settings = AppSettings.Sanitize(settings);
        await FileAccessLock.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            EnsureDirectoryExists();
            await WriteSettingsFileAtomicallyAsync(settings, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            FileAccessLock.Release();
        }
    }

    private async Task WriteSettingsFileAtomicallyAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        var temporaryFilePath = GetTemporaryFilePath();

        try
        {
            await WriteToTemporaryFileAsync(settings, temporaryFilePath, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            // Settings that could not be read may still be good, so the first save keeps them as a backup.
            SafeFile.Replace(temporaryFilePath, _filePath, _hasUnreadSettings ? _filePath + BackupFileExtension : null);
            _hasUnreadSettings = false;
        }
        finally
        {
            try
            {
                File.Delete(temporaryFilePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Error(nameof(SettingsStore), ex);
            }
        }
    }

    private static async Task WriteToTemporaryFileAsync(AppSettings settings, string temporaryFilePath, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            temporaryFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 4096, options: FileOptions.Asynchronous);
        await JsonSerializer.SerializeAsync(stream, settings, SettingsJsonContext.Default.AppSettings, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        stream.Flush(flushToDisk: true);
    }

    private void EnsureDirectoryExists()
    {
        var directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    private string GetTemporaryFilePath()
    {
        return _filePath + "." + Guid.NewGuid().ToString("N") + TemporaryFileExtension;
    }

    private static string GetDefaultSettingsFilePath()
    {
        var appDataDirectory = GetApplicationDataDirectory();
        return Path.Combine(appDataDirectory, SettingsFileName);
    }

    private static string GetApplicationDataDirectory()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            ApplicationFolderName);
    }
}

