using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static NetworkManager.Core.Recovery.Files;

namespace NetworkManager.Core.Recovery;

internal static class RestoreDrift
{
    const string Key = "NetworkManager.RestoreDrift";
    internal static InvalidDataException Throw(string message)
    {
        var ex = new InvalidDataException(message);
        ex.Data[Key] = true;
        return ex;
    }
    internal static bool IsDrift(Exception ex) => ex is InvalidDataException && ex.Data.Contains(Key);
}

public enum Step
{
    RemoveSchedule, Firewall, WebRtc, Location, RegionTime, ServiceStartup, Ipv6, LegacyRegion,
    Languages, Environment, Proxy, WinHttp, ApplicationProxies, StopClient, Write, Remove,
    DisableBypass, StartClient, ConfirmRuntime
}
public sealed record RestoreResult(bool Complete, int Finished, Step? Pending, string? File, string Status);
public sealed record Preview(string Id,string Approval,IReadOnlyList<Step> Steps,bool SystemRecorded);

// The desktop preview binds only the detached implementation.
// The adapter must be idempotent, confirm each change and reject drift on replay.
public interface IRestoreTarget
{
    IReadOnlyDictionary<string,byte[]> ReadClient();
    bool Perform(Step step, Verified point,string? name,byte[]? payload);
    bool ValidateRoute(string node);
}

public sealed partial class SnapshotVault
{
    private sealed record Change(Step Step,string? Name=null,byte[]? Data=null);
    private sealed record Intent(string Id,string SnapshotHash,string Approval,RestoreTargets Targets,
        Dictionary<string,string> Before,string PlanHash);
    private string Pending => Child(Root,"restore-pending.json");
    private string PlanHash => Exists(Plan) ? Hash(File.ReadAllBytes(Plan)) : "";
    private static string Digest(object value) => Hash(JsonSerializer.SerializeToUtf8Bytes(value));

    private static List<Change> Steps(Verified p, RestoreTargets targets)
    {
        var jobs = new List<Change> { new(Step.RemoveSchedule) };
        if (p.SystemRecorded)
        {
            jobs.Add(new(Step.Firewall));
            if (p.Records.ContainsKey("webrtc-policies.json")) jobs.Add(new(Step.WebRtc));
            if (p.Records.ContainsKey("location.json")) jobs.Add(new(Step.Location));
            if (p.Records.ContainsKey("region-time.json")) jobs.Add(new(Step.RegionTime));
            jobs.Add(new(Step.ServiceStartup));
            jobs.Add(new(Step.Ipv6));
            if (!p.Records.ContainsKey("region-time.json")) jobs.Add(new(Step.LegacyRegion));
            jobs.Add(new(Step.Languages));
            jobs.Add(new(Step.Environment));
            jobs.Add(new(Step.Proxy));
            jobs.Add(new(Step.WinHttp,"winhttp.txt",Encoding.UTF8.GetBytes(Text(p.Records["winhttp.txt"]))));
            jobs.Add(new(Step.ApplicationProxies));
        }
        jobs.Add(new(Step.StopClient));
        jobs.AddRange(targets.Writes.Select(x=>new Change(Step.Write,x.Key,x.Value)));
        jobs.AddRange(targets.Remove.Select(x=>new Change(Step.Remove,x)));
        jobs.Add(new(Step.DisableBypass));
        if (targets.Rebuild) jobs.Add(new(Step.StartClient));
        jobs.Add(new(Step.ConfirmRuntime));
        return jobs;
    }

