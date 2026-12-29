using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using NetworkManager.Core;
using NetworkManager.Core.Diagnostics;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Maintenance;
using NetworkManager.Core.Recovery;
using Progress = NetworkManager.Core.Diagnostics.Progress;

static partial class AuditChecks
{
    static int count;
    static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidDataException("Failed " + label);
        count++;
        Console.WriteLine("PASS " + label);
    }
    static void Reject(Action action, string label)
    {
        try { action(); } catch { Check(true, label); return; }
        throw new Exception("Accepted " + label);
    }
    static string Sandbox(string key) => Path.GetFullPath(Path.Combine(".local", "tests", Guid.ParseExact(key, "N").ToString("N")));
    static string New() => Directory.CreateDirectory(Sandbox(Guid.NewGuid().ToString("N"))).FullName;
    static Process Child(string mode, string key, string value) => Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        ArgumentList = { mode, key, value }
    })!;
    public static async Task<int> Worker(string[] args)
    {
        string root = Sandbox(args[1]);
        var host = new Fixture();
        var store = new DrillStore(root, host);
        if (args[0] == "--fault-fixture")
        {
            host.OnStart = id =>
            {
                File.WriteAllText(Path.Combine(root, "owner.json"), JsonSerializer.Serialize(Identity.Current()));
                File.WriteAllText(Path.Combine(root, "guard-id"), id.ToString("N"));
                if (!SpinWait.SpinUntil(() => File.Exists(Path.Combine(root, "tun-drills", id.ToString("N"), "watching")), 15000))
                    throw new TimeoutException();
            };
            host.OnFault = id => Environment.Exit(23);
            store.Execute(Fault.Exit, host.Plan, new(host, host.Plan), default);
            return 2;
        }
        var parent = JsonSerializer.Deserialize<Identity>(File.ReadAllText(Path.Combine(root, "owner.json")))!;
        var token = Guid.ParseExact(args[2], "N");
        host.LastGuard = token;
        return await store.Supervise(token, parent.Alive, () => Task.FromResult(!parent.Alive()), TimeProvider.System) && host.Restores == 1 ? 0 : 3;
    }
    static async Task Guard()
    {
        string root = New(), key = Path.GetFileName(root);
        using var worker = Child("--fault-fixture", key, "-");
        string path = Path.Combine(root, "guard-id");
        Check(SpinWait.SpinUntil(() => File.Exists(path) && new FileInfo(path).Length == 32, 10000), "O09 worker ready");
        using var watcher = Child("--watch-fixture", key, File.ReadAllText(path));
        await Task.WhenAll(worker.WaitForExitAsync(), watcher.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(25));
        Check(worker.ExitCode == 23 && watcher.ExitCode == 0 && Directory.GetFiles(root, "done", SearchOption.AllDirectories).Length == 1,
            "O09 separate watcher recovered after worker exit");
        new Journal(root).Available();
    }
    static void TunFailures()
    {
        var root = New();
        var h = new Fixture();
        var store = new DrillStore(root, h);
        void Execute() => store.Execute(Fault.Tun, h.Plan, new(h, h.Plan), default);
        var original = h.Core;
        h.Core = original with { Tun = false };
        Reject(Execute, "V1-0700 already disabled");
        h.Core = original;
        h.OnStart = _ => throw new IOException();
        Reject(Execute, "V1-0720 no watcher");
        Check(h.AppliedKinds.Count == 0 && h.Restores == 0, "V1-0720 no mutation before arm");
        h.OnStart = null;
        h.TunAdapterUp = true;
        Reject(Execute, "V1-0693 active adapter rejected");
        Check(h.Core == original && h.Restores == 1, "V1-0693 original restored");
        h.TunAdapterUp = false;
        h.OnFault = _ => throw new IOException();
        Reject(Execute, "V1-0694 patch error");
        Check(h.Core == original && h.Restores == 2, "V1-0694 restore attempted");
        h.OnFault = null;
        h.Example = Example.RecoveryFailed;
        Reject(Execute, "V1-0695 recovery failed");
        string folder = Path.Combine(root, "tun-drills", h.LastGuard.ToString("N"));
        Check(!File.Exists(Path.Combine(folder, "done")) &&
            !JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "recovery.json"))).RootElement.GetProperty("success").GetBoolean(),
            "V1-0695 failure remains visible");
        Reject(() => new Journal(root).Available(), "V1-0699 blocked");
        Reject(() => store.Watchdog(h.LastGuard, false, TimeSpan.Zero), "V1-0699 watchdog failed");
        Reject(() => new Journal(root).Available(), "V1-0699 still blocked");
        File.Delete(Path.Combine(folder, "recovery.json"));
        h.Example = Example.Normal;
        Reject(() => store.Retry(h.LastGuard), "V1-0440 no evidence of supervised worker");
        File.WriteAllText(Path.Combine(folder, "watching"), "");
        using (File.Create(Path.Combine(folder, "watch.lock")))
            Reject(() => store.Retry(h.LastGuard), "V1-0718 watcher active");
        using (File.Open(Path.Combine(folder, "worker.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Reject(() => store.Retry(h.LastGuard), "V1-0718 worker active");
        h.WatchStatus = WatchState.Unknown;
        Reject(() => store.Retry(h.LastGuard), "V1-0718 unknown watcher");
        h.WatchStatus = WatchState.Failed;
        store.Retry(h.LastGuard);
        Check(h.Core == original && File.Exists(Path.Combine(folder, "done")), "V1-0718 confirmed interruption");
        new Journal(root).Available();
        h.Revision = "";
        var missing = new Audit(New(), h, h.Plan).Run(true, true);
        Check(missing.Failed == Stage.FirewallBefore && !missing.Reports.Single().Passed, "V1-0709 missing configuration revision");
    }
    static void InterruptedCommit()
    {
        foreach (var legacy in new[] { false, true })
        {
            var root = New();
            var h = new Fixture();
            var store = new DrillStore(root, h);
            store.Execute(legacy ? Fault.Core : Fault.Tun, h.Plan, new(h, h.Plan), default);
            var id = h.LastGuard;
            string FileOf(string name) => Path.Combine(root, "tun-drills", id.ToString("N"), name);
            // Simulate a crash after the verified receipt but before the commit marker.
            File.Delete(FileOf("done"));
            File.WriteAllBytes(FileOf("runtime.before"), h.RuntimeFile());
            File.WriteAllText(FileOf("watching"), "");
            File.WriteAllText(FileOf("watch.lock"), "");
            if (legacy) File.WriteAllText(FileOf("recovery.json"), """{"success":true,"manual":false,"automatic":false}""");
            var receipt = File.ReadAllText(FileOf("recovery.json"));
            var before = h.Restores;
            Reject(() => store.Watchdog(id, false, TimeSpan.Zero), "3.1 late watchdog cannot replay verified restore");
            File.WriteAllText(FileOf("recovery.json"), """{"success":true}""");
            Reject(() => store.Retry(id), "3.1 malformed receipt does not count as legacy verification");
            File.WriteAllText(FileOf("recovery.json"), receipt);
            Reject(() => new Journal(root).Available(), "3.1 incomplete commit blocks modifications");
            using (File.Open(FileOf("watch.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Reject(() => store.Retry(id), "3.1 cannot finalize with active watcher");
            using (File.Open(FileOf("worker.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Reject(() => store.Retry(id), "3.1 cannot finalize with active worker");
            h.WatchStatus = WatchState.Unknown;
            Reject(() => store.Retry(id), "3.1 unknown watch blocks reconciliation");
            h.WatchStatus = WatchState.Failed;
            var revision = h.Revision;
            h.Revision = "mismatch";
            Reject(() => store.Retry(id), "3.1 revision drift blocks reconciliation");
            h.Revision = revision;
            h.Healthy = false;
            Reject(() => store.Retry(id), "3.1 readback mismatch retains successful receipt");
            h.Healthy = true;
            File.WriteAllBytes(FileOf("runtime.before"), [0]);
            Reject(() => store.Retry(id), "3.1 damaged backup blocks reconciliation");
            File.WriteAllBytes(FileOf("runtime.before"), h.RuntimeFile());
            Check(!File.Exists(FileOf("done")) && File.ReadAllText(FileOf("recovery.json")) == receipt,
                "3.1 rejected attempts preserve recovery evidence");
            store.Retry(id);
            new Journal(root).Available();
            Check(File.Exists(FileOf("done")) && h.Restores == before && !File.Exists(FileOf("runtime.before")),
                "3.1 torn commit verified without replaying restoration");
            Reject(() => store.Retry(id), "3.1 completed drill cannot run again");
        }
    }
    static void Protocols()
    {
        var h = new Fixture();
        foreach (string input in new[]{"claude.ai","X.ClAuDe.CoM.","api.anthropic.com","clau.de","claudeusercontent.com",
            "claudemcpclient.com","anthropic.auth0.com","anthropic.com.cdn.cloudflare.net","modelcontextprotocol.io",
            "foo。claude.ai","160.79.104.99","::ffff:160.79.105.255","[::ffff:a04f:6801]","a@claude.ai"})
            Reject(() => new Connectivity(h, h.Plan).Udp("11.22.33.55", [], out _, input), "O12 denied");
        Check(h.StunCalls == 0, "O12 zero transport calls");
        var d = h.Stun("fixture.invalid", 3478);
        static IPEndPoint Parse(Datagram x) => Packets.Mapping(x.Bytes, x.Token, x.Target, x.Sender);
        Check(Parse(d).Address.ToString() == "11.22.33.55", "O11 XOR");
        var plain = Convert.FromHexString("0101000C2112A4420102030405060708090A0B0C00010008000112340B162137");
        Check(Parse(d with { Bytes = plain }).Port == 4660, "O11 plain");
        // Fixed wire values from the frozen verification suite. No socket is created.
        var baseline=Convert.FromHexString("0101000C2112A4420102030405060708090A0B0C00010008000110E108080404");
        Check(Parse(d with {Bytes=baseline}).ToString()=="8.8.4.4:4321","O11 frozen plain mapping");
        var xor=Convert.FromHexString("0101000C2112A4420102030405060708090A0B0C00200008000125C0291AAC4A");
        Check(Parse(d with {Bytes=xor}).ToString()=="8.8.8.8:1234","O11 frozen XOR mapping");
        var wrongCookie=baseline.ToArray();
        Array.Clear(wrongCookie,4,4);
        Reject(()=>Parse(d with {Bytes=wrongCookie}),"O11 frozen wrong cookie");
        Reject(()=>Parse(d with {Sender=new(IPAddress.Parse("192.0.2.2"),19302)}),"O11 frozen wrong sender");
        var missing=baseline[..20]; missing[3]=0;
        Reject(()=>Parse(d with {Bytes=missing}),"O11 frozen no mapping");
        Reject(()=>Parse(d with {Bytes=baseline[..^1]}),"O11 frozen truncated message");
        var shortValue=xor[..24]; shortValue[3]=4;
        Reject(()=>Parse(d with {Bytes=shortValue}),"O11 frozen truncated attribute");
        Reject(()=>Parse(d with {Bytes=[..baseline[..28],192,168,1,1]}),"O11 frozen private address");
        foreach (var mismatch in new[]{d with{Token=new byte[12]},d with{Sender=new(IPAddress.Loopback,123)},
            d with{Bytes=d.Bytes[..^1]},d with{Bytes=d.Bytes[..20]}}) Reject(() => Parse(mismatch), "O11 framing");
        foreach (int offset in new[] { 0, 4, 23, 24, 25, 28 })
        {
            var bytes = plain.ToArray(); bytes[offset] = offset == 28 ? (byte)10 : (byte)255;
            Reject(() => Parse(d with { Bytes = bytes }), "O11 invalid attribute");
        }
        var conflicting = plain.Concat(plain.Skip(20)).ToArray();
        conflicting[3] = 24; conflicting[^1]++;
        Reject(() => Parse(d with { Bytes = conflicting }), "O11 conflicting mappings");
        var dns = h.Query("8.8.8.8", "example.com", 1, false, null);
        foreach (int pos in new[] { 0, 2, 5, 13, dns.Bytes.Length - 5 })
        {
            var bytes = dns.Bytes.ToArray(); bytes[pos] ^= 2;
            Reject(() => Packets.Dns(bytes, dns.Token, "example.com", 1), "O03 forged DNS");
        }
        var conn = new Connectivity(h, h.Plan);
        var rows = conn.Adapters([new("a", true, ["10.1.1.2", "10.1.1.3", "169.254.1.1", "127.0.0.1"]), new("b", false, ["10.0.0.1"])]);
        Check(rows.Length == 12 && rows.All(r => r.Passed) && rows.Select(r => r.Source).Distinct().Count() == 2, "O04 multiple addresses");
        Check(conn.Adapters([new("empty", true, [])]).Length == 0, "O04 empty scope");
        h.Example = Example.DnsTruncated;
        Check(conn.Adapters([new("x", true, ["10.0.0.1"])]).All(p => !p.Passed), "O04 incomplete");
        Check(ProbePolicy.CleanEnvironment(new Dictionary<string, string> { { "Http_Proxy", "fixture" }, { "ALL_PROXY", "fixture" }, { "PATH", "x" } }).Count == 1, "O03 environment");
        var retry = new Fixture(Example.TimeoutFallback);
        Check(!new Connectivity(retry, retry.Plan).Udp("11.22.33.55", [], out _, "stun.l.google.com") && retry.StunCalls == 2, "O11 explicit default stays fixed");
    }
    static AuditRun Scenarios()
    {
        AuditRun? normal = null;
        foreach (var sample in Enum.GetValues<Example>())
        {
            var root = New(); var h = new Fixture(sample);
            var progress = new List<Progress>();
            var audit = new Audit(root, h, h.Plan, true, progress.Add);
            bool full = sample != Example.ConnectivityOnly;
            var run = audit.Run(full, true);
            bool expected = sample is Example.Normal or Example.ConnectivityOnly or Example.Static or Example.MissingTools or Example.SameCountry or Example.TimeoutFallback;
            Check(run.Passed(h.Revision, Audit.Version, true) == expected, "O01 " + sample);
            Check(h.Ipv6Checks == (sample is Example.ConnectivityOnly or Example.FirewallDenied ? 0 : 1), "O02 finally " + sample);
            if (sample == Example.Normal)
            {
                normal = run;
                Check(h.DnsProtocols.SequenceEqual([false, true]) && h.AppliedKinds.Contains(Fault.Tun), "V1-0689 both DNS transports");
                Check(h.Waits.SequenceEqual([TimeSpan.FromSeconds(10), TimeSpan.Zero]), "V1-0704 wait only before");
                Check(progress.Where(p => p.Status == "passed").Select(p => p.Completed).SequenceEqual(Enumerable.Range(1, 7)), "V1-0707 seven progress events");
                Check(run.Reports[^1].Stage == Stage.FirewallAfter && run.Reports[^2].Network?.Passed == true, "V1-0712 recovery details retained");
                Check(new JobHistory(root).Load(run.Id).EndEvent, "B05 persisted");
                Reject(() => new Audit(root, h, h.Plan, false).Run(false), "O10 fixture cannot run as live");
                Check(run.Reports.Length == 6 && progress.Count == 14 && progress.Last().Completed == 7 &&
                    h.Waits.SequenceEqual([TimeSpan.FromSeconds(10), TimeSpan.Zero]), "O02 order");
                Check(h.AppliedKinds.SequenceEqual([Fault.Front, Fault.Exit, Fault.Tun, Fault.Core]) && h.Closed && h.Restores == 4, "O06 both hops");
                Check(Timings.Read(root) is { Samples: 7, Operations: 1 }, "P05 audit correlation");
                var records = new Records(root);
                Check(records.Events(run.Id).Length == 16 && records.Scope(run.Id) == Coverage.Full, "P03 events");
                Check(records.Read(FolderKind.Jobs, run.Id).Contains("post-recovery"), "P03 job console");
                var stage = Path.Combine(root, "verification-runs", run.Id.ToString("N"), "core-exit.json");
                File.WriteAllText(stage, "{}");
                Reject(() => new Evidence(root).Latest(), "O10 altered file");
            }
            if (!full) Check(run.Coverage() == Coverage.Connectivity && h.AppliedKinds.Count == 0, "O01 verify only");
            if (sample == Example.Static) Check(run.Reports[1].Network!.Attempts.Length == 4, "O05 static timeout evidence");
            if (sample == Example.SameCountry) Check(run.Reports[1].Network!.SameAddress == false, "O05 separate mapping country");
            if (sample == Example.TimeoutFallback) Check(run.Reports[1].Network!.Attempts.Length == 3, "O11 fallback");
            if (sample == Example.MissingTools) Check(run.Reports[1].Network is { Git: ToolState.Missing, DockerPresent: true, WslPresent: true }, "O04 scope");
            if (sample == Example.FirewallDenied)
                Check(run.Failed == Stage.FirewallBefore && run.Reports[0].Firewall?.Complete == false && h.AppliedKinds.Count == 0, "V1-0703 V1-0705 preflight rejects incomplete firewall");
            if (sample == Example.FirewallDenied) Check(h.AppliedKinds.Count == 0 && run.Reports.Length == 1, "O02 no faults");
            if (sample == Example.TunDnsLeak) Check(run.Failed == Stage.TunOff && h.Restores == 3, "O07 restore after leak");
            if (sample == Example.CoreAlive) Check(run.Failed == Stage.CoreExit && h.Restores == 4, "O08 core stayed alive");
            if (sample == Example.RecoveryFailed)
            {
                var store = new DrillStore(root, h);
                Reject(() => new Journal(root).Available(), "O09 pending lock");
                Reject(() => store.Retry(Guid.NewGuid()), "O09 wrong id");
                var revision = h.Revision;
                h.Revision = new string('d', 64);
                Reject(() => store.Retry(h.LastGuard), "O09 changed configuration");
                h.Revision = revision; h.Example = Example.Normal;
                store.Retry(h.LastGuard);
                new Journal(root).Available();
                Reject(() => store.Retry(h.LastGuard), "O09 single use");
            }
            if (sample == Example.UnknownGuard)
            {
                var store = new DrillStore(root, h);
                Reject(() => store.Retry(h.LastGuard), "O09 unknown watcher");
                h.WatchStatus = WatchState.Failed;
                Check(!store.Watchdog(h.LastGuard, true, TimeSpan.FromSeconds(64)) &&
                    store.Watchdog(h.LastGuard, true, TimeSpan.FromSeconds(65)), "O09 timeout");
            }
        }
        return normal!;
    }
    public static async Task Run()
    {
        Protocols();
        TunFailures();
        InterruptedCommit();
        var h = new Fixture();
        var audit = new Audit(New(), h, h.Plan);
        Reject(() => audit.Run(true), "O01 confirmation");
        h.Elevated = false;
        Reject(() => audit.Run(true, true), "O01 elevated");
        ProbeChecks();
        RecoveryProbes();
        var normal = Scenarios();
        var valid = normal.Reports;
        foreach (var changed in new[]{normal with{Reports=valid[..5]},normal with{Reports=[valid[0] with{Run=Guid.NewGuid()},..valid.Skip(1)]},
            normal with{Reports=[valid[0] with{Version="other"},..valid.Skip(1)]},normal with{Ipv6Restored=false},
            normal with{Reports=[valid[0] with{Firewall=null},..valid.Skip(1)]},normal with{Reports=valid.Reverse().ToArray()}})
            Check(!changed.Passed(normal.Revision, Audit.Version, true), "O10 incomplete or mixed");
        Check(!normal.Passed(normal.Revision, Audit.Version, false), "O10 simulated never live");
        await Guard();
        Diagnostics(normal);
        StorageChecks();
        Console.WriteLine(count + " audit and diagnostics checks passed.");
    }
}
