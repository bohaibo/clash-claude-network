using NetworkManager.Core.Configuration;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Integration;

// A preview is never a grant to modify the machine. Saving invalidates pending reads.
public sealed class ConfigurationReview(TimeProvider? clock = null)
{
    public static (string Manual, string Entries) Proxy(string? enabled, string? server, string? pac)
    {
        string state = enabled switch { "1" => "开启", "0" or "未设置" => "关闭", _ => "未能确认" };
        string values = server == null || pac == null || server.Contains("未验证") || pac.Contains("未验证")
            ? "未能确认" : server == "未设置" && pac == "未设置" ? "未设置" : "已设置";
        return (state, values);
    }
    public static string Firewall(IReadOnlyDictionary<string, bool?> profiles)
    {
        if (profiles.Count != 3 || new[] { "Private", "Domain", "Public" }.Any(key => !profiles.TryGetValue(key, out var blocked) || blocked == null))
            return "未能确认";
        return profiles.Values.Count(x => x == true) switch { 3 => "开启", 0 => "关闭", _ => "部分开启" };
    }

    readonly TimeProvider time = clock ?? TimeProvider.System;
    readonly object gate = new();
    long generation;
    long started;
    string? fingerprint;
    Candidate? candidate;
    public bool Fresh
    {
        get { lock (gate) return candidate != null && time.GetElapsedTime(started) <= TimeSpan.FromSeconds(30); }
    }
    public void Invalidate()
    {
        lock (gate) { generation++; candidate = null; fingerprint = null; }
    }
    public async Task<Candidate> Refresh(Func<CancellationToken, Task<Request>> read, CancellationToken stop = default)
    {
        long version;
        lock (gate) { version = ++generation; candidate = null; fingerprint = null; }
        stop.ThrowIfCancellationRequested();
        var request = await read(stop).WaitAsync(stop).ConfigureAwait(false);
        string revision = Digest(request);
        var result = await Task.Run(() => Compiler.Generate(request), stop).ConfigureAwait(false);
        lock (gate)
        {
            stop.ThrowIfCancellationRequested();
            Need(version == generation && result.Fingerprint == revision, "预览已被后续操作替代");
            candidate = result;
            started = time.GetTimestamp();
            fingerprint = revision;
            return result;
        }
    }
    public Candidate Confirm(Request current)
    {
        lock (gate)
        {
            Need(Fresh && fingerprint == Digest(current) && Compiler.Matches(current, candidate!), "配置已变化，需要重新预览");
            var approved = candidate!;
            Invalidate();
            return approved;
        }
    }
}
