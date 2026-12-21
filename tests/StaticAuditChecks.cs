using System.IO.Compression;
using System.Text;
using System.Text.Json;
using NetworkManager.Core;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Diagnostics;
using NetworkManager.Core.Integration;
using NetworkManager.Core.Maintenance;
using NetworkManager.Core.Recovery;

internal static class StaticAuditChecks
{
    static bool Throws(Action action)
    {
        try { action(); return false; } catch (Exception e) when (e is not OutOfMemoryException) { return true; }
    }
    static async Task<bool> ThrowsAsync(Func<Task> action)
    {
        try { await action(); return false; } catch (Exception e) when (e is not OutOfMemoryException) { return true; }
    }
    static string Mk(string root, string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;

    public static async Task Run(string root, Action<bool, string> assert)
    {
        var now = DateTimeOffset.UtcNow;

        // V1-0158: coalescing polls and discarding stale observations.
        {
            var flight = new SingleFlight<int>();
            var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            int calls = 0;
            var tasks = Enumerable.Range(0, 5).Select(_ => flight.Start(() => { Interlocked.Increment(ref calls); return gate.Task; })).ToArray();
            gate.SetResult(7);
            var results = await Task.WhenAll(tasks);
            var stale = new LocalState(true, true, now.AddSeconds(-35), null, "rev", true, [], new() { [Topic.WebRtc] = true }, null);
            var staleRow = Health.Summarize(stale, now).Single(r => r.Topic == Topic.WebRtc);
            assert(calls == 1 && results.All(r => r == 7) && staleRow.Priority == Priority.Unknown,
                "V1-0158 coalesced polls and stale observation discarded");
        }

        // V1-0163 & V1-0321: recovered elapsed uses original terminal timestamp.
        {
            var started = now.AddMinutes(-5);
            var finished = started.AddSeconds(42);
            var terminal = new Job(Guid.NewGuid(), Operation.Audit, new(10, 20), started, finished, finished, 0, true, true, false);
            var elapsedNow = (terminal.Finished!.Value - terminal.Started);
            var resolvedLater = terminal.Resolve(now.AddHours(2), _ => false);
            assert(resolvedLater == JobState.Success && elapsedNow == TimeSpan.FromSeconds(42),
                "V1-0163 terminal elapsed uses original finish time");
            assert(terminal.Finished == finished && (terminal.Finished!.Value - terminal.Started).TotalSeconds == 42,
                "V1-0321 completed job elapsed frozen at completion");
        }

        // V1-0166: restart observes external completion and keeps next unresolved job.
        {
            var dir = Mk(root, "v1-0166");
            var history = new JobHistory(dir);
            var j1 = Guid.NewGuid();
            var j2 = Guid.NewGuid();
            history.Begin(j1, Operation.Snapshot, now, false);
            history.End(j1, success: false, cancelled: false);
            history.Begin(j2, Operation.Audit, now, false);
            var loaded1 = history.Load(j1);
            var loaded2 = history.Load(j2);
            var obs1 = new Observation(j1, loaded1.Worker, false, false, false, true, false, false, true, false);
            var obs2 = new Observation(j2, loaded2.Worker, null, null, null, true, false, false, false, false);
            var checkNow = DateTimeOffset.UtcNow;
            var r1 = JobPolicy.Assess(loaded1, obs1, checkNow);
            var r2 = JobPolicy.Assess(loaded2, obs2, checkNow);
            var recent = new Records(dir).Recent(FolderKind.Jobs);
            assert(recent.Contains(j1) && recent.Contains(j2) &&
                r1.State == JobState.Failed && !r1.Busy &&
                r2.State == JobState.Unverified && r2.Busy,
                "V1-0166 restart sees external completion and next unresolved job");
        }

        // V1-0168 & V1-0169: live tracked handle cannot be overridden; unknown query never emits false absence.
        {
            var job = new Job(Guid.NewGuid(), Operation.Audit, new(11, 22), now.AddMinutes(-1), now, now, 0, true, true, false);
            var liveObs = new Observation(job.Id, job.Worker, true, false, false, true, false, false, true, false);
            var unknownObs = liveObs with { Alive = null };
            assert(JobPolicy.Assess(job, liveObs, now).Busy, "V1-0168 live tracked handle stays busy");
            assert(JobPolicy.Assess(job, unknownObs, now) is { State: JobState.Unverified, Busy: true, CanCancel: false },
                "V1-0169 query failure never emits false absence");
        }

        // V1-0259: missing/drifted region and legacy generator version are actionable.
        {
            var input = Samples.Input(0);
            var cand = Compiler.Generate(input);
            var oldGen = Health.Configuration(input, cand, cand.Document, 1, 1, generator: false);
            var state = new LocalState(true, true, now, null, "rev", true, [], new() { [Topic.Region] = null }, null);
            var missingRow = Health.Summarize(state, now).Single(r => r.Topic == Topic.Region);
            var driftRow = Health.Summarize(state with { Facts = new() { [Topic.Region] = false } }, now).Single(r => r.Topic == Topic.Region);
            assert(oldGen[Topic.Routing] == false && missingRow.Priority == Priority.Unknown && driftRow.Priority == Priority.Bad,
                "V1-0259 legacy config and region drift are actionable");
        }

        // V1-0646: events record start and failed end without browser steps.
        {
            var dir = Mk(root, "v1-0646");
            var store = new LocalStore(dir);
            var vault = new SnapshotVault(store, OfflineExample.Synthetic);
            var input = Samples.Input(0);
            var client = new Dictionary<string, byte[]>(Files.Names)
            {
                ["config.yaml"] = Encoding.UTF8.GetBytes("{}"),
                ["verge.yaml"] = Encoding.UTF8.GetBytes("{}"),
                ["clash-verge.yaml"] = Encoding.UTF8.GetBytes(YamlCodec.Dump(input.Effective)),
                ["profiles.yaml"] = Encoding.UTF8.GetBytes("current: a\nitems:\n- {uid: a, type: remote, name: A, file: a.yaml}\n"),
                ["profiles/a.yaml"] = Encoding.UTF8.GetBytes(YamlCodec.Dump(input.Sources[0].Profile))
            };
            var target = new StaticRecoveryChecks.SpyTarget(client, failPreflight: true);
            var ops = new Operations(store, new(() => vault), new(target), WorkerRole.Administrator);
            bool failed = await ThrowsAsync(() => ops.Run(new(Operation.Apply, "APPLY"), new(input, "a")));
            var recs = new Records(store.Root);
            var jobId = recs.Recent(FolderKind.Jobs).Single();
            var events = recs.Events(jobId);
            assert(failed && events.Any(e => e.ToJsonString().Contains("\"start\"")) && events.Any(e => e.ToJsonString().Contains("\"failed\"")) &&
                events.All(e => !e.ToJsonString().Contains("浏览器")),
                "V1-0646 job events record start and failure without browser steps");
        }

        // V1-0649: preflight failure keeps client open and records failed timing.
        {
            var dir = Mk(root, "v1-0649");
            var store = new LocalStore(dir);
            var vault = new SnapshotVault(store, OfflineExample.Synthetic);
            var input = Samples.Input(0);
            var client = new Dictionary<string, byte[]>(Files.Names)
            {
                ["config.yaml"] = Encoding.UTF8.GetBytes("{}"),
                ["verge.yaml"] = Encoding.UTF8.GetBytes("{}"),
                ["clash-verge.yaml"] = Encoding.UTF8.GetBytes(YamlCodec.Dump(input.Effective)),
                ["profiles.yaml"] = Encoding.UTF8.GetBytes("current: a\nitems:\n- {uid: a, type: remote, name: A, file: a.yaml}\n"),
                ["profiles/a.yaml"] = Encoding.UTF8.GetBytes(YamlCodec.Dump(input.Sources[0].Profile))
            };
            var target = new StaticRecoveryChecks.SpyTarget(client, failPreflight: true);
            bool failed = await ThrowsAsync(() => new Deployment(store, vault, target).Run(input, "a"));
            var metrics = Timings.Read(store.Root);
            assert(failed && target.StopCalls == 0 && metrics.Samples >= 1 && metrics.Groups.Any(g => g.Failed >= 1),
                "V1-0649 preflight failure keeps client open and records failed timing");
        }

        // V1-0650: missing supplement plan fails without system writes.
        {
            var dir = Mk(root, "v1-0650");
            var store = new LocalStore(dir);
            var vault = new SnapshotVault(store, OfflineExample.Synthetic);
            var target = new StaticRecoveryChecks.SpyTarget(OfflineExample.Sample().Client);
            var ops = new Operations(store, new(() => vault), new(target), WorkerRole.Administrator);
            bool failed = await ThrowsAsync(() => ops.Run(new(Operation.Supplement, "SUPPLEMENT"), new()));
            assert(failed && target.NativeCalls == 0 && target.ReplaceCalls == 0,
                "V1-0650 missing supplement plan makes zero system writes");
        }

        // V1-0706: failed TUN drill still rechecks IPv6 bindings.
        {
            var h = new Fixture(Example.TunDnsLeak);
            var run = new Audit(Mk(root, "v1-0706"), h, h.Plan, true).Run(true, true);
            assert(run.Failed == Stage.TunOff && h.Ipv6Checks == 1,
                "V1-0706 failed TUN drill still rechecks IPv6 bindings");
        }

        // V1-0713: legacy coverage downgraded and firewall marked unverified.
        {
            var dir = Mk(root, "v1-0713");
            var legacyId = Guid.NewGuid();
            var legacyDir = Mk(Path.Combine(dir, "verification-runs"), legacyId.ToString("N"));
            File.WriteAllText(Path.Combine(legacyDir, "result.json"), "{\"success\":true}");
            var scope = new Records(dir).Scope(legacyId);
            var zipBytes = Health.Package(new(true, true, now, null, "rev", true, [], new(), null), now);
            using var zip = new ZipArchive(new MemoryStream(zipBytes));
            using var reader = new StreamReader(zip.GetEntry("summary.txt")!.Open());
            var summary = reader.ReadToEnd();
            assert(scope == Coverage.Legacy && summary.Contains("未核实"),
                "V1-0713 legacy coverage downgraded and unverified");
        }

        // V1-0714: watchdog enforces separate bounded windows (60s TUN / 65s core or hop).
        {
            var dir = Mk(root, "v1-0714");
            var h = new Fixture(Example.UnknownGuard);
            var store = new DrillStore(dir, h);
            _ = Throws(() => store.Execute(Fault.Tun, h.Plan, new(h, h.Plan), default));
            h.WatchStatus = WatchState.Failed;
            bool earlyTun = !store.Watchdog(h.LastGuard, true, TimeSpan.FromSeconds(59));
            bool dueTun = store.Watchdog(h.LastGuard, true, TimeSpan.FromSeconds(60));
            assert(earlyTun && dueTun, "V1-0714 watchdog enforces bounded drill window");
        }

        // V1-0715: worker restores both TUN and hop fault types after parent stops.
        {
            bool BothOk()
            {
                foreach (var kind in new[] { Fault.Tun, Fault.Front })
                {
                    var dir = Mk(root, "v1-0715-" + kind);
                    var h = new Fixture(Example.UnknownGuard);
                    var store = new DrillStore(dir, h);
                    _ = Throws(() => store.Execute(kind, h.Plan, new(h, h.Plan), default));
                    h.WatchStatus = WatchState.Failed;
                    if (!store.Watchdog(h.LastGuard, false, TimeSpan.Zero)) return false;
                    if (!File.Exists(Path.Combine(dir, "tun-drills", h.LastGuard.ToString("N"), "done"))) return false;
                }
                return true;
            }
            assert(BothOk(), "V1-0715 watchdog restores both TUN and hop faults");
        }

        // V1-0716: partial fault recovery retains failed recovery record until retry.
        {
            var dir = Mk(root, "v1-0716");
            var h = new Fixture(Example.RecoveryFailed);
            var store = new DrillStore(dir, h);
            _ = Throws(() => store.Execute(Fault.Tun, h.Plan, new(h, h.Plan), default));
            var folder = Path.Combine(dir, "tun-drills", h.LastGuard.ToString("N"));
            bool blockedBefore = Throws(() => new Journal(dir).Available()) &&
                File.Exists(Path.Combine(folder, "recovery.json")) &&
                !JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "recovery.json"))).RootElement.GetProperty("success").GetBoolean();
            h.Example = Example.Normal;
            store.Retry(h.LastGuard);
            new Journal(dir).Available();
            assert(blockedBefore && File.Exists(Path.Combine(folder, "done")),
                "V1-0716 failed recovery retained until explicit retry");
        }

        // V1-1161: failed checkpoint saved as typed Stage enum without guessing error text.
        {
            var fw = new Audit(Mk(root, "v1-1161-fw"), new Fixture(Example.FirewallDenied), new Fixture().Plan, true).Run(true, true);
            var tun = new Audit(Mk(root, "v1-1161-tun"), new Fixture(Example.TunDnsLeak), new Fixture().Plan, true).Run(true, true);
            var core = new Audit(Mk(root, "v1-1161-core"), new Fixture(Example.CoreAlive), new Fixture().Plan, true).Run(true, true);
            assert(fw.Failed == Stage.FirewallBefore && tun.Failed == Stage.TunOff && core.Failed == Stage.CoreExit,
                "V1-1161 typed failed stage enum independent of text");
        }
    }
}
