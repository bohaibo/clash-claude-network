using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;
using static NetworkManager.Core.Recovery.Files;
using Map = YamlDotNet.RepresentationModel.YamlMappingNode;
using Seq = YamlDotNet.RepresentationModel.YamlSequenceNode;
using ScalarNode = YamlDotNet.RepresentationModel.YamlScalarNode;

namespace NetworkManager.Core.Recovery;

public sealed record RestoreTargets(Dictionary<string,byte[]> Writes, List<string> Remove,
    string? Active, string? ProjectNode, string PreviousRuntime, bool Rebuild);

public static class ClientMerge
{
    public const string Marker = "// PORTABLE-CLAUDE-NETWORK-V1";
    public const string Group = "Claude-Overseas-Pinned";
    private const string Start = ";(()=>{ const before=main; const data=";
    private const string Call = "; main=function(config){return secureMain(before(config),data,";
    private const string End = ");};})();";

    internal static (string Clean, bool Suffix, string Node) Wrapper(string text, Action<JsonElement>? inspect = null)
    {
        int marker = text.IndexOf(Marker,StringComparison.Ordinal);
        Require(marker>=0 && text.LastIndexOf(Marker,StringComparison.Ordinal)==marker);
        int start = text.IndexOf(Start,marker,StringComparison.Ordinal);
        Require(start>=0);
        byte[] tail = Encoding.UTF8.GetBytes(text[(start+Start.Length)..]);
        int cursor = 0;
        JsonElement Next()
        {
            var reader = new Utf8JsonReader(tail.AsSpan(cursor));
            using var doc = JsonDocument.ParseValue(ref reader);
            cursor += checked((int)reader.BytesConsumed);
            return doc.RootElement.Clone();
        }
        void Expect(string literal)
        {
            Require(tail.AsSpan(cursor).StartsWith(Encoding.UTF8.GetBytes(literal)),"Invalid script wrapper");
            cursor+=literal.Length;
        }
        var payload=Next();
        Require(payload.ValueKind==JsonValueKind.Object);
        inspect?.Invoke(payload);
        Expect(Call);
        string node=Next().GetString() ?? throw new InvalidDataException();
        Expect(",");
        Require(Next().GetString()==Group && !string.IsNullOrWhiteSpace(node));
        Expect(End);
        string suffix=Encoding.UTF8.GetString(tail,cursor,tail.Length-cursor);
        return (text[..marker]+suffix,!string.IsNullOrWhiteSpace(suffix),node);
    }

    // Representation nodes only. Do not instantiate CLR types from YAML tags.
    private static Map Parse(byte[] bytes)
    {
        var text=Text(bytes);
        var parser=new Parser(new StringReader(text));
        var depth=0;
        while (parser.MoveNext())
        {
            if (parser.Current is MappingStart or SequenceStart) Require(++depth<=96);
            if (parser.Current is MappingEnd or SequenceEnd) depth--;
            if (parser.Current is NodeEvent n) Require(n.Tag.IsEmpty || n.Tag.ToString().StartsWith("tag:yaml.org,2002:",StringComparison.Ordinal));
        }
        var stream=new YamlStream();
        stream.Load(new StringReader(text));
        Require(stream.Documents.Count==1 && stream.Documents[0].RootNode is Map);
        var root=(Map)stream.Documents[0].RootNode;
        var stack=new HashSet<YamlNode>(ReferenceEqualityComparer.Instance);
        int budget=2_000_000;
        void Traverse(YamlNode n,int level)
        {
            Require(level<100 && --budget>0 && stack.Add(n),"Invalid YAML graph");
            if (n is Map m)
                foreach (var (k,v) in m.Children) { Require(k is ScalarNode); Traverse(v,level+1); }
            if (n is Seq a) foreach (var v in a.Children) Traverse(v,level+1);
            stack.Remove(n);
        }
        Traverse(root,0);
        return root;
    }

    private static byte[] Encode(Map value)
    {
        using var writer=new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        // Keep source anchors. Auto-generated random anchors make identical previews differ.
        new YamlStream(new YamlDocument(value)).Save(writer,false);
        return Encoding.UTF8.GetBytes(writer.ToString());
    }

    private static YamlNode? Get(this Map m,string key) => m.Children.TryGetValue(key,out var value) ? value : null;
    private static string? Value(this Map m,string key)
    {
        if (m.Get(key) is not {} node) return null;
        if (node is not ScalarNode scalar) throw new InvalidDataException();
        return scalar.Style==ScalarStyle.Plain && scalar.Value is "null" or "~" or "" ? null : scalar.Value;
    }
    private static string Required(this Map m,string key) => m.Value(key) is {Length:>0} s ? s : throw new InvalidDataException();
    private static Map Object(this Map m,string key) => m.Get(key) switch
    {
        Map map => map, null => new Map(), ScalarNode when m.Value(key)==null=>new Map(), _=>throw new InvalidDataException()
    };
    private static Seq Array(this Map m,string key) => m.Get(key) switch
    {
        Seq seq=>seq,null=>new Seq(),_=>throw new InvalidDataException()
    };
    private static Dictionary<string,Map> Index(Map profile)
        => profile.Array("items").Children.Cast<Map>().ToDictionary(x=>x.Required("uid"),StringComparer.Ordinal);
    private static string Source(Map row) => "profiles/"+Relative(row.Required("file"));
    private static string? Script(Map row) => row.Object("option").Value("script");

