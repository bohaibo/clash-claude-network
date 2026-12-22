using System.Diagnostics;
using System.Text.Json.Nodes;
using static NetworkManager.Core.Recovery.Files;

namespace NetworkManager.Core.Recovery;

public enum GuardKind { Firewall, Reconfigure }
public enum Verdict { Waiting, Stale, Committed, RetryRequired, Recovered, EmergencyOnly, NotArmed }
public sealed record Identity(int Pid,long Birth)
{
    public static Identity Current()
    {
        using var process=Process.GetCurrentProcess();
        return new(process.Id,process.StartTime.ToUniversalTime().Ticks);
    }
    public bool Alive()
    {
        try
        {
            using var p=Process.GetProcessById(Pid);
            return !p.HasExited && p.StartTime.ToUniversalTime().Ticks==Birth;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }
}
public sealed record ApplyEvidence(string? ConfigurationId, string Node,string Region,string Snapshot,
    bool Success,bool LocallyVerified,string Action)
{
    public bool Fresh(string? previous,string node,string region,string id) =>
        Action=="apply" && Success && LocallyVerified && !string.IsNullOrWhiteSpace(ConfigurationId)
        && ConfigurationId!=previous && Node==node && Region==region && Snapshot==id;
}

public enum RescueAction { FirewallOnly, Restore, EmergencyFirewall, RestartCurrent, ConfirmBasicConnectivity }
public interface IRescue
{
    // Implementations must limit the lifetime of their own worker and return only after it stops.
    bool Run(RescueAction action,Verified original,TimeSpan limit);
}

public sealed partial class SnapshotVault
{
    public const int PreparationSeconds=180, FirewallSeconds=360, ReconfigureSeconds=1800;
    public const int RestoreSeconds=600, ApplySeconds=900, GuardReadySeconds=20;
    readonly Guid? enclosing;
    private string GuardFile => Child(Root,enclosing==null?"guard-active.json":"nested-firewall.json");
    SnapshotVault(SnapshotVault ownerVault,Guid token,bool watching=false):this(ownerVault.store,ownerVault.owner)
    {
        enclosing=token;
        using var lease=store.Acquire();
        if (!watching) ClearForRestore();
        else Require(Read(Child(Root,"guard-active.json")).String("token")==token.ToString("N"));
    }
    internal bool IsReconfiguration => enclosing!=null;
    internal SnapshotVault OwnedBy(Guid token)=>new(this,token);
    internal SnapshotVault ObserveNested(Guid outer)=>new(this,outer,true);

    public Guid StartGuard(string snapshot, GuardKind kind,Identity parent)
    {
        using var gate=store.Acquire();
        ClearForRestore();
        Require(Enum.IsDefined(kind) && !Exists(GuardFile) && parent.Pid>0 && parent.Birth>0);
        if(enclosing!=null)Require(kind==GuardKind.Firewall && snapshot==Resolve());
        var source=VerifyCore(snapshot);
        Require(source.SystemRecorded);
        if (kind==GuardKind.Reconfigure) Require(snapshot==Resolve());
        var token=Guid.NewGuid();
        Save(GuardFile,new {token=token.ToString("N"),snapshot=Point(snapshot),kind=kind.ToString(),
            parent.Pid,parent.Birth,phase="preparing",started=Environment.TickCount64,
            original=OriginalHash(Point(snapshot))},false);
        return token;
    }

    public void Arm(Guid token)
    {
        using var gate=store.Acquire();
        var job=Read(GuardFile);
        Require(job.String("token")==token.ToString("N") && job.String("phase")=="preparing"
            && job.String("kind")=="Firewall" && !Expired(job,Environment.TickCount64));
        job["phase"]="armed";
        job["started"]=Environment.TickCount64;
        Save(GuardFile,job);
    }

    public static bool Expired(JsonObject job,long now)
    {
        var duration=job.String("kind")=="Reconfigure" ? ReconfigureSeconds :
            job.String("phase")=="armed" ? FirewallSeconds : PreparationSeconds;
        long then=job["started"]!.GetValue<long>();
        return then<0 || now<then || now-then>=duration*1000L;
    }

