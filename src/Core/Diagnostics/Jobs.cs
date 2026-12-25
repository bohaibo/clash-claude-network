using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

using NetworkManager.Core.Maintenance;
namespace NetworkManager.Core.Diagnostics;

public record Observation(Guid Id, Identity Worker, bool? Alive, bool? Children, bool? LockHeld,
    bool VerifiedOwner, bool ElevatedWrite, bool LocalRecovery, bool TerminalEvent, bool RecoveryPending);
public record Reconciled(JobState State, bool Busy, bool CanCancel);
public static class JobPolicy
{
    public static Reconciled Assess(Job job, Observation obs, DateTimeOffset now)
    {
        bool identity = obs.Id == job.Id && obs.Worker == job.Worker && obs.VerifiedOwner &&
            job.Worker.Pid > 0 && job.Worker.Birth > 0;
        if (!identity || obs.RecoveryPending || obs.Alive == null || obs.Children == null || obs.LockHeld == null)
            return new(JobState.Unverified, true, false);
        if (obs.Alive == true || obs.Children == true || obs.LockHeld == true)
        {
            bool canStop = obs.Alive == true && obs.Children == false && obs.LockHeld == false &&
                !obs.ElevatedWrite && !obs.LocalRecovery && !obs.TerminalEvent && !job.EndEvent &&
                job.Action is not (Operation.RecoverSettings or Operation.RecoverDrill or Operation.Reconfigure or Operation.Restore) &&
                job.StartedEvent && job.Exit == null && job.Finished == null;
            return new(JobState.Running, true, canStop);
        }
        if (!obs.TerminalEvent || !job.EndEvent)
            return new(JobState.Interrupted, true, false);
        var resolved = job.Resolve(now, _ => false);
        return new(resolved, resolved is JobState.Unverified or JobState.Interrupted, false);
    }
    public static Reconciled Cancel(Job job, Guid requested, Func<Observation> observe, Func<Identity, bool> stopExact, DateTimeOffset now)
    {
        Need(requested == job.Id && requested != Guid.Empty);
        var initial = observe();
        Need(Assess(job, initial, now).CanCancel && initial == observe(), "任务状态已变化");
        Need(stopExact(job.Worker), "未能确认任务退出");
        var final = observe();
        var state = Assess(job, final, now);
        Need(final == (initial with { Alive = false }) && state.State == JobState.Interrupted);
        return state with { Busy = false };
    }
}

public enum ApplyStage { Preflight, Compile, Baseline, Guard, Client, System, Firewall, Verify, Publish, Acceptance }

public sealed class JobHistory(string root)
{
    readonly Records logs = new(root);
    public Job Load(Guid id)
    {
        Need(id != Guid.Empty);
        var directory = Files.Child(logs.Folder(FolderKind.Jobs), id.ToString("N"));
        var job = Files.Json(LocalFile.Read(Files.Child(directory, "job.json"), 65536)).Deserialize<Job>()!;
        Need(job.Id == id && Enum.IsDefined(job.Action));
        return job;
    }
    public void Begin(Guid id, Operation action, DateTimeOffset started, bool authorized)
    {
        Need(id != Guid.Empty && Enum.IsDefined(action));
        Publish(id, dir =>
        {
            Files.Save(Files.Child(dir, "job.json"), new Job(id, action, Identity.Current(), started, started, null, null, true, false, false), false);
            Files.Save(Files.Child(dir, "status.json"), new { state = "running", started }, false);
            Append(dir, new { type = "start", action, started, authorized });
        });
    }

