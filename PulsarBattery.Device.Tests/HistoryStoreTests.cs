using System.Text.Json;
using PulsarBattery.Models;
using PulsarBattery.Services;
using PulsarBattery.Tools;

namespace PulsarBattery.Device.Tests;

public sealed class HistoryStoreTests : IDisposable
{
    private static readonly DateTimeOffset SampleTime = new(2024, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "PulsarBatteryHistoryTests-" + Guid.NewGuid().ToString("N"));

    private string FilePath => Path.Combine(_directory, "readings.json");
    private string BackupFilePath => FilePath + ".bak";
    private string EarlierFilePath => Path.Combine(_directory, "history.json");

    [Fact]
    public async Task MissingHistoryReturnsEmptyWithoutCreatingFiles()
    {
        Assert.Empty(await new HistoryStore(FilePath).LoadAsync());
        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public async Task SaveKeepsTheNewestDistinctReadingsInDescendingOrder()
    {
        var readings = Enumerable.Range(0, HistoryStore.MaxEntries + 20)
            .Select(index => Reading(SampleTime.AddMinutes(index), index % 101))
            .ToList();
        readings.Add(readings[^1] with { Model = "  X2  " });
        readings.Reverse();
        var store = new HistoryStore(FilePath);

        await store.SaveAsync(readings);
        var saved = JsonSerializer.Deserialize(
            await File.ReadAllTextAsync(FilePath), CompactJsonContext.Default.ListBatteryReading)!;

        Assert.Equal(
            Enumerable.Range(20, HistoryStore.MaxEntries).Reverse()
                .Select(index => Reading(SampleTime.AddMinutes(index), index % 101)),
            saved);
        Assert.Equal(saved, await new HistoryStore(FilePath).LoadAsync());
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.tmp"));
    }

    [Fact]
    public async Task LoadNormalizesUntrustedFilesBeforeApplyingTheHistoryLimit()
    {
        var readings = Enumerable.Range(0, HistoryStore.MaxEntries + 20)
            .Select(index => Reading(SampleTime.AddMinutes(index), index % 101))
            .ToList();
        var newest = readings[^1];
        readings.AddRange(Enumerable.Repeat(newest, 30));
        readings.Add(null!);
        readings.Add(Reading(SampleTime.AddYears(1), -1));
        await WriteReadingsAsync(FilePath, readings);

        var loaded = await new HistoryStore(FilePath).LoadAsync();

        Assert.Equal(HistoryStore.MaxEntries, loaded.Count);
        Assert.Equal(newest, loaded[0]);
        Assert.Equal(Reading(SampleTime.AddMinutes(20), 20), loaded[^1]);
        Assert.Equal(loaded.Count, loaded.Distinct().Count());
    }

    [Theory]
    [InlineData(1, 7)]
    [InlineData(5, 28)]
    public async Task WeeksOfHistorySurviveSavingAndLoading(int logIntervalMinutes, int days)
    {
        var start = SampleTime.AddDays(-days);
        var count = days * 24 * 60 / logIntervalMinutes;
        var readings = Enumerable.Range(0, count + 1)
            .Select(index => Reading(start.AddMinutes(index * logIntervalMinutes), index % 101))
            .ToList();
        await new HistoryStore(FilePath).SaveAsync(readings);

        var loaded = await new HistoryStore(FilePath).LoadAsync();

        Assert.Equal(readings.Count, loaded.Count);
        Assert.Equal(start, loaded[^1].Timestamp);
    }

    [Fact]
    public void LongHistoriesAreSavedLessOftenThanShortOnes()
    {
        Assert.Equal(TimeSpan.FromSeconds(15), HistoryStore.SaveInterval(0));
        // Four days at the default log interval.
        Assert.InRange(HistoryStore.SaveInterval(4 * 288), TimeSpan.FromSeconds(50), TimeSpan.FromSeconds(60));
        Assert.Equal(TimeSpan.FromMinutes(10), HistoryStore.SaveInterval(HistoryStore.MaxEntries));
    }

    [Fact]
    public async Task AFullHistoryWithLongModelNamesStaysReadable()
    {
        var model = new string('X', 256);
        var readings = Enumerable.Range(0, HistoryStore.MaxEntries)
            .Select(index => Reading(SampleTime.AddMinutes(index)) with { Model = model })
            .ToList();

        await new HistoryStore(FilePath).SaveAsync(readings);

        Assert.Equal(HistoryStore.MaxEntries, (await new HistoryStore(FilePath).LoadAsync()).Count);
    }

    [Fact]
    public async Task ABrieflyLockedFileLoadsInsteadOfTheOlderBackup()
    {
        var current = Reading(SampleTime.AddMinutes(1), 79);
        var store = new HistoryStore(FilePath);
        await store.SaveAsync(new[] { Reading(SampleTime, 80) });
        await store.SaveAsync(new[] { current });
        var held = new FileStream(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var load = new HistoryStore(FilePath).LoadAsync();
        await Task.Delay(200);
        await held.DisposeAsync();

        Assert.Equal(current, Assert.Single(await load));
    }

    [Fact]
    public async Task ReadingsThatWereLockedDuringTheLoadJoinTheNextSaves()
    {
        var older = Reading(SampleTime, 80);
        var latest = Reading(SampleTime.AddMinutes(1), 79);
        await WriteReadingsAsync(FilePath, [latest, older]);
        var store = new HistoryStore(FilePath);
        var next = Reading(SampleTime.AddMinutes(2), 78);
        await using (Lock(FilePath))
        {
            Assert.Empty(await store.LoadAsync());
            await Assert.ThrowsAnyAsync<IOException>(() => store.SaveAsync([next]));
        }

        await store.SaveAsync([next]);
        Assert.Equal([next, latest, older], await new HistoryStore(FilePath).LoadAsync());

        var last = Reading(SampleTime.AddMinutes(3), 77);
        await store.SaveAsync([last, next]);
        Assert.Equal([last, next, latest, older], await new HistoryStore(FilePath).LoadAsync());

        await store.SaveAsync([]);
        await store.SaveAsync([last]);
        Assert.Equal([last], await new HistoryStore(FilePath).LoadAsync());
    }

    [Fact]
    public async Task ALockedPrimaryLosesNothingThatTheBackupLacks()
    {
        var older = Reading(SampleTime, 80);
        var latest = Reading(SampleTime.AddMinutes(1), 79);
        await WriteReadingsAsync(BackupFilePath, [older]);
        await WriteReadingsAsync(FilePath, [latest, older]);
        var store = new HistoryStore(FilePath);
        await using (Lock(FilePath))
        {
            Assert.Equal([older], await store.LoadAsync());
        }

        var next = Reading(SampleTime.AddMinutes(2), 78);
        await store.SaveAsync([next, older]);

        Assert.Equal([next, latest, older], await new HistoryStore(FilePath).LoadAsync());
    }

    [Fact]
    public async Task ABackupThatCannotBeReplacedDoesNotBlockSaving()
    {
        var older = Reading(SampleTime, 80);
        var latest = Reading(SampleTime.AddMinutes(1), 79);
        await WriteReadingsAsync(BackupFilePath, [older]);
        await WriteReadingsAsync(FilePath, [older]);
        File.SetAttributes(BackupFilePath, FileAttributes.ReadOnly);
        var store = new HistoryStore(FilePath);
        await store.LoadAsync();

        await store.SaveAsync([latest, older]);

        File.SetAttributes(BackupFilePath, FileAttributes.Normal);
        Assert.Equal([latest, older], await new HistoryStore(FilePath).LoadAsync());
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.tmp"));
    }

    [Fact]
    public async Task InvalidReadingsAreDiscardedAndValidBoundaryValuesArePreserved()
    {
        var earliest = Reading(DateTimeOffset.UnixEpoch, 0) with { Model = "  X2  " };
        var full = Reading(SampleTime, 100) with { Model = new string('X', 256), IsCharging = true };
        var readings = new List<BatteryReading>
        {
            null!,
            earliest,
            full,
            Reading(SampleTime, -1),
            Reading(SampleTime, 101),
            Reading(DateTimeOffset.UnixEpoch.AddTicks(-1)),
            Reading(DateTimeOffset.UtcNow.AddDays(2)),
            Reading(SampleTime) with { Model = null! },
            Reading(SampleTime) with { Model = "" },
            Reading(SampleTime) with { Model = " \t\r\n " },
            Reading(SampleTime) with { Model = new string('X', 257) },
        };
        await WriteReadingsAsync(FilePath, readings);

        var loaded = await new HistoryStore(FilePath).LoadAsync();

        Assert.Equal(new[] { full, earliest with { Model = "X2" } }, loaded);
    }

    [Fact]
    public async Task ReadingsFromTheFutureStayInTheFileUntilTheHistoryIsCleared()
    {
        var future = Reading(DateTimeOffset.UtcNow.AddDays(400));
        await WriteReadingsAsync(FilePath, [future]);
        var store = new HistoryStore(FilePath);
        Assert.Empty(await store.LoadAsync());

        var now = Reading(DateTimeOffset.UtcNow);
        await store.SaveAsync([now]);
        await store.SaveAsync([now]);

        Assert.Equal([future, now], await ReadReadingsAsync(FilePath));
        Assert.Equal([future, now], await ReadReadingsAsync(BackupFilePath));
        Assert.Equal([now], await new HistoryStore(FilePath).LoadAsync());

        await store.SaveAsync([]);
        await store.SaveAsync([now]);
        Assert.Equal([now], await ReadReadingsAsync(FilePath));
    }

    [Fact]
    public async Task TheFileOfAnEarlierReleaseIsReadAtEveryStartAndOnlyRemovedByAClear()
    {
        var first = Reading(SampleTime, 80);
        await WriteReadingsAsync(EarlierFilePath, [first]);
        var store = new HistoryStore(FilePath);
        Assert.Equal([first], await store.LoadAsync());
        var second = Reading(SampleTime.AddMinutes(1), 79);
        await store.SaveAsync([second, first]);
        Assert.Equal([first], await ReadReadingsAsync(EarlierFilePath));

        // The earlier release ran again in between and kept only its newest readings.
        var third = Reading(SampleTime.AddMinutes(2), 78);
        await WriteReadingsAsync(EarlierFilePath + ".bak", [first]);
        await WriteReadingsAsync(EarlierFilePath, [third]);
        store = new HistoryStore(FilePath);
        Assert.Equal([third, second, first], await store.LoadAsync());

        await store.SaveAsync([]);
        Assert.Empty(await new HistoryStore(FilePath).LoadAsync());
        Assert.Equal([FilePath], Directory.EnumerateFiles(_directory));
    }

    [Fact]
    public async Task SaveRejectsAnEntirelyInvalidSnapshotWithoutLosingExistingHistory()
    {
        var original = Reading(SampleTime);
        var store = new HistoryStore(FilePath);
        await store.SaveAsync(new[] { original });
        var originalJson = await File.ReadAllTextAsync(FilePath);

        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(new[]
        {
            Reading(SampleTime, -1),
            null!,
        }));

        Assert.Equal(originalJson, await File.ReadAllTextAsync(FilePath));
        Assert.Equal(original, Assert.Single(await store.LoadAsync()));
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.tmp"));
    }

    [Fact]
    public async Task SaveRejectsNullWithoutCreatingFiles()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => new HistoryStore(FilePath).SaveAsync(null!));
        Assert.False(Directory.Exists(_directory));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[null]")]
    [InlineData("[{\"Timestamp\":\"2024-01-01T12:00:00Z\",\"Percentage\":101,\"Model\":\"X2\"}]")]
    public async Task UnusablePrimaryRecoversBackupWithoutRewritingEitherFile(string json)
    {
        var backup = Reading(SampleTime, 75);
        await WriteReadingsAsync(BackupFilePath, new[] { backup });
        await File.WriteAllTextAsync(FilePath, json);
        var backupJson = await File.ReadAllTextAsync(BackupFilePath);

        var loaded = await new HistoryStore(FilePath).LoadAsync();

        Assert.Equal(backup, Assert.Single(loaded));
        Assert.Equal(json, await File.ReadAllTextAsync(FilePath));
        Assert.Equal(backupJson, await File.ReadAllTextAsync(BackupFilePath));
    }

