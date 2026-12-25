using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

using NetworkManager.Core.Maintenance;
namespace NetworkManager.Core.Diagnostics;

public enum FolderKind { Jobs, Errors, Audits, Reconfigure, Drills, Performance, Diagnostics }
public enum JobFailure { None, Timeout, Access, Validation, File, Network, Other }
public enum JobDetail { None, AcceptanceFailed, RecoveryPending, ClientRestart, NeedsReview, Skipped, SyncFailed }
public enum JobState { Running, Success, Failed, Cancelled, Interrupted, Unverified }
public record Job(Guid Id, Operation Action, Identity Worker, DateTimeOffset Started, DateTimeOffset Heartbeat,
    DateTimeOffset? Finished, int? Exit, bool StartedEvent, bool EndEvent, bool Cancelled, JobDetail Detail = JobDetail.None)
{
    public JobFailure Failure { get; init; }
    public JobState Resolve(DateTimeOffset now, Func<Identity, bool?> alive)
    {
        if (!Enum.IsDefined(Action) || Id == Guid.Empty || !StartedEvent || Started > now) return JobState.Unverified;
        if (Finished == null || !EndEvent)
        {
            bool? running = alive(Worker);
            if (running == false) return JobState.Interrupted;
            if (running == true && !EndEvent && Finished == null && Exit == null && Heartbeat >= Started && Heartbeat <= now &&
                now - Heartbeat < TimeSpan.FromSeconds(30)) return JobState.Running;
            return JobState.Unverified;
        }
        if (Finished < Started || Finished > now || Exit == null) return JobState.Unverified;
        return Cancelled ? JobState.Cancelled : Exit == 0 ? JobState.Success : JobState.Failed;
    }
}