    public static RestoreTargets Plan(Verified point,IReadOnlyDictionary<string,byte[]> now,
        IReadOnlySet<string>? generated=null,bool removeManagedChains=true)
    {
        var profiles=Parse(now["profiles.yaml"]);
        var current=Index(profiles);
        var savedProfiles=Parse(point.Client["profiles.yaml"]);
        var old=Index(savedProfiles);
        var active=profiles.Value("current");
        if (active!=null) _=Parse(now[Source(current[active])]);
        var writes=new Dictionary<string,byte[]>(Names);
        var owned=new Dictionary<string,string>();
        var retained=new Dictionary<string,string>();
        var journal=point.Records.TryGetValue("client-changes.json",out var changes)
            ? Json(changes)["subscriptions"]!.AsObject() : new JsonObject();
        bool InSnapshot(string uid)
        {
            return old.TryGetValue(uid,out var saved) && saved.Value("type")=="script"
                && saved.Value("file")!=null && point.Client.TryGetValue(Source(saved),out var bytes)
                && Text(bytes).Contains(Marker,StringComparison.Ordinal);
        }
        foreach (var (uid,item) in current)
        {
            if (item.Value("type")!="script" || item.Value("file")==null) continue;
            var path=Source(item);
            if (!now.TryGetValue(path,out var bytes)) continue;
            var text=Text(bytes);
            if (!text.Contains(Marker,StringComparison.Ordinal)) continue;
            var wrapper=Wrapper(text);
            if (InSnapshot(uid) && Source(old[uid])==path)
                retained.Add(uid,wrapper.Node);
            else if (!wrapper.Suffix && (uid.StartsWith("PortableClaude",StringComparison.Ordinal) || generated?.Contains(path)==true))
                owned.Add(uid,path);
            else writes.Add(path,Encoding.UTF8.GetBytes(wrapper.Clean));
        }
        foreach (var (uid,item) in current)
        {
            var script=Script(item);
            if (script==null || !owned.ContainsKey(script)) continue;
            var options=item.Object("option");
            bool keepOption=true;
            bool had;
            string? previous;
            if (journal[uid] is JsonObject saved && saved["applied_scripts"]!.AsArray().Any(n=>n!.GetValue<string>()==script))
            {
                had=saved["had_script"]!.GetValue<bool>();
                keepOption=saved["had_option"]!.GetValue<bool>();
                previous=saved["script"]?.GetValue<string>();
            }
            else
            {
                var prior=old.GetValueOrDefault(uid)?.Object("option");
                previous=prior?.Value("script");
                had=prior?.Get("script")!=null && (previous==null || !owned.ContainsKey(previous));
            }
            if (had)
            {
                Require(previous==null || (current.ContainsKey(previous) && !owned.ContainsKey(previous)),"Missing previous script");
                options.Children["script"]=previous==null ? new ScalarNode("null"){Style=ScalarStyle.Plain}
                    : new ScalarNode(previous){Style=ScalarStyle.DoubleQuoted};
            }
            else options.Children.Remove("script");
            if (!keepOption && options.Children.Count==0) item.Children.Remove("option");
        }

        // Remove post-snapshot tool-generated managed chain profiles and restore the active subscription cleanly.
        var managedChains=new Dictionary<string,string>(StringComparer.Ordinal);
        if (removeManagedChains)
            foreach (var (uid,item) in current)
            {
                if (owned.ContainsKey(uid) || old.ContainsKey(uid)) continue;
                if (item.Value("type")!="local" || item.Value("file")==null || Script(item)!=null) continue;
                var path=Source(item);
                if (!uid.StartsWith("ManagedChain",StringComparison.Ordinal) && generated?.Contains(path)!=true) continue;
                if (!now.TryGetValue(path,out var bytes) || writes.ContainsKey(path)) continue;
                if (current.Values.Count(x=>x.Value("file")!=null && Names.Equals(Source(x),path))!=1) continue;
                if (Parse(bytes).Get("x-portable-chain") is Map) managedChains.Add(uid,path);
            }
        foreach (var (uid,path) in managedChains)
            if (uid!=active) owned.Add(uid,path);
        if (active!=null && managedChains.TryGetValue(active,out var activePath))
        {
            bool Runnable(string id) =>
                current.TryGetValue(id,out var row) && !owned.ContainsKey(id) && !managedChains.ContainsKey(id) &&
                row.Value("type") is "remote" or "local" && row.Value("file")!=null && now.ContainsKey(Source(row));
            string? oldActive=savedProfiles.Value("current");
            string? nextActive=oldActive!=null && Runnable(oldActive) ? oldActive :
                profiles.Array("items").Children.OfType<Map>().Select(x=>x.Required("uid"))
                    .FirstOrDefault(id=>Runnable(id) && current[id].Value("type")=="remote") ??
                profiles.Array("items").Children.OfType<Map>().Select(x=>x.Required("uid"))
                    .FirstOrDefault(id=>Runnable(id) && current[id].Value("type")=="local");
            if (nextActive!=null)
            {
                _=Parse(now[Source(current[nextActive])]);
                owned.Add(active,activePath);
                active=nextActive;
                profiles.Children["current"]=new ScalarNode(nextActive);
            }
        }

        string? pinned=null;
        foreach (var (uid,item) in current)
        {
            if (owned.ContainsKey(uid)) continue;
            if (item.Value("file")!=null)
                Require(!owned.Values.Contains(Source(item),Names) &&
                    (item.Value("type")=="script" || !writes.ContainsKey(Source(item))),"Shared source file");
            if (Script(item) is not {} script) continue;
            Require(!owned.ContainsKey(script));
            if (!retained.TryGetValue(script,out var node))
            {
                Require(!InSnapshot(script),"Snapshot script missing");
                continue;
            }
            var source=Parse(now[Source(item)]);
            Require(source.Array("proxies").Children.Cast<Map>().Count(p=>p.Value("name")==node)==1,"Selected node missing or ambiguous");
            if (uid==active) pinned=node;
        }
        Require(active==null || !owned.ContainsKey(active),"Active source cannot be removed");
        foreach (var key in owned.Keys) profiles.Array("items").Children.Remove(current[key]);
        writes["profiles.yaml"]=Encode(profiles);
        foreach (var (file,keys) in new Dictionary<string,string[]> {
            ["verge.yaml"]=["enable_tun_mode","enable_system_proxy","enable_dns_settings"],
            ["config.yaml"]=["mode","ipv6","tun"] })
        {
            if (!point.Client.TryGetValue(file,out var bytes)) continue;
            var saved=Parse(bytes);
            var live=Parse(now[file]);
            foreach (var key in keys)
                if (saved.Get(key) is {} v) live.Children[key]=v;
                else live.Children.Remove(key);
            writes[file]=Encode(live);
        }
        return new(writes,owned.Values.ToList(),active,pinned,Hash(now["clash-verge.yaml"]),profiles.Array("items").Children.Count>0);
    }

