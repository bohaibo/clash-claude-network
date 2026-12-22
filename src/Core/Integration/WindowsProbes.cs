using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using NetworkManager.Core.Diagnostics;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Integration;

// Construction has no I/O. The desktop preview never selects this transport.
internal sealed class WindowsProbes(Func<Controller> connect, Func<bool> sourcesCurrent,
    string work, string? git, string? node, string? npmScript, CancellationToken stop) : IProbes
{
    CancellationTokenSource Limit(int seconds)
    {
        stop.ThrowIfCancellationRequested();
        var timer = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timer.CancelAfter(TimeSpan.FromSeconds(seconds));
        return timer;
    }
    JsonObject Get(Call call)
    {
        using var timer = Limit(5);
        try { return connect().Send(call, timer.Token).GetAwaiter().GetResult()!; }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new TimeoutException(); }
    }
    public Live Runtime() => new(Get(Call.Config), Get(Call.Proxies), Get(Call.Rules), sourcesCurrent());

    internal static bool IsBlocked(HttpRequestException ex)
    {
        if (ex.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError or
            HttpRequestError.ResponseEnded or HttpRequestError.NameResolutionError) return true;
        for (Exception? cur = ex.InnerException; cur != null; cur = cur.InnerException)
        {
            if (cur is SocketException se && se.SocketErrorCode is SocketError.AccessDenied or SocketError.NetworkUnreachable or
                SocketError.HostUnreachable or SocketError.ConnectionRefused or SocketError.ConnectionReset or
                SocketError.ConnectionAborted or SocketError.TimedOut) return true;
            if (cur is IOException or System.Security.Authentication.AuthenticationException) return true;
        }
        return false;
    }
    public Web Http(string host, string? lookup = null)
    {
        var uri = ProbeRequests.WebAddress(host, lookup);
        using var timer = Limit(12);
        using var client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(6)
        })
        { MaxResponseContentBufferSize = 65536 };
        try
        {
            using var request = new HttpRequestMessage(host is "www.taobao.com" or "www.baidu.com" ? HttpMethod.Head : HttpMethod.Get, uri);
            using var response = client.Send(request, HttpCompletionOption.ResponseHeadersRead, timer.Token);
            int code = (int)response.StatusCode;
            if (host != "ipinfo.io" || code != 200) return new(Wire.Connected, 0, code);
            response.Content.LoadIntoBufferAsync(65536, timer.Token).GetAwaiter().GetResult();
            var body = Files.Json(response.Content.ReadAsByteArrayAsync(timer.Token).GetAwaiter().GetResult());
            return new(Wire.Connected, 0, code, body.Str("ip"), body.Str("country"));
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { return new(Wire.Timeout, 28); }
        catch (HttpRequestException ex) when (IsBlocked(ex)) { return new(Wire.Blocked, 7); }
        catch (HttpRequestException) { return new(Wire.Error); }
    }
    public DnsReply Query(string server, string host, int kind, bool tcp, string? source)
    {
        Need(server == "8.8.8.8");
        ProbePolicy.Check(server);
        var token = (ushort)RandomNumberGenerator.GetInt32(65536);
        var query = ProbeRequests.Dns(host, kind, token);
        var target = new IPEndPoint(IPAddress.Parse(server), 53);
        using var timer = Limit(5);
        using var socket = new Socket(AddressFamily.InterNetwork, tcp ? SocketType.Stream : SocketType.Dgram, tcp ? ProtocolType.Tcp : ProtocolType.Udp);
        if (source != null) { ProbePolicy.Check(source); socket.Bind(new IPEndPoint(IPAddress.Parse(source), 0)); }
        try
        {
            socket.ConnectAsync(target, timer.Token).AsTask().GetAwaiter().GetResult();
            byte[] answer;
            if (tcp)
            {
                using var stream = new NetworkStream(socket);
                byte[] size = new byte[2];
                BinaryPrimitives.WriteUInt16BigEndian(size, checked((ushort)query.Length));
                stream.WriteAsync(size, timer.Token).AsTask().GetAwaiter().GetResult();
                stream.WriteAsync(query, timer.Token).AsTask().GetAwaiter().GetResult();
                stream.ReadExactlyAsync(size, timer.Token).AsTask().GetAwaiter().GetResult();
                answer = new byte[BinaryPrimitives.ReadUInt16BigEndian(size)];
                stream.ReadExactlyAsync(answer, timer.Token).AsTask().GetAwaiter().GetResult();
            }
            else
            {
                Need(socket.SendAsync(query, SocketFlags.None, timer.Token).AsTask().GetAwaiter().GetResult() == query.Length);
                byte[] packet = new byte[65535];
                int n = socket.ReceiveAsync(packet, SocketFlags.None, timer.Token).AsTask().GetAwaiter().GetResult();
                answer = packet[..n];
            }
            return new(answer, token, target.Equals(socket.RemoteEndPoint));
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new TimeoutException(); }
    }
    public Datagram Stun(string host, int port)
    {
        ProbePolicy.Check(host);
        Need(port is > 0 and <= 65535);
        using var timer = Limit(5);
        try
        {
            var ip = Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, timer.Token).GetAwaiter().GetResult().First();
            ProbePolicy.Check(ip.ToString());
            var target = new IPEndPoint(ip, port);
            byte[] token = RandomNumberGenerator.GetBytes(12);
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.ConnectAsync(target, timer.Token).AsTask().GetAwaiter().GetResult();
            Need(socket.SendAsync(ProbeRequests.Binding(token), SocketFlags.None, timer.Token).AsTask().GetAwaiter().GetResult() == 20);
            byte[] response = new byte[65535];
            int n = socket.ReceiveAsync(response, SocketFlags.None, timer.Token).AsTask().GetAwaiter().GetResult();
            var routes = ProbeRequests.Routes(Get(Call.Connections));
            return new(response[..n], token, target, (IPEndPoint)socket.RemoteEndPoint!, ((IPEndPoint)socket.LocalEndPoint!).Port, socket.Connected, routes);
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new TimeoutException(); }
    }
    internal static string[] NpmPingArgs(string npmScript, string work) =>
    [
        npmScript, "ping", "--registry=https://registry.npmjs.org", "--fetch-retries=0", "--fetch-timeout=12000",
        "--update-notifier=false", "--userconfig=" + Files.Child(work, "npm-user.rc"),
        "--globalconfig=" + Files.Child(work, "npm-global.rc"), "--cache=" + Files.Child(work, "npm-cache")
    ];
    public ToolAttempt Tool(bool isGit, IReadOnlyDictionary<string, string> environment, TimeSpan timeout)
    {
        var file = isGit ? git : node;
        if (file == null || !isGit && npmScript == null) return new(ToolState.Missing);
        Need(Path.IsPathFullyQualified(file) && !file.StartsWith(@"\\") && Files.Names.Equals(Path.GetFileName(file), isGit ? "git.exe" : "node.exe"));
        if (!isGit) Need(Path.IsPathFullyQualified(npmScript!) && !npmScript!.StartsWith(@"\\") && Path.GetFileName(npmScript) == "npm-cli.js");
        ProbePolicy.Check(isGit ? "github.com" : "registry.npmjs.org");
        using var timer = Limit(checked((int)timeout.TotalSeconds));
        var info = new ProcessStartInfo(file) { WorkingDirectory = work, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var key in info.Environment.Keys.ToArray())
            if (key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase) || key.StartsWith("npm_", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("NODE_", StringComparison.OrdinalIgnoreCase) || key.EndsWith("_PROXY", StringComparison.OrdinalIgnoreCase)) info.Environment.Remove(key);
        if (!isGit)
        {
            info.Environment.Remove("HOME");
            info.Environment.Remove("NPM_CONFIG_PREFIX");
        }
        foreach (var key in new[] { "GIT_TERMINAL_PROMPT", "GCM_INTERACTIVE", "GIT_ASKPASS" })
            if (environment.TryGetValue(key, out var val)) info.Environment[key] = val;
        info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        info.Environment["GIT_CONFIG_GLOBAL"] = "NUL";
        info.Environment["GIT_CEILING_DIRECTORIES"] = Path.GetDirectoryName(work);
        string[] args = isGit ? ["-c", "credential.helper=", "-c", "core.askPass=", "-c", "http.followRedirects=false", "ls-remote", "https://github.com/git/git", "HEAD"] :
            NpmPingArgs(npmScript!, work);
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var child = new Process { StartInfo = info };
        try { if (!child.Start()) return new(ToolState.StartFailed); }
        catch (System.ComponentModel.Win32Exception) { return new(ToolState.StartFailed); }
        try
        {
            child.StandardInput.Close();
            Task.WhenAll(child.StandardOutput.BaseStream.CopyToAsync(Stream.Null, timer.Token),
                child.StandardError.BaseStream.CopyToAsync(Stream.Null, timer.Token), child.WaitForExitAsync(timer.Token))
                .WaitAsync(timer.Token).GetAwaiter().GetResult();
            return new(child.ExitCode == 0 ? ToolState.Passed : ToolState.Failed, child.ExitCode);
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            bool alive = !child.HasExited;
            if (alive) child.Kill(true);
            return new(ToolState.TimedOut, TreeStopped: alive && child.WaitForExit(5000));
        }
        finally { if (!child.HasExited) child.Kill(true); }
    }
    public (bool Docker, bool Wsl) Workloads() => (File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Docker\Docker\Docker Desktop.exe")),
        File.Exists(Path.Combine(Environment.SystemDirectory, "wsl.exe")));
    public void Wait(TimeSpan duration) => Task.Delay(duration, stop).GetAwaiter().GetResult();
}

