using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

using NetworkManager.Core.Maintenance;
namespace NetworkManager.Core.Diagnostics;

public enum Bucket { Performance, Jobs, Packages, Snapshots, Recovery, Browser, Other }
public record UsageRow(Bucket Category, int Count, long Bytes);
public record StorageSummary(UsageRow[] Rows, int Skipped, Metrics Performance);
public record SelectionRow(string Name, long Bytes);
public record CleanupPlan(Guid Token, SelectionRow[] Files, int Skipped, bool Limited);
public record CleanupResult(int Count, long Bytes, bool Incomplete);
public sealed class Storage(string root, Func<IReadOnlySet<Guid>> protectedIds, TimeProvider? time = null)
{
    readonly TimeProvider clock = time ?? TimeProvider.System;
    record Pending(Guid Token, long Start, Bucket Category, DateTimeOffset Cutoff, Fingerprint[] Files);
    Pending? pending;
    readonly object sync = new();
    static readonly Regex ConsoleLog = new(@"\Agui/jobs/([0-9a-f]{32})/(?:console|elevated)\.log\z");
    static readonly Regex Archive = new(@"\Apackages/([0-9a-f]{32})/((?:NetworkManager-[0-9]+\.[0-9]+\.[0-9]+-win-x64|clash-claude-network-[0-9]+\.[0-9]+\.[0-9]+-windows)\.zip)\z");
    static Bucket Classify(string name) => name.Split('/')[0] switch
    {
        "performance" => Bucket.Performance,
        "packages" => Bucket.Packages,
        "snapshots" or "baseline" => Bucket.Snapshots,
        "browser" => Bucket.Browser,
        "gui" when name.StartsWith("gui/browser-profile/") => Bucket.Browser,
        "gui" when name.StartsWith("gui/jobs/") => Bucket.Jobs,
        "rule-updates" or "app-updates" or "task-updates" or "verification-runs" or "reconfigure-runs" or "tun-drills" or "rule-preparations" => Bucket.Recovery,
        _ => Bucket.Other
    };
    Dictionary<string, FileInfo> Walk(Bucket? bucket, out int skipped)
    {
        var files = new Dictionary<string, FileInfo>();
        skipped = 0;
        string folder = bucket switch { Bucket.Jobs => "gui/jobs", Bucket.Performance => "performance", Bucket.Packages => "packages", _ => "" };
        string start = folder == "" ? root : Files.Child(root, folder);
        if (!Files.Exists(start)) return files;
        var stack = new Stack<string>(); stack.Push(start);
        while (stack.TryPop(out var dir))
        {
            try
            {
                Need(Files.Exists(dir));
                foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
                {
                    try
                    {
                        string name = Files.Relative(Path.GetRelativePath(root, entry));
                        Need(Files.Exists(Files.Child(root, name)));
                        if (Directory.Exists(entry)) stack.Push(entry);
                        else if (LocalFile.Regular(entry)) files.Add(name, new FileInfo(entry));
                    }
                    catch { skipped++; }
                }
            }
            catch { skipped++; }
        }
        return files;
    }
    public StorageSummary Inspect()
    {
        var files = Walk(null, out int skipped);
        return new(Enum.GetValues<Bucket>().Select(b =>
        {
            var rows = files.Where(p => Classify(p.Key) == b).ToArray();
            return new UsageRow(b, rows.Length, rows.Sum(p => p.Value.Length));
        }).ToArray(), skipped, Timings.Read(root));
    }
    Fingerprint[] Scan(Bucket bucket, DateTimeOffset cutoff, out int skipped)
    {
        Need(bucket is Bucket.Performance or Bucket.Jobs or Bucket.Packages);
        var files = Walk(bucket, out skipped);
        var reserved = protectedIds();
        var result = new List<Fingerprint>();
        JsonObject Read(string name) => Files.Json(LocalFile.Read(Files.Child(root, name), 65536));
        bool Old(string name) => files.TryGetValue(name, out var f) && f.LastWriteTimeUtc < cutoff.UtcDateTime;
        foreach (var (name, file) in files.OrderBy(x => x.Value.LastWriteTimeUtc).ThenBy(x => x.Key, StringComparer.Ordinal))
        {
            if (!Old(name)) continue;
            var match = bucket switch
            {
                Bucket.Jobs => ConsoleLog.Match(name),
                Bucket.Packages => Archive.Match(name),
                _ => Timings.Pattern.Match(name["performance/".Length..])
            };
            if (!match.Success || !Guid.TryParseExact(match.Groups[1].Value, "N", out var id) || id == Guid.Empty ||
                reserved.Contains(id)) continue;
            try
            {
                var stamp = LocalFile.Stamp(root, name);
                List<Fingerprint> group = [stamp];
                if (bucket == Bucket.Performance)
                {
                    if (Timings.Collect([file]) is not { Samples: > 0, Invalid: 0, Limited: false }) continue;
                }
                if (bucket == Bucket.Jobs)
                {
                    var status = name[..(name.LastIndexOf('/') + 1)] + "status.json";
                    if (!Old(status)) continue;
                    var row = Read(status);
                    if (row.Str("state") is not ("success" or "failed" or "cancelled" or "interrupted") ||
                        !DateTimeOffset.TryParse(row.Str("finished"), out var finished) || finished >= cutoff) continue;
                }
                if (bucket == Bucket.Packages)
                {
                    string digest = name + ".sha256", record = name[..(name.LastIndexOf('/') + 1)] + "result.json";
                    if (!Old(record) || !Old(digest)) continue;
                    var row = Read(record);
                    string filename = match.Groups[2].Value, sha = row.Str("sha256");
                    if (row.Str("id") != id.ToString("N") || row.Str("filename") != filename ||
                        !sha.Equals(stamp.Hash, StringComparison.OrdinalIgnoreCase) ||
                        Files.Text(LocalFile.Read(Files.Child(root, digest), 512)).Trim() != sha + "  " + filename) continue;
                    group.Add(LocalFile.Stamp(root, digest)); group.Add(LocalFile.Stamp(root, record));
                }
                if (group.Any(f => DateTime.FromFileTimeUtc(f.Time) >= cutoff.UtcDateTime)) continue;
                if (result.Count + group.Count > 198) break;
                result.AddRange(group);
                if (result.Count == 198) break;
            }
            catch { skipped++; }
        }
        return result.ToArray();
    }
    public CleanupPlan Preview(Bucket category, int days = 30)
    {
        lock (sync)
        {
            pending = null;
            Need(days is 7 or 30 or 90 or 180);
            var cutoff = clock.GetUtcNow().AddDays(-days);
            var files = Scan(category, cutoff, out var skipped);
            if (files.Length > 0) pending = new(Guid.NewGuid(), clock.GetTimestamp(), category, cutoff, files);
            return new(pending?.Token ?? Guid.Empty, files.Select(f => new SelectionRow(f.Name, f.Length)).ToArray(), skipped, files.Length == 198);
        }
    }
    public CleanupResult Confirm(Guid token)
    {
        lock (sync)
        {
            var p = pending; pending = null;
            if (p == null || p.Token != token || clock.GetElapsedTime(p.Start) >= TimeSpan.FromMinutes(5)) throw new InvalidDataException("请重新预览");
            var journal = new Journal(root);
            using var lease = journal.Enter(); journal.Available();
            Need(Scan(p.Category, p.Cutoff, out _).SequenceEqual(p.Files), "文件或任务状态已变化，未清理");
            int count = 0; long bytes = 0;
            foreach (var f in p.Files)
            {
                try { LocalFile.Remove(root, f); }
                catch { return new(count, bytes, true); }
                count++; bytes += f.Length;
            }
            return new(count, bytes, false);
        }
    }
}
