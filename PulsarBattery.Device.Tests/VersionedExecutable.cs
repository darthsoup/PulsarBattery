using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace PulsarBattery.Device.Tests;

/// <summary>A copy of sort.exe that claims to be any product: it waits for its input and needs no window.</summary>
internal static class VersionedExecutable
{
    private const int VersionResource = 16;
    private const ushort EnglishUnitedStates = 0x0409;

    public static string Create(string path, string product, string version)
    {
        File.Copy(Path.Combine(Environment.SystemDirectory, "sort.exe"), path);
        var parts = Version.Parse(version);
        var resource = Block("VS_VERSION_INFO", isText: false, FixedFileInfo(parts),
            Block("StringFileInfo", isText: true, [],
                Block("040904B0", isText: true, [],
                    // FileVersionInfo ignores a language without this text.
                    Block("FileVersion", isText: true, Encoding.Unicode.GetBytes(version + "\0")),
                    Block("ProductName", isText: true, Encoding.Unicode.GetBytes(product + "\0")))));

        var update = BeginUpdateResource(path, deleteExistingResources: true);
        if (update == 0 ||
            !UpdateResource(update, VersionResource, 1, EnglishUnitedStates, resource, resource.Length) ||
            !EndUpdateResource(update, discard: false))
        {
            throw new Win32Exception();
        }

        return path;
    }

    /// <summary>VS_FIXEDFILEINFO: 13 values, of which only the signature and the file version matter here.</summary>
    private static byte[] FixedFileInfo(Version version)
    {
        var info = new int[13];
        info[0] = unchecked((int)0xFEEF04BD);
        info[1] = 0x00010000;
        info[2] = (version.Major << 16) | version.Minor;
        info[3] = version.Build << 16;
        return MemoryMarshal.AsBytes<int>(info).ToArray();
    }

    /// <summary>Total length, value length, type and key; then the value and each child start on a multiple of 4.</summary>
    private static byte[] Block(string key, bool isText, byte[] value, params byte[][] children)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((ushort)0);
        writer.Write((ushort)(isText ? value.Length / 2 : value.Length));
        writer.Write((ushort)(isText ? 1 : 0));
        writer.Write(Encoding.Unicode.GetBytes(key + "\0"));
        foreach (var part in children.Prepend(value))
        {
            writer.Write(new byte[(4 - stream.Length % 4) % 4]);
            writer.Write(part);
        }

        var block = stream.ToArray();
        BitConverter.TryWriteBytes(block, (ushort)block.Length);
        return block;
    }

    [DllImport("kernel32.dll", EntryPoint = "BeginUpdateResourceW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint BeginUpdateResource(string fileName, bool deleteExistingResources);

    [DllImport("kernel32.dll", EntryPoint = "UpdateResourceW", SetLastError = true)]
    private static extern bool UpdateResource(nint update, nint type, nint name, ushort language, byte[] data, int size);

    [DllImport("kernel32.dll", EntryPoint = "EndUpdateResourceW", SetLastError = true)]
    private static extern bool EndUpdateResource(nint update, bool discard);
}
