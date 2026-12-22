using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using NetworkManager.Core.Recovery;
using NetworkManager.Core.Configuration;
using static NetworkManager.Core.Integration.Check;

namespace NetworkManager.Core.Integration;

public sealed record ImageId(Identity Process, string Path, string Hash)
{
    internal bool SameImage(ImageId other) => Files.Names.Equals(Path, other.Path) && Hash == other.Hash;
    internal static ImageId From(Process process)
    {
        _ = process.Handle;
        var path = process.MainModule!.FileName;
        using var image = File.OpenRead(path);
        That(image.Length > 0 && !process.HasExited);
        return new(new(process.Id, process.StartTime.ToUniversalTime().Ticks), path, Convert.ToHexString(SHA256.HashData(image)));
    }
    internal FileStream Pin()
    {
        var stream = File.OpenRead(Path);
        try
        {
            That(Convert.ToHexString(SHA256.HashData(stream)) == Hash);
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }
}

public sealed record EnvironmentView(string Root, ImageId Core, ImageId? Desktop, string Pipe, bool Admin, bool Running)
{
    public static EnvironmentView Inspect(string root, IEnumerable<ImageId> processes, IEnumerable<string> pipes, bool admin, bool service)
    {
        var all = processes.ToArray();
        var core = all.Where(p => Files.Names.Equals(Path.GetFileName(p.Path), "verge-mihomo.exe")).ToArray();
        var client = all.Where(p => Files.Names.Equals(Path.GetFileName(p.Path), "clash-verge.exe")).ToArray();
        That(Path.IsPathFullyQualified(root) && !root.StartsWith(@"\\") && core.Length == 1 && client.Length <= 1, "客户端或内核身份不唯一");
        foreach (var item in core.Concat(client)) That(item.Process.Pid > 0 && item.Process.Birth > 0 &&
            Path.IsPathFullyQualified(item.Path) && !item.Path.StartsWith(@"\\") && item.Hash.Length == 64);
        return new(root, core.Single(), client.SingleOrDefault(), Controller.UniquePipe(pipes), admin, service);
    }
    public void RequireStable(EnvironmentView after, bool stopped, bool allowRestartedCore = false)
    {
        bool coreOk = allowRestartedCore ? Core.SameImage(after.Core) : Core == after.Core;
        That(Admin && Running && after.Admin && after.Running && coreOk && Root == after.Root &&
            Pipe == after.Pipe && (stopped ? after.Desktop == null : Desktop == after.Desktop), "客户端身份或权限变化");
    }
}

internal sealed class WindowsClient(string root, LocalStore local, ImageId core) : ICandidateCheck
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [DllImport("user32.dll")]
    static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern SafeProcessHandle OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool OpenProcessToken(SafeProcessHandle ProcessHandle, uint DesiredAccess, out SafeAccessTokenHandle TokenHandle);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool DuplicateTokenEx(SafeAccessTokenHandle hExistingToken, uint dwDesiredAccess, IntPtr lpTokenAttributes,
        int ImpersonationLevel, int TokenType, out SafeAccessTokenHandle phNewToken);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CreateProcessWithTokenW(SafeAccessTokenHandle hToken, uint dwLogonFlags, string? lpApplicationName,
        StringBuilder? lpCommandLine, uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr hObject);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetNamedPipeServerProcessId(SafePipeHandle handle, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafePipeHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    static bool IsElevated()
    {
        using var user = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator);
    }

