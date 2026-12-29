using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using NetworkManager.Core;
using NetworkManager.Core.Diagnostics;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Maintenance;
using NetworkManager.Core.Recovery;

static partial class AuditChecks
{
    sealed class Clock : TimeProvider
    {
        public long Seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }
    static void Diagnostics(AuditRun run)
    {
        var now = DateTimeOffset.UtcNow;
        var state = new LocalState(true, true, now, null, run.Revision, true, [Topic.Drill, Topic.RulesRecovery],
            new() { [Topic.Node] = false, [Topic.WebRtc] = true }, run);
        var rows = Health.Summarize(state, now);
        Check(rows.Take(2).All(r => r.Priority == Priority.Blocked) && rows[2].Topic == Topic.Node, "P01 recovery first");
        Check(rows.Single(r => r.Topic == Topic.History).Priority == Priority.Unknown, "V1-0322 pending recovery supersedes history");
        Check(OverviewStatus.Read(state, now) is { Pending: true, FullPassed: false }, "P03 pending dominates full history");
        state = state with { Pending = [] };
        {
            var id = Guid.NewGuid();
            var failed = run with { Id = id, Failed = Stage.Connectivity,
                Reports = [new(id, Stage.Connectivity, run.Revision, run.Version, false, null, null, [])] };
            var quick = state with { Last = failed, LastFull = run };
            var status = OverviewStatus.Read(quick, now);
            Check(status is { Quick: true, Failed: true, FullPassed: false } && status.AuditLabel.Contains("未通过"),
                "P03 quick check failure cannot be masked by coverage or history");
            Check(status.Unknown.Any(t => t.Contains("TUN")) && status.Changes.Contains("固定节点偏移"), "P03 unknown TUN and changed node");
            Check(OverviewStatus.Read(null, now).Unknown.Length > 0 &&
                OverviewStatus.Read(state with { Stale = true }, now).Unknown.Length == 8, "P03 stale and failed observations");
            Check(OverviewStatus.Read(state, now).FullPassed &&
                !OverviewStatus.Read(state with { Revision = "changed" }, now).FullPassed &&
                !OverviewStatus.Read(state with { ReadAt = now.AddDays(2) }, now.AddDays(2)).FullPassed, "P03 full history lifetime");
            Check(OverviewStatus.PreviousFull(quick, now).Contains("历史通过") &&
                OverviewStatus.PreviousFull(quick with { Revision = "changed" }, now).Contains("早于"), "P03 full evidence shown as history only");
            var historyDir = New();
            var history = new Evidence(historyDir);
            foreach (var audit in new[] { run, failed })
            {
                history.Start(audit.Id, audit.Simulated);
                foreach (var report in audit.Reports) history.Add(report);
                history.Finish(audit);
                if (audit.Id == run.Id)
                {
                    Check(history.LatestFull()?.Id == run.Id, "P03 full check produces its own evidence pointer");
                    File.Delete(Path.Combine(historyDir, "verification-full.json")); // emulate the single 3.0.x pointer
                }
            }
            Check(history.Latest().Id == failed.Id && history.LatestFull()?.Id == run.Id, "P03 quick check retains verified full evidence");
        }
        Check(Health.Summarize(state, now).Single(r => r.Topic == Topic.History).Priority == Priority.Historical, "P02 historical");
        Check(Health.Summarize(state with { ReadAt = now.AddDays(2) }, now.AddDays(2)).Single(r => r.Topic == Topic.History).Priority == Priority.Warning, "P01 older than 24h");
        Check(Health.Summarize(state with { Stale = true }, now).Single(r => r.Topic == Topic.History).Priority == Priority.Unknown, "V1-0330 stale collector cannot claim success");
        Check(Health.Summarize(state with { AppliedAt = run.At.AddSeconds(1) }, now).Single(r => r.Topic == Topic.History).Priority == Priority.Unknown, "V1-0441 older evidence");
        Check(Health.Summarize(state with { Revision = "changed" }, now).Single(r => r.Topic == Topic.History).Priority == Priority.Unknown, "V1-0441 rule change");
        Check(Health.Summarize(state, now.AddSeconds(30)).Single(r => r.Topic == Topic.WebRtc).Priority == Priority.Unknown, "P01 stale facts");
        Check(Health.Summarize(state with { Revision = "unrelated" }, now).Single(r => r.Topic == Topic.History).Priority == Priority.Unknown, "P02 stale audit");
        Check(Health.Summarize(state with { Configured = false, HasPlan = false, Pending = [] }, now).First().Priority == Priority.Idle, "P01 unconfigured");
        var input = Samples.Input(0); var candidate = Compiler.Generate(input);
        var changed = candidate.Document.DeepClone().AsObject();
        changed["rules"]![0] = "MATCH,DIRECT";
        changed["dns"]!["enable"] = false;
        changed["tun"]!["strict-route"] = false;
        var nodes = input.Sources[0].Profile["proxies"]!.AsArray(); nodes.Add(nodes[1]!.DeepClone());
        var facts = Health.Configuration(input, candidate, changed, 0, 1, true);
        Check(facts.Values.All(v => v == false), "P02 same count wrong policy and duplicate node");
        {
            var cleanInput = Samples.Input(0);
            var cleanCandidate = Compiler.Generate(cleanInput);
            var noGeo = Health.Configuration(cleanInput, cleanCandidate, cleanCandidate.Document, 0, 0, true);
            var wrongNode = Health.Configuration(cleanInput, cleanCandidate with { Profile = cleanCandidate.Profile with { Node = "Other" } }, cleanCandidate.Document, 1, 1, true);
            var exact = Health.Configuration(cleanInput, cleanCandidate, cleanCandidate.Document, 1, 1, true);
            var dupInput = Samples.Input(0);
            var dupNodes = dupInput.Sources[0].Profile["proxies"]!.AsArray();
            dupNodes.Add(dupNodes[1]!.DeepClone());
            var dup = Health.Configuration(dupInput, cleanCandidate, cleanCandidate.Document, 1, 1, true);
            bool brokenYamlRejected = false;
            try { _ = YamlCodec.Load("proxies: ["); } catch { brokenYamlRejected = true; }
            Check(noGeo[Topic.Geo] == false && wrongNode[Topic.Node] == false && exact[Topic.Geo] == true && exact[Topic.Node] == true &&
                dup[Topic.Node] == false && brokenYamlRejected, "V1-0551 exact source and rule files");
        }
        var system = new SystemEvidence(true, true, true, true, 0, 0, true, true, true, true, true, true, true, true, true, true, true);
        Check(system.Evaluate().Values.All(x => x == true), "P02 complete observations");
        var partial = (system with { PrivateBlocked = null, GlobalAddresses = 1, FirefoxInstallPolicy = false, TimeZone = null, RuntimeMatches = false }).Evaluate();
        Check(partial[Topic.Firewall] == null && partial[Topic.Ipv6] == false && partial[Topic.WebRtc] == false &&
            partial[Topic.Region] == null && partial[Topic.Core] == false, "P02 incomplete observations");
        const string secret = "fixture-path-secret";
        var first = run.Reports[1];
        var injected = first.Network! with { Check = secret, Attempts = [new Trial("https://fake.invalid/credential", 1, Wire.Error, false, false)] };
        var invalid = run with { Revision = secret, Reports = [first with { Revision = secret, Network = injected }] };
        var archive = Health.Package(state with { Revision = secret, Last = invalid }, now);
        using (var zip = new ZipArchive(new MemoryStream(archive)))
        {
            Check(zip.Entries.Select(e => e.FullName).SequenceEqual(["summary.txt", "diagnostics.json"]), "P04 allow list");
            foreach (var entry in zip.Entries)
            {
                using var stream = new StreamReader(entry.Open());
                string text = stream.ReadToEnd();
                Check(new[] { secret, "fake.invalid", "credential", run.Id.ToString(), run.Revision, now.Year.ToString(), "11.22.33.55", "US-02", Environment.CurrentDirectory }
                    .All(s => !text.Contains(s)), "P04 no raw data");
            }
        }
        var local = new LocalStore(New()); var lab = new Lab(local);
        Check(lab.Last() == null, "P03 no history");
        var failure = lab.Run(Example.RecoveryFailed);
        Check(lab.Pending().Length == 1 && lab.Logs.Read(FolderKind.Errors, failure.Id).Length > 0, "P03 recovery evidence");
        Reject(() => lab.Run(Example.Normal), "P03 blocked until recovery");
        lab.Retry(lab.Pending().Single());
        Check(lab.Pending().Length == 0 && lab.Last()!.Failed != null, "P03 recovery does not replace history");
        var complete = lab.Run(Example.Normal);
        Check(File.Exists(lab.Export()) && lab.Summary(complete).Contains("6/6"), "P04 local export");
        var records = lab.Logs;
        var dir = Path.Combine(records.Folder(FolderKind.Jobs), complete.Id.ToString("N"));
        File.WriteAllText(Path.Combine(dir, "console.log"), new string('好', 40000));
        File.WriteAllText(Path.Combine(dir, "elevated.log"), "管理员样例");
        var tail = records.Read(FolderKind.Jobs, complete.Id);
        Check(tail.Length == 30000 && tail.EndsWith("管理员样例"), "P03 console tail");
        Check(tail.StartsWith("好") && tail.Contains("管理员样例"), "V1-0468 elevated and regular console");
        File.WriteAllText(Path.Combine(dir, "elevated.log"), "");
        File.WriteAllText(Path.Combine(dir, "console.log"), "😀" + new string('x', 29999));
        Check(records.Read(FolderKind.Jobs, complete.Id) == new string('x', 29999), "V1-0439 do not split surrogate pair");
        Reject(() => records.Folder((FolderKind)100), "P03 folder restrictions");
        Check(records.Read(FolderKind.Jobs, Guid.NewGuid()) == "", "P03 missing file");
        var legacy = Guid.NewGuid();
        var old = Directory.CreateDirectory(Path.Combine(records.Folder(FolderKind.Audits), legacy.ToString("N"))).FullName;
        File.WriteAllText(Path.Combine(old, "result.json"), "{\"success\":true}");
        Check(records.Scope(legacy) == Coverage.Legacy, "P03 legacy classification");
        var job = new Job(Guid.NewGuid(), Operation.Audit, new(2, 9), now.AddMinutes(-1), now, null, null, true, false, false);
        Check(job.Resolve(now, _ => false) == JobState.Interrupted && job.Resolve(now, _ => null) == JobState.Unverified &&
            job.Resolve(now, _ => true) == JobState.Running, "B05 ownership");
        var seen = new Observation(job.Id, job.Worker, true, false, false, true, false, false, false, false);
        foreach (var blocked in new[]{seen with{Worker=new(2,10)},seen with{Children=true},seen with{LockHeld=true},
            seen with{ElevatedWrite=true},seen with{LocalRecovery=true},seen with{Alive=null},seen with{RecoveryPending=true}})
            Check(!JobPolicy.Assess(job, blocked, now).CanCancel, "B06 protected");
        Reject(() => JobPolicy.Cancel(job, Guid.NewGuid(), () => seen, _ => true, now), "B06 stale id");
        int observations = 0;
        Reject(() => JobPolicy.Cancel(job, job.Id, () => ++observations == 1 ? seen : seen with { LockHeld = true }, _ => true, now), "B06 race");
        Check(JobPolicy.Cancel(job, job.Id, () => seen, _ => { seen = seen with { Alive = false }; return true; }, now).State == JobState.Interrupted, "B06 observed exit");
        seen = seen with { Alive = true };
        var finished = job with { Finished = now, EndEvent = true, Exit = 0 };
        var exited = seen with { Alive = false, TerminalEvent = true };
        foreach (var sample in new[] { exited with { Alive = true }, exited with { Alive = null }, exited with { LockHeld = true }, exited with { Children = true } })
            Check(JobPolicy.Assess(finished, sample, now).Busy, "V1-0162 terminal record still busy");
        Check(!JobPolicy.Assess(finished, exited, now).Busy, "V1-0162 exited and unlocked");
        Check(JobPolicy.Assess(job, seen, now).Busy && JobPolicy.Assess(job, seen, now).CanCancel, "V1-0160 adopt live job");
        foreach (bool? alive in new bool?[] { false, null })
            Check(JobPolicy.Assess(job, seen with { Alive = alive }, now).Busy, "V1-0161 missing terminal evidence");
        var recovery = job with { Action = Operation.RecoverSettings };
        foreach (var uncertain in new[] { seen with { Alive = null }, seen with { Children = null }, seen with { LockHeld = null } })
        {
            var observed = uncertain with { LocalRecovery = true };
            Check(JobPolicy.Assess(recovery, observed, now) is { Busy: true, CanCancel: false }, "V1-0159 unknown recovery process");
            Check(JobPolicy.Assess(recovery, observed, now).State == JobState.Unverified, "V1-0165 unknown local recovery");
            Check(JobPolicy.Assess(job, uncertain, now) is { Busy: true, State: JobState.Unverified }, "V1-0167 query failure");
        }
        Check(JobPolicy.Assess(recovery, exited with { LocalRecovery = true, RecoveryPending = true }, now).Busy, "V1-0164 transaction pending");
        var live = seen with { Alive = true };
        Reject(() => JobPolicy.Cancel(job, job.Id, () => live, _ => true, now), "V1-0171 exit not observed");
        Check(!JobPolicy.Cancel(job, job.Id, () => live, _ => { live = live with { Alive = false }; return true; }, now).Busy, "V1-0170 confirmed exit");
        {
            var stuck = job with { Action = Operation.Restore };
            var deadWithoutEnd = seen with { Alive = false, TerminalEvent = false };
            var stuckState = JobPolicy.Assess(stuck, deadWithoutEnd, now);
            var cancelTarget = seen with { Alive = true };
            var cancelled = JobPolicy.Cancel(job, job.Id, () => cancelTarget, _ => { cancelTarget = cancelTarget with { Alive = false }; return true; }, now);
            Check(stuckState.State == JobState.Interrupted && !stuckState.CanCancel &&
                cancelled.State == JobState.Interrupted && !cancelled.Busy, "V1-0474 stuck job interrupted and cancellable policy");
        }
        Check(!JobPolicy.Assess(finished, exited with { Alive = true }, now).CanCancel, "V1-0475 completed wrapper protected");
        Check(JobPolicy.Assess(finished with { Cancelled = true }, exited, now).State == JobState.Cancelled &&
            JobPolicy.Assess(finished, exited, now).State == JobState.Success, "V1-0467 terminal statuses");
        Check((finished with { Exit = null }).Resolve(now, _ => false) == JobState.Unverified &&
            (finished with { Cancelled = true }).Resolve(now, _ => false) == JobState.Cancelled, "B05 no inferred success");
        var jobs = Enumerable.Range(0, 34).Select(i => finished with { Id = Guid.NewGuid(), Finished = now.AddSeconds(-i) }).ToArray();
        jobs[31] = jobs[31] with { Worker = new(3, 9) };
        jobs[32] = jobs[32] with { Worker = new(4, 9) };
        var mixed = jobs.Append(finished with { Worker = new(0, 0), Finished = now.AddSeconds(-40) });
        Check(Records.Expired(mixed, new HashSet<Guid>(), now, w => w.Pid switch { 3 => true, 4 => null, _ => false })
            .SequenceEqual(new[] { jobs[30].Id, jobs[33].Id }), "V1-0172 retain unknown active and invalid identities");
        Check(Records.Expired(jobs.Reverse(), new HashSet<Guid> { jobs[^1].Id }, now, _ => false).SequenceEqual(jobs.Skip(30).Take(3).Select(j => j.Id)), "B07 keep recent 30");
    }

