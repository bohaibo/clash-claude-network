using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Configuration;

internal static class Networks
{
    static readonly string[] Default = ["127.0.0.0/8", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "169.254.0.0/16", "100.64.0.0/10"];
    static readonly IPNetwork[] Local = "0.0.0.0/8 10.0.0.0/8 100.64.0.0/10 127.0.0.0/8 169.254.0.0/16 172.16.0.0/12 192.168.0.0/16 224.0.0.0/4 255.255.255.255/32 ::/127 fc00::/7 fe80::/10 ff00::/8".Split().Select(s => IPNetwork.Parse(s)).ToArray();
    static readonly IPNetwork[] Reverse = Local.Concat("192.0.2.0/24 198.51.100.0/24 203.0.113.0/24 2001:db8::/32".Split().Select(s => IPNetwork.Parse(s))).ToArray();
    static readonly IPNetwork Fake = IPNetwork.Parse("198.18.0.0/15");
    static readonly string[] Secure = Policy.Strings("claude").Concat(Policy.Strings("extraSuffix")).Concat(Policy.Strings("extraExact"))
        .Concat(["servd-anthropic-website.b-cdn.net", "challenges.cloudflare.com"]).ToArray();
    static readonly IPNetwork[] Protected = Policy.Strings("claudeIpv4").Select(s => IPNetwork.Parse(s)).ToArray();
    static readonly string[] LocalNames = Model.Catalog.Strings("local").Concat(Policy.Strings("legacyLan").Where(v => v.StartsWith("DOMAIN,") || v.StartsWith("DOMAIN-SUFFIX,")).Select(v => v.Split(',')[1])).ToArray();
    static readonly HashSet<string> Tlds = Model.Catalog.Strings("tlds").ToHashSet();
    static readonly HashSet<string> Blocked = Model.Catalog.Strings("blocked").Concat(Policy.Strings("claudeProcesses")).ToHashSet(StringComparer.OrdinalIgnoreCase);
    internal static bool IsBlockedProcess(string process) => Blocked.Contains(process.Trim());
    static readonly Regex DomainPattern = new(@"\A[a-z0-9_](?:[a-z0-9_-]{0,61}[a-z0-9_])?\z", RegexOptions.CultureInvariant);

