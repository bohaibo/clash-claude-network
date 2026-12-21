using System.Text;
using System.Text.Json.Nodes;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;
using static NetworkManager.Core.Integration.Check;

namespace NetworkManager.Core.Integration;

public sealed record ClientPatch(Dictionary<string, byte[]> Targets, JsonObject Journal, string Uid, string Revision)
{
    public override string ToString() => "[private publication]";
}
public sealed class ClientImage
{
    readonly Dictionary<string, byte[]> image;
    readonly JsonObject index;
    readonly Dictionary<string, JsonObject> items;
    public string Revision { get; }
    public string Current => index.Str("current");
    public JsonObject Effective => Yaml("clash-verge.yaml");
    public string Text(string key) => Files.Text(image[Files.Relative(key)]);
    JsonObject Yaml(string file) => YamlCodec.Load(Text(file));
    static string PathOf(JsonObject item)
    {
        string name = Files.Relative(item.Str("file"));
        That(!name.Contains('/'));
        return "profiles/" + name;
    }
    public ClientImage(IReadOnlyDictionary<string, byte[]> files)
    {
        image = files.ToDictionary(x => Files.Relative(x.Key), x => x.Value.ToArray(), Files.Names);
        Revision = Digest(image.OrderBy(p => p.Key, StringComparer.Ordinal).Select(pair => new { pair.Key, Hash = Files.Hash(pair.Value) }));
        index = Yaml("profiles.yaml");
        items = index.Rows("items").ToDictionary(i => i.Str("uid"));
        That(items.Count > 0 && !items.ContainsKey("") && items.ContainsKey(Current));
        foreach (var key in new[] { "config.yaml", "clash-verge.yaml", "verge.yaml" }) _ = Yaml(key);
    }
    public Subscription[] Sources(Selection? choice = null, bool listing = false)
    {
        var ids = new[] { choice?.Front, choice?.Exit }.OfType<Pick>().Select(p => p.Subscription).ToArray();
        bool all = choice == null || ids.Contains(null);
        if (!all)
            foreach (var id in ids)
                That(items.TryGetValue(id!, out var item) && item.Str("type") == "remote" && image.ContainsKey(PathOf(item)), "指定订阅不存在");
        return items.Values.Where(i => i.Str("type") == "remote" && (all || ids.Contains(i.Str("uid"))) && image.ContainsKey(PathOf(i)))
            .Select(i => Source(i, listing)).ToArray();
    }
    Subscription Source(JsonObject i, bool listing)
    {
        Quota? quota = null;
        var e = i.Obj("extra");
        if (ulong.TryParse(e["upload"]?.ToString(), out var u) && ulong.TryParse(e["download"]?.ToString(), out var d) &&
            ulong.TryParse(e["total"]?.ToString(), out var t) && long.TryParse(e["expire"]?.ToString(), out var exp))
            quota = new(u, d, t, exp);
        try { return new Subscription(i.Str("uid"), i.Str("name"), YamlCodec.Subscription(Text(PathOf(i))), quota); }
        catch (InvalidDataException) when (listing)
        {
            return new Subscription(i.Str("uid"), i.Str("name") + "（无法读取）", new JsonObject(), null);
        }
    }

