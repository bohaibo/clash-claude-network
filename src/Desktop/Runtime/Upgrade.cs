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
    internal static void Start(LocalStore store, bool interactive = false)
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
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = !interactive,
            WorkingDirectory = dir,
            ArgumentList = { "--install-worker", id, parent.Pid.ToString(), parent.Birth.ToString() }
        };
        if (interactive) info.ArgumentList.Add("--ui");
        using var child = Process.Start(info) ?? throw new IOException();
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
    internal static Task<int> Install(string nonce, Identity parent) => InstallCore(nonce, parent, report: null);

    internal static int InstallWithUi(string nonce, Identity parent)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? mainExe = dir.Parent?.Parent != null ? Path.Combine(dir.Parent.Parent.FullName, "NetworkManager.exe") : null;
        void Relaunch()
        {
            try
            {
                if (mainExe != null && File.Exists(mainExe))
                    Process.Start(new ProcessStartInfo(mainExe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(mainExe)! });
            }
            catch { }
        }
        var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnMainWindowClose };
        app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
        {
            Source = new Uri("/NetworkManager;component/Theme.xaml", UriKind.Relative)
        });
        int exitCode = 1;
        var window = new UpgradeWindow(Relaunch);
        window.Loaded += async (_, _) =>
        {
            try
            {
                var (code, state, tag) = await Task.Run(() => InstallCoreWithState(nonce, parent, p => window.Report(p)));
                exitCode = code;
                if (code == 0)
                {
                    string doneMsg = state switch
                    {
                        "installed" => $"已成功更新至 {tag} 并通过自检。",
                        "recovered" => "已完成中断更新的恢复。",
                        "current" => "当前已是最新稳定版，无需更新。",
                        "unpublished" => "尚未发布正式稳定版。",
                        _ => "更新检查完成。"
                    };
                    window.Complete(doneMsg, relaunchAuto: state is "installed" or "recovered");
                }
                else
                {
                    window.Fail(state switch
                    {
                        "busy" => "仍有另一个程序实例在运行，请关闭所有窗口后重试。",
                        "rejected" => "无法确认主程序来源，已中止更新。",
                        "unavailable" => "无法连接发布源，请检查网络与代理后重试。",
                        _ => "更新未完成，原程序文件未受影响，请稍后重试。"
                    });
                }
            }
            catch (Exception ex)
            {
                exitCode = 1;
                window.Fail($"更新过程中发生异常（{ex.GetType().Name}），原程序文件未受影响。");
            }
        };
        app.Run(window);
        return exitCode;
    }

    static async Task<int> InstallCore(string nonce, Identity parent, Action<UpdateProgress>? report)
        => (await InstallCoreWithState(nonce, parent, report)).Code;

    static async Task<(int Code, string State, string Tag)> InstallCoreWithState(string nonce, Identity parent, Action<UpdateProgress>? report)
    {
        if (!Healthy() || !Guid.TryParseExact(nonce, "N", out var id) || id.ToString("N") != nonce || !parent.Alive()) return (3, "rejected", "");
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        if (dir.Name != "updater-" + nonce || dir.Parent?.Name != ".local") return (3, "rejected", "");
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
                return (3, "rejected", "");
            }
            report?.Invoke(new("exit", "等待主程序安全退出…", 3));
            using (var ready = EventWaitHandle.OpenExisting(@"Local\NM3_Update_" + nonce)) ready.Set();
            await origin.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(5));
            using var mutex = new Mutex(false, @"Local\" + Session.Id, out var first);
            if (!first)
            {
                WriteResult(local, nonce, "busy", 6, "instance mutex held");
                return (6, "busy", "");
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
                    report?.Invoke(new("recover", "正在恢复上次中断的更新…", 50));
                    journal.Recover("app", pending, files);
                    report?.Invoke(new("done", "中断更新已恢复", 100));
                    WriteResult(local, nonce, "recovered", 0);
                    return (0, "recovered", "");
                }
                journal.Available();
            }
            using var timer = new CancellationTokenSource(TimeSpan.FromMinutes(6));
            var notice = await new Software(new Downloads(NetworkManager.Core.Integration.WindowsHost.ReadMixedPort()), Program.Version.Split('-')[0])
                .Background(local, true, Key(), files, timer.Token, report);
            int code = notice.State is "current" or "installed" or "unpublished" ? 0 : 1;
            WriteResult(local, nonce, notice.State, code);
            return (code, notice.State, notice.Tag);
        }
        catch (Exception ex)
        {
            WriteResult(local, nonce, "failed", 1, ex.GetType().Name + ": " + ex.Message);
            throw;
        }
    }
}
