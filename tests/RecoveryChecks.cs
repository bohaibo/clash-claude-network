using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using NetworkManager.Core;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Recovery.OfflineExample;

internal static class RecoveryChecks
{
    internal sealed class Rescue(params RescueAction[] fail) : IRescue
    {
        public readonly List<RescueAction> Actions=[];
        public bool Run(RescueAction action, Verified original, TimeSpan limit)
        {
            Actions.Add(action);
            return limit.TotalSeconds>0 && !fail.Contains(action);
        }
    }

    static Process Start(string mode,string key,string token)
    {
        return Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute=false,CreateNoWindow=true,ArgumentList={mode,key,token}
        })!;
    }
    static string Sandbox(string key)=>Path.Combine(Directory.GetCurrentDirectory(),".local","tests",Guid.ParseExact(key,"N").ToString("N"));
    public static async Task<int> Child(string[] args)
    {
        if (args.Length!=3) return 2;
        var root=Sandbox(args[1]);
        var local = new LocalStore(root);
        if (args[0] == "--locked-fixture")
        {
            using var held = local.Acquire();
            File.WriteAllText(Path.Combine(root, "held"), "ready");
            if (SpinWait.SpinUntil(() => File.Exists(Path.Combine(root, "finish")), 15000)) Environment.Exit(23);
            return 2;
        }
        var vault=new SnapshotVault(local,Synthetic);
        if (args[0]=="--owner")
        {
            var id=vault.First(Sample);
            var token=vault.StartGuard(id,GuardKind.Firewall,Identity.Current());
            vault.Arm(token);
            using var watcher=Start("--watch",args[1],token.ToString("N"));
            for(int i=0;i<100 && !File.Exists(Path.Combine(root,"waiting"));i++) await Task.Delay(50);
            return File.Exists(Path.Combine(root,"waiting"))?0:3;
        }
        if (args[0]!="--watch") return 2;
        var t=Guid.ParseExact(args[2],"N");
        var worker=new Rescue();
        if (vault.RecoverGuard(t,worker)!=Verdict.Waiting) return 4;
        File.WriteAllText(Path.Combine(root,"waiting"),"yes");
        using var timeout=new CancellationTokenSource(10000);
        var verdict=await vault.Watch(t,worker,timeout.Token);
        File.WriteAllText(Path.Combine(root,"finished"),verdict+"/"+worker.Actions.Count);
        return 0;
    }

    public static async Task Run(string root,Action<bool,string> test)
    {
        (LocalStore Store,SnapshotVault Vault) New()
        {
            var local=new LocalStore(Path.Combine(root,Guid.NewGuid().ToString("N")));
            return (local,new SnapshotVault(local,Synthetic));
        }
        void Reject(Action act,string title)
        {
            try { act(); }
            catch (Exception e) when (e is InvalidDataException or IOException or InvalidOperationException
                or JsonException or KeyNotFoundException or YamlDotNet.Core.YamlException or UnauthorizedAccessException)
            { test(true,title);return; }
            test(false,title);
        }
        string Folder(LocalStore local,string id)=>Path.Combine(local.Root,"snapshots",id);
        void Write(string file,object value)=>File.WriteAllBytes(file,JsonSerializer.SerializeToUtf8Bytes(value));
        static string Read(byte[] data)=>System.Text.Encoding.UTF8.GetString(data);

        {
            var identity = Identity.Current();
            test(identity == Identity.Current() && identity.Alive() && !(identity with { Birth = identity.Birth - 1 }).Alive(), "V1-0687 PID and birth");
            string key = Guid.NewGuid().ToString("N");
            var local = new LocalStore(Sandbox(key));
            using var holder = Start("--locked-fixture", key, "synthetic");
            try
            {
                test(SpinWait.SpinUntil(() => File.Exists(Path.Combine(Sandbox(key), "held")), 8000), "V1-0765 owner ready");
                Reject(() => local.Acquire().Dispose(), "V1-0765 separate process excluded");
            }
            finally
            {
                File.WriteAllText(Path.Combine(Sandbox(key), "finish"), "exit");
                await holder.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            using var reopened = local.Acquire();
            test(holder.ExitCode == 23, "V1-0767 process termination releases lock");
        }
        {
            var (store, vault) = New();
            vault.First(Sample);
            var manual = vault.Manual(Sample());
            var isolated = Directory.CreateDirectory(Path.Combine(store.Root, "link-target")).FullName;
            void Link(string path)
            {
                var info = new ProcessStartInfo("pwsh.exe") { UseShellExecute=false, CreateNoWindow=true,
                    ArgumentList={"-NoProfile","-NonInteractive","-Command","$ErrorActionPreference='Stop'; $null=New-Item -ItemType Junction -Path $env:NM_LINK -Target $env:NM_TARGET"} };
                info.Environment["NM_LINK"]=path;
                info.Environment["NM_TARGET"]=isolated;
                using var helper=Process.Start(info)!;
                test(helper.WaitForExit(10000) && helper.ExitCode==0 && new DirectoryInfo(path).LinkTarget!=null, "junction fixture");
            }
            var nested=Path.Combine(Folder(store,manual),"nested");
            Link(nested);
            Reject(()=>vault.Delete(manual,manual),"V1-0739 nested link");
            Link(Folder(store,"linked"));
            Reject(()=>vault.Delete("linked","linked"),"V1-0741 target link");
            var another = new LocalStore(Path.Combine(root,Guid.NewGuid().ToString("N")));
            Link(Path.Combine(another.Root,"snapshots"));
            Reject(()=>new SnapshotVault(another,Synthetic),"V1-0741 root link");
            test(Directory.Exists(isolated) && Directory.Exists(nested), "V1-0741 no deletion through links");
        }
        test(OfflineExample.Run(New().Store).Passed,"I01-I12 demo with simulated recovery");
        {
            var (s,v)=New();
            var switches=new NetworkManager.Core.Maintenance.BypassService(s.Root);
            switches.Save(switches.Load().Revision,[new("group","样例",true,[],["+.example.invalid"],[])]).GetAwaiter().GetResult();
            var id=v.First(Sample);
            var demo=Changed();
            var preview=v.Inspect(id,demo);
            test(v.Execute(id,id,preview.Approval,demo).Complete &&
                switches.Load().Groups.Single() is {Enabled:false,Name:"样例"},"J04 restore disables and preserves custom groups");
        }
        {
            var (s,v)=New();
            test(v.Default()==null,"I01 no implicit snapshot");
            Reject(()=>v.First(()=>Sample() with {Configured=true}),"I01 reject configured computer");
            Reject(()=>v.First(()=>new Capture(Changed().State,Sample().Records)),"I01 reject hidden enhancement");
            var id=v.First(Sample);
            test(v.First(()=>throw new Exception())==id,"I01 never recapture");
            var m=v.Manual(Sample());
            test(v.Default()==id && m!=id && v.List().Count==2,"I03 additive manual");
            Reject(()=>v.Delete(id,id),"I04 protect first");
            Reject(()=>v.Delete(m,id),"I04 exact confirmation");
            Reject(()=>v.Delete("../escape","../escape"),"I04 path traversal");
            Reject(()=>v.Verify("NUL"),"I02 device path");
            var p=v.Verify(id);
            test(p.Client.Count==5 && !p.Client.ContainsKey("cache.db"),"I02 omit volatile files");
            foreach (var bad in new []{Synthetic with {Computer="different"},Synthetic with {Sid="other"},Synthetic with {ClientRoot=@"C:\Other"}})
                Reject(()=>new SnapshotVault(s,bad).Verify(id),"I02 reject foreign owner/root");
            var manual=Folder(s,m);
            foreach (var filename in new[]{"plan.json","pending-firewall.json","reconfigure-active.json"})
            {
                var path=Path.Combine(s.Root,filename);
                Write(path,new {root=Synthetic.ClientRoot,snapshot=manual});
                Reject(()=>v.Delete(m,m),"I04 reference "+filename);
                File.Delete(path);
            }
            var token=Guid.NewGuid().ToString("N");
            var job=Directory.CreateDirectory(Path.Combine(s.Root,"reconfigure-runs",token)).FullName;
            Write(Path.Combine(job,"job.json"),new {snapshot=manual});
            var active=Path.Combine(s.Root,"reconfigure-active.json");
            Write(active,new {id=token});
            Reject(()=>v.Delete(m,m),"I04 indirect job reference");
            File.WriteAllText(active,"{");
            Reject(()=>v.Delete(m,m),"I04 corrupt reference");
            File.Delete(active);
            v.Delete(m,m);
            test(!Directory.Exists(manual) && v.Default()==id,"I04 delete only selected");
            var folder=Folder(s,id);
            File.WriteAllText(Path.Combine(folder,"system.json"),"{}");
            Reject(()=>v.Verify(id),"I02 modified system");
            Reject(()=>v.First(Sample),"I01 no fallback on corruption");
        }
        {
            var (s,v)=New();
            var id=v.Manual(Sample());
            test(v.Default()==id,"I09 manual-only fallback");
            var alt=v.Manual(Sample());
            Write(Path.Combine(s.Root,"plan.json"),new {root=Synthetic.ClientRoot,snapshot=Folder(s,alt)});
            test(v.First(Sample)==alt,"I09 plan precedence");
            File.Delete(Path.Combine(s.Root,"baseline-selection.json"));
            Reject(()=>v.First(Sample),"I09 lost pointer");
        }
        {
            var (s,v)=New();
            var id=v.First(Sample);
            var m=v.Manual(Sample());
            Write(Path.Combine(s.Root,"baseline-selection.json"),new {snapshot=m});
            Reject(()=>v.Default(),"I01 substituted pin");
            Write(Path.Combine(s.Root,"baseline-selection.json"),new {snapshot=id});
            Directory.Move(Folder(s,id),Path.Combine(s.Root,"unavailable"));
            Reject(()=>v.First(Sample),"I09 no missing baseline replacement");
        }
        {
            var (s,v)=New();
            var id=v.Manual(Sample());
            Directory.Move(Folder(s,id),Path.Combine(s.Root,"baseline"));
            Reject(()=>v.First(Sample),"I01 legacy explicit migration");
            test(v.MigrateLegacy()==v.Default(),"I01 legacy single folder");
        }
        {
            var (s,v)=New();
            var image=Sample();
            image.Records.Remove("location.json");
            string id=v.First(()=>image);
            var extra=new Dictionary<string,byte[]>{{"location.json",Bytes("{\"exists\":false}")}};
            v.Supplement(id,extra);
            test(v.Verify(id).Records.ContainsKey("location.json"),"I02 supplemental seal");
            Reject(()=>v.Supplement(id,extra),"I02 immutable extra");
            File.Delete(Path.Combine(Folder(s,id),"location.json"));
            Reject(()=>v.Supplement(id,extra),"I02 no repair by recapture");
        }
        {
            var (s,v)=New();
            var id=v.First(Sample);
            var dir=Folder(s,id);
            var file=Path.Combine(dir,"firewall-disabled-by-apply.json");
            Write(file,new {value=new[]{"one","two"},Count=2});
            test(v.Verify(id).Records.Count==5,"G07 legacy journal");
            Write(file,new {value=new[]{"one"},Count=2});
            Reject(()=>v.Inspect(id,Changed()),"G07 invalid journal before mutation");
            File.Delete(file);
            Write(Path.Combine(dir,"region-time.json"),new {version=1});
            Reject(()=>v.Verify(id),"I02 unsealed time record");
        }
        {
            var (s,v)=New();
            var id=v.First(Sample);
            var manifest=Path.Combine(Folder(s,id),"manifest.json");
            var value=JsonNode.Parse(File.ReadAllBytes(manifest))!.AsObject();
            value["sha256"]!["../outside"]="bogus";
            Write(manifest,value);
            Reject(()=>v.Verify(id),"I02 altered manifest");
        }
        {
            var (s,v)=New();
            string id=v.First(Sample);
            var current=Changed();
            var p=v.Inspect(id,current);
            Reject(()=>v.Execute(id,"other",p.Approval,current),"I03 wrong acknowledgement");
            current.State["profiles/s.yaml"]=Bytes("proxies: []");
            Reject(()=>v.Execute(id,id,p.Approval,current),"I02 stale preflight");
            test(current.Calls.Count==0,"I02 rejection before writes");
            current.State["profiles.yaml"]=Bytes("current: missing\nitems: []");
            Reject(()=>v.Inspect(id,current),"I10 missing active source");
            current.State["profiles.yaml"]=Bytes("current: [bad");
            Reject(()=>v.Inspect(id,current),"I10 broken index");
        }
        {
            var (s,v)=New();
            string id=v.First(Sample);
            var data=Changed();
            var plan=ClientMerge.Plan(v.Verify(id),data.State);
            string index=Read(plan.Writes["profiles.yaml"]);
            test(index.Contains("later") && index.Contains("other") && !index.Contains("PortableClaude1"),"I05 retained later subscription");
            test(!plan.Writes.ContainsKey("profiles/s.yaml") && !plan.Writes.ContainsKey("clash-verge.yaml"),"I10 never replay old YAML");
            test(Read(plan.Writes["config.yaml"]).Contains("user-setting") && !Read(plan.Writes["config.yaml"]).Contains("ipv6"),"I05 only owned settings");
            var alt=Changed();
            alt.State["profiles.yaml"]=Bytes("items: []");
            test(!Read(ClientMerge.Plan(v.Verify(id),alt.State).Writes["profiles.yaml"]).Contains("uid"),"I10 no resurrection");
            alt=Changed();
            alt.State["profiles/managed.js"]=Bytes(Wrap("n, )};(); \\\"尾")+"\nconst custom=true;");
            var cleaned=ClientMerge.Plan(v.Verify(id),alt.State);
            test(cleaned.Remove.Count==0 && Read(cleaned.Writes["profiles/managed.js"]).EndsWith("const custom=true;"),"I10 parse punctuation, preserve suffix");
            alt.State["profiles/managed.js"]=Bytes(ClientMerge.Marker+"bad");
            Reject(()=>v.Inspect(id,alt),"I10 reject invalid wrapper");
            alt=Changed();
            alt.State["profiles.yaml"]=Bytes(Read(alt.State["profiles.yaml"]).Replace("script: PortableClaude1","script: user"));
            test(Read(ClientMerge.Plan(v.Verify(id),alt.State).Writes["profiles.yaml"]).Contains("script: user"),"I11 user script survives");
            var journal=Path.Combine(Folder(s,id),"client-changes.json");
            Write(journal,new {subscriptions=new {S=new {had_option=true,had_script=true,script="lost",applied_scripts=new[]{"PortableClaude1"}}}});
            Reject(()=>v.Inspect(id,data),"I10 previous script gone");
            File.Delete(journal);
            var manual=v.Manual(new Capture(data.State,Sample().Records,true));
            var after=Changed();
            var keep=ClientMerge.Plan(v.Verify(manual),after.State);
            test(keep.ProjectNode=="new" && keep.Remove.Count==0 && !keep.Writes.ContainsKey("profiles/managed.js"),"I11 keep configured point");
            test(!ClientMerge.Ready(keep,after.State,_=>true),"I11 missing pinned group");
            after.State["clash-verge.yaml"]=Bytes("proxies: [{name: new}]\nproxy-groups: [{name: "+ClientMerge.Group+", type: select, proxies: [new]}]\ntun: {enable: true}");
            test(!ClientMerge.Ready(keep,after.State) && ClientMerge.Ready(keep,after.State,_=>true),"I11 require route validation");
            after.State["profiles/s.yaml"]=Bytes("proxies: [{name: new},{name: new}]");
            Reject(()=>v.Inspect(manual,after),"FIX-002 ambiguous node blocks restore");
            after.State["profiles/s.yaml"]=Bytes("proxies: [{name: other}]");
            Reject(()=>v.Inspect(manual,after),"I11 never replace missing node");
            after=Changed();
            after.State.Remove("profiles/managed.js");
            Reject(()=>v.Inspect(manual,after),"I11 missing project script");
        }

        {
            var (s,v)=New();
            var id=v.First(Sample);
            foreach(var failure in v.Inspect(id,Changed()).Steps.Distinct())
            {
                var data=Changed();
                data.Fail=failure;
                var p=v.Inspect(id,data);
                var reportedSteps=new List<(Step Step,int Num,int Total)>();
                var interrupted=v.Execute(id,id,p.Approval,data,(step,num,total)=>reportedSteps.Add((step,num,total)));
                test(interrupted.Pending==failure && !interrupted.Complete && reportedSteps.Count>0 && reportedSteps[0].Num==1 && reportedSteps[0].Total==p.Steps.Count,"I06 stop "+failure);
                if(failure==Step.Write)
                    test(!data.Calls.Contains(Step.Remove) && !data.Calls.Contains(Step.ConfirmRuntime),"I06 no detach on partial write");
                data.Fail=null;
                test(new SnapshotVault(s,Synthetic).Resume(id,data).Complete,"I06 resume "+failure);
            }
            var edit=Changed();
            edit.Fail=Step.Remove;
            var approval=v.Inspect(id,edit);
            v.Execute(id,id,approval.Approval,edit);
            edit.State["verge.yaml"]=Bytes("later: edit\n");
            Reject(()=>v.Resume(id,edit),"I06 user changes block resume");
            Reject(()=>v.Inspect(id,Changed()),"I06 no concurrent restore");
        }
        {
            var (_,v)=New();
            var id=v.First(Sample);
            var data=Changed();
            data.Regenerated=null;
            var p=v.Inspect(id,data);
            test(v.Execute(id,id,p.Approval,data).Pending==Step.ConfirmRuntime,"I11 stale runtime refused");
            data.State["clash-verge.yaml"]=Bytes("proxies: [{name: new}]");
            test(v.Resume(id,data).Complete,"I11 accept current runtime on retry");
        }
        {
            var (s,v)=New();
            var id=v.First(Sample);
            var worker=new Rescue();
            Guid token=v.StartGuard(id,GuardKind.Firewall,Identity.Current());
            test(v.RecoverGuard(token,worker)==Verdict.Waiting,"G05 initial window");
            var state=JsonNode.Parse(File.ReadAllBytes(Path.Combine(s.Root,"guard-active.json")))!.AsObject();
            var start=state["started"]!.GetValue<long>();
            test(!SnapshotVault.Expired(state,start+179999) && SnapshotVault.Expired(state,start+180000),"G05 deadline 180");
            v.Arm(token);
            state=JsonNode.Parse(File.ReadAllBytes(Path.Combine(s.Root,"guard-active.json")))!.AsObject();
            start=state["started"]!.GetValue<long>();
            test(!SnapshotVault.Expired(state,start+359999) && SnapshotVault.Expired(state,start+360000),"G05 fresh deadline 360");
            Reject(()=>v.Arm(token),"G05 no repeated arm");
            v.CommitGuard(token);
            test(v.RecoverGuard(token,worker)==Verdict.Committed && worker.Actions.Count==0,"G08 commit fences");
            var newer=v.StartGuard(id,GuardKind.Firewall,Identity.Current());
            test(v.RecoverGuard(token,worker,true)==Verdict.Stale && worker.Actions.Count==0,"G08 stale owner");
            v.Arm(newer);
            v.CommitGuard(newer);
            test(v.RecoverGuard(newer,worker,lateFailure:true)==Verdict.Recovered &&
                v.RecoverGuard(newer,worker,true)==Verdict.Stale && worker.Actions.Count==1,"G08 late failure once");
            token=v.StartGuard(id,GuardKind.Reconfigure,Identity.Current() with {Birth=1});
            var emergency=new Rescue(RescueAction.Restore);
            test(v.RecoverGuard(token,emergency)==Verdict.EmergencyOnly && emergency.Actions.Count==4,"I08 PID reuse emergency fallback");
            token=v.StartGuard(id,GuardKind.Reconfigure,Identity.Current());
            test(v.RecoverGuard(token,new Rescue(RescueAction.ConfirmBasicConnectivity),true)==Verdict.RetryRequired,"I12 retain failed rescue");
            Reject(()=>v.Inspect(id,Changed()),"I08 prevent conflicts");
            test(v.RecoverGuard(token,new Rescue(),true)==Verdict.Recovered,"I12 retry");
            var proof=new ApplyEvidence("new","n","SG",id,true,true,"apply");
            test(proof.Fresh("old","n","SG",id) && !proof.Fresh("new","n","SG",id) && !proof.Fresh("old","other","SG",id),"I12 fresh matching evidence");
        }
        {
            string key=Guid.NewGuid().ToString("N");
            using var owner=Start("--owner",key,"synthetic");
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await owner.WaitForExitAsync(timeout.Token);
            string finished=Path.Combine(Sandbox(key),"finished");
            while (!File.Exists(finished) && !timeout.IsCancellationRequested) await Task.Delay(50);
            test(owner.ExitCode==0 && File.ReadAllText(finished)=="Recovered/1","I07 separate watcher survives owner exit");
        }
    }
}
