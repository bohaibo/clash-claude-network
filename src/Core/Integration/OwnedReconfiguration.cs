using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Integration;

// The outer guard and the inner firewall transaction have distinct journals.
// Only the active reconfiguration can run its restore and apply without prompting twice.
internal sealed class OwnedReconfiguration(LocalStore store, SnapshotVault vault, ITarget client, IRestoreTarget restore,
    Request selection, Func<Guid, CancellationToken, Task<bool>> watch, Func<Guid, Task> stopOwned, IRescue rescue, Func<ITarget>? refreshTarget = null,
    Maintenance.Origin[]? origins = null) : IReconfigureWorker
{
    Guid? active;
    public Outcome? Result { get; private set; }
    Request Refresh(string uid)
    {
        var image = new ClientImage(client.Read());
        return selection with { Sources = image.Sources(selection.Choice), Effective = image.Effective, PreviousScript = image.Previous(uid), Bypass = [] };
    }
    public bool CanSelectExact(ReconfigureRequest request)
    {
        var profile = Topology.Resolve(Refresh(Files.Leaf(request.Subscription)));
        return profile.Node == request.Node && profile.RegionHint == request.Region && vault.Default() == request.Snapshot;
    }
    public async Task<bool> StartWatcher(Guid token, CancellationToken stop)
    {
        Need(active == null && token != Guid.Empty);
        active = token;
        return await watch(token, stop);
    }
    public Task<bool> RestoreOriginal(Guid token, ReconfigureRequest request, CancellationToken stop)
    {
        Need(active == token && CanSelectExact(request));
        var plan = Files.Read(Files.Child(store.Root, "plan.json"));
        Need(request.PreviousId == plan.Str("configuration_id"));
        var inner = vault.OwnedBy(token);
        var preview = inner.Inspect(request.Snapshot, restore);
        stop.ThrowIfCancellationRequested();
        Need(preview.SystemRecorded);
        using var scoped = (restore as WindowsRestore)?.UseCancellation(stop);
        var result = inner.Execute(request.Snapshot, request.Snapshot, preview.Approval, restore);
        return Task.FromResult(result.Complete);
    }
    public async Task<ApplyEvidence> Apply(Guid token, ReconfigureRequest request, CancellationToken stop)
    {
        Need(active == token && Result == null && CanSelectExact(request));
        var inner = vault.OwnedBy(token);
        var input = Refresh(request.Subscription);
        var target = Topology.Resolve(input);
        Need(target.Node == request.Node && target.RegionHint == request.Region);
        Result = await new Deployment(store, inner, refreshTarget?.Invoke() ?? client).Run(input, request.Subscription, true, stop, origins);
        var saved = Files.Read(Files.Child(store.Root, "plan.json"));
        Need(saved.Str("subscription_uid") == request.Subscription &&
            Files.Names.Equals(saved.Str("snapshot"), vault.DirectoryOf(request.Snapshot)));
        return new(saved.Str("configuration_id"), saved.Str("node"), saved.Str("region"), request.Snapshot,
            Result.Committed && !Result.NeedsRecovery, saved["locally_verified"]?.GetValue<bool>() == true, "apply");
    }
    public Task StopOwnedWorker(Guid token)
    {
        Need(active == token);
        return stopOwned(token);
    }
    public bool Run(RescueAction action, Verified original, TimeSpan limit) => rescue.Run(action, original, limit);
}
