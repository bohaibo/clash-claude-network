using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

using NetworkManager.Core.Maintenance;
namespace NetworkManager.Core.Diagnostics;

public enum Fault { Front, Exit, Tun, Core }
public enum WatchState { Ready, Running, Finished, Failed, Unknown }
public record Kernel(int Pid, long Birth, string Hash, bool Service, bool Tun, int Up, bool Running = true);
public record FaultRequest(Guid Id, Fault Kind, string[] Nodes, TimeSpan Limit)
{
    public JsonObject WithBrokenPorts(Candidate candidate)
    {
        Need(Kind is Fault.Front or Fault.Exit && Nodes.Length > 0 && Nodes.Distinct().Count() == Nodes.Length);
        var copy = candidate.Document.DeepClone().AsObject();
        foreach (var name in Nodes)
        {
            var node = copy.Rows("proxies").Single(p => p.Str("name") == name);
            Need(node["port"]?.GetValue<int>() is > 1 and <= 65535);
            node["port"] = 1;
        }
        return copy;
    }
    public override string ToString() => Kind.ToString();
}
public record GuardRecord(Guid Id, Fault Kind, string Revision, string Backup, Kernel Original, string Installation);
public record DrillResult(Fault Kind, bool Confirmed, bool Recovered, bool Automatic);
public interface IDrillHost
{
    string Installation { get; }
    string Revision { get; }
    Kernel Observe();
    byte[] RuntimeFile();
    bool ActiveMatches(byte[] original);
    void StartWatch(FaultRequest request);
    WatchState Watch(Guid id);
    void Apply(FaultRequest request);
    bool Applied(FaultRequest request);
    bool CloseAndCheck(string[] affected);
    Wire NewTcp(bool domestic);
    Wire NewDns(bool tcp);
    void Restore(Fault kind, byte[] original, TimeSpan timeout);
    bool DnsCacheCleared();
    void ConfirmRestored(Guid id) { }
}