    public bool Linked(Maintenance.Link link)
    {
        if (!items.TryGetValue(link.Uid, out var item) || !items.TryGetValue(link.Script, out var script) ||
            item.Obj("option").Str("script") != link.Script || item.Str("file") != link.SourceFile ||
            script.Str("type") != "script" || script.Str("file") != link.ScriptFile ||
            !image.ContainsKey(PathOf(item)) || !image.ContainsKey(PathOf(script)) ||
            items.Values.Count(x => x.Obj("option").Str("script") == link.Script) != 1) return false;
        try
        {
            var wrapper = ClientMerge.Wrapper(Previous(link.Uid), _ => { });
            if (wrapper.Node != link.Node || wrapper.Suffix) return false;
            return link.Choice.Name == "" ? item.Str("type") == "remote" && link.Choice.Exit?.Node == link.Node :
                item.Str("type") == "local" && item.Str("name") == link.Node && link.Choice.Name == link.Node &&
                Yaml(PathOf(item)).Obj("x-portable-chain").Str("name") == link.Node;
        }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException or System.Text.Json.JsonException) { return false; }
    }
    public string Previous(string uid)
    {
        if (!items.TryGetValue(uid, out var item)) return "";
        string script = item.Obj("option").Str("script");
        if (script == "") return "";
        That(items.TryGetValue(script, out var entry) && entry.Str("type") == "script", "找不到原增强脚本");
        return Text(PathOf(entry!));
    }

    public ClientPatch Stage(string uid, Request input, Candidate candidate, JsonObject prior, Guid operation)
    {
        Files.Leaf(uid);
        That(operation != Guid.Empty && Compiler.Matches(input, candidate) && Previous(uid) == input.PreviousScript);
        var selected = Sources(input.Choice);
        That(JsonNode.DeepEquals(input.Effective, Effective) &&
            Digest(input.Sources) == Digest(input.Sources.Length == selected.Length ? selected : Sources()));
        var next = index.Copy();
        var list = next["items"]!.AsArray();
        var item = next.Rows("items").SingleOrDefault(x => x.Str("uid") == uid);
        var writes = new Dictionary<string, byte[]>(Files.Names);
        void Write(string key, string value) => writes.Add(key, Encoding.UTF8.GetBytes(value));
        void Vacant(string name) => That(!image.ContainsKey("profiles/" + name) &&
            !items.Values.Any(i => Files.Names.Equals(i.Str("file"), name)), "目标已存在");
        if (!candidate.Profile.Managed)
        {
            That(item?.Str("type") == "remote" && JsonNode.DeepEquals(YamlCodec.Subscription(Text(PathOf(item))), candidate.Profile.Source));
            That(input.Choice.Exit?.Subscription is not { } sub || sub == uid || sub == item!.Str("name"));
        }
        else
        {
            var name = candidate.Profile.Node;
            That(!next.Rows("items").Any(x => x.Str("uid") != uid && x.Str("name") == name));
            if (item == null)
            {
                Vacant(uid + ".yaml");
                item = new JsonObject { ["uid"] = uid, ["file"] = uid + ".yaml", ["type"] = "local" };
                list.Add(item);
            }
            else That(item.Str("type") == "local" && Yaml(PathOf(item)).Obj("x-portable-chain").Str("name") == item.Str("name")
                && prior.Obj("subscriptions").ContainsKey(uid));
            item["name"] = name;
            if (candidate.Profile.Traffic is { } usage)
            {
                var q = usage.Counters;
                item["extra"] = new JsonObject { ["upload"] = q.Upload, ["download"] = q.Download, ["total"] = q.Total, ["expire"] = q.Expiry };
            }
            else item.Remove("extra");
            Write(PathOf(item), YamlCodec.Dump(candidate.Profile.Source));
        }
        That(item != null);
        var journal = prior.Copy();
        journal["subscriptions"] ??= new JsonObject();
        var records = journal.Obj("subscriptions");
        var options = item!.Obj("option");
        string old = options.Str("script");
        records[uid] ??= new JsonObject
        {
            ["had_option"] = item["option"] != null,
            ["had_script"] = options.ContainsKey("script"),
            ["script"] = options["script"]?.DeepClone(),
            ["applied_scripts"] = new JsonArray()
        };
        var applied = records[uid]!["applied_scripts"]!.AsArray();
        string script, file;
        if (old.StartsWith("PortableClaude", StringComparison.Ordinal) && input.PreviousScript.Contains(ClientMerge.Marker) &&
            !items.Values.Any(i => i.Str("uid") != uid && i.Obj("option").Str("script") == old) &&
            items.Values.Count(i => Files.Names.Equals(i.Str("file"), items[old].Str("file"))) == 1)
        {
            script = old;
            file = PathOf(items[old]);
        }
        else
        {
            script = "PortableClaude" + operation.ToString("N")[..12];
            That(!items.ContainsKey(script) && uid != script);
            Vacant(script + ".js");
            file = "profiles/" + script + ".js";
            list.Add(new JsonObject
            {
                ["uid"] = script,
                ["type"] = "script",
                ["file"] = script + ".js",
                ["desc"] = "Portable Claude network enhancement",
                ["updated"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            });
        }
        if (!applied.Any(v => v!.ToString() == script)) applied.Add(script);
        item["option"] ??= new JsonObject();
        item["option"]!["script"] = script;
        next["current"] = uid;
        var verge = Yaml("verge.yaml");
        verge["enable_tun_mode"] = true; verge["enable_system_proxy"] = false; verge["enable_dns_settings"] = false;
        var config = Yaml("config.yaml");
        config["mode"] = "rule"; config["ipv6"] = false; config["tun"] = candidate.Document["tun"]!.DeepClone();
        Write(file, candidate.Wrapper);
        Write("verge.yaml", YamlCodec.Dump(verge));
        Write("config.yaml", YamlCodec.Dump(config));
        Write("clash-verge.yaml", candidate.Yaml);
        Write("profiles.yaml", YamlCodec.Dump(next));
        return new(writes, journal, uid, Revision);
    }
}

