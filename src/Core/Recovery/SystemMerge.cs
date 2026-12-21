using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static NetworkManager.Core.Recovery.Files;

namespace NetworkManager.Core.Recovery;

public sealed record Rule(string Name,bool Project,bool OutboundAllow,bool Enabled,string? Fingerprint=null);
public sealed record Adapter(string Guid,string Name,string Description,bool? Enabled);
public sealed record NetworkPlan(IReadOnlyList<Rule> Rules,IReadOnlyList<Adapter> Bindings,IReadOnlyList<string> Missing);

// Pure transformations. These models contain no handles to Windows or the user's client.
public static class SystemMerge
{
    static IEnumerable<JsonNode> Entries(JsonNode? node)
    {
        if (node is JsonArray rows)
        {
            foreach(var x in rows) foreach(var value in Entries(x)) yield return value;
        }
        else if (node is JsonObject obj && obj.ContainsKey("Count") && obj.ContainsKey("value"))
        {
            foreach(var value in Entries(obj["value"])) yield return value;
        }
        else if(node!=null) yield return node;
    }

    public static NetworkPlan Plan(Verified snapshot,IReadOnlyList<Rule> current,IReadOnlyList<Adapter> cards)
    {
        var saved=Json(snapshot.Records["system.json"]);
        var allow=saved["enabledOutboundRules"]!.AsArray().Select(x=>x!.GetValue<string>()).ToHashSet(Names);
        var original=new Dictionary<string,(bool Enabled,string? Fingerprint)>(Names);
        if (saved["projectFirewallRules"] is JsonArray owned)
        {
            foreach(var data in owned)
            {
                var entry=data!.AsObject();
                original.Add(entry.String("name"),(bool.Parse(entry["enabled"]!.ToString()),entry["fingerprint"]?.GetValue<string>()));
            }
        }
        else foreach(var name in allow.Where(name=>name.StartsWith("CCN-Portable-",StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Claude network ",StringComparison.OrdinalIgnoreCase))) original.Add(name,(true,null));
        foreach(var (name,prior) in original)
        {
            var matches=current.Where(rule=>rule.Project && Names.Equals(rule.Name,name)).ToArray();
            Require(matches.Length==1 && (string.IsNullOrEmpty(prior.Fingerprint) ||
                Names.Equals(matches[0].Fingerprint,prior.Fingerprint)),"Original firewall rule changed");
        }
        if (snapshot.Records.TryGetValue("firewall-disabled-by-apply.json",out var extra))
            foreach(var node in Entries(JsonNode.Parse(Text(extra)))) allow.Add(node.GetValue<string>());
        var rules=current.Where(rule=>!rule.Project || original.ContainsKey(rule.Name))
            .Select(rule=>rule.Project ? rule with {Enabled=original[rule.Name].Enabled} :
                rule.OutboundAllow && allow.Contains(rule.Name) ? rule with {Enabled=true}:rule).ToArray();

        var bindings=cards.ToArray();
        var skipped=new List<string>();
        void Set(JsonNode entry,bool enabled)
        {
            string? id=entry["guid"]?.GetValue<string>(), name=entry["name"]?.GetValue<string>(),
                description=entry["description"]?.GetValue<string>();
            int Unique(Func<Adapter,bool> match)
            {
                var hits=Enumerable.Range(0,bindings.Length).Where(i=>match(bindings[i])).Take(2).ToArray();
                return hits.Length==1 ? hits[0] : -1;
            }
            int index=!string.IsNullOrEmpty(id)?Unique(x=>Names.Equals(id,x.Guid)):
                !string.IsNullOrEmpty(description)?Unique(x=>description==x.Description):-1;
            if (index<0 && string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(name)) index=Unique(x=>name==x.Name);
            if (index<0) skipped.Add(id??name??"unknown");
            else bindings[index]=bindings[index] with {Enabled=enabled};
        }
        if (snapshot.Records.TryGetValue("disabled-by-apply.json",out var journal))
            foreach(var row in Entries(JsonNode.Parse(Text(journal)))) Set(row,true);
        foreach(var row in Entries(saved["bindings"]))
            if (row["enabled"]!=null) Set(row,row["enabled"]!.GetValue<bool>());
        return new(rules,bindings,skipped);
    }

    public static JsonObject Docker(JsonObject now,JsonObject saved)
    {
        var merged=now.DeepClone().AsObject();
        if (saved.ContainsKey("proxies")) merged["proxies"]=saved["proxies"]?.DeepClone();
        else merged.Remove("proxies");
        return merged;
    }

    public static string Npm(string now,string saved)
    {
        static bool Proxy(string line) => Regex.IsMatch(line,"^\\s*['\"]?(?:proxy|https-proxy)['\"]?\\s*=",RegexOptions.IgnoreCase);
        static IEnumerable<string> Lines(string text)=>Regex.Matches(text,@"[^\r\n]*(?:\r\n|\r|\n|$)").Select(m=>m.Value);
        var keep=string.Concat(Lines(now).Where(x=>!Proxy(x)));
        var restore=string.Concat(Lines(saved).Where(Proxy));
        return keep+(keep.Length>0 && restore.Length>0 && !keep.EndsWith('\n') && !keep.EndsWith('\r') ? "\n":"")+restore;
    }

    public static IEnumerable<KeyValuePair<string,string>> Git(IEnumerable<KeyValuePair<string,string>> now,
        IEnumerable<KeyValuePair<string,string>> saved)
    {
        static bool Proxy(KeyValuePair<string,string> pair)=>Regex.IsMatch(pair.Key,@"^https?(\..*)?\.proxy$",RegexOptions.IgnoreCase);
        return now.Where(p=>!Proxy(p)).Concat(saved.Where(Proxy));
    }
}
