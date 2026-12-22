using NetworkManager.Core.Diagnostics;
using System.Text.Json;

static partial class AuditChecks
{
    sealed class Probes : IProbes
    {
        public readonly Fixture Host = new();
        public string? Mode = "rule";
        public int WebCalls, UdpCalls;
        public Func<Datagram, Datagram> Route = d => d;
        public Func<string, string?, Web>? Response;
        public Func<bool, ToolAttempt>? ToolResult;
        public Barrier? DnsBarrier, ToolsBarrier;
        public bool Noninteractive;
        public Live Runtime()
        {
            var live = Host.Runtime();
            live.Config["mode"] = Mode;
            return live;
        }
        public Web Http(string host, string? lookup = null)
        {
            WebCalls++;
            return Response?.Invoke(host, lookup) ?? Host.Http(host, lookup);
        }
        public DnsReply Query(string server, string host, int kind, bool tcp, string? source)
        {
            if (host != "example.com" && DnsBarrier?.SignalAndWait(10000) == false) throw new TimeoutException();
            return Host.Query(server, host, kind, tcp, source);
        }
        public Datagram Stun(string host, int port)
        {
            UdpCalls++;
            if (ToolsBarrier?.SignalAndWait(10000) == false) throw new TimeoutException();
            return Route(Host.Stun(host, port));
        }
        public ToolAttempt Tool(bool git, IReadOnlyDictionary<string, string> environment, TimeSpan timeout)
        {
            if (ToolsBarrier?.SignalAndWait(10000) == false) throw new TimeoutException();
            if (git) Noninteractive = environment["GIT_TERMINAL_PROMPT"] == "0" && environment["GCM_INTERACTIVE"] == "Never" &&
                environment["GIT_ASKPASS"] == "" && !environment.Keys.Any(k => k.EndsWith("_proxy", StringComparison.OrdinalIgnoreCase));
            return ToolResult?.Invoke(git) ?? Host.Tool(git, environment, timeout);
        }
        public (bool Docker, bool Wsl) Workloads() => Host.Workloads();
        public void Wait(TimeSpan delay) => Host.Wait(delay);
        public ConnectivityResult Run() => new Connectivity(this, Host.Plan).Verify();
    }
    static void RecoveryProbes()
    {
        var h = new Fixture();
        string root = New();
        var audit = new Audit(root, h, h.Plan);
        var evidence = new Evidence(root);
        using (new NetworkManager.Core.Maintenance.Journal(root).Enter())
            Reject(() => audit.Run(false), "V1-1149 busy audit");
        Check(h.Queries == 0 && h.StunCalls == 0 && !File.Exists(Path.Combine(root, "verification.json")), "V1-1149 no probes");
        var direct = new Fixture(Example.Static, NetworkManager.Core.Configuration.Compiler.Generate(NetworkManager.Core.Configuration.Samples.Input(5)));
        var singleStatic = new Audit(New(), direct, direct.Plan).Run(true, true);
        Check(singleStatic.Passed(direct.Revision, Audit.Version, true) && direct.AppliedKinds.SequenceEqual([Fault.Exit, Fault.Tun, Fault.Core]), "V1-1152 static exit only");
        var stage = singleStatic.Reports[1];
        var incomplete = singleStatic with { Reports = [singleStatic.Reports[0], stage with { Network = stage.Network! with { Attempts = stage.Network.Attempts[..1] } }, .. singleStatic.Reports.Skip(2)] };
        Check(!incomplete.Passed(direct.Revision, Audit.Version, true), "V1-1153 static incomplete evidence");
        direct.ExitResponse = () => new Web(Wire.Connected, 0, 200, "11.22.33.66", direct.Plan.Country);
        Check(new Connectivity(direct, direct.Plan).Verify() is { Passed: false, Check: "egress" }, "V1-1153 static exact IP");
        var fake = new Probes();
        Check(!new Connectivity(fake, direct.Plan).Udp(direct.Plan.StaticIp!, [], out _), "V1-1153 static UDP response");
        var full = audit.Run(true, true);
        Check(full.Reports[1].Drills is [{ Kind: Fault.Front, Recovered: true }, { Kind: Fault.Exit, Recovered: true }] &&
            full.Reports[1].RecoveryAttempts is [{ Matched: true }, { Matched: true }], "V1-1151 both hops restored");
        Check(full.Reports.Select(x => x.Stage).Contains(Stage.NodeOutage) &&
            full.Reports.Any(x => x.Stage == Stage.CoreExit && x.Passed) &&
            full.Reports.Any(x => x.Stage == Stage.PostRecovery && x.Passed), "V1-1170 stage evidence");
        Check(full.Reports.Single(x => x.Stage == Stage.CoreExit).Drills is [{ Kind: Fault.Core, Confirmed: true, Recovered: true }] &&
            h.Core.Running && h.Core.Pid != 41, "V1-1183 core restart");
        Reject(() => evidence.Start(full.Id, true), "V1-1171 duplicate run");
        Reject(() => evidence.Start(Guid.Empty, true), "V1-1173 empty id");
        Check(!Guid.TryParseExact("../outside", "N", out _) && evidence.Latest().Id == full.Id, "V1-1173 scoped id");
        var single = audit.Run(false);
        Check(single.Reports is [{ Stage: Stage.Connectivity }] && evidence.Read(full.Id).Reports.Length == 6, "V1-1172 independent runs");
        foreach (var kind in new[] { "timeout", "http", "json", "persistent", "country", "post", "postfail" })
        {
            var host = new Fixture();
            int failure = 0;
            host.ExitResponse = () =>
            {
                if (host.Restores == (kind.StartsWith("post") ? 4 : 1))
                {
                    failure++;
                    if (kind == "persistent" || kind == "postfail") return new(Wire.Timeout);
                    if (kind == "country") return new(Wire.Connected, 0, 200, "11.22.33.55", "ZZ");
                    if (failure == 1) return kind switch
                    {
                        "timeout" => throw new TimeoutException(),
                        "http" => new(Wire.Connected, 0, 503),
                        "json" => throw new JsonException(),
                        _ => new(Wire.Blocked, 7)
                    };
                }
                return new(Wire.Connected, 0, 200, "11.22.33.55", host.Plan.Country);
            };
            var run = new Audit(New(), host, host.Plan).Run(true, true);
            var log = run.Reports[1].RecoveryAttempts!;
            if (kind == "post")
                Check(run.Failed == null && run.Reports[4].Network?.ExitLog is [{ Status: Wire.Blocked }, { Matched: true }], "V1-1154 transient recovery");
            else if (kind == "postfail")
                Check(run.Failed == Stage.PostRecovery && run.Reports[4].Network?.ExitLog?.Length == 3, "V1-1155 persistent recovery");
            else if (kind is "persistent" or "country")
                Check(run.Failed == Stage.NodeOutage && log.Length == (kind == "persistent" ? 3 : 1) && log.All(x => !x.Matched), "V1-1159 persistent or mismatch");
            else Check(run.Failed == null && log is [{ Matched: false }, { Matched: true }, { Matched: true }], "V1-1158 transient " + kind);
        }
        foreach (var kind in new[] { "leak", "restart", "readback", "outage" })
        {
            var host = new Fixture(kind == "readback" ? Example.CoreReadback : kind == "outage" ? Example.FrontLeak : Example.Normal)
            { CoreLeak = kind == "leak", CoreRestartFailure = kind == "restart" };
            var run = new Audit(New(), host, host.Plan).Run(true, true);
            if (kind == "outage")
            {
                Check(run.Failed == Stage.NodeOutage && host.Current == null && host.Restores == 1 && !run.Reports[1].Passed, "V1-1174 failed outage restored");
                continue;
            }
            bool failed = run.Failed == Stage.CoreExit && !run.Reports.Single(x => x.Stage == Stage.CoreExit).Passed;
            if (kind == "leak") Check(failed && host.Core.Running && host.Restores == 4, "V1-1184 core leak restored");
            if (kind == "restart") Check(failed && !host.Core.Running && host.Restores == 4, "V1-1185 failed restart recorded");
            if (kind == "readback") Check(failed && !host.Healthy, "V1-1186 failed readback");
        }
    }
    static void ProbeChecks()
    {
        var p = new Probes();
        using (var dns = new Barrier(6))
        using (var tools = new Barrier(3))
        {
            p.DnsBarrier = dns; p.ToolsBarrier = tools;
            Check(p.Run().Passed && dns.CurrentPhaseNumber == 1 && tools.CurrentPhaseNumber == 1, "V1-1157 concurrent probes joined");
            p.DnsBarrier = p.ToolsBarrier = null;
        }
        Check(p.Noninteractive, "V1-1165 noninteractive git environment");
        foreach (var mode in new string?[] { "direct", "global", null })
        {
            p.Mode = mode; p.WebCalls = 0;
            Check(p.Run() is { Passed: false, Check: "runtime" } && p.WebCalls == 0, "V1-1175 reject before HTTP");
        }
        p.Mode = "rule";
        foreach (var failure in new[] { new Web(Wire.Timeout, 28), new Web(Wire.Connected, 0, 503) })
        {
            int seen = 0;
            p.Response = (host, ip) => host == "ipinfo.io" && ++seen == 1 ? failure : p.Host.Http(host, ip);
            Check(p.Run() is { Passed: true, ExitAttempts: 2 }, "V1-1156 initial retry");
        }
        p.Response = null;
        foreach (var state in new[] { ToolState.StartFailed, ToolState.TimedOut })
        {
            p.ToolResult = git => git ? new(state) : new(ToolState.Passed, 0);
            Check(p.Run() is { Passed: false, GitAttempts.Length: 1, Npm: ToolState.Passed }, state == ToolState.StartFailed ? "V1-1164 start failure" : "V1-1166 uncertain cleanup");
        }
        p.ToolResult = git => git ? new(ToolState.TimedOut, TreeStopped: true) : new(ToolState.Passed, 0);
        var report = JsonSerializer.Deserialize<ConnectivityResult>(JsonSerializer.Serialize(p.Run()))!;
        Check(!report.Passed && report.GitAttempts?.Length == 2 && report.GitAttempts.All(x => x.State == ToolState.TimedOut) && report.Npm == ToolState.Passed, "V1-1162 retained timeouts");
        int retries = 0;
        p.ToolResult = git => git && ++retries == 1 ? new(ToolState.TimedOut, TreeStopped: true) : new(ToolState.Passed, 0);
        Check(p.Run() is { Passed: true, GitAttempts: [{ State: ToolState.TimedOut }, { State: ToolState.Passed }] }, "V1-1163 retry retained");
        foreach (bool failedGit in new[] { true, false })
        {
            p.ToolResult = git => git == failedGit ? new(ToolState.Failed, 1) : new(ToolState.Passed, 0);
            Check(p.Run() is { Passed: false, Check: "tools" }, "V1-1160 required tool");
        }
        p.ToolResult = null;
        p.Route = d => d with { Routes = [] };
        Check(p.Run() is { Passed: false, Check: "udp_egress" }, "V1-1176 missing UDP route");
        Check(!p.Run().Passed, "V1-1160 required UDP");
        foreach (var chain in new[] { new[] { "DIRECT" }, new[] { "Other", "Claude-Overseas-Pinned" }, new[] { p.Host.Plan.Node, "DIRECT", "Claude-Overseas-Pinned" } })
        {
            p.Route = d => d with { Routes = [d.Routes[0] with { Chain = chain }] };
            Check(!p.Run().Passed, "V1-1181 not pinned");
        }
        foreach (int variant in new[] { 0, 1, 2 })
        {
            p.Route = d => d with { Routes = variant switch { 0 => [], 1 => [d.Routes[0] with { SourcePort = 45679 }], _ => [d.Routes[0], d.Routes[0]] } };
            Check(!p.Run().Passed, "V1-1182 missing wrong ambiguous");
        }
        p.Route = d => d with { SocketOpen = false };
        Check(!p.Run().Passed, "V1-1187 closed socket evidence");
        p.Route = d => d;
        Check(p.Run() is { Passed: true, Attempts: [{ Routed: true }] }, "V1-1180 pinned UDP");
        p.Host.Example = Example.SameCountry;
        foreach (var country in new string?[] { "ZZ", null })
        {
            p.Response = (host, ip) => ip == null ? p.Host.Http(host) : country == null ? throw new IOException() : new Web(Wire.Connected, 0, 200, ip, country);
            Check(p.Run() is { Passed: false, Attempts: [{ Routed: true, Region: false }] }, country == null ? "V1-1179 unavailable region" : "V1-1177 mismatch");
        }
        p.Host.Example = Example.Normal; p.Response = null;
        p.UdpCalls = 0;
        p.Route = d => p.UdpCalls == 1 ? throw new TimeoutException() : d;
        var retry = p.Run();
        Check(retry.Passed && retry.Attempts is [{ Status: Wire.Timeout }, { Routed: true }] &&
            retry.Attempts[0].Host == retry.Attempts[1].Host && retry.Attempts[0].Port == retry.Attempts[1].Port, "V1-1197 retain timeout");
        foreach (bool timeout in new[] { true, false })
        {
            p.Route = d => timeout ? throw new TimeoutException() : d with { Routes = [] };
            p.UdpCalls = 0;
            Check(!p.Run().Passed && p.UdpCalls == (timeout ? 4 : 1), timeout ? "V1-1199 exhausted" : "V1-1199 unpinned leak fails immediately");
        }
        foreach (var kind in new[] { HttpRequestError.ConnectionError, HttpRequestError.SecureConnectionError,
            HttpRequestError.ResponseEnded, HttpRequestError.NameResolutionError })
            Check(NetworkManager.Core.Integration.WindowsProbes.IsBlocked(new HttpRequestException(kind, "blocked")),
                "WindowsProbes.IsBlocked " + kind);
        foreach (var code in new[] { System.Net.Sockets.SocketError.ConnectionReset,
            System.Net.Sockets.SocketError.ConnectionRefused, System.Net.Sockets.SocketError.AccessDenied })
            Check(NetworkManager.Core.Integration.WindowsProbes.IsBlocked(
                new HttpRequestException("sock", new System.Net.Sockets.SocketException((int)code))),
                "WindowsProbes.IsBlocked socket " + code);
        Check(NetworkManager.Core.Integration.WindowsProbes.IsBlocked(new HttpRequestException("io", new IOException("eof"))),
            "WindowsProbes.IsBlocked nested IOException");
        Check(!NetworkManager.Core.Integration.WindowsProbes.IsBlocked(new HttpRequestException(HttpRequestError.Unknown, "other")),
            "WindowsProbes.IsBlocked rejects generic unknown error");
        var probeWork = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "nm-probe-args-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var npmArgs = NetworkManager.Core.Integration.WindowsProbes.NpmPingArgs(@"C:\Program Files\nodejs\node_modules\npm\bin\npm-cli.js", probeWork);
            var userCfg = npmArgs.Single(a => a.StartsWith("--userconfig=", StringComparison.Ordinal))["--userconfig=".Length..];
            var globalCfg = npmArgs.Single(a => a.StartsWith("--globalconfig=", StringComparison.Ordinal))["--globalconfig=".Length..];
            Check(Path.IsPathFullyQualified(userCfg) && Path.IsPathFullyQualified(globalCfg) &&
                userCfg.StartsWith(probeWork, StringComparison.OrdinalIgnoreCase) &&
                globalCfg.StartsWith(probeWork, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(Path.GetFullPath(userCfg), Path.GetFullPath(globalCfg), StringComparison.OrdinalIgnoreCase) &&
                !userCfg.EndsWith("NUL", StringComparison.OrdinalIgnoreCase) &&
                !globalCfg.EndsWith("NUL", StringComparison.OrdinalIgnoreCase),
                "WindowsProbes.NpmPingArgs uses distinct config paths under work dir");
        }
        finally { if (Directory.Exists(probeWork)) Directory.Delete(probeWork, true); }
        Check(NetworkManager.Core.Integration.WindowsAudit.Probe(() => throw new TimeoutException(), default) == Wire.Timeout,
            "WindowsAudit.Probe maps TimeoutException to Wire.Timeout");
        Check(NetworkManager.Core.Integration.WindowsAudit.Probe(() => throw new OperationCanceledException(), default) == Wire.Timeout,
            "WindowsAudit.Probe maps non-caller OperationCanceledException to Wire.Timeout");
        Check(NetworkManager.Core.Integration.WindowsAudit.Probe(() => throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.AccessDenied), default) == Wire.Blocked,
            "WindowsAudit.Probe maps AccessDenied to Wire.Blocked");
        using (var probeStop = new CancellationTokenSource())
        {
            probeStop.Cancel();
            bool cancelled = false;
            try { _ = NetworkManager.Core.Integration.WindowsAudit.Probe(() => throw new OperationCanceledException(probeStop.Token), probeStop.Token); }
            catch (OperationCanceledException) { cancelled = true; }
            Check(cancelled, "WindowsAudit.Probe propagates caller cancellation");
        }
    }
}
