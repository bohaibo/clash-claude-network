using System.Net;
using System.Text.Json;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Diagnostics;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Integration;

// An independently owned process must confirm readiness and the exact service/core identity.
// No desktop fallback to in-process stop, kill or restart is allowed.
internal interface IWatchProcess
{
    void Start(FaultRequest request);
    WatchState State(Guid id);
    Kernel Inspect();
    void StopCore(Guid id, ImageId core);
    void RestartCore(Guid id, ImageId original, TimeSpan timeout);
    void Finish(Guid id);
}

internal sealed class WindowsAudit(LocalStore store, string snapshot, EnvironmentView expected, TestPlan plan, WindowsProbes wire,
    IWatchProcess supervisor, Func<Controller> connect, CancellationToken stop) : IAuditHost
{
    public string Installation => store.Root;
    public bool Elevated => expected.Admin;
    string PathOf(string name) => Files.Child(expected.Root, name);
    public byte[] RuntimeFile() => File.ReadAllBytes(PathOf("clash-verge.yaml"));
    public string Revision => CurrentRevision(store.Root,expected.Root);
    internal static string CurrentRevision(string root,string client) => Digest(new
    {
        plan = Files.Hash(File.ReadAllBytes(Files.Child(root, "plan.json"))),
        runtime = Files.Hash(File.ReadAllBytes(Files.Child(client,"clash-verge.yaml"))),
        index = Files.Hash(File.ReadAllBytes(Files.Child(client,"profiles.yaml")))
    });
    public Kernel Observe() => supervisor.Inspect();
    public Live Runtime() => wire.Runtime();
    public Web Http(string host, string? lookup = null) => wire.Http(host, lookup);
    public DnsReply Query(string server, string host, int kind, bool tcp, string? source) => wire.Query(server, host, kind, tcp, source);
    public Datagram Stun(string host, int port) => wire.Stun(host, port);
    public ToolAttempt Tool(bool git, IReadOnlyDictionary<string, string> environment, TimeSpan timeout) => wire.Tool(git, environment, timeout);
    public (bool Docker, bool Wsl) Workloads() => wire.Workloads();
    public void Wait(TimeSpan duration) => wire.Wait(duration);
    public bool ActiveMatches(byte[] original)
    {
        if (!original.SequenceEqual(RuntimeFile()) || Files.Text(original) != plan.Candidate.Yaml) return false;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Confirmation.ReadBack(connect(), plan.Candidate, deadline.Token).GetAwaiter().GetResult();
        return true;
    }
    void Native(NativeStep step, CancellationToken token)
    {
        var directory = Files.Child(store.Root, "snapshots/" + Files.Leaf(snapshot));
        Need(Files.Names.Equals(Files.Read(Files.Child(store.Root, "plan.json")).Str("snapshot"), directory));
        WindowsSystem.Run(step, directory, expected.Core.Path, plan.Country, token).GetAwaiter().GetResult();
    }
    public Firewall FirewallCheck(TimeSpan wait)
    {
        Need(Elevated);
        Native(wait > TimeSpan.Zero ? NativeStep.VerifyFirewallWait : NativeStep.VerifyFirewall, stop);
        var core = Observe();
        Need(core is { Service: true, Running: true, Up: 1, Tun: true } && core.Hash == expected.Core.Hash && ActiveMatches(RuntimeFile()));
        // The native call fails unless all profiles, both stores and rule parameters matched.
        return new(true, true, true, true, true, true, true, true, true);
    }
    public bool RecheckIpv6()
    {
        Need(Elevated);
        using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        Native(NativeStep.Recheck, timer.Token);
        return true;
    }
    FaultRequest? current;
    bool flushed;
    internal void Attach(Guid id, bool supervisorStarting = false)
    {
        var folder = Files.Child(store.Root, "tun-drills/" + id.ToString("N"));
        var record = Files.Read(Files.Child(folder, "guard.json")).Deserialize<GuardRecord>()!;
        Need(id != Guid.Empty && id == record.Id && record.Revision == Revision && record.Installation == Digest(Installation)
            && (supervisorStarting || Watch(id) is WatchState.Finished or WatchState.Failed));
        current = new(id, record.Kind, [], TimeSpan.Zero);
    }
    public void StartWatch(FaultRequest request)
    {
        Need(Elevated && current == null);
        supervisor.Start(request);
        current = request;
    }
    public WatchState Watch(Guid id) => supervisor.State(id);
    public void Apply(FaultRequest request)
    {
        Need(current == request && Watch(request.Id) is WatchState.Ready or WatchState.Running && ActiveMatches(RuntimeFile()));
        var kernel = Observe();
        Need(kernel.Pid == expected.Core.Process.Pid && kernel.Birth == expected.Core.Process.Birth && kernel.Hash == expected.Core.Hash);
        if (request.Kind == Fault.Core) supervisor.StopCore(request.Id, expected.Core);
        else if (request.Kind == Fault.Tun)
        {
            connect().Send(Call.DisableTun, stop).GetAwaiter().GetResult();
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(stop);
            wait.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                while (true)
                {
                    var state = Observe();
                    if (!state.Tun && state.Up == 0) break;
                    Task.Delay(200, wait.Token).GetAwaiter().GetResult();
                }
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
        }
        else connect().Send(Call.Reload, stop, YamlCodec.Dump(request.WithBrokenPorts(plan.Candidate))).GetAwaiter().GetResult();
    }
    public bool Applied(FaultRequest request)
    {
        if (current != request) return false;
        if (request.Kind is Fault.Core or Fault.Tun) return true; // DrillStore verifies actual process, TUN and service observations on both sides.
        var rows = connect().Send(Call.Proxies, stop).GetAwaiter().GetResult()!.Obj("proxies");
        return request.Nodes.All(n => rows[n] is JsonObject) && rows.Obj(Group).Str("now") == plan.Node;
    }
    public bool CloseAndCheck(string[] affected)
    {
        var api = connect();
        string[] Matches() => api.Send(Call.Connections, stop).GetAwaiter().GetResult()!.Rows("connections")
            .Where(row => row.Strings("chains").Intersect(affected).Any()).Select(row => row.Str("id")).ToArray();
        var before = Matches();
        foreach (var id in before)
        {
            try { api.Send(Call.Close, stop, id).GetAwaiter().GetResult(); }
            catch (InvalidDataException) { }
        }
        return !before.Intersect(Matches()).Any();
    }
    internal static Wire Probe(Action test, CancellationToken stop)
    {
        try { test(); return Wire.Connected; }
        catch (TimeoutException) { return Wire.Timeout; }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { return Wire.Timeout; }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AccessDenied or SocketError.NetworkUnreachable or SocketError.HostUnreachable) { return Wire.Blocked; }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut) { return Wire.Timeout; }
        catch (IOException) { return Wire.Error; }
    }
    public Wire NewTcp(bool domestic) => Probe(() =>
    {
        string host = domestic ? "223.5.5.5" : "1.1.1.1";
        ProbePolicy.Check(host);
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timer.CancelAfter(TimeSpan.FromSeconds(4));
        using var socket = new TcpClient(AddressFamily.InterNetwork);
        socket.ConnectAsync(IPAddress.Parse(host), 443, timer.Token).AsTask().GetAwaiter().GetResult();
    }, stop);
    public Wire NewDns(bool tcp) => Probe(() => wire.Query("8.8.8.8", "example.com", 1, tcp, null), stop);
    public void Restore(Fault kind, byte[] original, TimeSpan timeout)
    {
        var request = current ?? throw new InvalidDataException();
        Need(request.Kind == kind && original.SequenceEqual(RuntimeFile()));
        using var timer = new CancellationTokenSource(timeout);
        if (kind == Fault.Core) supervisor.RestartCore(request.Id, expected.Core, timeout);
        while (true)
        {
            timer.Token.ThrowIfCancellationRequested();
            try
            {
                var api = connect();
                api.Send(Call.Reload, timer.Token, Files.Text(original)).GetAwaiter().GetResult();
                Confirmation.ReadBack(api, plan.Candidate, timer.Token).GetAwaiter().GetResult();
                if (kind is Fault.Core or Fault.Tun)
                {
                    var now = Observe();
                    Need(now is { Running: true, Service: true, Tun: true, Up: 1 });
                }
                break;
            }
            catch (Exception ex) when (kind is Fault.Core or Fault.Tun && ex is IOException or InvalidDataException or InvalidOperationException)
            {
                Task.Delay(500, timer.Token).GetAwaiter().GetResult();
            }
        }
        if (kind == Fault.Core) flushed = Cleanup.FlushWindows(timer.Token).GetAwaiter().GetResult();
    }
    public void ConfirmRestored(Guid id)
    {
        Need(current?.Id == id);
        supervisor.Finish(id);
        current = null;
    }
    public bool DnsCacheCleared() => flushed;
}
