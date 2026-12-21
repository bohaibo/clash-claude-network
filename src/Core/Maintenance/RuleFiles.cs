using NetworkManager.Core.Integration;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Maintenance;

public record Link(string Uid, string Script, string ScriptFile, string SourceFile, Selection Choice, string Node)
{
    public override string ToString() => "[registered profile]";
}
public record RuleContext(Link[] Links, Direct[] Bypass, Dictionary<string, string[]> Cache);
// The Windows adapter is deliberately not reachable from the preview launcher.
public interface IRuleFiles
{
    Dictionary<string, byte[]> ClientFiles();
    RuleContext Context();
    Request WithCache(Request input)=>input;
    void ReplaceClient(string path, byte[]? expected, byte[]? value);
    void Check(string yaml);
    void ReloadAndConfirm(Candidate expected);
}
internal sealed class WindowsRuleFiles(WindowsTarget target, Func<RuleContext> context) : IRuleFiles
{
    public Dictionary<string, byte[]> ClientFiles() => target.Read();
    public RuleContext Context() => context();
    public Request WithCache(Request input)=>target.WithCache(input);
    public void ReplaceClient(string path, byte[]? expected, byte[]? value) => target.Replace(path, expected, value);
    public void Check(string yaml)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        Need(target.HasGeoIp && target.HasGeoSite && target.VerifyAsync(yaml, deadline.Token).GetAwaiter().GetResult());
    }
    public void ReloadAndConfirm(Candidate expected)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        target.Reload(expected.Yaml, deadline.Token).GetAwaiter().GetResult();
        target.Confirm(expected, deadline.Token).GetAwaiter().GetResult();
    }
}

