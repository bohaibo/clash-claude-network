using NetworkManager.Core.Configuration;
using NetworkManager.Core.Diagnostics;
using NetworkManager.Core.Maintenance;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Integration;

public enum WorkerRole { Ordinary, Administrator, Local }
public sealed record ActionRequest(Operation Action, string Confirmation, string? Target = null, string? Review = null)
{
    public override string ToString() => Action.ToString();
    public WorkerRole Validate()
    {
        bool review = Review != null;
        Need(!review || Action == Operation.UpdateRules && Review!.Length == 64 && Review.All(char.IsAsciiHexDigitLower));
        if (Action == Operation.Restore) Need(Files.Leaf(Target!) == Target);
        else if (Action is Operation.RecoverSettings or Operation.RecoverRules or Operation.RecoverDrill)
            Need(Guid.TryParseExact(Target, "N", out var id) && id != Guid.Empty && Target == id.ToString("N"));
        else Need(Target == null);
        var expected = Action switch
        {
            Operation.Apply => "APPLY",
            Operation.Restore => Target,
            Operation.Snapshot => "SNAPSHOT",
            Operation.Supplement => "SUPPLEMENT",
            Operation.Reconfigure => "RECONFIGURE",
            Operation.Audit => "AUDIT",
            Operation.RecoverDrill => "RECOVER-DRILL",
            Operation.UpdateRules => review ? "UPDATE-LARGE-DELTA" : "UPDATE",
            Operation.RecoverRules => "RECOVER-RULES",
            Operation.Verify => "VERIFY",
            Operation.RecoverSettings => Target,
            _ => throw new InvalidDataException()
        };
        Need(Confirmation == expected);
        return WorkerRole.Administrator;
    }
}

internal sealed record OperationInputs(Request? Input = null, string? Uid = null, string? Approval = null,
    ReconfigureRequest? Reconfigure = null, Origin[]? Origins = null);
internal sealed record OperationPorts(ITarget Target, IRestoreTarget? Restore = null, IReconfigureWorker? Reconfigure = null,
    Audit? Audit = null, DrillStore? Drill = null, MaintenanceWorker? Updates = null, TaskSettings? Settings = null);
internal sealed record OperationResult(bool Completed, bool? Accepted = null, bool? Synced = null, string? Reference = null, Outcome? Publication = null, bool Skipped = false);

