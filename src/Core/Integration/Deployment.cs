using System.Text.Json.Nodes;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Integration.Check;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Integration;

public enum Scope { Review, Supplement, Rules, Full, RestoreFirst }
public sealed record Drift(bool Baseline, bool Configured, bool Template, bool Selection, bool RuleSource, bool System)
{
    public Scope Suggest() => !Configured ? Scope.Full : !Baseline || Template || Selection ? Scope.RestoreFirst :
        RuleSource ? Scope.Rules : System ? Scope.Supplement : Scope.Review;
}

public sealed record Outcome(bool Committed, bool ClientRestored, bool FirewallOnly, bool NeedsRecovery,
    bool? Accepted, int FilesChanged, string Status)
{
    internal Diagnostics.JobFailure Failure { get; init; }
}

internal interface ITarget : ICandidateCheck, IRescue
{
    Request WithCache(Request input)=>input;
    EnvironmentView Observe();
    Dictionary<string, byte[]> Read();
    Task<Capture> Capture(CancellationToken stop);
    Task<Capture> Manual(CancellationToken stop);
    Task<Dictionary<string, byte[]>> Additional(Verified original, CancellationToken stop);
    Task Native(NativeStep step, string folder, Verified? snapshot, CancellationToken stop);
    Task Stop(ImageId image, CancellationToken stop);
    void Restart(ImageId image);
    Task Watch(Guid token, CancellationToken stop);
    Task Reload(string yaml, CancellationToken stop);
    void Replace(string key, byte[]? before, byte[]? after);
    Task Confirm(Candidate expected, CancellationToken stop);
    Task<bool?> Accept(CancellationToken stop);
}

