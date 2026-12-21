using NetworkManager.Core;
using NetworkManager.Core.Recovery;
using System.Text.Json.Nodes;
using static NetworkManager.Core.Recovery.OfflineExample;

internal static class RecoveryPolicyChecks
{
    private sealed class Clock : IRuntimeWait
    {
        public long Milliseconds {get;private set;}
        public int AgeMilliseconds => (int)Milliseconds;
        public int Restarts;
        public void Delay(int ms)=>Milliseconds+=ms;
        public void RestartCurrentCore()=>Restarts++;
        public bool ReloadCurrent(TimeSpan limit)=>true;
    }
    private sealed class Worker : IReconfigureWorker
    {
        public bool Ready=true,Fail,Stopped;
        public int Rescues,Attempts;
        public bool CanSelectExact(ReconfigureRequest job)=>job.Node=="chosen";
        public Task<bool> StartWatcher(Guid guard,CancellationToken stop)=>Task.FromResult(Ready);
        public Task<bool> RestoreOriginal(Guid guard,ReconfigureRequest job,CancellationToken stop)
        {
            Attempts++;
            return Task.FromResult(true);
        }
        public Task<ApplyEvidence> Apply(Guid guard,ReconfigureRequest job,CancellationToken stop)
            => Task.FromResult(new ApplyEvidence(Fail?"old":"current",job.Node,job.Region,job.Snapshot,true,true,"apply"));
        public Task StopOwnedWorker(Guid guard){Stopped=true;return Task.CompletedTask;}
        public bool Run(RescueAction action,Verified original,TimeSpan limit){Rescues++;return true;}
    }

