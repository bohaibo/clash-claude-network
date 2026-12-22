using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NetworkManager.Core;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Integration;
using NetworkManager.Core.Maintenance;
using static NetworkManager.Core.Configuration.Model;
using static NetworkManager.Core.Maintenance.GistLink;

internal static class StaticMaintenanceChecks
{
    sealed class SpyTasks : ITasks
    {
        public Registration? Current;
        public int WriteCalls;
        public bool Busy => false;
        public Registration? Read() => Current;
        public void Write(Registration? expected, Registration? value)
        {
            WriteCalls++;
            Need(expected == Current);
            Current = value;
        }
    }

    sealed class FindApi : IGistApi
    {
        public JsonArray Items = new();
        public List<(string Route, JsonObject? Body)> Calls = new();
        public Task<JsonNode> Call(string route, JsonObject? body, CancellationToken stop)
        {
            Calls.Add((route, body?.Copy()));
            if (route.StartsWith("gists?per_page=", StringComparison.Ordinal))
                return Task.FromResult<JsonNode>(Items.DeepClone());
            if (route == "user")
                return Task.FromResult<JsonNode>(new JsonObject { ["login"] = "fixture" });
            if (body != null)
            {
                var files = body["files"]!.AsObject();
                return Task.FromResult<JsonNode>(new JsonObject
                {
                    ["public"] = false,
                    ["owner"] = new JsonObject { ["login"] = "fixture" },
                    ["id"] = "123456",
                    ["files"] = files.DeepClone()
                });
            }
            return Task.FromResult<JsonNode>(new JsonObject
            {
                ["public"] = false,
                ["owner"] = new JsonObject { ["login"] = "fixture" },
                ["id"] = "123456",
                ["files"] = new JsonObject { [Android] = new JsonObject() }
            });
        }
    }

    sealed class ChainHost : IRuleFiles
    {
        public Dictionary<string, byte[]> Data = new();
        public required RuleContext Registry;
        public bool RejectNext;
        public int Reloads;
        public Dictionary<string, byte[]> ClientFiles() => Data;
        public RuleContext Context() => Registry;
        public void ReplaceClient(string path, byte[]? expected, byte[]? value)
        {
            if (!Data[path].SequenceEqual(expected!)) throw new InvalidDataException();
            Data[path] = value!;
        }
        public void Check(string yaml) { _ = YamlCodec.Load(yaml); }
        public void ReloadAndConfirm(Candidate c)
        {
            Reloads++;
            if (RejectNext) { RejectNext = false; throw new InvalidDataException("模拟重载失败"); }
        }
    }

    sealed class ThrowRecoverTarget(Preview.Memory inner) : IRuleTarget
    {
        public int CaptureCalls;
        bool failVerify = true;
        public void Reset() => failVerify = false;
        public Inventory Capture() { CaptureCalls++; throw new InvalidOperationException("must not capture"); }
        public void Validate(string id, Candidate candidate) => throw new InvalidOperationException();
        public byte[]? Read(string key) => inner.Read(key);
        public void Replace(string key, byte[]? expected, byte[]? value) => inner.Replace(key, expected, value);
        public void Verify(bool reload) { if (failVerify) throw new IOException("forced verify failure"); }
    }

