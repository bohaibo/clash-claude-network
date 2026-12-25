using System.Text;
using System.Text.Json.Nodes;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Integration.Check;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Integration;

public enum Scenario
{
    Normal, ChangedSubscription, OldRules, InterruptedWrite, RestartFailed, FirewallFailure,
    CoreRejected, NewProcess, MissingGeo, GuardFailure, FailedRollback, AcceptanceFailed, DisabledService, Reconfigure
}

public sealed record Simulation(Outcome Result, string[] Steps, bool BaselineKept, bool FilesRestored, bool HasStamp, bool HasJournal);

public static class Rehearsal
{
    sealed class Target(Scenario fault, string root) : ITarget, Maintenance.IRuleFiles
    {
        public List<string> Steps { get; } = [];
        public Dictionary<string, byte[]> ClientFiles() => Read();
        public Maintenance.RuleContext Context() => ProfileRegistry.Load(root, new());
        public void ReplaceClient(string path, byte[]? expected, byte[]? value) => Replace(path, expected, value);
        public void Check(string yaml) => That(VerifyAsync(yaml, default).Result);
        public void ReloadAndConfirm(Candidate expected) => Confirm(expected, default).GetAwaiter().GetResult();
        public Dictionary<string, byte[]> Fileset = OfflineExample.Sample().Client;
        static readonly ImageId Desktop = new(new(112, 1), @"C:\Fixture\clash-verge.exe", new('A', 64));
        ImageId? desktop = Desktop;
        int written;
        public EnvironmentView Observe() => EnvironmentView.Inspect(OfflineExample.Synthetic.ClientRoot,
            new ImageId?[] { new(new(121, 2), @"C:\Fixture\verge-mihomo.exe", new('B', 64)), desktop }.OfType<ImageId>(),
            ["verge-mihomo-demo"], true, fault != Scenario.DisabledService);
        public Dictionary<string, byte[]> Read() => Fileset.ToDictionary(x => x.Key, x => x.Value.ToArray(), Files.Names);
        public bool HasGeoSite => fault != Scenario.MissingGeo;
        public Task<Dictionary<string, byte[]>> Additional(Verified original, CancellationToken stop) => Task.FromResult(new Dictionary<string, byte[]>());
        public bool HasGeoIp => true;
        public Task<bool> VerifyAsync(string yaml, CancellationToken stop)
        {
            Steps.Add("内核校验");
            return Task.FromResult(fault != Scenario.CoreRejected && YamlCodec.Load(yaml).Str("mode") == "rule");
        }
        public Task<Capture> Manual(CancellationToken stop)
        {
            Steps.Add("手动快照");
            return Task.FromResult(new Capture(Read(), OfflineExample.Sample().Records));
        }
        public Task<Capture> Capture(CancellationToken stop)
        {
            Steps.Add("首次基线");
            return Task.FromResult(new Capture(Read(), OfflineExample.Sample().Records));
        }
        public Task Native(NativeStep step, string folder, Verified? point, CancellationToken stop)
        {
            Steps.Add(step switch
            {
                NativeStep.Preflight or NativeStep.ReapplyCheck => "预检",
                NativeStep.System => "系统设置",
                NativeStep.Firewall => "防火墙",
                NativeStep.Recheck => "网卡复核",
                NativeStep.Audit => "双存储复核",
                NativeStep.Supplement => "补充",
                _ => throw new InvalidOperationException()
            });
            if (step == NativeStep.Firewall && fault is Scenario.FirewallFailure or Scenario.FailedRollback) throw new IOException();
            return Task.CompletedTask;
        }
        public Task Stop(ImageId image, CancellationToken stop)
        {
            Steps.Add("关闭客户端");
            desktop = fault == Scenario.NewProcess ? Desktop with { Process = new(112, 999) } : null;
            if (fault == Scenario.ChangedSubscription) Fileset["profiles/s.yaml"] = OfflineExample.Bytes("proxies: []");
            return Task.CompletedTask;
        }
        public void Restart(ImageId image)
        {
            Steps.Add("重启客户端");
            if (fault == Scenario.RestartFailed) throw new IOException();
            desktop = Desktop with { Process = new(221, 7) };
        }
        public Task Watch(Guid token, CancellationToken stop)
        {
            Steps.Add("看护就绪");
            if (fault == Scenario.GuardFailure) throw new IOException();
            return Task.CompletedTask;
        }
        public Task Reload(string yaml, CancellationToken stop)
        {
            Steps.Add("管道重载");
            return Task.CompletedTask;
        }
        public void Replace(string key, byte[]? before, byte[]? after)
        {
            if (++written == 3 && fault == Scenario.InterruptedWrite) throw new IOException();
            That(before == null ? !Fileset.ContainsKey(key) : Fileset[key].SequenceEqual(before));
            if (after == null) Fileset.Remove(key); else Fileset[key] = after.ToArray();
        }
        Candidate? applied;
        public Task Confirm(Candidate expected, CancellationToken stop)
        {
            Steps.Add("活动规则核对");
            applied = expected;
            var rows = new JsonArray();
            foreach (string line in expected.Document.Strings("rules"))
            {
                var p = line.Split(',');
                rows.Add(new JsonObject { ["type"] = p[0], ["payload"] = p[0] == "MATCH" ? "" : p[1], ["proxy"] = p[0] == "MATCH" ? p[1] : p[2] });
            }
            if (fault == Scenario.OldRules) rows[0]!["proxy"] = "REJECT";
            var config = YamlCodec.Load(Files.Text(Fileset["clash-verge.yaml"]));
            var map = new JsonObject();
            foreach (var node in config.Rows("proxies")) map[node.Str("name")] = node.Copy();
            map[Group] = new JsonObject { ["all"] = new JsonArray(expected.Profile.Node), ["now"] = expected.Profile.Node };
            Confirmation.Verify(expected, config, new JsonObject { ["proxies"] = map }, new JsonObject { ["rules"] = rows });
            return Task.CompletedTask;
        }
        public async Task<bool?> Accept(CancellationToken stop)
        {
            Steps.Add("验收请求");
            var host = new Diagnostics.Fixture(fault == Scenario.AcceptanceFailed ? Diagnostics.Example.FinalFirewall : Diagnostics.Example.Normal, applied!);
            var result = await new Diagnostics.Audit(root, host, host.Plan).AfterApply(stop);
            Steps.Add(result == true ? "样例六阶段通过" : "样例验收未通过");
            return result == true ? null : false;
        }
        public bool Run(RescueAction action, Verified original, TimeSpan limit)
        {
            That(action == RescueAction.FirewallOnly);
            Steps.Add("仅撤销防火墙");
            return fault != Scenario.FailedRollback;
        }
    }
    public static async Task<bool> RecoverSettings(LocalStore parent)
    {
        var install = Files.Child(parent.Root, "restart-" + Guid.NewGuid().ToString("N"));
        var store = new LocalStore(install);
        var tasks = new Maintenance.Preview.Tasks();
        var settings = new Maintenance.TaskSettings(store.Root, "fixture", "fixture.exe", tasks);
        settings.Save(new());
        // Restart between the durable commit and removal of the pending marker.
        var commit = Directory.GetFiles(Files.Child(store.Root, "task-updates"), "committed.json", SearchOption.AllDirectories).Single();
        var id = Guid.ParseExact(Path.GetFileName(Path.GetDirectoryName(commit))!, "N").ToString("N");
        File.Copy(commit, Files.Child(store.Root, "schedule-pending.json"));
        var reopened = new LocalStore(install);
        var vault = new Lazy<SnapshotVault>(() => new(reopened, OfflineExample.Synthetic));
        var fresh = new Maintenance.TaskSettings(reopened.Root, "fixture", "fixture.exe", tasks);
        var ports = new OperationPorts(new Target(Scenario.Normal, reopened.Root), Settings: fresh);
        var local = new Operations(reopened, vault, ports, WorkerRole.Local);
        var action = new ActionRequest(Operation.RecoverSettings, id, id);
        async Task Deny(Operations worker, ActionRequest request)
        {
            try { await worker.Run(request, new()); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException();
        }
        var admin = new Operations(reopened, vault, ports, WorkerRole.Administrator);
        await Deny(local, action);
        await Deny(admin, new(Operation.Snapshot, "SNAPSHOT"));
        var other = Guid.NewGuid().ToString("N");
        await Deny(admin, new(Operation.RecoverSettings, other, other));
        That(!Directory.Exists(Files.Child(store.Root, "gui/jobs")));
        var result = await admin.Run(action, new());
        await Deny(admin, action);
        var logs = new Diagnostics.Records(reopened.Root);
        var job = new Diagnostics.JobHistory(reopened.Root).Load(logs.Recent(Diagnostics.FolderKind.Jobs).Single());
        return !vault.IsValueCreated && result.Completed && fresh.Matches(new()) && job.EndEvent && job.Exit == 0 &&
            new Maintenance.Journal(reopened.Root).Pending("task") == null;
    }
    public static async Task<Simulation> Run(LocalStore parent, Scenario fault = Scenario.Normal)
    {
        string root = Files.Child(parent.Root, "integration-lab");
        Directory.CreateDirectory(root);
        string folder = Files.Child(root, Guid.NewGuid().ToString("N"));
        var store = new LocalStore(folder);
        try
        {
            var vault = new SnapshotVault(store, OfflineExample.Synthetic);
            var host = new Target(fault, store.Root);
            var input = Samples.Input(1);
            host.Fileset["profiles.yaml"] = OfflineExample.Bytes("current: a\nitems:\n- {uid: a, name: Sample, type: remote, file: s.yaml}\n");
            host.Fileset["profiles/s.yaml"] = OfflineExample.Bytes(YamlCodec.Dump(input.Sources.Single().Profile));
            host.Fileset["clash-verge.yaml"] = OfflineExample.Bytes(YamlCodec.Dump(input.Effective));
            var original = new ClientImage(host.Read());
            input = input with { Sources = original.Sources(), Effective = original.Effective };
            var operations = new Operations(store, new Lazy<SnapshotVault>(() => vault), new(host), WorkerRole.Administrator);
            var result = (await operations.Run(new(Operation.Apply, "APPLY"), new(input, "demo"))).Publication!;
            if (fault == Scenario.Normal)
            {
                var records = new Diagnostics.Records(store.Root);
                var history = new Diagnostics.JobHistory(store.Root);
                var job = records.Recent(Diagnostics.FolderKind.Jobs).Single(id => history.Load(id).Action == Operation.Apply);
                var stages = records.Events(job).Where(row => row["type"]?.ToString() == "apply-step")
                    .Select(row => row["stage"]?.ToString());
                That(stages.SequenceEqual(Enum.GetNames<Diagnostics.ApplyStage>()));
            }
            var id = vault.Default()!;
            var baseline = vault.Verify(id);
            if (fault == Scenario.Reconfigure)
            {
                That(result.Committed);
                host.Steps.Clear();
                var restore = new DetachedClient(host.Fileset) { Regenerated = host.Fileset["profiles/demo.yaml"].ToArray() };
                var worker = new OwnedReconfiguration(store, vault, host, restore, input, (_, _) => Task.FromResult(true), _ => Task.CompletedTask, host);
                var runner = new Operations(store, new Lazy<SnapshotVault>(() => vault), new(host, Reconfigure: worker), WorkerRole.Administrator);
                var stamp = Files.Read(Files.Child(store.Root, "plan.json"));
                var job = new ReconfigureRequest(id, "chain", "demo", stamp.Str("region"), stamp.Str("configuration_id"));
                var completed = await runner.Run(new(Operation.Reconfigure, "RECONFIGURE"), new(Reconfigure: job));
                That(completed.Completed && restore.Calls.Contains(Step.ConfirmRuntime) && worker.Result != null);
                result = worker.Result!;
                host.Steps.Add("恢复原始配置后重新应用");
            }
            if (result.Committed && fault == Scenario.Normal)
            {
                await operations.Run(new(Operation.Supplement, "SUPPLEMENT"), new());
                var saved = await operations.Run(new(Operation.Snapshot, "SNAPSHOT"), new());
                That(saved.Reference != null && vault.Verify(saved.Reference!) is { Kind: "manual", Node: "chain" });
                var editor = new Maintenance.BypassService(store.Root, host, (_, _, _) => Task.FromResult(new CleanupReport(0, 0, true, true)));
                var change = await editor.Save(editor.Load().Revision, [new("fixture", "示例", true, [], ["+.office.invalid"], [])]);
                That(change.Published && change.Cleanup?.Complete == true && Files.Text(host.Fileset["clash-verge.yaml"]).Contains("office.invalid"));
                var auditHost = new Diagnostics.Fixture(candidate: Compiler.Generate(input with { Bypass = change.State.Rules }));
                var verify = new Operations(store, new Lazy<SnapshotVault>(() => vault), new(host, Audit: new Diagnostics.Audit(store.Root, auditHost, auditHost.Plan)), WorkerRole.Administrator);
                var check = await verify.Run(new(Operation.Verify, "VERIFY"), new());
                That(check.Completed && check.Accepted == null);
                host.Steps.Add("手动快照、分组发布与连通性复核");
            }
            bool kept = Files.Text(baseline.Client["profiles.yaml"]) == original.Text("profiles.yaml") && vault.Default() == id;
            return new(result, host.Steps.ToArray(), kept, original.Revision == new ClientImage(host.Read()).Revision,
                File.Exists(Files.Child(store.Root, "plan.json")), baseline.Records.ContainsKey("client-changes.json"));
        }
        finally
        {
            Files.CheckTree(folder);
            Directory.Delete(folder, true);
        }
    }
}
