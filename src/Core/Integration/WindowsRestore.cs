using System.Text.Json.Nodes;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Integration.Check;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Integration;

// SnapshotVault controls checkpointing. A later privileged host supplies task ownership,
// the temporary-bypass store and the narrowly scoped core restart operation.
internal sealed class WindowsRestore(LocalStore store, EnvironmentView original, Func<bool> removeTask,
    Action<ImageId> restartCore) : IRestoreTarget, IRuntimeWait
{
    readonly WindowsClient client = new(original.Root, store, original.Core);
    readonly AsyncLocal<CancellationToken> activeStop = new();
    Dictionary<string, byte[]>? last;
    internal IDisposable UseCancellation(CancellationToken stop)
    {
        var previous = activeStop.Value;
        activeStop.Value = stop;
        return new Scope(this, previous);
    }
    sealed class Scope(WindowsRestore owner, CancellationToken previous) : IDisposable
    {
        public void Dispose() => owner.activeStop.Value = previous;
    }
    public IReadOnlyDictionary<string, byte[]> ReadClient() => last = client.Read();
    public long Milliseconds => Environment.TickCount64;
    public void Delay(int ms) => Thread.Sleep(ms);
    public int AgeMilliseconds
    {
        get
        {
            var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(Files.Child(original.Root, "clash-verge.yaml"));
            return (int)Math.Clamp(age.TotalMilliseconds, 0, int.MaxValue);
        }
    }
    public void RestartCurrentCore()
    {
        var now = WindowsClient.Discover(original.Root, true);
        That(now.Core.SameImage(original.Core));
        restartCore(now.Core);
    }
    public bool ReloadCurrent(TimeSpan limit)
    {
        var view = WindowsClient.Discover(original.Root, true);
        That(view.Core.Hash == original.Core.Hash && view.Core.Path == original.Core.Path);
        var yaml = Files.Text(client.Read()["clash-verge.yaml"]);
        var controller = new Controller(new WindowsChannel(view.Pipe, view.Core.Process), YamlCodec.Load(yaml).Str("secret"));
        using var timer = new CancellationTokenSource(limit);
        try { controller.Send(Call.Reload, timer.Token, yaml).GetAwaiter().GetResult(); return true; }
        catch (OperationCanceledException) { throw new TimeoutException(); }
    }
    public bool ValidateRoute(string node)
    {
        var config = YamlCodec.Load(client.Read().TryGetValue("clash-verge.yaml", out var bytes) ? Files.Text(bytes) : "");
        var group = config.Rows("proxy-groups").Single(g => g.Str("name") == Group);
        var rules = config.Strings("rules");
        int overseas = Array.IndexOf(rules, "GEOSITE,geolocation-!cn," + Group);
        int domestic = Array.IndexOf(rules, "RULE-SET,strict-cn-domain,DIRECT");
        return group.Strings("proxies").SequenceEqual([node]) && config.Str("mode") == "rule" && config.Str("find-process-mode") == "strict" &&
            overseas >= 0 && domestic > overseas && rules.Last() == "MATCH," + Group;
    }
    public bool Perform(Step step, Verified point, string? name, byte[]? payload) =>
        Perform(step, point, name, payload, activeStop.Value);
    public bool Perform(Step step, Verified point, string? name, byte[]? payload, CancellationToken stop)
    {
        string folder = Files.Child(store.Root, "snapshots/" + Files.Leaf(point.Id));
        var record = point.Records;
        switch (step)
        {
            case Step.RemoveSchedule: return removeTask();
            case Step.DisableBypass: return true; // SnapshotVault owns the durable switch file.
            case Step.WebRtc:
                var extensions = record.GetValueOrDefault("webrtc-auto-extensions.json") ?? record.GetValueOrDefault("webrtc-extensions.json");
                BrowserPolicy.Change(new MachinePolicies(), Files.Json(record["webrtc-policies.json"]),
                    extensions == null ? null : Files.Json(extensions), true);
                return true;
            case Step.ApplicationProxies: ApplicationProxies.Apply(point, true); return true;
            case Step.StopClient:
                if (original.Desktop != null) WindowsClient.Stop(original.Desktop, stop).GetAwaiter().GetResult();
                return WindowsClient.Desktop() == null;
            case Step.Write:
            case Step.Remove:
                That(WindowsClient.Desktop() == null && last != null && name != null);
                var before = last.GetValueOrDefault(name);
                if (before == null && payload == null) return true;
                if (before != null && payload != null && before.SequenceEqual(payload)) return true;
                client.Replace(name, before, payload);
                return true;
            case Step.StartClient:
                That(original.Desktop != null);
                if (WindowsClient.Desktop() == null) WindowsClient.Restart(original.Desktop);
                return true;
            case Step.ConfirmRuntime: return true;
            default:
                var operation = step == Step.Firewall ? NativeStep.Rollback : Enum.Parse<NativeStep>(step.ToString());
                WindowsSystem.Run(operation, folder, original.Core.Path, "SG", stop).GetAwaiter().GetResult();
                return true;
        }
    }
}
