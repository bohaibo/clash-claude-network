using static NetworkManager.Core.Maintenance.GistLink;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Regex = System.Text.RegularExpressions.Regex;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Maintenance;

public static class Mobile
{
    // Regenerate without private groups. Never attempt to infer private rules from their position.
    public static JsonObject Profile(Request input)
    {
        var c = Compiler.Generate(input with { Bypass = [], RefreshBypass = true });
        var doc = c.Document;
        var proxies = doc.Rows("proxies").ToDictionary(p => p.Str("name"));
        var groups = doc.Rows("proxy-groups").ToDictionary(g => g.Str("name"));
        var nodes = new JsonArray(); var usedGroups = new JsonArray();
        var seen = new HashSet<string>(); var stack = new HashSet<string>();
        void Visit(string name)
        {
            Need(stack.Add(name) && stack.Count <= 4 && proxies.ContainsKey(name) != groups.ContainsKey(name));
            if (seen.Add(name))
            {
                if (proxies.TryGetValue(name, out var proxy))
                {
                    Need(NodeValid(proxy) && proxy.Str("type") is not ("direct" or "reject" or "pass" or "dns"));
                    if (Used(proxy["dialer-proxy"])) Visit(proxy.Str("dialer-proxy"));
                    nodes.Add(proxy.Copy());
                }
                else
                {
                    var group = groups[name];
                    GroupCheck(group);
                    foreach (string member in group.Strings("proxies")) Visit(member);
                    usedGroups.Add(group.Copy());
                }
            }
            stack.Remove(name);
        }
        Need(doc.Str("mode") == "rule" && groups[Group].Str("type") == "select" &&
            groups[Group].Strings("proxies").SequenceEqual([c.Profile.Node]));
        Visit(Group);
        var providers = new JsonObject();
        var rules = doc.Strings("rules").Where(r => !r.StartsWith("PROCESS-NAME,") &&
            !r.StartsWith("AND,((NETWORK,udp),(PROCESS-NAME,")).ToArray();
        foreach (var line in rules)
        {
            var f = line.Split(',');
            if (f[0] == "RULE-SET")
            {
                var p = doc.Obj("rule-providers").Obj(f[1]);
                Need(p.Str("type") == "inline" && p["payload"] is JsonArray);
                providers[f[1]] = new JsonObject { ["type"] = "inline", ["behavior"] = p.Str("behavior"), ["payload"] = p["payload"]!.DeepClone() };
            }
        }
        Need(Array.IndexOf(rules, "GEOSITE,geolocation-!cn," + Group) is int i && i >= 0 &&
            Array.IndexOf(rules, "RULE-SET,strict-cn-domain,DIRECT") > i);
        var dns = doc.Obj("dns").Copy();
        dns.Remove("listen");
        return new()
        {
            ["mode"] = "rule",
            ["ipv6"] = false,
            ["allow-lan"] = false,
            ["geodata-mode"] = true,
            ["dns"] = dns,
            ["proxies"] = nodes,
            ["proxy-groups"] = usedGroups,
            ["rule-providers"] = providers,
            ["rules"] = ArrayOf(rules)
        };
    }
    static void GroupCheck(JsonObject g)
    {
        Need(g.Strings("proxies").Length > 0 && g.Str("empty-fallback") is "" or "REJECT" &&
            !new[] { "use", "include-all", "include-all-proxies", "include-all-providers", "dialer-proxy" }.Any(k => Used(g[k])));
    }
    public static string Export(Request input)
    {
        string region = Topology.Resolve(input).RegionHint;
        var text = "# ccn-region: " + region + "\n" + YamlCodec.Dump(Profile(input));
        Need(Encoding.UTF8.GetByteCount(text) <= 4_000_000);
        return text;
    }
    public static Selection Import(byte[] bytes)
    {
        Need(bytes.Length is > 0 and <= 4_000_000);
        var text = Files.Text(bytes);
        var doc = YamlCodec.Load(text);
        Need(doc.Str("mode") == "rule" && !new[] { "proxy-providers", "listeners", "tunnels" }.Any(k => Used(doc[k])));
        var nodes = doc.Rows("proxies").ToDictionary(n => n.Str("name"));
        var groups = doc.Rows("proxy-groups").ToDictionary(g => g.Str("name"));
        Need(!nodes.Keys.Intersect(groups.Keys).Any());
        foreach (var g in groups.Values) GroupCheck(g);
        Need(groups[Group].Str("type") == "select");
        var name = groups[Group].Strings("proxies").Single();
        Need(!Reserved.Contains(name) && Clean(name));
        var exit = nodes[name].Copy();
        var front = new JsonArray(); JsonObject? auto = null;
        if (exit.ContainsKey("dialer-proxy"))
        {
            var key = exit.Str("dialer-proxy");
            Need(key != name && key != Group);
            if (nodes.TryGetValue(key, out var n))
            {
                var copy = n.Copy(); copy["name"] = Front;
                front.Add(copy);
            }
            else
            {
                auto = groups[key].Copy(); auto["name"] = Front;
                foreach (string member in auto.Strings("proxies"))
                {
                    Need(member != name && !Reserved.Contains(member));
                    front.Add(nodes[member].Copy());
                }
            }
            exit["dialer-proxy"] = Front;
        }
        Need(nodes.Count == front.Count + 1 && groups.Count == (auto == null ? 1 : 2), "固定路径外还有其他节点或代理组");
        var rules = doc.Strings("rules");
        Need(rules.Length >= 2 && rules[^1] == "MATCH," + Group && rules.Count(r => r.StartsWith("MATCH,")) == 1);
        bool guard = rules[^2] == "NETWORK,udp,REJECT";
        int guards = 0;
        for (int i = 0; i < rules.Length - 1; i++)
        {
            var fields = rules[i].Split(',');
            if (!guard || fields.Length < 3 || fields[2] != Group) continue;
            var condition = string.Join(',', fields.Take(2).Concat(fields.Skip(3)));
            Need(i > 0 && rules[i - 1] == "AND,((NETWORK,udp),(" + condition + ")),REJECT");
            guards++;
        }
        Need(guards == rules.Count(r => r.StartsWith("AND,")) && (!guard || guards > 0) &&
            rules.Count(r => r.StartsWith("NETWORK,")) == (guard ? 1 : 0), "UDP 保护不完整");
        var dns = new JsonObject();
        foreach (var node in front.Count == 0 ? new[] { exit } : front.Select(n => n!.AsObject()))
        {
            string server = node.Str("server");
            if (doc.Obj("dns").Obj("proxy-server-nameserver-policy")[server] is { } value)
                dns[server] = value.DeepClone();
        }
        var spec = new JsonObject { ["exit_node"] = exit, ["front_nodes"] = front, ["front_group"] = auto, ["node_dns"] = dns };
        if (guard) spec["static_exit"] = new JsonObject { ["protocol"] = exit.Str("type"), ["ip"] = exit.Str("server"), ["port"] = exit["port"]!.DeepClone() };
        string? region = Regions.Infer(name);
        foreach (string line in text.Split('\n').Select(s => s.Trim()).Where(s => s != "").TakeWhile(s => s.StartsWith('#')))
        {
            var m = Regex.Match(line, @"^#\s*ccn-region:\s*([A-Za-z]{2})$");
            if (m.Success && Regions.Resolve(m.Groups[1].Value)["known"]!.GetValue<bool>())
            { region = m.Groups[1].Value.ToUpperInvariant(); break; }
        }
        var choice = new Selection(name[..Math.Min(100, name.Length)].Trim(), Imported: spec, Region: region);
        _ = Topology.Resolve(new(choice, [], new([], [], [], []), new()));
        return choice;
    }
}

