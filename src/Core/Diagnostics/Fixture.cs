using System.Net;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

using NetworkManager.Core.Maintenance;
namespace NetworkManager.Core.Diagnostics;

public enum Example
{
    Normal, ConnectivityOnly, Static, FirewallDenied, DnsTruncated, AmbiguousUdp, ResidualConnection,
    FrontLeak, TunChanged, CoreAlive, RecoveryFailed, Ipv6Failed, RevisionChanged, FinalFirewall, WrongRegion, MissingTools,
    StaticError, TunDnsLeak, UnknownGuard, CoreReadback, ToolFailure, NoTcpControl, TimeoutFallback, SameCountry, MissingRuntime
}

// All observations are synthesized. There are no socket, browser, service or controller calls.
public sealed class Fixture : IAuditHost
{
    public Example Example { get; set; }
    public TestPlan Plan { get; }
    public string Installation => "fixture";
    public string Revision { get; set; }
    public bool Elevated { get; set; } = true;
    public List<Fault> AppliedKinds { get; } = [];
    public List<TimeSpan> Waits { get; } = [];
    public int Ipv6Checks, StunCalls, Restores, Queries;
    public Action<Guid>? OnStart, OnFault;
    public Func<Web>? ExitResponse;
    public bool CoreLeak, CoreRestartFailure, TunAdapterUp;
    public List<bool> DnsProtocols { get; } = [];
    public Guid LastGuard;
    public WatchState WatchStatus = WatchState.Finished;
    public Kernel Core = new(41, 200, new string('A', 64), true, true, 1);
    public FaultRequest? Current;
    public bool Closed, Healthy = true;
    readonly byte[] original;
    public Fixture(Example example = Example.Normal, Candidate? candidate = null)
    {
        Example = example;
        var c = candidate ?? Compiler.Generate(Samples.Input(example is Example.Static or Example.StaticError ? 3 : 1));
        original = Encoding.UTF8.GetBytes(c.Yaml);
        Revision = Files.Hash(original);
        Plan = TestPlan.From(c);
    }
    public Live Runtime()
    {
        var c = Plan.Candidate;
        var map = new JsonObject { [Model.Group] = new JsonObject { ["now"] = Plan.Node, ["all"] = new JsonArray(Plan.Node) } };
        foreach (var n in c.Document.Rows("proxies")) map[n.Str("name")] = n.Copy();
        foreach (var g in c.Document.Rows("proxy-groups").Where(g => g.Str("name") == Model.Front))
            map[Model.Front] = new JsonObject
            {
                ["type"] = g.Str("type"),
                ["all"] = g["proxies"]!.DeepClone(),
                ["now"] = Plan.Front[0],
                ["emptyFallback"] = "REJECT",
                ["testUrl"] = g.Str("url")
            };
        var rows = new JsonArray();
        foreach (var line in c.Document.Strings("rules"))
        {
            var f = line.Split(',');
            rows.Add(new JsonObject
            {
                ["type"] = f[0],
                ["proxy"] = f[0] switch { "AND" => f[^1], "MATCH" => f[1], _ => f[2] },
                ["payload"] = f[0] switch { "AND" => line[4..^7], "MATCH" => "", _ => f[1] }
            });
        }
        return new(c.Document.Copy(), new() { ["proxies"] = map }, new() { ["rules"] = rows }, Example != Example.MissingRuntime);
    }
    public Web Http(string host, string? lookup = null)
    {
        ProbePolicy.Check(host);
        if (host.Contains(':')) return new(Wire.Blocked, 7);
        if (host != "ipinfo.io") return new(Wire.Connected, 0, 200);
        if (Current != null && !(Current.Kind == Fault.Front && Example == Example.FrontLeak)) return new(Wire.Timeout, 28);
        if (lookup == null && ExitResponse != null) return ExitResponse();
        return new(Wire.Connected, 0, 200, lookup ?? Plan.StaticIp ?? "11.22.33.55", Example == Example.WrongRegion ? "ZZ" : Plan.Country);
    }
    public DnsReply Query(string server, string host, int kind, bool tcp, string? source)
    {
        Interlocked.Increment(ref Queries);
        var bytes = new List<byte> { 0x12, 0x34, 0x81, 0x80, 0, 1, 0, (byte)(kind == 1 ? 1 : 0), 0, 0, 0, 0 };
        foreach (var label in host.Split('.')) { bytes.Add((byte)label.Length); bytes.AddRange(Encoding.ASCII.GetBytes(label)); }
        bytes.AddRange([0, 0, (byte)kind, 0, 1]);
        if (kind == 1) bytes.AddRange([192, 12, 0, 1, 0, 1, 0, 0, 0, 5, 0, 4, 198, 18, 0, 42]);
        if (Example == Example.DnsTruncated) bytes.RemoveAt(bytes.Count - 1);
        return new(bytes.ToArray(), 0x1234, true);
    }
    public Datagram Stun(string host, int port)
    {
        StunCalls++;
        if (Example == Example.StaticError) throw new IOException();
        if (Plan.StaticIp != null || Example == Example.TimeoutFallback && StunCalls <= 2) throw new TimeoutException();
        var bytes = Convert.FromHexString("0101000C2112A4420102030405060708090A0B0C0020000800013326");
        var mapped = IPAddress.Parse(Example == Example.SameCountry ? "11.22.33.66" : "11.22.33.55").GetAddressBytes();
        for (int i = 0; i < 4; i++) mapped[i] ^= bytes[4 + i];
        var endpoint = new IPEndPoint(IPAddress.Parse("192.0.2.1"), port);
        var row = new Connection("udp", 60000, port, "192.0.2.1", host, [Plan.Node, Model.Group]);
        return new([.. bytes, .. mapped], bytes[8..20], endpoint, endpoint, 60000, true, Example == Example.AmbiguousUdp ? [row, row] : [row]);
    }
    public ToolAttempt Tool(bool git, IReadOnlyDictionary<string, string> environment, TimeSpan timeout) => Example switch
    {
        Example.MissingTools => new(ToolState.Missing),
        Example.ToolFailure => new(ToolState.Passed, 1),
        _ => new(ToolState.Passed, 0)
    };
    public (bool Docker, bool Wsl) Workloads() => (true, true);
    public void Wait(TimeSpan duration) => Waits.Add(duration);
    public Firewall FirewallCheck(TimeSpan tunWait)
    {
        Waits.Add(tunWait);
        bool ok = tunWait == TimeSpan.Zero ? Example != Example.FinalFirewall : Example != Example.FirewallDenied;
        return new(Elevated, true, true, true, true, ok, true, true, true);
    }
    public bool RecheckIpv6()
    {
        Ipv6Checks++;
        if (Example == Example.RevisionChanged) Revision = new string('b', 64);
        return Example != Example.Ipv6Failed;
    }
    public Kernel Observe() => Core;
    public byte[] RuntimeFile() => original.ToArray();
    public bool ActiveMatches(byte[] input) => Healthy && original.SequenceEqual(input);
    public void StartWatch(FaultRequest request) { LastGuard = request.Id; OnStart?.Invoke(request.Id); WatchStatus = WatchState.Ready; }
    public WatchState Watch(Guid id) => LastGuard == id ? WatchStatus : WatchState.Unknown;
    JsonObject? broken;
    public void Apply(FaultRequest request)
    {
        if (request.Kind is Fault.Front or Fault.Exit) broken = request.WithBrokenPorts(Plan.Candidate);
        Current = request;
        WatchStatus = Example == Example.UnknownGuard ? WatchState.Unknown : WatchState.Running;
        AppliedKinds.Add(request.Kind);
        OnFault?.Invoke(request.Id);
        if (request.Kind == Fault.Tun) Core = Core with { Tun = false, Up = TunAdapterUp ? 1 : 0, Birth = Example == Example.TunChanged ? 202 : 200 };
        if (request.Kind == Fault.Core && Example != Example.CoreAlive) Core = Core with { Service = false, Pid = 0, Running = false, Tun = false, Up = 0 };
    }
    public bool Applied(FaultRequest request) => Current == request &&
        (request.Nodes.Length == 0 || JsonNode.DeepEquals(broken, request.WithBrokenPorts(Plan.Candidate)));
    public bool CloseAndCheck(string[] affected) => Closed = affected.Contains(Plan.Node) && Example != Example.ResidualConnection;
    public Wire NewTcp(bool domestic) => Current == null ? (Example == Example.NoTcpControl ? Wire.Error : Wire.Connected) : Current.Kind == Fault.Core && CoreLeak ? Wire.Connected : Wire.Blocked;
    public Wire NewDns(bool tcp)
    {
        DnsProtocols.Add(tcp);
        return Example == Example.TunDnsLeak && tcp ? Wire.Connected : Wire.Timeout;
    }
    public void Restore(Fault kind, byte[] input, TimeSpan timeout)
    {
        Restores++;
        if (Example == Example.RecoveryFailed || kind == Fault.Core && CoreRestartFailure) { WatchStatus = WatchState.Failed; throw new IOException(); }
        Core = new(kind == Fault.Core ? 55 : 41, kind == Fault.Core ? 201 : 200, Core.Hash, true, true, 1);
        Healthy = kind != Fault.Core || Example != Example.CoreReadback;
        broken = null;
        Current = null;
        WatchStatus = WatchState.Finished;
    }
    public bool DnsCacheCleared() => Current == null;
}