    static bool Within(IPNetwork a, IPNetwork b) => a.BaseAddress.AddressFamily == b.BaseAddress.AddressFamily && a.PrefixLength >= b.PrefixLength && b.Contains(a.BaseAddress);
    static bool Overlap(IPNetwork a, IPNetwork b) => Within(a, b) || Within(b, a);
    public static bool Public(string s)
    {
        if (!IPAddress.TryParse(s, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork || ip.ToString() != s) return false;
        if (s is "192.0.0.9" or "192.0.0.10") return true;
        return !Reverse.Any(p => p.Contains(ip)) && !Fake.Contains(ip) && !IPNetwork.Parse("240.0.0.0/4").Contains(ip)
            && !IPNetwork.Parse("192.0.0.0/24").Contains(ip) && !IPNetwork.Parse("192.88.99.0/24").Contains(ip);
    }
    internal static IPNetwork Net(string s, bool strict = false)
    {
        var fields = s.Split('/');
        var okAddr = IPAddress.TryParse(fields[0], out var address);
        Need(okAddr && !fields[0].Contains('%') && fields.Length <= 2
            && (address!.AddressFamily != AddressFamily.InterNetwork || fields[0] == address.ToString()), "IPv4 或 CIDR 格式无效");
        var bytes = address!.GetAddressBytes();
        int prefix = bytes.Length * 8;
        if (fields.Length == 2)
        {
            var okPrefix = int.TryParse(fields[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out prefix);
            Need(okPrefix, "IPv4 或 CIDR 格式无效");
        }
        Need(prefix > 0 && prefix <= bytes.Length * 8, "禁止全网段或无效前缀");
        for (int i = prefix; i < bytes.Length * 8; i++) bytes[i / 8] &= (byte)~(128 >> (i % 8));
        var net = new IPNetwork(new IPAddress(bytes), prefix);
        Need(!strict || address.Equals(net.BaseAddress));
        return net;
    }
    static bool OverlapsProtected(string host, bool suffix) => Secure.Any(s => host == s || host.EndsWith("." + s, StringComparison.Ordinal) ||
        suffix && s.EndsWith("." + host, StringComparison.Ordinal));
    internal static string Domain(string value, bool local)
    {
        var host = (value.StartsWith("+.", StringComparison.Ordinal) || local && value.StartsWith("*.", StringComparison.Ordinal)
            ? value[2..] : value).ToLowerInvariant();
        if (local) host = host.TrimEnd('.');
        Need(host.Length <= 253 && host.Split('.').All(s => DomainPattern.IsMatch(s)));
        if (!local) Need(host.Contains('.') || Tlds.Contains(host), "未审核的顶级域");
        else
        {
            Need(!OverlapsProtected(host, true), "局域网域名与保护规则冲突");
            if (!LocalNames.Any(s => host == s || host.EndsWith("." + s, StringComparison.Ordinal)))
            {
                IPNetwork zone;
                if (host.EndsWith(".in-addr.arpa", StringComparison.Ordinal))
                {
                    var a = host[..^13].Split('.').Reverse().ToArray();
                    Need(a.Length is >= 1 and <= 4);
                    zone = Net(string.Join('.', a.Concat(Enumerable.Repeat("0", 4 - a.Length))) + "/" + a.Length * 8);
                }
                else
                {
                    Need(host.EndsWith(".ip6.arpa", StringComparison.Ordinal), "未审核的局域网域名");
                    var a = host[..^9].Split('.');
                    Need(a.Length is >= 1 and <= 32 && a.All(x => x.Length == 1 && Uri.IsHexDigit(x[0])));
                    zone = new IPNetwork(new IPAddress(Convert.FromHexString(string.Concat(a.Reverse()).PadRight(32, '0'))), a.Length * 4);
                }
                Need(Reverse.Any(r => Within(zone, r)));
            }
        }
        return value.ToLowerInvariant();
    }

    internal static bool Provider(string name) => Regex.IsMatch(name, "private|localarea|lancidr|lan$", RegexOptions.IgnoreCase);
    internal static bool LocalRule(string[] p)
    {
        if (p.Length is not (3 or 4) || p[2] != "DIRECT" || (p.Length == 4 && p[3] != "no-resolve")) return false;
        if (p[0] is "IP-CIDR" or "IP-CIDR6")
        {
            var n = Net(p[1]);
            Need((p[0] == "IP-CIDR") == (n.BaseAddress.AddressFamily == AddressFamily.InterNetwork));
            return Local.Any(b => Within(n, b));
        }
        if (p[0] is not ("DOMAIN" or "DOMAIN-SUFFIX") || !Regex.IsMatch(p[1], @"(^localhost$|(^|\.)(lan|local|internal)$)")) return false;
        Domain(p[1], true);
        return true;
    }
    static IEnumerable<string> Narrow(string input, List<string> audit)
    {
        var net = Net(input);
        var result = Local.Where(l => Overlap(l, net)).Select(l => Within(net, l) ? net : l).Distinct().ToArray();
        if (result.Length != 1 || !result[0].Equals(net)) audit.Add("non-lan-cidr");
        return result.Select(n => n.ToString());
    }
    static JsonObject Freeze(JsonObject provider, Request request, List<string> audit)
    {
        var behavior = provider.Str("behavior");
        Need(behavior is "ipcidr" or "domain" or "classical");
        string[] payload;
        if (provider["payload"] != null) payload = provider.Strings("payload");
        else
        {
            var key = provider.Str("path");
            Need(!Path.IsPathRooted(key) && !key.Replace('\\', '/').Split('/').Contains(".."));
            var found = request.Cache?.GetValueOrDefault(key);
            Need(found != null, "缺少已审核的局域网缓存");
            payload = found!;
        }
        var items = new List<string>();
        foreach (var v in payload)
        {
            var p = v.Split(',');
            if (behavior == "domain") { Domain(v, true); items.Add(v); }
            else if (behavior == "ipcidr") items.AddRange(Narrow(v, audit));
            else if (p[0] is "IP-CIDR" or "IP-CIDR6")
            {
                Need(p.Length == 2 || p.Length == 3 && p[2] == "no-resolve");
                Need((p[0] == "IP-CIDR6") == p[1].Contains(':'));
                items.AddRange(Narrow(p[1], audit).Select(n => p[0] + "," + n + (p.Length == 3 ? ",no-resolve" : "")));
            }
            else
            {
                Need(p[0] is "DOMAIN" or "DOMAIN-SUFFIX" && p.Length == 2);
                Domain(p[1], true); items.Add(v);
            }
        }
        return new JsonObject { ["type"] = "inline", ["behavior"] = behavior, ["payload"] = ArrayOf(items.Distinct()) };
    }

    internal static JsonObject? Temporary(Direct[] input)
    {
        Need(input.Length <= 30 && input.All(g => Regex.IsMatch(g.Id, @"\A[a-z0-9][a-z0-9_-]{0,47}\z")) &&
            input.Select(g => g.Id).Distinct().Count() == input.Length);
        var rules = new List<string>(); var names = new List<string>();
        foreach (var g in input.Where(x => x.Enabled))
        {
            Need(g.Ips.Length <= 50 && g.Domains.Length <= 50 && g.Processes.Length <= 30);
            foreach (var ip in g.Ips.Select(s => s.Trim()))
            {
                var n = Net(ip);
                Need(n.BaseAddress.AddressFamily == AddressFamily.InterNetwork && n.PrefixLength >= 16 && !Overlap(n, Fake) &&
                    !Overlap(n, Local[0]) && !n.BaseAddress.Equals(IPAddress.Broadcast) && !Protected.Any(b => Overlap(b, n)), "不允许直连该网段");
                rules.Add($"IP-CIDR,{n},DIRECT,no-resolve");
            }
            foreach (var domain in g.Domains)
            {
                string d = domain.Trim().TrimEnd('.').ToLowerInvariant();
                bool suffix = d.StartsWith("+.") || d.StartsWith("*.") || d.StartsWith('.');
                string host = suffix ? d[(d.IndexOf('.') + 1)..] : d;
                Need(host.Contains('.') && !host.Contains('_') && !host.Contains('+') && !IPAddress.TryParse(host, out _)
                    && !OverlapsProtected(host, suffix), "直连域名冲突");
                Domain(host, false);
                names.Add((suffix ? "+." : "") + host);
                rules.Add((suffix ? "DOMAIN-SUFFIX," : "DOMAIN,") + host + ",DIRECT");
            }
            foreach (var process in g.Processes.Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                Need(!Blocked.Contains(process) && Regex.IsMatch(process, @"\A[A-Za-z0-9][A-Za-z0-9._ -]{0,120}\.exe\z", RegexOptions.IgnoreCase));
                rules.Add("PROCESS-NAME," + process + ",DIRECT");
            }
        }
        if (rules.Count == 0) return null;
        var unique = rules.Distinct().ToArray();
        Need(unique.Length <= 200);
        var temp = new JsonObject { ["groups"] = ArrayOf(input.Where(g => g.Enabled).Select(g => g.Id)), ["rules"] = ArrayOf(unique) };
        foreach (string k in new[] { "fakeIpFilter", "dnsPolicyDomains", "skipSniffDomains" }) temp[k] = ArrayOf(names.Distinct());
        return temp;
    }

    public static JsonObject Build(Request request, Resolved resolved, List<string> audit)
    {
        var data = Policy.Copy();
        var r = request.Rules;
        Need(r.Domains.Length > 0 && r.Ips.Length > 0 && r.Lan.Length > 0 && r.Private.Length > 0, "规则来源不完整");
        data["domains"] = ArrayOf(r.Domains.Select(v => Domain(v, false)).Distinct());
        data["privateDomains"] = ArrayOf(r.Private.Select(v => Domain(v, true)).Distinct());
        data["ips"] = ArrayOf(r.Ips.Select(v => { var n = Net(v, true); Need(!Overlap(n, Fake)); return n.ToString(); }).Distinct());
        data["lanSourceCidrs"] = ArrayOf(r.Lan);
        data["lanCidrs"] = ArrayOf(r.Lan.SelectMany(v => Narrow(v, audit)).Distinct());
        var source = resolved.Source;
        var lan = Default.Select(s => "IP-CIDR," + s + ",DIRECT,no-resolve").ToList();
        var overrides = new JsonObject();
        foreach (var rule in source.Strings("rules"))
        {
            var p = rule.Split(',');
            if (LocalRule(p)) lan.Add(rule);
        }
        var selected = source.Rows("proxies").Single(x => x.Str("name") == resolved.Node);
        var chain = source.Obj("x-portable-chain");
        if (resolved.Managed)
        {
            var pin = new JsonObject { ["node"] = resolved.Node, ["front"] = chain["direct"]?.GetValue<bool>() == true ? null : Front };
            if (chain.ContainsKey("front_group")) pin["frontGroup"] = source.Rows("proxy-groups").Single(g => g.Str("name") == Front).Copy();
            if (chain.ContainsKey("static_exit")) pin["staticExit"] = new JsonObject
            {
                ["server"] = selected.Str("server"),
                ["port"] = selected["port"]!.DeepClone(),
                ["type"] = selected.Str("type"),
                ["tls"] = selected["tls"]?.GetValue<bool>() ?? false
            };
            data["chainPin"] = pin;
            data["chainNodeDns"] = source.Obj("dns").Obj("proxy-server-nameserver-policy").Copy();
        }
        if (!chain.ContainsKey("static_exit") && !Used(selected["dialer-proxy"]) &&
            IPAddress.TryParse(selected.Str("server"), out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
        {
            Need(!Protected.Any(n => n.Contains(ip)) && !Fake.Contains(ip), "节点地址不能覆盖保护或假地址范围");
            lan.Insert(0, $"IP-CIDR,{ip}/32,DIRECT,no-resolve");
        }
        foreach (var rule in source.Strings("rules"))
        {
            var p = rule.Split(',');
            if (p.Length < 3 || p[0] != "RULE-SET" || p[2] != "DIRECT" || !Provider(p[1])) continue;
            Need((p.Length == 3 || p.Length == 4 && p[3] == "no-resolve") && !p[1].StartsWith("strict-") && p[1] != "__proto__");
            overrides[p[1]] = Freeze(source.Obj("rule-providers").Obj(p[1]), request, audit);
            lan.Add(rule);
        }
        data["lan"] = ArrayOf(lan.Distinct());
        data["lanProviderOverrides"] = overrides;
        if (Temporary(request.Bypass ?? []) is { } temp) data["tempDirect"] = temp;
        return data;
    }
}
