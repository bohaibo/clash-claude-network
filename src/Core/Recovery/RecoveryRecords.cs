using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static NetworkManager.Core.Recovery.Files;

namespace NetworkManager.Core.Recovery;

internal static class RecoveryRecords
{
    static bool Flag(this JsonObject obj,string key) => obj[key]!.GetValue<bool>();
    static int Number(this JsonObject obj,string key) => obj[key]!.GetValue<int>();

    static void Journal(JsonNode? n,bool adapters,int depth=0)
    {
        Require(depth<=32);
        if (n==null) return;
        if (n is JsonArray rows)
        {
            foreach (var row in rows) Journal(row,adapters,depth+1);
            return;
        }
        if (adapters)
        {
            Require(n["guid"]?.GetValue<string>() is {Length:>0} || n["name"]?.GetValue<string>() is {Length:>0});
            return;
        }
        if (n is JsonValue scalar) { Require(scalar.TryGetValue<string>(out _)); return; }
        var record=n.AsObject();
        Require(record.Count==2 && record.ContainsKey("value"));
        var items=record["value"];
        Require(record.Number("Count")== (items switch { null=>0,JsonArray a=>a.Count,JsonValue=>1,_=>-1 })
            && record.Number("Count")>=0);
        Journal(items,false,depth+1);
    }

    static void Region(JsonObject r)
    {
        Require(r.Number("version")==1 && r.Number("homeGeoId")>=0);
        _=System.Globalization.CultureInfo.GetCultureInfo(r.String("culture"));
        _=TimeZoneInfo.FindSystemTimeZoneById(r.String("timezone"));
        foreach (string name in new[]{"tzautoupdate","W32Time"})
        {
            var service=r["services"]![name]!.AsObject();
            Require(service.Number("start") is 2 or 3 or 4);
            _=service.Flag("running");
            var delay=service["delayed"]!.AsObject();
            if (delay.Flag("exists")) Require(delay.String("kind")=="DWord" && delay.Number("value") is 0 or 1);
        }
        var sync=r["syncType"]!.AsObject();
        if (sync.Flag("exists")) Require(sync.String("kind")=="String" && sync.String("value")!=null);
    }

    static readonly (string Browser,string Name)[] Policies=[
        ("Chrome","WebRtcIPHandling"),("Chrome","WebRtcIPHandlingUrl"),
        ("Edge","WebRtcLocalhostIpHandling"),("Edge","WebRtcIPHandlingUrl"),("Firefox","Preferences")
    ];
    static readonly string[] Extensions=[
        "fjkmabmdepjfammlpliljpnbhleegehm;https://clients2.google.com/service/update2/crx",
        "eepeadgljpkkjpbfecfkijnnliikglpl;https://edge.microsoft.com/extensionwebstorebase/v1/crx"
    ];

    static int Browser(JsonObject r,bool extension)
    {
        var entries=r["entries"]!.AsArray();
        int version=r.Number("version");
        Require(extension ? entries.Count==2 && version is 1 or 2 or 3 : version==1 && entries.Count==5);
        if (version==2) Require(r.Flag("read_only"));
        for(int i=0;i<entries.Count;i++)
        {
            var item=entries[i]!.AsObject();
            string browser=extension ? (i==0?"Chrome":"Edge") : Policies[i].Browser;
            string root=browser switch { "Chrome"=>@"Google\Chrome","Edge"=>@"Microsoft\Edge",_=>@"Mozilla\Firefox" };
            string path=@"SOFTWARE\Policies\"+root+(extension?@"\ExtensionInstallForcelist":"");
            Require(item.String("browser")==browser && item.String("path")==path);
            if (extension)
                Require(Regex.IsMatch(item.String("name"),@"\A[1-9][0-9]{0,4}\z") && item.String("managed")==Extensions[i]);
            else Require(item.String("name")==Policies[i].Name);
            var before=item["before"]!.AsObject();
            if (!before.Flag("exists")) continue;
            var kind=before.Number("kind");
            if (extension)
                Require(kind==1 && before.String("value").Split(';')[0]==Extensions[i].Split(';')[0]);
            else if (browser=="Firefox")
                Require(kind==7 && JsonNode.Parse(string.Join("\n",before["value"]!.AsArray().Select(n=>n!.GetValue<string>()))) is JsonObject);
            else Require(kind switch {
                1 or 2=>before["value"]!.GetValue<string>()!=null,
                4=>before["value"]!.AsValue().TryGetValue<long>(out _),
                7=>before["value"]!.AsArray().All(x=>x!.GetValue<string>()!=null),
                _=>false
            });
        }
        return version;
    }

    internal static void Validate(Dictionary<string,byte[]> state)
    {
        if (state.TryGetValue("system.json",out var sys))
        {
            var s=Json(sys);
            Require(s.String("serviceStartupType").Length>0 && s.String("timezone").Length>0 && s.String("culture").Length>0);
            var ipv6=s["ipv6"]!.AsObject();
            if (ipv6.Flag("exists")) _=ipv6["value"]!.GetValue<long>();
            Require(s["bindings"] is JsonArray && s["firewallProfiles"] is JsonArray && s["enabledOutboundRules"] is JsonArray &&
                    s["proxy"] is JsonObject && s["environment"] is JsonObject);
            Require(state.TryGetValue("winhttp.txt",out var dump) && Text(dump).Trim().Length>0);
            if (s["appFiles"] is JsonObject apps)
                foreach(var (key,value) in apps)
                {
                    Require(key.Replace('\\','/') is ".npmrc" or ".gitconfig" or ".docker/config.json");
                    var meta=value!.AsObject();
                    if (meta.Flag("exists"))
                    {
                        var name=Leaf(meta.String("copy"));
                        Require(Regex.IsMatch(name,@"\Aapp-[0-9]+\.original\z") && state.ContainsKey(name));
                    }
                }
        }
        if (state.TryGetValue("location.json",out var location))
        {
            var l=Json(location);
            if (l.Flag("exists")) Require(l.String("kind")=="DWord" && l["value"]!.AsValue().TryGetValue<long>(out _));
        }
        if (state.TryGetValue("region-time.json",out var region)) Region(Json(region));
        if (state.TryGetValue("webrtc-policies.json",out var policies)) Browser(Json(policies),false);
        int version=state.TryGetValue("webrtc-extensions.json",out var old)?Browser(Json(old),true):0;
        if (state.TryGetValue("webrtc-auto-extensions.json",out var auto))
            Require(version==2 && Browser(Json(auto),true)==3);
        foreach(var name in new[]{"disabled-by-apply.json","firewall-disabled-by-apply.json"})
            if (state.TryGetValue(name,out var bytes)) Journal(JsonNode.Parse(Text(bytes)),name=="disabled-by-apply.json");
        if (state.TryGetValue("client-changes.json",out var journal))
            foreach (var (_,item) in Json(journal)["subscriptions"]!.AsObject())
            {
                var row=item!.AsObject();
                _=row.Flag("had_option");
                _=row.Flag("had_script");
                Require(row["applied_scripts"]!.AsArray().All(id=>id!.GetValue<string>().Length>0));
            }
    }
}