    private void ClearForRestore() => CheckConflicts(Root,enclosing);
    internal static void CheckConflicts(string Root,Guid? enclosing=null,bool recoveringRules=false)
    {
        if(enclosing!=null)
        {
            var job=Read(Child(Root,"guard-active.json"));
            var parent=new Identity(job["Pid"]!.GetValue<int>(),job["Birth"]!.GetValue<long>());
            Require(enclosing!=Guid.Empty && job.String("token")==enclosing.Value.ToString("N") &&
                job.String("kind")=="Reconfigure" && job.String("phase")=="preparing" &&
                parent.Alive() && !Expired(job,Environment.TickCount64),"Reconfiguration owner changed");
        }
        else Require(!Exists(Child(Root,"guard-active.json")),"Unresolved guard");
        if(!recoveringRules) Require(!Exists(Child(Root,"rule-update-pending.json")),"Rule recovery pending");
        foreach(var name in new[]{"reconfigure-active.json","nested-firewall.json"})
            Require(!Exists(Child(Root,name)),"Unresolved operation");
        var firewall=Child(Root,"pending-firewall.json");
        if (Exists(firewall))
        {
            string token=Read(firewall).String("token");
            Require(System.Text.RegularExpressions.Regex.IsMatch(token,@"\Aguard-[a-f0-9]{32}\z") &&
                File.Exists(Child(Root,token+".commit")),"Firewall recovery pending");
        }
        var drills=Child(Root,"tun-drills");
        if (Exists(drills))
        {
            CheckTree(drills);
            foreach(var dir in Directory.EnumerateDirectories(drills))
            {
                var guard=Child(dir,"guard.json");
                if (Exists(guard) && Read(guard).ContainsKey("Installation"))
                {
                    if (!Exists(Child(dir,"armed"))) continue;
                    Require(Exists(Child(dir,"ready")) && Exists(Child(dir,"done")) &&
                        Read(Child(dir,"recovery.json"))["success"]?.GetValue<bool>()==true,"Drill recovery pending");
                    continue;
                }
                if (!Exists(Child(dir,"ready")) || Exists(Child(dir,"done"))) continue;
                if (Exists(guard) && Read(guard)["kind"]?.GetValue<string>() is "node-outage" or "core-exit"
                    && !Exists(Child(dir,"armed"))) continue;
                var recovery=Child(dir,"recovery.json");
                Require(Exists(recovery) && Read(recovery)["success"]?.GetValue<bool>()==true,"Drill recovery pending");
            }
        }
        var settings=Child(Root,"gui/settings-transactions");
        if (Exists(settings))
        {
            CheckTree(settings);
            foreach (var folder in Directory.EnumerateDirectories(settings))
            {
                var file=Child(folder,"transaction.json");
                if (Exists(file)) Require(Read(file).String("phase") is "committed" or "rolled_back");
            }
        }
    }

    private (Verified Point,Intent Data) Prepare(string id,IRestoreTarget adapter,bool rescuing=false)
    {
        if(!rescuing) ClearForRestore();
        Require(!Exists(Pending),"Resume the existing transaction first");
        if(enclosing!=null) Require(id==Resolve());
        Resolve();
        var p=VerifyCore(id);
        var live=adapter.ReadClient();
        var generated=new HashSet<string>(Names);
        if (Exists(Plan) && Read(Plan)["generated_files"] is JsonArray files)
            foreach (var f in files) generated.Add(Relative(f!.GetValue<string>()));
        var targets=ClientMerge.Plan(p,live,generated,removeManagedChains:enclosing==null);
        var before=live.OrderBy(x=>x.Key,StringComparer.Ordinal).ToDictionary(x=>Relative(x.Key),x=>Hash(x.Value), Names);
        var hash=PlanHash;
        string approval=Digest(new {id,p.Fingerprint,targets,before,hash});
        return (p,new Intent(id,p.Fingerprint,approval,targets,before,hash));
    }

    public Preview Inspect(string id,IRestoreTarget adapter)
    {
        using var lease=store.Acquire();
        var (point,data)=Prepare(id,adapter);
        return new(id,data.Approval,Steps(point,data.Targets).Select(x=>x.Step).ToArray(),point.SystemRecorded);
    }

    public RestoreResult Execute(string id,string confirmed,string approval,IRestoreTarget adapter,Action<Step,int,int>? progress=null)
    {
        using var lease=store.Acquire();
        Require(id==confirmed);
        var (point,data)=Prepare(id,adapter);
        Require(approval==data.Approval,"Stale preview");
        return Start(point,data,adapter,progress);
    }

    // Called only from RecoverGuard while its exclusive operation lease is held.
    internal bool RescueOriginal(Verified original, IRestoreTarget adapter)
    {
        var guard=Read(Child(Root,"guard-active.json"));
        Require(guard.String("phase")=="recovering" && guard.String("kind")=="Reconfigure"
            && Reference(guard.String("snapshot"))==original.Id && original.Id==Resolve()
            && !Exists(Child(Root,"nested-firewall.json")) && !Exists(Child(Root,"pending-firewall.json")));
        if(Exists(Pending)) return ResumeLocked(original.Id,adapter).Complete;
        var (point,data)=Prepare(original.Id,adapter,true);
        Require(point.Fingerprint==original.Fingerprint);
        return Start(point,data,adapter).Complete;
    }

    private RestoreResult Start(Verified point,Intent data,IRestoreTarget adapter,Action<Step,int,int>? progress=null)
    {
        var id=point.Id;
        var bytes=JsonSerializer.SerializeToUtf8Bytes(data);
        var path=Child(Root,"restore-"+Guid.NewGuid().ToString("N")+".json");
        Atomic(path,bytes,false);
        Save(Pending,new {snapshot=Point(id),intent=Path.GetFileName(path),sha256=Hash(bytes),next=0,checkpoint=Digest(new {data.Approval,next=0})},false);
        return Continue(point,data,Read(Pending),adapter,progress);
    }