    static bool PipeOwnedBy(string name, HashSet<uint> corePids)
    {
        const uint FILE_READ_ATTRIBUTES = 0x0080;
        const uint FILE_SHARE_READ_WRITE = 0x0003;
        const uint OPEN_EXISTING = 3;
        const int ERROR_PIPE_BUSY = 231;
        string full = @"\\.\pipe\" + name;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var handle = CreateFileW(full, FILE_READ_ATTRIBUTES, FILE_SHARE_READ_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (!handle.IsInvalid)
                return GetNamedPipeServerProcessId(handle, out uint pid) && corePids.Contains(pid);
            int error = Marshal.GetLastWin32Error();
            if (error == ERROR_PIPE_BUSY && attempt == 0) { Thread.Sleep(25); continue; }
            return false;
        }
        return false;
    }

    static bool TryStartViaShell(string path, string workDir)
    {
        try
        {
            var hwnd = GetShellWindow();
            if (hwnd == IntPtr.Zero) return false;
            _ = GetWindowThreadProcessId(hwnd, out uint shellPid);
            if (shellPid == 0) return false;
            using (var proc = Process.GetProcessById((int)shellPid))
                if (proc.HasExited || !Files.Names.Equals(proc.ProcessName, "explorer")) return false;
            const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
            const uint TOKEN_ASSIGN_PRIMARY = 0x0001;
            const uint TOKEN_DUPLICATE = 0x0002;
            const uint TOKEN_QUERY = 0x0008;
            const uint TOKEN_ADJUST_DEFAULT = 0x0080;
            const uint TOKEN_ADJUST_SESSIONID = 0x0100;
            using var shell = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, shellPid);
            if (shell.IsInvalid) return false;
            if (!OpenProcessToken(shell, TOKEN_DUPLICATE | TOKEN_QUERY, out var shellToken)) return false;
            using (shellToken)
            {
                if (!DuplicateTokenEx(shellToken,
                    TOKEN_QUERY | TOKEN_DUPLICATE | TOKEN_ASSIGN_PRIMARY | TOKEN_ADJUST_DEFAULT | TOKEN_ADJUST_SESSIONID,
                    IntPtr.Zero, 2, 1, out var primary)) return false;
                using (primary)
                {
                    var si = new STARTUPINFO
                    {
                        cb = Marshal.SizeOf<STARTUPINFO>(),
                        dwFlags = 1,
                        wShowWindow = 0
                    };
                    var commandLine = new StringBuilder($"\"{path}\"");
                    if (!CreateProcessWithTokenW(primary, 0, path, commandLine, 0, IntPtr.Zero, workDir, ref si, out var pi))
                        return false;
                    try { return pi.hProcess != IntPtr.Zero && pi.dwProcessId != 0; }
                    finally
                    {
                        if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
                        if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    internal static string DefaultRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "io.github.clash-verge-rev.clash-verge-rev");
    internal static EnvironmentView Discover(string root, bool service)
    {
        var images = new List<ImageId>();
        foreach (var name in new[] { "clash-verge", "verge-mihomo" })
            foreach (var process in Process.GetProcessesByName(name))
                using (process)
                    try { if (!process.HasExited) images.Add(ImageId.From(process)); }
                    catch (InvalidOperationException) { }
        bool admin = IsElevated();
        var corePids = images
            .Where(p => Files.Names.Equals(Path.GetFileName(p.Path), "verge-mihomo.exe"))
            .Select(p => (uint)p.Process.Pid)
            .ToHashSet();
        var rawPipes = Directory.GetFiles(@"\\.\pipe\", "verge-mihomo-*").Select(p => Path.GetFileName(p)!);
        var pipes = corePids.Count == 0
            ? rawPipes
            : rawPipes.Where(name => PipeOwnedBy(name, corePids));
        return EnvironmentView.Inspect(root, images, pipes, admin, service);
    }
    internal static async Task Stop(ImageId observed, CancellationToken stop)
    {
        That(Path.GetFileName(observed.Path).Equals("clash-verge.exe", StringComparison.OrdinalIgnoreCase));
        if (observed.Process.Alive())
        {
            using var process = Process.GetProcessById(observed.Process.Pid);
            That(ImageId.From(process) == observed);
            process.Kill(false);
            await process.WaitForExitAsync(stop).WaitAsync(TimeSpan.FromSeconds(15), stop);
        }
        foreach (var process in Process.GetProcessesByName("clash-verge"))
            using (process) That(process.HasExited, "检测到替代进程");
    }
    internal static ImageId? Desktop()
    {
        var images = new List<ImageId>();
        foreach (var p in Process.GetProcessesByName("clash-verge"))
            using (p) if (!p.HasExited) images.Add(ImageId.From(p));
        return images.SingleOrDefault();
    }
    internal static void Restart(ImageId observed)
    {
        That(Path.GetFileName(observed.Path).Equals("clash-verge.exe", StringComparison.OrdinalIgnoreCase));
        using var pin = observed.Pin();
        string workDir = Path.GetDirectoryName(observed.Path)!;
        if (IsElevated() && TryStartViaShell(observed.Path, workDir)) return;
        using var child = Process.Start(new ProcessStartInfo(observed.Path)
        {
            UseShellExecute = false,
            WorkingDirectory = workDir,
            WindowStyle = ProcessWindowStyle.Hidden
        });
        That(child != null);
    }
    internal Dictionary<string, byte[]> Backup()
    {
        var image = new Dictionary<string, byte[]>(Files.Names);
        void Visit(string folder)
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(folder))
            {
                var key = Files.Relative(Path.GetRelativePath(root, entry));
                if (SnapshotVault.VolatileClient(key) || SnapshotVault.VolatileClient(key + "/")) continue;
                var checkedPath = Files.Child(root, key);
                if (Directory.Exists(checkedPath)) Visit(checkedPath);
                else image.Add(key, File.ReadAllBytes(checkedPath));
            }
        }
        Visit(root);
        return image;
    }
    internal Dictionary<string, byte[]> Read() => ReadFiles(root);

    // Reading subscriptions needs no process handle. The elevated worker independently
    // verifies the service, core image and revision before any managed write.
    internal static Dictionary<string, byte[]> ReadFiles(string root)
    {
        var files = new Dictionary<string, byte[]>(Files.Names);
        void Add(string key) => files.Add(key, File.ReadAllBytes(Files.Child(root, key)));
        foreach (var name in new[] { "profiles.yaml", "verge.yaml", "config.yaml", "clash-verge.yaml" }) Add(name);
        var dir = Files.Child(root, "profiles");
        foreach (var path in Directory.EnumerateFiles(dir))
            if (new[] { ".yaml", ".yml", ".js" }.Contains(Path.GetExtension(path), Files.Names))
                Add("profiles/" + Path.GetFileName(path));
        return files;
    }
    internal void Replace(string key, byte[]? before, byte[]? after)
    {
        That(key is "profiles.yaml" or "verge.yaml" or "config.yaml" or "clash-verge.yaml" ||
            key.StartsWith("profiles/", StringComparison.Ordinal) && !Files.Relative(key[9..]).Contains('/') &&
            Path.GetExtension(key) is ".yaml" or ".yml" or ".js");
        var path = Files.Child(root, key);
        That(before == null ? !Files.Exists(path) : File.ReadAllBytes(path).SequenceEqual(before), "文件已变化");
        if (after == null) File.Delete(path);
        else Files.Atomic(path, after, before != null);
    }
    bool Library(string key) => new FileInfo(Files.Child(root, key)) is { Exists: true, Length: > 0 };
    public bool HasGeoSite => Library("geosite.dat");
    public bool HasGeoIp => Library("geoip.dat");
    public async Task<bool> VerifyAsync(string yaml, CancellationToken stop)
    {
        That(HasGeoIp && HasGeoSite && core.Process.Alive() &&
            Files.Names.Equals(Path.GetFileName(core.Path), "verge-mihomo.exe"));
        using var pin = core.Pin();
        var target = Files.Child(local.Root, $"candidate-{Guid.NewGuid():N}.yaml");
        Files.Atomic(target, Encoding.UTF8.GetBytes(yaml), false);
        try
        {
            using var locked = File.OpenRead(target);
            var info = new ProcessStartInfo(core.Path)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = root,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                ArgumentList = { "-t", "-d", root, "-f", target }
            };
            await Worker.Run(info, TimeSpan.FromSeconds(45), stop, local.Root);
            return core.Process.Alive();
        }
        finally { File.Delete(target); }
    }
}