    [Fact]
    public async Task OversizedPrimaryRecoversBackup()
    {
        var backup = Reading(SampleTime, 75);
        await WriteReadingsAsync(BackupFilePath, new[] { backup });
        await File.WriteAllTextAsync(FilePath, "[" + new string(' ', (int)HistoryStore.MaxFileSizeBytes) + "]");

        Assert.Equal(backup, Assert.Single(await new HistoryStore(FilePath).LoadAsync()));
    }

    [Fact]
    public async Task MissingPrimaryRecoversBackup()
    {
        var backup = Reading(SampleTime, 75);
        await WriteReadingsAsync(BackupFilePath, new[] { backup });

        Assert.Equal(backup, Assert.Single(await new HistoryStore(FilePath).LoadAsync()));
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public async Task UnusablePrimaryAndBackupReturnEmptyWithoutDeletingEvidence()
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(FilePath, "broken primary");
        await File.WriteAllTextAsync(BackupFilePath, "broken backup");

        Assert.Empty(await new HistoryStore(FilePath).LoadAsync());
        Assert.Equal("broken primary", await File.ReadAllTextAsync(FilePath));
        Assert.Equal("broken backup", await File.ReadAllTextAsync(BackupFilePath));
    }

    [Fact]
    public async Task AValidEmptyPrimaryDoesNotRecoverOldBackupReadings()
    {
        await WriteReadingsAsync(BackupFilePath, new[] { Reading(SampleTime) });
        await File.WriteAllTextAsync(FilePath, "[]");

        Assert.Empty(await new HistoryStore(FilePath).LoadAsync());
    }

