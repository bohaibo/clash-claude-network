using System.Security.Principal;
using System.Text.Json.Nodes;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Diagnostics;
using NetworkManager.Core.Maintenance;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Integration;

internal sealed record WorkerDependencies(Func<Guid, CancellationToken, Task> StartFirewallWatch,
    Func<FaultRequest, Identity> StartDrillWatch, Func<Guid, CancellationToken, Task<bool>> StartReconfigureWatch,
    Func<Guid, Task> StopOwned, IRescue Rescue, Func<ReconfigureRequest, Request> ResolveSelection, Action<ImageId> Restart,
    Func<Dictionary<string, string[]>> Cache, Downloads Http, Sync Devices,
    string? Git = null, string? Node = null, string? NpmScript = null);

// No public entry point. The trusted worker must supply its pinned client, owner and supervisors.
internal sealed class WindowsOperations(LocalStore store, Owner owner, EnvironmentView view, string region, WorkerDependencies dependencies)
{
    internal async Task<OperationResult> Execute(ActionRequest request, OperationInputs args, CancellationToken stop,
        Func<DrillStore,Task<bool>>? supervise = null)
    {
        var role = request.Validate();
        using var identity = WindowsIdentity.GetCurrent();
        bool admin = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        Need(admin == view.Admin && admin == (role == WorkerRole.Administrator) && owner.Sid == identity.User!.Value &&
            Files.Names.Equals(owner.Computer, Environment.MachineName) && Files.Names.Equals(view.Root, owner.ClientRoot));
        if (args.Input != null) Need(Topology.Resolve(args.Input).RegionHint == region);
        var supervisor = new WindowsWatch(store, view, dependencies.StartDrillWatch);
        var vault = new Lazy<SnapshotVault>(() => new SnapshotVault(store, owner));
        WindowsTarget target = null!;
        WindowsRuleFiles client = null!;
        var tempProbeDirs = new List<string>();
        target = new WindowsTarget(store, view, region, dependencies.StartFirewallWatch, Accept);
        var settings = new TaskSettings(store.Root, owner.Sid, Environment.ProcessPath!, new WindowsTasks());
        client = new WindowsRuleFiles(target, () => ProfileRegistry.Load(store.Root, dependencies.Cache()));
        var maintenance = new MaintenanceWorker(store.Root, settings, client, dependencies.Http, dependencies.Devices);
        var restore = new WindowsRestore(store, view, settings.RemoveForRestore, dependencies.Restart);
        try
        {
            (Audit? Check, DrillStore? Guard) audit = default;
            if (request.Action is Operation.Verify or Operation.Audit or Operation.RecoverDrill) audit = Acceptance(stop);
            if (supervise != null)
            {
                Need(request.Action == Operation.RecoverDrill);
                return new(await supervise(audit.Guard!));
            }
            IReconfigureWorker? reconfigure = null;
            if (request.Action == Operation.Reconfigure)
            {
                Need(args.Reconfigure != null && args.Reconfigure.Region == region);
                reconfigure = new OwnedReconfiguration(store, vault.Value, target, restore, dependencies.ResolveSelection(args.Reconfigure!),
                    dependencies.StartReconfigureWatch, dependencies.StopOwned, dependencies.Rescue, () =>
                    {
                        var current = target.Observe();
                        Need(current.Running && current.Admin == view.Admin && current.Pipe == view.Pipe && current.Core.SameImage(view.Core));
                        return new WindowsTarget(store, current, region, dependencies.StartFirewallWatch, Accept);
                    }, args.Origins);
            }
            var operations = new Operations(store, vault, new(target, restore, reconfigure, audit.Check, audit.Guard, maintenance, settings), role);
            return await operations.Run(request, args, stop);
        }
        finally
        {
            foreach (var d in tempProbeDirs)
                try { if (Directory.Exists(d)) Directory.Delete(d, true); } catch { }
        }

        Task<bool?> Accept(CancellationToken token) => Acceptance(token).Check.AfterApply(token);
        (Audit Check, DrillStore Guard) Acceptance(CancellationToken token)
        {
            var path = Files.Child(store.Root, "plan.json");
            var record = Files.Read(path);
            var snapshot = request.Action == Operation.RecoverDrill
                ? Files.Leaf(Path.GetFileName(record.Str("snapshot")))
                : vault.Value.Default() ?? throw new InvalidDataException();
            Need(Files.Names.Equals(record.Str("snapshot"), Files.Child(store.Root, "snapshots/" + snapshot)) && record.Str("core_sha256") == view.Core.Hash);
            string stamp = Files.Hash(File.ReadAllBytes(path));
            var files = new RuleFiles(store.Root, client);
            var inventory = files.Capture();
            var input = inventory.Profiles.Single(p => p.Id == inventory.Active).Request;
            var expected = Compiler.Generate(input);
            Need(JsonNode.DeepEquals(expected.Document, input.Effective) && expected.Profile.RegionHint == record.Str("region"));
            var runtime = Files.Text(target.Read()["clash-verge.yaml"]);
            Need(JsonNode.DeepEquals(YamlCodec.Load(runtime), expected.Document));
            var plan = TestPlan.From(expected with { Yaml = runtime });
            var active = target.Observe();
            Need(active.Running && active.Admin == view.Admin && active.Pipe == view.Pipe && active.Core.SameImage(view.Core));
            var auditSupervisor = new WindowsWatch(store, active, dependencies.StartDrillWatch);
            bool Current() => Files.Hash(File.ReadAllBytes(path)) == stamp && files.Capture().InputRevision == inventory.InputRevision;
            Controller Connect()
            {
                var now = target.Observe();
                Need(now.Core.SameImage(active.Core) && now.Pipe == active.Pipe && now.Running);
                var actual = auditSupervisor.Inspect();
                Need(actual.Pid == now.Core.Process.Pid && actual.Birth == now.Core.Process.Birth && actual.Service);
                return new(new WindowsChannel(now.Pipe, now.Core.Process), plan.Candidate.Document.Str("secret"));
            }
            var dir = Directory.CreateDirectory(Files.Child(store.Root, "probe-" + Guid.NewGuid().ToString("N"))).FullName;
            tempProbeDirs.Add(dir);
            var wire = new WindowsProbes(Connect, Current, dir, dependencies.Git, dependencies.Node, dependencies.NpmScript, token);
            var host = new WindowsAudit(store, snapshot, active, plan, wire, auditSupervisor, Connect, token);
            if (request.Action == Operation.RecoverDrill) host.Attach(Guid.ParseExact(request.Target!, "N"), supervise != null);
            return (new Audit(store.Root, host, plan, false), new DrillStore(store.Root, host));
        }
    }
}
