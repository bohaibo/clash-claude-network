using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Maintenance;

// Keys are logical slots resolved by the adapter, never paths from a journal.
public interface ISlots
{
    byte[]? Read(string key);
    void Replace(string key, byte[]? expected, byte[]? value);
    void Verify(bool reload);
}
public sealed class AppRestoredException(Exception cause) : IOException("更新失败，已核对并恢复原程序文件", cause);

public sealed class Journal(string root)
{
    record Change(string Key, byte[]? Before, string? After, TaskBackup? Definition=null);
    record Plan(Guid Id, string Kind, Change[] Changes, bool Reload);
    record Pointer(Guid Id, string Hash);
    string At(string leaf) => Files.Child(root, leaf);
    sealed class Lease(FileStream first, FileStream second) : IDisposable
    {
        public void Dispose() { second.Dispose(); first.Dispose(); }
    }
    public IDisposable Enter()
    {
        FileStream Open(string name) => new(At(name), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var deployment = Open("deployment.lock");
        try { return new Lease(deployment, Open("operation.lock")); }
        catch { deployment.Dispose(); throw; }
    }
    public void BeforeRuleRecovery(Guid id)
    {
        Need(id!=Guid.Empty && Pending("rules")==id && Pending("app")==null && !Files.Exists(At("restore-pending.json")));
        SnapshotVault.CheckConflicts(root,recoveringRules:true);
    }
    public void BeforeSettingsRecovery(Guid id)
    {
        Need(id!=Guid.Empty && Pending("task")==id && Pending("rules")==null && Pending("app")==null && !Files.Exists(At("restore-pending.json")));
        SnapshotVault.CheckConflicts(root);
    }
    public void BeforeRestore()
    {
        Ready();
        SnapshotVault.CheckConflicts(root);
    }
    public void Available()
    {
        BeforeRestore();
        Need(!Files.Exists(At("restore-pending.json")), "先处理系统恢复记录");
    }
    static string Marker(string kind) => kind switch
    {
        "rules" => "rule-update-pending.json",
        "task" => "schedule-pending.json",
        "app" => "upgrade-pending.json",
        _ => throw new InvalidDataException()
    };
    public Guid? Pending(string kind) => Files.Exists(At(Marker(kind))) ? Files.Read(At(Marker(kind)))["Id"]!.GetValue<Guid>() : null;
    public void Ready()
    {
        foreach (var kind in new[] { "rules", "task", "app" }) Need(Pending(kind) == null, "先恢复未完成的事务");
    }
    static string? Hash(byte[]? value) => value == null ? null : Files.Hash(value);
    public void Commit(string kind, ISlots target, Dictionary<string, byte[]?> changes, bool reload, Action recheck)
    {
        Ready();
        var id = Guid.NewGuid();
        var folder = kind == "rules" ? "rule-updates" : kind + "-updates";
        Directory.CreateDirectory(At(folder));
        var path = At(folder + "/" + id.ToString("N"));
        Directory.CreateDirectory(path);
        var plan = new Plan(id, kind, changes.Select(x =>
        {
            var key=Files.Relative(x.Key);
            var before=target.Read(key);
            var backup=kind=="task" && key=="registration" && target is TaskSettings settings ? settings.CaptureRegistration(before):null;
            return new Change(key,before,Hash(x.Value),backup);
        }).ToArray(), reload);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(plan);
        Files.Atomic(Files.Child(path, "before.json"), bytes, false);
        var pointer = new Pointer(id, Files.Hash(bytes));
        recheck();
        Files.Save(At(Marker(kind)), pointer, false);
        try
        {
            foreach (var c in plan.Changes.Where(c => c.Key != "applied.json"))
            {
                Need(Hash(changes[c.Key]) == c.After);
                if (Hash(c.Before) != c.After) target.Replace(c.Key, c.Before, changes[c.Key]);
            }
            target.Verify(reload);
            foreach (var c in plan.Changes.Where(c => c.Key == "applied.json"))
                if (Hash(c.Before) != c.After) target.Replace(c.Key, c.Before, changes[c.Key]);
            foreach (var c in plan.Changes) Need(Hash(target.Read(c.Key)) == c.After);
            Files.Save(Files.Child(path, "committed.json"), pointer, false);
        }
        catch (Exception error)
        {
            bool restored = RecoverCore(kind, id, target);
            if (kind == "app" && restored) throw new AppRestoredException(error);
            throw;
        }
        File.Delete(At(Marker(kind)));
        PruneCommitted(folder, path);
    }
    void PruneCommitted(string folder, string keep)
    {
        try
        {
            var baseDir = At(folder);
            if (!Directory.Exists(baseDir)) return;
            var committed = Directory.EnumerateDirectories(baseDir)
                .Where(d =>
                {
                    if (!Guid.TryParseExact(Path.GetFileName(d), "N", out _) || (File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0)
                        return false;
                    var marker = Path.Combine(d, "committed.json");
                    return File.Exists(marker) && (File.GetAttributes(marker) & FileAttributes.ReparsePoint) == 0;
                })
                .OrderByDescending(d => string.Equals(d, keep, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(Directory.GetLastWriteTimeUtc)
                .Skip(1)
                .ToArray();
            foreach (var old in committed)
            {
                try { Directory.Delete(old, true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
    public void Recover(string kind, Guid id, ISlots target) => RecoverCore(kind, id, target);

    bool RecoverCore(string kind, Guid id, ISlots target)
    {
        Need(kind == "rules" || Pending("rules") == null);
        var marker = At(Marker(kind));
        var pointer = Files.Read(marker).Deserialize<Pointer>()!;
        Need(pointer.Id == id && id != Guid.Empty);
        var path = At((kind == "rules" ? "rule" : kind) + "-updates/" + id.ToString("N"));
        var bytes = File.ReadAllBytes(Files.Child(path, "before.json"));
        Need(Files.Hash(bytes) == pointer.Hash, "备份校验失败");
        var plan = JsonSerializer.Deserialize<Plan>(bytes)!;
        Need(plan.Id == id && plan.Kind == kind);
        string done = Files.Child(path, "committed.json");
        bool committed = Files.Exists(done);
        Need(!committed || Files.Read(done).Deserialize<Pointer>() == pointer);
        foreach (var c in plan.Changes)
        {
            var now = Hash(target.Read(Files.Relative(c.Key)));
            Need(now == c.After || !committed && now == Hash(c.Before), "发现后续改动，保留恢复记录");
        }
        if (!committed)
        {
            foreach (var c in plan.Changes.Reverse())
            {
                var now = target.Read(c.Key);
                if (c.Definition!=null)
                {
                    Need(kind=="task" && c.Key=="registration" && target is TaskSettings &&
                        (Hash(now)==c.After || Hash(now)==Hash(c.Before)));
                    ((TaskSettings)target).RestoreRegistration(now,c.Before,c.Definition);
                    continue;
                }
                if (Hash(now) == Hash(c.Before)) continue;
                Need(Hash(now) == c.After);
                target.Replace(c.Key, now, c.Before);
            }
            target.Verify(plan.Reload);
            foreach (var c in plan.Changes) Need(Hash(target.Read(c.Key)) == Hash(c.Before));
        }
        File.Delete(marker);
        return !committed;
    }
}

public sealed record ProfileInput(string Id, Request Request, Bundle Previous, string Generator, bool Linked = true);
public sealed record Inventory(string Active, string InputRevision, ProfileInput[] Profiles);
public interface IRuleTarget : ISlots
{
    Inventory Capture();
    void Validate(string id, Candidate candidate);
    Dictionary<string, byte[]?> Translate(Dictionary<string, byte[]?> writes) => writes;
}
public record UpdateResult(string State, Review[] Reviews, string? Ticket = null, bool SyncFailed = false, bool ChainSynced = false, DateTimeOffset? At = null);

public sealed class RuleJob(string root, IRuleTarget target, Func<Uri, CancellationToken, Task<byte[]>> read,
    Func<CancellationToken, Task>? sync = null)
{
    public const string Generator = "alpha5";
    public static UpdateResult? Last(string root)
    {
        string path=Files.Child(root,"last-check.json");
        if(!Files.Exists(path))return null;
        var row=Files.Read(path);
        var state=row["changed"]!.GetValue<bool>()?"已发布":row["traffic"]!.GetValue<bool>()?"仅流量":"无变化";
        bool hasTime=DateTimeOffset.TryParse(row["Utc"]?.GetValue<string>(),System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.RoundtripKind,out var at);
        return new(state,row["reviews"]!.Deserialize<Review[]>()!,SyncFailed:row["failed"]?.GetValue<bool>()==true,ChainSynced:row["chain"]?.GetValue<bool>()==true,At:hasTime?at:null);
    }
    record Approval(string Id, string Fingerprint, string Summary);
    public static (string Id, Review[] Changes)? PendingReview(string root)
    {
        string ticket = Files.Child(root, "review.json");
        string summary = Files.Child(root, "review-summary.json");
        if (!Files.Exists(ticket) || !Files.Exists(summary)) return null;
        try
        {
            var prior = Files.Read(ticket).Deserialize<Approval>()!;
            var document = File.ReadAllBytes(summary);
            Need(prior?.Id is { Length: 64 } && prior.Id.All(char.IsAsciiHexDigitLower) && prior.Summary == Files.Hash(document));
            var changes = Files.Json(document)["reviews"]?.Deserialize<Review[]>();
            return changes is { Length: > 0 } && changes.All(r => r != null) ? (prior!.Id, changes) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            return null;
        }
    }
    public static (string Id,Review[] Changes) ReviewTicket(string root)
    {
        using var lease = new Journal(root).Enter();
        var prior = Files.Read(Files.Child(root,"review.json")).Deserialize<Approval>()!;
        var document = File.ReadAllBytes(Files.Child(root,"review-summary.json"));
        Need(prior.Id.Length==64 && prior.Id.All(char.IsAsciiHexDigitLower) && prior.Summary == Files.Hash(document));
        return (prior.Id, Files.Json(document)["reviews"]!.Deserialize<Review[]>()!);
    }
    readonly Journal journal = new(root);
    string At(string name) => Files.Child(root, name);
    public void Recover(Guid id)
    {
        using var lease = journal.Enter();
        journal.BeforeRuleRecovery(id);
        journal.Recover("rules", id, target);
        File.Delete(At("review.json"));
        File.Delete(At("review-summary.json"));
    }
    public async Task<UpdateResult> Run(bool scheduled, string? approval = null, CancellationToken stop = default)
    {
        using var lease = journal.Enter();
        journal.Available();
        if (scheduled) Need(approval == null && Schedule.Load(root).Mode == "scheduled");
        var ticket = At("review.json");
        Approval? prior = null;
        if (Files.Exists(ticket))
        {
            try { prior = Files.Read(ticket).Deserialize<Approval>(); }
            catch (Exception e) when (e is InvalidDataException or JsonException) { prior = null; }
        }
        var snapshot = target.Capture();
        var revision = Digest(snapshot);
        var profiles = snapshot.Profiles.Where(p => p.Linked).ToArray();
        if (!profiles.Any(p => p.Id == snapshot.Active)) return new("关联已变化", []);
        Need(profiles.Count(p => p.Id == snapshot.Active) == 1 && profiles.Select(p => p.Id).Distinct(Files.Names).Count() == profiles.Length);
        foreach (var profile in profiles)
        {
            var script = profile.Request.PreviousScript;
            if (!script.Contains(ClientMerge.Marker)) continue;
            var wrapper = ClientMerge.Wrapper(script, json =>
            {
                var data = JsonNode.Parse(json.GetRawText())!.AsObject();
                Need(Policy.All(pair => JsonNode.DeepEquals(pair.Value, data[pair.Key])), "保护策略变化，需重新配置");
                var lists = profile.Previous.Lists;
                Need(data.Strings("domains").SequenceEqual(lists.Domains) && data.Strings("ips").SequenceEqual(lists.Ips) &&
                    data.Strings("privateDomains").SequenceEqual(lists.Private) && data.Strings(data.ContainsKey("lanSourceCidrs") ? "lanSourceCidrs" : "lanCidrs").SequenceEqual(lists.Lan));
            });
            Need(!wrapper.Suffix && wrapper.Node == Topology.Resolve(profile.Request).Node);
        }
        var operation=Guid.NewGuid();
        Bundle next;
        using(var clock=Diagnostics.Timings.Start(root,operation,"update","rules.prepare"))
        {
            try { next = await Bundle.Fetch(read,stop); clock.Pass(); }
            catch(OperationCanceledException){clock.Cancel();throw;}
        }
        Files.Save(At("sources-candidate.json"), next.Sources);
        var reviews = profiles.Select(p => Review.Compare(p.Previous, next, scheduled)).ToArray();
        void Check()
        {
            stop.ThrowIfCancellationRequested();
            Need(Digest(target.Capture()) == revision, "订阅、脚本或缓存已变化，请重新检查");
        }
        Check();
        var fingerprint = Digest(new { revision, next, Generator });
        bool large = reviews.Any(r => r.NeedsApproval);
        var summary = JsonSerializer.SerializeToUtf8Bytes(new { reviews, ids = profiles.Select(p => p.Id) });
        // Do not discard a pending review on transient fetch or validation errors.
        if (approval != null)
        {
            var current = PendingReview(root);
            bool valid = large && current?.Id == approval && prior == new Approval(approval, fingerprint, Files.Hash(summary));
            if (!valid && prior?.Id == approval)
            {
                File.Delete(ticket);
                File.Delete(At("review-summary.json"));
            }
            Need(valid, "审核已失效");
        }
        if (large && approval == null)
        {
            Files.Atomic(At("review-summary.json"),summary);
            var pending = new Approval(Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)), fingerprint,Files.Hash(summary));
            Files.Save(ticket, pending);
            return new("待审核", reviews, pending.Id);
        }
        File.Delete(ticket);
        File.Delete(At("review-summary.json"));
        var writes = new Dictionary<string, byte[]?>(Files.Names);
        bool reload = false, changed = false, traffic = false;
        void Stage(string name, byte[] bytes)
        {
            if (target.Read(name) is not { } current || !current.AsSpan().SequenceEqual(bytes)) writes.Add(name, bytes);
        }
        foreach (var p in profiles)
        {
            var review = reviews[Array.IndexOf(profiles, p)];
            var same = review.Domains.Added + review.Domains.Removed + review.Ips.Added + review.Ips.Removed == 0;
            var input = p.Request with { Rules = same ? p.Previous.Lists : next.Lists };
            var c = Compiler.Generate(input);
            target.Validate(p.Id, c);
            string id = Files.Leaf(p.Id);
            int count = writes.Count;
            Stage(id + ".js", Encoding.UTF8.GetBytes(c.Wrapper));
            if (c.Profile.Managed) Stage(id + ".source", JsonSerializer.SerializeToUtf8Bytes(c.Profile.Source));
            if (id == snapshot.Active) Stage(id + ".yaml", Encoding.UTF8.GetBytes(c.Yaml));
            Stage(id + ".version", Encoding.UTF8.GetBytes(Generator));
            if (writes.Count != count || p.Generator != Generator)
            {
                changed = true;
                reload |= id == snapshot.Active;
            }
            count = writes.Count;
            Stage(id + ".traffic", JsonSerializer.SerializeToUtf8Bytes(c.Profile.Traffic));
            traffic |= count != writes.Count;
        }
        Stage("applied.json", JsonSerializer.SerializeToUtf8Bytes(next.Sources));
        Check();
        using(var clock=Diagnostics.Timings.Start(root,operation,"update","rules.publish"))
        {
            var physical = target.Translate(writes);
            try
            {
                if (physical.Count > 0) journal.Commit("rules", target, physical, reload, Check);
                clock.Pass();
            }
            catch(OperationCanceledException){clock.Cancel();throw;}
        }
        bool chain = profiles.Any(p => p.Request.Choice.Front != null);
        bool failed = false;
        if (sync != null) try { await sync(stop); } catch { failed = true; }
        try { Files.Save(At("last-check.json"), new { Utc = DateTimeOffset.UtcNow, reviews, changed, traffic, failed, chain }); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* publication is already committed */ }
        return new(changed ? "已发布" : traffic ? "仅流量" : "无变化", reviews, SyncFailed: failed, ChainSynced: chain);
    }
}
