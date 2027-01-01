using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using PulsarBattery.Models;
using PulsarBattery.Services;
using PulsarBattery.Tools;

namespace PulsarBattery.Device.Tests;

public sealed class HistoryStoreTests : IDisposable
{
    private static readonly DateTimeOffset SampleTime = new(2024, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private readonly string _directory = Path.Combine(
        AppContext.BaseDirectory, "PulsarBatteryHistoryTests-" + Guid.NewGuid().ToString("N"));

    private string FilePath => Path.Combine(_directory, "readings.json");
    private string BackupFilePath => FilePath + ".bak";
    private string EarlierFilePath => Path.Combine(_directory, "history.json");
    private string KeptFilePath => FilePath + ".unread";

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

    [Fact]
    public async Task ReadingsWithAnEarlierSpellingBelongToTheSameMouse()
    {
        const string Earlier = "X2 CrazyLightThe Finals Edition Black (Medium)";
        const string Today = "X2 CrazyLight The Finals Edition Black (Medium)";
        var first = Reading(SampleTime, 80) with { Model = Earlier };
        var second = Reading(SampleTime.AddMinutes(1), 79) with { Model = Earlier };
        var third = Reading(SampleTime.AddMinutes(2), 78) with { Model = Today };
        // Both files hold the second reading, one of them already with the name of today.
        await WriteReadingsAsync(EarlierFilePath, [second, first]);
        await WriteReadingsAsync(FilePath, [third, second with { Model = Today }]);
        var store = new HistoryStore(FilePath);

        var loaded = await store.LoadAsync();
        await store.SaveAsync(loaded);

        Assert.Equal([third, second with { Model = Today }, first with { Model = Today }], loaded);
        Assert.Equal(loaded, await ReadReadingsAsync(FilePath));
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
    public async Task TheLargestHistoryThatCanBeSavedStaysReadable()
    {
        // A fraction of a second down to the last digit and letters that JSON escapes make the longest text.
        var model = new string('ü', 256);
        var readings = Enumerable.Range(0, HistoryStore.MaxEntries)
            .Select(index => Reading(SampleTime.AddTicks(1).AddMinutes(-index), 100) with { Model = model })
            .ToList();

        await new HistoryStore(FilePath).SaveAsync(readings);

        Assert.Equal(HistoryStore.MaxFileSizeBytes, new FileInfo(FilePath).Length);
        Assert.Equal(readings, await new HistoryStore(FilePath).LoadAsync());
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
    public async Task APrimaryThatCannotBeReadIsKeptNextToTheNewOne()
    {
        var latest = Reading(SampleTime.AddMinutes(1), 79);
        var backup = Reading(SampleTime, 80);
        await WriteReadingsAsync(BackupFilePath, [backup]);
        await WriteReadingsAsync(FilePath, [latest, backup]);
        await File.WriteAllTextAsync(KeptFilePath, "kept earlier");
        var unread = await File.ReadAllBytesAsync(FilePath);
        var healthyBackup = await File.ReadAllBytesAsync(BackupFilePath);
        SettingsStoreTests.SetReadPermission(FilePath, AccessControlType.Deny);
        var store = new HistoryStore(FilePath);
        Assert.Equal([backup], await store.LoadAsync());

        var next = Reading(SampleTime.AddMinutes(2), 78);
        await store.SaveAsync([next, backup]);

        var kept = FilePath + ".2.unread";
        SettingsStoreTests.SetReadPermission(kept, AccessControlType.Allow);
        Assert.Equal(unread, await File.ReadAllBytesAsync(kept));
        Assert.Equal("kept earlier", await File.ReadAllTextAsync(KeptFilePath));
        Assert.Equal(healthyBackup, await File.ReadAllBytesAsync(BackupFilePath));
        Assert.Equal([next, backup], await new HistoryStore(FilePath).LoadAsync());

        // Only one file is kept per failure, and the backups go on.
        await store.SaveAsync([next]);
        Assert.Equal([next, backup], await ReadReadingsAsync(BackupFilePath));
        Assert.Equal(4, Directory.EnumerateFiles(_directory).Count());

        await store.SaveAsync([]);
        Assert.Equal([FilePath], Directory.EnumerateFiles(_directory));
    }

    [Fact]
    public async Task APrimaryThatCanNeitherBeReadNorKeptIsNotReplaced()
    {
        var reading = Reading(SampleTime, 80);
        await WriteReadingsAsync(FilePath, [reading]);
        SettingsStoreTests.SetReadPermission(FilePath, AccessControlType.Deny);
        var store = new HistoryStore(FilePath);
        await store.LoadAsync();
        Directory.CreateDirectory(KeptFilePath);

        var next = Reading(SampleTime.AddMinutes(1), 79);
        await Assert.ThrowsAnyAsync<IOException>(() => store.SaveAsync([next]));

        SettingsStoreTests.SetReadPermission(FilePath, AccessControlType.Allow);
        Assert.Equal([reading], await ReadReadingsAsync(FilePath));
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.tmp"));

        await store.SaveAsync([next]);
        Assert.Equal([next, reading], await new HistoryStore(FilePath).LoadAsync());
    }

    [Fact]
    public async Task ABackupThatCannotBeReadIsKeptBeforeALaterSaveReplacesIt()
    {
        await WriteReadingsAsync(BackupFilePath, [Reading(SampleTime, 80)]);
        await File.WriteAllTextAsync(FilePath, "corrupt primary");
        var unread = await File.ReadAllBytesAsync(BackupFilePath);
        SettingsStoreTests.SetReadPermission(BackupFilePath, AccessControlType.Deny);
        var store = new HistoryStore(FilePath);
        Assert.Empty(await store.LoadAsync());

        await store.SaveAsync([Reading(SampleTime.AddMinutes(1), 79)]);
        await store.SaveAsync([Reading(SampleTime.AddMinutes(2), 78)]);

        var kept = BackupFilePath + ".unread";
        SettingsStoreTests.SetReadPermission(kept, AccessControlType.Allow);
        Assert.Equal(unread, await File.ReadAllBytesAsync(kept));
        Assert.Equal([Reading(SampleTime.AddMinutes(1), 79)], await ReadReadingsAsync(BackupFilePath));
    }

    [Fact]
    public async Task SavingGoesOnAfterOnlyTheBackupCouldBeMovedAside()
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(FilePath, "broken primary");
        await File.WriteAllTextAsync(BackupFilePath, "broken backup");
        var store = new HistoryStore(FilePath);
        await store.LoadAsync();
        var reading = Reading(SampleTime);
        using (HoldForReading(FilePath))
        {
            await Assert.ThrowsAnyAsync<IOException>(() => store.SaveAsync([reading]));
        }

        await store.SaveAsync([reading]);

        Assert.Equal("broken primary", await File.ReadAllTextAsync(KeptFilePath));
        Assert.Equal("broken backup", await File.ReadAllTextAsync(BackupFilePath + ".unread"));
        Assert.Equal([reading], await new HistoryStore(FilePath).LoadAsync());
    }

    [Fact]
    public async Task ADamagedFileThatIsGoneByNowDoesNotBlockSaving()
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(FilePath, "broken primary");
        var store = new HistoryStore(FilePath);
        await store.LoadAsync();
        File.Delete(FilePath);

        await store.SaveAsync([Reading(SampleTime)]);

        Assert.Equal([Reading(SampleTime)], await new HistoryStore(FilePath).LoadAsync());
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

        Assert.Equal("corrupt primary", await File.ReadAllTextAsync(KeptFilePath));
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
    public async Task AClearThatCannotReplaceThePrimaryDeletesNothing()
    {
        await WriteReadingsAsync(BackupFilePath, [Reading(SampleTime, 80)]);
        await WriteReadingsAsync(EarlierFilePath, [Reading(SampleTime, 81)]);
        await WriteReadingsAsync(EarlierFilePath + ".bak", [Reading(SampleTime, 82)]);
        await File.WriteAllTextAsync(FilePath, "corrupt primary");
        var store = new HistoryStore(FilePath);
        var visible = await store.LoadAsync();
        Assert.Equal(2, visible.Count);
        using (HoldForReading(FilePath))
        {
            Assert.NotNull(await Record.ExceptionAsync(() => store.SaveAsync([])));
        }

        Assert.Equal(4, Directory.EnumerateFiles(_directory).Count());
        Assert.Equal(visible, await new HistoryStore(FilePath).LoadAsync());
    }

    [Theory]
    [InlineData("readings.json.bak")]
    [InlineData("history.json")]
    [InlineData("history.json.bak")]
    [InlineData("readings.json.unread")]
    public async Task AClearThatCannotRemoveEveryFileChangesNothingAndCanBeRepeated(string heldFileName)
    {
        var store = new HistoryStore(FilePath);
        await store.SaveAsync([Reading(SampleTime, 80)]);
        await store.SaveAsync([Reading(SampleTime.AddMinutes(1), 79), Reading(SampleTime, 80)]);
        await WriteReadingsAsync(EarlierFilePath, [Reading(SampleTime.AddMinutes(-1), 81)]);
        await WriteReadingsAsync(EarlierFilePath + ".bak", [Reading(SampleTime.AddMinutes(-2), 82)]);
        await File.WriteAllTextAsync(KeptFilePath, "kept earlier");
        store = new HistoryStore(FilePath);
        var visible = await store.LoadAsync();
        Assert.Equal(3, visible.Count);
        var files = ReadAllFiles();

        using (HoldForReading(Path.Combine(_directory, heldFileName)))
        {
            Assert.NotNull(await Record.ExceptionAsync(() => store.SaveAsync([])));
            Assert.Equal(files, ReadAllFiles());

            await store.SaveAsync(visible);
        }

        Assert.Equal(visible, await ReadReadingsAsync(FilePath));
        await store.SaveAsync([]);
        Assert.Equal([FilePath], Directory.EnumerateFiles(_directory));
        Assert.Empty(await new HistoryStore(FilePath).LoadAsync());
    }

    [Fact]
    public async Task AFailedClearLeavesNoEmptyBackup()
    {
        var store = new HistoryStore(FilePath);
        await store.SaveAsync([Reading(SampleTime, 80)]);
        await store.SaveAsync([Reading(SampleTime.AddMinutes(1), 79), Reading(SampleTime, 80)]);
        var visible = await store.LoadAsync();
        using (HoldForReading(BackupFilePath))
        {
            Assert.NotNull(await Record.ExceptionAsync(() => store.SaveAsync([])));
        }

        await store.SaveAsync(visible);

        Assert.Equal(visible, await ReadReadingsAsync(BackupFilePath));
    }

    [Fact]
    public async Task AClearThatFailsAtTheFirstDeletionIsUndone()
    {
        var latest = Reading(SampleTime.AddMinutes(1), 79);
        await WriteReadingsAsync(FilePath, [latest]);
        await WriteReadingsAsync(EarlierFilePath, [Reading(SampleTime, 80)]);
        await WriteReadingsAsync(EarlierFilePath + ".bak", [Reading(SampleTime, 81)]);
        var files = ReadAllFiles();
        SetDeletable(EarlierFilePath + ".bak", false);
        var store = new HistoryStore(FilePath);
        var visible = await store.LoadAsync();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.SaveAsync([]));

        Assert.Equal(files, ReadAllFiles());
        SetDeletable(EarlierFilePath + ".bak", true);
        await store.SaveAsync(visible);
        Assert.Equal(visible, await new HistoryStore(FilePath).LoadAsync());
        await store.SaveAsync([]);
        Assert.Equal([FilePath], Directory.EnumerateFiles(_directory));
    }

    [Fact]
    public async Task AClearWaitsForAFileThatCannotBeDeletedForAMoment()
    {
        await WriteReadingsAsync(FilePath, [Reading(SampleTime)]);
        await File.WriteAllTextAsync(KeptFilePath, "kept earlier");
        SetDeletable(KeptFilePath, false);

        var clear = new HistoryStore(FilePath).SaveAsync([]);
        await Task.Delay(200);
        SetDeletable(KeptFilePath + ".cleared", true);
        await clear;

        Assert.Equal([FilePath], Directory.EnumerateFiles(_directory));
        Assert.Empty(await ReadReadingsAsync(FilePath));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(5)]
    public async Task AClearThatWasInterruptedBeforeTheEmptyFileIsUndoneByTheNextStart(int filesSetAside)
    {
        var latest = Reading(SampleTime.AddMinutes(1), 79);
        var older = Reading(SampleTime, 80);
        await WriteReadingsAsync(FilePath, [latest]);
        await WriteReadingsAsync(BackupFilePath, [older]);
        await File.WriteAllTextAsync(KeptFilePath, "kept earlier");
        await WriteReadingsAsync(EarlierFilePath, [older]);
        await WriteReadingsAsync(EarlierFilePath + ".bak", [older]);
        var files = ReadAllFiles();
        string[] paths = [FilePath, BackupFilePath, KeptFilePath, EarlierFilePath, EarlierFilePath + ".bak"];
        foreach (var path in paths.Take(filesSetAside))
        {
            File.Move(path, path + ".cleared");
        }

        Assert.Equal([latest, older], await new HistoryStore(FilePath).LoadAsync());
        Assert.Equal(files, ReadAllFiles());
    }

    [Fact]
    public async Task ReadingsThatComeBackOnlyAfterTheStartJoinTheNextSave()
    {
        var latest = Reading(SampleTime.AddMinutes(1), 79);
        var older = Reading(SampleTime, 80);
        await WriteReadingsAsync(FilePath + ".cleared", [latest]);
        await WriteReadingsAsync(BackupFilePath + ".cleared", [older]);
        var store = new HistoryStore(FilePath);
        var next = Reading(SampleTime.AddMinutes(2), 78);
        using (HoldForReading(FilePath + ".cleared"))
        {
            Assert.Equal([older], await store.LoadAsync());
            await Assert.ThrowsAnyAsync<IOException>(() => store.SaveAsync([next, older]));
        }

        await store.SaveAsync([next, older]);

        Assert.Equal([next, latest, older], await new HistoryStore(FilePath).LoadAsync());
    }

    [Fact]
    public async Task AnUndoneClearKeepsWhatAnEarlierReleaseHasRecordedSince()
    {
        var older = Reading(SampleTime, 80);
        var since = Reading(SampleTime.AddMinutes(2), 78);
        await WriteReadingsAsync(FilePath + ".cleared", [older]);
        await WriteReadingsAsync(EarlierFilePath + ".cleared", [older]);
        await WriteReadingsAsync(EarlierFilePath, [since]);

        Assert.Equal([since, older], await new HistoryStore(FilePath).LoadAsync());
        Assert.Equal([EarlierFilePath, FilePath], Directory.EnumerateFiles(_directory).Order());
    }

    [Fact]
    public async Task AClearThatWasInterruptedAfterTheEmptyFileNeverBringsReadingsBack()
    {
        var older = Reading(SampleTime, 80);
        await WriteReadingsAsync(FilePath, []);
        await WriteReadingsAsync(FilePath + ".cleared", [older]);
        await WriteReadingsAsync(EarlierFilePath + ".cleared", [older]);
        var store = new HistoryStore(FilePath);
        var next = Reading(SampleTime.AddMinutes(1), 79);
        using (HoldForReading(EarlierFilePath + ".cleared"))
        {
            Assert.Empty(await store.LoadAsync());
            await Assert.ThrowsAnyAsync<IOException>(() => store.SaveAsync([next]));
        }

        await store.SaveAsync([next]);

        Assert.Equal([next], await new HistoryStore(FilePath).LoadAsync());
        Assert.Equal([FilePath, BackupFilePath], Directory.EnumerateFiles(_directory).Order());
        Assert.Empty(await ReadReadingsAsync(BackupFilePath));
    }

    [Fact]
    public async Task AClearRemovesEveryFileOfThisAppAndNoOther()
    {
        string[] own =
        [
            "readings.json.bak", "readings.json.unread", "readings.json.2.unread", "readings.json.10.unread",
            "readings.json.bak.unread", "readings.json.bak.2.unread", "history.json", "history.json.bak",
            // A crash during a save leaves its temporary file.
            $"readings.json.{Guid.NewGuid():N}.tmp", $"history.json.{Guid.NewGuid():N}.tmp",
        ];
        string[] others =
        [
            "history.json.unread", "readings.json.1.unread", "readings.json.personal.unread", "readings.json.tmp", "settings.json",
        ];
        var store = new HistoryStore(FilePath);
        await store.SaveAsync([Reading(SampleTime)]);
        foreach (var name in own.Concat(others))
        {
            await File.WriteAllTextAsync(Path.Combine(_directory, name), name);
        }

        File.SetAttributes(BackupFilePath, FileAttributes.ReadOnly);

        await store.SaveAsync([]);

        Assert.Equal(others.Append("readings.json").Order(StringComparer.Ordinal),
            Directory.EnumerateFiles(_directory).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Empty(await ReadReadingsAsync(FilePath));
    }

    [Fact]
    public async Task AClearChangesNothingWhileAnotherProgramHoldsAFileSinceTheLoad()
    {
        var future = Reading(DateTimeOffset.UtcNow.AddDays(400));
        var latest = Reading(SampleTime.AddMinutes(1), 79);
        var older = Reading(SampleTime, 80);
        await WriteReadingsAsync(BackupFilePath, [latest]);
        await WriteReadingsAsync(FilePath, [future, latest]);
        await WriteReadingsAsync(EarlierFilePath, [older]);
        var store = new HistoryStore(FilePath);
        await using (Lock(EarlierFilePath))
        {
            Assert.Equal([latest], await store.LoadAsync());
            await Assert.ThrowsAnyAsync<IOException>(() => store.SaveAsync([]));
            // The app writes the visible readings back, and it may end before the other program lets go.
            await Record.ExceptionAsync(() => store.SaveAsync([latest]));
        }

        Assert.Equal([latest, older], await new HistoryStore(FilePath).LoadAsync());
        Assert.Equal([latest], await ReadReadingsAsync(BackupFilePath));

        await store.SaveAsync([latest]);
        Assert.Equal([future, latest, older], await ReadReadingsAsync(FilePath));

        await store.SaveAsync([]);
        Assert.Equal([FilePath], Directory.EnumerateFiles(_directory));
        Assert.Empty(await ReadReadingsAsync(FilePath));
    }

    [Fact]
    public async Task AFailedClearKeepsABackupThatWasLockedDuringTheLoad()
    {
        var older = Reading(SampleTime, 80);
        var latest = Reading(SampleTime.AddMinutes(1), 79);
        await WriteReadingsAsync(BackupFilePath, [latest]);
        await WriteReadingsAsync(EarlierFilePath, [older]);
        await File.WriteAllTextAsync(FilePath, "corrupt primary");
        var store = new HistoryStore(FilePath);
        await using (Lock(BackupFilePath))
        {
            Assert.Equal([older], await store.LoadAsync());
            await Assert.ThrowsAnyAsync<IOException>(() => store.SaveAsync([]));
        }

        Assert.Equal([latest, older], await new HistoryStore(FilePath).LoadAsync());

        // This clear fails as well, and the page has never shown the readings of the backup.
        using (HoldForReading(EarlierFilePath))
        {
            Assert.NotNull(await Record.ExceptionAsync(() => store.SaveAsync([])));
            await store.SaveAsync([older]);
        }

        Assert.Equal([latest, older], await ReadReadingsAsync(FilePath));
    }

    [Fact]
    public async Task AFailedClearKeepsAPrimaryThatCannotBeRead()
    {
        var older = Reading(SampleTime, 80);
        await WriteReadingsAsync(FilePath, [Reading(SampleTime.AddMinutes(1), 79)]);
        await WriteReadingsAsync(EarlierFilePath, [older]);
        var unread = await File.ReadAllBytesAsync(FilePath);
        SettingsStoreTests.SetReadPermission(FilePath, AccessControlType.Deny);
        var store = new HistoryStore(FilePath);
        Assert.Equal([older], await store.LoadAsync());
        using (HoldForReading(EarlierFilePath))
        {
            Assert.NotNull(await Record.ExceptionAsync(() => store.SaveAsync([])));
            await store.SaveAsync([older]);
        }

        SettingsStoreTests.SetReadPermission(KeptFilePath, AccessControlType.Allow);
        Assert.Equal(unread, await File.ReadAllBytesAsync(KeptFilePath));
        Assert.Equal([older], await ReadReadingsAsync(FilePath));

        await store.SaveAsync([]);
        Assert.Equal([FilePath], Directory.EnumerateFiles(_directory));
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

    private Dictionary<string, string> ReadAllFiles() =>
        Directory.EnumerateFiles(_directory).ToDictionary(path => path, File.ReadAllText);

    private static FileStream Lock(string path) => new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    /// <summary>What a backup or antivirus program does: the file can be read, but neither replaced nor deleted.</summary>
    private static FileStream HoldForReading(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read);

    /// <summary>A file that has to stay read-only can be renamed, but not deleted.</summary>
    private static void SetDeletable(string path, bool isDeletable)
    {
        if (!isDeletable)
        {
            File.SetAttributes(path, FileAttributes.ReadOnly);
        }

        var file = new FileInfo(path);
        var security = file.GetAccessControl();
        var denied = new FileSystemAccessRule(
            WindowsIdentity.GetCurrent().User!, FileSystemRights.WriteAttributes, AccessControlType.Deny);
        security.ModifyAccessRule(
            isDeletable ? AccessControlModification.Remove : AccessControlModification.Add, denied, out _);
        file.SetAccessControl(security);
    }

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