    [Fact]
    public async Task ReplacingKnownValidHistoryCreatesARecoverablePreviousSnapshot()
    {
        var previous = Reading(SampleTime, 80);
        var current = Reading(SampleTime.AddMinutes(1), 79);
        var store = new HistoryStore(FilePath);
        await store.SaveAsync(new[] { previous });
        await store.SaveAsync(new[] { current });

        Assert.Equal(current, Assert.Single(await new HistoryStore(FilePath).LoadAsync()));
        await File.WriteAllTextAsync(FilePath, "corrupt");
        Assert.Equal(previous, Assert.Single(await new HistoryStore(FilePath).LoadAsync()));
    }

    [Fact]
    public async Task SavingAfterRecoveryPreservesTheHealthyBackup()
    {
        var backup = Reading(SampleTime, 80);
        var current = Reading(SampleTime.AddMinutes(1), 79);
        await WriteReadingsAsync(BackupFilePath, new[] { backup });
        await File.WriteAllTextAsync(FilePath, "corrupt primary");
        var store = new HistoryStore(FilePath);
        Assert.Equal(backup, Assert.Single(await store.LoadAsync()));

        await store.SaveAsync(new[] { current });

        Assert.Equal(current, Assert.Single(await new HistoryStore(FilePath).LoadAsync()));
        await File.WriteAllTextAsync(FilePath, "corrupt again");
        Assert.Equal(backup, Assert.Single(await new HistoryStore(FilePath).LoadAsync()));
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.tmp"));
    }