public static class Confirmation
{
    public static void Verify(Candidate expected, JsonObject config, JsonObject proxies, JsonObject rules)
    {
        That(config.Str("mode") == "rule" && config.Str("find-process-mode") == "strict" &&
            config.Obj("tun")["enable"]?.GetValue<bool>() == true, "活动配置不一致");
        var map = proxies.Obj("proxies");
        var node = expected.Profile.Node;
        var group = map.Obj(Group);
        That(group.Str("now") == node && group.Strings("all").SequenceEqual([node]) && map[node] is JsonObject);
        var source = expected.Profile.Source;
        var chosen = source.Rows("proxies").Single(x => x.Str("name") == node);
        That(map.Obj(node).Str("dialer-proxy") == chosen.Str("dialer-proxy"));
        if (expected.Profile.Managed)
        {
            if (source.Obj("x-portable-chain").ContainsKey("static_exit")) That(map.Obj(node)["udp"]?.GetValue<bool>() == false);
            if (chosen.Str("dialer-proxy") == "") That(!map.ContainsKey(Front));
            else
            {
                That(map[Front] is JsonObject && map.Obj(Front).Str("dialer-proxy") == "");
                var auto = source.Rows("proxy-groups").SingleOrDefault(x => x.Str("name") == Front);
                if (auto != null)
                {
                    var members = auto.Strings("proxies");
                    var live = map.Obj(Front);
                    var eligible = live.Strings("all");
                    That(eligible.Length > 0 && eligible.Distinct().Count() == eligible.Length && eligible.All(members.Contains)
                        && eligible.Contains(live.Str("now")) && live.Str("emptyFallback") == "REJECT" &&
                        live.Str("testUrl") == auto.Str("url") && !Used(live["fixed"]) &&
                        live.Str("type").Equals(auto.Str("type").Replace("-", ""), StringComparison.OrdinalIgnoreCase));
                    That(eligible.All(m => map[m] is JsonObject && map.Obj(m).Str("dialer-proxy") == ""));
                }
            }
        }
        var values = rules.Rows("rules").ToArray();
        var wanted = expected.Document.Strings("rules");
        That(values.Length == wanted.Length);
        static string Kind(string text) => text.Replace("-", "").ToUpperInvariant().Replace("IPCIDR6", "IPCIDR");
        for (int i = 0; i < wanted.Length; i++)
        {
            var parts = wanted[i].Split(',');
            var row = values[i];
            That(Kind(row.Str("type")) == Kind(parts[0]));
            string target = parts[0] switch { "MATCH" => parts[1], "AND" => parts[^1], _ => parts[2] };
            That(row.Str("proxy") == target);
            if (parts[0] == "AND") That(row.Str("payload") == wanted[i][4..^7]);
            else if (parts[0] != "MATCH") That(row.Str("payload").Equals(parts[1], StringComparison.OrdinalIgnoreCase));
        }
    }
    public static async Task ReadBack(Controller client, Candidate expected, CancellationToken stop)
    {
        Verify(expected, (await client.Send(Call.Config, stop))!, (await client.Send(Call.Proxies, stop))!,
            (await client.Send(Call.Rules, stop))!);
    }
}
