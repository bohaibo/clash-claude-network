using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Maintenance;

public sealed record GistLink
{
    public string Page { get; }
    public string Id => Page.Split('/')[^1];
    public const string Android = "android-clash-meta.yaml", Ios = "ios-shadowrocket.conf", Private = "windows-private-config.enc", Direct = "windows-direct-bypass.json";
    public override string ToString() => "[secret gist]";
    const string PathPattern = @"(?<path>[A-Za-z0-9-]{1,39}/(?:[a-f0-9]{32}|[a-f0-9]{20}|[0-9]{1,20}))";
    // Manual link conversion only. Downloads still require the exact expected file.
    public static GistLink Manual(string url)
    {
        var raw = Regex.Match(url, @"\Ahttps://gist\.githubusercontent\.com/" + PathPattern + @"/raw/(?:[a-f0-9]{40}/)?[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\z");
        return new GistLink(raw.Success ? "https://gist.github.com/" + raw.Groups["path"].Value :
            url.EndsWith("#file-android", StringComparison.Ordinal) ? url[..^13] : url);
    }
    public GistLink(string url)
    {
        var page = Regex.Match(url, @"\Ahttps://gist\.github\.com/" + PathPattern + @"/?(?:#file-android-clash-meta-yaml)?\z");
        var raw = Regex.Match(url, @"\Ahttps://gist\.githubusercontent\.com/" + PathPattern + @"/raw(?:/[a-f0-9]{40})?(?:/android-clash-meta\.yaml)?/?\z");
        Need(page.Success || raw.Success, "Gist 地址无效");
        Page = "https://gist.github.com/" + (page.Success ? page : raw).Groups["path"].Value;
    }
    public Uri Raw(string name)
    {
        Need(name is Android or Ios or Private or Direct);
        return new(Page.Replace("gist.github.com", "gist.githubusercontent.com") + "/raw/" + name);
    }
    public bool Allowed(Uri uri, string name)
    {
        string raw = Raw(name).AbsoluteUri;
        return Regex.IsMatch(uri.OriginalString, @"\A" + Regex.Escape(raw[..^name.Length]) + @"(?:[a-f0-9]{40}/)?" + Regex.Escape(name) + @"\z");
    }
}