internal static class Worker
{
    internal static async Task Run(ProcessStartInfo info, TimeSpan timeout, CancellationToken stop, string? logs = null, string? input = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(timeout);
        var token = deadline.Token;
        token.ThrowIfCancellationRequested();
        using var child = Process.Start(info) ?? throw new IOException();
        async Task Drain(Stream source, string name)
        {
            using Stream sink = logs == null ? Stream.Null : new FileStream(Files.Child(logs, name), FileMode.Create, FileAccess.Write, FileShare.None);
            var buffer = new byte[8192];
            int count, remaining = 2 * 1024 * 1024;
            while ((count = await source.ReadAsync(buffer, token)) != 0)
            {
                int n = Math.Min(count, remaining);
                if (n > 0) await sink.WriteAsync(buffer.AsMemory(0, n), token);
                remaining -= n;
            }
        }
        try
        {
            var output = Drain(child.StandardOutput.BaseStream, "candidate-validation.stdout.log");
            var error = Drain(child.StandardError.BaseStream, "candidate-validation.stderr.log");
            if (input != null)
            {
                await child.StandardInput.WriteAsync(input.AsMemory(), token);
                child.StandardInput.Close();
            }
            await Task.WhenAll(output, error, child.WaitForExitAsync(token)).WaitAsync(token);
            That(child.ExitCode == 0, "本地进程校验失败");
        }
        finally
        {
            try
            {
                if (!child.HasExited) { child.Kill(true); child.WaitForExit(5000); }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException) { }
        }
    }
}
