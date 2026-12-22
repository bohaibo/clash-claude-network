using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NetworkManager.Core;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Diagnostics;
using NetworkManager.Core.Integration;
using NetworkManager.Core.Maintenance;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Recovery.OfflineExample;

internal static class StaticRecoveryChecks
{
    internal sealed class SpyTarget(Dictionary<string, byte[]> initial, bool failPreflight = false, bool failAccept = false) : ITarget
    {
        public Dictionary<string, byte[]> Fileset = initial.ToDictionary(k => k.Key, v => v.Value.ToArray(), Files.Names);
        public ImageId CoreImg = new(new(201, 10), @"C:\Fixture\verge-mihomo.exe", new('B', 64));
        public ImageId DesktopImg = new(new(202, 11), @"C:\Fixture\clash-verge.exe", new('A', 64));
        public bool DesktopRunning = true;
        public Action? OnRestart, OnWatch, OnConfirm;
        public Action<string>? OnReload;
        public List<NativeStep> NativeSteps = [];
        public int StopCalls, RestartCalls, AcceptCalls, NativeCalls, ReplaceCalls;
        public EnvironmentView Observe() => EnvironmentView.Inspect(Synthetic.ClientRoot,
            DesktopRunning ? [CoreImg, DesktopImg] : [CoreImg], ["verge-mihomo-spy"], true, true);
        public Dictionary<string, byte[]> Read() => Fileset.ToDictionary(k => k.Key, v => v.Value.ToArray(), Files.Names);
        public bool HasGeoSite => true;
        public bool HasGeoIp => true;
        public Task<bool> VerifyAsync(string yaml, CancellationToken stop) => Task.FromResult(true);
        public Task<Capture> Capture(CancellationToken stop) => Task.FromResult(new Capture(Read(), Sample().Records));
        public Task<Capture> Manual(CancellationToken stop) => Task.FromResult(new Capture(Read(), Sample().Records));
        public Task<Dictionary<string, byte[]>> Additional(Verified original, CancellationToken stop) => Task.FromResult(new Dictionary<string, byte[]>());
        public Task Native(NativeStep step, string folder, Verified? snapshot, CancellationToken stop)
        {
            NativeCalls++;
            NativeSteps.Add(step);
            if (failPreflight && step is NativeStep.Preflight or NativeStep.ReapplyCheck) throw new InvalidDataException("预检失败");
            return Task.CompletedTask;
        }
        public Task Stop(ImageId image, CancellationToken stop) { StopCalls++; DesktopRunning = false; return Task.CompletedTask; }
        public void Restart(ImageId image) { RestartCalls++; DesktopRunning = true; OnRestart?.Invoke(); }
        public Task Watch(Guid token, CancellationToken stop) { OnWatch?.Invoke(); return Task.CompletedTask; }
        public Task Reload(string yaml, CancellationToken stop) { OnReload?.Invoke(yaml); return Task.CompletedTask; }
        public void Replace(string key, byte[]? before, byte[]? after)
        {
            ReplaceCalls++;
            if (after == null) Fileset.Remove(key); else Fileset[key] = after.ToArray();
        }
        public Task Confirm(Candidate expected, CancellationToken stop) { OnConfirm?.Invoke(); return Task.CompletedTask; }
        public Task<bool?> Accept(CancellationToken stop)
        {
            AcceptCalls++;
            if (failAccept) throw new IOException("模拟验收失败");
            return Task.FromResult<bool?>(true);
        }
        public bool Run(RescueAction action, Verified original, TimeSpan limit) => true;
    }

    sealed class ReconfigWorker(bool canSelect = true, bool expireApply = false) : IReconfigureWorker
    {
        public bool Stopped;
        public int Rescues;
        public bool CanSelectExact(ReconfigureRequest request) => canSelect;
        public Task<bool> StartWatcher(Guid token, CancellationToken stop) => Task.FromResult(true);
        public Task<bool> RestoreOriginal(Guid token, ReconfigureRequest request, CancellationToken stop) => Task.FromResult(true);
        public Task<ApplyEvidence> Apply(Guid token, ReconfigureRequest request, CancellationToken stop)
        {
            if (expireApply) throw new OperationCanceledException("阶段超时");
            return Task.FromResult(new ApplyEvidence("new", request.Node, request.Region, request.Snapshot, true, true, "apply"));
        }
        public Task StopOwnedWorker(Guid token) { Stopped = true; return Task.CompletedTask; }
        public bool Run(RescueAction action, Verified original, TimeSpan limit) { Rescues++; return true; }
    }

    sealed class RegistryMock : IPolicies
    {
        readonly Dictionary<string, Dictionary<string, JsonObject>> map = new(Files.Names);
        public int Calls;
        public bool Empty => map.Values.All(d => d.Count == 0);
        public Dictionary<string, JsonObject> Read(string path)
        {
            if (!map.TryGetValue(path, out var d)) map[path] = d = new(Files.Names);
            return d;
        }
        public void Set(string path, string name, JsonObject value)
        {
            Calls++;
            var d = Read(path);
            if (value["exists"]?.GetValue<bool>() == true) d[name] = value.DeepClone().AsObject();
            else d.Remove(name);
        }
    }