    private static bool Equal(YamlNode a,YamlNode b)
    {
        if (a is Map x && b is Map y)
            return x.Children.Count==y.Children.Count && x.Children.All(p=>y.Children.TryGetValue(p.Key,out var z) && Equal(p.Value,z));
        if (a is Seq l && b is Seq r)
            return l.Children.Count==r.Children.Count && l.Children.Zip(r.Children).All(p=>Equal(p.First,p.Second));
        return a is ScalarNode left && b is ScalarNode right && left.Value==right.Value && left.Tag==right.Tag;
    }

    public static bool Ready(RestoreTargets plan,IReadOnlyDictionary<string,byte[]> now,
        Func<string,bool>? validatePinnedRoute=null)
    {
        var index=Parse(now["profiles.yaml"]);
        if (index.Value("current")!=plan.Active || plan.Active==null) return false;
        var items=Index(index);
        var selected=items[plan.Active];
        var source=Parse(now[Source(selected)]);
        var bytes=now["clash-verge.yaml"];
        var runtime=Parse(bytes);
        var groups=runtime.Array("proxy-groups").Children.Cast<Map>().Where(m=>m.Value("name")==Group).ToArray();
        var expected=source.Array("proxies");
        var actual=runtime.Array("proxies");
        if (plan.ProjectNode is {} node)
        {
            if (Script(selected) is not {} script || Wrapper(Text(now[Source(items[script])])).Node!=node ||
                groups.Length!=1 || groups[0].Value("type")!="select" || groups[0].Array("proxies").Children.Count!=1 ||
                (groups[0].Array("proxies").Children[0] as ScalarNode)?.Value!=node ||
                expected.Children.Cast<Map>().Count(p=>p.Value("name")==node)!=1 ||
                validatePinnedRoute?.Invoke(node)!=true) return false;
        }
        else if (groups.Length!=0) return false;
        if (!expected.Children.All(x=>actual.Children.Any(y=>Equal(x,y)))) return false;
        var a=source.Object("proxy-providers");
        var b=runtime.Object("proxy-providers");
        foreach (var (key,provider) in a.Children)
        {
            if (!b.Children.TryGetValue(key,out var found) || found is not Map to || provider is not Map from) return false;
            if (!from.Children.All(p=>p.Key.ToString()=="proxy" || (to.Children.TryGetValue(p.Key,out var v) && Equal(p.Value,v)))) return false;
        }
        if (now.TryGetValue("verge.yaml",out var verge) && Parse(verge).Value("enable_tun_mode") is {} tun &&
            bool.Parse(tun)!=bool.Parse(runtime.Object("tun").Value("enable")??"false")) return false;
        return plan.ProjectNode!=null || Hash(bytes)!=plan.PreviousRuntime ||
            (Equal(expected,actual) && Equal(a,b) && Equal(source.Array("rules"),runtime.Array("rules")));
    }
}
