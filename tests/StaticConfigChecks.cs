using System.Text;
using System.Text.Json.Nodes;
using NetworkManager.Core;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Diagnostics;
using NetworkManager.Core.Integration;
using NetworkManager.Core.Maintenance;
using static NetworkManager.Core.Configuration.Model;

internal static class StaticConfigChecks
{
    public static async Task Run(string root, Action<bool, string> assert)
    {
        bool Throws<T>(Action action) where T : Exception
        {
            try { action(); return false; } catch (T) { return true; }
        }
        bool ThrowsAny(Action action)
        {
            try { action(); return false; } catch (Exception e) when (e is not OutOfMemoryException) { return true; }
        }

        // V1-0173: only exit has front dialer and empty groups reject.
        {
            var chainInput = Samples.Input(1);
            var candidate = Compiler.Generate(chainInput);
            var proxies = candidate.Document.Rows("proxies").ToDictionary(p => p.Str("name"));
            var exit = proxies[candidate.Profile.Node];
            var front = proxies.Values.First(p => p.Str("name") != candidate.Profile.Node);
            bool dirOk = exit.Str("dialer-proxy") == "Chain-Front-Pinned" && !front.ContainsKey("dialer-proxy");
            var emptyProxies = Samples.Input(1);
            emptyProxies.Sources[0].Profile["proxies"] = new JsonArray();
            bool emptyRejected = ThrowsAny(() => Compiler.Generate(emptyProxies));
            var emptyAuto = Samples.Input(2);
            emptyAuto.Sources[0].Profile["proxies"] = new JsonArray(emptyAuto.Sources[0].Profile["proxies"]![1]!.DeepClone());
            bool emptyFrontRejected = ThrowsAny(() => Compiler.Generate(emptyAuto));
            assert(dirOk && emptyRejected && emptyFrontRejected, "V1-0173 only exit has dialer-proxy and empty groups reject");
        }

        // V1-0176: source node DNS is scoped and type filtered without leaking credentials.
        {
            var input = Samples.Input(1);
            input.Effective["dns"] = new JsonObject
            {
                ["nameserver"] = new JsonArray("https://user:secret-tok@resolver.invalid/dns-query")
            };
            var candidate = Compiler.Generate(input);
            var nodePolicy = candidate.Document.Obj("dns").Obj("proxy-server-nameserver-policy");
            bool hasScoped = nodePolicy.Count > 0 && nodePolicy.All(pair =>
                pair.Value is JsonArray arr && arr.Count > 0 &&
                arr.All(s => s!.GetValue<string>().Contains("disable-qtype-64=true") && s.GetValue<string>().Contains("disable-qtype-65=true")));
            bool hidden = !System.Text.Json.JsonSerializer.Serialize(candidate.Preview).Contains("secret-tok");
            assert(hasScoped && hidden, "V1-0176 source node DNS scoped and filtered");
        }

        // V1-0258: overseas exclusion shadows CN and DNS uses same pinned group.
        {
            var input = Samples.Input(0);
            var candidate = Compiler.Generate(input);
            var rules = candidate.Document.Strings("rules");
            int overseas = Array.IndexOf(rules, "GEOSITE,geolocation-!cn," + Group);
            int domestic = Array.IndexOf(rules, "RULE-SET,strict-cn-domain,DIRECT");
            var dns = candidate.Document.Obj("dns");
            bool dnsMatch = JsonNode.DeepEquals(dns["nameserver"], dns.Obj("nameserver-policy")["geosite:geolocation-!cn"]) &&
                dns.Strings("nameserver").All(s => s.Contains("#" + Group + "&", StringComparison.Ordinal));
            var profile = Topology.Resolve(input);
            var data = Networks.Build(input, profile, []);
            var swapped = candidate.Document.Copy();
            var badRules = swapped["rules"]!.AsArray();
            var tmp = badRules[overseas]!.DeepClone();
            badRules[overseas] = badRules[domestic]!.DeepClone();
            badRules[domestic] = tmp;
            bool swapRejected = Throws<InvalidDataException>(() => Compiler.Validate(swapped, profile, data));
            var wrongDns = candidate.Document.Copy();
            wrongDns.Obj("dns")["nameserver"] = new JsonArray("https://1.1.1.1/dns-query#Other&disable-qtype-64=true&disable-qtype-65=true");
            bool dnsRejected = Throws<InvalidDataException>(() => Compiler.Validate(wrongDns, profile, data));
            assert(overseas >= 0 && domestic > overseas && dnsMatch && swapRejected && dnsRejected,
                "V1-0258 overseas rule precedence and DNS group match");
        }

        // V1-0265: safe YAML codec roundtrip preserves semantics and rejects invalid input.
        {
            var original = new JsonObject
            {
                ["flag"] = "off",
                ["yes_text"] = "yes",
                ["enabled"] = true,
                ["count"] = 42,
                ["nested"] = new JsonObject { ["items"] = new JsonArray("a", "b") }
            };
            var roundtrip = YamlCodec.Load(YamlCodec.Dump(original));
            bool same = JsonNode.DeepEquals(original, roundtrip) && roundtrip.Str("flag") == "off" && roundtrip.Str("yes_text") == "yes";
            bool badSyntax = ThrowsAny(() => YamlCodec.Load("a: ["));
            bool badMerge = ThrowsAny(() => YamlCodec.Load("a: &x\n  k: 1\nb:\n  <<: *x\n"));
            bool badProto = ThrowsAny(() => YamlCodec.Load("__proto__: {polluted: true}\n"));
            bool badTag = ThrowsAny(() => YamlCodec.Load("a: !!python/object/apply:os.system [\"echo\"]\n"));
            assert(same && badSyntax && badMerge && badProto && badTag, "V1-0265 safe YAML roundtrip and rejections");
        }

        // V1-0268: invalid/reused preparation token never reads external paths.
        {
            var input = Samples.Input(0);
            var id = Guid.NewGuid();
            var prep = new Preparation(id, input);
            var check = new OkCheck();
            bool emptyRejected = Throws<InvalidDataException>(() => _ = new Preparation(Guid.Empty, input));
            bool wrongId = false;
            try { await prep.Consume(Guid.NewGuid(), input, check); } catch (InvalidDataException) { wrongId = true; }
            _ = await prep.Consume(id, input, check);
            bool reused = false;
            try { await prep.Consume(id, input, check); } catch (InvalidDataException) { reused = true; }
            assert(emptyRejected && wrongId && reused, "V1-0268 preparation token bound and single-use");
        }

        // V1-0289: DNS query builders and response parser for types 1, 64, 65.
        {
            var q1 = ProbeRequests.Dns("example.com", 1, 0x2233);
            var q64 = ProbeRequests.Dns("example.com", 64, 0x2234);
            var q65 = ProbeRequests.Dns("example.com", 65, 0x2235);
            bool badType = Throws<InvalidDataException>(() => ProbeRequests.Dns("example.com", 28, 1));
            static byte[] Reply(ushort id, int kind, byte[]? aRecord)
            {
                var b = new List<byte> { (byte)(id >> 8), (byte)id, 0x81, 0x80, 0, 1, 0, (byte)(aRecord == null ? 0 : 1), 0, 0, 0, 0 };
                foreach (var label in "example.com".Split('.')) { b.Add((byte)label.Length); b.AddRange(Encoding.ASCII.GetBytes(label)); }
                b.AddRange([0, 0, (byte)kind, 0, 1]);
                if (aRecord != null) { b.AddRange([192, 12, 0, (byte)kind, 0, 1, 0, 0, 0, 5, 0, (byte)aRecord.Length]); b.AddRange(aRecord); }
                return b.ToArray();
            }
            bool okA = Packets.Dns(Reply(0x2233, 1, [198, 18, 0, 9]), 0x2233, "example.com", 1).Length >= 1;
            bool ok64 = Packets.Dns(Reply(0x2234, 64, null), 0x2234, "example.com", 64).Length == 0;
            bool ok65 = Packets.Dns(Reply(0x2235, 65, null), 0x2235, "example.com", 65).Length == 0;
            bool badTrunc = ThrowsAny(() => Packets.Dns(Reply(0x2233, 1, [198, 18, 0]), 0x2233, "example.com", 1));
            assert(q1.Length > 0 && q64.Length > 0 && q65.Length > 0 && badType && okA && ok64 && ok65 && badTrunc,
                "V1-0289 DNS query and response type 1/64/65 validation");
        }

        // V1-0518: single static exit can stage and update without subscriptions.
        {
            var input = Samples.Input(5);
            var candidate = Compiler.Generate(input);
            var files = new Dictionary<string, byte[]>
            {
                ["config.yaml"] = Encoding.UTF8.GetBytes("{}"),
                ["verge.yaml"] = Encoding.UTF8.GetBytes("{}"),
                ["clash-verge.yaml"] = Encoding.UTF8.GetBytes(YamlCodec.Dump(input.Effective)),
                ["profiles.yaml"] = Encoding.UTF8.GetBytes("current: local0\nitems:\n  - {uid: local0, type: local, name: Local, file: local0.yaml}\n"),
                ["profiles/local0.yaml"] = Encoding.UTF8.GetBytes("proxies: []\n")
            };
            var img = new ClientImage(files);
            bool noRemoteSubs = img.Sources().Length == 0;
            var patch = img.Stage("static01", input, candidate, new(), Guid.NewGuid());
            foreach (var (k, v) in patch.Targets) files[k] = v;
            var index = YamlCodec.Load(Encoding.UTF8.GetString(files["profiles.yaml"]));
            var item = index.Rows("items").Single(i => i.Str("uid") == "static01");
            var src = candidate.Profile.Source;
            bool metaOk = noRemoteSubs && index.Str("current") == "static01" && item.Str("type") == "local" && !item.ContainsKey("extra") &&
                src.Rows("proxies").Count() == 1 && !src.Rows("proxies").Single().ContainsKey("dialer-proxy") &&
                src.Obj("x-portable-chain")["direct"]?.GetValue<bool>() == true &&
                src.Obj("x-portable-chain").ContainsKey("static_exit");
            var next = await Bundle.Fetch(Preview.Source, default);
            var old = next with { Lists = next.Lists with { Domains = next.Lists.Domains[..10000] } };
            var ruleClient = new Preview.Client(new("static01", "rev1", [new("static01", input, old, "old")]));
            var updateDir = Directory.CreateDirectory(Path.Combine(root, "v1-0518-update")).FullName;
            var res = await new RuleJob(updateDir, ruleClient, Preview.Source).Run(false);
            assert(metaOk && res.State == "已发布", "V1-0518 single static applies and updates without subscription");
        }

        // V1-0537: bypass and wrong direction in chain candidate are rejected.
        {
            var input = Samples.Input(1);
            var profile = Topology.Resolve(input);
            var data = Networks.Build(input, profile, []);
            var candidate = Compiler.Generate(input);
            var m1 = candidate.Document.Copy();
            m1.Rows("proxies").Single(p => p.Str("name") == profile.Node).Remove("dialer-proxy");
            var m2 = candidate.Document.Copy();
            m2.Rows("proxies").First(p => p.Str("name") != profile.Node)["dialer-proxy"] = profile.Node;
            var m3 = candidate.Document.Copy();
            m3.Rows("proxy-groups").Single(g => g.Str("name") == Group)["proxies"]!.AsArray().Add("DIRECT");
            var m4 = candidate.Document.Copy();
            m4.Obj("dns").Remove("proxy-server-nameserver-policy");
            assert(new[] { m1, m2, m3, m4 }.All(m => Throws<InvalidDataException>(() => Compiler.Validate(m, profile, data))),
                "V1-0537 chain bypass and wrong direction rejected");
        }

        // V1-0538: native reapply wrapper rejects a removed front hop.
        {
            var input = Samples.Input(1);
            var candidate = Compiler.Generate(input);
            var brokenSource = candidate.Profile.Source.Copy();
            brokenSource.Rows("proxies").Single(p => p.Str("name") == candidate.Profile.Node).Remove("dialer-proxy");
            bool rejected = Throws<InvalidDataException>(() => Compiler.Run(candidate.Wrapper, brokenSource));
            assert(rejected, "V1-0538 wrapper rejects removed front hop");
        }

        // V1-0583: ApplyImpact returns typed comparison rows with freshness check.
        {
            var now = DateTimeOffset.UtcNow;
            var choice = new Selection("", new("u", "US-02"), Region: "US");
            var impact = new ApplyImpact("US-02", false, true, false, "Pacific Standard Time", null, "rev", now, false);
            var freshRows = impact.Compare(choice, now);
            var staleRows = impact.Compare(choice, now.AddSeconds(31));
            bool freshOk = freshRows.Length == 6 &&
                freshRows.Single(r => r.Field == "国外连接节点").Status == "一致" &&
                freshRows.Single(r => r.Field == "TUN 接管").Status == "预计变更" &&
                freshRows.Single(r => r.Field == "网卡 IPv6 绑定").Status == "一致" &&
                freshRows.Single(r => r.Field == "Git代理").Status == "预计变更" &&
                freshRows.Single(r => r.Field == "npm代理").Status == "一致";
            bool staleOk = staleRows.All(r => r.Status == "待核实" && r.Before == null);
            assert(freshOk && staleOk, "V1-0583 typed ApplyImpact preview rows");
        }
    }

    sealed class OkCheck : ICandidateCheck
    {
        public bool HasGeoSite => true;
        public bool HasGeoIp => true;
        public Task<bool> VerifyAsync(string yaml, CancellationToken stop) => Task.FromResult(true);
    }
}
