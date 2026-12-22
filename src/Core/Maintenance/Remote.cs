using System.Diagnostics;
using static NetworkManager.Core.Maintenance.GistLink;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Maintenance;

public interface IGistApi
{
    Task<JsonNode> Call(string route, JsonObject? body, CancellationToken stop);
}
internal sealed class GithubCli(string executable) : IGistApi
{
    const int MaxBytes = 4_000_000;
    static async Task<string> ReadBoundedAsync(Stream stream, int max, CancellationTokenSource work)
    {
        using var result = new MemoryStream();
        var buffer = new byte[16384];
        int n;
        while ((n = await stream.ReadAsync(buffer, work.Token)) != 0)
        {
            if (result.Length + n > max)
            {
                work.Cancel();
                throw new InvalidDataException("GitHub CLI 输出超出大小限制");
            }
            result.Write(buffer, 0, n);
        }
        return Files.Text(result.ToArray());
    }
    public async Task<JsonNode> Call(string route, JsonObject? body, CancellationToken stop)
    {
        Need(Path.IsPathFullyQualified(executable) && Path.GetFileName(executable).Equals("gh.exe", StringComparison.OrdinalIgnoreCase));
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Environment.SystemDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8
        };
        foreach (string arg in new[] { "api", "--hostname", "github.com", "--method", body == null ? "GET" : route == "gists" ? "POST" : "PATCH", route })
            info.ArgumentList.Add(arg);
        if (body != null) { info.ArgumentList.Add("--input"); info.ArgumentList.Add("-"); }
        foreach (string key in new[] { "GH_DEBUG", "GH_TOKEN", "GITHUB_TOKEN", "GH_HOST", "GH_CONFIG_DIR", "XDG_CONFIG_HOME" }) info.Environment.Remove(key);
        info.Environment["GH_PROMPT_DISABLED"] = "1";
        info.Environment["GH_NO_UPDATE_NOTIFIER"] = "1";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        Process? process = null;
        try
        {
            process = Process.Start(info) ?? throw new InvalidDataException();
            var output = ReadBoundedAsync(process.StandardOutput.BaseStream, MaxBytes, deadline);
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, deadline.Token);
            if (body != null) await process.StandardInput.WriteAsync(body.ToJsonString().AsMemory(), deadline.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(deadline.Token);
            await errors;
            string text = await output;
            Need(process.ExitCode == 0);
            return JsonNode.Parse(text)!;
        }
        catch
        {
            if (process != null)
            {
                try { if (!process.HasExited) process.Kill(true); } catch { }
            }
            throw new InvalidDataException("GitHub CLI 操作未确认");
        }
        finally
        {
            process?.Dispose();
        }
    }
}