    [Fact]
    public async Task ClearingHistoryRemovesBackupSoDeletedReadingsCannotReappear()
    {
        var store = new HistoryStore(FilePath);
        await store.SaveAsync(new[] { Reading(SampleTime, 80) });
        await store.SaveAsync(new[] { Reading(SampleTime.AddMinutes(1), 79) });
        Assert.True(File.Exists(BackupFilePath));

        await store.SaveAsync(Array.Empty<BatteryReading>());

        Assert.Empty(await new HistoryStore(FilePath).LoadAsync());
        Assert.False(File.Exists(BackupFilePath));
        File.Delete(FilePath);
        Assert.Empty(await new HistoryStore(FilePath).LoadAsync());
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.tmp"));
    }

    [Fact]
    public async Task CanceledSavePreservesPrimaryAndBackupAndLeavesNoTemporaryFiles()
    {
        var store = new HistoryStore(FilePath);
        await store.SaveAsync(new[] { Reading(SampleTime, 80) });
        await store.SaveAsync(new[] { Reading(SampleTime.AddMinutes(1), 79) });
        var primaryJson = await File.ReadAllTextAsync(FilePath);
        var backupJson = await File.ReadAllTextAsync(BackupFilePath);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.SaveAsync(Array.Empty<BatteryReading>(), cancellation.Token));

        Assert.Equal(primaryJson, await File.ReadAllTextAsync(FilePath));
        Assert.Equal(backupJson, await File.ReadAllTextAsync(BackupFilePath));
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.tmp"));
    }

    [Fact]
    public async Task CanceledLoadPropagatesCancellationWithoutCreatingFiles()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new HistoryStore(FilePath).LoadAsync(cancellation.Token));

        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public async Task FailedPublicationCleansUpTemporaryFilesAndPreservesExistingBackup()
    {
        Directory.CreateDirectory(FilePath);
        var backup = Reading(SampleTime, 80);
        await WriteReadingsAsync(BackupFilePath, new[] { backup });
        var backupJson = await File.ReadAllTextAsync(BackupFilePath);

        var exception = await Record.ExceptionAsync(() => new HistoryStore(FilePath)
            .SaveAsync(new[] { Reading(SampleTime.AddMinutes(1), 79) }));

        Assert.True(exception is IOException or UnauthorizedAccessException);
        Assert.True(Directory.Exists(FilePath));
        Assert.Equal(backupJson, await File.ReadAllTextAsync(BackupFilePath));
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.tmp"));
    }

    private static FileStream Lock(string path) => new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    private static BatteryReading Reading(DateTimeOffset timestamp, int percentage = 50) =>
        new(timestamp, percentage, false, "X2");

    private static async Task<List<BatteryReading>> ReadReadingsAsync(string path) =>
        JsonSerializer.Deserialize(await File.ReadAllTextAsync(path), CompactJsonContext.Default.ListBatteryReading)!;

    private async Task WriteReadingsAsync(string path, IEnumerable<BatteryReading> readings)
    {
        Directory.CreateDirectory(_directory);
        var json = JsonSerializer.Serialize(readings.ToList(), CompactJsonContext.Default.ListBatteryReading);
        await File.WriteAllTextAsync(path, json);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
