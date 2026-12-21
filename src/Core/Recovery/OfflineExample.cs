using System.Text;
using System.Text.Json;
using static NetworkManager.Core.Recovery.Files;

namespace NetworkManager.Core.Recovery;

public sealed record ExampleResult(bool Protected, bool Resumed, bool Preserved, int Stages)
{
    public bool Passed => Protected && Resumed && Preserved && Stages>0;
}

// This is the only target in the preview application. All mutable targets are in memory.
public sealed class DetachedClient(Dictionary<string,byte[]> files) : IRestoreTarget
{
    public Dictionary<string,byte[]> State { get; } = files;
    public List<Step> Calls { get; } = [];
    public Step? Fail { get; set; }
    public bool PinValid { get; set; }
    public byte[]? Regenerated { get; set; }
    public IReadOnlyDictionary<string,byte[]> ReadClient()=>State;
    public bool ValidateRoute(string node)=>PinValid;
    public bool Perform(Step step,Verified point,string? name,byte[]? data)
    {
        Calls.Add(step);
        if (step==Fail) return false;
        if (step==Step.Write) State[name!]=data!.ToArray();
        if (step==Step.Remove) State.Remove(name!);
        if (step==Step.StartClient && Regenerated!=null) State["clash-verge.yaml"]=Regenerated;
        return true;
    }
}

public static class OfflineExample
{
    public static readonly Owner Synthetic=new("fixture-pc","S-1-5-21-111-222-333-1001",@"C:\Fixture\Client");
    public static byte[] Bytes(string s)=>Encoding.UTF8.GetBytes(s);
    public static Capture Sample()
    {
        var client=new Dictionary<string,byte[]>(Names)
        {
            ["profiles.yaml"]=Bytes("current: S\nitems:\n- {uid: S, type: remote, file: s.yaml}\n"),
            ["profiles/s.yaml"]=Bytes("proxies: [{name: old}]\n"),
            ["verge.yaml"]=Bytes("enable_tun_mode: false\n"),
            ["config.yaml"]=Bytes("mode: rule\n"),
            ["clash-verge.yaml"]=Bytes("proxies: [{name: old}]\n"),
            ["cache.db"]=[],["logs/run.txt"]=[],["test.lock"]=[]
        };
        var records=new Dictionary<string,byte[]>(Names)
        {
            ["system.json"]=Bytes("""
            {"serviceStartupType":"Manual","timezone":"UTC","culture":"en-US","languages":[],
             "ipv6":{"exists":false},"bindings":[],"firewallProfiles":[],"enabledOutboundRules":[],
             "projectFirewallRules":[],"proxy":{},"environment":{},"appFiles":{}}
            """),
            ["winhttp.txt"]=Bytes("\uFEFF# simulated dump"),["firewall.wfw"]=Bytes("fixture"),
            ["location.json"]=Bytes("""{"exists":false}""")
        };
        return new(client,records);
    }

    public static string Wrap(string node) =>
        "function main(c){return c;}\n"+ClientMerge.Marker+"\n;(()=>{ const before=main; const data={}; main=function(config){return secureMain(before(config),data,"
        +JsonSerializer.Serialize(node)+",\""+ClientMerge.Group+"\");};})();";

    public static DetachedClient Changed()
    {
        var files=Sample().Client;
        files["profiles.yaml"]=Bytes("""
        current: S
        items:
        - uid: S
          file: s.yaml
          type: remote
          option: {script: PortableClaude1, other: kept}
        - {uid: PortableClaude1, file: managed.js, type: script}
        - {uid: later, type: remote, file: later.yaml}
        """);
        files["profiles/managed.js"]=Bytes(Wrap("new"));
        files["profiles/s.yaml"]=Bytes("proxies: [{name: new}]\n");
        files["profiles/later.yaml"]=Bytes("proxies: [{name: later}]\n");
        files["config.yaml"]=Bytes("mode: global\nipv6: false\nuser-setting: kept\n");
        files["verge.yaml"]=Bytes("enable_tun_mode: true\nuser-setting: kept\n");
        return new(files){Regenerated=Bytes("proxies: [{name: new}]\ntun: {enable: false}\n")};
    }

    public static ExampleResult Run(LocalStore parent)
    {
        var root=Child(parent.Root,"offline-lab");
        Directory.CreateDirectory(root);
        var folder=Child(root,Guid.NewGuid().ToString("N"));
        var store=new LocalStore(folder);
        try
        {
            var vault=new SnapshotVault(store,Synthetic);
            var id=vault.First(Sample);
            var demo=Changed();
            vault.Manual(new(demo.State,Sample().Records,true));
            bool pinned=vault.First(()=>throw new InvalidOperationException())==id && vault.List().Single(x=>x.Id==id).Protected;
            var preview=vault.Inspect(id,demo);
            demo.Fail=Step.Remove;
            var interrupted=vault.Execute(id,id,preview.Approval,demo);
            demo.Fail=null;
            var done=new SnapshotVault(store,Synthetic).Resume(id,demo);
            var kept=Text(demo.State["profiles.yaml"]).Contains("later") && Text(demo.State["profiles/s.yaml"]).Contains("new")
                && !demo.State.ContainsKey("profiles/managed.js") && Text(demo.State["config.yaml"]).Contains("user-setting");
            return new(pinned,interrupted.Pending==Step.Remove && done.Complete,kept,done.Finished);
        }
        finally
        {
            // The randomly generated fixture directory is never shared with a real snapshot store.
            CheckTree(folder);
            Directory.Delete(folder,true);
        }
    }
}
