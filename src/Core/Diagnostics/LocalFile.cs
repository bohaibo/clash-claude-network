using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

using NetworkManager.Core.Maintenance;
namespace NetworkManager.Core.Diagnostics;

internal record Fingerprint(string Name, long Length, long Time, uint Volume, ulong Id, string Hash);
internal static class LocalFile
{
    [StructLayout(LayoutKind.Sequential)]
    struct Info
    {
        internal uint Attributes, CreatedLow, CreatedHigh, AccessLow, AccessHigh, WriteLow, WriteHigh, Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle file, out Info info);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint length, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, ref int disposition, uint size);

    static Info Inspect(SafeFileHandle file, string path)
    {
        Need(GetFileInformationByHandle(file, out var info) && info.Links == 1 && (info.Attributes & 0x410) == 0, "文件类型不安全");
        var name = new StringBuilder(32768);
        uint n = GetFinalPathNameByHandle(file, name, (uint)name.Capacity, 0);
        Need(n > 0 && n < name.Capacity && Files.Names.Equals(name.ToString(), @"\\?\" + Path.GetFullPath(path)), "路径已重定向");
        return info;
    }
    static FileStream Open(string path, bool append = false, bool remove = false, bool shareWrite = false)
    {
        var handle = CreateFile(path, append ? 0xc0000000u : remove ? 0x80010000u : 0x80000000u, shareWrite ? 3u : 1u, 0, append ? 4u : 3u, 0x00200000, 0);
        try
        {
            if (handle.IsInvalid) throw new IOException("文件不可用", Marshal.GetHRForLastWin32Error());
            Inspect(handle, path);
            return new FileStream(handle, append ? FileAccess.ReadWrite : FileAccess.Read);
        }
        catch { handle.Dispose(); throw; }
    }
    internal static FileStream Append(string path)
    {
        FileStream? stream = null;
        AtomicReplacement.Retry(() => stream = Open(path, true));
        stream!.Seek(0, SeekOrigin.End);
        return stream;
    }
    internal static byte[] ReadLines(string path, ref long offset, ref (uint, uint, uint) identity, out bool reset)
    {
        using var file = Open(path, shareWrite: true);
        var info = Inspect(file.SafeFileHandle, path);
        var key = (info.Volume, info.IndexHigh, info.IndexLow);
        long length = file.Length;
        const int limit = 3200000;
        reset = key != identity || length < offset || length - offset > limit;
        long start = reset ? Math.Max(0, length - limit) : offset;
        file.Position = start;
        var bytes = new byte[length - start];
        file.ReadExactly(bytes);
        int end = Array.LastIndexOf(bytes, (byte)'\n') + 1;
        identity = key;
        offset = start + end;
        return bytes[..end];
    }
    internal static byte[] Read(string path, int limit, bool tail = false)
    {
        using var file = Open(path, shareWrite: true);
        Need(tail || file.Length <= limit);
        var bytes = new byte[Math.Min(file.Length, limit)];
        if (tail) file.Seek(-bytes.Length, SeekOrigin.End);
        file.ReadExactly(bytes);
        return bytes;
    }
    static Fingerprint Capture(FileStream file, string path, string name)
    {
        var info = Inspect(file.SafeFileHandle, path);
        string hash = Convert.ToHexStringLower(SHA256.HashData(file));
        var last = Inspect(file.SafeFileHandle, path);
        // Reading bytes can update last access time on Windows.
        info.AccessLow = last.AccessLow;
        info.AccessHigh = last.AccessHigh;
        Need(info.Equals(last));
        return new(name, file.Length, ((long)info.WriteHigh << 32) | info.WriteLow, info.Volume,
            ((ulong)info.IndexHigh << 32) | info.IndexLow, hash);
    }
    internal static Fingerprint Stamp(string root, string name)
    {
        var path = Files.Child(root, name);
        using var f = Open(path);
        return Capture(f, path, name);
    }
    // Mark the verified file itself for deletion, never a path reopened after hashing.
    internal static void Remove(string root, Fingerprint expected)
    {
        var path = Files.Child(root, expected.Name);
        using var f = Open(path, remove: true);
        Need(Capture(f, path, expected.Name) == expected);
        int delete = 1;
        if (!SetFileInformationByHandle(f.SafeFileHandle, 4, ref delete, 4)) throw new IOException("文件无法清理");
    }
    internal static bool Regular(string path)
    {
        using var f = Open(path);
        return true;
    }
}