// Executed inside the selected worker. Each subsystem retains its own deployment and journal locks.
internal sealed class Operations(LocalStore store, Lazy<SnapshotVault> vault, OperationPorts ports, WorkerRole role)
{
    readonly string root = store.Root;
    public async Task<OperationResult> Run(ActionRequest request, OperationInputs args, CancellationToken stop = default)
    {
        Need(request.Validate() == role);
        var op = request.Action;
        Need((op == Operation.Apply) == (args.Input != null) && (op == Operation.Apply) == (args.Uid != null));
        Need((op == Operation.Reconfigure) == (args.Reconfigure != null) && (op == Operation.Restore) == (args.Approval != null));
        Need(args.Origins == null || op is Operation.Apply or Operation.Reconfigure);
        using var lease = new FileStream(Files.Child(root, "worker.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var journal = new Journal(root);
        bool Has(string key) => Files.Exists(Files.Child(root, key));
        var settings = journal.Pending("task");
        var rules = journal.Pending("rules");
        Need(journal.Pending("app") == null && !Has("reconfigure-active.json") && !Has("guard-active.json") && !Has("nested-firewall.json"));
        Need(!Has("restore-pending.json") || op == Operation.Restore);
        if (settings != null) Need(op is Operation.RecoverSettings or Operation.RecoverRules or Operation.RecoverDrill);
        if (rules != null) Need(op is Operation.UpdateRules or Operation.RecoverRules or Operation.RecoverDrill);
        if (op is Operation.RecoverRules or Operation.RecoverSettings)
            Need((op == Operation.RecoverRules ? rules : settings)?.ToString("N") == request.Target);
        if (op == Operation.RecoverDrill)
        {
            var dir = Files.Child(root, "tun-drills/" + request.Target);
            DrillStore.RequireRetry(dir);
        }
        if (op == Operation.Apply)
        {
            Files.Leaf(args.Uid!);
            Topology.Resolve(args.Input!);
        }
        if (op == Operation.Restore)
        {
            Need(ports.Restore != null);
            vault.Value.Verify(request.Target!);
            if (Has("restore-pending.json"))
                Need(Files.Read(Files.Child(root, "restore-pending.json")).Str("checkpoint") == args.Approval);
        }
        Need(op switch
        {
            Operation.RecoverSettings => ports.Settings != null,
            Operation.Verify or Operation.Audit => ports.Audit != null,
            Operation.RecoverDrill => ports.Drill != null,
            Operation.RecoverRules or Operation.UpdateRules => ports.Updates != null,
            Operation.Reconfigure => ports.Reconfigure != null,
            _ => true
        });
        string? node = null;
        if (op is Operation.Supplement or Operation.Reconfigure or Operation.Audit or Operation.Verify or Operation.UpdateRules)
        {
            var plan = Files.Read(Files.Child(root, "plan.json"));
            node = plan.Str("node");
            Need(node.Length > 0 && plan["locally_verified"]?.GetValue<bool>() == true);
            if (rules == null)
            {
                var image = new ClientImage(ports.Target.Read());
                Need(image.Current == plan.Str("subscription_uid") && ClientMerge.Wrapper(image.Previous(image.Current)).Node == node);
            }
        }
        stop.ThrowIfCancellationRequested();
        var history = new JobHistory(root);
        var id = Guid.NewGuid();
        history.Begin(id, op, DateTimeOffset.UtcNow, role == WorkerRole.Administrator);
        bool success = false, cancelled = false;
        var detail = JobDetail.None;
        var failure = JobFailure.None;
        try
        {
            using var heartbeat = history.KeepAlive(id);
            var result = await Dispatch();
            success = result.Completed;
            failure = result.Publication?.Failure ?? JobFailure.None;
            detail = result switch
            {
                { Publication.NeedsRecovery: true } => JobDetail.RecoveryPending,
                { Publication: { Committed: true, ClientRestored: false } } => JobDetail.ClientRestart,
                { Accepted: false } => JobDetail.AcceptanceFailed,
                { Synced: false } => JobDetail.SyncFailed,
                { Skipped: true } => JobDetail.Skipped,
                { Reference: not null } when op == Operation.UpdateRules => JobDetail.NeedsReview,
                _ => JobDetail.None
            };
            return result;
        }
        catch (OperationCanceledException) { cancelled = true; throw; }
        catch (Exception error) { failure = JobHistory.Classify(error); throw; }
        finally
        {
            // A logging fault after commit must never repeat the operation.
            try { history.End(id, success, cancelled, detail, failure); } catch { store.Log(EventCode.Failure); }
        }
        async Task<OperationResult> Dispatch()
        {
            Deployment Deployment() => new(store, vault.Value, ports.Target);
            switch (op)
            {
                case Operation.Apply:
                    var outcome = await Deployment().Run(args.Input!, args.Uid!, stop: stop, origins: args.Origins,
                        report: stage => history.Report(id, stage));
                    return new(outcome.Committed, outcome.Accepted, Publication: outcome);
                case Operation.Supplement:
                    history.ReportStep(id, "检查当前配置", 1, 3);
                    await Deployment().Supplement(vault.Value.Default()!, node!, stop);
                    history.ReportStep(id, "补充系统与防火墙设置", 2, 3);
                    history.ReportStep(id, "复核状态", 3, 3);
                    return new(true);
                case Operation.Snapshot:
                    using (var held = new FileStream(Files.Child(root, "deployment.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                    {
                        journal.Available();
                        history.ReportStep(id, "读取客户端与系统状态", 1, 3);
                        var prior = new ClientImage(ports.Target.Read());
                        var capture = await ports.Target.Manual(stop);
                        var actual = new ClientImage(ports.Target.Read());
                        Need(prior.Revision == actual.Revision && ports.Target.Read().All(pair => capture.Client.TryGetValue(pair.Key, out var data) && data.SequenceEqual(pair.Value)));
                        var script = actual.Previous(actual.Current);
                        if (script.Contains(ClientMerge.Marker))
                        {
                            var wrapper = ClientMerge.Wrapper(script);
                            Need(!wrapper.Suffix);
                            capture = capture with { Configured = true, Node = wrapper.Node };
                        }
                        history.ReportStep(id, "生成校验快照", 2, 3);
                        stop.ThrowIfCancellationRequested();
                        var savedId = vault.Value.Manual(capture);
                        history.ReportStep(id, "完成保存", 3, 3);
                        return new(true, Reference: savedId);
                    }
                case Operation.Restore:
                    var name = request.Target!;
                    void OnRestoreStep(Step step, int number, int total) => history.ReportRestore(id, step, number, total);
                    var restored = Has("restore-pending.json") ? vault.Value.Resume(name, ports.Restore!, OnRestoreStep) :
                        vault.Value.Execute(name, name, args.Approval!, ports.Restore!, OnRestoreStep);
                    return new(restored.Complete, Reference: restored.Pending?.ToString());
                case Operation.Reconfigure:
                    history.ReportStep(id, "准备并还原基线", 1, 2);
                    var change = await vault.Value.Reconfigure(args.Reconfigure!, ports.Reconfigure!, stop);
                    history.ReportStep(id, "重新应用当前配置", 2, 2);
                    return new(change.Applied, Reference: change.Guard.ToString());
                case Operation.Audit:
                case Operation.Verify:
                    var run = ports.Audit!.Run(op == Operation.Audit, op == Operation.Audit, stop);
                    bool ok = run.Passed(run.Revision, Audit.Version, run.Simulated);
                    return new(ok, run.Simulated || op == Operation.Verify ? null : ok, Reference: run.Id.ToString("N"));
                case Operation.RecoverDrill:
                    history.ReportStep(id, "恢复演练状态", 1, 2);
                    ports.Drill!.Retry(Guid.ParseExact(request.Target!, "N"));
                    history.ReportStep(id, "确认恢复完成", 2, 2);
                    return new(true);
                case Operation.UpdateRules:
                    history.ReportStep(id, "检查当前规则与来源", 1, 3);
                    if (rules.HasValue)
                    {
                        Need(request.Review == null);
                        ports.Updates!.RecoverRules(rules.Value);
                    }
                    history.ReportStep(id, "下载校验并更新规则", 2, 3);
                    var update = await ports.Updates!.Manual(request.Review, stop);
                    history.ReportStep(id, "同步状态", 3, 3);
                    return new(update.Ticket == null && update.State != "关联已变化", Synced: update.SyncFailed ? false : null, Reference: update.Ticket, Skipped: update.State == "关联已变化");
                case Operation.RecoverRules:
                    history.ReportStep(id, "核对并恢复规则事务", 1, 2);
                    ports.Updates!.RecoverRules(rules!.Value);
                    history.ReportStep(id, "恢复完成", 2, 2);
                    return new(true);
                case Operation.RecoverSettings:
                    history.ReportStep(id, "核对并恢复定时任务设置", 1, 2);
                    ports.Settings!.Recover(settings!.Value);
                    history.ReportStep(id, "恢复完成", 2, 2);
                    return new(true);
                default: throw new InvalidDataException();
            }
        }
    }
}
