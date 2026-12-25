using NetworkManager.Core.Maintenance;
using NetworkManager.Core.Configuration;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json;

static partial class MaintenanceChecks
{
    sealed class FilesHost : IRuleFiles
    {
        public Dictionary<string, byte[]> Data = new();
        public required RuleContext Registry;
        public bool RejectNext;
        public bool RejectAll;
        public string? FailWritePath;
        public int Reloads;
        public Dictionary<string, byte[]> ClientFiles() => Data;
        public RuleContext Context() => Registry;
        public void ReplaceClient(string path, byte[]? expected, byte[]? value)
        {
            if (FailWritePath == path) { FailWritePath = null; throw new IOException("模拟写入失败"); }
            if (!Data[path].SequenceEqual(expected!)) throw new InvalidDataException();
            Data[path] = value!;
        }
        public void Check(string yaml) { _ = YamlCodec.Load(yaml); }
        public void ReloadAndConfirm(Candidate c)
        {
            Reloads++;
            if (RejectAll) throw new InvalidDataException("模拟重载持续失败");
            if (RejectNext) { RejectNext = false; throw new InvalidDataException(); }
            if (c.Profile.Node != "chain" || c.Document["rules"]!.AsArray().Count == 0) throw new InvalidDataException();
        }
    }
    static async Task RealFormat(string root)
    {
        var next = await Bundle.Fetch(Preview.Source, default);
        var input = Samples.Input(1) with { Rules = next.Lists with { Domains = next.Lists.Domains[..10000] } };
        var c = Compiler.Generate(input);
        var link = new Link("managed", "script", "rule.js", "managed.yaml", input.Choice, c.Profile.Node);
        var host = new FilesHost { Registry = new([link], input.Bypass!, new()) };
        var d = host.Data;
        d["profiles.yaml"] = Encoding.UTF8.GetBytes("""
        current: managed
        items:
          - {uid: a, type: remote, file: source.yaml, name: Sample, extra: {upload: 10, download: 30, total: 100, expire: 1800000000}}
          - {uid: managed, type: local, file: managed.yaml, name: chain, option: {script: script}}
          - {uid: script, type: script, file: rule.js}
        """);
        d["profiles/source.yaml"] = Encoding.UTF8.GetBytes(YamlCodec.Dump(input.Sources[0].Profile));
        d["profiles/managed.yaml"] = Encoding.UTF8.GetBytes(YamlCodec.Dump(c.Profile.Source));
        d["profiles/rule.js"] = Encoding.UTF8.GetBytes(c.Wrapper);
        d["clash-verge.yaml"] = Encoding.UTF8.GetBytes(c.Yaml);
        d["config.yaml"] = d["verge.yaml"] = "{}"u8.ToArray();
        string dir = Directory.CreateDirectory(Path.Combine(root, "file-job")).FullName;
        var path = Path.Combine(dir, "plan.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new { node = "chain", subscription_uid = "managed", locally_verified = true, snapshot = "pinned" }));
        File.WriteAllText(Path.Combine(dir, "applied.json"), JsonSerializer.Serialize(next.Sources));
        var files = new RuleFiles(dir, host);
        var job = new RuleJob(dir, files, Preview.Source);
        var index = d["profiles.yaml"];
        host.RejectNext = true;
        await Refuse(() => job.Run(true), "K09 file readback failed");
        Check(host.Reloads == 2 && d["profiles.yaml"].SequenceEqual(index) && Encoding.UTF8.GetString(d["clash-verge.yaml"]) == c.Yaml, "K10 raw index rollback");
        Check((await job.Run(true)).State == "已发布" && host.Reloads == 3 && File.ReadAllText(path).Contains("pinned"), "K09 physical mapping");
        Check((await job.Run(true)).State == "无变化" && host.Reloads == 3, "K11 physical no-op");
        var fresh = YamlCodec.Load(Encoding.UTF8.GetString(d["profiles.yaml"]));
        fresh["items"]![0]!["extra"]!["upload"] = 12;
        d["profiles.yaml"] = Encoding.UTF8.GetBytes(YamlCodec.Dump(fresh));
        Check((await job.Run(true)).State == "仅流量" && host.Reloads == 3, "K11 physical quota only");
        {
            var trafficDoc = YamlCodec.Load(Encoding.UTF8.GetString(d["profiles.yaml"]));
            trafficDoc["items"]![0]!["extra"]!["download"] = 999;
            d["profiles.yaml"] = Encoding.UTF8.GetBytes(YamlCodec.Dump(trafficDoc));
            var beforeIndex = d["profiles.yaml"].ToArray();
            host.FailWritePath = "profiles.yaml";
            await Refuse(() => job.Run(true), "V1-0534 traffic-only write fails");
            Check(d["profiles.yaml"].SequenceEqual(beforeIndex) && new Journal(dir).Pending("rules") == null, "V1-0534 traffic-only rollback preserves original bytes");

            var ruleDoc = YamlCodec.Load(Encoding.UTF8.GetString(d["profiles.yaml"]));
            ruleDoc["items"]![0]!["extra"]!["download"] = 1001;
            d["profiles.yaml"] = Encoding.UTF8.GetBytes(YamlCodec.Dump(ruleDoc));
            var appliedPath = Path.Combine(dir, "applied.json");
            Dictionary<string, byte[]> SnapshotAll()
            {
                var snap = d.ToDictionary(e => e.Key, e => e.Value.ToArray());
                snap["__plan.json"] = File.ReadAllBytes(path);
                snap["__applied.json"] = File.ReadAllBytes(appliedPath);
                return snap;
            }
            bool MatchesSnapshot(Dictionary<string, byte[]> snap) =>
                snap.Where(e => !e.Key.StartsWith("__")).All(e => d[e.Key].SequenceEqual(e.Value)) &&
                File.ReadAllBytes(path).SequenceEqual(snap["__plan.json"]) &&
                File.ReadAllBytes(appliedPath).SequenceEqual(snap["__applied.json"]);
            async Task<byte[]> MutatedSource(Uri uri, CancellationToken stop)
            {
                var raw = await Preview.Source(uri, stop);
                if (uri.Segments.Last() == "direct.txt")
                    return Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(raw) + "  - '+.v1-0533.cn'\n");
                return raw;
            }
            var mutatedJob = new RuleJob(dir, files, MutatedSource);
            var snapBefore = SnapshotAll();
            host.FailWritePath = "profiles.yaml";
            await Refuse(() => mutatedJob.Run(true), "V1-0533 rules and traffic write fails");
            Check(MatchesSnapshot(snapBefore) && new Journal(dir).Pending("rules") == null, "V1-0533 rules and traffic rolled back");

            host.RejectNext = true;
            await Refuse(() => mutatedJob.Run(true), "V1-1136 provider load mismatch fails");
            Check(MatchesSnapshot(snapBefore) && new Journal(dir).Pending("rules") == null, "V1-1136 provider mismatch rolled back");

            host.RejectAll = true;
            await Refuse(() => mutatedJob.Run(true), "V1-1137 incomplete rollback fails");
            var pendingRuleId = new Journal(dir).Pending("rules");
            Check(pendingRuleId != null, "V1-1137 incomplete rollback keeps pending marker");
            await Refuse(() => mutatedJob.Run(true), "V1-1137 pending blocks next update");
            host.RejectAll = false;
            mutatedJob.Recover(pendingRuleId!.Value);
            Check(MatchesSnapshot(snapBefore) && new Journal(dir).Pending("rules") == null, "V1-1137 recovered before next update");
        }
        var tasks = new Preview.Tasks();
        var settings = new TaskSettings(dir, "fixture", "v2.exe", tasks);
        settings.Save(new());
        var worker = new MaintenanceWorker(dir, settings, host, new Downloads(mock: _ => new Handler(r =>
            new(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(Preview.Source(r.RequestUri!, default).Result) })),
            new Sync(dir, new Remote(new Api()), () => new("one", input, null)));
        var records = new NetworkManager.Core.Diagnostics.Records(dir);
        int jobsBefore = records.Recent(NetworkManager.Core.Diagnostics.FolderKind.Jobs).Length;
        Check(await worker.Scheduled(default) == 0, "L04 scheduled worker");
        var afterSuccess = records.Recent(NetworkManager.Core.Diagnostics.FolderKind.Jobs);
        Check(afterSuccess.Length == jobsBefore + 1 &&
              new NetworkManager.Core.Diagnostics.JobHistory(dir).Load(afterSuccess[0]).Action == NetworkManager.Core.Operation.UpdateRules &&
              records.Read(NetworkManager.Core.Diagnostics.FolderKind.Jobs, afterSuccess[0]).Contains("定时规则更新"),
              "scheduled worker logs JobHistory and console output");
        settings.Save(new("manual"));
        Check(await worker.Scheduled(default) == 2, "L04 manual no work");
        Check(records.Recent(NetworkManager.Core.Diagnostics.FolderKind.Jobs).Length == afterSuccess.Length,
              "manual mode writes no scheduled job log");
        settings.Save(new());
        {
            var failingWorker = new MaintenanceWorker(dir, settings, host, new Downloads(mock: _ => new Handler(_ =>
                throw new HttpRequestException("offline"))),
                new Sync(dir, new Remote(new Api()), () => new("one", input, null)));
            int errorsBefore = records.Recent(NetworkManager.Core.Diagnostics.FolderKind.Errors).Length;
            Check(await failingWorker.Scheduled(default) == 1, "scheduled download failure returns 1");
            var latestJob = records.Recent(NetworkManager.Core.Diagnostics.FolderKind.Jobs)[0];
            var latestError = records.Recent(NetworkManager.Core.Diagnostics.FolderKind.Errors);
            var failedJob = new NetworkManager.Core.Diagnostics.JobHistory(dir).Load(latestJob);
            Check(failedJob.Exit == 1 &&
                  failedJob.Failure == NetworkManager.Core.Diagnostics.JobFailure.Network &&
                  latestError.Length == errorsBefore + 1 &&
                  records.Read(NetworkManager.Core.Diagnostics.FolderKind.Errors, latestError[0]).Contains("规则下载失败"),
                  "scheduled failure writes JobHistory and error log");
        }
        var registered = tasks.Item;
        tasks.Item = null;
        int beforeMismatch = records.Recent(NetworkManager.Core.Diagnostics.FolderKind.Errors).Length;
        Check(await worker.Scheduled(default) == 2 &&
            records.Recent(NetworkManager.Core.Diagnostics.FolderKind.Errors).Length == beforeMismatch + 1 &&
            new NetworkManager.Core.Diagnostics.JobHistory(dir).Load(records.Recent(NetworkManager.Core.Diagnostics.FolderKind.Jobs)[0]).Failure ==
                NetworkManager.Core.Diagnostics.JobFailure.Validation,
            "scheduled preflight mismatch is logged");
        tasks.Item = registered;
        await BypassChecks(root,host,dir);
        host.Registry = new([link with { Script = "different" }], [], new());
        Check((await job.Run(true)).State == "关联已变化", "K08 stale link");
    }
}
