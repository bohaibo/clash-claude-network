using System.Net;
using NetworkManager.Core.Integration;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

using NetworkManager.Core.Maintenance;
namespace NetworkManager.Core.Diagnostics;

public enum Wire { Connected, Blocked, Timeout, Error }
public enum ToolState { Missing, Passed, Failed, TimedOut, StartFailed }
public record ToolAttempt(ToolState State, int? Exit = null, bool TreeStopped = false);
public record Web(Wire Status, int? Exit = null, int Code = 0, string? Address = null, string? Country = null)
{
    public bool Ok => Status == Wire.Connected && Exit == 0 && Code == 200;
    public bool Denied => Status is Wire.Blocked or Wire.Timeout && Exit is > 0 && Code == 0;
}
public record DnsReply(byte[] Bytes, ushort Token, bool SourceMatches);
public record Connection(string Protocol, int SourcePort, int DestinationPort, string Destination, string Host, string[] Chain);
public record Datagram(byte[] Bytes, byte[] Token, IPEndPoint Target, IPEndPoint Sender, int Port, bool SocketOpen, Connection[] Routes);
public record TestPlan(Candidate Candidate, string Country, string? StaticIp, string[] Front)
{
    public string Node => Candidate.Profile.Node;
    public static TestPlan From(Candidate c)
    {
        string? ip = c.Profile.Source.Obj("x-portable-chain")["static_exit"]?["ip"]?.GetValue<string>();
        var exit = c.Profile.Source.Rows("proxies").Single(n => n.Str("name") == c.Profile.Node);
        string via = exit.Str("dialer-proxy");
        var group = c.Profile.Source.Rows("proxy-groups").SingleOrDefault(g => g.Str("name") == via);
        var plan = new TestPlan(c, c.Profile.RegionHint, ip, via == "" ? [] : group?.Strings("proxies") ?? [via]);
        plan.Validate();
        return plan;
    }
    public override string ToString() => "[local audit plan]";
    public void Validate()
    {
        var profile = Candidate.Profile;
        var meta = profile.Source.Obj("x-portable-chain");
        var chosen = profile.Source.Rows("proxies").Single(n => n.Str("name") == Node);
        var front = chosen.Str("dialer-proxy");
        var group = profile.Source.Rows("proxy-groups").SingleOrDefault(g => g.Str("name") == front);
        string[] expected = front == "" ? [] : group?.Strings("proxies") ?? [front];
        Need(Regex.IsMatch(Country, @"\A[A-Z]{2}\z") && Country == profile.RegionHint && Front.SequenceEqual(expected)
            && Front.All(m => profile.Source.Rows("proxies").Count(n => n.Str("name") == m) == 1)
            && (StaticIp == null ? !meta.ContainsKey("static_exit") : meta.Obj("static_exit").Str("ip") == StaticIp && Networks.Public(StaticIp)));
        if (StaticIp != null) ProbePolicy.Check(StaticIp);
    }
}
public record Live(JsonObject Config, JsonObject Proxies, JsonObject Rules, bool SourcesCurrent);
public record Adapter(string Name, bool Up, string[] Addresses);
public record AdapterProbe(string Adapter, string Source, bool Tcp, int Type, bool Passed);
public record Trial(string Host, int Port, Wire Status, bool Routed, bool Region);
public record ExitAttempt(Wire Status, int Code, bool Matched);
public record ConnectivityResult(bool Passed, string Check, ToolState? Git, ToolState? Npm, bool DockerPresent, bool WslPresent,
    Trial[] Attempts, bool? SameAddress, int DnsPassed, int ExitAttempts)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ExitAttempt[]? ExitLog { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ToolAttempt[]? GitAttempts { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ToolAttempt[]? NpmAttempts { get; init; }
}

// No default transport. Hosts supply observations while the coordinator owns the lease.
public interface IProbes
{
    Live Runtime();
    Web Http(string host, string? lookup = null);
    DnsReply Query(string server, string host, int kind, bool tcp, string? source);
    Datagram Stun(string host, int port);
    ToolAttempt Tool(bool git, IReadOnlyDictionary<string, string> environment, TimeSpan timeout);
    (bool Docker, bool Wsl) Workloads();
    void Wait(TimeSpan duration);
}

public sealed class Connectivity(IProbes probes, TestPlan plan)
{
    const string Server = "8.8.8.8", Geo = "ipinfo.io";
    static readonly int[] Types = [1, 64, 65];
    Web Http(string host, string? lookup = null)
    {
        ProbePolicy.Check(host);
        if (lookup != null) ProbePolicy.Check(lookup);
        return probes.Http(host, lookup);
    }
    public bool Domestic()
    {
        var a = Http("www.baidu.com");
        var b = Http("www.taobao.com");
        return a.Ok && b is { Status: Wire.Connected, Exit: 0, Code: 200 or 301 or 302 };
    }
    public bool ForeignDenied() => Http(Geo).Denied;
    public string Exit(out int attempts, List<ExitAttempt>? log = null)
    {
        for (attempts = 1; attempts <= 3; attempts++)
        {
            Web response;
            try { response = Http(Geo); }
            catch (TimeoutException) { response = new(Wire.Timeout); }
            catch (Exception e) when (e is IOException or JsonException or InvalidDataException) { response = new(Wire.Error); }
            bool matched = response.Ok && response.Country == plan.Country && response.Address != null &&
                Networks.Public(response.Address) && (plan.StaticIp == null || response.Address == plan.StaticIp);
            log?.Add(new(response.Status, response.Code, matched));
            if (response.Ok)
            {
                Need(matched, "出口证据不匹配");
                ProbePolicy.Check(response.Address!);
                return response.Address!;
            }
            if (attempts < 3) probes.Wait(TimeSpan.FromSeconds(2));
        }
        attempts = 3; throw new InvalidDataException("未确认海外出口");
    }
    IPAddress[] Dns(string host, int kind, bool tcp, string? source = null)
    {
        ProbePolicy.Check(host); ProbePolicy.Check(Server);
        if (source != null) ProbePolicy.Check(source);
        var answer = probes.Query(Server, host, kind, tcp, source);
        Need(answer.SourceMatches);
        return Packets.Dns(answer.Bytes, answer.Token, host, kind);
    }
    public AdapterProbe[] Adapters(IEnumerable<Adapter> adapters)
    {
        var result = new List<AdapterProbe>();
        foreach (var a in adapters.Where(a => a.Up))
            foreach (var source in a.Addresses.Distinct())
            {
                if (!IPAddress.TryParse(source, out var ip) || ip.GetAddressBytes().Length != 4 || IPAddress.IsLoopback(ip) ||
                   IPNetwork.Parse("169.254.0.0/16").Contains(ip) || ip.Equals(IPAddress.Any)) continue;
                foreach (var tcp in new[] { false, true })
                    foreach (int type in Types)
                    {
                        bool passed;
                        try { Dns("cloudflare.com", type, tcp, source); passed = true; } catch { passed = false; }
                        result.Add(new(a.Name, source, tcp, type, passed));
                    }
            }
        return result.ToArray();
    }
    ToolState Tool(bool git, List<ToolAttempt> history)
    {
        ProbePolicy.Check(git ? "github.com" : "registry.npmjs.org");
        var env = ProbePolicy.CleanEnvironment(new Dictionary<string, string>());
        if (git) { env["GIT_TERMINAL_PROMPT"] = "0"; env["GCM_INTERACTIVE"] = "Never"; env["GIT_ASKPASS"] = ""; }
        for (int n = 0; n < 2; n++)
        {
            var t = probes.Tool(git, env, TimeSpan.FromSeconds(20));
            history.Add(t);
            if (t.State == ToolState.Missing) return n == 0 ? ToolState.Missing : ToolState.Failed;
            if (t.State == ToolState.Passed && t.Exit == 0) return t.State;
            if (t.State == ToolState.StartFailed || t.State == ToolState.TimedOut && !t.TreeStopped) return t.State;
        }
        return ToolState.Failed;
    }
    public bool Udp(string tcp, List<Trial> attempts, out bool? same, string? explicitHost = null, int explicitPort = 19302)
    {
        same = null;
        Need(attempts.Count == 0 && explicitPort is > 0 and <= 65535);
        (string, int)[] targets = explicitHost == null ? [("stun.l.google.com", 19302), ("stun.cloudflare.com", 3478)] : [(explicitHost, explicitPort)];
        foreach (var (host, port) in targets)
        {
            ProbePolicy.Check(host);
            for (int i = 0; i < 2; i++)
            {
                Datagram d;
                try { d = probes.Stun(host, port); }
                catch (TimeoutException) { attempts.Add(new(host, port, Wire.Timeout, false, false)); continue; }
                catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException) { attempts.Add(new(host, port, Wire.Error, false, false)); continue; }
                string ip;
                try
                {
                    Need(d.Target.Port == port && d.Port is > 0 and <= 65535);
                    ip = Packets.Mapping(d.Bytes, d.Token, d.Target, d.Sender).Address.ToString();
                }
                catch (InvalidDataException) { attempts.Add(new(host, port, Wire.Error, false, false)); continue; }
                var matches = d.Routes.Where(r => r.Protocol.Equals("udp", StringComparison.OrdinalIgnoreCase) &&
                    r.SourcePort == d.Port && r.DestinationPort == port && (r.Host == host || r.Destination == d.Target.Address.ToString())).ToArray();
                bool pinned = d.SocketOpen && matches.Length == 1 && matches[0].Chain.Contains(plan.Node) &&
                    matches[0].Chain.Contains(Model.Group) && !matches[0].Chain.Contains("DIRECT", StringComparer.OrdinalIgnoreCase);
                bool region = false;
                if (pinned && plan.StaticIp == null)
                {
                    same = ip == tcp;
                    if (same.Value) region = true;
                    else
                    {
                        try { var geo = Http(Geo, ip); region = geo.Ok && geo.Address == ip && geo.Country == plan.Country; }
                        catch (Exception ex) when (ex is IOException or TimeoutException or System.Net.Sockets.SocketException or InvalidDataException) { region = false; }
                    }
                }
                attempts.Add(new(host, port, Wire.Connected, pinned, region));
                return region;
            }
        }
        return plan.StaticIp != null && attempts.Count > 0 && attempts.All(t => t.Status == Wire.Timeout);
    }
    public ConnectivityResult Verify()
    {
        string check = "runtime";
        var history = new List<Trial>();
        ToolState? git = null, npm = null; bool? same = null;
        int dns = 0, tries = 0;
        (bool Docker, bool Wsl) scope = default;
        var exitLog = new List<ExitAttempt>();
        var gitLog = new List<ToolAttempt>();
        var npmLog = new List<ToolAttempt>();
        ConnectivityResult Finish(bool success) => new(success, check, git, npm, scope.Docker, scope.Wsl, history.ToArray(), same, dns, tries)
            { ExitLog = exitLog.ToArray(), GitAttempts = gitLog.ToArray(), NpmAttempts = npmLog.ToArray() };
        try
        {
            plan.Validate();
            var live = probes.Runtime();
            Need(live.SourcesCurrent);
            Confirmation.Verify(plan.Candidate, live.Config, live.Proxies, live.Rules);
            check = "domestic"; Need(Domestic());
            check = "egress"; string tcp = Exit(out tries, exitLog);
            check = "dns";
            var queries = from type in Types from stream in new[] { false, true } select (type, stream);
            Task.WhenAll(queries.Select(query => Task.Run(() =>
            {
                Dns("cloudflare.com", query.type, query.stream);
                Interlocked.Increment(ref dns);
            }))).GetAwaiter().GetResult();
            check = "fake_ip"; Need(Dns("example.com", 1, false).Any(ip => IPNetwork.Parse("198.18.0.0/16").Contains(ip)));
            check = "ipv6"; Need(Http("2606:4700:4700::1111").Denied);
            check = "tools";
            bool routed = false;
            // Drain every probe before an outage or a recovery step may begin.
            Task.WhenAll(Task.Run(() => git = Tool(true, gitLog)), Task.Run(() => npm = Tool(false, npmLog)),
                Task.Run(() => routed = Udp(tcp, history, out same))).GetAwaiter().GetResult();
            Need(git is ToolState.Passed or ToolState.Missing && npm is ToolState.Passed or ToolState.Missing);
            check = "udp_egress"; Need(routed);
            check = "workload"; scope = probes.Workloads();
            check = "complete"; return Finish(true);
        }
        catch (Exception e) when (e is not OperationCanceledException) { return Finish(false); }
    }
}
