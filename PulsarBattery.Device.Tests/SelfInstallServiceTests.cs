using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.AccessControl;
using System.Text;
using PulsarBattery.Services;

namespace PulsarBattery.Device.Tests;

public sealed class SelfInstallServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "PulsarBatteryInstallTests-" + Guid.NewGuid().ToString("N"));

    public SelfInstallServiceTests()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "installed"));
        Directory.CreateDirectory(Path.Combine(_directory, "download"));
    }

    private string InstallDirectory => Path.Combine(_directory, "installed");
    private string InstalledExecutable => Path.Combine(InstallDirectory, "PulsarBattery.exe");
    private string RenamedInstallation => Path.Combine(InstallDirectory, "PulsarBattery (1).exe");
    private string SourceExecutable => Path.Combine(_directory, "download", "PulsarBattery.exe");

    [Fact]
    public void CopyReplacesInstallationOnlyAfterCompleteFileIsReady()
    {
        byte[] source = [1, 2, 3, 4, 5];
        File.WriteAllBytes(SourceExecutable, source);
        File.WriteAllBytes(InstalledExecutable, [9, 8, 7]);

        SelfInstallService.CopyExecutableOnly(SourceExecutable, InstalledExecutable);

        Assert.Equal(source, File.ReadAllBytes(InstalledExecutable));
        Assert.Equal(source, File.ReadAllBytes(SourceExecutable));
        Assert.Empty(Directory.EnumerateFiles(InstallDirectory, "*.tmp"));
    }

    [Fact]
    public void MissingSourcePreservesPreviousInstallationAndCleansTemporaryFile()
    {
        byte[] previous = [9, 8, 7];
        File.WriteAllBytes(InstalledExecutable, previous);

        Assert.Throws<FileNotFoundException>(() => SelfInstallService.CopyExecutableOnly(SourceExecutable, InstalledExecutable));

        Assert.Equal(previous, File.ReadAllBytes(InstalledExecutable));
        Assert.Empty(Directory.EnumerateFiles(InstallDirectory, "*.tmp"));
    }

    [Fact]
    public void LockedDestinationPreservesPreviousInstallationAndCleansTemporaryFile()
    {
        byte[] previous = [9, 8, 7];
        File.WriteAllBytes(SourceExecutable, [1, 2, 3]);
        File.WriteAllBytes(InstalledExecutable, previous);

        using (File.Open(InstalledExecutable, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var exception = Record.Exception(() => SelfInstallService.CopyExecutableOnly(SourceExecutable, InstalledExecutable));
            Assert.True(exception is IOException or UnauthorizedAccessException, $"Expected a sharing/access failure, received: {exception}");
        }

        Assert.Equal(previous, File.ReadAllBytes(InstalledExecutable));
        Assert.Empty(Directory.EnumerateFiles(InstallDirectory, "*.tmp"));
    }

    [Fact]
    public void RenamedDownloadReplacesTheInstalledVersionAndIsCleanedUp()
    {
        var renamedSource = Path.Combine(_directory, "download", "PulsarBattery (1).exe");
        foreach (var path in new[] { renamedSource, RenamedInstallation, InstalledExecutable })
        {
            File.WriteAllBytes(path, [1, 2, 3]);
        }

        // The test host is not called PulsarBattery.exe either, just like a renamed download.
        Assert.Equal(
            Path.Combine(SelfInstallService.GetInstallDirectory(), "PulsarBattery.exe"),
            SelfInstallService.GetInstalledExecutablePath());
        Assert.Equal(renamedSource, SelfInstallService.ValidateCleanupSourceExePath(renamedSource, InstalledExecutable, InstallDirectory));
        Assert.Null(SelfInstallService.ValidateCleanupSourceExePath(renamedSource, RenamedInstallation, InstallDirectory));
    }

    [Fact]
    public void CleanupAcceptsOnlyIdenticalExternalExecutableFromInstalledProcess()
    {
        byte[] contents = [1, 2, 3, 4];
        File.WriteAllBytes(SourceExecutable, contents);
        File.WriteAllBytes(InstalledExecutable, contents);

        Assert.Equal(SourceExecutable, SelfInstallService.ValidateCleanupSourceExePath(SourceExecutable, InstalledExecutable, InstallDirectory));
        Assert.Null(SelfInstallService.ValidateCleanupSourceExePath(InstalledExecutable, InstalledExecutable, InstallDirectory));
        Assert.Null(SelfInstallService.ValidateCleanupSourceExePath(SourceExecutable, SourceExecutable, InstallDirectory));
        Assert.Null(SelfInstallService.ValidateCleanupSourceExePath("PulsarBattery.exe", InstalledExecutable, InstallDirectory));
    }

    [Fact]
    public void CleanupRejectsSameNameAndLengthWithDifferentContents()
    {
        File.WriteAllBytes(SourceExecutable, [1, 2, 3]);
        File.WriteAllBytes(InstalledExecutable, [3, 2, 1]);

        Assert.Null(SelfInstallService.ValidateCleanupSourceExePath(SourceExecutable, InstalledExecutable, InstallDirectory));
        Assert.True(File.Exists(SourceExecutable));
    }

    [Theory]
    [InlineData(new byte[] { 1, 2, 3, 4 }, false)]
    // Another download took the name while the cleanup waited for the old process.
    [InlineData(new byte[] { 4, 3, 2, 1 }, true)]
    public async Task CleanupChecksTheDownloadAgainAfterWaitingForIt(byte[] contentsAfterTheWait, bool survives)
    {
        File.WriteAllBytes(SourceExecutable, [1, 2, 3, 4]);
        var time = File.GetLastWriteTimeUtc(SourceExecutable);
        File.WriteAllBytes(InstalledExecutable, [1, 2, 3, 4]);
        Task cleanup;
        using (File.Open(SourceExecutable, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            cleanup = SelfInstallService.DeleteWhenUnlockedAsync(SourceExecutable, InstalledExecutable, InstallDirectory);
            Assert.False(cleanup.IsCompleted);
            File.WriteAllBytes(SourceExecutable, contentsAfterTheWait);
            File.SetLastWriteTimeUtc(SourceExecutable, time);
        }

        await cleanup.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(survives, File.Exists(SourceExecutable));
    }

    [Fact]
    public async Task CleanupReadsTheDownloadOnlyAfterTheOldProcessHasEnded()
    {
        var download = Path.Combine(_directory, "download", $"pb-test-{Guid.NewGuid():N}.exe");
        using var running = StartHarmlessProcess(download);
        File.Copy(download, InstalledExecutable);
        Task cleanup;
        // Nobody can read this file now, so a comparison would end the cleanup without deleting anything.
        using (File.Open(InstalledExecutable, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            cleanup = SelfInstallService.DeleteWhenUnlockedAsync(download, InstalledExecutable, InstallDirectory);
            Assert.False(cleanup.IsCompleted);
        }

        running.StandardInput.Close();
        await cleanup.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.False(File.Exists(download));
    }

    [Fact]
    public void ReplacesTheFileOfARunningCopyAndEndsOnlyThatCopy()
    {
        var installed = Path.Combine(InstallDirectory, $"pb-test-{Guid.NewGuid():N}.exe");
        var elsewhere = Path.Combine(_directory, "download", Path.GetFileName(installed));
        File.WriteAllBytes(SourceExecutable, [1, 2, 3]);
        using var running = StartHarmlessProcess(installed);
        using var sameNameElsewhere = StartHarmlessProcess(elsewhere);

        var outdated = SelfInstallService.FindProcesses(installed);
        Assert.Equal(running.Id, Assert.Single(outdated).Id);

        SelfInstallService.CopyExecutableOnly(SourceExecutable, installed);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(installed));
        Assert.False(running.HasExited);
        Assert.Empty(Directory.EnumerateFiles(InstallDirectory, "*.tmp"));

        SelfInstallService.DeleteRetiredExecutables(installed);
        Assert.Equal(2, Directory.GetFiles(InstallDirectory).Length);

        SelfInstallService.EndProcesses(outdated);
        Assert.True(running.WaitForExit(5000));
        Assert.False(sameNameElsewhere.HasExited);

        SelfInstallService.DeleteRetiredExecutables(installed);
        Assert.Equal(installed, Assert.Single(Directory.GetFiles(InstallDirectory)));

        sameNameElsewhere.StandardInput.Close();
        Assert.True(sameNameElsewhere.WaitForExit(5000));
    }

    [Fact]
    public void FindsAndRetiresOutdatedCopiesUnderAnyNameOnlyWithProof()
    {
        var name = $"pb-test-{Guid.NewGuid():N}";
        var startupPath = VersionedExecutable.Create(Path.Combine(InstallDirectory, $"any {name}.exe"), "PulsarBattery", "0.5.4");
        using var registered = Start(startupPath);
        using var renamed = Start(VersionedExecutable.Create(Path.Combine(_directory, "download", $"{name} (1).exe"), "PulsarBattery", "0.5.3"));
        using var newer = Start(VersionedExecutable.Create(Path.Combine(_directory, "download", $"{name} (2).exe"), "PulsarBattery", "0.6.0"));
        using var foreign = Start(VersionedExecutable.Create(Path.Combine(_directory, "download", $"{name} (3).exe"), "Something else", "0.5.3"));
        Process[] all = [registered, renamed, newer, foreign];
        try
        {
            Assert.Empty(SelfInstallService.FindOutdatedCopies(name, startupPath, new Version(0, 0, 0)));
            Assert.Equal(renamed.Id, Assert.Single(SelfInstallService.FindOutdatedCopies(name, startupPath: null, new Version(0, 6, 0))).Id);
            var outdated = SelfInstallService.FindOutdatedCopies(name, startupPath, new Version(0, 6, 0));
            Assert.Equal(new[] { registered.Id, renamed.Id }.Order(), outdated.Select(process => process.Id).Order());

            SelfInstallService.EndProcesses(outdated);

            Assert.True(registered.WaitForExit(5000));
            Assert.True(renamed.WaitForExit(5000));
            Assert.False(newer.HasExited);
            Assert.False(foreign.HasExited);
            SelfInstallService.RetireRenamedInstallation(startupPath, InstalledExecutable);
            Assert.False(File.Exists(startupPath));
        }
        finally
        {
            foreach (var process in all.Where(process => !process.HasExited))
            {
                process.StandardInput.Close();
                process.WaitForExit(5000);
            }
        }
    }

    [Theory]
    [InlineData("PulsarBattery", "0.5.4", true)]
    [InlineData("PulsarBattery", "0.6.0", false)]
    [InlineData("Something else", "0.5.4", false)]
    public void RecognizesARenamedInstallationByItsVersionResource(string product, string version, bool expected)
    {
        VersionedExecutable.Create(RenamedInstallation, product, version);

        Assert.Equal(expected, SelfInstallService.IsRenamedInstallation(RenamedInstallation, InstalledExecutable));
        Assert.Equal(expected, SelfInstallService.IsUpdate(RenamedInstallation, InstalledExecutable, new Version(0, 7, 0, 0)));
    }

    [Fact]
    public void OnlyAFileDirectlyInTheInstallFolderIsARenamedInstallation()
    {
        var nested = Directory.CreateDirectory(Path.Combine(InstallDirectory, "backup")).FullName;
        string[] others =
        [
            VersionedExecutable.Create(SourceExecutable, "PulsarBattery", "0.5.4"),
            VersionedExecutable.Create(Path.Combine(nested, "PulsarBattery (1).exe"), "PulsarBattery", "0.5.4"),
            VersionedExecutable.Create(InstalledExecutable, "PulsarBattery", "0.5.4"),
            RenamedInstallation,
            "PulsarBattery (1).exe",
            Path.GetPathRoot(InstallDirectory)!,
        ];

        Assert.All(others, path => Assert.False(SelfInstallService.IsRenamedInstallation(path, InstalledExecutable)));
        Assert.False(SelfInstallService.IsRenamedInstallation(null, InstalledExecutable));
    }

    [Theory]
    [InlineData("0.6.0", "0.6.0.0", false, false)]
    [InlineData("0.6.0", "0.7.0.0", true, false)]
    [InlineData("0.7.0", "0.6.0.0", false, true)]
    [InlineData("0.10.0", "0.9.0.0", false, true)]
    [InlineData("0.6.0", "0.0.0.0", false, true)]
    [InlineData("0.0.0", "0.0.0.0", false, false)]
    [InlineData("0.0.0", "0.6.0.0", true, false)]
    public void OnlyTheSameOrANewerVersionReplacesTheInstalledOne(string installed, string own, bool isUpdate, bool isDowngrade)
    {
        VersionedExecutable.Create(InstalledExecutable, "Pulsar Battery", installed);

        Assert.Equal(isUpdate, SelfInstallService.IsUpdate(InstalledExecutable, InstalledExecutable, new Version(own)));
        // Also without a startup entry: the installed version is there, Windows just does not start it.
        Assert.False(SelfInstallService.IsUpdate(null, InstalledExecutable, new Version(own)));
        var reason = SelfInstallService.DescribeDowngrade(null, InstalledExecutable, new Version(own));
        Assert.Equal(isDowngrade, reason is not null);
        Assert.Equal(reason, SelfInstallService.DescribeDowngrade(null, InstalledExecutable, new Version(own), includeBlocked: false));
        if (isDowngrade)
        {
            Assert.StartsWith($"Version {installed} is installed, and this copy is the older version {new Version(own).ToString(3)}.", reason);
            // The user has to find the file in a hidden folder.
            Assert.EndsWith(InstalledExecutable, reason);
        }
    }

    [Fact]
    public void TheNewestInstalledVersionDecidesNextToARenamedOne()
    {
        VersionedExecutable.Create(RenamedInstallation, "PulsarBattery", "0.5.4");
        Assert.EndsWith(RenamedInstallation, SelfInstallService.DescribeDowngrade(RenamedInstallation, InstalledExecutable, new Version(0, 0, 0)));

        VersionedExecutable.Create(InstalledExecutable, "Pulsar Battery", "0.8.0");

        Assert.False(SelfInstallService.IsUpdate(RenamedInstallation, InstalledExecutable, new Version(0, 7, 0)));
        var reason = SelfInstallService.DescribeDowngrade(RenamedInstallation, InstalledExecutable, new Version(0, 7, 0));
        Assert.Contains("0.8.0", reason);
        Assert.EndsWith(InstalledExecutable, reason);
        Assert.True(SelfInstallService.IsUpdate(RenamedInstallation, InstalledExecutable, new Version(0, 9, 0)));
    }

    [Fact]
    public void UpdateIsOfferedAgainWhileWindowsStillStartsTheOldFile()
    {
        // An attempt that failed after the copy leaves the new file behind and restores the startup entry.
        VersionedExecutable.Create(RenamedInstallation, "PulsarBattery", "0.5.4");
        VersionedExecutable.Create(InstalledExecutable, "Pulsar Battery", "0.6.0");
        var own = new Version(0, 6, 0, 0);

        Assert.True(SelfInstallService.IsUpdate(RenamedInstallation, InstalledExecutable, own));
        Assert.Null(SelfInstallService.DescribeDowngrade(RenamedInstallation, InstalledExecutable, own));
        Assert.False(SelfInstallService.IsUpdate(InstalledExecutable, InstalledExecutable, own));
    }

    [Fact]
    public void MissingInstallationIsNeitherUpdatedNorProtected()
    {
        Assert.False(SelfInstallService.IsUpdate(InstalledExecutable, InstalledExecutable, new Version(0, 6, 0)));
        Assert.False(SelfInstallService.IsUpdate(RenamedInstallation, InstalledExecutable, new Version(0, 6, 0)));
        Assert.Null(SelfInstallService.DescribeDowngrade(RenamedInstallation, InstalledExecutable, new Version(0, 0, 0)));
    }

    [Theory]
    [InlineData(false, FileAccess.Read, FileShare.None)]
    [InlineData(false, FileAccess.Write, FileShare.ReadWrite)]
    [InlineData(true, FileAccess.Read, FileShare.None)]
    public void AFileInUseIsNotReplacedBecauseItsVersionIsUnknown(bool isRenamed, FileAccess access, FileShare share)
    {
        var path = VersionedExecutable.Create(isRenamed ? RenamedInstallation : InstalledExecutable, "PulsarBattery", "0.5.4");
        var own = new Version(0, 6, 0);
        Assert.Null(SelfInstallService.DescribeDowngrade(path, InstalledExecutable, own));

        using (File.Open(path, FileMode.Open, access, share))
        {
            AssertBlocked(path, own);
        }

        Assert.True(SelfInstallService.IsUpdate(path, InstalledExecutable, own));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFileWithoutReadPermissionIsNotReplacedBecauseItsVersionIsUnknown(bool isRenamed)
    {
        var path = VersionedExecutable.Create(isRenamed ? RenamedInstallation : InstalledExecutable, "PulsarBattery", "0.5.4");
        SettingsStoreTests.SetReadPermission(path, AccessControlType.Deny);

        AssertBlocked(path, new Version(0, 6, 0));
    }

    private void AssertBlocked(string path, Version own)
    {
        var reason = SelfInstallService.DescribeDowngrade(path, InstalledExecutable, own);
        Assert.StartsWith("Windows blocked access", reason);
        Assert.EndsWith(path, reason);
        // The settings page would show the reason below the title "A newer version is installed".
        Assert.Null(SelfInstallService.DescribeDowngrade(path, InstalledExecutable, own, includeBlocked: false));
        Assert.False(SelfInstallService.IsUpdate(path, InstalledExecutable, own));
    }

    [Fact]
    public void ADamagedInstallationCanBeRepaired()
    {
        File.WriteAllBytes(InstalledExecutable, [1, 2, 3]);

        Assert.Null(SelfInstallService.DescribeDowngrade(InstalledExecutable, InstalledExecutable, new Version(0, 6, 0)));
        Assert.True(SelfInstallService.IsUpdate(InstalledExecutable, InstalledExecutable, new Version(0, 6, 0)));
    }

    [Fact]
    public void RenamedInstallationIsGoneAfterTheNextStart()
    {
        var foreign = VersionedExecutable.Create(Path.Combine(InstallDirectory, "Utility.exe"), "Something else", "0.5.4");
        var download = VersionedExecutable.Create(SourceExecutable, "PulsarBattery", "0.5.4");
        VersionedExecutable.Create(RenamedInstallation, "PulsarBattery", "0.5.4");
        File.WriteAllBytes(InstalledExecutable, [1]);

        foreach (var startupPath in new[] { foreign, download, InstalledExecutable, null, RenamedInstallation })
        {
            Assert.True(File.Exists(RenamedInstallation));
            SelfInstallService.RetireRenamedInstallation(startupPath, InstalledExecutable);
        }

        SelfInstallService.DeleteRetiredExecutables(InstalledExecutable);

        Assert.Equal(["PulsarBattery.exe", "Utility.exe"], Directory.GetFiles(InstallDirectory).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.True(File.Exists(download));
    }

    [Theory]
    [InlineData("PulsarBattery", "0.4.0", "0.6.0", true)]
    [InlineData("PulsarBattery", "0.5.3", "0.6.0", true)]
    [InlineData("PulsarBattery", "0.5.4", "0.5.5", true)]
    // A local build must not end the release the user works with.
    [InlineData("PulsarBattery", "0.5.3", "0.0.0", false)]
    // Everything newer answers the exit request, and local builds are nobody's old copy.
    [InlineData("PulsarBattery", "0.5.5", "0.6.0", false)]
    [InlineData("PulsarBattery", "0.0.0", "0.6.0", false)]
    [InlineData("PulsarBattery", "1.0.0", "1.1.0", false)]
    [InlineData("Something else", "0.5.3", "0.6.0", false)]
    [InlineData(null, "0.5.3", "0.6.0", false)]
    public void OnlyANewerReleaseEndsACopyWithoutHandover(string? product, string version, string own, bool expected) =>
        Assert.Equal(expected, SelfInstallService.IsOutdatedCopy(product, new Version(version), new Version(own)));

    [Fact]
    public void RetiredExecutableCleanupKeepsEverythingElse()
    {
        var id = Guid.NewGuid().ToString("N");
        string[] others =
        [
            "PulsarBattery (1).exe." + id + ".old",
            "PulsarBattery.exe",
            "PulsarBattery.exe." + id + ".old.old",
            "PulsarBattery.exe." + id + ".tmp",
            "PulsarBattery.exe." + id[1..] + ".old",
            "PulsarBattery.exe. " + id + " .old",
            "PulsarBattery.exe." + id[1..] + "g.old",
            "PulsarBattery.exe.old",
            "PulsarBattery.exe.preupdate.old",
            "Utility.exe." + id + ".old",
            "notes.old",
        ];
        foreach (var name in others.Append($"PulsarBattery.exe.{id}.old"))
        {
            File.WriteAllBytes(Path.Combine(InstallDirectory, name), [1]);
        }

        SelfInstallService.DeleteRetiredExecutables(InstalledExecutable);
        SelfInstallService.DeleteRetiredExecutables(Path.Combine(_directory, "missing", "PulsarBattery.exe"));

        Assert.Equal(others.Order(StringComparer.Ordinal), Directory.GetFiles(InstallDirectory).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void FailuresReachTheUserWithoutExceptionText()
    {
        const string technical = "0x80070005 at PulsarBattery.exe";
        Exception[] failures =
        [
            new IOException(technical),
            new IOException(technical, unchecked((int)0x80070070)),
            new UnauthorizedAccessException(technical),
            new Win32Exception(5, technical),
            new InvalidOperationException(technical),
        ];

        var messages = failures.Select(SelfInstallService.DescribeFailure).ToArray();

        Assert.All(messages, message => Assert.DoesNotContain(technical, message));
        Assert.Contains("free space", messages[1]);
        Assert.Contains("antivirus", messages[3]);
    }

    [Fact]
    public void ShortcutLeadsToTheAppInAFolderOutsideTheAnsiCodePage()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_directory, "Пользователь")).FullName;
        var target = Path.Combine(folder, "PulsarBattery.exe");
        var shortcut = Path.Combine(folder, "Pulsar Battery.lnk");
        File.WriteAllBytes(target, [1]);
        File.WriteAllBytes(shortcut, [9, 8, 7]);

        SelfInstallService.CreateShortcut(shortcut, target);

        var link = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"))!)!;
        ((IPersistFile)link).Load(shortcut, 0);
        var path = new StringBuilder(260);
        ((IShellLinkPath)link).GetPath(path, path.Capacity, 0, 0);
        Assert.Equal(target, path.ToString());

        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
        string? appId = shell.NameSpace(folder).ParseName(Path.GetFileName(shortcut)).ExtendedProperty("System.AppUserModel.ID");
        Assert.Equal(SelfInstallService.AppUserModelId, appId);
    }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkPath
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int length, nint findData, int flags);
    }

    // sort.exe waits for its input, needs no window and ends with the test at the latest.
    private static Process StartHarmlessProcess(string path)
    {
        File.Copy(Path.Combine(Environment.SystemDirectory, "sort.exe"), path);
        return Start(path);
    }

    private static Process Start(string path) => Process.Start(new ProcessStartInfo(path)
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardInput = true,
    })!;

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
