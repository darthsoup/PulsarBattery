using System.Security.AccessControl;
using System.Security.Principal;
using PulsarBattery.Services;

namespace PulsarBattery.Device.Tests;

public sealed class SettingsStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "PulsarBatterySettingsTests-" + Guid.NewGuid().ToString("N"));

    private string FilePath => Path.Combine(_directory, "settings.json");
    private string BackupFilePath => FilePath + ".bak";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AudioOutputPreferenceSurvivesReloadWhileSoundIsDisabled(bool allDevices)
    {
        var settings = new AppSettings
        {
            EnableBeeps = false,
            PlayAlarmOnAllAudioDevices = allDevices,
        };
        await new SettingsStore(FilePath).SaveAsync(settings);

        Assert.Equal(settings, await new SettingsStore(FilePath).TryLoadAsync());
    }

    [Fact]
    public async Task OlderSettingsKeepAlarmOnTheDefaultOutput()
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(FilePath,
            """{"EnableBeeps":true,"LowBatterySoundPath":"C:\\Sounds\\battery.wav"}""");

        var settings = Assert.IsType<AppSettings>(await new SettingsStore(FilePath).TryLoadAsync());

        Assert.False(settings.PlayAlarmOnAllAudioDevices);
        Assert.True(settings.EnableBeeps);
        Assert.Equal(@"C:\Sounds\battery.wav", settings.LowBatterySoundPath);
    }

    [Fact]
    public async Task AClosedNoticeStaysClosedForAMouseWithAnEarlierSpelling()
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(FilePath, """{"UntestedNoticeClosedFor":"X2 CrazyLight Medium(White)"}""");

        var settings = Assert.IsType<AppSettings>(await new SettingsStore(FilePath).TryLoadAsync());

        Assert.Equal("X2 CrazyLight Medium (White)", settings.UntestedNoticeClosedFor);
    }

    [Fact]
    public async Task WindowPlacementSurvivesReload()
    {
        var settings = new AppSettings { Window = new WindowPlacement(-1500, 40, 1680, 1200, IsMaximized: true, Dpi: 144) };
        await new SettingsStore(FilePath).SaveAsync(settings);

        Assert.Equal(settings, await new SettingsStore(FilePath).TryLoadAsync());
    }

    [Fact]
    public async Task PartialWindowPlacementIsReadAtNormalScale()
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(FilePath, """{"Window":{"X":5,"Y":6,"Width":900,"Height":700}}""");

        var settings = Assert.IsType<AppSettings>(await new SettingsStore(FilePath).TryLoadAsync());

        Assert.Equal(new WindowPlacement(5, 6, 900, 700, IsMaximized: false, Dpi: 96), settings.Window);
    }

    [Fact]
    public async Task SavesSanitizedSettingsAndReplacesExistingFile()
    {
        var store = new SettingsStore(FilePath);
        await store.SaveAsync(new AppSettings { Language = "en-US" });

        var settings = new AppSettings
        {
            PollIntervalMinutes = double.NaN,
            LogIntervalMinutes = double.PositiveInfinity,
            AlertCooldownMinutes = double.NegativeInfinity,
            AlertThresholdUnlockedPercent = -10,
            Language = "de-DE",
            EnableBeeps = false,
        };
        await store.SaveAsync(settings);

        Assert.Equal(AppSettings.Sanitize(settings), await store.TryLoadAsync());
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.tmp"));
    }

    [Fact]
    public async Task LoadedValuesAreSanitizedBeforeTheyReachCallers()
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(FilePath,
            """{"PollIntervalMinutes":-10,"LogIntervalMinutes":900,"Language":"DE-de"}""");

        var settings = Assert.IsType<AppSettings>(await new SettingsStore(FilePath).TryLoadAsync());

        Assert.Equal(1, settings.PollIntervalMinutes);
        Assert.Equal(240, settings.LogIntervalMinutes);
        Assert.Equal("de-DE", settings.Language);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"PollIntervalMinutes\":\"invalid\"}")]
    public async Task MalformedSettingsFallBackWithoutOverwritingTheOriginal(string json)
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(FilePath, json);

        Assert.Null(await new SettingsStore(FilePath).TryLoadAsync());
        Assert.Equal(json, await File.ReadAllTextAsync(FilePath));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{\"PollIntervalMinutes\":\"invalid\",\"AlertThresholdUnlockedPercent\":25}")]
    public async Task FirstSaveAfterAMalformedLoadKeepsTheOriginalAsBackup(string json)
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(FilePath, json);
        var store = new SettingsStore(FilePath);
        Assert.Null(await store.TryLoadAsync());

        await store.SaveAsync(new AppSettings { Language = "de-DE" });
        await store.SaveAsync(new AppSettings { Language = "en-US" });

        Assert.Equal(json, await File.ReadAllTextAsync(BackupFilePath));
        Assert.Equal("en-US", (await new SettingsStore(FilePath).TryLoadAsync())?.Language);
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.tmp"));
    }

    [Fact]
    public async Task ABrieflyLockedFileLoadsItsRealValues()
    {
        var settings = new AppSettings { AlertThresholdUnlockedPercent = 25, Language = "de-DE" };
        await new SettingsStore(FilePath).SaveAsync(settings);
        var held = new FileStream(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var load = new SettingsStore(FilePath).TryLoadAsync();
        await Task.Delay(1000);
        await held.DisposeAsync();

        Assert.Equal(settings, await load);
    }

    [Fact]
    public async Task SettingsThatStayLockedDuringTheLoadSurviveAsBackup()
    {
        var settings = new AppSettings { AlertThresholdUnlockedPercent = 25 };
        await new SettingsStore(FilePath).SaveAsync(settings);
        var store = new SettingsStore(FilePath);
        await using (new FileStream(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Null(await store.TryLoadAsync());
        }

        await store.SaveAsync(new AppSettings());

        Assert.Equal(settings, await new SettingsStore(BackupFilePath).TryLoadAsync());
    }

    [Fact]
    public async Task SettingsWithoutReadPermissionAreKeptAndDoNotSpoilTheNextStart()
    {
        await new SettingsStore(FilePath).SaveAsync(new AppSettings { AlertThresholdUnlockedPercent = 25 });
        SetReadPermission(FilePath, AccessControlType.Deny);
        var firstStart = new SettingsStore(FilePath);
        Assert.Null(await firstStart.TryLoadAsync());
        await firstStart.SaveAsync(new AppSettings { AlertThresholdUnlockedPercent = 10 });

        var secondStart = new SettingsStore(FilePath);
        Assert.Equal(10, (await secondStart.TryLoadAsync())?.AlertThresholdUnlockedPercent);
        await secondStart.SaveAsync(new AppSettings { AlertThresholdUnlockedPercent = 15 });

        SetReadPermission(BackupFilePath, AccessControlType.Allow);
        Assert.Equal(25, (await new SettingsStore(BackupFilePath).TryLoadAsync())?.AlertThresholdUnlockedPercent);
        Assert.Equal(15, (await new SettingsStore(FilePath).TryLoadAsync())?.AlertThresholdUnlockedPercent);
    }

    [Fact]
    public async Task ABackupThatCannotBeReplacedDoesNotBlockSaving()
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(FilePath, "{");
        await File.WriteAllTextAsync(BackupFilePath, "older backup");
        File.SetAttributes(BackupFilePath, FileAttributes.ReadOnly);
        var store = new SettingsStore(FilePath);
        Assert.Null(await store.TryLoadAsync());

        await store.SaveAsync(new AppSettings { Language = "de-DE" });

        File.SetAttributes(BackupFilePath, FileAttributes.Normal);
        Assert.Equal("de-DE", (await new SettingsStore(FilePath).TryLoadAsync())?.Language);
        Assert.Equal("older backup", await File.ReadAllTextAsync(BackupFilePath));
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.tmp"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HealthyOrMissingSettingsNeedNoBackup(bool exists)
    {
        if (exists)
        {
            await new SettingsStore(FilePath).SaveAsync(new AppSettings { Language = "de-DE" });
        }

        var store = new SettingsStore(FilePath);
        await store.TryLoadAsync();
        await store.SaveAsync(new AppSettings { Language = "en-US" });

        Assert.False(File.Exists(BackupFilePath));
    }

    [Fact]
    public async Task CanceledSavePreservesExistingSettings()
    {
        var store = new SettingsStore(FilePath);
        var original = new AppSettings { Language = "de-DE" };
        await store.SaveAsync(original);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => store.SaveAsync(new AppSettings { Language = "en-US" }, cancellation.Token));

        Assert.Equal(original, await store.TryLoadAsync());
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.tmp"));
    }

    [Fact]
    public async Task CanceledLoadPropagatesCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new SettingsStore(FilePath).TryLoadAsync(cancellation.Token));
    }

    [Fact]
    public async Task FailedReplacementCleansUpTemporaryFile()
    {
        Directory.CreateDirectory(FilePath);

        var exception = await Record.ExceptionAsync(
            () => new SettingsStore(FilePath).SaveAsync(new AppSettings()));

        Assert.True(exception is IOException or UnauthorizedAccessException);
        Assert.True(Directory.Exists(FilePath));
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.tmp"));
    }

    [Fact]
    public async Task ReadersSeeCompleteSettingsWhileOtherStoresReplaceTheFile()
    {
        var initial = new AppSettings { PollIntervalMinutes = 1 };
        await new SettingsStore(FilePath).SaveAsync(initial);
        var candidates = Enumerable.Range(1, 12)
            .Select(value => initial with { PollIntervalMinutes = value })
            .ToArray();

        var write = Task.WhenAll(candidates.Select(settings =>
            new SettingsStore(FilePath).SaveAsync(settings)));
        var reads = Task.WhenAll(Enumerable.Range(0, 24)
            .Select(_ => new SettingsStore(FilePath).TryLoadAsync()));
        await Task.WhenAll(write, reads);

        foreach (var settings in await reads)
        {
            Assert.Contains(settings, candidates);
        }
    }

    [Fact]
    public async Task IndependentWritersUseSeparateTemporaryFiles()
    {
        var candidates = Enumerable.Range(1, 12)
            .Select(value => new AppSettings { PollIntervalMinutes = value })
            .ToArray();

        await Task.WhenAll(candidates.Select(settings =>
            new SettingsStore(FilePath).SaveAsync(settings)));

        var saved = await new SettingsStore(FilePath).TryLoadAsync();
        Assert.Contains(saved, candidates);
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.tmp"));
    }

    internal static void SetReadPermission(string path, AccessControlType type)
    {
        var file = new FileInfo(path);
        var security = file.GetAccessControl();
        var user = WindowsIdentity.GetCurrent().User!;
        security.RemoveAccessRuleAll(new FileSystemAccessRule(user, FileSystemRights.ReadData, AccessControlType.Deny));
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.ReadData, type));
        file.SetAccessControl(security);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
