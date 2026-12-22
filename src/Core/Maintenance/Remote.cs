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
    public async Task<JsonNode> Call(string route, JsonObject? body, CancellationToken stop)
    {
        Need(Path.IsPathFullyQualified(executable) && Path.GetFileName(executable).Equals("gh.exe", StringComparison.OrdinalIgnoreCase));
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8
        };
        foreach (string arg in new[] { "api", "--hostname", "github.com", "--method", body == null ? "GET" : route == "gists" ? "POST" : "PATCH", route })
            info.ArgumentList.Add(arg);
        if (body != null) { info.ArgumentList.Add("--input"); info.ArgumentList.Add("-"); }
        foreach (string key in new[] { "GH_DEBUG", "GH_TOKEN", "GITHUB_TOKEN", "GH_HOST" }) info.Environment.Remove(key);
        info.Environment["GH_PROMPT_DISABLED"] = "1";
        info.Environment["GH_NO_UPDATE_NOTIFIER"] = "1";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        using var process = Process.Start(info)!;
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, deadline.Token);
            if (body != null) await process.StandardInput.WriteAsync(body.ToJsonString().AsMemory(), deadline.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(deadline.Token);
            await errors;
            Need(process.ExitCode == 0);
            return JsonNode.Parse(await output)!;
        }
        catch
        {
            if (!process.HasExited) process.Kill(true);
            throw new InvalidDataException("GitHub CLI 操作未确认");
        }
    }
}

internal sealed class GithubTokenApi(Func<string?> readToken, Func<int?>? readProxyPort = null) : IGistApi
{
    public async Task<JsonNode> Call(string route, JsonObject? body, CancellationToken stop)
    {
        string? token = readToken();
        Need(!string.IsNullOrWhiteSpace(token), "未配置 GitHub Token");
        var method = body == null ? System.Net.Http.HttpMethod.Get : route == "gists" ? System.Net.Http.HttpMethod.Post : System.Net.Http.HttpMethod.Patch;
        string? jsonBody = body?.ToJsonString();
        var ports = new List<int?> { null };
        if (readProxyPort?.Invoke() is int port and > 0 and <= 65535) ports.Add(port);
        Exception? lastError = null;
        foreach (var via in ports)
        {
            stop.ThrowIfCancellationRequested();
            using var handler = new System.Net.Http.HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseDefaultCredentials = false,
                UseProxy = via != null,
                Proxy = via == null ? null : new System.Net.WebProxy("http://127.0.0.1:" + via)
            };
            using var client = new System.Net.Http.HttpClient(handler) { BaseAddress = new Uri("https://api.github.com/"), Timeout = TimeSpan.FromSeconds(45) };
            client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            client.DefaultRequestHeaders.UserAgent.ParseAdd("NetworkManager/3.0");
            using var req = new System.Net.Http.HttpRequestMessage(method, route);
            if (jsonBody != null) req.Content = new System.Net.Http.StringContent(jsonBody, Encoding.UTF8, "application/json");
            System.Net.Http.HttpResponseMessage res;
            try
            {
                res = await client.SendAsync(req, stop);
            }
            catch (Exception ex) when ((ex is System.Net.Http.HttpRequestException or TaskCanceledException) && !stop.IsCancellationRequested)
            {
                lastError = ex;
                continue;
            }
            using (res)
            {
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
                return JsonNode.Parse(await res.Content.ReadAsStringAsync(stop))!;
            }
        }
        throw new InvalidDataException("无法连接 GitHub API，请检查网络或 Clash 代理状态。", lastError);
    }
}
internal sealed class AutoGistApi(string ghExe, Func<string?> readToken, Func<int?>? readProxyPort = null) : IGistApi
{
    public Task<JsonNode> Call(string route, JsonObject? body, CancellationToken stop)
        => !string.IsNullOrWhiteSpace(readToken())
            ? new GithubTokenApi(readToken, readProxyPort).Call(route, body, stop)
            : new GithubCli(ghExe).Call(route, body, stop);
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
