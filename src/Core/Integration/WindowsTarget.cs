using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Integration.Check;

namespace NetworkManager.Core.Integration;

// Composition requires a privileged, independent watch process. Preview has no such composition root.
internal sealed class WindowsTarget(LocalStore store, EnvironmentView expected, string region,
    Func<Guid, CancellationToken, Task> watch, Func<CancellationToken, Task<bool?>> acceptance) : ITarget
{
    readonly WindowsClient client = new(expected.Root, store, expected.Core);
    readonly MachinePolicies policies = new();
    bool coreRestartAllowed;
    public Request WithCache(Request input)=>LanCache.Read(expected.Root,input);
    public bool HasGeoSite => client.HasGeoSite;
    public bool HasGeoIp => client.HasGeoIp;
    public Task<bool> VerifyAsync(string yaml, CancellationToken stop) => client.VerifyAsync(yaml, stop);
    public EnvironmentView Observe() => WindowsClient.Discover(expected.Root, CoreService.Running);
    public Dictionary<string, byte[]> Read() => client.Read();
    public Task<Capture> Capture(CancellationToken stop) => WindowsSystem.Snapshot(store, client, expected.Core.Path, region, stop);
    public Task<Capture> Manual(CancellationToken stop) => WindowsSystem.Snapshot(store, client, expected.Core.Path, region, stop, true);
    public async Task<Dictionary<string, byte[]>> Additional(Verified original, CancellationToken stop)
    {
        var result = BrowserPolicy.Additions(policies, original);
        if (!original.Records.ContainsKey("location.json") || !original.Records.ContainsKey("region-time.json"))
        {
            var dir = Files.Child(store.Root, "incremental-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                Files.Atomic(Files.Child(dir, "system.json"), original.Records["system.json"], false);
                await WindowsSystem.Run(NativeStep.Incremental, dir, expected.Core.Path, region, stop);
                foreach (var key in new[] { "location.json", "region-time.json" })
                    if (!original.Records.ContainsKey(key)) result[key] = File.ReadAllBytes(Files.Child(dir, key));
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }
        return result;
    }
    public Task Stop(ImageId image, CancellationToken stop) => WindowsClient.Stop(image, stop);
    public void Restart(ImageId image)
    {
        coreRestartAllowed = true;
        WindowsClient.Restart(image);
    }
    public Task Watch(Guid token, CancellationToken stop) => watch(token, stop);
    public Task<bool?> Accept(CancellationToken stop) => acceptance(stop);
    public void Replace(string key, byte[]? before, byte[]? after) => client.Replace(key, before, after);
    internal Maintenance.BypassService Bypass(Func<Dictionary<string, string[]>> cache) =>
        new(store.Root, new Maintenance.WindowsRuleFiles(this, () => ProfileRegistry.Load(store.Root, cache())),
            (before, after, stop) => Cleanup.Run(Connect(), before, after, Cleanup.FlushWindows, stop));
    internal Controller Connect(bool allowRestartedCore = false)
    {
        var view = Observe();
        That(view.Pipe == expected.Pipe && view.Running && (allowRestartedCore ? view.Core.SameImage(expected.Core) : view.Core == expected.Core));
        var config = new ClientImage(Read()).Effective;
        return new(new WindowsChannel(view.Pipe, view.Core.Process), config["secret"]?.GetValue<string>() ?? "");
    }
    public async Task Reload(string yaml, CancellationToken stop) => await Connect(coreRestartAllowed).Send(Call.Reload, stop, yaml);
    public async Task Confirm(Candidate candidate, CancellationToken stop)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(40));
        while (true)
        {
            try { await Confirmation.ReadBack(Connect(coreRestartAllowed), candidate, deadline.Token); return; }
            catch (Exception ex) when (ex is InvalidDataException or IOException or InvalidOperationException) { await Task.Delay(300, deadline.Token); }
        }
    }
    public async Task Native(NativeStep step, string folder, Verified? point, CancellationToken stop)
    {
        if (step == NativeStep.Preflight && point != null) step = NativeStep.SupplementCheck;
        if (step is NativeStep.System or NativeStep.Supplement)
        {
            That(point != null && point.SystemRecorded);
            var records = point.Records;
            That(records.ContainsKey("location.json") && records.ContainsKey("region-time.json"));
            BrowserPolicy.OfflinePackage(store);
            var extensions = records.GetValueOrDefault("webrtc-auto-extensions.json") ?? records["webrtc-extensions.json"];
            if (step == NativeStep.Supplement)
            {
                var before = BrowserPolicy.Capture(policies, false);
                var slots = BrowserPolicy.Capture(policies, true);
                BrowserPolicy.Change(policies, Files.Json(records["webrtc-policies.json"]), Files.Json(extensions), false);
                try { await WindowsSystem.Run(step, folder, expected.Core.Path, region, stop); }
                catch
                {
                    BrowserPolicy.Change(policies, before, slots, true);
                    throw;
                }
                return;
            }
            BrowserPolicy.Change(policies, Files.Json(records["webrtc-policies.json"]), Files.Json(extensions), false);
            if (step == NativeStep.System) ApplicationProxies.Apply(point, false);
        }
        await WindowsSystem.Run(step, folder, expected.Core.Path, region, stop);
    }
    public bool Run(RescueAction action, Verified original, TimeSpan limit)
    {
        if (action != RescueAction.FirewallOnly) return false;
        using var cancel = new CancellationTokenSource(limit);
        try
        {
            var path = Files.Child(store.Root, "snapshots/" + Files.Leaf(original.Id));
            Native(NativeStep.Rollback, path, original, cancel.Token).GetAwaiter().GetResult();
            return true;
        }
        catch { return false; }
    }
}
