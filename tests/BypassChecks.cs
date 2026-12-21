using NetworkManager.Core.Maintenance;
using NetworkManager.Core.Integration;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json;

static partial class MaintenanceChecks
{
    static async Task BypassChecks(string root, FilesHost host, string configured)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, "switches")).FullName;
        var service = new BypassService(dir);
        var initial = service.Load();
        PrivateGroup group = new("Demo", "样例", true, ["192.168.2.8/24", "192.168.2.0/24"], ["*.Docs.invalid.", "+.docs.invalid"], ["Tool.exe", "tool.exe"], "备注");
        var saved = await service.Save(initial.Revision, [group]);
        var view = new BypassService(dir).Load();
        var item = view.Groups.Single();
        File.WriteAllBytes(".local/direct-parity.json", JsonSerializer.SerializeToUtf8Bytes(item));
        Check(!saved.Published && item.Enabled && item.Id == "demo" && item.Ips.Single() == "192.168.2.0/24" &&
            item.Domains.Single() == "+.docs.invalid" && item.Processes.Single() == "Tool.exe", "J04 persisted canonical group");
        await Refuse(() => service.Save(initial.Revision, []), "J04 lost update");
        foreach (var invalid in new[]{group with{Enabled=false,Processes=["chrome.exe"]}, group with{Domains=[".claude.ai"]},
            group with{Ips=["198.19.4.5"]},group with{Name=" "},group with{Note=new string('a',241)},group with{Processes=[],Domains=[],Ips=[]}})
            await Refuse(() => service.Save(view.Revision, [invalid]), "J01 invalid or unsafe group");
        await Refuse(() => service.Save(view.Revision, [group, item]), "J01 duplicate id");
        var capacity = Enumerable.Range(0, 5).Select(i => group with
        {
            Id = "set" + i,
            Ips = [],
            Processes = [],
            Domains = Enumerable.Range(0, i == 4 ? 1 : 50).Select(n => $"d{i}-{n}.invalid").ToArray()
        }).ToArray();
        await Refuse(() => service.Save(view.Revision, capacity), "S16 active rules 201");
        await Refuse(() => service.Save(view.Revision, Enumerable.Range(1, 31).Select(i => group with { Id = "id" + i })), "J01 limit");
        using (new Journal(dir).Enter()) await Refuse(() => service.Save(view.Revision, []), "B03 bypass lock");
        var imported = await service.Import(view.Revision, [item with { Name = "changed", Enabled = false }], false);
        Check(imported.State.Groups.Single().Enabled, "M06 keep local switch");
        var disabled = await service.Save(imported.State.Revision, [item with { Enabled = false }]);
        Check(!disabled.State.Groups.Single().Enabled, "J04 off");
        var removed = await service.Save(disabled.State.Revision, []);
        Check(removed.State.Groups.Length == 0 && initial.Revision != removed.State.Revision, "J04 delete and prevent ABA");
        await service.Save(removed.State.Revision, [item]);
        var path = Path.Combine(dir, "direct-bypass.json");
        var bad = JsonNode.Parse(File.ReadAllText(path))!;
        bad["groups"]![0]!["enabled"] = "false";
        File.WriteAllText(path, bad.ToJsonString());
        Reject(() => service.Load(), "J04 reject string false");
        await Refuse(() => service.Save(service.Load().Revision, []), "J04 preserve malformed file");
        Check(File.ReadAllText(path) == bad.ToJsonString(), "J04 unchanged invalid state");
        var seeder = new BypassService(configured, host, (old, current, stop) => Task.FromResult(new CleanupReport(0, 0, true, true)));
        var live = new BypassService(configured, host, (old, current, stop) => throw new IOException());
        var bypassFile = Path.Combine(configured, "direct-bypass.json");
        var retryFile = Path.Combine(configured, "direct-cleanup.json");
        var seeded = await seeder.Save(seeder.Load().Revision, [item with { Id = "prior", Name = "原分组", Enabled = false }]);
        var before = live.Load();
        var bypassBytes = File.ReadAllBytes(bypassFile);
        var original = host.Data.ToDictionary(e => e.Key, e => e.Value.ToArray());
        host.RejectNext = true;
        await Refuse(() => live.Save(before.Revision, [item]), "J05 readback rollback");
        Check(live.Load().Revision == before.Revision && original.All(e => e.Value.SequenceEqual(host.Data[e.Key])), "J05 bytes recovered");
        Check(File.ReadAllBytes(bypassFile).SequenceEqual(bypassBytes) && !File.Exists(retryFile) && new Journal(configured).Pending("rules") == null, "V1-1135 direct bypass rolls back with active configuration");
        var on = await live.Save(before.Revision, [item]);
        Check(on.Published && on.Cleanup is { Complete: false } && Encoding.UTF8.GetString(host.Data["clash-verge.yaml"]).Contains("docs.invalid"), "J06 cleanup separate");
        int reloads = host.Reloads;
        var retry = new BypassService(configured, host, (old, current, stop) => Task.FromResult(new CleanupReport(1, 0, true, true)));
        await Refuse(() => retry.RetryCleanup(before.Revision), "J06 stale retry");
        Check((await retry.RetryCleanup(on.State.Revision)).Complete && reloads == host.Reloads, "J06 retry without publication");
        await Refuse(() => retry.RetryCleanup(on.State.Revision), "J06 no replay");
        var off = await live.Save(on.State.Revision, [item with { Enabled = false }]);
        Check(off.Published && !Encoding.UTF8.GetString(host.Data["clash-verge.yaml"]).Contains("docs.invalid"), "J05 live disable");
        var previous = host.Registry;
        host.Registry = new([previous.Links[0] with { Script = "missing" }], [], new());
        await Refuse(() => live.Save(off.State.Revision, [item]), "J05 stale script");
        host.Registry = previous;
    }
}