public static class ProbeRequests
{
    public static bool RecoveryReady(Func<string, Web> read)
    {
        foreach (var host in new[] { "www.baidu.com", "www.taobao.com", "www.cloudflare.com" })
        {
            try
            {
                if (read(host) is { Status: Wire.Connected, Exit: 0, Code: 200 or 301 or 302 }) return true;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or HttpRequestException) { }
        }
        return false;
    }
    public static Uri WebAddress(string host, string? lookup)
    {
        ProbePolicy.Check(host);
        if (lookup != null) { ProbePolicy.Check(lookup); Need(host == "ipinfo.io" && Networks.Public(lookup)); }
        return host switch
        {
            "ipinfo.io" => new("https://ipinfo.io/" + (lookup == null ? "" : lookup + "/") + "json"),
            "www.cloudflare.com" => new("https://www.cloudflare.com/cdn-cgi/trace"),
            "www.baidu.com" or "www.taobao.com" => new("https://" + host + "/"),
            "2606:4700:4700::1111" => new("https://[2606:4700:4700::1111]/cdn-cgi/trace"),
            _ => throw new InvalidDataException()
        };
    }
    public static byte[] Dns(string host, int kind, ushort id)
    {
        ProbePolicy.Check(host);
        Need(host is "example.com" or "cloudflare.com" && kind is 1 or 64 or 65);
        var bytes = new List<byte> { (byte)(id >> 8), (byte)id, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (var label in host.Split('.')) { bytes.Add((byte)label.Length); bytes.AddRange(Encoding.ASCII.GetBytes(label)); }
        bytes.AddRange([0, 0, (byte)kind, 0, 1]);
        return bytes.ToArray();
    }
    public static byte[] Binding(byte[] token)
    {
        Need(token.Length == 12);
        return [0, 1, 0, 0, 0x21, 0x12, 0xa4, 0x42, .. token];
    }
    public static Connection[] Routes(JsonObject data)
    {
        Need(data["connections"] is JsonArray);
        static int Port(JsonNode? value) => int.TryParse(value?.ToString(), out int p) && p is > 0 and <= 65535 ? p : 0;
        return data.Rows("connections").Select(c =>
        {
            var m = c.Obj("metadata");
            return new Connection(m.Str("network"), Port(m["sourcePort"]), Port(m["destinationPort"]), m.Str("destinationIP"), m.Str("host"), c.Strings("chains"));
        }).ToArray();
    }
}