    public RestoreResult Resume(string confirmed,IRestoreTarget adapter,Action<Step,int,int>? progress=null)
    {
        using var lease=store.Acquire();
        ClearForRestore();
        return ResumeLocked(confirmed,adapter,progress);
    }
    private RestoreResult ResumeLocked(string confirmed,IRestoreTarget adapter,Action<Step,int,int>? progress=null)
    {
        var progressNode=Read(Pending);
        string id=Reference(progressNode.String("snapshot"));
        Require(id==confirmed);
        var file=Leaf(progressNode.String("intent"));
        Require(System.Text.RegularExpressions.Regex.IsMatch(file,@"\Arestore-[a-f0-9]{32}\.json\z"));
        byte[] bytes=File.ReadAllBytes(Child(Root,file));
        Require(Hash(bytes)==progressNode.String("sha256"));
        var data=JsonSerializer.Deserialize<Intent>(bytes)!;
        var point=VerifyCore(id);
        Require(data.Id==id && point.Fingerprint==data.SnapshotHash && data.PlanHash==PlanHash);
        return Continue(point,data,progressNode,adapter,progress);
    }

    private static void CheckInputs(Intent data,List<Change> steps,int next,IReadOnlyDictionary<string,byte[]> live)
    {
        var expected=new Dictionary<string,string>(data.Before,Names);
        foreach (var change in steps.Take(next))
            if (change.Step==Step.Write) expected[change.Name!]=Hash(change.Data!);
            else if (change.Step==Step.Remove) expected.Remove(change.Name!);
        var current=steps[next];
        foreach (var name in live.Keys.Union(expected.Keys,Names))
        {
            if (Names.Equals(name,"clash-verge.yaml") && current.Step is Step.StartClient or Step.ConfirmRuntime && data.Targets.Rebuild) continue;
            var actual=live.TryGetValue(name,out var bytes)?Hash(bytes):null;
            if (actual==expected.GetValueOrDefault(name)) continue;
            if (Names.Equals(name,current.Name) && (current.Step==Step.Remove && actual==null ||
                current.Step==Step.Write && actual==Hash(current.Data!))) continue;
            throw RestoreDrift.Throw("User edit detected during restore");
        }
    }

    private RestoreResult Continue(Verified point, Intent data, JsonObject progress, IRestoreTarget adapter, Action<Step, int, int>? report = null)
    {
        var steps=Steps(point,data.Targets);
        int index=progress["next"]!.GetValue<int>();
        Require(index>=0 && index<=steps.Count);
        Require(progress.String("checkpoint")==Digest(new {data.Approval,next=index}));
        for (;index<steps.Count;index++)
        {
            var change=steps[index];
            report?.Invoke(change.Step, index + 1, steps.Count);
            using var timer=Diagnostics.Timings.Start(Root,Guid.ParseExact(progress.String("intent")[8..40],"N"),"restore","step."+(index+1));
            var live=adapter.ReadClient();
            CheckInputs(data,steps,index,live);
            RestoreResult Failed() => new(false,index,change.Step,change.Name,"partial");
            try
            {
                if (change.Step==Step.ConfirmRuntime && data.Targets.Rebuild && adapter is IRuntimeWait clock)
                {
                    bool Ready()
                    {
                        var snapshot=adapter.ReadClient();
                        CheckInputs(data,steps,index,snapshot);
                        return ClientMerge.Ready(data.Targets,snapshot,adapter.ValidateRoute);
                    }
                    if (!RuntimeConfirmation.Wait(clock,Ready,
                        limit=>clock.ReloadCurrent(limit))) return Failed();
                }
                else
                {
                    if (change.Step==Step.ConfirmRuntime && data.Targets.Rebuild &&
                        !ClientMerge.Ready(data.Targets,live,adapter.ValidateRoute)) return Failed();
                    if (!adapter.Perform(change.Step,point,change.Name,change.Data)) return Failed();
                    if (change.Step == Step.DisableBypass) new Maintenance.BypassService(Root).DisableForRestore();
                }
                if (change.Step==Step.Write && (!adapter.ReadClient().TryGetValue(change.Name!,out var actual)
                    || Hash(actual)!=Hash(change.Data!))) return Failed();
                if (change.Step==Step.Remove && adapter.ReadClient().ContainsKey(change.Name!)) return Failed();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or TimeoutException)
            { return Failed(); }
            progress["next"]=index+1;
            progress["checkpoint"]=Digest(new {data.Approval,next=index+1});
            Save(Pending,progress);
            timer.Pass();
        }
        if (point.SystemRecorded)
        {
            Save(Child(Root,"configuration-applied.json"),new {
                configuration_id=progress.String("intent")[8..40],
                configuration_time=DateTimeOffset.Now.ToString("O"), network_tested=false
            });
        }
        var result=new RestoreResult(point.SystemRecorded,index,null,null,point.SystemRecorded?"complete":"system-not-recorded");
        Save(Child(Root,"restore-result.json"),result);
        AtomicReplacement.Retry(() => File.Delete(Pending));
        var intentPath=Child(Root,Leaf(progress.String("intent")));
        AtomicReplacement.Retry(() => File.Delete(intentPath));
        return result;
    }
}
