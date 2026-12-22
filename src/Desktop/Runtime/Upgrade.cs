using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using NetworkManager.Core;
using NetworkManager.Core.Integration;
using NetworkManager.Core.Maintenance;
using NetworkManager.Core.Recovery;

namespace NetworkManager;

internal static class Upgrade
{
    static byte[] Key()
    {
        using var stream = typeof(Software).Assembly.GetManifestResourceStream("ReleaseKey") ?? throw new InvalidDataException();
        if (stream.Length is < 64 or > 512) throw new InvalidDataException();
        byte[] bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(bytes, out int used);
        if (used != bytes.Length || key.KeySize != 256) throw new InvalidDataException();
        return bytes;
    }
    internal static string KeyHash() => Convert.ToHexString(SHA256.HashData(Key()));
    internal static bool Healthy() => HostProtocol.Live && !Session.Elevated && Key().Length > 0 && Catalog.Load().Count == 149;
    static string Hash(string path)
    {
        using var f = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(f));
    }
    static void Check(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException();
    }
    internal static void CleanStale(string localRoot)
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddMinutes(-2);
            foreach (var dir in Directory.EnumerateDirectories(localRoot, "updater-*"))
            {
                var info = new DirectoryInfo(dir);
                if (!System.Text.RegularExpressions.Regex.IsMatch(info.Name, @"\Aupdater-[a-f0-9]{32}\z")) continue;
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LastWriteTimeUtc >= cutoff) continue;
                try { info.Delete(true); } catch { }
            }
        }
        catch { }
    }
    internal static void Start(LocalStore store)
    {
        if (!Healthy()) throw new InvalidOperationException();
        string id = Guid.NewGuid().ToString("N");
        var dir = Directory.CreateDirectory(Path.Combine(store.Root, "updater-" + id)).FullName;
        Check(dir);
        var exe = Path.Combine(dir, "NetworkManager.exe");
        File.Copy(Environment.ProcessPath!, exe, false);
        using var pin = File.OpenRead(exe);
        if (Hash(exe) != Hash(Environment.ProcessPath!)) throw new IOException();
        var parent = Identity.Current();
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\NM3_Update_" + id, out bool fresh);
        if (!fresh) throw new IOException();
        using var child = Process.Start(new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = dir,
            ArgumentList = { "--install-worker", id, parent.Pid.ToString(), parent.Birth.ToString() }
        }) ?? throw new IOException();
        if (!ready.WaitOne(TimeSpan.FromSeconds(15))) throw new TimeoutException();
    }
    internal static async Task<int> Install(string nonce, Identity parent)
    {
        if (!Healthy() || !Guid.TryParseExact(nonce, "N", out var id) || id.ToString("N") != nonce || !parent.Alive()) return 3;
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        if (dir.Name != "updater-" + nonce || dir.Parent?.Name != ".local") return 3;
        var local = dir.Parent.FullName;
        var home = dir.Parent.Parent!.FullName;
        Check(home); Check(local); Check(dir.FullName);
        var main = Path.Combine(home, "NetworkManager.exe");
        Check(main);
        using var origin = Process.GetProcessById(parent.Pid);
        if (origin.MainModule?.FileName != main || !parent.Alive() || Hash(main) != Hash(Environment.ProcessPath!)) return 3;
        using (var ready = EventWaitHandle.OpenExisting(@"Local\NM3_Update_" + nonce)) ready.Set();
        await origin.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(5));
        using var mutex = new Mutex(false, @"Local\" + Session.Id, out var first);
        if (!first) return 6;
        using var held = new FileStream(Path.Combine(local, "worker.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        bool Idle() => origin.HasExited && !Process.GetProcessesByName("NetworkManager").Any(p =>
        {
            using (p) return p.Id != Environment.ProcessId && !p.HasExited && string.Equals(p.MainModule?.FileName, main, StringComparison.OrdinalIgnoreCase);
        });
        bool Health()
        {
            using var check = Process.Start(new ProcessStartInfo(main)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = home,
                ArgumentList = { "--installed-health" }
            }) ?? throw new IOException();
            if (check.WaitForExit(15000)) return check.ExitCode == 0;
            check.Kill(); check.WaitForExit(5000); return false;
        }
        var files = new PortableFiles(home, Idle, Health);
        var journal = new Journal(local);
        using (var lease = journal.Enter())
        {
            if (journal.Pending("app") is Guid pending)
            {
                journal.Recover("app", pending, files);
                return 0;
            }
            journal.Available();
        }
        using var timer = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var notice = await new Software(new Downloads(NetworkManager.Core.Integration.WindowsHost.ReadMixedPort()), Program.Version.Split('-')[0]).Background(local, true, Key(), files, timer.Token);
        return notice.State is "current" or "installed" or "unpublished" ? 0 : 1;
    }
}
