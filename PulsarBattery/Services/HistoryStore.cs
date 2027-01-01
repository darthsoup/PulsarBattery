using PulsarBattery.Models;
using PulsarBattery.Tools;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PulsarBattery.Services;

internal sealed class HistoryStore
{
    /// <summary>Over a week at the shortest log interval and six weeks around the clock at the default one.</summary>
    internal const int MaxEntries = 12_000;

    private const int MaxModelNameLength = 256;
    private const string UnreadSuffix = ".unread";
    private const string ClearedSuffix = ".cleared";
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockViolation = unchecked((int)0x80070021);

    /// <summary>
    /// The largest file a save can write, about 20 MB, because JSON takes six bytes for an "ü". Real model names need 1.3 MB.
    /// </summary>
    internal static readonly long MaxFileSizeBytes = 1 + (MaxEntries * (1L + JsonSerializer.SerializeToUtf8Bytes(
        new BatteryReading(DateTimeOffset.MaxValue, 100, false, new string('ü', MaxModelNameLength)),
        CompactJsonContext.Default.BatteryReading).Length));

    private readonly string _filePath;
    private readonly SemaphoreSlim _fileAccessLock = new(1, 1);
    private bool _canBackUpPrimary;

    // Files the load could not open are read again before the first save; what they held joins every later save.
    private readonly Dictionary<string, Exception> _unreadFiles = [];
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
            try
            {
                FinishOrUndoClear();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The next save tries again and changes nothing before that succeeds.
                Log.Error(nameof(HistoryStore), ex);
            }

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

            // Files that come back only now were not loaded either. A damaged one will not improve.
            if (FinishOrUndoClear() || _unreadFiles.Values.Any(ex => ex is IOException or UnauthorizedAccessException))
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
        _unreadFiles.Clear();
        var readings = await TryReadHistoryFileAsync(_filePath, cancellationToken).ConfigureAwait(false);
        _canBackUpPrimary = readings is not null;
        readings ??= await TryReadHistoryFileAsync(BackupFilePath, cancellationToken).ConfigureAwait(false) ?? [];
        var earlier = await TryReadHistoryFileAsync(EarlierFilePath, cancellationToken).ConfigureAwait(false)
            ?? await TryReadHistoryFileAsync(EarlierBackupFilePath, cancellationToken).ConfigureAwait(false) ?? [];
        return Normalize(readings.Concat(earlier));
    }

    /// <summary>Fails a save or clear while a file is still locked, because replacing it unread would lose all it contains.</summary>
    private async Task LoadLateReadingsAsync(CancellationToken cancellationToken)
    {
        _lateReadings = await ReadStoredHistoryAsync(cancellationToken).ConfigureAwait(false);
        if (_unreadFiles.Values.FirstOrDefault(ex => ex is IOException { HResult: SharingViolation or LockViolation }) is { } failure)
        {
            throw new IOException("Another program still uses the battery history.", failure);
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
            _unreadFiles[path] = ex;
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
            .Select(reading => reading with { Model = ModelName.Correct(reading.Model.Trim()) })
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
            var isClear = readings.Count == 0;
            if (isClear)
            {
                await ClearAsync(temporaryFilePath).ConfigureAwait(false);
            }
            else
            {
                KeepUnreadFiles();
                // A failed primary load must never replace a healthy backup with the corrupt file.
                SafeFile.Replace(temporaryFilePath, _filePath, _canBackUpPrimary ? BackupFilePath : null);
            }

            _unreadFiles.Clear();
            _canBackUpPrimary = !isClear;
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

    /// <summary>Sets every file aside before it deletes any, so the clear can be undone until the empty file is in place.</summary>
    private async Task ClearAsync(string emptyFilePath)
    {
        var isDecided = false;
        try
        {
            // The primary goes first and comes back last, because the clear is undone as long as it is missing.
            foreach (var path in HistoryFiles().Where(path => path != emptyFilePath).Reverse())
            {
                File.Move(path, path + ClearedSuffix);
            }

            File.Move(emptyFilePath, _filePath);
            isDecided = true;
            // Other programs may open a renamed file for a moment, and an undo cannot bring back the files already deleted.
            await SafeFile.ReadAsync(() => Task.FromResult(FinishOrUndoClear()), CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            if (isDecided)
            {
                File.Delete(_filePath);
            }

            FinishOrUndoClear();
            throw;
        }
    }

    /// <summary>
    /// Deletes what a clear has set aside, or brings it back if the primary is missing. Returns whether files came back.
    /// </summary>
    private bool FinishOrUndoClear()
    {
        var paths = HistoryFiles(ClearedSuffix);
        if (File.Exists(_filePath))
        {
            // Windows renames read-only files, but does not delete them. All are changed first, so a failure deletes nothing.
            foreach (var path in paths.Where(path => File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly)))
            {
                File.SetAttributes(path, FileAttributes.Normal);
            }

            Array.ForEach(paths, File.Delete);
            return false;
        }

        foreach (var path in paths)
        {
            var originalPath = path[..^ClearedSuffix.Length];
            if (File.Exists(originalPath))
            {
                // A release up to 0.5.4 has run since then, and what it recorded was never to be cleared.
                File.Delete(path);
            }
            else
            {
                File.Move(path, originalPath);
            }
        }

        return paths.Length > 0;
    }

    /// <summary>All files with readings that this app writes, temporary ones of a crashed save included; the primary is last.</summary>
    private string[] HistoryFiles(string suffix = "")
    {
        var directory = Path.GetDirectoryName(_filePath);
        if (!Directory.Exists(directory))
        {
            return [];
        }

        var name = Regex.Escape(Path.GetFileName(_filePath));
        var pattern = $@"^({name}(\.bak)?((\.([2-9]|[1-9][0-9]+))?\.unread)?|history\.json(\.bak)?"
            + $@"|({name}|history\.json)\.[0-9a-f]{{32}}\.tmp){Regex.Escape(suffix)}$";
        return [.. Directory.GetFiles(directory)
            .Where(path => Regex.IsMatch(Path.GetFileName(path), pattern))
            .OrderBy(path => path == _filePath + suffix)];
    }

    /// <summary>
    /// A file that cannot be read may hold the whole history, so a save moves it aside, and fails if that is impossible.
    /// </summary>
    private void KeepUnreadFiles()
    {
        // The next save after this one would replace an unread backup as well.
        foreach (var path in new[] { BackupFilePath, _filePath }.Where(path => _unreadFiles.ContainsKey(path) && File.Exists(path)))
        {
            var keptPath = path + UnreadSuffix;
            for (var number = 2; File.Exists(keptPath); number++)
            {
                keptPath = $"{path}.{number}{UnreadSuffix}";
            }

            File.Move(path, keptPath);
            _unreadFiles.Remove(path);
        }
    }
}
