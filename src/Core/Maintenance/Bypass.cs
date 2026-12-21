using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Integration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Maintenance;

public sealed partial record PrivateGroup
{
    public PrivateGroup Normalize()
    {
        string name = Name.Trim(), note = Note.Replace("\r\n", "\n").Trim();
        Need(name.EnumerateRunes().Count() is > 0 and <= 60 && !name.Any(char.IsControl), "名称须为 1–60 个字符");
        Need(note.EnumerateRunes().Count() <= 240 && !note.Any(c => char.IsControl(c) && c != '\n'), "备注格式无效");
        static IEnumerable<string> Lines(string[] values) => values.Select(v => v.Trim()).Where(v => v.Length > 0);
        static string Domain(string s)
        {
            s = s.ToLowerInvariant().TrimEnd('.');
            return s.StartsWith("*.") ? "+" + s[1..] : s.StartsWith('.') ? "+" + s : s;
        }
        var clean = new PrivateGroup(Id.Trim().ToLowerInvariant(), name, Enabled,
            Lines(Ips).Select(s => Networks.Net(s).ToString()).Distinct().ToArray(),
            Lines(Domains).Select(Domain).Distinct().ToArray(),
            Lines(Processes).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), note);
        Need(Networks.Temporary([clean.Rule with { Enabled = true }]) != null, "每组至少需要一条有效规则");
        return clean;
    }
}

public record BypassView(string Revision, PrivateGroup[] Groups)
{
    public Direct[] Rules => Groups.Select(g => g.Rule).ToArray();
}
public record BypassCommit(BypassView State, bool Published, CleanupReport? Cleanup);
public sealed class BypassService(string root, IRuleFiles? client = null,
    Func<Direct[], Direct[], CancellationToken, Task<CleanupReport>>? cleanup = null)
{
    internal const string Key = "direct-bypass.json", RetryKey = "direct-cleanup.json";
    record Pending(string Revision, string Configuration, Direct[] Before, Direct[] After);
    public async Task<CleanupReport> RetryCleanup(string revision, CancellationToken stop = default)
    {
        var journal = new Journal(root);
        using var lease = journal.Enter();
        journal.Available();
        var path = Files.Child(root, RetryKey);
        var pending = Files.Read(path).Deserialize<Pending>()!;
        var state = Load();
        Need(state.Revision == revision && pending.Revision == revision && Digest(state.Rules) == Digest(pending.After));
        var plan = Files.Read(Files.Child(root, "plan.json"));
        Need(pending.Configuration == plan.Str("configuration_id") && plan["locally_verified"]?.GetValue<bool>() == true);
        Networks.Temporary(pending.Before);
        var current = new RuleFiles(root, client ?? throw new InvalidDataException()).Capture();
        Need(current.Profiles.Count(p => p.Id == current.Active) == 1);
        return await Clean(pending, stop);
    }
    async Task<CleanupReport> Clean(Pending pending, CancellationToken stop)
    {
        try
        {
            var report = await (cleanup ?? throw new InvalidDataException())(pending.Before, pending.After, stop);
            if (report.Complete) File.Delete(Files.Child(root, RetryKey));
            return report;
        }
        catch { return new(0, 0, false, false); }
    }
    record Document(int Version, Guid Change, PrivateGroup[] Groups);
    static readonly JsonSerializerOptions Format = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    string PathName => Files.Child(root, Key);
    static PrivateGroup[] Check(IEnumerable<PrivateGroup> source)
    {
        var groups = source.Take(31).Select(g => g.Normalize()).ToArray();
        Networks.Temporary(groups.Select(g => g.Rule).ToArray());
        return groups;
    }
    public BypassView Load()
    {
        if (!Files.Exists(PathName)) return new(Digest(Array.Empty<byte>()), []);
        var bytes = Diagnostics.LocalFile.Read(PathName, 4 * 1024 * 1024);
        var doc = Files.Json(bytes).Deserialize<Document>(Format)!;
        Need(doc.Version == 1 && doc.Change != Guid.Empty);
        return new(Files.Hash(bytes), Check(doc.Groups));
    }
    internal Request Bind(Request input) => Files.Exists(PathName) ? input with { Bypass = Load().Rules } : input;
    static byte[] Encode(PrivateGroup[] groups)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Document(1, Guid.NewGuid(), groups), Format);
        Need(bytes.Length <= 4 * 1024 * 1024);
        return bytes;
    }
    // Caller owns the restore transaction. Never hot-reload the outgoing profile here.
    internal void DisableForRestore()
    {
        var state = Load();
        File.Delete(Files.Child(root, RetryKey));
        if (!state.Groups.Any(g => g.Enabled)) return;
        var bytes = Encode(state.Groups.Select(g => g with { Enabled = false }).ToArray());
        Need(Load().Revision == state.Revision);
        Files.Atomic(PathName, bytes);
        Need(Load().Revision == Files.Hash(bytes));
    }
    public Task<BypassCommit> Import(string revision, PrivateGroup[] incoming, bool switches, CancellationToken stop = default)
        => Save(revision, PrivateSync.Merge(Load().Groups, incoming, switches), stop);
    public async Task<BypassCommit> Save(string revision, IEnumerable<PrivateGroup> edits, CancellationToken stop = default)
    {
        var journal = new Journal(root);
        using var lease = journal.Enter();
        journal.Available();
        var before = Load();
        void Current() => Need(Load().Revision == revision, "分组已变化，请刷新后重新编辑");
        Current();
        var groups = Check(edits);
        var bytes = Encode(groups);
        var next = new BypassView(Files.Hash(bytes), groups);
        stop.ThrowIfCancellationRequested();
        string plan = Files.Child(root, "plan.json");
        if (!Files.Exists(plan))
        {
            Current();
            Need(!Files.Exists(plan));
            Files.Atomic(PathName, bytes, Files.Exists(PathName));
            Need(Load().Revision == next.Revision);
            return new(next, false, null);
        }
        var target = new RuleFiles(root, client ?? throw new InvalidDataException("缺少已配置客户端"));
        var image = target.Capture();
        Need(image.Profiles.Count(p => p.Id == image.Active) == 1 && image.Profiles.Length == client.Context().Links.Length);
        var writes = new Dictionary<string, byte[]?>(Files.Names);
        foreach (var p in image.Profiles)
        {
            stop.ThrowIfCancellationRequested();
            var c = Compiler.Generate(p.Request with { Bypass = next.Rules, RefreshBypass = true });
            target.Validate(p.Id, c);
            writes.Add(p.Id + ".js", Encoding.UTF8.GetBytes(c.Wrapper));
            if (c.Profile.Managed) writes.Add(p.Id + ".source", JsonSerializer.SerializeToUtf8Bytes(c.Profile.Source));
            if (p.Id == image.Active) writes.Add(p.Id + ".yaml", Encoding.UTF8.GetBytes(c.Yaml));
        }
        var physical = target.Translate(writes);
        physical.Add(Key, bytes);
        var previous = image.Profiles.Single(p => p.Id == image.Active).Request.Bypass ?? [];
        var pending = new Pending(next.Revision, Files.Read(plan).Str("configuration_id"), previous, next.Rules);
        physical.Add(RetryKey, JsonSerializer.SerializeToUtf8Bytes(pending));
        journal.Commit("rules", target, physical, true, () =>
        {
            stop.ThrowIfCancellationRequested();
            Current();
            Need(target.Capture().InputRevision == image.InputRevision, "订阅或关联已变化");
        });
        return new(next, true, await Clean(pending, stop));
    }
}