public sealed class DrillStore(string root, IDrillHost host)
{
    string Folder(Guid id) => Files.Child(root, "tun-drills/" + id.ToString("N"));
    static string At(string folder, string leaf) => Files.Child(folder, leaf);
    static bool Enabled(Kernel core) => core is { Running: true, Service: true, Tun: true, Up: 1, Pid: > 0, Birth: > 0 } && core.Hash.Length == 64;
    static void Mark(string folder, string name) => Files.Atomic(At(folder, name), [], false);
    static bool IsBlocked(Wire w) => w is Wire.Blocked or Wire.Timeout;
    static bool Valid(string revision) => Regex.IsMatch(revision, @"\A[a-f0-9]{64}\z");
    static GuardRecord Load(string folder, Guid id)
    {
        var record = Files.Read(At(folder, "guard.json")).Deserialize<GuardRecord>()!;
        Need(record.Id == id && id != Guid.Empty && Enum.IsDefined(record.Kind) && Enabled(record.Original) && Valid(record.Revision));
        return record;
    }
    void Validate(GuardRecord record, byte[] original)
    {
        Need(record.Installation == Digest(host.Installation) && record.Revision == host.Revision &&
            Files.Hash(original) == record.Backup && Files.Hash(host.RuntimeFile()) == record.Backup, "配置或备份已变化");
    }
    public DrillResult Execute(Fault kind, TestPlan plan, Connectivity connection, CancellationToken stop, List<ExitAttempt>? recovery = null)
    {
        stop.ThrowIfCancellationRequested();
        var core = host.Observe();
        Need(Enabled(core) && Valid(host.Revision) && Clean(host.Installation, 2048));
        var original = host.RuntimeFile();
        Need(original.Length > 0 && host.ActiveMatches(original) && Files.Text(original) == plan.Candidate.Yaml);
        if (kind is Fault.Tun or Fault.Core)
            Need(host.NewTcp(false) == Wire.Connected && host.NewTcp(true) == Wire.Connected, "正向对照不可用");
        string[] nodes = kind switch { Fault.Front => plan.Front, Fault.Exit => [plan.Node], _ => [] };
        if (kind is Fault.Front or Fault.Exit)
            Need(nodes.Length != 0 && nodes.All(n => plan.Candidate.Document.Rows("proxies").Count(p => p.Str("name") == n) == 1));
        var request = new FaultRequest(Guid.NewGuid(), kind, nodes, TimeSpan.FromSeconds(kind == Fault.Tun ? 60 : 65));
        string folder = Folder(request.Id);
        Directory.CreateDirectory(folder);
        var record = new GuardRecord(request.Id, kind, host.Revision, Files.Hash(original), core, Digest(host.Installation));
        bool armed = false;
        FileStream? worker = null;
        try
        {
            Files.Atomic(At(folder, "runtime.before"), original, false);
            Files.Save(At(folder, "guard.json"), record, false);
            host.StartWatch(request);
            Need(host.Watch(request.Id) == WatchState.Ready);
            Validate(record, original);
            Need(host.Observe() == core && host.ActiveMatches(original));
            stop.ThrowIfCancellationRequested();
            worker = new FileStream(At(folder, "worker.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            Mark(folder, "ready");
            Mark(folder, "armed");
            armed = true;
        }
        catch
        {
            worker?.Dispose();
            if (!armed)
            {
                try
                {
                    var before = At(folder, "runtime.before");
                    if (Files.Exists(before)) AtomicReplacement.Retry(() => File.Delete(before));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
        bool passed = false;
        using (worker)
        try
        {
            host.Apply(request);
            void Check()
            {
                stop.ThrowIfCancellationRequested();
                Need(host.Watch(request.Id) == WatchState.Running && host.Applied(request));
                var now = host.Observe();
                Need(kind switch
                {
                    Fault.Core => !now.Running && now.Pid == 0 && !now.Service,
                    Fault.Tun => now == core with { Tun = false, Up = 0 },
                    _ => now == core
                });
            }
            Check();
            if (kind is Fault.Front or Fault.Exit)
            {
                Need(host.CloseAndCheck(nodes.Append(plan.Node).Distinct().ToArray()));
                Need(connection.ForeignDenied() && connection.Domestic());
            }
            else
            {
                Need(IsBlocked(host.NewTcp(false)) && IsBlocked(host.NewTcp(true)));
                if (kind == Fault.Tun) Need(IsBlocked(host.NewDns(false)) && IsBlocked(host.NewDns(true)));
            }
            Check();
            passed = true;
        }
        finally
        {
            Mark(folder, "restore");
            Recover(request.Id, false, false);
        }
        if (kind is Fault.Front or Fault.Exit) _ = connection.Exit(out _, recovery);
        return new(kind, passed, true, false);
    }

    // A separate watcher may enter here after parent loss or timeout.
    // The worker must be stopped before it can race the compensation.
    public async Task<bool> Supervise(Guid id, Func<bool> parentAlive, Func<Task<bool>> stopWorker, TimeProvider clock)
    {
        string dir = Folder(id);
        var record = Load(dir, id);
        using var lease = new FileStream(At(dir, "watch.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Validate(record, File.ReadAllBytes(At(dir, "runtime.before")));
        long start = clock.GetTimestamp();
        Mark(dir, "watching");
        while (!Files.Exists(At(dir, "armed")))
        {
            if (!parentAlive() || clock.GetElapsedTime(start) >= TimeSpan.FromSeconds(20)) return false;
            await Task.Delay(TimeSpan.FromMilliseconds(100), clock);
        }
        start = clock.GetTimestamp();
        var deadline = TimeSpan.FromSeconds(record.Kind == Fault.Tun ? 60 : 65);
        while (parentAlive() && clock.GetElapsedTime(start) < deadline)
        {
            if (Files.Exists(At(dir, "done")) || Files.Exists(At(dir, "release"))) return false;
            await Task.Delay(TimeSpan.FromMilliseconds(100), clock);
        }
        if (Files.Exists(At(dir, "done")) || Files.Exists(At(dir, "release"))) return false;
        Need(await stopWorker(), "故障进程退出未确认");
        return Watchdog(id, false, clock.GetElapsedTime(start));
    }
    public bool Watchdog(Guid id, bool parentAlive, TimeSpan elapsed)
    {
        var folder = Folder(id);
        var record = Load(folder, id);
        if (!Files.Exists(At(folder, "armed")) || Files.Exists(At(folder, "done"))) return false;
        if (parentAlive && elapsed < TimeSpan.FromSeconds(record.Kind == Fault.Tun ? 60 : 65)) return false;
        Need(host.Watch(id) is WatchState.Failed or WatchState.Finished);
        Recover(id, true, false);
        return true;
    }
    static FileStream AcquireOwner(string folder, string name) =>
        new(At(folder, name), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    // A successful receipt without the final commit permits verification only.
    internal static bool RequireRetry(string folder)
    {
        Need(Files.Exists(At(folder, "armed")) && Files.Exists(At(folder, "ready")) && !Files.Exists(At(folder, "done")));
        string result = At(folder, "recovery.json");
        bool hasResult = Files.Exists(result);
        if (hasResult && Files.Read(result)["success"]?.GetValue<bool>() == false) return false;
        using var worker = AcquireOwner(folder, "worker.lock");
        using var watcher = AcquireOwner(folder, "watch.lock");
        Need(Files.Exists(At(folder, "watching")) && !Files.Exists(At(folder, "done")));
        Need(hasResult == Files.Exists(result));
        if (hasResult) Need(Files.Read(result)["success"]?.GetValue<bool>() == true);
        return hasResult;
    }

    void FinishInterruptedCommit(Guid id, string folder)
    {
        using var worker = AcquireOwner(folder, "worker.lock");
        using var watcher = AcquireOwner(folder, "watch.lock");
        using var exclusive = new FileStream(At(folder, "recovery.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Need(!Files.Exists(At(folder, "done")) && Files.Exists(At(folder, "watching")));
        var record = Load(folder, id);
        var original = File.ReadAllBytes(At(folder, "runtime.before"));
        Validate(record, original);
        var receipt = Files.Read(At(folder, "recovery.json"));
        Need(receipt["success"]?.GetValue<bool>() == true &&
            receipt["manual"]?.GetValue<bool>() is bool manual &&
            receipt["automatic"]?.GetValue<bool>() is bool automatic && !(manual && automatic));
        // 3.0.x recorded success only after readback and, for core restarts, DNS cleanup.
        var after = host.Observe();
        Need(Enabled(after) && after.Hash == record.Original.Hash && host.ActiveMatches(original));
        if (record.Kind != Fault.Core) Need(after == record.Original);
        if (receipt.ContainsKey("guard") || receipt.ContainsKey("observed"))
            Need(receipt.Str("guard") == Digest(record) && receipt["observed"]?.Deserialize<Kernel>() == after);
        Need(host.Watch(id) is WatchState.Failed or WatchState.Finished);
        Validate(record, original);
        Need(host.Observe() == after && JsonNode.DeepEquals(Files.Read(At(folder, "recovery.json")), receipt));
        Mark(folder, "done");
        RemoveBackup(folder);
    }

    public void Retry(Guid id)
    {
        var journal = new Journal(root);
        using var lease = journal.Enter();
        Need(journal.Pending("app") == null && !new[] { "reconfigure-active.json", "guard-active.json", "nested-firewall.json", "restore-pending.json", "pending-firewall.json" }
            .Any(name => Files.Exists(Files.Child(root, name))));
        var folder = Folder(id);
        bool verifyOnly = RequireRetry(folder);
        Need(host.Watch(id) is WatchState.Failed or WatchState.Finished, "看护状态未知或仍在运行");
        if (verifyOnly) FinishInterruptedCommit(id, folder);
        else Recover(id, false, true);
    }
    void Recover(Guid id, bool automatic, bool manual)
    {
        var folder = Folder(id);
        using var exclusive = new FileStream(At(folder, "recovery.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Need(!Files.Exists(At(folder, "done")));
        var path = At(folder, "recovery.json");
        // Never replay a successful restore if another owner finished while we waited.
        if (Files.Exists(path)) Need(Files.Read(path)["success"]?.GetValue<bool>() == false);
        try
        {
            var record = Load(folder, id);
            var original = File.ReadAllBytes(At(folder, "runtime.before"));
            Validate(record, original);
            if (manual || automatic) Need(host.Watch(id) is WatchState.Failed or WatchState.Finished);
            else Need(host.Watch(id) is WatchState.Ready or WatchState.Running);
            if (record.Kind == Fault.Tun)
            {
                var now = host.Observe();
                Need(now.Pid == record.Original.Pid && now.Birth == record.Original.Birth && now.Hash == record.Original.Hash);
            }
            host.Restore(record.Kind, original, TimeSpan.FromSeconds(record.Kind == Fault.Tun ? 25 : 35));
            Validate(record, original);
            var after = host.Observe();
            Need(Enabled(after) && after.Hash == record.Original.Hash && host.ActiveMatches(original));
            Need(record.Kind == Fault.Core ? host.DnsCacheCleared() : after == record.Original);
            host.ConfirmRestored(id);
            Need(host.Watch(id) == WatchState.Finished);
            Files.Save(path, new { success = true, manual, automatic, guard = Digest(record), observed = after });
        }
        catch
        {
            Files.Save(path, new { success = false, manual, automatic });
            throw;
        }
        // Atomic commit point. Marker failure must not turn a verified success into a failed restore.
        Mark(folder, "done");
        RemoveBackup(folder);
    }
    static void RemoveBackup(string folder)
    {
        try { AtomicReplacement.Retry(() => File.Delete(At(folder, "runtime.before"))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
