using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.Json;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Diagnostics;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Integration;

// Service handles are scoped to the one managed Windows service. No process-name based termination.
internal static class CoreService
{
    const string Name = "clash_verge_service";
    [StructLayout(LayoutKind.Sequential)]
    struct Status { public uint Type, State, Controls, Win32, Specific, Checkpoint, Wait; }
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] static extern IntPtr OpenSCManager(string? computer, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] static extern IntPtr OpenService(IntPtr manager, string name, uint access);
    [DllImport("advapi32.dll")] static extern bool QueryServiceStatus(IntPtr service, out Status state);
    [DllImport("advapi32.dll")] static extern bool ControlService(IntPtr service, uint control, out Status state);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] static extern bool StartService(IntPtr service, uint count, IntPtr args);
    [DllImport("advapi32.dll")] static extern bool CloseServiceHandle(IntPtr handle);

    static T WithService<T>(uint access, Func<IntPtr, T> use)
    {
        var manager = OpenSCManager(null, null, 1);
        Need(manager != IntPtr.Zero);
        try
        {
            var service = OpenService(manager, Name, access | 4);
            Need(service != IntPtr.Zero);
            try { return use(service); } finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }
    static uint Read(IntPtr service)
    {
        Need(QueryServiceStatus(service, out var status));
        return status.State;
    }
    internal static bool Running => WithService(0, h => Read(h) switch
    {
        4 => true,
        1 => false,
        _ => throw new InvalidDataException("服务正在切换状态")
    });
    internal static void Change(bool start, TimeSpan limit)
    {
        WithService(start ? 16u : 32u, service =>
        {
            var clock = Stopwatch.StartNew();
            if (start)
            {
                while (Read(service) == 3 && clock.Elapsed < limit) Thread.Sleep(100);
                if (Read(service) == 1) Need(StartService(service, 0, IntPtr.Zero));
            }
            else Need(Read(service) == 4 && ControlService(service, 1, out _));
            while (clock.Elapsed < limit)
            {
                if (Read(service) == (start ? 4 : 1)) return true;
                Thread.Sleep(100);
            }
            throw new TimeoutException();
        });
    }
}

internal sealed class WindowsWatch(LocalStore store, EnvironmentView view, Func<FaultRequest, Identity> launch) : IWatchProcess
{
    string Folder(Guid id) => Files.Child(store.Root, "tun-drills/" + id.ToString("N"));
    string FileOf(Guid id, string name) => Files.Child(Folder(id), name);
    readonly HashSet<Guid> verified = [];
    GuardRecord Record(Guid id)
    {
        var record = Files.Read(FileOf(id, "guard.json")).Deserialize<GuardRecord>()!;
        Need(id != Guid.Empty && record.Id == id && record.Installation == Digest(store.Root) && record.Original.Hash == view.Core.Hash);
        return record;
    }
    public void Start(FaultRequest request)
    {
        Need(view.Admin && Record(request.Id).Kind == request.Kind);
        var worker = launch(request);
        Need(worker != Identity.Current() && worker.Alive());
        using var process = Process.GetProcessById(worker.Pid);
        var observed = ImageId.From(process);
        Need(observed.Process == worker && Files.Names.Equals(observed.Path, Environment.ProcessPath));
        Files.Save(FileOf(request.Id, "watch-owner.json"), worker, false);
        var clock = Stopwatch.StartNew();
        while (worker.Alive() && clock.Elapsed < TimeSpan.FromSeconds(20))
        {
            if (State(request.Id) == WatchState.Ready) return;
            Thread.Sleep(100);
        }
        throw new TimeoutException();
    }
    public WatchState State(Guid id)
    {
        try
        {
            _ = Record(id);
            if (verified.Contains(id)) return WatchState.Finished;
            var owner = Files.Read(FileOf(id, "watch-owner.json")).Deserialize<Identity>()!;
            Need(owner.Pid > 0 && owner.Birth > 0);
            if (!owner.Alive() || owner == Identity.Current()) return WatchState.Failed;
            if (!Files.Exists(FileOf(id, "watching"))) return WatchState.Unknown;
            return Files.Exists(FileOf(id, "armed")) ? WatchState.Running : WatchState.Ready;
        }
        catch { return WatchState.Unknown; }
    }
    public Kernel Inspect()
    {
        bool running = CoreService.Running;
        var cores = new List<ImageId>();
        foreach (var process in Process.GetProcessesByName("verge-mihomo"))
            using (process) cores.Add(ImageId.From(process));
        int up = NetworkInterface.GetAllNetworkInterfaces().Count(a => a.Name == "Meta" && a.OperationalStatus == OperationalStatus.Up);
        if (!running && cores.Count == 0) return new(0, 0, view.Core.Hash, false, false, up, false);
        var core = cores.Single();
        Need(Files.Names.Equals(core.Path, view.Core.Path) && core.Hash == view.Core.Hash);
        var current = WindowsClient.Discover(view.Root, running);
        Need(current.Core == core);
        string secret = new ClientImage(new WindowsClient(view.Root, store, core).Read()).Effective.Str("secret");
        var api = new Controller(new WindowsChannel(current.Pipe, core.Process), secret);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var config = api.Send(Call.Config, limit.Token).GetAwaiter().GetResult()!;
        return new(core.Process.Pid, core.Process.Birth, core.Hash, running, config.Obj("tun")["enable"]!.GetValue<bool>(), up);
    }
    public void StopCore(Guid id, ImageId core)
    {
        var record = Record(id);
        Need(view.Admin && record.Kind == Fault.Core && core == view.Core && State(id) == WatchState.Running);
        using var pin = core.Pin();
        Need(core.Process.Alive() && Inspect() == record.Original);
        CoreService.Change(false, TimeSpan.FromSeconds(12));
        var timer = Stopwatch.StartNew();
        while (core.Process.Alive() && timer.Elapsed < TimeSpan.FromSeconds(5)) Thread.Sleep(100);
        Need(!core.Process.Alive());
    }
    public void RestartCore(Guid id, ImageId original, TimeSpan timeout)
    {
        Need(view.Admin && Record(id).Kind == Fault.Core && original == view.Core && Files.Exists(FileOf(id, "armed")) && !Files.Exists(FileOf(id, "done")));
        using var pin = original.Pin();
        CoreService.Change(true, timeout);
    }
    public void Finish(Guid id)
    {
        Need(Files.Exists(FileOf(id, "armed")) && !Files.Exists(FileOf(id, "done")));
        var owner = Files.Read(FileOf(id, "watch-owner.json")).Deserialize<Identity>()!;
        if (owner != Identity.Current() && owner.Alive())
        {
            Need(State(id) == WatchState.Running);
            Files.Atomic(FileOf(id, "release"), [], false);
            Need(SpinWait.SpinUntil(() => !owner.Alive(), TimeSpan.FromSeconds(5)), "看护尚未退出");
        }
        verified.Add(id);
    }
}