public sealed class RuleFiles(string root, IRuleFiles host) : IRuleTarget
{
    readonly Dictionary<string, string> paths = new();
    readonly Dictionary<string, Candidate> candidates = new();
    readonly Dictionary<string, byte[]> logical = new();
    JsonObject index = new(), plan = new();
    string At(string key) => Files.Child(root, key);
    static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);
    static string Profile(string name) => "profiles/" + Files.Leaf(name);
    public Inventory Capture()
    {
        var data = host.ClientFiles();
        var image = new ClientImage(data);
        var context = host.Context();
        if (Files.Exists(At(BypassService.Key))) context = context with { Bypass = new BypassService(root).Load().Rules };
        index = YamlCodec.Load(image.Text("profiles.yaml"));
        plan = Files.Read(At("plan.json"));
        var items = index.Rows("items").ToDictionary(i => i.Str("uid"));
        var origins = Read("applied.json") is { } bytes ? JsonSerializer.Deserialize<Origin[]>(bytes)! : [];
        Need(image.Current == plan.Str("subscription_uid") && plan["locally_verified"]?.GetValue<bool>() == true);
        paths.Clear(); logical.Clear();
        var list = new List<ProfileInput>();
        foreach (var link in context.Links)
        {
            var id = Files.Leaf(link.Uid);
            if (!items.TryGetValue(id, out var item) || item.Obj("option").Str("script") != link.Script ||
                !items.TryGetValue(link.Script, out var script) || script.Str("file") != link.ScriptFile ||
                item.Str("file") != link.SourceFile) continue;
            Need(items.Values.Count(i => i.Obj("option").Str("script") == link.Script) == 1 &&
                 items.Values.Count(i => Files.Names.Equals(i.Str("file"), link.ScriptFile)) == 1);
            var text = image.Previous(id);
            JsonObject payload = new();
            var wrapper = ClientMerge.Wrapper(text, e => payload = JsonNode.Parse(e.GetRawText())!.AsObject());
            Need(Policy.All(pair => JsonNode.DeepEquals(pair.Value, payload[pair.Key])), "保护策略变化，需重新配置");
            Need(wrapper.Node == link.Node && !wrapper.Suffix && (id != image.Current || link.Node == plan.Str("node")));
            var lists = new Lists(payload.Strings("domains"), payload.Strings("ips"), payload.Strings("privateDomains"),
                payload.Strings(payload.ContainsKey("lanSourceCidrs") ? "lanSourceCidrs" : "lanCidrs"));
            var request = host.WithCache(new Request(link.Choice, image.Sources(link.Choice), lists, image.Effective, text, context.Bypass, context.Cache, true));
            var resolved = Topology.Resolve(request);
            Need(resolved.Node == link.Node);
            paths.Add(id + ".js", Profile(link.ScriptFile));
            logical.Add(id + ".js", data[Profile(link.ScriptFile)]);
            if (resolved.Managed)
            {
                Need(item.Str("type") == "local" && items.Values.Count(i => Files.Names.Equals(i.Str("file"), link.SourceFile)) == 1);
                var previous = YamlCodec.Load(image.Text(Profile(link.SourceFile)));
                Need(previous.Obj("x-portable-chain").Str("name") == link.Node);
                logical.Add(id + ".source", JsonSerializer.SerializeToUtf8Bytes(previous));
                paths.Add(id + ".source", Profile(link.SourceFile));
            }
            else Need(item.Str("type") == "remote" && JsonNode.DeepEquals(resolved.Source, YamlCodec.Subscription(image.Text(Profile(link.SourceFile)))));
            if (id == image.Current)
            {
                logical.Add(id + ".yaml", data["clash-verge.yaml"]);
                paths.Add(id + ".yaml", "clash-verge.yaml");
            }
            string generator = plan.Obj("rule_generators").Str(id);
            logical.Add(id + ".version", Bytes(generator));
            var prior = plan.Obj("rule_origins")[id]?.Deserialize<Origin[]>() ?? (id == image.Current ? origins : []);
            list.Add(new(id, request, new(lists, prior), generator));
        }
        return new(image.Current, Digest(new { image.Revision, context, plan, origins, caches=list.Select(p=>p.Request.Cache) }), list.ToArray());
    }
    public void Validate(string id, Candidate candidate)
    {
        host.Check(candidate.Yaml);
        candidates[id] = candidate;
    }
    public Dictionary<string, byte[]?> Translate(Dictionary<string, byte[]?> writes)
    {
        var mapped = new Dictionary<string, byte[]?>(Files.Names);
        var next = index.Copy(); var updated = plan.Copy();
        updated["rule_generators"] ??= new JsonObject();
        updated["rule_origins"] ??= new JsonObject();
        var metadata = writes.GetValueOrDefault("applied.json") ?? Read("applied.json");
        if (metadata != null) foreach (var uid in index.Rows("items").Select(r => r.Str("uid")).Where(uid => paths.ContainsKey(uid + ".js")))
            updated.Obj("rule_origins")[uid] = JsonNode.Parse(metadata);
        foreach (var (key, value) in writes)
        {
            if (key == "applied.json") { mapped.Add(key, value); continue; }
            var id = key[..key.LastIndexOf('.')];
            var candidate = candidates[id];
            switch (Path.GetExtension(key))
            {
                case ".version": updated.Obj("rule_generators")[id] = Files.Text(value!); break;
                case ".traffic":
                    if (!candidate.Profile.Managed) break;
                    var row = next.Rows("items").Single(i => i.Str("uid") == id);
                    if (candidate.Profile.Traffic is { Counters: var q })
                        row["extra"] = new JsonObject { ["upload"] = q.Upload, ["download"] = q.Download, ["total"] = q.Total, ["expire"] = q.Expiry };
                    else row.Remove("extra");
                    break;
                case ".source": mapped.Add("client/" + paths[key], Bytes(YamlCodec.Dump(candidate.Profile.Source))); break;
                default: mapped.Add("client/" + paths[key], value); break;
            }
        }
        if (!JsonNode.DeepEquals(next, index)) mapped.Add("client/profiles.yaml", Bytes(YamlCodec.Dump(next)));
        if (!JsonNode.DeepEquals(plan, updated) || mapped.Keys.Any(k => k.StartsWith("client/") && k != "client/profiles.yaml"))
        {
            updated["input_sha256"] = candidates[index.Str("current")].Fingerprint;
            updated["rules_updated_at"] = DateTimeOffset.UtcNow.ToString("O");
            mapped.Add("plan.json", JsonSerializer.SerializeToUtf8Bytes(updated));
        }
        return mapped;
    }
    static string Checked(string key)
    {
        Need(key.StartsWith("client/", StringComparison.Ordinal));
        string path = Files.Relative(key[7..]);
        Need(path is "profiles.yaml" or "clash-verge.yaml" ||
            path.StartsWith("profiles/") && !path[9..].Contains('/') && Path.GetExtension(path) is ".js" or ".yaml" or ".yml");
        return path;
    }
    public byte[]? Read(string key)
    {
        if (logical.TryGetValue(key, out var value)) return value;
        if (key is "plan.json" or "applied.json" or BypassService.Key or BypassService.RetryKey) return Files.Exists(At(key)) ? File.ReadAllBytes(At(key)) : null;
        if (key.EndsWith(".traffic"))
        {
            var id = key[..^8];
            var p = candidates[id].Profile;
            if (p.Managed)
            {
                var item = index.Rows("items").Single(i => i.Str("uid") == id);
                var q = p.Traffic?.Counters;
                var old = item.Obj("extra");
                if (q == null ? item.ContainsKey("extra") : old["upload"]?.ToString() != q.Upload.ToString() ||
                    old["download"]?.ToString() != q.Download.ToString() || old["total"]?.ToString() != q.Total.ToString() ||
                    old["expire"]?.ToString() != q.Expiry.ToString()) return null;
            }
            return JsonSerializer.SerializeToUtf8Bytes(p.Traffic);
        }
        return host.ClientFiles()[Checked(key)];
    }
    public void Replace(string key, byte[]? expected, byte[]? value)
    {
        if (key is not ("plan.json" or "applied.json" or BypassService.Key or BypassService.RetryKey)) { host.ReplaceClient(Checked(key), expected, value); return; }
        Need(Digest(Read(key)) == Digest(expected));
        if (value == null) File.Delete(At(key)); else Files.Atomic(At(key), value, expected != null);
    }
    public void Verify(bool reload)
    {
        if (!reload) return;
        var image = new ClientImage(host.ClientFiles());
        string yaml = image.Text("clash-verge.yaml");
        var current = Files.Read(At("plan.json"));
        Need(image.Current == current.Str("subscription_uid"));
        var node = current.Str("node");
        var script = image.Previous(image.Current);
        Need(ClientMerge.Wrapper(script).Node == node);
        var doc = image.Effective;
        var link = host.Context().Links.Single(l => l.Uid == image.Current);
        Need(link.Node == node);
        var source = YamlCodec.Subscription(image.Text(Profile(link.SourceFile)));
        host.ReloadAndConfirm(new(yaml, script, doc, new(source, node, current.Str("region"), null,
            source.ContainsKey("x-portable-chain")), "", [], []));
    }
}
