using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jint;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Configuration;

public static class Compiler
{
    private const string Identity = "function main(config) { return config; }";
    private const string PrevStart = "var main=(()=>{\n";
    private const string PrevEnd = "\nreturn main;})();";
    private static readonly string Template = Asset("secure-main.js");
    private static readonly string[] PassThrough = ["mixed-port","port","socks-port","allow-lan","log-level","external-controller",
        "external-controller-pipe","secret","find-process-mode","profile"];

    internal static JsonObject Run(string script, JsonObject source)
    {
        // Only serialized data is supplied. Never bind CLR types, a browser, host I/O or the local controller.
        try
        {
            using var js = new Engine(o => o.LimitMemory(384_000_000).TimeoutInterval(TimeSpan.FromSeconds(30))
                .MaxStatements(2_000_000).LimitRecursion(96).DisableStringCompilation());
            js.SetValue("__input", source.ToJsonString());
            var json = js.Evaluate(script + "\nJSON.stringify(main(JSON.parse(__input)));").AsString();
            return Files.Json(Encoding.UTF8.GetBytes(json));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        { Need(false, "增强脚本执行失败，候选未发布"); throw; }
    }

    private static string Wrap(string previous, JsonObject data, string node)
    {
        Need(previous.Length <= 16_000_000);
        if (previous.Contains(ClientMerge.Marker, StringComparison.Ordinal))
            previous = ClientMerge.Wrapper(previous).Clean.TrimEnd();
        if (string.IsNullOrWhiteSpace(previous)) previous = Identity;
        else if (previous.Trim() != Identity &&
                 !(previous.StartsWith(PrevStart, StringComparison.Ordinal) && previous.EndsWith(PrevEnd, StringComparison.Ordinal)) &&
                 System.Text.RegularExpressions.Regex.IsMatch(previous, @"(?<![\.\w$])(?:const|let)\s+main\b"))
            previous = PrevStart + previous + PrevEnd;
        return previous + "\n" + ClientMerge.Marker + "\n" + Template +
            "\n;(()=>{ const before=main; const data=" + data.ToJsonString() +
            "; main=function(config){return secureMain(before(config),data," +
            JsonSerializer.Serialize(node) + "," + JsonSerializer.Serialize(Group) + ");};})();\n";
    }

    internal static void Validate(JsonObject candidate, Resolved profile, JsonObject data)
    {
        var original = profile.Source;
        Need(JsonNode.DeepEquals(candidate["proxies"], original["proxies"]), "原始节点被修改");
        var providers = original.Obj("proxy-providers").Copy();
        foreach (var (_, value) in providers)
            if (value!.AsObject().Str("type") == "http") value["proxy"] = Group;
        Need(JsonNode.DeepEquals(candidate.Obj("proxy-providers"), providers), "订阅来源被修改");
        var pin = candidate.Rows("proxy-groups").Single(g => g.Str("name") == Group);
        Need(pin.Str("type") == "select" && pin.Strings("proxies").SequenceEqual([profile.Node]) && pin.Count == 3);
        if (profile.Managed)
            Need(JsonNode.DeepEquals(candidate.Obj("dns")["proxy-server-nameserver-policy"],
                original.Obj("dns")["proxy-server-nameserver-policy"]));
        Need(candidate.Str("mode") == "rule" && candidate.Str("find-process-mode") == "strict" &&
            candidate["geodata-mode"]!.GetValue<bool>() && !candidate["ipv6"]!.GetValue<bool>());
        var tun = candidate.Obj("tun");
        string[] allowedTunKeys = ["enable", "stack", "auto-route", "auto-detect-interface", "strict-route", "dns-hijack", "inet6-address", "mtu"];
        Need(tun.All(kv => allowedTunKeys.Contains(kv.Key, StringComparer.Ordinal)), "TUN 包含未授权配置项");
        Need(new[] { "enable", "auto-route", "auto-detect-interface", "strict-route" }.All(k => tun[k]!.GetValue<bool>())
            && tun.Str("stack") == "mixed" && tun.Strings("dns-hijack").SequenceEqual(["any:53", "tcp://any:53"]));
        Need(!candidate.ContainsKey("hosts"), "不允许自定义 hosts 映射");
        foreach (var forbidden in new[] { "geo-auto-update", "geo-update-interval", "geox-url", "sub-rules" })
            Need(!candidate.ContainsKey(forbidden), "不允许危险的全局配置项");
        var dns = candidate.Obj("dns");
        Need(dns["enable"]!.GetValue<bool>() && !dns["ipv6"]!.GetValue<bool>() && dns.Str("enhanced-mode") == "fake-ip"
            && dns.Str("listen") == "127.0.0.1:5334" && dns.Str("fake-ip-range") == "198.18.0.1/16" && !Used(dns["fallback"])
            && dns["use-hosts"]?.GetValue<bool>() == false);
        var policy = dns.Obj("nameserver-policy");
        Need(JsonNode.DeepEquals(dns["nameserver"], policy["geosite:geolocation-!cn"]) &&
            dns.Strings("nameserver").All(x => x.Contains("#" + Group + "&", StringComparison.Ordinal)));
        foreach (var key in new[] { "default-nameserver", "nameserver", "direct-nameserver", "proxy-server-nameserver" })
            foreach (var value in dns.Strings(key)) CheckFilter(value);
        foreach (var section in new[] { policy, dns.Obj("proxy-server-nameserver-policy") })
            foreach (var (_, value) in section)
                if (value is JsonArray array) foreach (var server in array) CheckFilter(server!.GetValue<string>());
                else CheckFilter(value!.GetValue<string>());

        var expected = new List<string>(data.Strings("lan"))
        {
            "RULE-SET,strict-private-domain,DIRECT","RULE-SET,strict-lancidr,DIRECT,no-resolve","IP-CIDR6,::/0,REJECT,no-resolve"
        };
        expected.AddRange(data.Strings("claudeProcesses").Select(p => "PROCESS-NAME," + p + "," + Group));
        expected.AddRange(data.Strings("claudeIpv4").Select(ip => "IP-CIDR," + ip + "," + Group + ",no-resolve"));
        expected.AddRange(data.Strings("claude").Concat(data.Strings("extraSuffix")).Select(d => "DOMAIN-SUFFIX," + d + "," + Group));
        expected.AddRange(data.Strings("extraExact").Concat(["servd-anthropic-website.b-cdn.net", "challenges.cloudflare.com"]).Select(d => "DOMAIN," + d + "," + Group));
        expected.AddRange(data.Obj("tempDirect").Strings("rules"));
        expected.AddRange(["GEOSITE,geolocation-!cn,"+Group,"RULE-SET,strict-cn-domain,DIRECT",
            "RULE-SET,strict-cncidr,DIRECT,no-resolve","GEOIP,CN,DIRECT,no-resolve","MATCH,"+Group]);
        if (data.Obj("chainPin").ContainsKey("staticExit"))
        {
            for (int i = expected.Count - 1; i >= 0; i--)
            {
                var parts = expected[i].Split(',');
                if (parts[0] == "MATCH") expected.Insert(i, "NETWORK,udp,REJECT");
                else if (parts[2] == Group)
                    expected.Insert(i, "AND,((NETWORK,udp),(" + string.Join(',', parts.Where((_, j) => j != 2)) + ")),REJECT");
            }
        }
        Need(candidate.Strings("rules").SequenceEqual(expected), "规则顺序或保护范围发生变化");
        foreach (var (key, provider) in data.Obj("lanProviderOverrides"))
            Need(JsonNode.DeepEquals(candidate.Obj("rule-providers")[key], provider));
    }

    static void CheckFilter(string value)
    {
        if (value is "system" || value.StartsWith("dhcp://", StringComparison.Ordinal) || System.Net.IPAddress.TryParse(value, out _)) return;
        string[] options = value.Split('#').Last().Split('&');
        foreach (string q in new[] { "disable-qtype-64", "disable-qtype-65" })
            Need(options.Count(v => v.StartsWith(q + "=", StringComparison.OrdinalIgnoreCase)) == 1 &&
                options.Contains(q + "=true"), "DNS 类型过滤不完整");
    }

    static IReadOnlyList<Difference> Preview(JsonObject before, JsonObject after)
    {
        var result = new List<Difference>();
        foreach (var field in new[]{"mode","find-process-mode","geodata-mode","ipv6","dns.enable","dns.ipv6","dns.enhanced-mode",
            "dns.fake-ip-range","dns.respect-rules","tun.enable","tun.stack","tun.strict-route","tun.auto-route",
            "tun.auto-detect-interface","sniffer.enable"})
        {
            string? Value(JsonObject config)
            {
                JsonNode? value = config;
                foreach (var key in field.Split('.')) value = (value as JsonObject)?[key];
                if (value is not JsonValue) return null;
                return value.ToString() switch
                {
                    "true" or "false" or "rule" or "global" or "direct" or "off" or "mixed" or "system" or
                    "strict" or "always" or "fake-ip" or "redir-host" or "198.18.0.1/16" => value.ToString(),
                    _ => "其他"
                };
            }
            var current = Value(before); var target = Value(after)!;
            result.Add(new(field, current == null ? "待核实" : current == target ? "一致" : "预计变更", current, target));
        }
        foreach (var key in new[] { "rules", "proxy-groups", "nameserver-policy", "dns-hijack", "fake-ip-filter" })
        {
            var section = key switch { "dns-hijack" => "tun", "nameserver-policy" or "fake-ip-filter" => "dns", _ => null };
            var a = (section == null ? before : before[section] as JsonObject)?[key];
            var b = (section == null ? after : after.Obj(section))[key]!;
            string? Summary(JsonNode? x) => x switch { JsonArray arr => $"{arr.Count} 项", JsonObject obj => $"{obj.Count} 项", _ => null };
            result.Add(new(key, Summary(a) == null ? "待核实" : a!.ToJsonString() == b.ToJsonString() ? "一致" : "预计变更", Summary(a), Summary(b)!));
        }
        return result.AsReadOnly();
    }

    public static Candidate Generate(Request request)
    {
        try
        {
            var fingerprint = Digest(request);
            var profile = Topology.Resolve(request);
            var source = profile.Source.Copy();
            foreach (string key in PassThrough)
                if (request.Effective.ContainsKey(key)) source[key] = request.Effective[key]?.DeepClone();
            var audit = new List<string>();
            var data = Networks.Build(request, profile, audit);
            var wrapper = Wrap(request.PreviousScript, data, profile.Node);
            var result = Run(wrapper, source);
            // An existing enhancement may change JS globals. Check the resulting policy in a fresh interpreter.
            if (!string.IsNullOrWhiteSpace(request.PreviousScript))
            {
                var replay = Run(Wrap("", data, profile.Node), result);
                Need(JsonNode.DeepEquals(result, replay) &&
                    result.Obj("dns").Obj("nameserver-policy").ToJsonString() == replay.Obj("dns").Obj("nameserver-policy").ToJsonString(),
                    "原增强脚本干扰配置策略");
            }
            if (request.RefreshBypass)
            {
                foreach (var key in new[] { "unified-delay", "external-controller-cors" })
                    if (request.Effective.ContainsKey(key)) result[key] = request.Effective[key]?.DeepClone();
                if (request.Effective.Obj("tun")["mtu"] is { } mtu) result.Obj("tun")["mtu"] = mtu.DeepClone();
            }
            Validate(result, profile, data);
            var yaml = YamlCodec.Dump(result);
            Need(JsonNode.DeepEquals(result, YamlCodec.Load(yaml)), "YAML 往返语义不一致");
            Need(fingerprint == Digest(request), "生成期间输入已变化");
            return new(yaml, wrapper, result, profile, fingerprint, audit.ToArray(), Preview(request.Effective, result));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            if (e is InvalidDataException && e.TargetSite?.DeclaringType == typeof(Model)) throw;
            throw new InvalidDataException("配置生成失败，已隐藏原始输入");
        }
    }

    // Compare against an independent regeneration, including DNS key order. No filesystem or live controller.
    public static bool Matches(Request request, Candidate candidate)
    {
        var baseline = Generate(request);
        return baseline.Fingerprint == candidate.Fingerprint && baseline.Wrapper == candidate.Wrapper &&
            baseline.Yaml == candidate.Yaml && baseline.Document.ToJsonString() == candidate.Document.ToJsonString() &&
            baseline.Profile.Node == candidate.Profile.Node && baseline.Profile.RegionHint == candidate.Profile.RegionHint &&
            baseline.Profile.Source.ToJsonString() == candidate.Profile.Source.ToJsonString();
    }
}

public interface ICandidateCheck
{
    bool HasGeoSite { get; }
    bool HasGeoIp { get; }
    Task<bool> VerifyAsync(string yaml, CancellationToken stop);
}

public sealed class Preparation
{
    private readonly TimeProvider time;
    private readonly long started;
    private readonly string fingerprint;
    private readonly Guid operation;
    private int used;
    public Preparation(Guid id, Request input, TimeProvider? clock = null)
    {
        Need(id != Guid.Empty);
        operation = id;
        fingerprint = Digest(input);
        time = clock ?? TimeProvider.System;
        started = time.GetTimestamp();
    }
    public bool NeedsPreviewRefresh => time.GetElapsedTime(started) > TimeSpan.FromSeconds(30);
    public async Task<Candidate> Consume(Guid id, Request input, ICandidateCheck check, CancellationToken stop = default)
    {
        Need(id == operation && Interlocked.Exchange(ref used, 1) == 0, "准备记录不属于本操作或已使用");
        void Verify()
        {
            stop.ThrowIfCancellationRequested();
            Need(time.GetElapsedTime(started) < TimeSpan.FromMinutes(15) && fingerprint == Digest(input), "准备已过期或输入已变化");
            Need(check.HasGeoSite && check.HasGeoIp, "缺少规则库");
        }
        Verify();
        var candidate = Compiler.Generate(input);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        Need(await Task.Run(() => check.VerifyAsync(candidate.Yaml, deadline.Token), deadline.Token).WaitAsync(deadline.Token), "候选被拒绝");
        Verify();
        return candidate;
    }
}
