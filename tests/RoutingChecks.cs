using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NetworkManager.Core.Configuration;

internal static class RoutingChecks
{
    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        static Request Lan(params string[] items)
        {
            var r = Samples.Input(0);
            r.Sources[0].Profile["rule-providers"]!["sample-lan"]!["payload"] = System.Text.Json.JsonSerializer.SerializeToNode(items);
            return r;
        }
        static JsonNode Provider(Candidate c) => c.Document["rule-providers"]!["sample-lan"]!["payload"]!;
        foreach (var item in new[] { "MATCH", "DOMAIN-KEYWORD,claude", "AND,((DOMAIN,claude.ai))", "PROCESS-NAME,chrome.exe" })
            reject(() => Compiler.Generate(Lan(item)), "V1-0624 classical");
        var good = Lan("IP-CIDR,192.168.1.0/24,no-resolve", "IP-CIDR6,fd00::/8,no-resolve", "DOMAIN-SUFFIX,lan", "DOMAIN,router.asus.com");
        var before = good.Sources[0].Profile.ToJsonString();
        var built = Compiler.Generate(good);
        check(JsonNode.DeepEquals(Provider(built), good.Sources[0].Profile["rule-providers"]!["sample-lan"]!["payload"]), "V1-0619 reviewed LAN");
        check(before == good.Sources[0].Profile.ToJsonString() && Provider(built).AsArray().Count == 4, "V1-0634 frozen source");
        var narrow = Compiler.Generate(Lan("IP-CIDR,192.168.1.0/24", "IP-CIDR,192.0.2.0/24", "IP-CIDR,192.88.99.0/24", "IP-CIDR,224.0.0.0/3"));
        var kept = Provider(narrow).ToJsonString();
        check(kept.Contains("192.168.1.0/24") && !kept.Contains("192.88.99.0") && !kept.Contains("192.0.2.0") && kept.Contains("224.0.0.0/4") && narrow.Audit.Length > 0, "V1-0620 narrow");
        foreach (var range in new[] { "0.0.0.0/0", "::/0" })
        {
            var r = Samples.Input(0);
            r.Rules.Lan[0] = range;
            reject(() => Compiler.Generate(r), "V1-0621 reject default");
        }
        foreach (var domain in new[] { "+.claude.ai", "+.ai", "local.claude.ai", "+.anthropic.com", "+.sentry.io", "+.evil.example.com", "*" })
        {
            var r = Samples.Input(0);
            r.Rules.Private[0] = domain;
            reject(() => Compiler.Generate(r), "V1-0622 protected or unknown");
        }
        foreach (var reverse in new[] { "+.168.192.in-addr.arpa", "+.64.100.in-addr.arpa", "+.d.f.ip6.arpa", "+.in-addr.arpa", "+.8.8.in-addr.arpa", "+.ip6.arpa" })
        {
            var r = Samples.Input(0);
            r.Rules.Private[0] = reverse;
            if (reverse.StartsWith("+.1") || reverse.StartsWith("+.6") || reverse.StartsWith("+.d."))
                check(Compiler.Generate(r).Document.ToJsonString().Contains(reverse[2..]), "V1-0623 narrow reverse");
            else reject(() => Compiler.Generate(r), "V1-0623 broad reverse");
        }
        var unsafeLan = Lan("DOMAIN-SUFFIX,claude.ai");
        before = unsafeLan.Sources[0].Profile.ToJsonString();
        reject(() => Compiler.Generate(unsafeLan), "V1-0625 protected provider");
        check(before == unsafeLan.Sources[0].Profile.ToJsonString(), "V1-0635 no source mutation");
        var shadow = Samples.Input(0);
        shadow.Rules.Private[0] = "+.claude.ai";
        reject(() => Compiler.Generate(shadow), "V1-0626 private source");
        var remote = Samples.Input(0);
        remote.Sources[0].Profile["rule-providers"]!["sample-lan"] = new JsonObject { ["type"] = "http", ["behavior"] = "domain", ["url"] = "https://example.invalid/lan" };
        reject(() => Compiler.Generate(remote), "V1-0627 unreviewed external provider");
        const string group = "Claude-Overseas-Pinned";
        JsonObject Listener() => new() { ["name"] = "audit", ["type"] = "http", ["listen"] = "127.0.0.1", ["port"] = 19080, ["proxy"] = group };
        var safe = Samples.Input(0);
        var source = safe.Sources[0].Profile;
        source["listeners"] = new JsonArray(Listener());
        source["tunnels"] = new JsonArray("tcp/udp,[::1]:19081,example.invalid:443," + group);
        var doc = Compiler.Generate(safe).Document;
        check(JsonNode.DeepEquals(doc["listeners"], source["listeners"]) && JsonNode.DeepEquals(doc["tunnels"], source["tunnels"]), "V1-0630 pinned loopback");
        var normal = Samples.Input(0);
        var pinned = Compiler.Generate(normal);
        foreach (var (key, value) in new (string, string?)[] { ("proxy", "DIRECT"), ("listen", "0.0.0.0"), ("proxy", null), ("rule", "other"), ("type", "tun") })
        {
            var bad = Listener();
            if (value == null) bad.Remove(key); else bad[key] = value;
            var input = Samples.Input(0);
            input.Sources[0].Profile["listeners"] = new JsonArray(bad);
            string label = value == "DIRECT" ? "V1-0628" : "V1-0631";
            reject(() => Compiler.Generate(input), label + " renderer");
            var changed = pinned.Document.DeepClone().AsObject();
            changed["listeners"] = input.Sources[0].Profile["listeners"]!.DeepClone();
            check(!Compiler.Matches(normal, pinned with { Document = changed }), label + " validator");
        }
        foreach (var mode in new string?[] { "direct", "global", null })
        {
            var changed = pinned.Document.DeepClone().AsObject();
            changed["mode"] = mode;
            check(!Compiler.Matches(normal, pinned with { Document = changed }), "V1-0632 mode");
        }
        foreach (var mode in new JsonNode?[] { false, true, "off", "always", "strict", null })
        {
            var input = Samples.Input(0);
            input.Sources[0].Profile["find-process-mode"] = mode;
            check(Compiler.Generate(input).Document["find-process-mode"]!.ToString() == "strict", "V1-0633 strict");
            if (mode?.ToString() == "strict") continue;
            var changed = pinned.Document.DeepClone().AsObject();
            changed["find-process-mode"] = mode?.DeepClone();
            check(!Compiler.Matches(normal, pinned with { Document = changed }), "V1-0633 invalid mode");
        }
        var pair = Samples.Input(1);
        foreach (var node in new[] { "Missing", "US-02" })
            reject(() => Compiler.Generate(pair with { Choice = pair.Choice with { Front = new Pick("a", node) } }), "V1-0524 missing or same hop");
        foreach (var name in new[] { "REJECT-DROP", "PASS", "COMPATIBLE" })
            reject(() => Compiler.Generate(pair with { Choice = pair.Choice with { Name = name } }), "V1-0548 reserved");
        pair.Sources[0].Profile["rules"]!.AsArray().Insert(0, "IP-CIDR,192.0.2.0/24,DIRECT,no-resolve");
        check(!Compiler.Generate(pair).Document["rules"]!.ToJsonString().Contains("192.0.2.0/24"), "V1-0548 documentation subnet");
        var auto = Topology.Resolve(Samples.Input(4));
        check(auto.Source["proxy-groups"]![1]!["proxies"]!.AsArray().Select(v => v!.ToString()).SequenceEqual(new[] { "entry", "US-02", "spare" }), "V1-0528 static auto members");
        var sub = pair.Sources[0];
        var a = sub with { Id = "front", Traffic = new Quota(10, 20, 100, 2000) };
        var b = sub with { Id = "exit", Traffic = new Quota(100, 860, 1000, 1000) };
        var traffic = Topology.Traffic(a, b);
        check(traffic?.Source == "exit" && traffic.Remaining == 40 && traffic.Counters == b.Traffic &&
            Topology.Traffic(a with { Traffic = a.Traffic with { Expiry = 500 } }, b)?.Counters.Expiry == 500 &&
            Topology.Traffic(a, b with { Traffic = b.Traffic with { Download = 1100 } })?.Remaining == 0, "V1-0529 traffic");
        var endpoint = new Endpoint("socks5", "93.184.215.1", 1080, "fixture", "fixture");
        foreach (var invalid in new[] { endpoint with { Address = "127.0.0.1" }, endpoint with { Address = "224.0.0.1" }, endpoint with { Address = "example.invalid" }, endpoint with { Port = 0 }, endpoint with { Port = 65536 }, endpoint with { Protocol = "ssh" }, endpoint with { Password = "" } })
            reject(() => Topology.Resolve(pair with { Choice = new Selection("static", Front: pair.Choice.Front, Static: invalid) }), "V1-0521 endpoint");
        var sg = Regions.Resolve("sg"); var us = Regions.Resolve("US");
        check(sg["region"]!.ToString() == "SG" && sg["culture"]!.ToString() == "zh-SG" && sg["timezone_id"]!.ToString() == "Singapore Standard Time" &&
            sg["iana"]!.ToString() == "Asia/Singapore" && us["culture"]!.ToString() == "en-US" && us["timezone_id"]!.ToString() == "Eastern Standard Time" &&
            us["iana"]!.ToString() == "America/New_York", "V1-0580 region profiles");
        using var stream = typeof(Regions).Assembly.GetManifestResourceStream("Config.catalog.json")!;
        foreach (var code in JsonNode.Parse(stream)!["profiles"]!.AsObject().Select(p => p.Key))
        {
            var p = Regions.Resolve(code);
            string zone = p["timezone_id"]!.ToString();
            check(Regex.IsMatch(p["culture"]!.ToString(), "^[A-Za-z]{2,3}(-[A-Za-z0-9]+)+$") && zone == zone.Trim() &&
                Regex.IsMatch(p["iana"]!.ToString(), "^[A-Za-z_]+(?:/[A-Za-z_]+)+$"), "V1-0581 profile");
        }
        var zz = Regions.Resolve("ZZ");
        check(!zz["known"]!.GetValue<bool>() && zz["region"]!.ToString() == "ZZ", "V1-0582 unknown");
        reject(() => Regions.Resolve("USA"), "V1-0582 invalid length");
    }
}