public sealed class Downloads(int? port = null, Func<int?, HttpMessageHandler>? mock = null)
{
    HttpMessageHandler Handler(int? via) => mock?.Invoke(via) ?? new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = via != null,
        Proxy = via == null ? null : new WebProxy("http://127.0.0.1:" + via),
        ConnectTimeout = TimeSpan.FromSeconds(10)
    };
    public Task<byte[]> Gist(GistLink link, string name, CancellationToken stop = default)
    {
        Need(name is GistLink.Android or GistLink.Private or GistLink.Direct);
        return Read(link.Raw(name), u => link.Allowed(u, name), name == GistLink.Private ? PrivateSync.Limit : 4_000_000, 45, stop);
    }
    public Task<byte[]?> TryGist(GistLink link, string name, CancellationToken stop = default)
    {
        Need(name is GistLink.Android or GistLink.Private or GistLink.Direct);
        return ReadOptional(link.Raw(name), u => link.Allowed(u, name), name == GistLink.Private ? PrivateSync.Limit : 4_000_000, 45, stop);
    }
    public Task<byte[]> Rules(Uri uri, CancellationToken stop)
    {
        Need(Regex.IsMatch(uri.OriginalString, @"\Ahttps://raw\.githubusercontent\.com/Loyalsoldier/clash-rules/release/(direct|cncidr|private|lancidr)\.txt\z"));
        return Read(uri, u => u.OriginalString == uri.OriginalString, 4_000_000, 90, stop, 2);
    }
    internal async Task<byte[]> Read(Uri start, Func<Uri, bool> allow, int max, int seconds, CancellationToken stop, int attempts = 1, Action<long, long?>? progress = null)
        => (await ReadCore(start, allow, max, seconds, stop, attempts, allowNotFound: false, progress: progress))!;
    internal Task<byte[]?> ReadOptional(Uri start, Func<Uri, bool> allow, int max, int seconds, CancellationToken stop, int attempts = 1)
        => ReadCore(start, allow, max, seconds, stop, attempts, allowNotFound: true, progress: null);
    async Task<byte[]?> ReadCore(Uri start, Func<Uri, bool> allow, int max, int seconds, CancellationToken stop, int attempts, bool allowNotFound, Action<long, long?>? progress)
    {
        Need(port == null || port is > 0 and <= 65535);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        for (int attempt = 0; attempt < attempts; attempt++)
            foreach (var via in new int?[] { null, port }.Distinct())
            {
                stop.ThrowIfCancellationRequested();
                if (deadline.IsCancellationRequested) throw new InvalidDataException("下载超时");
                bool hasFallback = port != null && via == null;
                using var client = new HttpClient(Handler(via)) { Timeout = Timeout.InfiniteTimeSpan };
                using var headerBudget = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                headerBudget.CancelAfter(TimeSpan.FromSeconds(hasFallback
                    ? Math.Min(12, Math.Max(5, seconds / 4))
                    : seconds > 45 ? Math.Min(30, seconds) : Math.Min(20, seconds)));
                var headerToken = headerBudget.Token;
                var stallTimeout = TimeSpan.FromSeconds(hasFallback ? 15 : 30);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("NetworkManager/3.0");
                var url = start;
                try
                {
                    for (int hop = 0; hop <= 4; hop++)
                    {
                        Need(allow(url), "拒绝非预期跳转");
                        using var reply = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, headerToken).WaitAsync(headerToken);
                        if ((int)reply.StatusCode is 301 or 302 or 303 or 307 or 308)
                        {
                            var dest = reply.Headers.Location;
                            Need(start.Host != "api.github.com" && dest != null && dest.IsAbsoluteUri && allow(dest), "拒绝非预期跳转");
                            url = dest!; continue;
                        }
                        if (allowNotFound && reply.StatusCode == HttpStatusCode.NotFound) return null;
                        if (start.Host == "api.github.com" && reply.StatusCode == HttpStatusCode.NotFound) return [];
                        if (start.Host == "api.github.com") Need(reply.StatusCode == HttpStatusCode.OK, "软件更新信息不可用");
                        if (reply.StatusCode != HttpStatusCode.OK) throw new HttpRequestException();
                        long? size = reply.Content.Headers.ContentLength;
                        Need(size == null || size > 0 && size <= max, "下载文件为空或超出大小限制");
                        using var streamBudget = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                        streamBudget.CancelAfter(stallTimeout);
                        using var stream = await reply.Content.ReadAsStreamAsync(streamBudget.Token).WaitAsync(streamBudget.Token);
                        using var result = new MemoryStream();
                        var buffer = new byte[16384];
                        long lastReported = 0;
                        int n;
                        while (true)
                        {
                            using var readBudget = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                            readBudget.CancelAfter(stallTimeout);
                            n = await stream.ReadAsync(buffer, readBudget.Token).AsTask().WaitAsync(readBudget.Token);
                            if (n == 0) break;
                            Need(result.Length + n <= max, "下载文件超出大小限制");
                            result.Write(buffer, 0, n);
                            if (progress != null && result.Length - lastReported >= 65536)
                            {
                                lastReported = result.Length;
                                progress(result.Length, size);
                            }
                        }
                        Need(result.Length > 0 && (size == null || size == result.Length));
                        progress?.Invoke(result.Length, size);
                        return result.ToArray();
                    }
                }
                catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException)
                { stop.ThrowIfCancellationRequested(); }
            }
        if (deadline.IsCancellationRequested) throw new InvalidDataException("下载超时");
        throw new InvalidDataException(attempts == 2 ? "规则下载失败，请检查连接后重试，未使用旧缓存" : "下载失败，未使用旧缓存");
    }
}