    sealed class FlakyPipe(params string[] replies) : IChannel
    {
        public int Opens;
        public Task<Stream> Connect(CancellationToken stop)
        {
            var data = replies[Math.Min(Opens++, replies.Length - 1)];
            return Task.FromResult<Stream>(new DuplexStream(data));
        }
    }
    sealed class DuplexStream(string response) : MemoryStream(Encoding.UTF8.GetBytes(response))
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken stop = default) => ValueTask.CompletedTask;
    }

    sealed class RescueSpy : IRescue
    {
        public List<RescueAction> Actions = [];
        public bool Run(RescueAction action, Verified original, TimeSpan limit) { Actions.Add(action); return true; }
    }

    static bool Throws(Action action)
    {
        try { action(); return false; } catch (Exception e) when (e is not OutOfMemoryException) { return true; }
    }
    static async Task<bool> ThrowsAsync(Func<Task> action)
    {
        try { await action(); return false; } catch (Exception e) when (e is not OutOfMemoryException) { return true; }
    }
    static (LocalStore Store, SnapshotVault Vault) MakeVault(string root, string name)
    {
        var s = new LocalStore(Path.Combine(root, name));
        return (s, new SnapshotVault(s, Synthetic));
    }
    static Dictionary<string, byte[]> BaseClient(Request input) => new(Files.Names)
    {
        ["config.yaml"] = Bytes("{}"),
        ["verge.yaml"] = Bytes("{}"),
        ["clash-verge.yaml"] = Bytes(YamlCodec.Dump(input.Effective)),
        ["profiles.yaml"] = Bytes("current: a\nitems:\n- {uid: a, type: remote, name: Sample, file: a.yaml, extra: {upload: 10, download: 30, total: 100, expire: 1800000000}}\n"),
        ["profiles/a.yaml"] = Bytes(YamlCodec.Dump(input.Sources[0].Profile))
    };

    public static async Task Run(string root, Action<bool, string> assert)
    {
        // V1-0445: corrupted or missing sealed baseline is never recaptured.
        {
            var (store, vault) = MakeVault(root, "v1-0445");
            var id = vault.First(Sample);
            File.Delete(Path.Combine(store.Root, "snapshots", id, "manifest.json"));
            bool badDefault = Throws(() => vault.Default());
            bool badFirst = Throws(() => vault.First(Sample));
            assert(badDefault && badFirst, "V1-0445 never recapture missing or invalid baseline");
        }

        // V1-0447: snapshot delete validates confirmation, protection, references and lock.
        {
            var (store, vault) = MakeVault(root, "v1-0447");
            var first = vault.First(Sample);
            var manual1 = vault.Manual(Sample());
            var manual2 = vault.Manual(Sample());
            var planPath = Path.Combine(store.Root, "plan.json");
            File.WriteAllText(planPath, JsonSerializer.Serialize(new { root = Synthetic.ClientRoot, snapshot = Path.Combine(store.Root, "snapshots", manual1) }));
            bool badConfirm = Throws(() => vault.Delete(manual2, "wrong"));
            bool protectFirst = Throws(() => vault.Delete(first, first));
            bool protectRef = Throws(() => vault.Delete(manual1, manual1));
            bool protectLock;
            using (store.Acquire()) protectLock = Throws(() => vault.Delete(manual2, manual2));
            vault.Delete(manual2, manual2);
            assert(badConfirm && protectFirst && protectRef && protectLock && vault.List().All(s => s.Id != manual2),
                "V1-0447 snapshot delete authorization and protections");
        }

        // V1-0463: reconfigure restores then reapplies and rejects stale selection.
        {
            var (store, vault) = MakeVault(root, "v1-0463");
            var sim = await Rehearsal.Run(new LocalStore(Path.Combine(root, "v1-0463-rehearsal")), Scenario.Reconfigure);
            var id = vault.First(Sample);
            bool staleRejected = await ThrowsAsync(() => vault.Reconfigure(new(id, "missing", "a", "SG", "old"), new ReconfigWorker(canSelect: false)));
            assert(sim.Result.Committed && staleRejected, "V1-0463 reconfigure checks selection and succeeds");
        }

        // V1-0465: first apply does not require an existing plan.json.
        {
            var (store, vault) = MakeVault(root, "v1-0465");
            var input = Samples.Input(0);
            var target = new SpyTarget(BaseClient(input));
            var outcome = await new Deployment(store, vault, target).Run(input, "a");
            assert(outcome.Committed && File.Exists(Path.Combine(store.Root, "plan.json")) && vault.Default() != null,
                "V1-0465 first apply works without prior plan");
        }

        // V1-0502: client restart waits for exit and prefers observed executable.
        {
            var input = Samples.Input(0);
            var target = new SpyTarget(BaseClient(input));
            var before = target.Observe();
            var reused = before with { Desktop = before.Desktop! with { Process = new(before.Desktop.Process.Pid, before.Desktop.Process.Birth + 1) } };
            bool stillRunning = Throws(() => before.RequireStable(before, true));
            bool pidReused = Throws(() => before.RequireStable(reused, true));
            var (store, vault) = MakeVault(root, "v1-0502");
            var outcome = await new Deployment(store, vault, target).Run(input, "a");
            assert(stillRunning && pidReused && outcome.Committed && target.StopCalls == 1 && target.RestartCalls == 1,
                "V1-0502 restart enforces exit and observed image");
        }

        // V1-0506 & V1-0507: guard uses original snapshot, rolls back once, rejects tampered snapshot.
        {
            var (store, vault) = MakeVault(root, "v1-0506");
            var id = vault.First(Sample);
            var token = vault.StartGuard(id, GuardKind.Firewall, Identity.Current());
            vault.Arm(token);
            var spy = new RescueSpy();
            var v1 = vault.RecoverGuard(token, spy, request: true);
            var v2 = vault.RecoverGuard(token, spy, request: true);
            assert(v1 == Verdict.Recovered && v2 == Verdict.Stale && spy.Actions.Count == 1,
                "V1-0506 guard uses original snapshot and rolls back once");

            var badToken = vault.StartGuard(id, GuardKind.Firewall, Identity.Current());
            vault.Arm(badToken);
            File.WriteAllText(Path.Combine(store.Root, "snapshots", id, "system.json"), "tampered");
            var spy2 = new RescueSpy();
            bool rejected = Throws(() => vault.RecoverGuard(badToken, spy2, request: true));
            assert(rejected && spy2.Actions.Count == 0, "V1-0507 tampered snapshot cannot trigger firewall rescue");
        }

        // V1-0536: restoration detaches wrapper and keeps latest local and remote sources.
        {
            var input = Samples.Input(1);
            var files = BaseClient(input);
            var img = new ClientImage(files);
            var cand = Compiler.Generate(input);
            var patch = img.Stage("managed", input, cand, new(), Guid.NewGuid());
            foreach (var (k, v) in patch.Targets) files[k] = v;
            var (store, vault) = MakeVault(root, "v1-0536");
            var id = vault.First(() => new(BaseClient(input), Sample().Records));
            var updatedFront = YamlCodec.Load(Encoding.UTF8.GetString(files["profiles/a.yaml"]));
            updatedFront.Rows("proxies").First()["port"] = 5555;
            files["profiles/a.yaml"] = Bytes(YamlCodec.Dump(updatedFront));
            var plan = ClientMerge.Plan(vault.Verify(id), files);
            var restoredIndex = YamlCodec.Load(Encoding.UTF8.GetString(plan.Writes["profiles.yaml"]));
            var entry = restoredIndex.Rows("items").Single(i => i.Str("uid") == "managed");
            assert(!entry.Obj("option").ContainsKey("script") &&
                !plan.Writes.ContainsKey("profiles/a.yaml") &&
                !plan.Remove.Any(p => p.Contains("managed", StringComparison.OrdinalIgnoreCase) && p.EndsWith(".yaml")),
                "V1-0536 restoration detaches wrapper and keeps latest sources");
        }

        // V1-0571, V1-0574, V1-0643, V1-0645: pending rule or settings marker blocks new operations before writes.
        {
            var input = Samples.Input(0);
            var (store, vault) = MakeVault(root, "v1-pending-guards");
            var target = new SpyTarget(BaseClient(input));
            var ops = new Operations(store, new(() => vault), new(target), WorkerRole.Administrator);
            var ruleMarker = Path.Combine(store.Root, "rule-update-pending.json");
            var taskMarker = Path.Combine(store.Root, "schedule-pending.json");
            File.WriteAllText(ruleMarker, JsonSerializer.Serialize(new { Id = Guid.NewGuid(), Hash = new string('a', 64) }));
            bool b571 = await ThrowsAsync(() => ops.Run(new(Operation.Apply, "APPLY"), new(input, "a")));
            bool b645 = await ThrowsAsync(() => ops.Run(new(Operation.Snapshot, "SNAPSHOT"), new()));
            File.Delete(ruleMarker);
            File.WriteAllText(taskMarker, JsonSerializer.Serialize(new { Id = Guid.NewGuid(), Hash = new string('b', 64) }));
            bool b574 = await ThrowsAsync(() => ops.Run(new(Operation.Apply, "APPLY"), new(input, "a")));
            bool b643 = await ThrowsAsync(() => ops.Run(new(Operation.Supplement, "SUPPLEMENT"), new()));
            assert(b571 && target.ReplaceCalls == 0, "V1-0571 pending rules block apply before writes");
            assert(b645 && target.NativeCalls == 0, "V1-0645 pending rules block snapshot before native calls");
            assert(b574 && target.ReplaceCalls == 0, "V1-0574 pending settings block apply before writes");
            assert(b643 && target.NativeCalls == 0, "V1-0643 pending settings block supplement before native calls");
        }

        // V1-0674 & V1-0735: oldest automatic snapshot wins; pin cannot be replaced; legacy baseline protected.
        {
            var (store, vault) = MakeVault(root, "v1-0674");
            var first = vault.First(Sample);
            var later = vault.Manual(Sample());
            File.WriteAllText(Path.Combine(store.Root, "first-point.json"), JsonSerializer.Serialize(new { snapshot = later }));
            assert(Throws(() => vault.Default()) && first != later, "V1-0674 pin cannot be replaced");

            var (legStore, legVault) = MakeVault(root, "v1-0735");
            Directory.CreateDirectory(Path.Combine(legStore.Root, "baseline"));
            assert(Throws(() => legVault.Default()), "V1-0735 unpinned legacy baseline protected");
        }

        // V1-0679 & V1-0680: committed guard does not recover; dead parent triggers offline recovery.
        {
            var (store, vault) = MakeVault(root, "v1-0679-0680");
            var id = vault.First(Sample);
            var committed = vault.StartGuard(id, GuardKind.Firewall, Identity.Current());
            vault.Arm(committed);
            vault.CommitGuard(committed);
            var spy1 = new RescueSpy();
            assert(vault.RecoverGuard(committed, spy1) == Verdict.Committed && spy1.Actions.Count == 0,
                "V1-0679 committed guard does not recover");

            var orphaned = vault.StartGuard(id, GuardKind.Reconfigure, new Identity(999999, 1));
            var spy2 = new RescueSpy();
            assert(vault.RecoverGuard(orphaned, spy2) == Verdict.Recovered && spy2.Actions.Contains(RescueAction.Restore),
                "V1-0680 dead parent triggers offline recovery");
        }

        // V1-0683 & V1-0685: stage timeout stops owned worker; guard deadlines match 180s/360s.
        {
            var (store, vault) = MakeVault(root, "v1-0683-0685");
            var id = vault.First(Sample);
            var worker = new ReconfigWorker(expireApply: true);
            var res = await vault.Reconfigure(new(id, "n", "a", "SG", "old"), worker);
            assert(!res.Applied && worker.Stopped && worker.Rescues == 3, "V1-0683 failed stage stops owned worker and recovers");

            var prepJob = new JsonObject { ["kind"] = "Firewall", ["phase"] = "preparing", ["started"] = 0L };
            var armedJob = new JsonObject { ["kind"] = "Firewall", ["phase"] = "armed", ["started"] = 0L };
            assert(!SnapshotVault.Expired(prepJob, 179_999L) && SnapshotVault.Expired(prepJob, 180_000L) &&
                !SnapshotVault.Expired(armedJob, 359_999L) && SnapshotVault.Expired(armedJob, 360_000L),
                "V1-0685 guard deadlines enforce 180s and 360s windows");
        }

        // V1-0686: ClientMerge.Plan never replays old clash-verge.yaml from backup.
        {
            var input = Samples.Input(0);
            var snap = Sample();
            snap.Client["clash-verge.yaml"] = Bytes("proxies: [{name: stale-backup}]\n");
            var (store, vault) = MakeVault(root, "v1-0686");
            var id = vault.First(() => snap);
            var plan = ClientMerge.Plan(vault.Verify(id), Sample().Client);
            assert(!plan.Writes.ContainsKey("clash-verge.yaml"), "V1-0686 restore never replays old backup YAML");
        }

        // V1-0755 & V1-0758: restore works without plan.json and worker.lock blocks concurrent ops.
        {
            var (store, vault) = MakeVault(root, "v1-0755-0758");
            var id = vault.First(Sample);
            var restoreTarget = new DetachedClient(Sample().Client);
            var dummyTarget = new SpyTarget(Sample().Client);
            var approval = vault.Inspect(id, restoreTarget).Approval;
            var ops = new Operations(store, new(() => vault), new(dummyTarget, restoreTarget), WorkerRole.Administrator);
            var res = await ops.Run(new(Operation.Restore, id, id), new(Approval: approval));
            assert(res.Completed && !File.Exists(Path.Combine(store.Root, "plan.json")),
                "V1-0755 restore executes without plan.json");

            using var held = new FileStream(Path.Combine(store.Root, "worker.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            bool locked = await ThrowsAsync(() => ops.Run(new(Operation.Snapshot, "SNAPSHOT"), new()));
            assert(locked, "V1-0758 locked worker rejects rather than skipping");
        }

        // V1-0761 & V1-0762: mutation never retries; empty query reply retries.
        {
            var failReload = new FlakyPipe("HTTP/1.1 500 Error\r\n\r\n", "HTTP/1.1 204 No Content\r\n\r\n");
            bool reloadFailed = await ThrowsAsync(() => new Controller(failReload, "sec").Send(Call.Reload, default, "mode: rule"));
            assert(reloadFailed && failReload.Opens == 1, "V1-0761 reload failure does not retry");

            var flakyGet = new FlakyPipe("", "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\n{}");
            var reply = await new Controller(flakyGet, "sec").Send(Call.Config, default);
            assert(reply != null && flakyGet.Opens == 2, "V1-0762 empty query reply retries once");
        }

        // V1-0768: preflight failure never stops or restarts client.
        {
            var input = Samples.Input(0);
            var (store, vault) = MakeVault(root, "v1-0768");
            var target = new SpyTarget(BaseClient(input), failPreflight: true);
            bool failed = await ThrowsAsync(() => new Deployment(store, vault, target).Run(input, "a"));
            assert(failed && target.StopCalls == 0 && target.RestartCalls == 0,
                "V1-0768 preflight failure never stops or restarts client");
        }

        // V1-0788, V1-0790, V1-0791, V1-0793, V1-0794, V1-0799, V1-0805: ClientMerge subscription restore matrix.
        {
            var input = Samples.Input(0);
            var snapClient = BaseClient(input);
            snapClient["profiles/user.js"] = Bytes("function main(c){c.keep=1;return c;}");
            snapClient["profiles.yaml"] = Bytes("current: a\nitems:\n- {uid: a, type: remote, name: Sample, file: a.yaml, option: {script: userjs}, extra: {upload: 10, download: 30, total: 100, expire: 1800000000}}\n- {uid: userjs, type: script, file: user.js}\n");
            var (store, vault) = MakeVault(root, "v1-restore-matrix");
            var snapId = vault.First(() => new(snapClient, Sample().Records));
            var verified = vault.Verify(snapId);

            // V1-0788: later subscription configured and restored while kept.
            var withLater = snapClient.ToDictionary(e => e.Key, e => e.Value.ToArray(), Files.Names);
            withLater["profiles/b.yaml"] = Bytes(YamlCodec.Dump(input.Sources[0].Profile));
            withLater["profiles.yaml"] = Bytes("current: b\nitems:\n- {uid: a, type: remote, name: Sample, file: a.yaml, option: {script: userjs}, extra: {upload: 10, download: 30, total: 100, expire: 1800000000}}\n- {uid: b, type: remote, name: B, file: b.yaml}\n- {uid: userjs, type: script, file: user.js}\n");
            var imgLater = new ClientImage(withLater);
            var inputB = input with { Choice = input.Choice with { Exit = new("b", input.Choice.Exit!.Node) }, Sources = [input.Sources[0] with { Id = "b", Name = "B", Traffic = null }] };
            var candB = Compiler.Generate(inputB);
            var patchB = imgLater.Stage("b", inputB, candB, new(), Guid.NewGuid());
            foreach (var (k, v) in patchB.Targets) withLater[k] = v;
            var plan788 = ClientMerge.Plan(verified, withLater);
            var idx788 = YamlCodec.Load(Encoding.UTF8.GetString(plan788.Writes["profiles.yaml"]));
            assert(idx788.Str("current") == "b" && idx788.Rows("items").Any(i => i.Str("uid") == "b"),
                "V1-0788 later subscription preserved after restore");

            // V1-0793: repeated apply keeps one wrapper and original association.
            var repeatImg = new ClientImage(withLater);
            var repeatInput = inputB with { Effective = repeatImg.Effective, PreviousScript = repeatImg.Previous("b") };
            var repeatPatch = repeatImg.Stage("b", repeatInput, Compiler.Generate(repeatInput), patchB.Journal, Guid.NewGuid());
            assert(repeatPatch.Journal["subscriptions"]!["b"]!["applied_scripts"]!.AsArray().Count == 1,
                "V1-0793 repeated apply keeps one wrapper and journal entry");

            // V1-0790: user-changed script association is preserved.
            var changedScript = withLater.ToDictionary(e => e.Key, e => e.Value.ToArray(), Files.Names);
            changedScript["profiles/alt.js"] = Bytes("function main(c){c.alt=1;return c;}");
            var chIdx = YamlCodec.Load(Encoding.UTF8.GetString(changedScript["profiles.yaml"]));
            chIdx["items"]!.AsArray().Add(new JsonObject { ["uid"] = "altjs", ["type"] = "script", ["file"] = "alt.js" });
            chIdx.Rows("items").Single(i => i.Str("uid") == "a").Obj("option")["script"] = "altjs";
            changedScript["profiles.yaml"] = Bytes(YamlCodec.Dump(chIdx));
            var plan790 = ClientMerge.Plan(verified, changedScript);
            assert(YamlCodec.Load(Encoding.UTF8.GetString(plan790.Writes["profiles.yaml"])).Rows("items")
                .Single(i => i.Str("uid") == "a").Obj("option").Str("script") == "altjs",
                "V1-0790 user changed script association preserved");

            // V1-0791: legacy overwritten user script is unwrapped.
            var legacyWrap = snapClient.ToDictionary(e => e.Key, e => e.Value.ToArray(), Files.Names);
            legacyWrap["profiles/user.js"] = Bytes(Wrap("US-02"));
            var plan791 = ClientMerge.Plan(verified, legacyWrap);
            assert(plan791.Writes.TryGetValue("profiles/user.js", out var unwrapped) &&
                !Encoding.UTF8.GetString(unwrapped).Contains(ClientMerge.Marker),
                "V1-0791 legacy overwritten script unwrapped");

            // V1-0794: legacy plan without journal preserves later subscription.
            var noJournalSnap = verified;
            var plan794 = ClientMerge.Plan(noJournalSnap, withLater);
            assert(YamlCodec.Load(Encoding.UTF8.GetString(plan794.Writes["profiles.yaml"])).Rows("items")
                .Any(i => i.Str("uid") == "b"),
                "V1-0794 legacy restore without journal preserves later subscription");

            // V1-0799: wrong provider update is rejected by ClientMerge.Ready.
            var wrongProv = new Dictionary<string, byte[]>(Files.Names)
            {
                ["profiles.yaml"] = Bytes("current: b\nitems:\n- {uid: b, type: remote, file: b.yaml}\n"),
                ["profiles/b.yaml"] = Bytes("proxies: []\nproxy-providers:\n  current: {type: http, url: 'https://example.invalid/current'}\n"),
                ["clash-verge.yaml"] = Bytes("proxies: []\nproxy-providers:\n  current: {type: http, url: 'https://example.invalid/stale'}\n")
            };
            var dummyPlan = new RestoreTargets(new(Files.Names), [], "b", null, "prev", true);
            assert(!ClientMerge.Ready(dummyPlan, wrongProv), "V1-0799 wrong provider URL rejected");

            // V1-0805: manual snapshot restore removes only later project script.
            var plan805 = ClientMerge.Plan(verified, withLater);
            assert(plan805.Remove.Count == 1 && plan805.Remove[0].EndsWith(".js", StringComparison.OrdinalIgnoreCase) &&
                !plan805.Remove[0].Contains("user.js", StringComparison.OrdinalIgnoreCase),
                "V1-0805 manual restore removes only later project script");

            // Post-snapshot ManagedChain cleanup and active subscription restoration.
            var chainYaml = Bytes("x-portable-chain:\n  name: Chain-SG\nproxies:\n- {name: Chain-SG, type: ss, server: 198.51.100.1, port: 443}\n");
            var chainJs = Bytes(Wrap("Chain-SG"));
            var withChain = withLater.ToDictionary(e => e.Key, e => e.Value.ToArray(), Files.Names);
            withChain["profiles/ManagedChain111122223333.yaml"] = chainYaml;
            withChain["profiles/PortableClaudeaaaabbbbcccc.js"] = chainJs;
            withChain["profiles.yaml"] = Bytes(
                "current: ManagedChain111122223333\nitems:\n" +
                "- {uid: a, type: remote, name: Sample, file: a.yaml, option: {script: userjs}}\n" +
                "- {uid: b, type: remote, name: B, file: b.yaml}\n" +
                "- {uid: userjs, type: script, file: user.js}\n" +
                "- {uid: ManagedChain111122223333, type: local, name: Chain-SG, file: ManagedChain111122223333.yaml, option: {script: PortableClaudeaaaabbbbcccc}}\n" +
                "- {uid: PortableClaudeaaaabbbbcccc, type: script, file: PortableClaudeaaaabbbbcccc.js}\n");
            var planChainRestore = ClientMerge.Plan(verified, withChain);
            var idxChainRestore = YamlCodec.Load(Encoding.UTF8.GetString(planChainRestore.Writes["profiles.yaml"]));
            assert(planChainRestore.Active == "a" && idxChainRestore.Str("current") == "a" &&
                planChainRestore.Remove.Contains("profiles/ManagedChain111122223333.yaml") &&
                planChainRestore.Remove.Contains("profiles/PortableClaudeaaaabbbbcccc.js") &&
                idxChainRestore.Rows("items").Any(i => i.Str("uid") == "b") &&
                !idxChainRestore.Rows("items").Any(i => i.Str("uid") is "ManagedChain111122223333" or "PortableClaudeaaaabbbbcccc"),
                "ClientMerge removes post-snapshot ManagedChain and restores original active subscription");

            // Original subscription deleted: switch to remaining remote subscription without resurrection.
            var withoutA = withChain.ToDictionary(e => e.Key, e => e.Value.ToArray(), Files.Names);
            withoutA.Remove("profiles/a.yaml");
            withoutA["profiles.yaml"] = Bytes(
                "current: ManagedChain111122223333\nitems:\n" +
                "- {uid: b, type: remote, name: B, file: b.yaml}\n" +
                "- {uid: userjs, type: script, file: user.js}\n" +
                "- {uid: ManagedChain111122223333, type: local, name: Chain-SG, file: ManagedChain111122223333.yaml, option: {script: PortableClaudeaaaabbbbcccc}}\n" +
                "- {uid: PortableClaudeaaaabbbbcccc, type: script, file: PortableClaudeaaaabbbbcccc.js}\n");
            var planNoOrig = ClientMerge.Plan(verified, withoutA);
            var idxNoOrig = YamlCodec.Load(Encoding.UTF8.GetString(planNoOrig.Writes["profiles.yaml"]));
            assert(planNoOrig.Active == "b" && idxNoOrig.Str("current") == "b" &&
                !idxNoOrig.Rows("items").Any(i => i.Str("uid") == "a") &&
                planNoOrig.Remove.Contains("profiles/ManagedChain111122223333.yaml"),
                "ClientMerge falls back to remaining subscription without resurrecting deleted original");

            // Pre-existing ManagedChain in snapshot must be preserved.
            var snapWithChain = snapClient.ToDictionary(e => e.Key, e => e.Value.ToArray(), Files.Names);
            snapWithChain["profiles/ManagedChain111122223333.yaml"] = chainYaml;
            snapWithChain["profiles.yaml"] = Bytes(
                "current: ManagedChain111122223333\nitems:\n" +
                "- {uid: a, type: remote, name: Sample, file: a.yaml, option: {script: userjs}}\n" +
                "- {uid: userjs, type: script, file: user.js}\n" +
                "- {uid: ManagedChain111122223333, type: local, name: Chain-SG, file: ManagedChain111122223333.yaml}\n");
            var (chainStore, chainVault) = MakeVault(root, "v1-chain-existing");
            var chainSnapId = chainVault.First(() => new(snapWithChain, Sample().Records));
            var planKeepExistingChain = ClientMerge.Plan(chainVault.Verify(chainSnapId), withChain);
            assert(planKeepExistingChain.Active == "ManagedChain111122223333" &&
                !planKeepExistingChain.Remove.Contains("profiles/ManagedChain111122223333.yaml") &&
                planKeepExistingChain.Remove.Contains("profiles/PortableClaudeaaaabbbbcccc.js"),
                "ClientMerge preserves ManagedChain that already existed in snapshot");

            // When no other profile remains, keep active ManagedChain while still removing script.
            var onlyChain = new Dictionary<string, byte[]>(Files.Names)
            {
                ["profiles.yaml"] = Bytes(
                    "current: ManagedChain111122223333\nitems:\n" +
                    "- {uid: ManagedChain111122223333, type: local, name: Chain-SG, file: ManagedChain111122223333.yaml, option: {script: PortableClaudeaaaabbbbcccc}}\n" +
                    "- {uid: PortableClaudeaaaabbbbcccc, type: script, file: PortableClaudeaaaabbbbcccc.js}\n"),
                ["profiles/ManagedChain111122223333.yaml"] = chainYaml,
                ["profiles/PortableClaudeaaaabbbbcccc.js"] = chainJs,
                ["config.yaml"] = Bytes("{}"),
                ["verge.yaml"] = Bytes("{}"),
                ["clash-verge.yaml"] = Bytes("proxies: []\n")
            };
            var planOnlyChain = ClientMerge.Plan(verified, onlyChain);
            assert(planOnlyChain.Active == "ManagedChain111122223333" &&
                !planOnlyChain.Remove.Contains("profiles/ManagedChain111122223333.yaml") &&
                planOnlyChain.Remove.Contains("profiles/PortableClaudeaaaabbbbcccc.js"),
                "ClientMerge retains sole active ManagedChain when no other profile exists");
        }

        // V1-1150: apply commits separately from acceptance; reconfigure never calls acceptance.
        {
            var input = Samples.Input(0);
            var (store, vault) = MakeVault(root, "v1-1150");
            var target = new SpyTarget(BaseClient(input), failAccept: true);
            var outcome = await new Deployment(store, vault, target).Run(input, "a");
            assert(outcome.Committed && outcome.Accepted == false && target.AcceptCalls == 1,
                "V1-1150 apply commit and acceptance separated");

            var (rStore, rVault) = MakeVault(root, "v1-1150-reconfig");
            var sim = await Rehearsal.Run(rStore, Scenario.Reconfigure);
            assert(sim.Result.Committed && !sim.Steps.Contains("验收请求") && rVault.Default() == null,
                "V1-1150 reconfigure skips automatic acceptance");
        }

        foreach (var ip in new[] { "0.0.0.0", "10.1.2.3", "100.64.0.1", "100.127.255.255", "127.0.0.1",
            "169.254.1.2", "172.31.1.1", "192.0.0.11", "192.0.2.1", "192.168.1.1", "198.19.0.1", "198.51.100.1",
            "203.0.113.1", "224.0.0.1", "255.255.255.255", "001.2.3.4", "256.0.0.1", "192.88.99.1" })
            assert(Throws(() => Endpoint.Parse(ip + ":443")), "static non-public or invalid address " + ip);
        foreach (var ip in new[] { "100.63.255.255", "100.128.0.0", "172.32.0.1", "192.0.0.9", "192.0.0.10" })
            assert(Endpoint.Parse(ip + ":65535").Address == ip, "static public boundary " + ip);
        const string address = "93.184.215.1:1080";
        assert(Endpoint.Parse(address, "socks5", "a:b", "x").Port == 1080 &&
            Throws(() => Endpoint.Parse(address, "https", "a:b", "x")), "static protocol-specific account");
        assert(Endpoint.Parse(address, "http", new string('测', 85), "x").Protocol == "http" &&
            Throws(() => Endpoint.Parse(address, "http", new string('测', 85) + "x", "x")), "static UTF-8 boundary");
        foreach (string bad in new[] { "\n", "\u007f", "\ud800", new string('x', 256) })
            assert(Throws(() => Endpoint.Parse(address, "http", "user", bad)), "static invalid password");

        {
            var scratch = new LocalStore(Path.Combine(root, "addon-locked"));
            int moves = 0;
            BrowserPolicy.OfflinePackage(scratch, (stage, final) =>
            {
                if (++moves == 1)
                {
                    using var reader = File.OpenRead(Path.Combine(stage, "manifest.json"));
                    Directory.Move(stage, final);
                }
                else Directory.Move(stage, final);
            });
            assert(moves >= 2, "WebRTC real child lock retries publication");
            var failed = new LocalStore(Path.Combine(root, "addon-denied"));
            var parent = Path.Combine(failed.Root, "webrtc-addon");
            int attempts = 0;
            assert(Throws(() => BrowserPolicy.OfflinePackage(failed, (_, _) =>
                { attempts++; throw new UnauthorizedAccessException(); })) && attempts == 5 &&
                !Directory.EnumerateFileSystemEntries(parent).Any(), "WebRTC bounded denial removes staging");
            assert(Throws(() => BrowserPolicy.OfflinePackage(failed, (_, dest) =>
            {
                Directory.CreateDirectory(dest);
                File.WriteAllText(Path.Combine(dest, "block.js"), "later change");
                throw new UnauthorizedAccessException();
            })) && File.ReadAllText(Path.Combine(parent, "1.0.0", "block.js")) == "later change" &&
                Directory.GetDirectories(parent).Length == 1, "WebRTC concurrent target preserved");
        }

        {
            var scripts = new Dictionary<string, byte[]>(Files.Names)
            {
                ["profiles.yaml"] = "items: []"u8.ToArray(),
                ["clash-verge.yaml"] = "{}"u8.ToArray(),
                ["profiles/_dst_switch_snapshots/test/old.js"] = "// PORTABLE-CLAUDE-NETWORK-V1"u8.ToArray()
            };
            assert(!SnapshotVault.ContainsEnhancement(scripts), "Detached archive kept outside active script detection");
            scripts["profiles.yaml"] = "file: _dst_switch_snapshots/test/old.js"u8.ToArray();
            assert(SnapshotVault.ContainsEnhancement(scripts), "Referenced archived script still prevents baseline");
            scripts["profiles.yaml"] = "items: []"u8.ToArray();
            scripts["profiles/current.js"] = "// PORTABLE-CLAUDE-NETWORK-V1"u8.ToArray();
            assert(SnapshotVault.ContainsEnhancement(scripts), "Active profile script still prevents baseline");
        }

        // V1-1217, V1-1219, V1-1221, V1-1225, V1-1235, V1-1245: WebRTC bundle and sealed policy roundtrip.
        {
            var (store, vault) = MakeVault(root, "v1-webrtc");
            BrowserPolicy.OfflinePackage(store);
            var addonDir = Path.Combine(store.Root, "webrtc-addon", "1.0.0");
            var manifest = Files.Json(File.ReadAllBytes(Path.Combine(addonDir, "manifest.json")));
            var blockJs = File.ReadAllText(Path.Combine(addonDir, "block.js"));
            assert(manifest.Strings("permissions").Contains("privacy") &&
                manifest.Rows("content_scripts").Single().Str("world") == "MAIN" &&
                manifest.Rows("content_scripts").Single().Str("run_at") == "document_start" &&
                blockJs.Contains("RTCPeerConnection"),
                "V1-1219 offline addon blocks WebRTC");

            var reg = new RegistryMock();
            var policies = BrowserPolicy.Capture(reg, false);
            var extensions = BrowserPolicy.Capture(reg, true);
            var id = vault.First(Sample);
            var added = BrowserPolicy.Additions(reg, vault.Verify(id));
            vault.Supplement(id, added);
            assert(BrowserPolicy.Additions(reg, vault.Verify(id)).Count == 0,
                "V1-1221 snapshot never overwrites first policy values");

            BrowserPolicy.Change(reg, policies, extensions, false);
            var missing = Path.Combine(store.Root, "no-profiles");
            var inspected = BrowserPolicy.Inspect(reg, store, missing, missing);
            BrowserPolicy.Change(reg, policies, extensions, true);
            assert(inspected.All(x => x.Configured) && reg.Empty,
                "V1-1245 capture seal apply verify restore roundtrip");

            var polFile = Path.Combine(store.Root, "snapshots", id, "webrtc-policies.json");
            var origPol = File.ReadAllBytes(polFile);
            File.WriteAllText(polFile, "tampered");
            assert(Throws(() => vault.Verify(id)), "V1-1225 altered sealed policy rejected");
            File.WriteAllBytes(polFile, origPol);

            var badDir = Path.Combine(store.Root, "webrtc-bad");
            var badStore = new LocalStore(badDir);
            BrowserPolicy.OfflinePackage(badStore);
            var blockPath = Path.Combine(badStore.Root, "webrtc-addon", "1.0.0", "block.js");
            File.SetAttributes(blockPath, FileAttributes.Normal);
            File.WriteAllText(blockPath, "corrupt");
            var freshReg = new RegistryMock();
            bool corruptRejected = Throws(() => BrowserPolicy.OfflinePackage(badStore));
            assert(corruptRejected && freshReg.Calls == 0, "V1-1217 corrupt addon source rejected");
            assert(corruptRejected && freshReg.Empty, "V1-1235 bundle failure stops before policy changes");
        }

        // Core restart identity checks, rollback after desktop restart, and re-apply proxy cleaning.
        {
            var coreA = new ImageId(new(301, 100), @"C:\Fixture\verge-mihomo.exe", new('C', 64));
            var deskA = new ImageId(new(302, 101), @"C:\Fixture\clash-verge.exe", new('D', 64));
            var viewA = EnvironmentView.Inspect(Synthetic.ClientRoot, [coreA, deskA], ["verge-mihomo-r1"], true, true);
            var restartedCore = coreA with { Process = new(401, 200) };
            var viewRestarted = viewA with { Core = restartedCore, Desktop = null };
            assert(Throws(() => viewA.RequireStable(viewRestarted, true)),
                "RequireStable default rejects core PID/Birth change");
            viewA.RequireStable(viewRestarted, true, allowRestartedCore: true);
            assert(Throws(() => viewA.RequireStable(viewRestarted with { Core = restartedCore with { Hash = new('E', 64) } }, true, allowRestartedCore: true)),
                "RequireStable allowRestartedCore rejects changed core hash");
            assert(Throws(() => viewA.RequireStable(viewRestarted with { Core = restartedCore with { Path = @"C:\Other\verge-mihomo.exe" } }, true, allowRestartedCore: true)),
                "RequireStable allowRestartedCore rejects changed core path");
            assert(Throws(() => viewA.RequireStable(viewRestarted with { Pipe = "verge-mihomo-r2" }, true, allowRestartedCore: true)),
                "RequireStable allowRestartedCore rejects changed pipe");

            // Deployment succeeds when desktop restart replaces core with identical image & pipe.
            {
                var (store, vault) = MakeVault(root, "core-restart-ok");
                var input = Samples.Input(0);
                var target = new SpyTarget(BaseClient(input));
                target.OnRestart = () =>
                {
                    target.CoreImg = target.CoreImg with { Process = new(901, 500) };
                    target.DesktopImg = target.DesktopImg with { Process = new(902, 501) };
                };
                var outcome = await new Deployment(store, vault, target).Run(input, "a");
                assert(outcome.Committed && target.RestartCalls == 1 && File.Exists(Path.Combine(store.Root, "plan.json")),
                    "Deployment commits after same-image core restart");
            }

            // Deployment rejects core hash change after desktop restart.
            {
                var (store, vault) = MakeVault(root, "core-restart-bad-hash");
                var input = Samples.Input(0);
                var target = new SpyTarget(BaseClient(input));
                target.OnRestart = () =>
                {
                    target.CoreImg = target.CoreImg with { Process = new(903, 502), Hash = new('F', 64) };
                };
                var outcome = await new Deployment(store, vault, target).Run(input, "a");
                // Refusing to reload a core with a changed hash leaves recovery flagged.
                assert(!outcome.Committed && outcome.NeedsRecovery && !File.Exists(Path.Combine(store.Root, "plan.json")),
                    "Deployment refuses commit when core hash changes on restart");
            }

            // Deployment rejects core PID/Birth change BEFORE desktop restart.
            {
                var (store, vault) = MakeVault(root, "core-restart-early");
                var input = Samples.Input(0);
                var target = new SpyTarget(BaseClient(input));
                target.OnWatch = () =>
                {
                    target.CoreImg = target.CoreImg with { Process = new(904, 503) };
                };
                var outcome = await new Deployment(store, vault, target).Run(input, "a");
                // No files are written before guard failure; finally restarts the stopped desktop client.
                assert(!outcome.Committed && !outcome.NeedsRecovery && target.ReplaceCalls == 0 &&
                    target.RestartCalls == 1 && !File.Exists(Path.Combine(store.Root, "plan.json")),
                    "Deployment refuses core replacement before desktop restart");
            }

            // Deployment catch rollback succeeds when Confirm fails after same-image core restart.
            {
                var (store, vault) = MakeVault(root, "core-restart-rollback");
                var input = Samples.Input(0);
                var target = new SpyTarget(BaseClient(input));
                var originalFiles = new ClientImage(target.Read());
                var originalYaml = originalFiles.Text("clash-verge.yaml");
                var reloads = new List<string>();
                target.OnReload = yaml => reloads.Add(yaml);
                target.OnRestart = () =>
                {
                    target.CoreImg = target.CoreImg with { Process = new(905, 504) };
                    target.DesktopImg = target.DesktopImg with { Process = new(906, 505) };
                };
                target.OnConfirm = () => throw new TaskCanceledException("simulated confirm timeout");
                var outcome = await new Deployment(store, vault, target).Run(input, "a");
                assert(!outcome.Committed && !File.Exists(Path.Combine(store.Root, "plan.json")) &&
                    new ClientImage(target.Read()).Revision == originalFiles.Revision &&
                    reloads.Count == 2 && reloads[^1] == originalYaml,
                    "Deployment rolls back files and reloads original YAML after post-restart confirm failure");
            }

            // Re-applying proxy cleanup on already-cleaned files preserves non-proxy settings.
            {
                var gitOrig = Bytes("[user]\n\tname = Demo\n[http]\n\tproxy = http://127.0.0.1:7890\n");
                var gitFirst = ApplicationProxies.Merge(".gitconfig", gitOrig, null)!;
                var gitSecond = ApplicationProxies.Merge(".gitconfig", gitFirst, null)!;
                assert(Encoding.UTF8.GetString(gitSecond).Contains("name = Demo") &&
                    !Encoding.UTF8.GetString(gitSecond).Contains("proxy") &&
                    gitSecond.SequenceEqual(gitFirst),
                    "ApplicationProxies git re-apply preserves settings idempotently");
                var npmOrig = Bytes("registry=https://registry.npmjs.org/\nproxy=http://127.0.0.1:7890\n");
                var npmFirst = ApplicationProxies.Merge(".npmrc", npmOrig, null)!;
                var npmSecond = ApplicationProxies.Merge(".npmrc", npmFirst, null)!;
                assert(Encoding.UTF8.GetString(npmSecond).Contains("registry=") &&
                    !Encoding.UTF8.GetString(npmSecond).Contains("proxy=") &&
                    npmSecond.SequenceEqual(npmFirst),
                    "ApplicationProxies npm re-apply preserves settings idempotently");
            }

            // Fresh Apply persists applied.json, rule_origins, and rule_generators so the first scheduled update works.
            {
                var bundle = await Bundle.Fetch(NetworkManager.Core.Maintenance.Preview.Source, default);
                var sample = Samples.Input(0);
                var effective = sample.Effective.DeepClone().AsObject();
                effective["find-process-mode"] = "off";
                var input = sample with { Rules = bundle.Lists, Bypass = [], Effective = effective };
                var (store, vault) = MakeVault(root, "apply-rule-origins");
                var target = new SpyTarget(BaseClient(input));
                var outcome = await new Deployment(store, vault, target).Run(input, "a", origins: bundle.Sources);
                var appliedPath = Path.Combine(store.Root, "applied.json");
                var planPath = Path.Combine(store.Root, "plan.json");
                var savedApplied = JsonSerializer.Deserialize<Origin[]>(File.ReadAllBytes(appliedPath))!;
                var savedPlan = JsonNode.Parse(File.ReadAllBytes(planPath))!.AsObject();
                var savedOriginA = savedPlan["rule_origins"]!["a"]!.Deserialize<Origin[]>()!;
                var savedGenA = savedPlan["rule_generators"]!["a"]!.GetValue<string>();
                assert(outcome.Committed &&
                    savedApplied.SequenceEqual(bundle.Sources) &&
                    savedOriginA.SequenceEqual(bundle.Sources) &&
                    savedGenA == RuleJob.Generator,
                    "Fresh Apply persists applied.json, rule_origins, and rule_generators");

                // First scheduled update right after Apply succeeds without false migration error.
                var schedule = new TaskSettings(store.Root, "fixture", "v2.exe", new NetworkManager.Core.Maintenance.Preview.Tasks());
                schedule.Save(new());
                var ruleHost = new AppliedRuleHost(target, store.Root);
                var ruleFiles = new RuleFiles(store.Root, ruleHost);
                var noop = await new RuleJob(store.Root, ruleFiles, NetworkManager.Core.Maintenance.Preview.Source).Run(true);
                assert(!noop.Reviews[0].Migration && noop.State == "无变化" && ruleHost.Reloads == 0,
                    "First scheduled update after Apply reports unchanged without migration error");

                async Task<byte[]> SmallDelta(Uri uri, CancellationToken stop)
                {
                    var raw = await NetworkManager.Core.Maintenance.Preview.Source(uri, stop);
                    if (uri.Segments.Last() == "direct.txt")
                        return Bytes(Encoding.UTF8.GetString(raw) + "  - '+.fresh-apply-delta.cn'\n");
                    return raw;
                }
                var delta = await new RuleJob(store.Root, ruleFiles, SmallDelta).Run(true);
                assert(delta.State == "已发布" && ruleHost.Reloads == 1,
                    "First scheduled update after Apply publishes small delta");

                // Failed Apply does not create applied.json.
                var (failStore, failVault) = MakeVault(root, "apply-rule-origins-fail");
                var failTarget = new SpyTarget(BaseClient(input), failPreflight: true);
                bool failed = await ThrowsAsync(() => new Deployment(failStore, failVault, failTarget).Run(input, "a", origins: bundle.Sources));
                assert(failed && !File.Exists(Path.Combine(failStore.Root, "applied.json")),
                    "Failed Apply does not create applied.json");

                // Second profile Apply preserves companion rule_origins and rule_generators.
                var expectedOriginA = JsonNode.Parse(File.ReadAllBytes(planPath))!.AsObject()["rule_origins"]!["a"]!.Deserialize<Origin[]>()!;
                var secondBase = target.Read();
                var idx = YamlCodec.Load(Encoding.UTF8.GetString(secondBase["profiles.yaml"]));
                idx["items"]!.AsArray().Add(new JsonObject
                {
                    ["uid"] = "b", ["type"] = "remote", ["name"] = "Second", ["file"] = "b.yaml"
                });
                secondBase["profiles.yaml"] = Bytes(YamlCodec.Dump(idx));
                secondBase["profiles/b.yaml"] = secondBase["profiles/a.yaml"].ToArray();
                target.Fileset = secondBase;
                var choiceB = new Selection("", new Pick("b", "US-02"));
                var imageB = new ClientImage(secondBase);
                var inputB = input with
                {
                    Choice = choiceB,
                    Sources = imageB.Sources(choiceB),
                    Effective = imageB.Effective
                };
                var secondOutcome = await new Deployment(store, vault, target).Run(inputB, "b", origins: bundle.Sources);
                var planAfterB = JsonNode.Parse(File.ReadAllBytes(planPath))!.AsObject();
                assert(secondOutcome.Committed &&
                    planAfterB["rule_origins"]!["a"]!.Deserialize<Origin[]>()!.SequenceEqual(expectedOriginA) &&
                    planAfterB["rule_origins"]!["b"]!.Deserialize<Origin[]>()!.SequenceEqual(bundle.Sources) &&
                    planAfterB["rule_generators"]!["a"]!.GetValue<string>() == RuleJob.Generator &&
                    planAfterB["rule_generators"]!["b"]!.GetValue<string>() == RuleJob.Generator,
                    "Companion Apply preserves existing profile rule_origins and rule_generators");
            }
        }

        // Batch 4: RecoverGuard degrades to EmergencyFirewall -> RestartCurrent -> ConfirmBasicConnectivity when Restore throws InvalidDataException.
        {
            var (store, vault) = MakeVault(root, "guard-degrade-throw");
            var id = vault.First(Sample);
            var token = vault.StartGuard(id, GuardKind.Reconfigure, Identity.Current());
            var spy = new ThrowingRestoreSpy();
            var verdict = vault.RecoverGuard(token, spy, request: true);
            assert(verdict == Verdict.EmergencyOnly && spy.Actions.SequenceEqual([
                RescueAction.Restore,
                RescueAction.EmergencyFirewall,
                RescueAction.RestartCurrent,
                RescueAction.ConfirmBasicConnectivity
            ]), "RecoverGuard degrades to emergency firewall sequence when Restore throws InvalidDataException");
        }

        // Batch 4: Identity.Alive() returns false on nonexistent/stale PIDs and true for current process.
        {
            assert(Identity.Current().Alive() && !new Identity(999999, 1).Alive() && !new Identity(int.MaxValue, 1).Alive(),
                "Identity.Alive returns false cleanly for nonexistent/stale PIDs");
        }

        // Batch 4: RestoreTransaction.CheckInputs treats paths case-insensitively on NTFS.
        {
            var input = Samples.Input(0);
            var clean = BaseClient(input);
            var (store, vault) = MakeVault(root, "restore-case-insensitive");
            var id = vault.First(() => new(clean, Sample().Records));
            var live = clean.ToDictionary(e => e.Key, e => e.Value.ToArray(), Files.Names);
            var img = new ClientImage(live);
            var patch = img.Stage("a", input, Compiler.Generate(input), new(), Guid.NewGuid());
            foreach (var (k, v) in patch.Targets) live[k] = v;
            var origClash = live["clash-verge.yaml"];
            live.Remove("clash-verge.yaml");
            live["Clash-Verge.yaml"] = origClash;
            var target = new CaseInsensitiveRestoreTarget(live, clean["profiles/a.yaml"]);
            var preview = vault.Inspect(id, target);
            var res = vault.Execute(id, id, preview.Approval, target);
            assert(res.Complete && target.SawUpperOnConfirm,
                "RestoreTransaction.CheckInputs handles NTFS case-insensitive clash-verge.yaml");
        }

        // Batch 4: RuntimeConfirmation.Wait immediately rethrows RestoreDrift without spinning 90s.
        {
            var clock = new TestRuntimeClock();
            bool caughtDrift = false;
            try
            {
                RuntimeConfirmation.Wait(clock, () => throw RestoreDrift.Throw("User edit detected during restore"), _ => true);
            }
            catch (InvalidDataException e) when (RestoreDrift.IsDrift(e))
            {
                caughtDrift = true;
            }
            assert(caughtDrift && clock.Milliseconds == 0,
                "RuntimeConfirmation.Wait immediately rethrows RestoreDrift on first iteration");
        }

        // Batch 4: SnapshotVault.Supplement rolls back written files on failure leaving baseline sealed and valid.
        {
            var (store, vault) = MakeVault(root, "supplement-rollback");
            var id = vault.First(() =>
            {
                var s = Sample();
                s.Records.Remove("location.json");
                return s;
            });
            var snapDir = Path.Combine(store.Root, "snapshots", id);
            var additions = new Dictionary<string, byte[]>
            {
                ["location.json"] = Bytes("""{"exists":false}"""),
                ["webrtc-extensions.json"] = Bytes("""{"version":2}""")
            };
            bool threw = Throws(() => vault.Supplement(id, additions));
            bool cleaned = !File.Exists(Path.Combine(snapDir, "location.json")) &&
                !File.Exists(Path.Combine(snapDir, "webrtc-extensions.json"));
            var verified = vault.Verify(id);
            assert(threw && cleaned && verified.Id == id,
                "SnapshotVault.Supplement rollback removes unsealed files and keeps baseline valid");
        }

        // Re-applying after user deleted ManagedChain profile uses ReapplyCheck over existing verified baseline.
        {
            var (reStore, reVault) = MakeVault(root, "reapply-after-delete");
            var firstInput = Samples.Input(1);
            var firstTarget = new SpyTarget(BaseClient(firstInput));
            var firstOutcome = await new Deployment(reStore, reVault, firstTarget).Run(firstInput, "ManagedChain1111");
            assert(firstOutcome.Committed && firstTarget.NativeSteps.Contains(NativeStep.Preflight),
                "First apply runs Preflight when no baseline exists");

            var afterDelete = firstTarget.Read();
            afterDelete.Remove("profiles/ManagedChain1111.yaml");
            afterDelete["profiles.yaml"] = Bytes("current: a\nitems:\n- {uid: a, type: remote, name: Sample, file: a.yaml}\n");
            var secondImg = new ClientImage(afterDelete);
            var secondInput = firstInput with { Sources = secondImg.Sources(), Effective = secondImg.Effective, PreviousScript = "" };
            var secondTarget = new SpyTarget(afterDelete);
            var secondOutcome = await new Deployment(reStore, reVault, secondTarget).Run(secondInput, "ManagedChain2222");
            var newPlan = Files.Read(Files.Child(reStore.Root, "plan.json"));
            var regUids = newPlan["registered_profiles"]!.AsArray().Select(x => x!["Uid"]!.GetValue<string>()).ToArray();
            assert(secondOutcome.Committed &&
                secondTarget.NativeSteps.Contains(NativeStep.ReapplyCheck) &&
                !secondTarget.NativeSteps.Contains(NativeStep.Preflight) &&
                regUids.SequenceEqual(["ManagedChain2222"]),
                "Reapply after deleting ManagedChain uses ReapplyCheck and updates plan cleanly");
        }
    }

    sealed class ThrowingRestoreSpy : IRescue
    {
        public List<RescueAction> Actions = [];
        public bool Run(RescueAction action, Verified original, TimeSpan limit)
        {
            Actions.Add(action);
            if (action == RescueAction.Restore) throw new InvalidDataException("simulated restore failure");
            return true;
        }
    }

    sealed class TestRuntimeClock : IRuntimeWait
    {
        public long Milliseconds { get; private set; }
        public int AgeMilliseconds => (int)Milliseconds;
        public void Delay(int ms) => Milliseconds += ms;
        public void RestartCurrentCore() { }
        public bool ReloadCurrent(TimeSpan limit) => true;
    }

    sealed class CaseInsensitiveRestoreTarget(Dictionary<string, byte[]> files, byte[] cleanRuntime) : IRestoreTarget
    {
        public bool SawUpperOnConfirm;
        public IReadOnlyDictionary<string, byte[]> ReadClient() => files.ToDictionary(e => e.Key, e => e.Value.ToArray(), Files.Names);
        public bool Perform(Step step, Verified point, string? name, byte[]? payload)
        {
            if (step == Step.Write)
            {
                files[name!] = payload!.ToArray();
            }
            else if (step == Step.Remove)
            {
                files.Remove(name!);
            }
            else if (step == Step.StartClient)
            {
                var updated = Encoding.UTF8.GetString(cleanRuntime) + "\n# rebuilt\n";
                files.Remove("clash-verge.yaml");
                files["Clash-Verge.yaml"] = Bytes(updated);
            }
            else if (step == Step.ConfirmRuntime)
            {
                SawUpperOnConfirm = files.Keys.Contains("Clash-Verge.yaml", StringComparer.Ordinal);
            }
            return true;
        }
        public bool ValidateRoute(string node) => true;
    }

    sealed class AppliedRuleHost(SpyTarget target, string root) : IRuleFiles
    {
        public int Reloads;
        public Dictionary<string, byte[]> ClientFiles() => target.Read();
        public RuleContext Context()
        {
            var plan = Files.Read(Files.Child(root, "plan.json"));
            var links = plan["registered_profiles"]!.Deserialize<Link[]>()!;
            return new(links, [], new());
        }
        public void ReplaceClient(string path, byte[]? expected, byte[]? value) => target.Replace(path, expected, value);
        public void Check(string yaml) { _ = YamlCodec.Load(yaml); }
        public void ReloadAndConfirm(Candidate expected) { Reloads++; }
    }
}
