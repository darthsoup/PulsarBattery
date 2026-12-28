using PulsarBattery.Models;
using PulsarBattery.Tools;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PulsarBattery.Services;

internal sealed class HistoryStore
{
    /// <summary>Over a week at the shortest log interval and six weeks around the clock at the default one.</summary>
    internal const int MaxEntries = 12_000;

    // A full history takes about 1.3 MB; anything near this limit was not written by the app.
    internal const long MaxFileSizeBytes = 8 * 1024 * 1024;
    private const int MaxModelNameLength = 256;
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockViolation = unchecked((int)0x80070021);

    private readonly string _filePath;
    private readonly SemaphoreSlim _fileAccessLock = new(1, 1);
    private bool _canBackUpPrimary;

    // Files the load could not open are read again before the first save; what they held joins every later save.
    private Exception? _loadFailure;
    private IReadOnlyList<BatteryReading> _lateReadings = [];

    public HistoryStore(string? filePath = null)
    {
        _filePath = filePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PulsarBattery", "readings.json");
    }

    /// <summary>
    /// Every save rewrites the whole file, so the pause between saves grows with it: about 200 MB a day at most.
    /// </summary>
    internal static TimeSpan SaveInterval(int readingCount) => TimeSpan.FromSeconds(Math.Clamp(readingCount / 20.0, 15, 600));

    public async Task<IReadOnlyList<BatteryReading>> LoadAsync(CancellationToken cancellationToken = default)
    {
        // Cached file reads complete synchronously, so only a forced yield keeps thousands of readings off the UI thread.
        await _fileAccessLock.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

        try
        {
            // While the PC clock is behind, stored readings lie in the future: out of sight, but not out of the file.
            var latest = DateTimeOffset.UtcNow.AddDays(1);
            var stored = await ReadStoredHistoryAsync(cancellationToken).ConfigureAwait(false);
            _lateReadings = stored.FindAll(reading => reading.Timestamp > latest);
            return stored.FindAll(reading => reading.Timestamp <= latest);
        }
        finally
        {
            _fileAccessLock.Release();
        }
    }

    /// <summary>Works on a pool thread, so <paramref name="readings"/> must not change until the task completes.</summary>
    public async Task SaveAsync(IReadOnlyCollection<BatteryReading> readings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(readings);
        await _fileAccessLock.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

        try
        {
            var snapshot = Normalize(readings);
            if (readings.Count > 0 && snapshot.Count == 0)
            {
                throw new InvalidDataException("Battery history contains no valid readings.");
            }

            if (snapshot.Count > 0 && _loadFailure is not null)
            {
                await LoadLateReadingsAsync(cancellationToken).ConfigureAwait(false);
            }

            if (snapshot.Count > 0 && _lateReadings.Count > 0)
            {
                snapshot = Normalize(snapshot.Concat(_lateReadings));
            }

            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await WriteHistoryFileAtomicallyAsync(snapshot, cancellationToken).ConfigureAwait(false);
            _loadFailure = null;
            if (snapshot.Count == 0)
            {
                _lateReadings = [];
            }
        }
        finally
        {
            _fileAccessLock.Release();
        }
    }

    private string BackupFilePath => _filePath + ".bak";

    // Releases up to 0.5.4 cut this file to 500 readings. It is read for what they recorded; only a clear touches it.
    private string EarlierFilePath => Path.Combine(Path.GetDirectoryName(_filePath)!, "history.json");

    private string EarlierBackupFilePath => EarlierFilePath + ".bak";

    private async Task<List<BatteryReading>> ReadStoredHistoryAsync(CancellationToken cancellationToken)
    {
        _loadFailure = null;
        var readings = await TryReadHistoryFileAsync(_filePath, cancellationToken).ConfigureAwait(false);
        _canBackUpPrimary = readings is not null;
        readings ??= await TryReadHistoryFileAsync(BackupFilePath, cancellationToken).ConfigureAwait(false) ?? [];
        var earlier = await TryReadHistoryFileAsync(EarlierFilePath, cancellationToken).ConfigureAwait(false)
            ?? await TryReadHistoryFileAsync(EarlierBackupFilePath, cancellationToken).ConfigureAwait(false) ?? [];
        return Normalize(readings.Concat(earlier));
    }

    /// <summary>Fails the save while a file is still locked, because replacing it unread would lose all it contains.</summary>
    private async Task LoadLateReadingsAsync(CancellationToken cancellationToken)
    {
        _lateReadings = await ReadStoredHistoryAsync(cancellationToken).ConfigureAwait(false);
        if (_loadFailure is IOException { HResult: SharingViolation or LockViolation })
        {
            throw new IOException("Another program still uses the battery history.", _loadFailure);
        }
    }

    private async Task<List<BatteryReading>?> TryReadHistoryFileAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await SafeFile.ReadAsync(() => ReadHistoryFileAsync(path, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            Log.Error(nameof(HistoryStore), ex);
            if (ex is IOException or UnauthorizedAccessException)
            {
                _loadFailure = ex;
            }

            return null;
        }
    }

    private static async Task<List<BatteryReading>> ReadHistoryFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length > MaxFileSizeBytes)
        {
            throw new InvalidDataException("Battery history exceeds the maximum file size.");
        }

        var readings = await JsonSerializer.DeserializeAsync(
            stream, CompactJsonContext.Default.ListBatteryReading, cancellationToken).ConfigureAwait(false);
        if (readings is null)
        {
            throw new InvalidDataException("Battery history must contain an array of readings.");
        }

        var normalized = Normalize(readings);
        if (readings.Count > 0 && normalized.Count == 0)
        {
            throw new InvalidDataException("Battery history contains no valid readings.");
        }

        return normalized;
    }

    private static List<BatteryReading> Normalize(IEnumerable<BatteryReading> readings)
    {
        return readings
            .Where(reading => reading is not null &&
                reading.Percentage is >= 0 and <= 100 &&
                reading.Timestamp >= DateTimeOffset.UnixEpoch &&
                !string.IsNullOrWhiteSpace(reading.Model) &&
                reading.Model.Length <= MaxModelNameLength)
            .Select(reading => reading with { Model = reading.Model.Trim() })
            .Distinct()
            .OrderByDescending(reading => reading.Timestamp)
            .Take(MaxEntries)
            .ToList();
    }

    private async Task WriteHistoryFileAtomicallyAsync(List<BatteryReading> readings, CancellationToken cancellationToken)
    {
        var temporaryFilePath = _filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporaryFilePath, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, bufferSize: 4096, FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(stream, readings,
                    CompactJsonContext.Default.ListBatteryReading, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (readings.Count == 0)
            {
                // Clearing history must also remove recovery data so deleted readings cannot reappear.
                File.Delete(BackupFilePath);
                File.Delete(EarlierFilePath);
                File.Delete(EarlierBackupFilePath);
            }

            // A failed primary load must never replace a healthy backup with the corrupt file.
            SafeFile.Replace(temporaryFilePath, _filePath, _canBackUpPrimary && readings.Count > 0 ? BackupFilePath : null);
            _canBackUpPrimary = true;
        }
        finally
        {
            try
            {
                File.Delete(temporaryFilePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Error(nameof(HistoryStore), ex);
            }
        }
    }
}
