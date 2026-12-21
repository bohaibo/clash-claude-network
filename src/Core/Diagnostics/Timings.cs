using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

using NetworkManager.Core.Maintenance;
namespace NetworkManager.Core.Diagnostics;

public record Statistic(string Action, string Stage, int Count, int Failed, int Cancelled, double Mean, double P95);
public record Metrics(int Samples, int Operations, int Invalid, bool Limited, Statistic[] Groups);
public sealed class Timings : IDisposable
{
    static readonly object Gate = new();
    static readonly HashSet<string> Actions = new("apply supplement restore snapshot update reconfigure audit verify discover other drill-recover".Split());
    static readonly HashSet<string> Labels = new(("client.discover client.select client.core_discovery client.prepare client.publish config.build " +
        "config.enhancement config.core_validation snapshot.backup snapshot.seal rules.prefetch rules.prepare rules.publish rules.update").Split());
    internal static readonly Regex Pattern = new(@"\A([0-9a-f]{32})\.[0-9]+(\.steps)?\.jsonl\z");
    static bool Valid(string action, string stage, bool step) => Actions.Contains(action) && (step ?
        Regex.IsMatch(stage, @"\Astep\.[1-9][0-9]{0,2}\z") : Labels.Contains(stage) ||
        Regex.IsMatch(stage, @"\Arules\.(download|parse)\.(domains|ips|privatedomains|lancidrs)\z"));
    readonly string root, action, stage;
    readonly Guid id;
    readonly long start = Stopwatch.GetTimestamp();
    int closed;
    string status = "failed";
    Timings(string root, Guid id, string action, string stage) => (this.root, this.id, this.action, this.stage) = (root, id, action, stage);
    public static Timings Start(string root, Guid id, string action, string stage) => new(root, id, action, stage);
    public void Pass() => status = "passed";
    public void Cancel() => status = "cancelled";
    public void Dispose()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        try
        {
            double elapsed_ms = Math.Round(Stopwatch.GetElapsedTime(start).TotalMilliseconds, 3);
            bool step = stage.StartsWith("step.");
            if (id == Guid.Empty || !Valid(action, stage, step)) return;
            string name = id.ToString("N") + "." + Environment.ProcessId + (step ? ".steps" : "") + ".jsonl";
            lock (Gate)
            {
                var dir = Directory.CreateDirectory(Files.Child(root, "performance")).FullName;
                var path = Files.Child(dir, name);
                using var output = LocalFile.Append(path);
                if (output.Length < 512 * 1024 - 256) output.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { action, stage, elapsed_ms, status }) + "\n"));
            }
        }
        catch { /* Diagnostic failure cannot change the operation result. */ }
    }
    public static Metrics Read(string root)
    {
        var dir = Files.Child(root, "performance");
        var paths = Directory.Exists(dir) ? new DirectoryInfo(dir).EnumerateFiles("*.jsonl").Where(p => Pattern.IsMatch(p.Name))
            .OrderByDescending(p => p.LastWriteTimeUtc).ThenBy(p => p.Name).Take(501).ToArray() : [];
        return Collect(paths);
    }
    internal static Metrics Collect(FileInfo[] paths)
    {
        var groups = new Dictionary<(string Action, string Stage), List<(double Value, string Status)>>();
        var operations = new HashSet<string>();
        int samples = 0, invalid = 0;
        bool limited = paths.Length > 500;
        foreach (var file in paths.Take(500))
        {
            if (samples + invalid >= 20000) { limited = true; break; }
            var match = Pattern.Match(file.Name);
            string text;
            try { text = Files.Text(LocalFile.Read(file.FullName, 512 * 1024)); }
            catch { invalid++; continue; }
            using var reader = new StringReader(text);
            if (text.Length == 0) invalid++;
            while (reader.ReadLine() is { } line)
            {
                if (samples + invalid >= 20000) { limited = true; break; }
                try
                {
                    var row = Files.Json(Encoding.UTF8.GetBytes(line));
                    string action = row.Str("action"), stage = row.Str("stage"), status = row.Str("status");
                    double value = row["elapsed_ms"]!.GetValue<double>();
                    Need(match.Success && row.Count == 4 && Valid(action, stage, match.Groups[2].Success) &&
                        status is "passed" or "failed" or "cancelled" && value is >= 0 and <= 1e12);
                    if (!groups.TryGetValue((action, stage), out var series)) groups[(action, stage)] = series = new();
                    series.Add((value, status)); operations.Add(match.Groups[1].Value); samples++;
                }
                catch { invalid++; }
            }
        }
        var rows = groups.Select(pair =>
        {
            var values = pair.Value.OrderBy(v => v.Value).ToArray();
            return new Statistic(pair.Key.Action, pair.Key.Stage, values.Length, values.Count(v => v.Status == "failed"),
                values.Count(v => v.Status == "cancelled"), Math.Round(values.Average(v => v.Value), 2), values[(int)Math.Ceiling(values.Length * .95) - 1].Value);
        }).OrderByDescending(r => r.Mean).ThenBy(r => r.Action).ThenBy(r => r.Stage).ToArray();
        return new(samples, operations.Count, invalid, limited, rows);
    }
}