public record ImportSummary(string Token, string Name, string? Region, int Added, int Updated, int Enabled);
public sealed class ImportQueue(string root, TimeProvider clock)
{
    readonly Dictionary<string, (long Time, string Hash)> staged = new();
    record Data(string Link, Selection Choice, PrivateGroup[] Groups, string Revision);
    string PathFor(string token)
    {
        Need(Regex.IsMatch(token, @"\A[a-f0-9]{32}\z"));
        return Files.Child(root, "gist-imports/" + token + ".json");
    }
    public async Task<ImportSummary> Fetch(Downloads http, GistLink link, PrivateGroup[] local, string? password = null,
        bool switches = false, CancellationToken stop = default, bool includePlainDirect = false)
    {
        string revision = Digest(local);
        var choice = Mobile.Import(await http.Gist(link, Android, stop));
        PrivateGroup[] remote = [];
        if (password != null)
            remote = PrivateSync.Open(Files.Text(await http.Gist(link, Private, stop)), password);
        else if (includePlainDirect)
        {
            try { remote = PrivateSync.ParsePlain(Files.Text(await http.Gist(link, GistLink.Direct, stop))); }
            catch (Exception e) when (e is System.Net.Http.HttpRequestException or IOException or InvalidDataException) { remote = []; }
        }
        var merged = remote.Length == 0 ? local : PrivateSync.Merge(local, remote, password != null ? switches : true);
        return StageInternal(link.Page, choice, local, remote, merged, revision);
    }
    public ImportSummary StageLocal(byte[] bytes, PrivateGroup[] local, bool switches = true)
    {
        string revision = Digest(local);
        var (choice, remote) = ShareBundle.Import(bytes);
        var merged = remote.Length == 0 ? local : PrivateSync.Merge(local, remote, switches);
        return StageInternal("", choice, local, remote, merged, revision);
    }
    ImportSummary StageInternal(string linkPage, Selection choice, PrivateGroup[] local, PrivateGroup[] remote, PrivateGroup[] merged, string revision)
    {
        string token = Guid.NewGuid().ToString("N");
        var folder = Directory.CreateDirectory(Files.Child(root, "gist-imports"));
        lock (staged)
        {
            foreach (var file in folder.EnumerateFiles("*.json"))
            {
                string id = Path.GetFileNameWithoutExtension(file.Name);
                if (!Regex.IsMatch(id, @"\A[a-f0-9]{32}\z") || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                if (staged.TryGetValue(id, out var old) ? clock.GetElapsedTime(old.Time) < TimeSpan.FromSeconds(1800)
                    : clock.GetUtcNow() - file.LastWriteTimeUtc < TimeSpan.FromSeconds(1800)) continue;
                staged.Remove(id);
                File.Delete(PathFor(id));
            }
        }
        Need(revision == Digest(local));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Data(linkPage, choice, merged, revision));
        Files.Atomic(PathFor(token), bytes, false);
        lock (staged) staged.Add(token, (clock.GetTimestamp(), Files.Hash(bytes)));
        int added = merged.Length - local.Length;
        return new(token, choice.Name, choice.Region, added, Math.Max(0, remote.Length - added), merged.Count(g => g.Enabled));
    }
    public void Cancel(string token)
    {
        lock (staged) if (staged.Remove(token)) File.Delete(PathFor(token));
    }
    Data Read(string token, PrivateGroup[] current, (long Time, string Hash) entry)
    {
        var bytes = File.ReadAllBytes(PathFor(token));
        Need(clock.GetElapsedTime(entry.Time) < TimeSpan.FromSeconds(1800) && Files.Hash(bytes) == entry.Hash);
        var data = JsonSerializer.Deserialize<Data>(bytes)!;
        Need(Digest(current) == data.Revision);
        return data;
    }
    public Selection Preview(string token, PrivateGroup[] current)
    {
        lock (staged)
        {
            Need(staged.TryGetValue(token, out var entry));
            return Read(token, current, entry).Choice;
        }
    }
    public void Consume(string token, PrivateGroup[] current, Action<Selection, PrivateGroup[], GistLink> apply)
        => ConsumeOptional(token, current, (choice, groups, link) => apply(choice, groups, link ?? throw new InvalidDataException()));
    public void ConsumeOptional(string token, PrivateGroup[] current, Action<Selection, PrivateGroup[], GistLink?> apply)
    {
        (long Time, string Hash) entry;
        lock (staged) Need(staged.Remove(token, out entry));
        string path = PathFor(token);
        try
        {
            var data = Read(token, current, entry);
            apply(data.Choice, data.Groups, string.IsNullOrEmpty(data.Link) ? null : new GistLink(data.Link));
        }
        finally { File.Delete(path); }
    }
}