    public void CommitGuard(Guid token)
    {
        using var gate=store.Acquire();
        var state=Read(GuardFile);
        Require(state.String("token")==token.ToString("N") && state.String("phase") is "armed" or "preparing"
            && !Expired(state,Environment.TickCount64));
        Require(state.String("kind")=="Reconfigure" || state.String("phase")=="armed");
        if(state.String("kind")=="Reconfigure")Require(!Exists(Child(Root,"nested-firewall.json")) && !Exists(Pending));
        VerifyCore(Reference(state.String("snapshot")));
        state["phase"]="committed";
        Save(GuardFile,state);
    }

    public Verdict RecoverGuard(Guid token,IRescue worker,bool request=false,bool lateFailure=false)
    {
        // Cross-process writer lock. Re-read the token after acquiring it.
        using var gate=store.Acquire();
        if (!Exists(GuardFile)) return Verdict.Stale;
        var job=Read(GuardFile);
        if (job.String("token")!=token.ToString("N")) return Verdict.Stale;
        var phase=job.String("phase");
        Require(phase is "committed" or "preparing" or "armed" or "recovering" or "failed" or "recovered" or "emergency");
        if (phase is "recovered" or "emergency" || (phase=="committed" && !lateFailure))
        {
            File.Delete(GuardFile);
            return phase=="committed"?Verdict.Committed:phase=="recovered"?Verdict.Recovered:Verdict.EmergencyOnly;
        }
        if (phase=="failed" && !request) return Verdict.RetryRequired;
        var parent=new Identity(job["Pid"]!.GetValue<int>(),job["Birth"]!.GetValue<long>());
        if ((phase is "preparing" or "armed") && !request && !Expired(job,Environment.TickCount64) && parent.Alive())
            return Verdict.Waiting;
        var id=Reference(job.String("snapshot"));
        var original=VerifyCore(id);
        Require(original.SystemRecorded && job.String("original")==OriginalHash(Point(id)));
        Require(job.String("kind") is "Firewall" or "Reconfigure");
        if(job.String("kind")=="Firewall" && phase=="preparing")
        {
            // No firewall mutation is permitted before the durable arm marker.
            Save(Child(Root,"guard-result.json"),new {token,success=false,full=false,scope="not-armed",network_tested=false});
            File.Delete(GuardFile);
            return Verdict.NotArmed;
        }
        job["phase"]="recovering";
        Save(GuardFile,job);
        bool Invoke(RescueAction action,int seconds)
        {
            try { return worker.Run(action,original,TimeSpan.FromSeconds(seconds)); }
            catch(Exception e) when(e is not OutOfMemoryException) { return false; }
        }
        bool full,success;
        if (job.String("kind")=="Firewall")
            full=success=Invoke(RescueAction.FirewallOnly,120);
        else
        {
            full=Invoke(RescueAction.Restore,300);
            success=(full || Invoke(RescueAction.EmergencyFirewall,120)) &&
                Invoke(RescueAction.RestartCurrent,80) && Invoke(RescueAction.ConfirmBasicConnectivity,45);
        }
        job["phase"]=!success?"failed":full?"recovered":"emergency";
        Save(GuardFile,job);
        Save(Child(Root,"guard-result.json"),new {token,success,full=full && job.String("kind")=="Reconfigure",
            scope=job.String("kind")=="Firewall"?"firewall":"reconfigure",network_tested=false});
        if (success) File.Delete(GuardFile);
        return !success?Verdict.RetryRequired:full?Verdict.Recovered:Verdict.EmergencyOnly;
    }

    public async Task<Verdict> Watch(Guid token,IRescue worker,CancellationToken cancellation=default)
    {
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                var verdict=RecoverGuard(token,worker);
                if (verdict!=Verdict.Waiting) return verdict;
            }
            catch (IOException e) when ((e.HResult & 65535) is 32 or 33) { }
            await Task.Delay(100,cancellation);
        }
    }
}