    public static async Task Run(string root,Action<bool,string> test)
    {
        var local=new LocalStore(Path.Combine(root,"policies"));
        var vault=new SnapshotVault(local,Synthetic);
        var id=vault.First(Sample);
        var job=new ReconfigureRequest(id,"chosen","fixture","SG","old");
        var worker=new Worker();
        var good=await vault.Reconfigure(job,worker);
        test(good.Applied && !good.NetworkVerified && worker.Rescues==0,"I07 no audit on reconfigure");
        worker=new Worker{Fail=true};
        var fail=await vault.Reconfigure(job,worker);
        test(!fail.Applied && worker.Stopped && worker.Rescues==3 && fail.Guard==Verdict.Recovered,"I12 reject stale apply and rescue");
        worker=new Worker{Ready=false};
        var skipped=await vault.Reconfigure(job,worker);
        test(!skipped.Applied && worker.Attempts==0 && worker.Rescues==0,"I07 no changes before guard ready");
        var clock=new Clock();
        test(!RuntimeConfirmation.Wait(clock,()=>false,_=>true) && clock.Milliseconds==90000,"I11 bounded native regeneration");
        clock=new Clock();
        int attempts=0;
        test(RuntimeConfirmation.Wait(clock,()=>true,_=>++attempts<3?throw new TimeoutException():true)
            && clock.Restarts==1 && clock.Milliseconds>=1500,"I11 settle and one startup retry");
        var point=vault.Verify(id);
        var system=JsonNode.Parse(point.Records["system.json"])!;
        system["bindings"]=JsonNode.Parse("""[{"guid":"first","name":"old","enabled":false},{"guid":"gone","name":"new","enabled":true}]""");
        system["projectFirewallRules"]=JsonNode.Parse("""[{"name":"original","fingerprint":"ABC","enabled":"False"}]""");
        point.Records["system.json"]=Bytes(system.ToJsonString());
        point.Records["disabled-by-apply.json"]=Bytes("""[{"guid":"first"},{"guid":"second"}]""");
        point.Records["firewall-disabled-by-apply.json"]=Bytes("""{"value":["app*"],"Count":1}""");
        Rule[] rules=[new("original",true,true,true,"abc"),new("project",true,true,true),
            new("app*",false,true,false),new("app-other",false,true,false)];
        Adapter[] cards=[new("first","new","x",false),new("second","another","y",false)];
        var merged=SystemMerge.Plan(point,rules,cards);
        test(merged.Rules.Select(x=>x.Enabled).SequenceEqual([false,true,false]),"G06 restore exact names, no wildcard");
        test(merged.Bindings.Select(x=>x.Enabled).SequenceEqual([false,true]) && merged.Missing.Single()=="gone",
            "F02 original disabled overrides journal and GUID before name");
        bool rejected=false;
        try{SystemMerge.Plan(point,rules.Skip(1).ToArray(),cards);}catch(InvalidDataException){rejected=true;}
        test(rejected,"G06 missing original rule blocks plan");
        rules[0]=rules[0] with {Fingerprint="different"};
        rejected=false;
        try{SystemMerge.Plan(point,rules,cards);}catch(InvalidDataException){rejected=true;}
        test(rejected,"G06 changed original rule blocks plan");
        test(SystemMerge.Npm("proxy=new\nother=current","https-proxy=old\nother=lost")=="other=current\nhttps-proxy=old\n","F09 npm retain unrelated");
        var docker=SystemMerge.Docker(new JsonObject{["account"]="current",["proxies"]=1},new JsonObject());
        test(docker.Count==1 && docker["account"]!.ToString()=="current","F09 Docker later login preserved");
        var git=SystemMerge.Git([new("user.name","current"),new("https.proxy","new")],[new("http.fixture.proxy","saved")]);
        test(git.Select(x=>x.Value).SequenceEqual(["current","saved"]),"F09 Git only proxy keys");
        var malformed=Sample();
        malformed.Records["webrtc-policies.json"]=Bytes("""{"version":1,"entries":[]}""");
        rejected=false;
        try{vault.Manual(malformed);}catch(InvalidDataException){rejected=true;}
        test(rejected && vault.List().Count==1,"H04 invalid policy never published");
        var sample=Sample();
        sample.Records["region-time.json"]=Bytes("""
        {"version":1,"homeGeoId":1,"timezone":"UTC","culture":"en-US","services":{
        "tzautoupdate":{"start":2,"running":true,"delayed":{"exists":true,"kind":"DWord","value":1}},
        "W32Time":{"start":3,"running":false,"delayed":{"exists":false}}},"syncType":{"exists":false}}
        """);
        test(vault.Inspect(vault.Manual(sample),Changed()).Steps.Contains(Step.RegionTime),"F07 sealed region state");
        var alt=Sample();
        alt.Client["profiles/changed.yml"]=Bytes("# PORTABLE-CLAUDE-NETWORK-V1");
        rejected=false;
        try{new SnapshotVault(new LocalStore(Path.Combine(root,"other")),Synthetic).First(()=>alt);}catch(InvalidDataException){rejected=true;}
        test(rejected,"I01 configured YAML blocked");
        var isolated=new SnapshotVault(new LocalStore(Path.Combine(root,"configured-manual")),Synthetic);
        var configured=isolated.Manual(new Capture(Changed().State,Sample().Records,true));
        test(isolated.Default()==null && isolated.List().Single().Valid,"FIX-001 configured manual is never implicit baseline");
        rejected=false;
        try{isolated.First(()=>Sample() with {Configured=true});}catch(InvalidDataException){rejected=true;}
        test(rejected && isolated.Default()==null,"FIX-001 never pin a configured fallback");
        var clean=isolated.First(Sample);
        test(clean!=configured && isolated.Default()==clean && isolated.Verify(configured).Kind=="manual","FIX-001 preserve manual, pin clean baseline");
        var drill=Directory.CreateDirectory(Path.Combine(local.Root,"tun-drills",Guid.NewGuid().ToString("N")));
        File.WriteAllText(Path.Combine(drill.FullName,"ready"),"");
        rejected=false;
        try{vault.Inspect(id,Changed());}catch(InvalidDataException){rejected=true;}
        test(rejected,"B03 pending drill blocks restore");
        File.WriteAllText(Path.Combine(drill.FullName,"recovery.json"),"{\"success\":true}");
        var pf=Path.Combine(local.Root,"pending-firewall.json");
        var token="guard-"+Guid.NewGuid().ToString("N");
        File.WriteAllText(pf,System.Text.Json.JsonSerializer.Serialize(new {token}));
        rejected=false;
        try{vault.Inspect(id,Changed());}catch(InvalidDataException){rejected=true;}
        test(rejected,"B03 pending firewall blocks restore");
        File.WriteAllText(Path.Combine(local.Root,token+".commit"),"committed");
        test(vault.Inspect(id,Changed()).SystemRecorded,"B03 committed firewall marker");
        File.Delete(pf);
        var legacy=vault.Manual(Sample());
        var folder=Path.Combine(local.Root,"snapshots",legacy);
        string manifest=Path.Combine(folder,"manifest.json");
        var metadata=JsonNode.Parse(File.ReadAllBytes(manifest))!;
        metadata["extra_sha256"]!.AsObject().Remove("system.json");
        File.Delete(Path.Combine(folder,"system.json"));
        File.WriteAllText(manifest,metadata.ToJsonString());
        var target=Changed();
        var preview=vault.Inspect(legacy,target);
        test(!preview.SystemRecorded && !preview.Steps.Contains(Step.Firewall),"I06 legacy client-only preview");
        var partial=vault.Execute(legacy,legacy,preview.Approval,target);
        test(!partial.Complete && partial.Status=="system-not-recorded" &&
            !File.Exists(Path.Combine(local.Root,"configuration-applied.json")),"I06 legacy not full success");
        target=Changed();
        var complete=vault.Execute(id,id,vault.Inspect(id,target).Approval,target);
        test(complete.Complete && File.Exists(Path.Combine(local.Root,"configuration-applied.json")),"I06 fresh completion evidence");
    }
}