internal sealed class GithubTokenApi(Func<string?> readToken, Func<int?>? readProxyPort = null) : IGistApi, IDisposable
{
    const int MaxBytes = 4_000_000;
    readonly object gate = new();
    readonly Dictionary<int, System.Net.Http.HttpClient> clients = new();
    int? preferredRoute;
    bool disposed;
    System.Net.Http.HttpClient ClientFor(int? via)
    {
        int key = via ?? 0;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (clients.TryGetValue(key, out var existing)) return existing;
            var handler = new System.Net.Http.SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = via != null,
                Proxy = via == null ? null : new System.Net.WebProxy("http://127.0.0.1:" + via),
                ConnectTimeout = TimeSpan.FromSeconds(10),
                PooledConnectionLifetime = TimeSpan.FromMinutes(2)
            };
            var client = new System.Net.Http.HttpClient(handler)
            {
                BaseAddress = new Uri("https://api.github.com/"),
                Timeout = Timeout.InfiniteTimeSpan
            };
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            client.DefaultRequestHeaders.UserAgent.ParseAdd("NetworkManager/3.0");
            clients[key] = client;
            return client;
        }
    }
    public async Task<JsonNode> Call(string route, JsonObject? body, CancellationToken stop)
    {
        string? token = readToken();
        Need(!string.IsNullOrWhiteSpace(token), "未配置 GitHub Token");
        var method = body == null ? System.Net.Http.HttpMethod.Get : route == "gists" ? System.Net.Http.HttpMethod.Post : System.Net.Http.HttpMethod.Patch;
        string? jsonBody = body?.ToJsonString();
        var ports = new List<int?>(2) { null };
        if (readProxyPort?.Invoke() is int port and > 0 and <= 65535) ports.Add(port);
        int? preferred;
        lock (gate) preferred = preferredRoute;
        if (preferred != null && ports.Remove(preferred)) ports.Insert(0, preferred);
        Exception? lastError = null;
        foreach (var via in ports)
        {
            stop.ThrowIfCancellationRequested();
            var client = ClientFor(via);
            using var req = new System.Net.Http.HttpRequestMessage(method, route);
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            if (jsonBody != null) req.Content = new System.Net.Http.StringContent(jsonBody, Encoding.UTF8, "application/json");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            System.Net.Http.HttpResponseMessage res;
            try
            {
                res = await client.SendAsync(req, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            }
            catch (Exception ex) when ((ex is System.Net.Http.HttpRequestException or IOException or OperationCanceledException) && !stop.IsCancellationRequested)
            {
                lastError = ex;
                continue;
            }
            using (res)
            {
                lock (gate) preferredRoute = via;
                if (!res.IsSuccessStatusCode)
                {
                    string reason = (int)res.StatusCode switch
                    {
                        401 => "GitHub Token 无效或已过期，请重新生成并保存。",
                        403 => "GitHub Token 缺少 gist 权限或触发访问限制，请确认已勾选 gist 权限。",
                        404 => "未找到该 Gist，请核对链接是否属于当前 GitHub 账号。",
                        _ => $"GitHub Token 请求失败（HTTP {(int)res.StatusCode}）。"
                    };
                    throw new InvalidDataException(reason);
                }
                long? contentLength = res.Content.Headers.ContentLength;
                Need(contentLength == null || contentLength <= MaxBytes, "GitHub API 响应超出大小限制");
                using var stream = await res.Content.ReadAsStreamAsync(timeout.Token);
                using var result = new MemoryStream();
                var buffer = new byte[16384];
                int n;
                while ((n = await stream.ReadAsync(buffer, timeout.Token)) != 0)
                {
                    Need(result.Length + n <= MaxBytes, "GitHub API 响应超出大小限制");
                    result.Write(buffer, 0, n);
                }
                return JsonNode.Parse(Files.Text(result.ToArray()))!;
            }
        }
        throw new InvalidDataException("无法连接 GitHub API，请检查网络或 Clash 代理状态。", lastError);
    }
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            foreach (var client in clients.Values) client.Dispose();
            clients.Clear();
        }
    }
}
internal sealed class AutoGistApi(string ghExe, Func<string?> readToken, Func<int?>? readProxyPort = null) : IGistApi, IDisposable
{
    readonly GithubTokenApi tokenApi = new(readToken, readProxyPort);
    public Task<JsonNode> Call(string route, JsonObject? body, CancellationToken stop)
        => !string.IsNullOrWhiteSpace(readToken())
            ? tokenApi.Call(route, body, stop)
            : new GithubCli(ghExe).Call(route, body, stop);
    public void Dispose() => tokenApi.Dispose();
}

public sealed class Remote(IGistApi api)
{
    static GistLink Secret(JsonObject gist)
    {
        Need(gist["public"]?.GetValue<bool>() == false && gist["files"] is JsonObject);
        return new("https://gist.github.com/" + gist.Obj("owner").Str("login") + "/" + gist.Str("id"));
    }
    public async Task<GistLink[]> Find(CancellationToken stop)
    {
        var result = new List<GistLink>();
        for (int page = 1; page <= 100; page++)
        {
            var list = (await api.Call("gists?per_page=100&page=" + page, null, stop)).AsArray();
            foreach (var item in list.Select(n => n!.AsObject()))
                if (item["public"]?.GetValue<bool>() == false && item.Obj("files").Any(f => f.Key is Android or Ios))
                    result.Add(Secret(item));
            if (list.Count < 100) break;
        }
        return result.ToArray();
    }
    internal async Task<string?> Inspect(GistLink link, bool ios, CancellationToken stop)
    {
        var account = (await api.Call("user", null, stop)).AsObject();
        Need(string.Equals(link.Page.Split('/')[3], account.Str("login"), StringComparison.OrdinalIgnoreCase));
        var gist = (await api.Call("gists/" + link.Id, null, stop)).AsObject();
        Need(Secret(gist) == link && gist.Obj("files").Any(p => p.Key is Android or Ios));
        if (!ios || gist.Obj("files")[Ios] is not JsonObject previous) return null;
        var match = Regex.Match(previous.Str("content"), "(?m)^" + Regex.Escape(Model.Group) +
            @" = (?:select|relay),CCN-([0-9a-f]{12})-1(?:,CCN-\1-2)?\r?$");
        Need(match.Success || previous["truncated"]?.GetValue<bool>() != true);
        return match.Success ? match.Groups[1].Value : null;
    }
    internal async Task<GistLink> Send(GistLink? link, JsonObject files, CancellationToken stop)
    {
        var body = new JsonObject { ["files"] = files };
        if (link == null) { body["public"] = false; body["description"] = "Mobile routing"; }
        var response = (await api.Call(link == null ? "gists" : "gists/" + link.Id, body, stop)).AsObject();
        var result = Secret(response);
        Need((link == null || link == result) && files.All(f => response.Obj("files").ContainsKey(f.Key)));
        return result;
    }
}
