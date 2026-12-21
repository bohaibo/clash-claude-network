using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Maintenance;

// Host wiring is explicit: no environment discovery or remote calls at construction.
public sealed class MaintenanceWorker(string root, TaskSettings settings, IRuleFiles files, Downloads http, Sync devices)
{
    readonly RuleJob rules = new(root, new RuleFiles(root, files), http.Rules, devices.AfterRules);
    public Task<UpdateResult> Manual(string? approval, CancellationToken stop) => rules.Run(false, approval, stop);
    public void RecoverRules(Guid id) => rules.Recover(id);
    public async Task<int> Scheduled(CancellationToken stop)
    {
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(stop);
            budget.CancelAfter(TimeSpan.FromMinutes(3.5));
            var requested = Schedule.Load(root);
            if (requested.Mode != "scheduled" || !settings.Matches(requested)) return 2;
            var result = await rules.Run(true, null, budget.Token);
            return result switch
            {
                { Ticket: not null } => 4,
                { State: "关联已变化" } => 5,
                { SyncFailed: true } => 6,
                _ => 0
            };
        }
        catch (OperationCanceledException) { return 7; }
        catch (IOException) { return 8; }
        catch { return 1; }
    }
}

public sealed class ImportSources(string root)
{
    string FileName => Files.Child(root, "gist-import-sources.json");
    JsonObject Rows() => Files.Exists(FileName) ? Files.Read(FileName) : new();
    public GistLink Saved(string uid)
    {
        var row = Rows().Obj(Files.Leaf(uid));
        return new GistLink(row.Str("url"));
    }
    public void Record(string uid, GistLink link, IReadOnlySet<string> live)
    {
        Need(live.Contains(Files.Leaf(uid)));
        var rows = Rows();
        foreach (string old in rows.Select(x => x.Key).Where(k => !live.Contains(k)).ToArray()) rows.Remove(old);
        rows[uid] = new JsonObject { ["url"] = link.Page, ["updated_at"] = DateTimeOffset.UtcNow.ToString("O") };
        Files.Save(FileName, rows);
    }
}
