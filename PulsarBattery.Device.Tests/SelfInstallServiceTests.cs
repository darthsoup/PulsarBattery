using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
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
        var renamedInstallation = Path.Combine(InstallDirectory, "PulsarBattery (1).exe");
        foreach (var path in new[] { renamedSource, renamedInstallation, InstalledExecutable })
        {
            File.WriteAllBytes(path, [1, 2, 3]);
        }

        // The test host is not called PulsarBattery.exe either, just like a renamed download.
        Assert.Equal(
            Path.Combine(SelfInstallService.GetInstallDirectory(), "PulsarBattery.exe"),
            SelfInstallService.GetInstalledExecutablePath());
        Assert.Equal(renamedSource, SelfInstallService.ValidateCleanupSourceExePath(renamedSource, InstalledExecutable, InstallDirectory));
        Assert.Null(SelfInstallService.ValidateCleanupSourceExePath(renamedSource, renamedInstallation, InstallDirectory));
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

        SelfInstallService.DeleteRetiredExecutables(InstallDirectory);
        Assert.Equal(2, Directory.GetFiles(InstallDirectory).Length);

        SelfInstallService.EndProcesses(outdated);
        Assert.True(running.WaitForExit(5000));
        Assert.False(sameNameElsewhere.HasExited);

        SelfInstallService.DeleteRetiredExecutables(InstallDirectory);
        Assert.Equal(installed, Assert.Single(Directory.GetFiles(InstallDirectory)));

        sameNameElsewhere.StandardInput.Close();
        Assert.True(sameNameElsewhere.WaitForExit(5000));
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
        File.WriteAllBytes(InstalledExecutable, [1]);
        File.WriteAllBytes(InstalledExecutable + ".0123.old", [2]);
        File.WriteAllBytes(Path.Combine(InstallDirectory, "notes.old"), [3]);

        SelfInstallService.DeleteRetiredExecutables(InstallDirectory);
        SelfInstallService.DeleteRetiredExecutables(Path.Combine(_directory, "missing"));

        Assert.Equal(["PulsarBattery.exe", "notes.old"], Directory.GetFiles(InstallDirectory).Select(Path.GetFileName).Order(StringComparer.Ordinal));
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
        return Process.Start(new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
        })!;
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