    // Only a complete directory with the final GUID is discoverable by Records.Recent.
    void Publish(Guid id, Action<string> prepare)
    {
        Need(id != Guid.Empty);
        var parent = Directory.CreateDirectory(logs.Folder(FolderKind.Jobs)).FullName;
        var destination = Files.Child(parent, id.ToString("N"));
        var stage = Directory.CreateDirectory(Files.Child(parent, "pending-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            prepare(stage);
            Directory.Move(stage, destination);
        }
        catch
        {
            try
            {
                foreach (var name in new[] { "job.json", "status.json", "events.jsonl" })
                    if (Files.Exists(Files.Child(stage, name))) LocalFile.Remove(stage, LocalFile.Stamp(stage, name));
                Directory.Delete(stage, false);
            }
            catch { /* Never follow unexpected links or remove unknown files. */ }
            throw;
        }
    }
    internal void Pulse(Guid id)
    {
        var job = Load(id);
        if (job.Worker != Identity.Current() || job.EndEvent || job.Finished != null || job.Exit != null) return;
        var dir = Files.Child(logs.Folder(FolderKind.Jobs), id.ToString("N"));
        Files.Save(Files.Child(dir, "job.json"), job with { Heartbeat = DateTimeOffset.UtcNow });
    }

    internal IDisposable KeepAlive(Guid id) => new Heartbeat(this, id);
    // Drain in-flight writes before the owner publishes a terminal record.
    sealed class Heartbeat : IDisposable
    {
        readonly object gate = new();
        readonly Timer timer;
        bool stopped;
        internal Heartbeat(JobHistory history, Guid id)
        {
            timer = new Timer(_ =>
            {
                lock (gate)
                {
                    if (stopped) return;
                    try { history.Pulse(id); }
                    catch (Exception ex) when (ex is not OutOfMemoryException) { }
                }
            }, null, 10000, 10000);
        }
        public void Dispose()
        {
            lock (gate) stopped = true;
            timer.Dispose();
        }
    }
    internal static JobFailure Classify(Exception error) => error switch
    {
        TimeoutException or OperationCanceledException => JobFailure.Timeout,
        UnauthorizedAccessException => JobFailure.Access,
        HttpRequestException => JobFailure.Network,
        InvalidDataException or JsonException => JobFailure.Validation,
        IOException => JobFailure.File,
        _ => JobFailure.Other
    };

    internal void End(Guid id, bool success, bool cancelled, JobDetail detail = JobDetail.None, JobFailure failure = JobFailure.None)
    {
        var job = Load(id);
        Need(job.Worker == Identity.Current() && !job.EndEvent);
        var finished = DateTimeOffset.UtcNow;
        string state = cancelled ? "cancelled" : success ? "success" : "failed";
        var dir = Files.Child(logs.Folder(FolderKind.Jobs), id.ToString("N"));
        try { Write(id, new { type = "end", state, finished }); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        Files.Save(Files.Child(dir, "status.json"), new { state, finished });
        Files.Save(Files.Child(dir, "job.json"), job with { Finished = finished, Heartbeat = finished, EndEvent = true, Exit = success ? 0 : 1, Cancelled = cancelled, Detail = detail, Failure = failure });
    }
    internal void Report(Guid id, ApplyStage stage)
    {
        try { Write(id, new { type = "apply-step", stage = stage.ToString(), at = DateTimeOffset.UtcNow }); }
        catch (Exception e) when (e is not OutOfMemoryException) { /* Progress never controls deployment or recovery. */ }
    }
    internal void ReportRestore(Guid id, Step step, int number, int total)
    {
        try { Write(id, new { type = "restore-step", step = step.ToString(), number, total, at = DateTimeOffset.UtcNow }); }
        catch (Exception e) when (e is not OutOfMemoryException) { /* Progress never controls recovery. */ }
    }
    internal void ReportStep(Guid id, string label, int number, int total)
    {
        try { Write(id, new { type = "job-step", label, number, total, at = DateTimeOffset.UtcNow }); }
        catch (Exception e) when (e is not OutOfMemoryException) { /* Progress never controls operations. */ }
    }
    internal void Write(Guid id, object row)
    {
        Append(Files.Child(logs.Folder(FolderKind.Jobs), id.ToString("N")), row);
    }
    static void Append(string directory, object row)
    {
        var path = Files.Child(directory, "events.jsonl");
        using var stream = LocalFile.Append(path);
        stream.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(row) + "\n"));
    }
    // Separate from the age-based console cleanup. Unknown files and pending references survive.
    internal void Retain(IReadOnlySet<Guid> keep, Func<Identity, bool?> active)
    {
        var jobs = new List<Job>();
        foreach (var id in logs.Recent(FolderKind.Jobs))
            try { jobs.Add(Load(id)); } catch { }
        foreach (var id in Records.Expired(jobs, keep, DateTimeOffset.UtcNow, active))
        {
            var dir = Files.Child(logs.Folder(FolderKind.Jobs), id.ToString("N"));
            try
            {
                var names = Directory.GetFileSystemEntries(dir).Select(p => Path.GetFileName(p)!).ToArray();
                if (names.Any(n => n is not ("status.json" or "events.jsonl" or "job.json" or "console.log" or "elevated.log"))) continue;
                var marks = names.Select(n => LocalFile.Stamp(dir, n)).ToArray();
                var job = Load(id);
                if (keep.Contains(id) || job != jobs.Single(j => j.Id == id) || active(job.Worker) != false) continue;
                foreach (var mark in marks.OrderBy(m => m.Name == "job.json")) LocalFile.Remove(dir, mark);
                Directory.Delete(dir, false);
            }
            catch { /* Leave unrecognized or in-use records intact. */ }
        }
    }
}