internal sealed class Deployment(LocalStore store, SnapshotVault vault, ITarget host)
{
    public async Task<Outcome> Run(Request request, string uid, bool reconfigure = false, CancellationToken stop = default,
        Maintenance.Origin[]? origins = null, Action<Diagnostics.ApplyStage>? report = null)
    {
        That(vault.IsReconfiguration==reconfigure);
        var op = Guid.NewGuid();
        using var timing = Diagnostics.Timings.Start(store.Root, op, reconfigure ? "reconfigure" : "apply", "client.publish");
        using var reservation = new FileStream(Files.Child(store.Root, "deployment.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        new Maintenance.Journal(store.Root).Ready();
        if (!reconfigure) SnapshotVault.CheckConflicts(store.Root);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(SnapshotVault.ApplySeconds));
        var ct = deadline.Token;
        report?.Invoke(Diagnostics.ApplyStage.Preflight);
        var view = host.Observe();
        view.RequireStable(view, false);
        var original = host.Read();
        var before = new ClientImage(original);
        request = host.WithCache(new Maintenance.BypassService(store.Root).Bind(request));
        var prepared = new Preparation(op, request);
        var preflightStep = vault.Default() is { } existingId && vault.Verify(existingId).SystemRecorded
            ? NativeStep.ReapplyCheck : NativeStep.Preflight;
        await host.Native(preflightStep, store.Root, null, ct);
        report?.Invoke(Diagnostics.ApplyStage.Compile);
        var candidate = await prepared.Consume(op, request, host, ct);
        report?.Invoke(Diagnostics.ApplyStage.Baseline);
        var baseline = vault.Default() == null ? await host.Capture(ct) : null;
        if (baseline != null) That(original.All(p => baseline.Client.TryGetValue(p.Key, out var data) && data.SequenceEqual(p.Value)));
        string id = vault.First(() => baseline ?? throw new InvalidDataException());
        string folder = vault.DirectoryOf(id);
        var point = vault.Verify(id);
        var extra = await host.Additional(point, ct);
        if (extra.Count > 0) { vault.Supplement(id, extra); point = vault.Verify(id); }
        var prior = point.Records.TryGetValue("client-changes.json", out var changes) ? Files.Json(changes) : new JsonObject();
        var patch = before.Stage(uid, request, candidate, prior, op);
        var registry = ProfileRegistry.Stage(store.Root, patch, request, candidate);
        void Stable(bool stopped)
        {
            view.RequireStable(host.Observe(), stopped);
            That(new ClientImage(host.Read()).Revision == patch.Revision && point.Fingerprint == vault.Verify(id).Fingerprint &&
                candidate.Fingerprint == Digest(host.WithCache(request)) && host.HasGeoSite && host.HasGeoIp, "准备输入已变化");
        }
        Stable(false);
        bool restart = false, restarted = view.Desktop == null, desktopRestarted = false, committed = false, partial = false, firewall = false, uncertain = false;
        Guid? guard = null;
        var writes = new Stack<string>();
        bool reload = false;
        string status = "准备未完成";
        var reason = Diagnostics.JobFailure.None;
        try
        {
            report?.Invoke(Diagnostics.ApplyStage.Guard);
            if (view.Desktop != null)
            {
                restart = true;
                await host.Stop(view.Desktop, ct);
            }
            Stable(true);
            That(Compiler.Matches(request, candidate));
            var token = vault.StartGuard(id, GuardKind.Firewall, Identity.Current());
            guard = token;
            using (var ready = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                ready.CancelAfter(TimeSpan.FromSeconds(SnapshotVault.GuardReadySeconds));
                await host.Watch(token, ready.Token).WaitAsync(ready.Token);
            }
            await vault.UnderGuard(id, token, false, async verified =>
            {
                view.RequireStable(host.Observe(), true);
                That(point.Fingerprint == verified.Fingerprint && new ClientImage(host.Read()).Revision == patch.Revision);
                report?.Invoke(Diagnostics.ApplyStage.Client);
                vault.Journal(verified, patch.Journal);
                reload = true;
                await host.Reload(candidate.Yaml, ct);
                foreach (var (key, value) in patch.Targets)
                {
                    ct.ThrowIfCancellationRequested();
                    host.Replace(key, original.GetValueOrDefault(key), value);
                    writes.Push(key);
                }
                report?.Invoke(Diagnostics.ApplyStage.System);
                partial = true;
                await host.Native(NativeStep.System, folder, verified, ct);
            });
            await vault.UnderGuard(id, token, true, async verified =>
            {
                view.RequireStable(host.Observe(), true);
                report?.Invoke(Diagnostics.ApplyStage.Firewall);
                await host.Native(NativeStep.Firewall, folder, verified, ct);
                if (view.Desktop != null)
                {
                    desktopRestarted = true;
                    host.Restart(view.Desktop);
                    restarted = true;
                    restart = false;
                }
                report?.Invoke(Diagnostics.ApplyStage.Verify);
                await host.Native(NativeStep.Recheck, folder, verified, ct);
                await host.Confirm(candidate, ct);
                await host.Native(NativeStep.Audit, folder, verified, ct);
                var after = host.Observe();
                That((desktopRestarted ? after.Core.SameImage(view.Core) : after.Core == view.Core) && after.Pipe == view.Pipe && after.Running && after.Admin &&
                    (view.Desktop == null ? after.Desktop == null : after.Desktop?.SameImage(view.Desktop) == true));
                var final = new ClientImage(host.Read());
                That(final.Current == uid && final.Previous(uid) == candidate.Wrapper);
            });
            report?.Invoke(Diagnostics.ApplyStage.Publish);
            var registeredUids = registry.AsArray().Select(x => x!.AsObject().Str("Uid")).ToHashSet(Files.Names);
            var priorPlanPath = Files.Child(store.Root, "plan.json");
            var priorPlan = Files.Exists(priorPlanPath) ? Files.Read(priorPlanPath) : null;
            var ruleGenerators = new JsonObject();
            var ruleOrigins = new JsonObject();
            if (priorPlan != null)
            {
                foreach (var (key, value) in priorPlan.Obj("rule_generators"))
                    if (key != uid && registeredUids.Contains(key) && value != null) ruleGenerators[key] = value.DeepClone();
                foreach (var (key, value) in priorPlan.Obj("rule_origins"))
                    if (key != uid && registeredUids.Contains(key) && value != null) ruleOrigins[key] = value.DeepClone();
            }
            ruleGenerators[uid] = Maintenance.RuleJob.Generator;
            byte[]? appliedRulesBytes = null;
            if (origins is { Length: > 0 })
            {
                That(origins.Length == 4 && origins.All(o => !string.IsNullOrWhiteSpace(o.Url) && !string.IsNullOrWhiteSpace(o.Sha256) && o.Count > 0));
                ruleOrigins[uid] = System.Text.Json.JsonSerializer.SerializeToNode(origins)!;
                appliedRulesBytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(origins);
            }
            var stamp = new JsonObject
            {
                ["configuration_id"] = op.ToString("N"),
                ["configured_at"] = DateTimeOffset.UtcNow.ToString("O"),
                ["node"] = candidate.Profile.Node,
                ["region"] = candidate.Profile.RegionHint,
                ["subscription_uid"] = uid,
                ["registered_profiles"] = registry,
                ["rule_generators"] = ruleGenerators,
                ["core_program"] = view.Core.Path,
                ["core_sha256"] = view.Core.Hash,
                ["input_sha256"] = candidate.Fingerprint,
                ["generated_files"] = ArrayOf(patch.Targets.Keys.Where(k => !original.ContainsKey(k))),
                ["client_was_running"] = view.Desktop != null,
                ["client_program"] = view.Desktop?.Path,
                ["client_hash"] = view.Desktop?.Hash,
                ["client_pid"] = view.Desktop?.Process.Pid,
                ["client_birth"] = view.Desktop?.Process.Birth,
                ["locally_verified"] = true
            };
            if (ruleOrigins.Count > 0) stamp["rule_origins"] = ruleOrigins;
            vault.Publish(id, token, stamp, appliedRulesBytes);
            committed = true;
            guard = null;
            status = "本地确认通过";
            var result = vault.RecoverGuard(token, host);
            That(result is Verdict.Committed or Verdict.Stale);
        }
        catch (Exception failure)
        {
            reason = Diagnostics.JobHistory.Classify(failure);
            try
            {
                var frames = new System.Diagnostics.StackTrace(failure, false).GetFrames()
                    .Where(f => f.GetMethod()?.DeclaringType?.Namespace?.StartsWith("NetworkManager", StringComparison.Ordinal) == true)
                    .Select(f => f.GetMethod()!.DeclaringType!.Name + "." + f.GetMethod()!.Name).Take(12).ToArray();
                store.Save("deployment-failure.json", System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
                    { Time = DateTimeOffset.UtcNow, Error = failure.GetType().Name, failure.HResult, Frames = frames, committed, partial, reload, Count = writes.Count }));
            }
            catch { /* Recovery takes precedence over logging. */ }
            if (committed) uncertain = true;
            else
            {
                if (guard is { } token)
                {
                    try
                    {
                        var recovery = vault.RecoverGuard(token, host, request: true);
                        firewall = recovery == Verdict.Recovered;
                        uncertain = recovery is not (Verdict.NotArmed or Verdict.Recovered);
                    }
                    catch { uncertain = true; }
                }
                if (reload)
                {
                    try
                    {
                        if (view.Desktop != null && host.Observe().Desktop is { } live)
                        {
                            That(live.SameImage(view.Desktop));
                            await host.Stop(live, CancellationToken.None);
                            restart = true; restarted = false;
                        }
                        view.RequireStable(host.Observe(), true, allowRestartedCore: desktopRestarted);
                        foreach (string key in writes)
                            host.Replace(key, patch.Targets[key], original.GetValueOrDefault(key));
                        await host.Reload(before.Text("clash-verge.yaml"), CancellationToken.None);
                    }
                    catch { uncertain = true; }
                }
                status = partial || uncertain ? "未提交，系统状态需复核" : "未提交";
            }
        }
        finally
        {
            if (restart && view.Desktop != null)
                try
                {
                    if (host.Observe().Desktop == null) host.Restart(view.Desktop);
                    restarted = host.Observe().Desktop?.Path == view.Desktop.Path;
                }
                catch { restarted = false; }
        }
        bool? accepted = null;
        if (committed && !reconfigure)
        {
            report?.Invoke(Diagnostics.ApplyStage.Acceptance);
            try { accepted = await host.Accept(ct); }
            catch { accepted = false; }
        }
        if (committed) timing.Pass();
        else if (stop.IsCancellationRequested) timing.Cancel();
        return new(committed, restarted, firewall, uncertain || (!committed && partial), accepted, writes.Count, status) { Failure = reason };
    }

