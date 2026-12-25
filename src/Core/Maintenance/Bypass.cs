using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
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

public static class BypassInput
{
    static readonly string[] RejectedExtensions = [".dll", ".bat", ".lnk", ".msi", ".com", ".cmd"];
    static readonly Regex ExeBoundary = new(@"(?<=\.exe)\s+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool IsBlockedProcess(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        string trimmed = processName.Trim().Trim('"', '\'');
        if (trimmed.Contains('\\') || trimmed.Contains('/'))
        {
            trimmed = Path.GetFileName(trimmed.Replace('/', '\\'));
        }
        if (Networks.IsBlockedProcess(trimmed)) return true;
        if (!trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
            Networks.IsBlockedProcess(trimmed + ".exe")) return true;
        return false;
    }

    public static string[] SplitProcessInputs(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        var results = new List<string>();
        var segments = raw.Split(['\r', '\n', ',', '，', ';', '；', '、'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var segment in segments)
        {
            if (segment.Contains('"'))
            {
                int pos = 0;
                while (pos < segment.Length)
                {
                    while (pos < segment.Length && char.IsWhiteSpace(segment[pos])) pos++;
                    if (pos >= segment.Length) break;
                    if (segment[pos] == '"')
                    {
                        int end = segment.IndexOf('"', pos + 1);
                        string token = end >= 0 ? segment[(pos + 1)..end] : segment[(pos + 1)..];
                        token = token.Trim();
                        if (token.Length > 0) results.Add(token);
                        pos = end >= 0 ? end + 1 : segment.Length;
                    }
                    else
                    {
                        int nextQuote = segment.IndexOf('"', pos);
                        string remainder = (nextQuote >= 0 ? segment[pos..nextQuote] : segment[pos..]).Trim();
                        if (remainder.Length > 0) AppendUnquotedProcessSegment(remainder, results);
                        pos = nextQuote >= 0 ? nextQuote : segment.Length;
                    }
                }
            }
            else
            {
                AppendUnquotedProcessSegment(segment, results);
            }
        }
        return results.ToArray();
    }

    static void AppendUnquotedProcessSegment(string segment, List<string> results)
    {
        var pieces = ExeBoundary.Split(segment);
        foreach (var rawPiece in pieces)
        {
            var piece = rawPiece.Trim();
            if (piece.Length == 0) continue;
            bool hasSlash = piece.Contains('\\') || piece.Contains('/');
            bool endsWithExe = piece.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
            if (!hasSlash && !endsWithExe && piece.Any(char.IsWhiteSpace))
            {
                results.AddRange(piece.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            }
            else
            {
                results.Add(piece);
            }
        }
    }

    public static string[] SplitSimpleInputs(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        return raw.Split(['\r', '\n', ',', '，', ';', '；', '、', ' ', '\t'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public static bool TryNormalizeProcess(string raw, out string normalized, out string error)
    {
        normalized = "";
        error = "";
        string trimmed = raw.Trim().Trim('"', '\'');
        if (trimmed.Length == 0)
        {
            error = "请输入有效的程序名或 .exe 文件名。";
            return false;
        }
        string candidate = (trimmed.Contains('\\') || trimmed.Contains('/'))
            ? Path.GetFileName(trimmed.Replace('/', '\\'))
            : trimmed;
        if (candidate.Length == 0)
        {
            error = $"无法从「{raw.Trim()}」提取程序文件名。";
            return false;
        }
        if (!candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            string ext = Path.GetExtension(candidate);
            if (RejectedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
            {
                error = "请选择 .exe 可执行程序文件";
                return false;
            }
            candidate += ".exe";
        }
        if (Networks.IsBlockedProcess(candidate))
        {
            error = $"出于防漏流保护，浏览器、代理内核或系统关键进程（{candidate}）不能设为直连。";
            return false;
        }
        try
        {
            _ = Networks.Temporary([new Direct("check", [], [], [candidate], true)]);
            normalized = candidate;
            return true;
        }
        catch (InvalidDataException)
        {
            error = $"进程名「{raw.Trim()}」格式无效：仅支持英文字母、数字、空格、点、下划线和连字符，并以 .exe 结尾。";
            return false;
        }
    }

    public static bool TryNormalizeDomain(string raw, out string normalized, out string error)
    {
        normalized = "";
        error = "";
        string s = raw.Trim();
        if (s.Length == 0)
        {
            error = "请输入有效的域名。";
            return false;
        }
        if (s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) s = s[8..];
        else if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) s = s[7..];
        int cut = s.IndexOfAny(['/', '?', '#']);
        if (cut >= 0) s = s[..cut];
        int colon = s.IndexOf(':');
        if (colon >= 0) s = s[..colon];
        string candidate = s.ToLowerInvariant().TrimEnd('.');
        if (candidate.StartsWith("*.")) candidate = "+" + candidate[1..];
        else if (candidate.StartsWith('.')) candidate = "+" + candidate;
        try
        {
            _ = Networks.Temporary([new Direct("check", [], [candidate], [], true)]);
            normalized = candidate;
            return true;
        }
        catch (InvalidDataException ex)
        {
            error = ex.Message.Contains("冲突", StringComparison.Ordinal)
                ? $"域名「{candidate}」属于受保护的海外服务范围，不能设为直连。"
                : $"域名「{raw.Trim()}」格式无效，请输入如 baidu.com 或 +.example.com。";
            return false;
        }
    }

    public static bool TryNormalizeIp(string raw, out string normalized, out string error)
    {
        normalized = "";
        error = "";
        string trimmed = raw.Trim();
        try
        {
            string canonical = Networks.Net(trimmed).ToString();
            _ = Networks.Temporary([new Direct("check", [canonical], [], [], true)]);
            normalized = canonical;
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or OverflowException)
        {
            error = $"IP 或网段「{trimmed}」无效或不在允许范围内（仅支持 IPv4，前缀 /16–/32，且不能覆盖保留网段）。";
            return false;
        }
    }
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
