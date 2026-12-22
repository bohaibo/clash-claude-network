using System.Text.Json.Nodes;
using static NetworkManager.Core.Recovery.Files;

namespace NetworkManager.Core.Recovery;

public sealed partial class SnapshotVault
{
    internal string DirectoryOf(string id) => Point(id);
    internal async Task UnderGuard(string id, Guid token, bool arm, Func<Verified, Task> action)
    {
        // A watch process must not roll back while a worker is still writing.
        using var lease = store.Acquire();
        var job = Read(GuardFile);
        Require(job.String("token") == token.ToString("N") && job.String("kind") == "Firewall"
            && Reference(job.String("snapshot")) == id && job.String("phase") == "preparing"
            && !Expired(job, Environment.TickCount64) && job.String("original") == OriginalHash(Point(id)));
        var point = VerifyCore(id);
        if (arm)
        {
            job["phase"] = "armed";
            job["started"] = Environment.TickCount64;
            Save(GuardFile, job);
        }
        await action(point);
        Require(!Expired(job, Environment.TickCount64));
        VerifyCore(id);
    }
    internal void Journal(Verified snapshot, JsonObject journal)
    {
        Require(snapshot.Fingerprint == VerifyCore(snapshot.Id).Fingerprint);
        Save(Child(Point(snapshot.Id), "client-changes.json"), journal);
        VerifyCore(snapshot.Id);
    }
    internal void Publish(string id, Guid token, JsonObject stamp, byte[]? appliedRules = null)
    {
        using var lease = store.Acquire();
        var state = Read(GuardFile);
        Require(state.String("token") == token.ToString("N") && state.String("phase") == "armed" &&
            Reference(state.String("snapshot")) == id && !Expired(state, Environment.TickCount64));
        VerifyCore(id);
        stamp["snapshot"] = Point(id);
        stamp["root"] = owner.ClientRoot;
        var previous = Exists(Plan) ? File.ReadAllBytes(Plan) : null;
        var applied = Child(Root, "configuration-applied.json");
        var oldStamp = Exists(applied) ? File.ReadAllBytes(applied) : null;
        var appliedRulesPath = Child(Root, "applied.json");
        var oldAppliedRules = appliedRules != null && Exists(appliedRulesPath) ? File.ReadAllBytes(appliedRulesPath) : null;
        Save(Plan, stamp);
        try
        {
            if (appliedRules != null) Atomic(appliedRulesPath, appliedRules, oldAppliedRules != null);
            Save(applied, new { configuration_id = stamp.String("configuration_id"), configuration_time = stamp.String("configured_at"), network_tested = false });
            state["phase"] = "committed";
            Require(!Expired(state, Environment.TickCount64));
            Save(GuardFile, state);
        }
        catch
        {
            try { if (previous == null) AtomicReplacement.Retry(() => { if (File.Exists(Plan)) File.Delete(Plan); }); else Atomic(Plan, previous); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { }
            try { if (oldStamp == null) AtomicReplacement.Retry(() => { if (File.Exists(applied)) File.Delete(applied); }); else Atomic(applied, oldStamp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { }
            if (appliedRules != null)
            {
                try { if (oldAppliedRules == null) AtomicReplacement.Retry(() => { if (File.Exists(appliedRulesPath)) File.Delete(appliedRulesPath); }); else Atomic(appliedRulesPath, oldAppliedRules); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { }
            }
            throw;
        }
    }
    internal Verified Existing(string id, string core, string node)
    {
        using var lease = store.Acquire();
        ClearForRestore();
        Require(!Exists(Pending));
        var plan = Read(Plan);
        Require(Reference(plan.String("snapshot")) == id && Resolve() == id && plan.String("node") == node &&
            Names.Equals(plan.String("core_program"), core));
        return VerifyCore(id);
    }
}
