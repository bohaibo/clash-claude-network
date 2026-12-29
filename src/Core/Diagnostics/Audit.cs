using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

using NetworkManager.Core.Maintenance;
namespace NetworkManager.Core.Diagnostics;

public enum Stage { FirewallBefore, NodeOutage, TunOff, CoreExit, Ipv6, PostRecovery, FirewallAfter, Connectivity }
public enum Coverage { Legacy, Partial, Connectivity, Full }
public record Firewall(bool Administrator, bool ProcessIdentity, bool Hash, bool ThreeProfiles, bool ActiveStore,
    bool PersistentStore, bool StrictAllowList, bool LocalRulesApplied, bool TunReady)
{
    public bool Complete => Administrator && ProcessIdentity && Hash && ThreeProfiles && ActiveStore &&
        PersistentStore && StrictAllowList && LocalRulesApplied && TunReady;
}
public interface IAuditHost : IDrillHost, IProbes
{
    bool Elevated { get; }
    Firewall FirewallCheck(TimeSpan tunWait);
    bool RecheckIpv6();
}
public record Report(Guid Run, Stage Stage, string Revision, string Version, bool Passed, Firewall? Firewall,
    ConnectivityResult? Network, DrillResult[] Drills)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ExitAttempt[]? RecoveryAttempts { get; init; }
}
public record AuditRun(Guid Id, string Revision, string Version, DateTimeOffset At, bool Simulated, bool Chain, bool Static,
    bool Ipv6Restored, Stage? Failed, Report[] Reports)
{
    public Coverage Coverage()
    {
        if (Reports.Length == 0) return Diagnostics.Coverage.Partial;
        var stages = Reports.Select(r => r.Stage);
        if (stages.SequenceEqual([Stage.Connectivity])) return Diagnostics.Coverage.Connectivity;
        return stages.SequenceEqual(Audit.Required) ? Diagnostics.Coverage.Full : Diagnostics.Coverage.Partial;
    }
    public bool Passed(string revision, string version, bool simulated)
    {
        if (Id == Guid.Empty || Failed != null || !Regex.IsMatch(revision, @"\A[a-f0-9]{64}\z") || revision != Revision ||
            version != Version || string.IsNullOrWhiteSpace(version) || simulated != Simulated ||
            Coverage() == Diagnostics.Coverage.Partial || Coverage() == Diagnostics.Coverage.Full && !Ipv6Restored) return false;
        foreach (var r in Reports)
        {
            if (r.Run != Id || r.Revision != Revision || r.Version != Version || !r.Passed) return false;
            if (r.Stage is Stage.FirewallBefore or Stage.FirewallAfter && r.Firewall?.Complete != true) return false;
            if (r.Stage is Stage.NodeOutage or Stage.PostRecovery or Stage.Connectivity)
            {
                var net = r.Network;
                if (net is not
                    {
                        Passed: true, Check: "complete", DnsPassed: 6, ExitAttempts: >= 1 and <= 3,
                        Git: ToolState.Passed or ToolState.Missing, Npm: ToolState.Passed or ToolState.Missing
                    } || net.Attempts.Length == 0) return false;
                if (net.Attempts.Any(a => a.Status == Wire.Connected && (!a.Routed || !a.Region))) return false;
                if (Static ? net.Attempts.Length != 4 || !net.Attempts.All(a => a.Status == Wire.Timeout) : net.Attempts[^1] is not { Status: Wire.Connected, Routed: true, Region: true }) return false;
            }
            Fault[] wanted = r.Stage switch
            {
                Stage.NodeOutage => Chain ? [Fault.Front, Fault.Exit] : [Fault.Exit],
                Stage.CoreExit => [Fault.Core],
                Stage.TunOff => [Fault.Tun],
                _ => []
            };
            if (!wanted.SequenceEqual(r.Drills.Select(d => d.Kind)) || r.Drills.Any(d => !d.Confirmed || !d.Recovered || d.Automatic)) return false;
        }
        return true;
    }
}
public sealed class Evidence(string root)
{
    public static string Name(Stage step) => step switch
    {
        Stage.FirewallBefore => "firewall-before",
        Stage.FirewallAfter => "firewall-after",
        Stage.NodeOutage => "node-outage",
        Stage.CoreExit => "core-exit",
        Stage.TunOff => "tun-off",
        Stage.PostRecovery => "post-recovery",
        Stage.Connectivity => "connectivity",
        _ => throw new InvalidDataException()
    };
    string Folder(Guid id) => Files.Child(root, "verification-runs/" + id.ToString("N"));
    public void Start(Guid id, bool simulated)
    {
        Need(id != Guid.Empty && !Directory.Exists(Folder(id)));
        // Preserve a verified full 3.0.x result before the first quick check replaces its pointer.
        try
        {
            if (!Files.Exists(Files.Child(root, "verification-full.json")) &&
                Files.Exists(Files.Child(root, "verification.json")) && Latest() is { } prior &&
                prior.Simulated == simulated && prior.Coverage() == Coverage.Full)
                Files.Save(Files.Child(root, "verification-full.json"),
                    new { prior.Id, prior.Simulated, Finished = true, Hash = Digest(prior) }, false);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { /* optional history must not block a fresh run */ }
        Directory.CreateDirectory(Folder(id));
        Files.Save(Files.Child(root, "verification.json"), new { Id = id, Simulated = simulated, Finished = false });
    }
    public void Add(Report report) => Files.Save(Files.Child(Folder(report.Run), Name(report.Stage) + ".json"), report, false);
    public void Finish(AuditRun run)
    {
        Files.Save(Files.Child(Folder(run.Id), "result.json"), run, false);
        var pointer = new { run.Id, run.Simulated, Finished = true, Hash = Digest(run) };
        Files.Save(Files.Child(root, "verification.json"), pointer);
        if (run.Coverage() == Coverage.Full)
        {
            try { Files.Save(Files.Child(root, "verification-full.json"), pointer); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* supplemental history only */ }
        }
    }
    public AuditRun Read(Guid id)
    {
        Need(id != Guid.Empty);
        var dir = Folder(id);
        var run = Files.Read(Files.Child(dir, "result.json")).Deserialize<AuditRun>()!;
        Need(run.Id == id && run.Reports.Length <= 6 && run.Reports.Select(r => r.Stage).Distinct().Count() == run.Reports.Length);
        foreach (var r in run.Reports)
        {
            var actual = LocalFile.Read(Files.Child(dir, Name(r.Stage) + ".json"), 1048576);
            Need(r.Run == id && actual.SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(r)));
        }
        return run;
    }
    public AuditRun Latest() => FromPointer("verification.json");
    public AuditRun? LatestFull()
    {
        var path = Files.Child(root, "verification-full.json");
        if (!Files.Exists(path)) return null;
        var run = FromPointer("verification-full.json");
        Need(run.Coverage() == Coverage.Full);
        return run;
    }
    AuditRun FromPointer(string file)
    {
        var pointer = Files.Read(Files.Child(root, file));
        Need(pointer["Finished"]?.GetValue<bool>() == true, "未完成验收");
        var run = Read(pointer["Id"]!.GetValue<Guid>());
        Need(Digest(run) == pointer.Str("Hash") && pointer["Simulated"]?.GetValue<bool>() == run.Simulated);
        return run;
    }
}
public record Progress(Guid Id, Stage Stage, int Number, int Total, int Completed, string Status);
public sealed class Audit(string root, IAuditHost host, TestPlan plan, bool simulated = true, Action<Progress>? progress = null)
{
    internal static readonly Stage[] Required = [Stage.FirewallBefore, Stage.NodeOutage, Stage.TunOff, Stage.CoreExit, Stage.PostRecovery, Stage.FirewallAfter];
    public static readonly string Version = typeof(Audit).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
        .Cast<System.Reflection.AssemblyInformationalVersionAttribute>().Single().InformationalVersion + "-" + Digest(Policy);
    public AuditRun Run(bool full, bool acknowledged = false, CancellationToken stop = default)
    {
        var journal = new Journal(root);
        using var lease = journal.Enter();
        journal.Available();
        Need(!full || acknowledged && host.Elevated, "完整演练需要明确确认与管理员权限");
        return Execute(full, stop);
    }
    // Deployment already holds deployment.lock. Do not reacquire it during automatic acceptance.
    internal Task<bool?> AfterApply(CancellationToken stop)
    {
        using var operation = new FileStream(Files.Child(root, "operation.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        new Journal(root).Available();
        Need(host.Elevated);
        var run = Execute(true, stop);
        return Task.FromResult<bool?>(run.Passed(host.Revision, Version, simulated));
    }
    AuditRun Execute(bool full, CancellationToken stop)
    {
        Need(simulated || host is not Fixture);
        plan.Validate();
        var id = Guid.NewGuid();
        var started = DateTimeOffset.UtcNow;
        var records = new Records(root);
        var evidence = new Evidence(root);
        var history = new JobHistory(root);
        history.Begin(id, full ? Operation.Audit : Operation.Verify, started, full && host.Elevated);
        using var heartbeat = history.KeepAlive(id);
        evidence.Start(id, simulated);
        var connection = new Connectivity(host, plan);
        var drills = new DrillStore(root, host);
        var reports = new List<Report>();
        string revision = "";
        Stage? failure = null;
        int completed = 0;
        bool ipv6 = false;
        bool Step(Stage step)
        {
            int number = full ? (int)step + 1 : 1;
            void Signal(string state)
            {
                var item = new Progress(id, step, number, full ? 7 : 1, completed, state);
                try { records.Event(item); } catch { }
                try { progress?.Invoke(item); } catch { }
            }
            Signal("running");
            using var timing = Timings.Start(root, id, full ? "audit" : "verify", "step." + number);
            Firewall? firewall = null;
            ConnectivityResult? network = null;
            var outcomes = new List<DrillResult>();
            var recovery = new List<ExitAttempt>();
            bool ok = false;
            try
            {
                if (step != Stage.Ipv6) stop.ThrowIfCancellationRequested();
                if (step != Stage.FirewallBefore && step != Stage.Ipv6)
                {
                    if (!full) revision = host.Revision;
                    Need(host.Revision == revision && revision.Length == 64);
                }
                switch (step)
                {
                    case Stage.FirewallBefore:
                    case Stage.FirewallAfter:
                        firewall = host.FirewallCheck(TimeSpan.FromSeconds(step == Stage.FirewallBefore ? 10 : 0));
                        if (step == Stage.FirewallBefore) revision = host.Revision;
                        Need(firewall.Complete && host.Elevated); break;
                    case Stage.Connectivity:
                    case Stage.PostRecovery:
                    case Stage.NodeOutage:
                        network = connection.Verify(); Need(network.Passed);
                        if (step == Stage.NodeOutage)
                        {
                            Need(host.Revision == revision);
                            if (plan.Front.Length > 0) outcomes.Add(drills.Execute(Fault.Front, plan, connection, stop, recovery));
                            Need(host.Revision == revision);
                            outcomes.Add(drills.Execute(Fault.Exit, plan, connection, stop, recovery));
                        }
                        break;
                    case Stage.TunOff: outcomes.Add(drills.Execute(Fault.Tun, plan, connection, stop)); break;
                    case Stage.CoreExit: outcomes.Add(drills.Execute(Fault.Core, plan, connection, stop)); break;
                    case Stage.Ipv6: ipv6 = host.RecheckIpv6(); Need(ipv6); break;
                }
                Need(host.Revision == revision && Regex.IsMatch(revision, @"\A[a-f0-9]{64}\z"));
                ok = true;
            }
            catch (OperationCanceledException) { timing.Cancel(); }
            catch (Exception) { }
            if (ok) { completed++; timing.Pass(); } else failure ??= step;
            Signal(ok ? "passed" : "failed");
            if (step != Stage.Ipv6)
            {
                var report = new Report(id, step, revision, Version, ok, firewall, network, outcomes.ToArray()) { RecoveryAttempts = recovery.ToArray() };
                reports.Add(report); evidence.Add(report);
            }
            return ok;
        }
        if (!full) Step(Stage.Connectivity);
        else if (Step(Stage.FirewallBefore))
        {
            try { if (Step(Stage.NodeOutage) && Step(Stage.TunOff)) Step(Stage.CoreExit); }
            finally { Step(Stage.Ipv6); }
            if (!ipv6)
            {
                var skipped = new Report(id, Stage.PostRecovery, revision, Version, false, null, null, []);
                reports.Add(skipped);
                evidence.Add(skipped);
            }
            if (failure == null && Step(Stage.PostRecovery)) Step(Stage.FirewallAfter);
        }
        var result = new AuditRun(id, revision, Version, DateTimeOffset.UtcNow, simulated, plan.Front.Length > 0, plan.StaticIp != null, ipv6, failure, reports.ToArray());
        evidence.Finish(result);
        try
        {
            heartbeat.Dispose();
            records.Complete(result, started);
            history.Write(id, new { type = result.Failed == null ? "done" : "error", time = result.At });
            if (simulated && result.Failed == null) history.Retain(new HashSet<Guid> { id }, _ => false);
        }
        catch { }
        return evidence.Latest();
    }
}
