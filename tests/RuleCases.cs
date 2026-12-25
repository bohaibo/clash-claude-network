using NetworkManager.Core.Configuration;
using NetworkManager.Core.Maintenance;
using System.Text;
using System.Text.Json;

static partial class MaintenanceChecks
{
    sealed class FaultTarget(Inventory current, string problem) : Preview.Memory, IRuleTarget
    {
        public Inventory Current = current;
        public Inventory Capture() => Current;
        public void Validate(string id, Candidate c)
        {
            if (problem == "validate") throw new InvalidDataException();
            if (problem == "changed") Current = Current with { InputRevision = "new" };
            if (problem == "deleted") Current = Current with { Profiles = [] };
            if (problem == "hop") Current.Profiles[0].Request.Sources[0].Profile["proxies"]![0]!["port"] = 7777;
        }
        public override void Replace(string key, byte[]? expected, byte[]? value)
        {
            if (problem == "disk" && key == "applied.json" && value?.Length > 1) throw new IOException();
            base.Replace(key, expected, value);
        }
    }
    static async Task FrozenRuleCases(string parent, Bundle next)
    {
        var uri = new Uri(Bundle.IpUrl);
        foreach (bool oversized in new[] { false, true })
        {
            int calls = 0;
            var http = new Downloads(null, _ => new Handler(_ =>
            {
                calls++;
                if (!oversized) throw new HttpRequestException("sensitive fixture");
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[4_000_001]) };
            }));
            try { await http.Rules(uri, default); throw new Exception("Unexpected download"); }
            catch (InvalidDataException ex)
            {
                Check(oversized ? calls == 1 && ex.Message.Contains("大小限制") :
                    calls == 2 && ex.Message.Contains("规则下载失败") && !ex.Message.Contains("sensitive fixture"),
                    oversized ? "V1-0642 oversize" : "V1-0640 retry bound");
            }
        }
        {
            var viaOrder = new List<int?>();
            var fallbackHttp = new Downloads(7897, port => new Handler(_ =>
            {
                viaOrder.Add(port);
                if (port == null) throw new HttpRequestException("direct failed");
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("payload: ['10.0.0.0/8']") };
            }));
            var fetched = await fallbackHttp.Rules(uri, default);
            Check(viaOrder.SequenceEqual([null, 7897]) && Encoding.UTF8.GetString(fetched).Contains("10.0.0.0/8"),
                "rules fallback switches to proxy on first direct failure");
        }
        await Refuse(() => Bundle.Fetch((_, _) => throw new InvalidDataException("下载超时"), default),
            "bundle fetch wraps download failure cleanly");
        {
            bool dlTyped = false;
            try { await Bundle.Fetch((_, _) => throw new HttpRequestException("offline"), default); }
            catch (InvalidDataException ex) when (RuleDownload.IsError(ex)) { dlTyped = true; }
            Check(dlTyped, "bundle fetch tags download failure as RuleDownload error");

            bool parseNotDl = false;
            try { await Bundle.Fetch((_, _) => Task.FromResult("<html>bad</html>"u8.ToArray()), default); }
            catch (InvalidDataException ex) { parseNotDl = !RuleDownload.IsError(ex); }
            Check(parseNotDl, "bundle fetch keeps malformed payload as untagged InvalidDataException");
        }
        using (var callerStop = new CancellationTokenSource())
        {
            callerStop.Cancel();
            bool propagated = false;
            try { await Bundle.Fetch(Preview.Source, callerStop.Token); }
            catch (OperationCanceledException) { propagated = true; }
            Check(propagated, "bundle fetch propagates caller cancellation");
        }
        foreach (var invalid in new object?[] { "*", "+.com", "+.net", "*.example.cn", "+.douban.*", "example.cn,DIRECT", "https://example.cn", "a..cn", true, null, new { }, " a.cn" })
        {
            // Preserve the valid list size so the minimum count cannot mask a bad entry.
            var payload = next.Lists.Domains.Cast<object?>().Append(invalid);
            Reject(() => Bundle.Parse(0, JsonSerializer.SerializeToUtf8Bytes(new { payload })), "V1-1109 invalid domain");
        }
        foreach (var invalid in new[] { "<html>error</html>", "payload: null", "payload: []\nrules: []", "[SwitchyOmega Conditions]" })
            Reject(() => Bundle.Parse(0, Encoding.UTF8.GetBytes(invalid)), "V1-1109 invalid document");
        foreach (var cidr in new[] { "0.0.0.0/0", "198.18.0.0/16", "1.0.0.1/24", "example.cn" })
            Reject(() => Bundle.Parse(1, JsonSerializer.SerializeToUtf8Bytes(new { payload = next.Lists.Ips.Append(cidr) })), "V1-1110 invalid CIDR");
        Check(Bundle.Parse(3, "payload: ['198.18.0.0/15','10.0.0.0/8']"u8.ToArray()).SequenceEqual(["10.0.0.0/8"]), "V1-1110 fake range");
        Bundle Ips(params string[] ranges) => next with { Lists = next.Lists with { Ips = ranges } };
        var many = Ips(Enumerable.Range(0, 150).Select(i => $"10.0.{i}.0/24").ToArray());
        Check(Review.Compare(Ips() with { Sources = [] }, many, false).NeedsApproval, "V1-1124 migration IP");
        Check(Review.Compare(next with { Lists = next.Lists with { Domains = ["a.cn"] } }, next, false).NeedsApproval, "V1-1125 manual protection");
        var old = Ips(Enumerable.Range(0, 120).Select(i => $"24.0.{i}.0/24").ToArray());
        foreach (var range in new[] { "24.0.128.0/20", "2001:db8::/48" })
        {
            var origins = next.Sources.ToArray();
            origins[1] = origins[1] with { Sha256 = Review.Bgp };
            var source = Ips(range) with { Sources = origins };
            Check(Review.Compare(old, source, false).NeedsApproval, "V1-1128 address limit");
            Reject(() => Review.Compare(old, source with { Lists = source.Lists with { Private = ["+.test"] } }, false), "V1-1128 private list");
        }
        Reject(() => Review.Compare(next, next with { Lists = next.Lists with { Lan = ["10.0.0.0/9"] } }, false), "V1-1131 LAN change");
        foreach (string problem in new[] { "download", "truncated", "ok", "changed", "deleted", "hop", "validate", "disk", "reload", "sync" })
        {
            string root = Directory.CreateDirectory(Path.Combine(parent, Guid.NewGuid().ToString("N"))).FullName;
            var input = new ProfileInput("main", Samples.Input(1), next, "old");
            var target = new FaultTarget(new("main", "old", [input]), problem) { Reject = problem == "reload" };
            foreach (string key in new[] { "applied.json", "main.source", "main.traffic", "main.js", "main.yaml", "main.version" }) target.State[key] = [7];
            string path = Path.Combine(root, "sources-candidate.json");
            if (problem == "download") File.WriteAllText(path, "prior");
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int entered = 0;
            async Task<byte[]> Fetch(Uri url, CancellationToken stop)
            {
                if (Interlocked.Increment(ref entered) == 4) gate.SetResult();
                await gate.Task.WaitAsync(TimeSpan.FromSeconds(5), stop);
                if (problem == "download" && url == uri) throw new IOException();
                if (problem == "truncated") return "payload: ['+.cn']"u8.ToArray();
                return await Preview.Source(url, stop);
            }
            var job = new RuleJob(root, target, Fetch, _ => problem == "sync" ? throw new IOException() : Task.CompletedTask);
            if (problem is "ok" or "sync")
            {
                var result = await job.Run(false);
                Check(entered == 4 && File.Exists(path) && result.State == "已发布" && target.Reloads == 1, "V1-0636 concurrent fetch");
                Check(result.SyncFailed == (problem == "sync") && RuleJob.Last(root)?.SyncFailed == result.SyncFailed, "N07 retained sync state");
                Check(RuleJob.Last(root)?.At != null, "last-check Utc timestamp read back");
                continue;
            }
            string id = problem switch { "download" => "0638", "truncated" => "1111", "changed" or "deleted" => "1116", "hop" => "1117", "validate" => "1132", "disk" => "1134", _ => "1133" };
            await Refuse(() => job.Run(false), "V1-" + id + " " + problem);
            Check(entered == 4 && target.State.Count == 6 && target.State.Values.All(bytes => bytes is [7]) &&
                new Journal(root).Pending("rules") == null && (problem is "disk" or "reload" || target.Reloads == 0), "V1-" + id + " preserved records");
            if (problem == "download") Check(File.ReadAllText(path) == "prior", "V1-0638 previous candidate");
            if (problem == "truncated") Check(!File.Exists(path), "V1-1111 no candidate");
            if (problem == "reload") Check(target.Reloads == 2, "V1-1133 restored runtime");
        }
        {
            string reviewRoot = Directory.CreateDirectory(Path.Combine(parent, "pending-review-" + Guid.NewGuid().ToString("N"))).FullName;
            Check(RuleJob.PendingReview(reviewRoot) == null, "PendingReview null when absent");
            var sampleReview = new Review(new(10000, 500, 600), new(3000, 100, 120), 1024, 2048, false, false, true);
            var summaryBytes = JsonSerializer.SerializeToUtf8Bytes(new { reviews = new[] { sampleReview }, ids = new[] { "main" } });
            string id = new string('b', 64);
            File.WriteAllBytes(Path.Combine(reviewRoot, "review-summary.json"), summaryBytes);
            File.WriteAllBytes(Path.Combine(reviewRoot, "review.json"), JsonSerializer.SerializeToUtf8Bytes(new
            {
                Id = id,
                Fingerprint = new string('c', 64),
                Summary = NetworkManager.Core.Recovery.Files.Hash(summaryBytes)
            }));
            var pending = RuleJob.PendingReview(reviewRoot);
            Check(pending?.Id == id && pending.Value.Changes.Length == 1 && pending.Value.Changes[0].NeedsApproval,
                "PendingReview returns valid ticket without lock");
            File.WriteAllText(Path.Combine(reviewRoot, "review-summary.json"), "{}");
            Check(RuleJob.PendingReview(reviewRoot) == null, "PendingReview rejects tampered summary");
        }
    }
}
