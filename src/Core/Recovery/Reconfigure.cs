using static NetworkManager.Core.Recovery.Files;

namespace NetworkManager.Core.Recovery;

public sealed record ReconfigureRequest(string Snapshot,string Node,string Subscription,string Region,string? PreviousId);
public sealed record ReconfigureResult(bool Applied, Verdict Guard, bool NetworkVerified=false);

public interface IReconfigureWorker : IRescue
{
    // All run methods are owned operations. Cancellation must stop the owned worker, not another PID.
    bool CanSelectExact(ReconfigureRequest request);
    Task<bool> StartWatcher(Guid token,CancellationToken stop);
    Task<bool> RestoreOriginal(Guid token,ReconfigureRequest request,CancellationToken stop);
    Task<ApplyEvidence> Apply(Guid token,ReconfigureRequest request,CancellationToken stop);
    Task StopOwnedWorker(Guid token);
}

public sealed partial class SnapshotVault
{
    public async Task<ReconfigureResult> Reconfigure(ReconfigureRequest job, IReconfigureWorker worker,
        CancellationToken stop=default)
    {
        Require(job.Snapshot==Default() && job.Node.Length>0 && job.Subscription.Length>0
            && job.Region.Length==2 && worker.CanSelectExact(job));
        stop.ThrowIfCancellationRequested();
        var token=StartGuard(job.Snapshot,GuardKind.Reconfigure,Identity.Current());
        bool ready=false;
        Task? running=null;
        async Task<T> Timed<T>(Func<CancellationToken,Task<T>> action,int limit,CancellationToken cancellation)
        {
            using var bounded=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            bounded.CancelAfter(TimeSpan.FromSeconds(limit));
            var token=bounded.Token;
            var task=Task.Run(()=>action(token),token);
            running=task;
            return await task.WaitAsync(token);
        }
        try
        {
            ready=await Timed(c=>worker.StartWatcher(token,c),GuardReadySeconds,stop);
            if (!ready) throw new InvalidOperationException("Watcher not ready");
            Require(await Timed(c=>worker.RestoreOriginal(token,job,c),RestoreSeconds,stop));
            Require(worker.CanSelectExact(job),"Selection changed");
            var evidence=await Timed(c=>worker.Apply(token,job,c),ApplySeconds,stop);
            Require(evidence.Fresh(job.PreviousId,job.Node,job.Region,job.Snapshot),"Stale apply result");
            stop.ThrowIfCancellationRequested();
            CommitGuard(token);
        }
        catch (Exception)
        {
            // Do not race a still-running worker. If it cannot be stopped the marker remains.
            await worker.StopOwnedWorker(token).WaitAsync(TimeSpan.FromSeconds(15));
            if(running is {IsCompleted:false})
            {
                // A non-cooperative write must be left to the independent supervisor after worker exit.
                await Task.WhenAny(running,Task.Delay(TimeSpan.FromSeconds(15)));
                Require(running.IsCompleted,"Reconfiguration worker still active");
            }
            if (!ready)
            {
                using var lease=store.Acquire();
                if (Exists(GuardFile) && Read(GuardFile).String("token")==token.ToString("N")) File.Delete(GuardFile);
                return new(false,Verdict.Stale);
            }
            return new(false, RecoverGuard(token,worker,request:true));
        }
        var verdict=RecoverGuard(token,worker);
        if (verdict==Verdict.Stale) verdict=Verdict.Committed;
        return new(true,verdict);
    }


}

public interface IRuntimeWait
{
    long Milliseconds {get;}
    void Delay(int ms);
    int AgeMilliseconds {get;}
    void RestartCurrentCore();
    bool ReloadCurrent(TimeSpan limit);
}

public static class RuntimeConfirmation
{
    public static bool Wait(IRuntimeWait clock,Func<bool> ready,Func<TimeSpan,bool> reload)
    {
        long start=clock.Milliseconds;
        long Left()=>90000-(clock.Milliseconds-start);
        bool restarted=false,settled=false;
        while (Left()>0)
        {
            try
            {
                if (ready())
                {
                    if (!settled && clock.AgeMilliseconds is >=0 and <1500)
                    {
                        settled=true;
                        clock.Delay((int)Math.Min(Left(),1500-clock.AgeMilliseconds));
                        if (Left()<=0 || !ready()) continue;
                    }
                    if (Left()>0 && reload(TimeSpan.FromMilliseconds(Math.Min(15000,Left()))) && Left()>=0) return true;
                }
            }
            catch (TimeoutException)
            {
                if (!restarted && Left()>15000)
                {
                    restarted=true;
                    clock.RestartCurrentCore();
                }
            }
            catch (InvalidDataException e) when (RestoreDrift.IsDrift(e)) { throw; }
            catch (Exception e) when (e is InvalidDataException or IOException or InvalidOperationException or
                KeyNotFoundException or FormatException or YamlDotNet.Core.YamlException) { }
            if (Left()>0) clock.Delay((int)Math.Min(500,Left()));
        }
        return false;
    }
}