public sealed class Records(string root)
{
    public string Folder(FolderKind kind) => Files.Child(root, kind switch
    {
        FolderKind.Jobs => "gui/jobs",
        FolderKind.Errors => "errors",
        FolderKind.Audits => "verification-runs",
        FolderKind.Reconfigure => "reconfigure-runs",
        FolderKind.Drills => "tun-drills",
        FolderKind.Performance => "performance",
        FolderKind.Diagnostics => "diagnostics",
        _ => throw new InvalidDataException()
    });
    public Guid[] Recent(FolderKind kind)
    {
        var folder = Folder(kind);
        if (!Directory.Exists(folder)) return [];
        return new DirectoryInfo(folder).EnumerateDirectories().Where(d => !d.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
            Regex.IsMatch(d.Name, @"\A[a-f0-9]{32}\z")).OrderByDescending(d => d.LastWriteTimeUtc)
            .Select(d => Guid.ParseExact(d.Name, "N")).Where(id => id != Guid.Empty).ToArray();
    }
    static string Limit(string text, int chars, int lines)
    {
        var result = string.Join('\n', text.ReplaceLineEndings("\n").Split('\n').TakeLast(lines));
        if (result.Length <= chars) return result;
        int start = result.Length - chars;
        if (char.IsLowSurrogate(result[start])) start++;
        return result[start..];
    }
    string Dir(FolderKind kind, Guid id)
    {
        Need(id != Guid.Empty);
        return Files.Child(Folder(kind), id.ToString("N"));
    }
    static string Tail(string folder, string file, int chars, int lines)
    {
        var path = Files.Child(folder, file);
        if (!Files.Exists(path)) return "";
        return Limit(Encoding.UTF8.GetString(LocalFile.Read(path, chars * 4 + 4, true)), chars, lines);
    }
    public string Read(FolderKind kind, Guid id)
    {
        if (!Recent(kind).Contains(id)) return "";
        var folder = Dir(kind, id);
        return kind switch
        {
            FolderKind.Jobs => Limit(string.Join('\n', new[] { Tail(folder, "console.log", 30000, 200), Tail(folder, "elevated.log", 30000, 200) }
                .Where(x => x.Length != 0)), 30000, 200),
            FolderKind.Errors => Tail(folder, "error.log", 24000, 140),
            FolderKind.Drills => Tail(folder, "recovery.json", 24000, 140),
            FolderKind.Reconfigure => Tail(folder, "status.json", 24000, 140),
            FolderKind.Audits => Tail(folder, "result.json", 24000, 140),
            _ => throw new InvalidDataException()
        };
    }
    public sealed class EventCursor
    {
        readonly string path;
        readonly Queue<JsonObject> rows = new();
        long offset;
        (uint, uint, uint) identity;
        internal EventCursor(string path) => this.path = path;
        public JsonObject[] Read()
        {
            if (!Files.Exists(path)) { rows.Clear(); offset = 0; identity = default; return []; }
            var bytes = LocalFile.ReadLines(path, ref offset, ref identity, out bool reset);
            if (reset) rows.Clear();
            foreach (string line in Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    rows.Enqueue(Files.Json(Encoding.UTF8.GetBytes(line)));
                    if (rows.Count > 400) rows.Dequeue();
                }
                catch (Exception e) when (e is JsonException or InvalidDataException) { }
            }
            return rows.ToArray();
        }
    }
    public EventCursor Follow(Guid id) => new(Files.Child(Dir(FolderKind.Jobs, id), "events.jsonl"));

    public JsonObject[] Events(Guid id)
    {
        var rows = new List<JsonObject>();
        foreach (var line in Tail(Dir(FolderKind.Jobs, id), "events.jsonl", 800000, 1600).Split('\n'))
        {
            try { if (line.Length > 0) rows.Add(Files.Json(Encoding.UTF8.GetBytes(line))); } catch (JsonException) { } catch (InvalidDataException) { }
        }
        return rows.TakeLast(400).ToArray();
    }
    public void Event(Progress p)
    {
        Need(p.Id != Guid.Empty && Enum.IsDefined(p.Stage) && p.Status is "passed" or "failed" or "running");
        string dir = Files.Child(root, "gui/jobs/" + p.Id.ToString("N"));
        Directory.CreateDirectory(dir);
        using var output = LocalFile.Append(Files.Child(dir, "events.jsonl"));
        output.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type = "audit-step", p.Id, p.Number, p.Total, p.Completed, p.Status, p.Stage, at = DateTimeOffset.UtcNow }) + "\n"));
    }
    public void Complete(AuditRun run, DateTimeOffset started)
    {
        string dir = Directory.CreateDirectory(Files.Child(root, "gui/jobs/" + run.Id.ToString("N"))).FullName;
        var action = run.Coverage() == Coverage.Connectivity ? Operation.Verify : Operation.Audit;
        bool passed = run.Passed(run.Revision, Audit.Version, run.Simulated);
        var job = new Job(run.Id, action, Identity.Current(), started, run.At, run.At, passed ? 0 : 1, true, true, false);
        Files.Save(Files.Child(dir, "job.json"), job);
        Files.Save(Files.Child(dir, "status.json"), new { state = passed ? "success" : "failed", finished = run.At });
        Files.Atomic(Files.Child(dir, "console.log"), Encoding.UTF8.GetBytes(string.Join("\n", run.Reports.Select(r => Evidence.Name(r.Stage) + (r.Passed ? " · 通过" : " · 未通过")))));
        if (!passed)
        {
            string error = Directory.CreateDirectory(Files.Child(root, "errors/" + run.Id.ToString("N"))).FullName;
            Files.Atomic(Files.Child(error, "error.log"), Encoding.UTF8.GetBytes("未通过阶段 · " + (run.Failed?.ToString() ?? "证据不足")));
        }
    }
    public static Guid[] Expired(IEnumerable<Job> history, IReadOnlySet<Guid> reserved, DateTimeOffset now, Func<Identity, bool?> alive)
        => history.Where(j => !reserved.Contains(j.Id) && j.Finished != null && j.Worker.Pid > 0 && j.Worker.Birth > 0 &&
                j.Resolve(now, alive) is (JobState.Success or JobState.Failed or JobState.Cancelled) && alive(j.Worker) == false)
          .OrderByDescending(j => j.Finished).ThenBy(j => j.Id).Skip(30).Select(j => j.Id).ToArray();
    public AuditRun AuditRecord(Guid id) => new Evidence(root).Read(id);
    public Coverage Scope(Guid id)
    {
        var dir = Dir(FolderKind.Audits, id);
        if (!File.Exists(Files.Child(dir, "result.json"))) return Coverage.Partial;
        var data = Files.Read(Files.Child(dir, "result.json"));
        if (!data.ContainsKey("Reports")) return data.ContainsKey("stages") ? Coverage.Partial : Coverage.Legacy;
        return new Evidence(root).Read(id).Coverage();
    }
}
