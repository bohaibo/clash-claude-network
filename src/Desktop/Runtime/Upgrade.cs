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
    static void WriteResult(string local, string nonce, string state, int exitCode, string? detail = null)
    {
        string? temp = null;
        try
        {
            Check(local);
            var target = Path.Combine(local, "upgrade-result.json");
            if (File.Exists(target)) Check(target);
            var payload = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
            {
                nonce,
                state,
                exitCode,
                utc = DateTimeOffset.UtcNow,
                detail = detail == null ? null : detail[..Math.Min(detail.Length, 500)]
            });
            temp = Path.Combine(local, "upgrade-result-" + Guid.NewGuid().ToString("N") + ".tmp");
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(payload);
                output.Flush(true);
            }
            File.Move(temp, target, true);
            temp = null;
        }
        catch { }
        finally
        {
            if (temp != null) try { File.Delete(temp); } catch { }
        }
    }
    internal static async Task<int> Install(string nonce, Identity parent)
    {
        if (!Healthy() || !Guid.TryParseExact(nonce, "N", out var id) || id.ToString("N") != nonce || !parent.Alive()) return 3;
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        if (dir.Name != "updater-" + nonce || dir.Parent?.Name != ".local") return 3;
        var local = dir.Parent.FullName;
        var home = dir.Parent.Parent!.FullName;
        Check(home); Check(local); Check(dir.FullName);
        try
        {
            var main = Path.Combine(home, "NetworkManager.exe");
            Check(main);
            using var origin = Process.GetProcessById(parent.Pid);
            if (!string.Equals(origin.MainModule?.FileName, main, StringComparison.OrdinalIgnoreCase) || !parent.Alive() || Hash(main) != Hash(Environment.ProcessPath!))
            {
                WriteResult(local, nonce, "rejected", 3, "origin mismatch");
                return 3;
            }
            using (var ready = EventWaitHandle.OpenExisting(@"Local\NM3_Update_" + nonce)) ready.Set();
            await origin.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(5));
            using var mutex = new Mutex(false, @"Local\" + Session.Id, out var first);
            if (!first)
            {
                WriteResult(local, nonce, "busy", 6, "instance mutex held");
                return 6;
            }
            using var held = new FileStream(Path.Combine(local, "worker.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            bool Idle()
            {
                try { if (!origin.HasExited) return false; }
                catch (Exception e) when (e is InvalidOperationException or ArgumentException) { }
                bool busy = false;
                foreach (var p in Process.GetProcessesByName("NetworkManager"))
                {
                    using (p)
                    {
                        if (busy || p.Id == Environment.ProcessId) continue;
                        try
                        {
                            if (!p.HasExited && string.Equals(p.MainModule?.FileName, main, StringComparison.OrdinalIgnoreCase))
                                busy = true;
                        }
                        catch (System.ComponentModel.Win32Exception) { busy = true; }
                        catch (Exception e) when (e is InvalidOperationException or ArgumentException) { }
                    }
                }
                return !busy;
            }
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
                    WriteResult(local, nonce, "recovered", 0);
                    return 0;
                }
                journal.Available();
            }
            using var timer = new CancellationTokenSource(TimeSpan.FromMinutes(6));
            var notice = await new Software(new Downloads(NetworkManager.Core.Integration.WindowsHost.ReadMixedPort()), Program.Version.Split('-')[0]).Background(local, true, Key(), files, timer.Token);
            int code = notice.State is "current" or "installed" or "unpublished" ? 0 : 1;
            WriteResult(local, nonce, notice.State, code);
            return code;
        }
        catch (Exception ex)
        {
            WriteResult(local, nonce, "failed", 1, ex.GetType().Name + ": " + ex.Message);
            throw;
        }
    }
}
