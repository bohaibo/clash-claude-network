using NetworkManager.Core.Maintenance;
using NetworkManager.Core.Configuration;
using System.Text;
using System.Text.Json.Nodes;
using System.Security.Cryptography;

static partial class MaintenanceChecks
{
    static async Task Refuse(Func<Task> body, string label)
    {
        try { await body(); } catch { Check(true, label); return; }
        throw new Exception("Accepted " + label);
    }
    sealed class Broken : Preview.Memory
    {
        public bool Stuck = true;
        public override void Replace(string key, byte[]? expected, byte[]? value)
        {
            if (Stuck && (key == "b" || value == null)) throw new IOException();
            base.Replace(key, expected, value);
        }
    }
    static void Recovery(string root)
    {
        var j = new Journal(root);
        var previous = Path.Combine(root, "gui", "settings-transactions", new string('a', 32));
        Directory.CreateDirectory(previous);
        var prior = Path.Combine(previous, "transaction.json");
        foreach (var raw in new[] { "{\"phase\":\"applying\"}", "{\"phase\":\"recovery_failed\"}", "{}", "[]", "{broken" })
        {
            File.WriteAllText(prior, raw);
            Reject(j.Available, "B03 malformed or pending settings");
        }
        foreach (var phase in new[] { "committed", "rolled_back" })
        {
            File.WriteAllText(prior, System.Text.Json.JsonSerializer.Serialize(new { phase }));
            j.Available();
            Check(true, "B03 terminal settings " + phase);
        }
        File.Delete(prior);
        j.Available();
        Check(true, "B03 no settings transaction");
        var marker = Path.Combine(root, "rule-update-pending.json");
        foreach (var raw in new[] { "{}", "{broken", "{\"id\":\"" + new string('b', 32) + "\"}" })
        {
            File.WriteAllText(marker, raw);
            Reject(j.Available, "B03 unresolved rule transaction");
        }
        File.Delete(marker);
        j.Available();
        Check(true, "B03 no rule transaction");
        var recoveryId = Guid.NewGuid();
        var active = System.Text.Json.JsonSerializer.Serialize(new { Id = recoveryId, Hash = new string('a', 64) });
        string firewall = Path.Combine(root, "pending-firewall.json");
        string taskMarker = Path.Combine(root, "schedule-pending.json");
        File.WriteAllText(marker, active);
        Reject(() => { using var held = j.Enter(); j.Available(); }, "V1-0503 rule recovery prevents normal updates");
        using (var next = j.Enter()) Check(j.Pending("rules") == recoveryId, "V1-0503 lease released after rejection");
        Reject(j.Available, "V1-0570 before reconfiguration");
        Reject(j.BeforeRestore, "V1-0575 before baseline access");
        File.WriteAllText(prior, "{\"phase\":\"applying\"}");
        Reject(() => j.BeforeRuleRecovery(recoveryId), "V1-0569 pending settings");
        File.Delete(prior);
        File.WriteAllText(firewall, System.Text.Json.JsonSerializer.Serialize(new { token = "guard-" + new string('b', 32) }));
        Reject(() => j.BeforeRuleRecovery(recoveryId), "V1-0569 pending firewall");
        File.Delete(marker);
        File.WriteAllText(taskMarker, active);
        Reject(() => j.BeforeSettingsRecovery(recoveryId), "V1-0573 pending firewall");
        File.Delete(firewall);
        j.BeforeSettingsRecovery(recoveryId);
        File.Delete(taskMarker);
        j.Available();
        Check(true, "V1-0573 release");
        var slots = new Broken();
        Reject(() => j.Commit("rules", slots, new() { ["a"] = [1], ["b"] = [2] }, true, () => { }), "K10 interrupted");
        Guid id = j.Pending("rules")!.Value;
        Reject(j.Ready, "K10 pending");
        var taskId = Guid.NewGuid();
        var taskFile = Path.Combine(root, "schedule-pending.json");
        File.WriteAllText(taskFile, System.Text.Json.JsonSerializer.Serialize(new { Id = taskId, Hash = new string('0', 64) }));
        Reject(() => j.Recover("task", taskId, slots), "S22 rules before settings");
        Check(j.Pending("task") == taskId && j.Pending("rules") == id, "S22 retain both markers");
        File.Delete(taskFile);
        Reject(() => j.Recover("rules", Guid.NewGuid(), slots), "K10 id");
        slots.Stuck = false;
        slots.State["a"] = [3];
        Reject(() => j.Recover("rules", id, slots), "K10 user edit");
        slots.State["a"] = [1];
        var backup = Path.Combine(root, "rule-updates", id.ToString("N"), "before.json");
        var bytes = File.ReadAllBytes(backup);
        File.WriteAllBytes(backup, [1]);
        Reject(() => j.Recover("rules", id, slots), "K10 corrupt backup");
        File.WriteAllBytes(backup, bytes);
        j.Recover("rules", id, slots);
        Check(slots.State.Count == 0 && j.Pending("rules") == null, "K10 local recovery");
        byte[]? pointer = null;
        var path = Path.Combine(root, "rule-update-pending.json");
        j.Commit("rules", slots, new() { ["a"] = [4] }, false, () => { });
        var dir = Directory.GetFiles(Path.Combine(root, "rule-updates"), "committed.json", SearchOption.AllDirectories).Single();
        pointer = File.ReadAllBytes(dir);
        File.WriteAllBytes(path, pointer);
        slots.State["a"] = [5];
        Reject(() => j.Recover("rules", j.Pending("rules")!.Value, slots), "K12 post-commit edit");
        slots.State["a"] = [4];
        j.Recover("rules", j.Pending("rules")!.Value, slots);
        Check(slots.Read("a")![0] == 4, "K12 committed preserved");
    }
    sealed class Archivable : ITasks, ITaskArchive
    {
        public Registration? Current;
        public TaskBackup? Archive;
        public bool Busy => false;
        public bool Fail;
        public Registration? Read() => Current;
        public void Write(Registration? expected, Registration? next)
        {
            if (Current != expected) throw new IOException();
            Current = next; Archive = null;
            if (Fail) throw new IOException();
        }
        public TaskBackup Capture(Registration expected) => Current == expected && Archive != null ? Archive : throw new InvalidDataException();
        public void Restore(Registration? expected, Registration original, TaskBackup backup)
        {
            if (Current != expected || Fail) throw new IOException();
            Current = original; Archive = backup;
        }
    }
    sealed class FaultyTasks(string settingsPath) : ITasks
    {
        public Registration? Current;
        public bool FailVerifyOnce;
        public bool FailRollback;
        public bool FailBeforeMutate;
        public bool FailVerifyAlways;
        public int WriteCalls;
        public bool Busy
        {
            get
            {
                if (FailVerifyAlways && WriteCalls > 0) return true;
                if (FailVerifyOnce && File.Exists(settingsPath)) { FailVerifyOnce = false; return true; }
                return false;
            }
        }
        public Registration? Read() => Current;
        public void Write(Registration? expected, Registration? value)
        {
            WriteCalls++;
            if (FailBeforeMutate) throw new IOException("写入前故障");
            if (FailRollback && value == null && Current != null) throw new IOException("回滚失败");
            if (Current != expected) throw new IOException();
            Current = value;
        }
    }
    static void Scheduling(string root)
    {
        var tasks = new Preview.Tasks();
        var settings = new TaskSettings(root, "sid", "v2.exe", tasks);
        Check(Schedule.Load(root) == new Schedule(), "L01 defaults");
        using (new Journal(root).Enter())
            Reject(() => settings.Save(new()), "V1-0726 operation lock");
        Check(tasks.Item == null && !File.Exists(Path.Combine(root, "ui-settings.json")), "V1-0726 untouched");
        foreach (var invalid in new[] { "", " 7 ", "７", "1.0", "1.9", "true", "0", "366", "+7", new string('9', 1000) })
            Reject(() => Schedule.FromFields("13:00", invalid), "L01 strict form interval");
        Check(Schedule.FromFields("13:00", "7").Days == 7, "L01 accepted integer");
        foreach (int d in new[] { 0, 366 }) Reject(() => new Schedule(Days: d).Checked(), "L01 days");
        Reject(() => new Schedule(Time: "24:00").Checked(), "L01 time");
        var file = Path.Combine(root, "ui-settings.json");
        foreach (var invalid in new[] { "true", "false", "1.0", "1.9", "Infinity", "-Infinity", "NaN", "null", "[]", "{}", "\"1.9\"", "\" 7 \"", "\"７\"", new string('9', 1000) })
        {
            var original = "{\"update\":{\"mode\":\"scheduled\",\"days\":" + invalid + "}}";
            File.WriteAllText(file, original);
            Reject(() => settings.Save(new()), "V1-0478 invalid days");
            Check(tasks.Item == null && File.ReadAllText(file) == original, "V1-0478 unchanged");
        }
        File.WriteAllText(file, "{\"update\":");
        Reject(() => settings.Disable(), "V1-0482 corrupt settings");
        Check(File.ReadAllText(file) == "{\"update\":", "V1-0482 unchanged");
        File.WriteAllBytes(file, new Schedule().Encode());
        foreach (var bad in new Schedule[] { new("auto"), new("manual", "24:00"), new("scheduled", "9:00"), new("manual", "13:60"), new(Days: 0), new(Days: 366), new(Time: "25:00") })
        {
            Reject(() => settings.Save(bad), "V1-0481 invalid settings");
            Check(tasks.Item == null && Schedule.Load(root) == new Schedule(), "V1-1082 no registration");
        }
        foreach (var valid in new Schedule[] { new("manual", "08:15"), new("scheduled", "23:59", 30) })
        {
            settings.Save(valid);
            Check(Schedule.Load(root) == valid && JsonNode.Parse(File.ReadAllBytes(file))!["version"]!.GetValue<int>() == 2, "V1-0480 settings roundtrip");
        }
        settings.Disable();
        Check(Schedule.Load(root) == new Schedule("manual", "23:59", 30) && tasks.Item == null, "L01 keep saved schedule on disable");
        File.WriteAllText(file, "{\"update\":{\"mode\":\"manual\",\"days\":true}}");
        Reject(() => settings.Save(new()), "L01 invalid file");
        File.WriteAllText(file, "{\"update\":{\"mode\":\"manual\"}}");
        Check(Schedule.Load(root).Mode == "manual", "L01 legacy");
        settings.Save(new("scheduled", "23:59", 365));
        Check(settings.Matches(Schedule.Load(root)), "L02 matching");
        var owned = tasks.Item!;
        foreach (var other in new[] { owned with { Sid = "another" }, owned with { Elevated = false }, owned with { Exe = "other" }, owned with { Single = false } })
        {
            tasks.Item = other;
            Reject(() => settings.Save(new("manual")), "L02 ownership");
        }
        tasks.Item = owned; tasks.Running = true;
        Reject(() => settings.Save(new("manual")), "L03 running");
        tasks.Running = false;
        using (var hold = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            Reject(() => settings.Save(new("manual")), "L03 rollback");
        Check(tasks.Item == owned && new Journal(root).Pending("task") == null, "L03 task restored");
        settings.Save(new("manual"));
        Check(tasks.Item == null && settings.Matches(Schedule.Load(root)), "L02 manual removal");
        var archive = new TaskBackup("<Task><Settings><Enabled>false</Enabled></Settings></Task>", "fixture-dacl");
        var disabled = owned with { Enabled = false };
        var scheduler = new Archivable { Current = disabled, Archive = archive, Fail = true };
        var registration = new TaskSettings(root, "sid", "v2.exe", scheduler);
        Reject(() => registration.Save(new Schedule()), "L03 interrupted task registration");
        var pending = new Journal(root).Pending("task")!.Value;
        scheduler.Fail = false;
        var checkpoint = Path.Combine(root, "task-updates", pending.ToString("N"), "before.json");
        var intact = File.ReadAllBytes(checkpoint);
        var beforeTask = scheduler.Current;
        File.WriteAllText(checkpoint, "tampered");
        Reject(() => registration.Recover(pending), "V1-0730 tampered checkpoint");
        Check(scheduler.Current == beforeTask && scheduler.Archive == null && new Journal(root).Pending("task") == pending, "V1-0730 no replay");
        File.WriteAllBytes(checkpoint, intact);
        Reject(() => registration.Recover(Guid.NewGuid()), "V1-1087 foreign recovery");
        Check(new Journal(root).Pending("task") == pending && !Guid.TryParse("../outside", out _), "V1-1087 scoped recovery");
        new TaskSettings(root, "sid", "v2.exe", scheduler).Recover(pending);
        Check(scheduler.Archive == archive && scheduler.Current == disabled && new Journal(root).Pending("task") == null,
            "L03 original XML DACL and disabled state");
        scheduler.Current = null; scheduler.Archive = null; scheduler.Fail = true;
        Reject(() => registration.Save(new Schedule()), "L03 absent before registration");
        pending = new Journal(root).Pending("task")!.Value;
        scheduler.Fail = false;
        registration.Recover(pending);
        Check(scheduler.Current == null && new Journal(root).Pending("task") == null, "L03 absent after rollback");
        {
            var txDir = Directory.CreateDirectory(Path.Combine(root, "v1-settings-tx")).FullName;
            var txFile = Path.Combine(txDir, "ui-settings.json");
            var faulty = new FaultyTasks(txFile);
            var txSettings = new TaskSettings(txDir, "sid", "v2.exe", faulty);
            faulty.FailVerifyOnce = true;
            Reject(() => txSettings.Save(new("scheduled", "09:00")), "V1-0723 file write failure triggers rollback");
            Check(!File.Exists(txFile) && faulty.Current == null && new Journal(txDir).Pending("task") == null, "V1-0723 absent file and absent task restored");

            faulty.FailVerifyOnce = true;
            faulty.FailRollback = true;
            Reject(() => txSettings.Save(new("scheduled", "09:00")), "V1-0724 rollback failure throws");
            var stuck = new Journal(txDir).Pending("task");
            Check(stuck != null, "V1-0724 rollback failure stays pending");
            Reject(() => txSettings.Save(new("manual", "09:00")), "V1-0724 pending blocks next save");
            faulty.FailRollback = false;
            txSettings.Recover(stuck!.Value);
            Check(!File.Exists(txFile) && faulty.Current == null && new Journal(txDir).Pending("task") == null, "V1-0724 recovered cleanly");

            txSettings.Save(new("scheduled", "09:00"));
            var existingTask = faulty.Current;
            faulty.WriteCalls = 0;
            faulty.FailBeforeMutate = true;
            faulty.FailVerifyAlways = true;
            Reject(() => txSettings.Save(new("manual", "09:00")), "V1-0729 crash before task write");
            var preCrash = new Journal(txDir).Pending("task");
            Check(preCrash != null && faulty.Current == existingTask, "V1-0729 task untouched when write failed before mutate");
            faulty.FailBeforeMutate = false;
            faulty.FailVerifyAlways = false;
            faulty.WriteCalls = 0;
            txSettings.Recover(preCrash!.Value);
            Check(new Journal(txDir).Pending("task") == null && faulty.WriteCalls == 0 && faulty.Current == existingTask, "V1-0729 crash before task write needs no task rollback");
        }
    }
    static async Task Rules(string root)
    {
        var next = await Bundle.Fetch(Preview.Source, default);
        await FrozenRuleCases(root, next);
        var old = next with { Lists = next.Lists with { Domains = next.Lists.Domains[..8000] } };
        foreach (string bad in new[] { "", "<html>", "payload: ['com']", "payload: ['d.cn']", "payload: ['bad name']" })
            Reject(() => Bundle.Parse(0, Encoding.UTF8.GetBytes(bad)), "K01 malformed/truncated");
        var lan = Bundle.Parse(3, Encoding.UTF8.GetBytes("payload: ['10.0.0.0/8','10.0.0.0/8','198.18.0.0/15']"));
        Check(lan.SequenceEqual(["10.0.0.0/8"]), "K02 normalized");
        var migration = old with { Sources = [] };
        Reject(() => Review.Compare(migration, next, true), "K03 scheduled");
        Check(!Review.Compare(migration, next, false).NeedsApproval, "K03 manual");
        Check(!new Delta(1000, 50, 50).Large && new Delta(1000, 50, 51).Large && new Delta(0, 101, 0).Large, "K04 threshold");
        Bundle With(params string[] ips) => next with { Lists = next.Lists with { Ips = ips } };
        Check(Review.Compare(With("10.0.0.0/16", "10.1.0.0/16"), With("10.0.0.0/15"), false).AddedV4 == 0, "S19 merged CIDRs");
        Reject(() => Review.Compare(With(), With("12.0.0.0/15"), false), "K05 wide");
        Check(Review.Compare(With("12.0.0.0/16"), With("12.0.0.0/15"), false).AddedV4 == 65536, "K05 partial");
        Check(Review.Compare(With("12.0.0.0/15"), With("12.0.0.0/16", "12.1.0.0/16"), false).AddedV4 == 0, "K05 split");
        Reject(() => Review.Compare(next, next with { Lists = next.Lists with { Private = [] } }, false), "K05 private");
        var bgp = new Origin(Bundle.IpUrl, Review.Bgp, 3001);
        Check(Review.ExceptionApplies(Bundle.IpUrl, bgp, 2816, 3000, false) &&
            !Review.ExceptionApplies(Bundle.IpUrl, bgp, 2817, 3000, false) && !Review.ExceptionApplies(Bundle.IpUrl, bgp, 2816, 3000, true) &&
            !Review.ExceptionApplies(Bundle.IpUrl, bgp with { Sha256 = "0" + Review.Bgp[1..] }, 1, 2, false) &&
            !Review.ExceptionApplies("", bgp, 1, 2, false) && !Review.ExceptionApplies(Bundle.IpUrl, bgp, 1, 1, false), "K06 exact exception");
        var first = new ProfileInput("main", Samples.Input(1), old, "old");
        var side = new ProfileInput("side", Samples.Input(3), next, RuleJob.Generator);
        var client = new Preview.Client(new("main", "one", [first, side]));
        int sync = 0;
        var job = new RuleJob(root, client, Preview.Source, _ => { sync++; return Task.CompletedTask; });
        await Refuse(() => job.Run(true), "L04 manual stays manual");
        new TaskSettings(root, "sid", "path", new Preview.Tasks()).Save(new());
        using (new Journal(root).Enter()) await Refuse(() => job.Run(true), "L04 operation lock");
        string ticket = (await job.Run(true)).Ticket!;
        Check(ticket.Length == 64 && ticket.All(char.IsAsciiHexDigitLower), "K07 64 hex review id");
        var offline = new RuleJob(root, client, (_, _) => throw new HttpRequestException("offline"));
        await Refuse(() => offline.Run(false, ticket), "K07 download interrupted before approval");
        Check(RuleJob.PendingReview(root)?.Id == ticket, "K07 download failure preserves pending review");
        var summary = RuleJob.ReviewTicket(root);
        Check(summary.Id == ticket && summary.Changes.Any(r => r.NeedsApproval), "K07 reviewed exact summary");
        File.WriteAllText(Path.Combine(root, "review-summary.json"), "{}");
        Reject(() => RuleJob.ReviewTicket(root), "K07 tampered summary");
        client.Input = client.Input with { InputRevision = "two" };
        await Refuse(() => job.Run(false, ticket), "K07 changed input");
        File.WriteAllText(Path.Combine(root, "review.json"), "{corrupt");
        Check(RuleJob.PendingReview(root) == null, "K07 corrupt review ignored by PendingReview");
        await Refuse(() => job.Run(false, new string('0', 64)), "K07 corrupt review rejects approval");
        ticket = (await job.Run(false)).Ticket!;
        await Refuse(() => job.Run(false, new string('0', 64)), "K07 unrelated approval rejected");
        Check(RuleJob.PendingReview(root)?.Id == ticket, "K07 obsolete approval cannot consume a newer review");
        var publish = await job.Run(false, ticket);
        Check(publish.State == "已发布" && client.Read("side.source") != null && client.Read("side.yaml") == null && sync == 1, "K08 companions");
        await Refuse(() => job.Run(false, ticket), "K07 replay");
        first = first with { Previous = next, Generator = RuleJob.Generator };
        client.Input = client.Input with { Profiles = [first, side] };
        Check((await job.Run(true)).State == "无变化" && client.Reloads == 1 && sync == 2, "K09 no reload and retry");
        var sources = first.Request.Sources;
        sources[0] = sources[0] with { Traffic = new Quota(22, 33, 111, 0) };
        Check((await job.Run(true)).State == "仅流量" && client.Reloads == 1, "K11 traffic only");
        sources[0].Profile["proxies"]![0]!["port"] = 8765;
        Check((await job.Run(true)).State == "已发布" && client.Reloads == 2, "K11 entry changed");
        var stale = new RuleJob(root, client, (url, stop) =>
        {
            client.Input = client.Input with { InputRevision = "three" }; return Preview.Source(url, stop);
        });
        await Refuse(() => stale.Run(true), "K07 unchanged recheck");
        var invalid = side with { Previous = next with { Lists = next.Lists with { Lan = [] } } };
        client.Input = client.Input with { Profiles = [first, invalid] };
        await Refuse(() => job.Run(true), "K08 companion hard stop");
        Check(client.Reloads == 2 && sync == 4, "K08 no partial reload");
    }
}
