using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Configuration;

public static class Topology
{
    static readonly HashSet<string> Types = new("ss ssr vmess vless trojan socks5 http snell hysteria hysteria2 tuic wireguard ssh anytls".Split());
    static readonly Regex InfoNodePattern = new(
        @"剩余流量|已用流量|总流量|流量重置|距离下次重置|下次重置|套餐到期|到期时间|过期时间|有效期|距离到期|最新官网|最新网址|永久官网|官网[:：\s]|发布页|防失联|电报群|交流群|通知群|官方群|客服|工单|\b(?:expire|expired|remaining\s+traffic|reset\s+in)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    public static bool IsSubscriptionInfoNode(string name) => InfoNodePattern.IsMatch(name);
    public static string[] SelectableNodes(IEnumerable<string> names)
    {
        var all = names.Where(n => !string.IsNullOrWhiteSpace(n)).ToArray();
        var filtered = all.Where(n => !IsSubscriptionInfoNode(n)).ToArray();
        return filtered.Length > 0 ? filtered : all;
    }
    const string Flags = "disable-qtype-64=true&disable-qtype-65=true";

    internal static JsonObject StaticNode(Endpoint endpoint)
    {
        var (scheme, address, port, user, password) = endpoint;
        Need(scheme is "socks5" or "http" or "https", "仅支持 SOCKS5、HTTP 和 HTTPS");
        Need(Networks.Public(address), "请填写公网 IPv4 地址，不能使用内网或保留地址");
        Need(port is >= 1 and <= 65535, "端口应在 1–65535 之间");
        Need((user.Length == 0) == (password.Length == 0), "代理账号和密码需同时填写或同时留空");
        Need(scheme == "socks5" || !user.Contains(':'), "HTTP 和 HTTPS 代理账号不能包含冒号");
        var utf8 = new UTF8Encoding(false, true);
        foreach (var value in new[] { user, password })
        {
            Need(!value.Any(char.IsControl), "代理账号和密码不能包含控制字符");
            try { Need(utf8.GetByteCount(value) <= 255, "代理账号和密码各自不能超过 255 个 UTF-8 字节"); }
            catch (EncoderFallbackException) { Need(false, "代理认证字段含有无效字符"); throw; }
        }
        var node = new JsonObject { ["type"] = scheme == "socks5" ? "socks5" : "http", ["server"] = address, ["port"] = port };
        if (scheme == "socks5") node["udp"] = false;
        if (scheme == "https") node["tls"] = true;
        if (user.Length > 0) { node["username"] = user; node["password"] = password; }
        return node;
    }

    static bool TryResolver(string value, out string normalized)
    {
        normalized = "";
        var split = value.Split('#', 2);
        if (!Clean(value, 2048) || !Uri.TryCreate(split[0], UriKind.Absolute, out var uri)
            || uri.Scheme is not ("https" or "tls") || uri.Host.Length == 0 || uri.UserInfo.Length > 0 || value.Contains(' '))
            return false;
        var options = split.Length == 1 ? [] : split[1].Split('&').Where(s => s.Contains('=') &&
            s.Split('=')[0].ToLowerInvariant() is not ("disable-qtype-64" or "disable-qtype-65")).ToArray();
        normalized = split[0] + "#DIRECT&" + string.Join('&', options.Append(Flags));
        return true;
    }

    static string Resolver(string value)
    {
        Need(TryResolver(value, out var normalized), "首跳解析器无效");
        return normalized;
    }

    static JsonObject AutoGroup(JsonObject group, List<JsonObject> members)
    {
        Need(group.Str("type") is "url-test" or "fallback" && group["interval"]?.GetValue<int>() > 0 &&
            Regex.IsMatch(group.Str("url"), @"\Ahttps?://(cp\.cloudflare\.com|www\.gstatic\.com)/generate_204\z") &&
            group.Str("empty-fallback") is "" or "REJECT" &&
            !new[] { "use", "include-all", "include-all-proxies", "include-all-providers", "dialer-proxy" }.Any(k => Used(group[k])), "自动前置组参数无效");
        Need(members.Count > 0 && members.All(n => NodeValid(n) && Types.Contains(n.Str("type")) &&
            !Reserved.Contains(n.Str("name")) && !Used(n["dialer-proxy"])));
        var copy = new JsonObject();
        foreach (var key in "type url interval lazy timeout max-failed-times expected-status filter exclude-filter exclude-type tolerance disable-udp".Split())
            if (group.ContainsKey(key)) copy[key] = group[key]?.DeepClone();
        copy["name"] = Front;
        copy["hidden"] = true;
        copy["empty-fallback"] = "REJECT";
        copy["proxies"] = ArrayOf(members.Select(n => n.Str("name")));
        return copy;
    }

    static (Subscription Sub, JsonObject Entry) Select(Request input, Pick p)
    {
        Need(Clean(p.Node) && !Reserved.Contains(p.Node) && (p.Subscription == null || Clean(p.Subscription, 160)));
        var matches = input.Sources.Where(s => p.Subscription == null || s.Id == p.Subscription || s.Name == p.Subscription)
            .SelectMany(s => s.Profile.Rows(p.Automatic ? "proxy-groups" : "proxies")
                .Where(n => n.Str("name") == p.Node).Select(n => (sub: s, node: n))).ToArray();
        Need(matches.Length == 1, "节点或前置组缺失或重名，请明确指定订阅");
        var (sub, node) = matches.Single();
        Need(!sub.Profile.Rows(p.Automatic ? "proxies" : "proxy-groups").Any(n => n.Str("name") == p.Node), "节点与组名称冲突");
        if (!p.Automatic) Need(NodeValid(node) && !Used(node["dialer-proxy"]), "拒绝嵌套或无效节点");
        return (sub, node.Copy());
    }

    public static Usage? Traffic(params Subscription[] subscriptions)
    {
        if (subscriptions.Length == 0 || subscriptions.Any(s => s.Traffic is not { } q || q.Total == 0 ||
            q.Upload > ulong.MaxValue - q.Download || q.Expiry is < 0 or > 253402300799)) return null;
        static ulong Left(Quota q) => q.Total - Math.Min(q.Total, q.Upload + q.Download);
        var limiting = subscriptions.MinBy(s => Left(s.Traffic!))!;
        var quota = limiting.Traffic!;
        var expiry = subscriptions.Select(s => s.Traffic!.Expiry).Where(t => t > 0).DefaultIfEmpty().Min();
        return new(limiting.Id, quota with { Expiry = expiry }, Left(quota), subscriptions.Length > 1 && subscriptions[0].Id == subscriptions[1].Id);
    }

    // Accept only the detached, validated topology shape. Remote DNS/rules outside it never enter the candidate.
    static Endpoint? Import(JsonObject spec, out JsonObject exit, out List<JsonObject> front, out JsonObject? group, out JsonObject dns)
    {
        exit = spec["exit_node"]!.AsObject().Copy();
        front = spec.Rows("front_nodes").Select(p => p.Copy()).ToList();
        group = null;
        dns = new();
        Need(front.Append(exit).All(n => NodeValid(n) && Types.Contains(n.Str("type"))), "导入节点不完整");
        Need(front.All(n => !Used(n["dialer-proxy"])) && (front.Count == 0 ? !Used(exit["dialer-proxy"]) : exit.Str("dialer-proxy") == Front));
        if (spec["front_group"] is JsonObject auto)
        {
            Need(auto.Str("name") == Front);
            var map = front.ToDictionary(n => n.Str("name"));
            var names = auto.Strings("proxies");
            Need(names.Length == map.Count && names.Distinct().Count() == names.Length && names.All(map.ContainsKey));
            group = AutoGroup(auto, names.Select(n => map[n]).ToList());
        }
        else if (front.Count > 0) Need(front.Count == 1 && front[0].Str("name") == Front);
        foreach (var (host, list) in spec.Obj("node_dns"))
        {
            Need((front.Count == 0 ? exit.Str("server") == host : front.Any(p => p.Str("server") == host))
                && !IPAddress.TryParse(host, out _));
            var resolvers = list is JsonArray a ? a.Select(v => v!.GetValue<string>()).ToArray() : [list!.GetValue<string>()];
            Need(resolvers.Length > 0);
            dns[host] = ArrayOf(resolvers.Select(Resolver));
        }
        if (spec["static_exit"] == null) return null;
        var endpoint = new Endpoint(exit.Str("type") == "http" && exit["tls"]?.GetValue<bool>() == true ? "https" : exit.Str("type"),
            exit.Str("server"), exit["port"]!.GetValue<int>(), exit.Str("username"), exit.Str("password"));
        var expected = StaticNode(endpoint);
        var metadata = spec["static_exit"]!.AsObject();
        Need(metadata.Str("ip") == endpoint.Address && metadata["port"]!.GetValue<int>() == endpoint.Port &&
            (metadata.Str("protocol") == endpoint.Protocol || endpoint.Protocol == "https" && metadata.Str("protocol") == "http"),
            "导入静态出口声明与实际节点不符");
        var raw = exit.Copy();
        raw.Remove("name"); raw.Remove("dialer-proxy");
        if (raw["tls"]?.GetValue<bool>() == false) raw.Remove("tls");
        Need(JsonNode.DeepEquals(raw, expected), "导入静态节点参数不一致");
        return endpoint;
    }

    public static Resolved Resolve(Request input)
    {
        var c = input.Choice;
        Need(input.Sources.Select(x => x.Id).Distinct().Count() == input.Sources.Length);
        Need(c.Exit?.Automatic != true);
        string Region(string label)
        {
            var code = c.Region?.Trim().ToUpperInvariant() ?? Regions.Infer(label) ?? "SG";
            _ = Regions.Resolve(code);
            return code;
        }
        if (c.Imported == null && c.Front == null && c.Static == null)
        {
            Need(c.Exit != null);
            var (source, chosen) = Select(input, c.Exit!);
            Need(!source.Profile.ContainsKey("x-portable-chain"), "不接受订阅伪造的托管标记");
            return new(source.Profile.Copy(), chosen.Str("name"), Region(chosen.Str("name")), Traffic(source), false);
        }
        Need(Clean(c.Name, 100) && !Reserved.Contains(c.Name), "配置名称无效");
        var endpoint = c.Static;
        JsonObject exit;
        var front = new List<JsonObject>();
        JsonObject? group = null;
        JsonObject dns = new();
        var info = new JsonObject { ["name"] = c.Name };
        var sources = new List<Subscription>();
        Subscription? tail = null;
        JsonObject original = new();
        if (c.Imported is { } spec)
        {
            Need(c.Exit == null && c.Front == null && endpoint == null);
            endpoint = Import(spec, out exit, out front, out group, out dns);
            info["gist_import"] = true;
            var type = (endpoint != null ? "static_" : "") + (front.Count == 0 ? (endpoint == null ? "single" : "direct") : group == null ? "chain" : "chain_auto");
            Need(spec.Str("topology") == "" || spec.Str("topology") == type, "导入拓扑不符");
            info["topology"] = type;
            if (front.Count != 0) info["front_node"] = spec.Str("front_label") is { Length: > 0 } label ? label : Front;
        }
        else
        {
            Need((c.Exit == null) != (endpoint == null));
            if (endpoint != null) exit = StaticNode(endpoint);
            else
            {
                (tail, exit) = Select(input, c.Exit!);
                info["exit_subscription"] = tail.Id; info["exit_node"] = c.Exit!.Node;
            }
            if (c.Front is { } pick)
            {
                var (sub, entry) = Select(input, pick);
                sources.Add(sub);
                info["front_subscription"] = sub.Id; info["front_node"] = pick.Node;
                original = (tail ?? sub).Profile;
                if (pick.Automatic)
                {
                    var nodes = sub.Profile.Rows("proxies").ToDictionary(n => n.Str("name"));
                    var names = entry.Strings("proxies");
                    Need(names.Length == names.Distinct().Count() && names.All(nodes.ContainsKey));
                    var members = names.Select(n => nodes[n]).ToList();
                    _ = AutoGroup(entry, members);
                    front = members.Where(n => tail?.Id != sub.Id || n.Str("name") != c.Exit?.Node).Select(n => n.Copy()).ToList();
                    var filteredFront = front.Where(n => !IsSubscriptionInfoNode(n.Str("name"))).ToList();
                    if (filteredFront.Count > 0) front = filteredFront;
                    group = AutoGroup(entry, front);
                }
                else
                {
                    Need(tail?.Id != sub.Id || pick.Node != c.Exit?.Node, "两跳不能使用同一节点");
                    entry["name"] = Front;
                    front.Add(entry);
                }
                var hosts = front.Select(n => n.Str("server")).Where(h => !IPAddress.TryParse(h, out _)).Distinct().Order(StringComparer.Ordinal);
                var rawResolvers = sub.Profile.Obj("dns").Strings("proxy-server-nameserver");
                if (rawResolvers.Length > 0)
                {
                    var valid = new List<string>();
                    foreach (var item in rawResolvers)
                        if (TryResolver(item, out var normalized)) valid.Add(normalized);
                    if (valid.Count == 0)
                    {
                        valid.Add("https://223.5.5.5/dns-query#DIRECT&" + Flags);
                        valid.Add("https://223.6.6.6/dns-query#DIRECT&" + Flags);
                    }
                    foreach (var host in hosts) dns[host] = ArrayOf(valid);
                }
                exit["dialer-proxy"] = Front;
            }
            if (tail != null) sources.Add(tail);
        }
        Need(front.All(n => n.Str("name") != c.Name));
        if (front.Count == 0) info["direct"] = true;
        if (group != null) info["front_group"] = true;
        if (endpoint != null) info["static_exit"] = new JsonObject { ["protocol"] = endpoint.Protocol, ["ip"] = endpoint.Address, ["port"] = endpoint.Port };
        var hint = Region(exit.Str("name"));
        exit["name"] = c.Name;
        var providers = new JsonObject();
        var lan = new JsonArray();
        foreach (var rule in original.Strings("rules"))
        {
            var p = rule.Split(',');
            if (p.Length < 3 || p[2] != "DIRECT") continue;
            if (p[0] == "RULE-SET" && Networks.Provider(p[1])) providers[p[1]] = original.Obj("rule-providers")[p[1]]!.DeepClone();
            else if (!Networks.LocalRule(p)) continue;
            lan.Add(rule);
        }
        if (endpoint != null) lan.Add("NETWORK,udp,REJECT");
        lan.Add("MATCH," + LocalGroup);
        var nodesOut = new JsonArray(exit);
        foreach (var n in front) nodesOut.Add(n);
        var groups = new JsonArray(new JsonObject { ["name"] = LocalGroup, ["type"] = "select", ["proxies"] = new JsonArray(c.Name) });
        if (group != null) groups.Add(group);
        var managed = new JsonObject
        {
            ["mode"] = "rule",
            ["ipv6"] = false,
            ["proxies"] = nodesOut,
            ["proxy-groups"] = groups,
            ["proxy-providers"] = new JsonObject(),
            ["rule-providers"] = providers,
            ["rules"] = lan,
            ["dns"] = new JsonObject
            {
                ["enable"] = true,
                ["ipv6"] = false,
                ["enhanced-mode"] = "fake-ip",
                ["default-nameserver"] = new JsonArray("223.5.5.5"),
                ["proxy-server-nameserver"] = new JsonArray("https://223.5.5.5/dns-query#DIRECT&" + Flags),
                ["proxy-server-nameserver-policy"] = dns,
                ["nameserver"] = new JsonArray("https://1.1.1.1/dns-query#" + LocalGroup + "&" + Flags)
            },
            ["x-portable-chain"] = info
        };
        return new(managed, c.Name, hint, Traffic(sources.ToArray()), true);
    }
}
