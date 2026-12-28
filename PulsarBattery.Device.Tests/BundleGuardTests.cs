using System.Runtime.InteropServices;
using PulsarBattery.Services;

namespace PulsarBattery.Device.Tests;

public sealed class BundleGuardTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "PulsarBatteryBundleTests-" + Guid.NewGuid().ToString("N"));

    private string Root => Path.Combine(_directory, "PulsarBattery");
    private string OwnFolder => Path.Combine(Root, "own");

    public BundleGuardTests() => CreateExtraction("own");

    [Theory]
    [InlineData(@"C:\Temp\.net\PulsarBattery\k3J9\", @"C:\Downloads\PulsarBattery.exe", true)]
    [InlineData(@"C:\Temp\.net\PulsarBattery (1)\k3J9\", @"C:\Downloads\PulsarBattery (1).exe", true)]
    [InlineData(@"C:\Work\bin\Debug\", @"C:\Work\bin\Debug\PulsarBattery.exe", false)]
    [InlineData(@"C:\Work\PulsarBattery\bin\", @"C:\Work\PulsarBattery\bin\PulsarBattery.exe", false)]
    [InlineData(@"C:\Temp\.net\Other\k3J9\", @"C:\Downloads\PulsarBattery.exe", false)]
    [InlineData(@"C:\Temp\.net\PulsarBattery\k3J9\", null, false)]
    public void RecognizesTheFolderOfASingleFileBuild(string baseDirectory, string? processPath, bool expected) =>
        Assert.Equal(expected, BundleGuard.IsExtractionFolder(baseDirectory, processPath));

    [Fact]
    public void HeldFilesCannotBeDeletedButStillLoad()
    {
        var library = Path.Combine(OwnFolder, "library.dll");
        File.Copy(Path.Combine(Environment.SystemDirectory, "version.dll"), library);

        var handles = BundleGuard.HoldFiles(OwnFolder);
        try
        {
            Assert.Equal(3, handles.Count);
            Assert.ThrowsAny<IOException>(() => File.Delete(Path.Combine(OwnFolder, "sub", "b.txt")));
            Assert.ThrowsAny<IOException>(() => Directory.Delete(OwnFolder, recursive: true));
            Assert.Equal("b", File.ReadAllText(Path.Combine(OwnFolder, "sub", "b.txt")));
            NativeLibrary.Free(NativeLibrary.Load(library));
        }
        finally
        {
            handles.ForEach(handle => handle.Dispose());
        }
    }

    [Fact]
    public void DeletesOnlyUnusedFoldersOfOtherVersions()
    {
        var unused = CreateExtraction("unused");
        var beingExtracted = CreateExtraction("being-extracted", age: TimeSpan.FromMinutes(5));
        var open = CreateExtraction("open");
        var loaded = CreateExtraction("loaded");
        var library = Path.Combine(loaded, "library.dll");
        File.Copy(Path.Combine(Environment.SystemDirectory, "version.dll"), library);
        SetAge(loaded, TimeSpan.FromDays(1));

        var module = NativeLibrary.Load(library);
        try
        {
            using var reader = File.OpenRead(Path.Combine(open, "a.txt"));
            BundleGuard.DeleteUnusedExtractions(Root, OwnFolder, TimeSpan.FromHours(1));
        }
        finally
        {
            NativeLibrary.Free(module);
        }

        Assert.False(Directory.Exists(unused));
        AssertComplete(OwnFolder);
        AssertComplete(beingExtracted);
        AssertComplete(open);
        AssertComplete(loaded);
        Assert.Equal(4, Directory.GetFileSystemEntries(Root).Length);
    }

    [Fact]
    public void FinishesAnInterruptedDeletion()
    {
        var half = CreateExtraction("0123.old");
        File.Delete(Path.Combine(half, "a.txt"));
        SetAge(half, TimeSpan.FromDays(1));

        BundleGuard.DeleteUnusedExtractions(Root, OwnFolder, TimeSpan.FromHours(1));

        Assert.Equal(OwnFolder, Assert.Single(Directory.GetFileSystemEntries(Root)));
    }

    [Fact]
    public void NeverFollowsLinks()
    {
        var outside = Path.Combine(_directory, "outside");
        CreateFiles(outside);
        CreateJunction(Path.Combine(Root, "linked"), outside);
        SetAge(outside, TimeSpan.FromDays(1));

        BundleGuard.DeleteUnusedExtractions(Root, OwnFolder, TimeSpan.Zero);

        AssertComplete(outside);
        Assert.True(Directory.Exists(Path.Combine(Root, "linked")));
    }

    [Fact]
    public void DoesNothingBelowALinkedRoot()
    {
        var other = CreateExtraction("other");
        var linkedParent = Path.Combine(_directory, "link");
        CreateJunction(linkedParent, _directory);
        var linkedRoot = Path.Combine(linkedParent, "PulsarBattery");

        BundleGuard.DeleteUnusedExtractions(linkedRoot, Path.Combine(linkedRoot, "own"), TimeSpan.Zero);

        AssertComplete(other);
    }

    [Fact]
    public void DoesNothingWhenItsOwnFolderIsElsewhere()
    {
        var other = CreateExtraction("other");
        var redirected = Path.Combine(_directory, "redirected", "own");
        CreateFiles(redirected);

        BundleGuard.DeleteUnusedExtractions(Root, redirected, TimeSpan.Zero);

        AssertComplete(other);
        AssertComplete(OwnFolder);
    }

    private string CreateExtraction(string name, TimeSpan? age = null)
    {
        var folder = Path.Combine(Root, name);
        CreateFiles(folder);
        SetAge(folder, age ?? TimeSpan.FromDays(1));
        return folder;
    }

    private static void CreateFiles(string folder)
    {
        Directory.CreateDirectory(Path.Combine(folder, "sub"));
        File.WriteAllText(Path.Combine(folder, "a.txt"), "a");
        File.WriteAllText(Path.Combine(folder, "sub", "b.txt"), "b");
    }

    private static void SetAge(string folder, TimeSpan age) =>
        Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow - age);

    private static void AssertComplete(string folder)
    {
        Assert.True(File.Exists(Path.Combine(folder, "a.txt")), folder);
        Assert.True(File.Exists(Path.Combine(folder, "sub", "b.txt")), folder);
    }

    // Unlike symbolic links, junctions need no special rights.
    private static void CreateJunction(string link, string target)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "cmd.exe"), $"/c mklink /J \"{link}\" \"{target}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        })!;
        process.WaitForExit();
        Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0);
    }

    public void Dispose()
    {
        // Links first: a recursive deletion must not depend on how it treats them.
        foreach (var link in new[] { Path.Combine(Root, "linked"), Path.Combine(_directory, "link") })
        {
            if (Directory.Exists(link))
            {
                Directory.Delete(link);
            }
        }

        Directory.Delete(_directory, recursive: true);
    }
}