    static void StorageChecks()
    {
        var isolated = New();
        var history = new JobHistory(isolated);
        var records = new Records(isolated);
        var attempt = Guid.NewGuid();
        var parent = Directory.CreateDirectory(records.Folder(FolderKind.Jobs)).FullName;
        var blocked = Path.Combine(parent, attempt.ToString("N"));
        File.WriteAllText(blocked, "reserved");
        bool failed = false;
        try { history.Begin(attempt, Operation.Verify, DateTimeOffset.UtcNow, false); }
        catch (IOException) { failed = true; }
        Check(failed && !Directory.EnumerateDirectories(parent).Any() && File.ReadAllText(blocked) == "reserved",
            "B09 partial start discarded");
        attempt = Guid.NewGuid();
        history.Begin(attempt, Operation.Verify, DateTimeOffset.UtcNow, false);
        failed = false;
        try { history.Begin(attempt, Operation.Audit, DateTimeOffset.UtcNow, true); }
        catch (IOException) { failed = true; }
        Check(failed && history.Load(attempt).Action == Operation.Verify, "B09 duplicate launch preserved original");

        var root = New();
        var clock = new Clock();
        var reserved = new HashSet<Guid>();
        var storage = new Storage(root, () => reserved, clock);
        string Write(string name, string value)
        {
            var file = Path.Combine(root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, value);
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-40));
            return file;
        }
        Guid op = Guid.NewGuid();
        const string line = "{\"action\":\"apply\",\"stage\":\"client.publish\",\"elapsed_ms\":1,\"status\":\"passed\"}";
        var one = Write($"performance/{op:N}.1.jsonl", string.Join('\n', Enumerable.Range(1, 20).Select(i => line.Replace("\":1,", "\":" + i + ","))));
        Write($"performance/{op:N}.2.steps.jsonl", line.Replace("client.publish", "step.1").Replace("passed", "cancelled"));
        Write($"performance/{Guid.NewGuid():N}.3.jsonl", "broken");
        Write($"performance/{Guid.NewGuid():N}.4.jsonl", new string('x', 524289));
        var baseline = Write("snapshots/keep.bin", "untouched");
        var metrics = storage.Inspect().Performance;
        Check(metrics is { Samples: 21, Operations: 1, Invalid: 2 } && metrics.Groups[0] is { P95: 19, Mean: 10.5 } && metrics.Groups[1].Cancelled == 1, "P05 p95 per operation");
        using (var ignored = Timings.Start(root, op, "secret", "arbitrary")) ignored.Pass();
        using (var io = Timings.Start(baseline, op, "audit", "step.1")) io.Pass();
        Check(Timings.Read(root).Samples == 21, "P05 ignore invalid and IO failure");
        Reject(() => storage.Preview(Bucket.Snapshots), "P06 baseline immutable");
        Reject(() => storage.Preview(Bucket.Performance, 1), "P06 retention");
        var preview = storage.Preview(Bucket.Performance);

        Check(preview.Files.Length == 2, "P06 only valid performance");
        storage.Preview(Bucket.Performance, 90);
        Reject(() => storage.Confirm(preview.Token), "P07 superseded");
        preview = storage.Preview(Bucket.Performance);
        clock.Seconds += 301;
        Reject(() => storage.Confirm(preview.Token), "P07 expired");
        preview = storage.Preview(Bucket.Performance);
        using (new Journal(root).Enter()) Reject(() => storage.Confirm(preview.Token), "P07 operation lock");
        preview = storage.Preview(Bucket.Performance);
        var date = File.GetLastWriteTimeUtc(one);
        File.WriteAllText(one, File.ReadAllText(one).Replace("\":1,", "\":2,"));
        File.SetLastWriteTimeUtc(one, date);
        Reject(() => storage.Confirm(preview.Token), "P07 digest changed");
        preview = storage.Preview(Bucket.Performance);
        var gone = storage.Confirm(preview.Token);
        Check(!gone.Incomplete && gone.Count == 2 && File.Exists(baseline) && !File.Exists(one), "P07 delete exact handles");
        Reject(() => storage.Confirm(preview.Token), "P07 single use");
        var id = Guid.NewGuid();
        Write($"gui/jobs/{id:N}/console.log", "fixture");
        Write($"gui/jobs/{id:N}/status.json", JsonSerializer.Serialize(new { state = "success", finished = DateTimeOffset.UtcNow.AddDays(-41) }));
        foreach (string status in new[] { "running", "unknown", "unverified", "failed" })
        {
            var folder = $"gui/jobs/{Guid.NewGuid():N}/";
            Write(folder + "console.log", "private");
            Write(folder + "events.jsonl", "sample");
            var path = Write(folder + "status.json", JsonSerializer.Serialize(new { state = status, finished = DateTimeOffset.UtcNow.AddDays(-41) }));
            if (status == "failed") File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        var staleJob = storage.Preview(Bucket.Jobs);
        Check(staleJob.Files.Length == 1 && staleJob.Files[0].Name == $"gui/jobs/{id:N}/console.log", "V1-0491 only old terminal console");
        Write($"gui/jobs/{id:N}/status.json", "{\"state\":\"running\"}");
        Reject(() => storage.Confirm(staleJob.Token), "V1-0491 status changed");
        Write($"gui/jobs/{id:N}/status.json", JsonSerializer.Serialize(new { state = "success", finished = DateTimeOffset.UtcNow.AddDays(-41) }));
        var job = storage.Preview(Bucket.Jobs);
        reserved.Add(id);
        Reject(() => storage.Confirm(job.Token), "P07 protected job");
        string pkg = "NetworkManager-3.0.0-win-x64.zip", prefix = $"packages/{id:N}/";
        string archive = Write(prefix + pkg, "package");
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(archive)));
        Write(prefix + pkg + ".sha256", hash + "  " + pkg);
        Write(prefix + "result.json", JsonSerializer.Serialize(new { id = id.ToString("N"), filename = pkg, sha256 = hash }));
        Check(storage.Preview(Bucket.Packages).Files.Length == 0, "P06 current package protected");
        reserved.Clear();
        var pack = storage.Preview(Bucket.Packages);
        Check(pack.Files.Length == 3 && storage.Confirm(pack.Token).Count == 3, "P06 verified package trio");
        for (int i = 0; i < 502; i++) Write($"performance/{Guid.NewGuid():N}.4.jsonl", line);
        Check(Timings.Read(root) is { Limited: true, Samples: <= 500 }, "P05 500 files");
        Check(storage.Preview(Bucket.Performance) is { Limited: true, Files.Length: 198 }, "P07 batch limit");
        for (int i = 0; i < 5; i++) File.WriteAllText(Write($"performance/{op:N}.{10 + i}.jsonl", ""), string.Join('\n', Enumerable.Repeat(line, 4500)));
        Check(Timings.Read(root) is { Limited: true, Samples: 20000 }, "P05 20000 records");
    }
}
