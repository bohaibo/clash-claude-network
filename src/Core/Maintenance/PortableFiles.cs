using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Maintenance;

// Used by a detached worker after the desktop exits. No input-controlled destinations.
public sealed class PortableFiles : ISlots
{
    readonly string home;
    readonly Func<bool> health;
    readonly Func<bool> idle;
    public PortableFiles(string directory, Func<bool> idle, Func<bool> health)
    {
        home = Path.GetFullPath(directory);
        this.health = health;
        this.idle = idle;
        Need(Files.Exists(home) && File.ReadAllText(Files.Child(home, ".local/network-manager-v2")) == "v2" &&
            Files.Exists(Files.Child(home, "NetworkManager.exe")) && Files.Exists(Files.Child(home, "Runtime")));
    }
    string Locate(string key)
    {
        Need(key == "SHA256SUMS.txt" || Software.Required.Contains(key));
        return Files.Child(home, key);
    }
    public byte[]? Read(string key)
    {
        string path = Locate(key);
        return Files.Exists(path) ? File.ReadAllBytes(path) : null;
    }
    // The install worker already holds the journal lease when it asks the new executable
    // to check itself. This read-only path must never acquire a second lease.
    public void VerifyManifest() => VerifyContents(null);

    void VerifyContents(System.IO.Compression.ZipArchive? zip)
    {
        var path = Locate("SHA256SUMS.txt");
        Need(new FileInfo(path).Length is > 0 and <= 16384);
        var manifest = File.ReadAllBytes(path);
        var lines = Files.Text(manifest).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(s => s.TrimEnd('\r')).ToArray();
        Need(lines.Length == Software.Required.Length);
        long total = manifest.Length;
        foreach (var key in Software.Required)
        {
            using var file = File.OpenRead(Locate(key));
            Need(file.Length is > 0 and <= 128_000_000 && (total += file.Length) <= 180_000_000);
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file));
            Need(lines.Contains(hash + "  " + key));
            if (zip == null) continue;
            file.Position = 0;
            using var output = zip.CreateEntry(key).Open();
            file.CopyTo(output);
        }
        if (zip == null) return;
        using var sums = zip.CreateEntry("SHA256SUMS.txt").Open();
        sums.Write(manifest);
    }
    public byte[] Package()
    {
        var journal = new Journal(Files.Child(home, ".local"));
        using var lease = journal.Enter();
        journal.Available();
        Need(idle());
        using var bytes = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(bytes, System.IO.Compression.ZipArchiveMode.Create, true))
            VerifyContents(zip);
        return bytes.ToArray();
    }
    public void Replace(string key, byte[]? expected, byte[]? value)
    {
        string path = Locate(key);
        Need(idle() && Digest(Read(key)) == Digest(expected), "程序仍在使用或文件已变更");
        if (value == null) File.Delete(path);
        else Files.Atomic(path, value, expected != null);
    }
    public void Verify(bool reload)
    {
        Need(idle() && health(), "升级自检失败");
    }
}
