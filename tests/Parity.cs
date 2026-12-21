using System.Text.Json;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Recovery.OfflineExample;

internal static class Parity
{
    public static void Export()
    {
        var rows=new List<object>();
        foreach(var label in new[]{"normal","deleted","manual","manual-missing-node","manual-missing-script",
            "manual-newer-script","legacy","user-suffix","user-switch","no-active","missing-active","invalid-wrapper",
            "punctuation","missing-prior","journal","with-settings","different-selection","manual-duplicate-node"})
        {
            var now=Changed().State;
            var saved=label.StartsWith("manual") ? Changed().State : Sample().Client;
            string journal="{}";
            void Replace(string path,string old,string next) =>
                now[path]=Bytes(System.Text.Encoding.UTF8.GetString(now[path]).Replace(old,next));
            switch(label)
            {
                case "deleted": now["profiles.yaml"]=Bytes("items: []");break;
                case "manual-missing-node": now["profiles/s.yaml"]=Bytes("proxies: [{name: x}]");break;
                case "manual-duplicate-node": now["profiles/s.yaml"]=Bytes("proxies: [{name: new}, {name: new}]");break;
                case "manual-missing-script": now.Remove("profiles/managed.js");break;
                case "manual-newer-script": Replace("profiles/managed.js","data={}","data={\"version\":2}");break;
                case "legacy": Replace("profiles.yaml","PortableClaude1","Original");break;
                case "user-suffix": now["profiles/managed.js"]=Bytes(Wrap("new")+"\n// user addition");break;
                case "user-switch": Replace("profiles.yaml","script: PortableClaude1","script: Custom");break;
                case "no-active": Replace("profiles.yaml","current: S","current: null");break;
                case "missing-active": Replace("profiles.yaml","current: S","current: missing");break;
                case "invalid-wrapper": now["profiles/managed.js"]=Bytes(ClientMerge.Marker+"broken");break;
                case "punctuation": now["profiles/managed.js"]=Bytes(Wrap("quoted \\\" ,中文 ;})();"));break;
                case "missing-prior": journal="""{"subscriptions":{"S":{"had_script":true,"had_option":true,"script":"deleted","applied_scripts":["PortableClaude1"]}}}""";break;
                case "journal": journal="""{"subscriptions":{"S":{"had_script":false,"had_option":false,"applied_scripts":["PortableClaude1"]}}}""";break;
                case "with-settings": saved["config.yaml"]=Bytes("tun: {enable: false}\nipv6: true\nmode: rule");break;
                case "different-selection": Replace("profiles.yaml","current: S","current: later");break;
            }
            var records=new Dictionary<string,byte[]>();
            if (journal!="{}") records["client-changes.json"]=Bytes(journal);
            var point=new Verified("test","manual","",null,saved,records,"");
            RestoreTargets? result;
            try { result=ClientMerge.Plan(point,now); }
            catch(Exception e) when(e is InvalidDataException or KeyNotFoundException){result=null;}
            rows.Add(new {label,saved,now,journal,result});
        }
        File.WriteAllBytes(Path.Combine(".local","parity.json"),JsonSerializer.SerializeToUtf8Bytes(rows));
    }
}