    public async Task Supplement(string id, string node, CancellationToken stop)
    {
        using var reservation = new FileStream(Files.Child(store.Root, "deployment.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        SnapshotVault.CheckConflicts(store.Root);
        var view = host.Observe();
        view.RequireStable(view, false);
        var baseline = vault.Existing(id, view.Core.Path, node);
        That(baseline.SystemRecorded);
        var plan = Files.Read(Files.Child(store.Root, "plan.json"));
        var current = new ClientImage(host.Read());
        That(current.Current == plan.Str("subscription_uid") && plan.Str("core_sha256") == view.Core.Hash &&
            ClientMerge.Wrapper(current.Previous(current.Current)).Node == node, "现有配置已变化，不能补充");
        var file = vault.DirectoryOf(id);
        await host.Native(NativeStep.Preflight, file, baseline, stop);
        var extra = await host.Additional(baseline, stop);
        if (extra.Count > 0) { vault.Supplement(id, extra); baseline = vault.Verify(id); }
        view.RequireStable(host.Observe(), false);
        That(vault.Existing(id, view.Core.Path, node).Fingerprint == baseline.Fingerprint);
        using var lease = store.Acquire();
        await host.Native(NativeStep.Supplement, file, baseline, stop);
        await host.Native(NativeStep.Audit, file, baseline, stop);
    }
}
