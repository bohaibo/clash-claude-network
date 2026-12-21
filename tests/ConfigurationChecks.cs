using NetworkManager.Core.Configuration;
using NetworkManager.Core.Integration;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class ConfigurationChecks
{
    public static async Task Run()
    {
        int passed = 0;
        void Check(bool ok, string label)
        {
            if (!ok) throw new Exception(label);
            passed++;
            Console.WriteLine("PASS " + label);
        }
        void Reject(Action action, string label)
        {
            try { action(); }
            catch (InvalidDataException e) { Check(!e.Message.Contains("secret-marker"), label); return; }
            throw new Exception(label);
        }
        void Bad(int mode, Action<Request> mutate, string label)
        {
            var req = Samples.Input(mode);
            mutate(req);
            Reject(() => Compiler.Generate(req), label);
        }
        var cases = new List<object>();
        for (int i = 0; i < Samples.Labels.Length; i++)
        {
            var input = Samples.Input(i);
            var before = JsonSerializer.Serialize(input);
            var result = Compiler.Generate(input);
            Check(before == JsonSerializer.Serialize(input), "input mutation");
            Check(result.Preview.Count == 20 && result.Audit.Contains("non-lan-cidr"), "preview");
            Check(result.Document["rules"]!.AsArray()[^2]!.ToString().Equals("NETWORK,udp,REJECT") == (i % 6 >= 3), "udp");
            if (i % 6 >= 3)
            {
                var rules = result.Document["rules"]!.AsArray();
                Check(rules[^3]!.ToString() == "GEOIP,CN,DIRECT,no-resolve" && rules[^2]!.ToString() == "NETWORK,udp,REJECT" &&
                    rules[^1]!.ToString().StartsWith("MATCH,") && !rules[^1]!.ToString().EndsWith("DIRECT"), "S09 static UDP tail");
            }
            cases.Add(new { input, result.Document, result.Profile.Source, result.Profile.Node, result.Wrapper });
            Console.WriteLine($"PASS mode {i}");
        }
        File.WriteAllBytes(".local/config-comparison.json", JsonSerializer.SerializeToUtf8Bytes(cases));
        var r = Samples.Input(0);
        var singleIp = Samples.Input(6) with { Bypass = null };
        singleIp.Choice.Imported!["node_dns"] = new JsonObject();
        singleIp.Choice.Imported!["exit_node"]!["server"] = "11.22.33.44";
        Check(Compiler.Generate(singleIp).Document["rules"]![0]!.ToString() == "IP-CIDR,11.22.33.44/32,DIRECT,no-resolve", "direct import address");
        var refreshed = Samples.Input(1) with { RefreshBypass = true };
        refreshed.Effective["tun"]!["mtu"] = 1440;
        refreshed.Effective["unified-delay"] = true;
        refreshed.Effective["external-controller-cors"] = new JsonObject { ["allow-private-network"] = false };
        var updated = Compiler.Generate(refreshed).Document;
        Check(updated["tun"]!["mtu"]!.GetValue<int>() == 1440 && updated["unified-delay"]!.GetValue<bool>() &&
            !updated["external-controller-cors"]!["allow-private-network"]!.GetValue<bool>(), "refresh");
        var cross = Samples.Input(1);
        var entry = Samples.Input(0).Sources[0] with { Id = "b", Name = "other" };
        entry.Profile["rules"] = new JsonArray("DOMAIN,unselected.lan,DIRECT");
        entry.Profile["proxies"]![0]!["server"] = "chosen.invalid";
        var different = Compiler.Generate(cross with { Sources = [.. cross.Sources, entry], Choice = cross.Choice with { Front = new("b", "entry") } });
        Check(different.Yaml.Contains("chosen.invalid") && !different.Yaml.Contains("unselected.lan") &&
            different.Yaml.Contains("router.lan"), "source boundary");
        var a = r.Sources[0];
        var b = a with { Id = "b", Name = "second", Traffic = new(85, 5, 100, 1900000000) };
        Check(Topology.Traffic(a, b) is { Remaining: 10, Counters.Expiry: 1800000000, Source: "b" }, "limiting quota");
        Check(Topology.Traffic(a, a) is { Shared: true, Remaining: 60 }, "same subscription");
        Check(Topology.Traffic(a, b with { Traffic = null }) == null, "unknown quota");
        Reject(() => Compiler.Generate(r with { Sources = [a, b], Choice = new("", new(null, "US-02")) }), "ambiguous");
        Check(Compiler.Generate(r with { Sources = [a, b] }).Profile.Node == "US-02", "exact selection");
        Reject(() => Compiler.Generate(r with { Choice = new("", new("a", "US")) }), "substring");
        Reject(() => Compiler.Generate(r with { Choice = new("loop", r.Choice.Exit, r.Choice.Exit) }), "loop");
        Bad(0, x => x.Sources[0].Profile["proxies"]!.AsArray().Add(x.Sources[0].Profile["proxies"]![1]!.DeepClone()), "duplicate");
        Bad(0, x => x.Sources[0].Profile["proxies"]![1]!["dialer-proxy"] = "entry", "nested");
        Bad(0, x => x.Sources[0].Profile["listeners"] = new JsonArray(new JsonObject { ["listen"] = "0.0.0.0" }), "listener");
        Bad(0, x => x.Sources[0].Profile["tunnels"] = new JsonArray("udp,127.0.0.1:88,target,DIRECT"), "tunnel");
        Bad(2, x => x.Sources[0].Profile["proxy-groups"]![0]!["include-all"] = true, "auto all");
        Bad(2, x => x.Sources[0].Profile["proxy-groups"]![0]!["proxies"] = new JsonArray("US-02"), "empty group");
        Bad(2, x => x.Sources[0].Profile["proxy-groups"]![0]!["url"] = "https://untrusted.invalid", "health url");
        Bad(7, x => x.Choice.Imported!["topology"] = "single", "import shape");
        Bad(8, x => x.Choice.Imported!["node_dns"]!["not-a-node.invalid"] = "tls://example.invalid", "import dns");
        Bad(9, x => x.Choice.Imported!["static_exit"]!["port"] = 999, "import pin");
        Bad(11, x => x.Choice.Imported!["exit_node"]!["udp"] = true, "static udp");
        Bad(2, x =>
        {
            var group = x.Sources[0].Profile["proxy-groups"]![0]!;
            group["type"] = "fallback";
            group["proxies"] = new JsonArray("entry", "DIRECT");
        }, "S03 fallback with DIRECT");
        var pair = Samples.Input(2);
        pair.Sources[0].Profile["proxy-groups"]![0]!["proxies"] = new JsonArray("entry", "US-02");
        var narrowed = Compiler.Generate(pair).Profile.Source;
        Check(narrowed["proxy-groups"]!.AsArray().Single(g => g!["name"]!.ToString() == "Chain-Front-Pinned")!["proxies"]!.AsArray().Single()!.ToString() == "entry", "S02 automatic front excludes exit");
        var lan = Samples.Input(0);
        lan.Rules.Lan[2] = "198.18.0.0/16";
        Check(!Compiler.Generate(lan).Document["rules"]!.AsArray().Any(x => x!.ToString() == "IP-CIDR,198.18.0.0/16,DIRECT,no-resolve"), "S08 fake range excluded");
        var auto = Compiler.Generate(Samples.Input(2)).Profile.Source;
        Check(!auto["proxy-groups"]!.ToJsonString().Contains("US-02"), "auto exclusion");
        Check(auto["proxies"]![0]!["dialer-proxy"]!.ToString() == "Chain-Front-Pinned", "direction");
        Check(auto["dns"]!["proxy-server-nameserver-policy"]!["first.invalid"]![0]!.ToString() ==
            "https://dns.invalid/query#DIRECT&h3=true&disable-qtype-64=true&disable-qtype-65=true", "resolver options");
        foreach (var addr in new[] { "127.0.0.1:80", "10.0.0.1:8080", "11.22.33.44:0", "host.invalid:443", "11.22.33.44:65536" })
            Reject(() => Endpoint.Parse(addr), "invalid endpoint");
        Reject(() => Endpoint.Parse("11.22.33.44:80", "http", "bad:user", "secret-marker"), "auth");
        Reject(() => Endpoint.Parse("11.22.33.44:80", "socks5", new string('中', 86), "secret-marker"), "octet limit");
        var https = Endpoint.Parse("https://11.22.33.44:443", "http", "user", "secret-marker");
        var secret = Compiler.Generate(r with { Choice = new("static", Static: https) });
        Check(secret.Document["proxies"]![0]!["tls"]!.GetValue<bool>() &&
            !JsonSerializer.Serialize(secret.Preview).Contains("secret-marker") && !secret.ToString().Contains("secret-marker"), "masked");
        foreach (var text in new[] { "x: !!binary YQ==", "a: 1\na: 2", "a: &a [*a]", "x: 1\n---\ny: 2", "__proto__: 1" })
            Reject(() => YamlCodec.Load(text), "yaml");
        Check(YamlCodec.Load("a: 'off'\nb: off")["a"]!.GetValue<string>() == "off", "quoted");
        Check(Regions.Infer("日本美国") == null && Regions.Infer("🇯🇵 Tokyo") == "JP" && Regions.Infer("US-02") == "US", "regions");
        Check(!Regions.Resolve("zz")["known"]!.GetValue<bool>(), "fallback");
        foreach (var (name, expected) in new[] { ("demo-sg-01", "SG"), ("US-01", "US"), ("jp01", "JP"), ("HK 02", "HK") })
            Check(Regions.Infer(name) == expected, "V1-0556 ISO");
        foreach (var (name, expected) in new[] { ("🇸🇬 Singapore 01", "SG"), ("🇯🇵 日本 IEPL", "JP"), ("美国 洛杉矶", "US"), ("Germany Frankfurt", "DE"), ("demo-US", "US"), ("demo-SG", "SG") })
            Check(Regions.Infer(name) == expected, "V1-0557 names");
        foreach (var name in new string?[] { "premium relay 01", "🇺🇸 US-SG relay", "", null })
            Check(Regions.Infer(name) == null, "V1-0558 ambiguous");
        foreach (var variant in new[] { "missing", "replacement", "nested", "duplicate" })
            Bad(1, x =>
            {
                var nodes = x.Sources[0].Profile["proxies"]!.AsArray();
                var front = nodes[0]!;
                switch (variant)
                {
                    case "missing": nodes.RemoveAt(0); break;
                    case "replacement": front["name"] = "replacement"; break;
                    case "nested": front["dialer-proxy"] = "US-02"; break;
                    case "duplicate": nodes.Add(front.DeepClone()); break;
                }
            }, "V1-0174 " + variant);
        Bad(0, x => x.Rules.Private[0] = "+.claude.ai", "protected lan");
        Bad(0, x => x.Rules.Ips[0] = "198.18.0.0/16", "fake");
        Bad(0, x => x.Bypass![0].Domains[0] = "*.claude.ai", "protected bypass");
        Bad(0, x => x.Bypass![0].Processes[0] = "Claude.exe", "process");
        Bad(0, x => x.Bypass![0].Ips[0] = "0.0.0.0/0", "cidr");
        Reject(() => Compiler.Generate(r with { Bypass = [new("bad\nid", [], [], [])] }), "id");
        Reject(() => Compiler.Generate(r with { Bypass = [r.Bypass![0], r.Bypass[0]] }), "duplicate id");
        var groups = Enumerable.Range(0, 30).Select(i => new Direct($"g{i}", [], [], [])).ToArray();
        Check(!Compiler.Generate(r with { Bypass = groups }).Yaml.Contains("test.invalid"), "inactive");
        Reject(() => Compiler.Generate(r with { Bypass = [.. groups, new("extra", [], [], [])] }), "group limit");
        var directGroups = Enumerable.Range(0, 4).Select(i => new Direct($"g{i}", [],
            Enumerable.Range(0, 50).Select(j => $"g{i}-{j}.invalid").ToArray(), [])).ToArray();
        Check(Compiler.Generate(r with { Bypass = directGroups }).Yaml.Contains("g3-49.invalid"), "rule count");
        Reject(() => Compiler.Generate(r with { Bypass = [.. directGroups, new("extra", [], ["extra.invalid"], [])] }), "rule limit");
        var cached = Samples.Input(0);
        cached.Sources[0].Profile["rule-providers"]!["sample-lan"] = YamlCodec.Load("type: file\nbehavior: domain\npath: local.yaml");
        Reject(() => Compiler.Generate(cached), "missing cache");
        var folder = Directory.CreateDirectory(Path.Combine(".local", "tests", Guid.NewGuid().ToString("N"))).FullName;
        Reject(() => LanCache.Read(folder, cached), "E04 missing LAN cache");
        File.WriteAllText(Path.Combine(folder, "local.yaml"), "payload: [router.lan]");
        var fromDisk = LanCache.Read(folder, cached);
        Check(Compiler.Generate(fromDisk).Document["rule-providers"]!["sample-lan"]!["type"]!.ToString() == "inline", "E04 selected cache frozen");
        File.WriteAllText(Path.Combine(folder, "local.yaml"), "payload: [second.lan]");
        Check(!Compiler.Matches(LanCache.Read(folder, cached), Compiler.Generate(fromDisk)), "E04 cache change invalidates candidate");
        var escaped = Samples.Input(0);
        escaped.Sources[0].Profile["rule-providers"]!["sample-lan"] = YamlCodec.Load("type: file\nbehavior: domain\npath: ../local.yaml");
        Reject(() => LanCache.Read(folder, escaped), "E04 traversal rejected");
        var frozen = Compiler.Generate(cached with { Cache = new() { ["local.yaml"] = ["router.lan"] } });
        Check(frozen.Document["rule-providers"]!["sample-lan"]!["type"]!.ToString() == "inline", "frozen");
        var enhanced = r with { PreviousScript = "function main(c){c.custom=42;return c;}" };
        var result2 = Compiler.Generate(enhanced);
        Check(result2.Document["custom"]!.GetValue<int>() == 42, "previous script");
        Check(Compiler.Generate(r with { PreviousScript = result2.Wrapper }).Wrapper == result2.Wrapper, "no nesting");
        Reject(() => Compiler.Generate(r with { PreviousScript = "function main(){throw Error('secret-marker')}" }), "safe errors");
        Reject(() => Compiler.Generate(r with { PreviousScript = "function main(c){c.proxies.push(c.proxies[1]);return c;}" }), "reload duplicate");
        Check(Compiler.Matches(enhanced, result2), "unchanged");
        result2.Document["rules"]![0] = "MATCH,DIRECT";
        Check(!Compiler.Matches(enhanced, result2), "drift");
        var id = Guid.NewGuid();
        var clock = new Clock();
        Reject(() => Topology.Resolve(r with { Choice = new("", new("a", "us-02")) }), "V1-0651 case sensitive");
        Reject(() => Topology.Resolve(r with { Choice = new("", new("a", "")) }), "V1-0652 empty selection");
        Reject(() => Topology.Resolve(r with { Choice = new("", new("a", "missing")) }), "V1-0644 absent explicit node");
        var empty = Samples.Input(5);
        Check(empty.Sources.Length == 0 && Compiler.Generate(empty).Profile.Managed, "V1-0648 static without subscriptions");
        var chainRequest = Samples.Input(1);
        var originalSource = chainRequest.Sources[0].Profile.ToJsonString();
        var generated = Compiler.Generate(chainRequest);
        Check(generated.Profile.Traffic?.Counters == chainRequest.Sources[0].Traffic && chainRequest.Sources[0].Profile.ToJsonString() == originalSource, "V1-0531 counters and intact source");
        var newHops = chainRequest.Sources[0].Profile["proxies"]!;
        newHops[0]!["port"] = 9011; newHops[1]!["port"] = 9022;
        var changedChain = Compiler.Generate(chainRequest);
        Check(changedChain.Profile.Source.ToJsonString().Contains("9011") && changedChain.Profile.Source.ToJsonString().Contains("9022") && !generated.Profile.Source.ToJsonString().Contains("9011"), "V1-0540 changed hops and detached original");
        Check(!Compiler.Matches(chainRequest, generated), "V1-0272 reject stale publication");
        var automatic = Samples.Input(2);
        var autoBefore = Compiler.Generate(automatic);
        automatic.Sources[0].Profile["proxies"]![0]!["port"] = 9191;
        Check(Compiler.Generate(automatic).Profile.Source.ToJsonString().Contains("9191") && !Compiler.Matches(automatic, autoBefore), "V1-0525 automatic group refresh");
        var hidden = Samples.Input(0);
        hidden.Effective["dns"] = new JsonObject { ["nameserver"] = new JsonArray("https://user:secret-marker@resolver.invalid/token?key=hidden") };
        var shown = Compiler.Generate(hidden).Preview;
        Check(!JsonSerializer.Serialize(shown).Contains("secret-marker"), "V1-0577 DNS credentials hidden");
        Check(shown.Single(x => x.Field == "tun.enable") is { Before: "false", Status: "预计变更" }, "V1-0578 disabled TUN");
        hidden.Effective.Remove("tun");
        Check(Compiler.Generate(hidden).Preview.Single(x => x.Field == "tun.enable") is { Before: null, Status: "待核实" }, "V1-0578 missing TUN");
        Reject(() => Compiler.Generate(r with { PreviousScript = "function main(){throw Error('secret-marker');}" }), "V1-0517 no raw script errors");
        var review = new NetworkManager.Core.Integration.ConfigurationReview(clock);
        await review.Refresh(_ => Task.FromResult(r));
        Check(review.Confirm(r).Fingerprint.Length == 64, "D01 fresh preview");
        Reject(() => review.Confirm(r), "V1-0266 confirmation is consumed once");
        await review.Refresh(_ => Task.FromResult(r));
        var plan = new Preparation(id, r, clock);
        clock.Seconds = 31;
        Check(plan.NeedsPreviewRefresh && !review.Fresh, "D01 expired");
        try { await review.Refresh(_ => Task.FromException<Request>(new IOException())); } catch (IOException) { }
        Reject(() => review.Confirm(r), "S05 unreadable preview");
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            try { await review.Refresh(_ => throw new Exception(), cancelled.Token); } catch (OperationCanceledException) { }
            Check(!review.Fresh, "S05 cancelled preview");
        }
        var late = new TaskCompletionSource<Request>();
        var pending = review.Refresh(_ => late.Task);
        review.Invalidate();
        late.SetResult(r);
        try { await pending; throw new Exception(); } catch (InvalidDataException) { }
        Check(!review.Fresh, "B10 discard stale result");
        Reject(() => review.Confirm(r), "V1-0324 invalidated result cannot be confirmed");
        var oldRead = new TaskCompletionSource<Request>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldTask = review.Refresh(_ => oldRead.Task);
        var fresh = await review.Refresh(_ => Task.FromResult(chainRequest));
        oldRead.SetResult(r);
        try { await oldTask; throw new InvalidOperationException(); } catch (InvalidDataException) { }
        Check(review.Confirm(chainRequest) == fresh, "V1-0325 newer read remains authoritative");
        await review.Refresh(_ => Task.FromResult(chainRequest));
        Reject(() => review.Confirm(r), "V1-0273 stale candidate rejected");
        async Task Deny(Preparation p, Guid op, Verifier verifier)
        {
            try { await p.Consume(op, r, verifier); }
            catch (InvalidDataException) { passed++; return; }
            throw new Exception("accepted invalid preparation");
        }
        await Deny(plan, Guid.NewGuid(), new());
        await plan.Consume(id, r, new Verifier());
        await Deny(plan, id, new());
        plan = new Preparation(id, r, clock);
        clock.Seconds += 901;
        await Deny(plan, id, new());
        Check(plan.NeedsPreviewRefresh, "S06 expired preparation");
        await Deny(new(id, r), id, new(false));
        await Deny(new(id, r), id, new(true, false));
        plan = new(id, r);
        r.Effective["mode"] = "direct";
        await Deny(plan, id, new());
        var large = Samples.Input(2);
        var domains = Enumerable.Range(0, 100_000).Select(i => $"site{i}.invalid").ToArray();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var bulk = Compiler.Generate(large with { Rules = large.Rules with { Domains = domains } });
        Check(bulk.Document["rule-providers"]!["strict-cn-domain"]!["payload"]!.AsArray().Count == domains.Length, "100k domains");
        Console.WriteLine($"100000 synthetic domains: {timer.ElapsedMilliseconds} ms");
        RoutingChecks.Run(Check, Reject);
        Console.WriteLine($"{passed} generation checks passed.");
    }

    sealed class Clock : TimeProvider
    {
        public long Seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }
    sealed class Verifier(bool geo = true, bool accept = true) : ICandidateCheck
    {
        public bool HasGeoSite => geo;
        public bool HasGeoIp => true;
        public Task<bool> VerifyAsync(string yaml, CancellationToken stop) => Task.FromResult(accept && yaml.Length > 0);
    }
}