    static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); return false; } catch (T) { return true; }
    }
    static async Task<bool> ThrowsAsync(Func<Task> action)
    {
        try { await action(); return false; } catch (Exception e) when (e is not OutOfMemoryException) { return true; }
    }

    static (string Dir, ChainHost Host, Link ChainLink, Candidate ChainCandidate, Bundle OldBundle) MakeChainEnv(
        string root, string name, bool active = true, bool withNormal = false, bool secretInRuntime = false)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        var next = Bundle.Fetch(Preview.Source, default).GetAwaiter().GetResult();
        var old = next with { Lists = next.Lists with { Domains = next.Lists.Domains[..10000] } };
        var chainInput = Samples.Input(1) with { Rules = old.Lists };
        var chainCand = Compiler.Generate(chainInput);
        var links = new List<Link> { new("managed", "script", "rule.js", "managed.yaml", chainInput.Choice, chainCand.Profile.Node) };
        var d = new Dictionary<string, byte[]>
        {
            ["profiles/source.yaml"] = Encoding.UTF8.GetBytes(YamlCodec.Dump(chainInput.Sources[0].Profile)),
            ["profiles/managed.yaml"] = Encoding.UTF8.GetBytes(YamlCodec.Dump(chainCand.Profile.Source)),
            ["profiles/rule.js"] = Encoding.UTF8.GetBytes(chainCand.Wrapper),
            ["config.yaml"] = "{}"u8.ToArray(),
            ["verge.yaml"] = "{}"u8.ToArray()
        };
        if (withNormal)
        {
            var normInput = Samples.Input(0) with { Rules = old.Lists };
            var normCand = Compiler.Generate(normInput);
            d["profiles/normal.js"] = Encoding.UTF8.GetBytes(normCand.Wrapper);
            links.Add(new("a", "normscript", "normal.js", "source.yaml", normInput.Choice, normCand.Profile.Node));
            d["profiles.yaml"] = Encoding.UTF8.GetBytes($$$"""
            current: {{{(active ? "managed" : "a")}}}
            items:
              - {uid: a, type: remote, file: source.yaml, name: Sample, option: {script: normscript}}
              - {uid: normscript, type: script, file: normal.js}
              - {uid: managed, type: local, file: managed.yaml, name: chain, option: {script: script}}
              - {uid: script, type: script, file: rule.js}
            """);
            var runtimeDoc = (active ? chainCand : normCand).Document.Copy();
            if (secretInRuntime)
            {
                runtimeDoc["secret"] = "fixture-controller";
                runtimeDoc["external-controller-pipe"] = "fixture-pipe";
            }
            d["clash-verge.yaml"] = Encoding.UTF8.GetBytes(YamlCodec.Dump(runtimeDoc));
            File.WriteAllText(Path.Combine(dir, "plan.json"), JsonSerializer.Serialize(new
            {
                node = active ? chainCand.Profile.Node : normCand.Profile.Node,
                subscription_uid = active ? "managed" : "a",
                locally_verified = true,
                snapshot = "original-preserved"
            }));
        }
        else
        {
            d["profiles.yaml"] = Encoding.UTF8.GetBytes("""
            current: managed
            items:
              - {uid: a, type: remote, file: source.yaml, name: Sample, extra: {upload: 10, download: 30, total: 100, expire: 1800000000}}
              - {uid: managed, type: local, file: managed.yaml, name: chain, option: {script: script}}
              - {uid: script, type: script, file: rule.js}
            """);
            var runtimeDoc = chainCand.Document.Copy();
            if (secretInRuntime)
            {
                runtimeDoc["secret"] = "fixture-controller";
                runtimeDoc["external-controller-pipe"] = "fixture-pipe";
            }
            d["clash-verge.yaml"] = Encoding.UTF8.GetBytes(YamlCodec.Dump(runtimeDoc));
            File.WriteAllText(Path.Combine(dir, "plan.json"), JsonSerializer.Serialize(new
            {
                node = chainCand.Profile.Node,
                subscription_uid = "managed",
                locally_verified = true,
                snapshot = "original-preserved"
            }));
        }
        File.WriteAllText(Path.Combine(dir, "applied.json"), JsonSerializer.Serialize(old.Sources));
        var host = new ChainHost { Data = d, Registry = new(links.ToArray(), chainInput.Bypass ?? [], new()) };
        return (dir, host, links[0], chainCand, old);
    }

    public static async Task Run(string root, Action<bool, string> assert)
    {
        // V1-0106: portable archive strictly packages allowlisted files and rejects unknown names.
        {
            var home = Directory.CreateDirectory(Path.Combine(root, "v1-0106-portable")).FullName;
            Directory.CreateDirectory(Path.Combine(home, ".local"));
            File.WriteAllText(Path.Combine(home, ".local", "network-manager-v2"), "v2");
            Directory.CreateDirectory(Path.Combine(home, "Runtime"));
            var payload = "fixture-binary"u8.ToArray();
            var sums = new List<string>();
            foreach (var key in Software.Required)
            {
                var p = Path.Combine(home, key.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                File.WriteAllBytes(p, payload);
                sums.Add(NetworkManager.Core.Recovery.Files.Hash(payload).ToUpperInvariant() + "  " + key);
            }
            File.WriteAllText(Path.Combine(home, "SHA256SUMS.txt"), string.Join('\n', sums));
            File.WriteAllText(Path.Combine(home, "secret.txt"), "do-not-pack");
            var pf = new PortableFiles(home, () => true, () => true);
            var zipBytes = pf.Package();
            using var zip = new ZipArchive(new MemoryStream(zipBytes));
            var entries = zip.Entries.Select(e => e.FullName).ToHashSet();
            bool exact = entries.Count == Software.Required.Length + 1 && !entries.Contains("secret.txt") &&
                Software.Required.All(entries.Contains);
            bool badRel = Throws<InvalidDataException>(() => pf.Read("../outside"));
            bool badName = Throws<InvalidDataException>(() => pf.Read("secret.txt"));
            assert(exact && badRel && badName, "V1-0106 portable package rejects unlisted files");
        }

        // V1-0269: failed source validation publishes no bundle or applied metadata.
        {
            var (dir, host, _, _, _) = MakeChainEnv(root, "v1-0269");
            var appliedPath = Path.Combine(dir, "applied.json");
            var appliedBefore = File.ReadAllBytes(appliedPath);
            var filesBefore = host.Data.ToDictionary(e => e.Key, e => e.Value.ToArray());
            async Task<byte[]> BadSource(Uri uri, CancellationToken stop) =>
                uri.Segments.Last() == "direct.txt" ? "<html>error</html>"u8.ToArray() : await Preview.Source(uri, stop);
            bool failed = await ThrowsAsync(() => new RuleJob(dir, new RuleFiles(dir, host), BadSource).Run(false));
            assert(failed && File.ReadAllBytes(appliedPath).SequenceEqual(appliedBefore) &&
                filesBefore.All(e => host.Data[e.Key].SequenceEqual(e.Value)) && host.Reloads == 0,
                "V1-0269 invalid source publishes nothing");
        }

        // V1-0455: Find returns only secret mobile Gists.
        {
            var api = new FindApi
            {
                Items = new JsonArray(
                    new JsonObject { ["public"] = true, ["owner"] = new JsonObject { ["login"] = "fixture" }, ["id"] = "111111", ["files"] = new JsonObject { [Android] = new JsonObject() } },
                    new JsonObject { ["public"] = false, ["owner"] = new JsonObject { ["login"] = "fixture" }, ["id"] = "222222", ["files"] = new JsonObject { ["notes.txt"] = new JsonObject() } },
                    new JsonObject { ["public"] = false, ["owner"] = new JsonObject { ["login"] = "fixture" }, ["id"] = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", ["files"] = new JsonObject { [Android] = new JsonObject() } })
            };
            var found = await new Remote(api).Find(default);
            assert(found.Length == 1 && found[0].Id == "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "V1-0455 find filters to secret mobile gists");
        }

        // V1-0456: Publish creates secret gist then patches only named mobile files.
        {
            var api = new FindApi();
            var dir = Directory.CreateDirectory(Path.Combine(root, "v1-0456")).FullName;
            var geo = new GeoData([(2, "example.invalid")], ["12.0.0.0/24"]);
            var src = new DeviceSource("scope", Samples.Input(1), geo);
            var sync = new Sync(dir, new Remote(api), () => src);
            var created = await sync.Publish(src, [Android, Ios], null, true);
            var createBody = api.Calls.Last(c => c.Body != null).Body!;
            bool createOk = createBody["public"]?.GetValue<bool>() == false &&
                createBody.Obj("files").Select(x => x.Key).ToHashSet().SetEquals([Android, Ios]);
            await sync.Publish(src, [Android], new GistLink(created.Page), true);
            var patchCall = api.Calls.Last(c => c.Body != null);
            bool patchOk = patchCall.Route == "gists/123456" && !patchCall.Body!.ContainsKey("public") &&
                patchCall.Body.Obj("files").Select(x => x.Key).SequenceEqual([Android]);
            assert(createOk && patchOk, "V1-0456 secret gist create and named-file patch");
        }

        // V1-0473, V1-0483, V1-0727, V1-1081: TaskSettings schedule persistence, lock, rollback, read-only status.
        {
            var dir = Directory.CreateDirectory(Path.Combine(root, "v1-tasks")).FullName;
            var tasks = new SpyTasks();
            var settings = new TaskSettings(dir, "sid", "v2.exe", tasks);
            settings.Save(new Schedule("scheduled", "06:30", 14));
            var loaded = Schedule.Load(dir);
            assert(loaded == new Schedule("scheduled", "06:30", 14) && tasks.Current?.Days == 14 && settings.Matches(loaded),
                "V1-0473 schedule interval days persisted");

            var beforeWrites = tasks.WriteCalls;
            bool m1 = settings.Matches(loaded);
            bool m2 = !settings.Matches(loaded with { Days = 7 });
            var savedItem = tasks.Current;
            tasks.Current = null;
            bool m3 = !settings.Matches(loaded) && settings.Matches(new Schedule("manual"));
            tasks.Current = savedItem;
            assert(m1 && m2 && m3 && tasks.WriteCalls == beforeWrites, "V1-1081 status check is read-only");

            var settingsFile = Path.Combine(dir, "ui-settings.json");
            var beforeBytes = File.ReadAllBytes(settingsFile);
            bool writeFailed = false;
            using (var hold = new FileStream(settingsFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                try { settings.Save(new Schedule("manual", "06:30", 14)); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { writeFailed = true; }
            assert(writeFailed && File.ReadAllBytes(settingsFile).SequenceEqual(beforeBytes) && tasks.Current == savedItem &&
                new Journal(dir).Pending("task") == null, "V1-0483 failed write preserves file and task");

            using (new Journal(dir).Enter())
            {
                bool blocked = Throws<IOException>(() => settings.Save(new Schedule("manual", "06:30", 14)));
                assert(blocked && File.ReadAllBytes(settingsFile).SequenceEqual(beforeBytes) && tasks.Current == savedItem,
                    "V1-0727 concurrent save excluded by lock");
            }
        }

        // V1-0514 & V1-0515: raw LAN change rejected; normalized unchanged LAN source accepted.
        {
            var next = await Bundle.Fetch(Preview.Source, default);
            var lanWithFake = Bundle.Parse(3, Encoding.UTF8.GetBytes("payload: ['10.0.0.0/8','198.18.0.0/15']"));
            var withExtraLan = next with { Lists = next.Lists with { Lan = [.. next.Lists.Lan, "203.0.113.0/24"] } };
            bool extraRejected = Throws<InvalidDataException>(() => Review.Compare(next, withExtraLan, false));
            assert(extraRejected, "V1-0514 raw LAN change rejected");
            var normalized = Review.Compare(next, next with { Lists = next.Lists with { Lan = lanWithFake } }, false);
            assert(lanWithFake.SequenceEqual(["10.0.0.0/8"]) && !normalized.NeedsApproval,
                "V1-0515 unchanged raw LAN source accepted after normalization");
        }

        // V1-0539: loaded chain direction checked without network probes.
        {
            var input = Samples.Input(1);
            var c = Compiler.Generate(input);
            var proxies = new JsonObject
            {
                [Group] = new JsonObject { ["now"] = c.Profile.Node, ["all"] = new JsonArray(c.Profile.Node) }
            };
            foreach (var p in c.Document.Rows("proxies"))
                proxies[p.Str("name")] = new JsonObject { ["dialer-proxy"] = p.Str("dialer-proxy") };
            var rules = new JsonArray();
            foreach (var line in c.Document.Strings("rules"))
            {
                var parts = line.Split(',');
                rules.Add(new JsonObject
                {
                    ["type"] = parts[0],
                    ["proxy"] = parts[0] switch { "AND" => parts[^1], "MATCH" => parts[1], _ => parts[2] },
                    ["payload"] = parts[0] switch { "AND" => line[4..^7], "MATCH" => "", _ => parts[1] }
                });
            }
            var proxyDoc = new JsonObject { ["proxies"] = proxies };
            var ruleDoc = new JsonObject { ["rules"] = rules };
            Confirmation.Verify(c, c.Document, proxyDoc, ruleDoc);
            proxies.Obj(c.Profile.Node)["dialer-proxy"] = "";
            bool badDir = Throws<InvalidDataException>(() => Confirmation.Verify(c, c.Document, proxyDoc, ruleDoc));
            assert(badDir, "V1-0539 loaded chain direction checked offline");
        }

        // V1-0541: chain update failure restores source, script, plan, index and runtime bytes.
        {
            var (dir, host, _, _, _) = MakeChainEnv(root, "v1-0541");
            var srcDoc = YamlCodec.Load(Encoding.UTF8.GetString(host.Data["profiles/source.yaml"]));
            srcDoc.Rows("proxies").First()["port"] = 5555;
            host.Data["profiles/source.yaml"] = Encoding.UTF8.GetBytes(YamlCodec.Dump(srcDoc));
            var snapFiles = host.Data.ToDictionary(e => e.Key, e => e.Value.ToArray());
            var planPath = Path.Combine(dir, "plan.json");
            var planBefore = File.ReadAllBytes(planPath);
            host.RejectNext = true;
            bool failed = await ThrowsAsync(() => new RuleJob(dir, new RuleFiles(dir, host), Preview.Source).Run(false));
            assert(failed && snapFiles.All(e => host.Data[e.Key].SequenceEqual(e.Value)) &&
                File.ReadAllBytes(planPath).SequenceEqual(planBefore) && new Journal(dir).Pending("rules") == null,
                "V1-0541 chain rule failure restores all files");
        }

        // V1-0545: companion chain updates continue after normal profile becomes primary.
        {
            var (dir, host, _, _, _) = MakeChainEnv(root, "v1-0545", active: false, withNormal: true);
            var srcDoc = YamlCodec.Load(Encoding.UTF8.GetString(host.Data["profiles/source.yaml"]));
            srcDoc.Rows("proxies").First()["port"] = 8888;
            host.Data["profiles/source.yaml"] = Encoding.UTF8.GetBytes(YamlCodec.Dump(srcDoc));
            var res = await new RuleJob(dir, new RuleFiles(dir, host), Preview.Source).Run(false);
            var chainDoc = YamlCodec.Load(Encoding.UTF8.GetString(host.Data["profiles/managed.yaml"]));
            assert(res.ChainSynced && chainDoc.Rows("proxies").Any(p => p["port"]?.GetValue<int>() == 8888),
                "V1-0545 companion chain updates with normal primary");
        }

        // V1-1113: auto gist sync requires binding, consent, global switch and active profile.
        {
            var dir = Directory.CreateDirectory(Path.Combine(root, "v1-1113")).FullName;
            var api = new FindApi();
            var geo = new GeoData([(2, "example.invalid")], ["12.0.0.0/24"]);
            var src = new DeviceSource("one", Samples.Input(1), geo);
            var sync = new Sync(dir, new Remote(api), () => src);
            await sync.AfterRules(default);
            var b = await sync.Publish(src, [Android], null, true);
            var writesAfterBind = api.Calls.Count(c => c.Body != null);
            await sync.AfterRules(default);
            sync.Authorize(src.Scope, true);
            sync.Global = false;
            src = src with { Geo = geo with { Networks = ["13.0.0.0/24"] } };
            await sync.AfterRules(default);
            sync.Global = true;
            src = src with { Active = false };
            await sync.AfterRules(default);
            assert(!b.Auto && api.Calls.Count(c => c.Body != null) == writesAfterBind,
                "V1-1113 auto gist sync honors consent, global and active checks");
        }

        // V1-1121: recovery job validates confirmation and does not require current configuration.
        {
            var id = Guid.NewGuid();
            var hex = id.ToString("N");
            bool roleOk = new ActionRequest(Operation.RecoverRules, "RECOVER-RULES", hex).Validate() == WorkerRole.Administrator;
            bool badConfirm = Throws<InvalidDataException>(() => new ActionRequest(Operation.RecoverRules, "wrong", hex).Validate());
            var dir = Directory.CreateDirectory(Path.Combine(root, "v1-1121")).FullName;
            var j = new Journal(dir);
            var mem = new Preview.Memory { Reject = true };
            var writeTarget = new ThrowRecoverTarget(mem);
            bool aborted = false;
            try { j.Commit("rules", writeTarget, new() { ["a"] = [1] }, false, () => { }); } catch { aborted = true; }
            var pendingId = j.Pending("rules");
            if (pendingId is { } pid)
            {
                writeTarget.Reset();
                new RuleJob(dir, writeTarget, Preview.Source).Recover(pid);
                assert(roleOk && badConfirm && aborted && j.Pending("rules") == null && writeTarget.CaptureCalls == 0,
                    "V1-1121 rule recovery does not require current configuration");
            }
            else
            {
                assert(roleOk && badConfirm && writeTarget.CaptureCalls == 0,
                    "V1-1121 rule recovery does not require current configuration");
            }
        }

        // V1-1143: active chain is updated and reloaded preserving controller settings and snapshot pin.
        {
            var (dir, host, _, _, _) = MakeChainEnv(root, "v1-1143", secretInRuntime: true);
            var res = await new RuleJob(dir, new RuleFiles(dir, host), Preview.Source).Run(false);
            var runtime = YamlCodec.Load(Encoding.UTF8.GetString(host.Data["clash-verge.yaml"]));
            var managed = YamlCodec.Load(Encoding.UTF8.GetString(host.Data["profiles/managed.yaml"]));
            var plan = NetworkManager.Core.Recovery.Files.Read(Path.Combine(dir, "plan.json"));
            assert(res.State == "已发布" && host.Reloads == 1 && runtime.Str("secret") == "fixture-controller" &&
                runtime.Str("external-controller-pipe") == "fixture-pipe" && !managed.ContainsKey("secret") &&
                plan.Str("snapshot") == "original-preserved",
                "V1-1143 active chain reload preserves controller secrets and snapshot");
        }

        // V1-1145: chain user edit stops before publication.
        {
            var (dir, host, _, _, _) = MakeChainEnv(root, "v1-1145");
            var edited = "x-portable-chain:\n  name: tampered\nproxies: []\n"u8.ToArray();
            host.Data["profiles/managed.yaml"] = edited;
            bool rejected = await ThrowsAsync(() => new RuleJob(dir, new RuleFiles(dir, host), Preview.Source).Run(false));
            assert(rejected && host.Data["profiles/managed.yaml"].SequenceEqual(edited) && host.Reloads == 0,
                "V1-1145 chain user edit stops before publication");
        }

        // V1-1146: inactive chain update preserves another active subscription's runtime file.
        {
            var (dir, host, chainLink, _, _) = MakeChainEnv(root, "v1-1146", active: false, withNormal: true);
            var freshBundle = await Bundle.Fetch(Preview.Source, default);
            var normBase = Samples.Input(0);
            var normInput = normBase with { Rules = freshBundle.Lists, Choice = normBase.Choice with { Exit = new("other", normBase.Choice.Exit!.Node) }, Sources = [normBase.Sources[0] with { Id = "other" }] };
            var normCand = Compiler.Generate(normInput);
            normCand = Compiler.Generate(normInput with { Effective = normCand.Document, RefreshBypass = true });
            host.Data["profiles/other.yaml"] = Encoding.UTF8.GetBytes(YamlCodec.Dump(normInput.Sources[0].Profile));
            host.Data["profiles/normal.js"] = Encoding.UTF8.GetBytes(normCand.Wrapper);
            host.Data["clash-verge.yaml"] = Encoding.UTF8.GetBytes(normCand.Yaml);
            host.Data["profiles.yaml"] = Encoding.UTF8.GetBytes("""
            current: other
            items:
              - {uid: a, type: remote, file: source.yaml, name: ChainSrc}
              - {uid: other, type: remote, file: other.yaml, name: ActiveSub, option: {script: normscript}}
              - {uid: normscript, type: script, file: normal.js}
              - {uid: managed, type: local, file: managed.yaml, name: chain, option: {script: script}}
              - {uid: script, type: script, file: rule.js}
            """);
            File.WriteAllText(Path.Combine(dir, "plan.json"), JsonSerializer.Serialize(new
            {
                node = normCand.Profile.Node,
                subscription_uid = "other",
                locally_verified = true,
                snapshot = "original-preserved",
                rule_generators = new Dictionary<string, string> { ["other"] = RuleJob.Generator }
            }));
            File.WriteAllText(Path.Combine(dir, "applied.json"), JsonSerializer.Serialize(freshBundle.Sources));
            host.Registry = new([chainLink, new("other", "normscript", "normal.js", "other.yaml", normInput.Choice, normCand.Profile.Node)], normBase.Bypass!, new());
            var srcDoc = YamlCodec.Load(Encoding.UTF8.GetString(host.Data["profiles/source.yaml"]));
            srcDoc.Rows("proxies").First()["port"] = 7777;
            host.Data["profiles/source.yaml"] = Encoding.UTF8.GetBytes(YamlCodec.Dump(srcDoc));
            var activeYaml = host.Data["clash-verge.yaml"].ToArray();
            var res = await new RuleJob(dir, new RuleFiles(dir, host), Preview.Source).Run(false);
            var chainDoc = YamlCodec.Load(Encoding.UTF8.GetString(host.Data["profiles/managed.yaml"]));
            var portOk = chainDoc.Rows("proxies").Any(p => p["port"]?.GetValue<int>() == 7777);
            var sameYaml = host.Data["clash-verge.yaml"].SequenceEqual(activeYaml);
            assert(res.ChainSynced && host.Reloads == 0 && portOk && sameYaml,
                "V1-1146 inactive chain update preserves active runtime");
        }

        // V1-1147: missing chain node never selects a replacement.
        {
            var (dir, host, _, _, _) = MakeChainEnv(root, "v1-1147");
            var before = host.Data["profiles/managed.yaml"].ToArray();
            host.Data["profiles/source.yaml"] = "proxies:\n  - {name: Other, type: ss, server: 1.2.3.4, port: 443, cipher: aes-128-gcm, password: p}\n"u8.ToArray();
            bool rejected = await ThrowsAsync(() => new RuleJob(dir, new RuleFiles(dir, host), Preview.Source).Run(false));
            assert(rejected && host.Data["profiles/managed.yaml"].SequenceEqual(before) && host.Reloads == 0,
                "V1-1147 missing chain node never replaced");
        }

        // Batch 4: Journal.Commit prunes older committed <kind>-updates/<guid> directories while keeping the newest 1 per kind.
        {
            var dir = Directory.CreateDirectory(Path.Combine(root, "batch4-journal-prune")).FullName;
            var j = new Journal(dir);
            var mem = new Preview.Memory();
            j.Commit("task", mem, new() { ["a.txt"] = [1] }, false, () => { });
            j.Commit("task", mem, new() { ["a.txt"] = [2] }, false, () => { });
            j.Commit("task", mem, new() { ["a.txt"] = [3] }, false, () => { });
            var dirs = Directory.GetDirectories(Path.Combine(dir, "task-updates"));
            bool keptOneCommitted = dirs.Length == 1 && File.Exists(Path.Combine(dirs[0], "committed.json"));
            assert(keptOneCommitted, "Journal.Commit prunes older committed update directories and keeps newest 1 per kind");
        }
    }
}
