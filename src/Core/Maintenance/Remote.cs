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
