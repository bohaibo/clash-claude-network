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

        // BypassInput smart splitting & normalization checks
        Check(BypassInput.SplitProcessInputs("dota2.exe, AlienwareAcc.exe").SequenceEqual(["dota2.exe", "AlienwareAcc.exe"]), "BI01 comma split");
        Check(BypassInput.SplitProcessInputs("dota2.exe uu.exe").SequenceEqual(["dota2.exe", "uu.exe"]), "BI02 exe space split");
        Check(BypassInput.SplitProcessInputs("dota2 uu").SequenceEqual(["dota2", "uu"]), "BI03 bare space split");
        Check(BypassInput.SplitProcessInputs("\"C:\\Program Files\\Dota 2\\dota2.exe\" \"D:\\Acc\\My App.exe\"")
            .SequenceEqual([@"C:\Program Files\Dota 2\dota2.exe", @"D:\Acc\My App.exe"]), "BI04 quoted paths split");
        Check(BypassInput.SplitProcessInputs("My Game Launcher.exe").SequenceEqual(["My Game Launcher.exe"]), "BI05 keep spaces in exe name");
        Check(BypassInput.TryNormalizeProcess("dota2", out var p1, out _) && p1 == "dota2.exe", "BI06 auto append exe");
        Check(BypassInput.TryNormalizeProcess(@"D:\Steam\dota2.exe", out var p2, out _) && p2 == "dota2.exe", "BI07 strip path");
        Check(!BypassInput.TryNormalizeProcess("chrome.exe", out _, out var e1) && e1.Length > 0, "BI08 reject chrome");
        Check(!BypassInput.TryNormalizeProcess("Claude.exe", out _, out var e2) && e2.Length > 0, "BI09 reject claude");
        Check(!BypassInput.TryNormalizeProcess("bad?.exe", out _, out var e3) && e3.Length > 0, "BI10 reject invalid chars");
        Check(!BypassInput.TryNormalizeProcess("app.lnk", out _, out var e4) && e4.Contains(".exe"), "BI11 reject lnk");
        Check(BypassInput.IsBlockedProcess("chrome") && BypassInput.IsBlockedProcess("Claude.exe") && !BypassInput.IsBlockedProcess("dota2.exe"), "BI12 blocked helper");
        Check(BypassInput.TryNormalizeDomain("https://www.Example.invalid:443/path?a=1", out var d1, out _) && d1 == "www.example.invalid", "BI13 strip url");
        Check(BypassInput.TryNormalizeDomain("*.Example.invalid.", out var d2, out _) && d2 == "+.example.invalid", "BI14 wildcard domain");
        Check(!BypassInput.TryNormalizeDomain("claude.ai", out _, out _), "BI15 reject protected domain");
        Check(BypassInput.TryNormalizeIp("192.168.1.5/24", out var i1, out _) && i1 == "192.168.1.0/24", "BI16 cidr normalize");
        Check(BypassInput.TryNormalizeIp("10.0.0.5", out var i2, out _) && i2 == "10.0.0.5/32", "BI17 single ip /32");
        Check(!BypassInput.TryNormalizeIp("0.0.0.0/0", out _, out _), "BI18 reject /0");
        Check(!BypassInput.TryNormalizeIp("198.19.1.1", out _, out _), "BI19 reject fake-ip");
    }
}
