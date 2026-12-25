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
                    await Deployment().Supplement(vault.Value.Default()!, node!, stop);
                    return new(true);
                case Operation.Snapshot:
                    using (var held = new FileStream(Files.Child(root, "deployment.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                    {
                        journal.Available();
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
                        stop.ThrowIfCancellationRequested();
                        return new(true, Reference: vault.Value.Manual(capture));
                    }
                case Operation.Restore:
                    var name = request.Target!;
                    var restored = Has("restore-pending.json") ? vault.Value.Resume(name, ports.Restore!) :
                        vault.Value.Execute(name, name, args.Approval!, ports.Restore!);
                    return new(restored.Complete, Reference: restored.Pending?.ToString());
                case Operation.Reconfigure:
                    var change = await vault.Value.Reconfigure(args.Reconfigure!, ports.Reconfigure!, stop);
                    return new(change.Applied, Reference: change.Guard.ToString());
                case Operation.Audit:
                case Operation.Verify:
                    var run = ports.Audit!.Run(op == Operation.Audit, op == Operation.Audit, stop);
                    bool ok = run.Passed(run.Revision, Audit.Version, run.Simulated);
                    return new(ok, run.Simulated || op == Operation.Verify ? null : ok, Reference: run.Id.ToString("N"));
                case Operation.RecoverDrill:
                    ports.Drill!.Retry(Guid.ParseExact(request.Target!, "N")); return new(true);
                case Operation.UpdateRules:
                    if (rules.HasValue)
                    {
                        Need(request.Review == null);
                        ports.Updates!.RecoverRules(rules.Value);
                    }
                    var update = await ports.Updates!.Manual(request.Review, stop);
                    return new(update.Ticket == null && update.State != "关联已变化", Synced: update.SyncFailed ? false : null, Reference: update.Ticket, Skipped: update.State == "关联已变化");
                case Operation.RecoverRules:
                    ports.Updates!.RecoverRules(rules!.Value); return new(true);
                case Operation.RecoverSettings:
                    ports.Settings!.Recover(settings!.Value); return new(true);
                default: throw new InvalidDataException();
            }
        }
    }
}
