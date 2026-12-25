using System.Numerics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Maintenance;

public static class RuleDownload
{
    const string Key = "NetworkManager.RuleDownload";
    public static InvalidDataException Error(string message, Exception? inner = null)
    {
        var ex = new InvalidDataException(message, inner);
        ex.Data[Key] = true;
        return ex;
    }
    public static bool IsError(Exception ex) => ex is InvalidDataException && ex.Data[Key] is true;
}
public sealed record Origin(string Url, string Sha256, int Count);
public sealed record Bundle(Lists Lists, Origin[] Sources)
{
    const string Root = "https://raw.githubusercontent.com/Loyalsoldier/clash-rules/release/";
    public const string IpUrl = Root + "cncidr.txt";
    static readonly string[] Names = ["direct", "cncidr", "private", "lancidr"];
    static readonly int[] Minimum = [10001, 3001, 31, 1];

    public static async Task<Bundle> Fetch(Func<Uri, CancellationToken, Task<byte[]>> read, CancellationToken stop)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            var rows = await Task.WhenAll(Names.Select(async (name, i) =>
            {
                string url = Root + name + ".txt";
                byte[] bytes;
                try
                {
                    bytes = await read(new Uri(url), limit.Token).WaitAsync(limit.Token);
                }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested && limit.IsCancellationRequested)
                {
                    throw RuleDownload.Error("规则下载超时，请检查网络连接与代理状态后重试");
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException)
                {
                    throw RuleDownload.Error(
                        ex is InvalidDataException && !string.IsNullOrWhiteSpace(ex.Message)
                            ? ex.Message
                            : "规则下载失败，请检查连接后重试，未使用旧缓存",
                        ex);
                }
                var values = Parse(i, bytes);
                return (values, source: new Origin(url, Files.Hash(bytes), values.Length));
            }));
            return new(new(rows[0].values, rows[1].values, rows[2].values, rows[3].values), rows.Select(r => r.source).ToArray());
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested && limit.IsCancellationRequested)
        {
            throw RuleDownload.Error("规则下载超时，请检查网络连接与代理状态后重试");
        }
    }

    public static string[] Parse(int index, byte[] bytes)
    {
        Need(index is >= 0 and < 4 && bytes.Length is > 0 and <= 4_000_000);
        var doc = YamlCodec.Load(Files.Text(bytes));
        Need(doc.Count == 1 && doc["payload"] is JsonArray);
        var values = new HashSet<string>();
        var fake = IPNetwork.Parse("198.18.0.0/15");
        foreach (string s in doc.Strings("payload"))
        {
            Need(Clean(s, 255));
            if (index is 0 or 2)
            {
                Need(!s.StartsWith("*.") && !s.EndsWith('.'));
                values.Add(Networks.Domain(s, index == 2));
            }
            else
            {
                var n = Networks.Net(s, true);
                if (index == 3 && n.Equals(fake)) continue;
                Need(n.BaseAddress.GetAddressBytes().Length != 4 ||
                    !fake.Contains(n.BaseAddress) && !n.Contains(fake.BaseAddress));
                values.Add(n.ToString());
            }
        }
        Need(values.Count >= Minimum[index], "来源记录不足，停止发布");
        return values.ToArray();
    }
}

public record Delta(int Before, int Added, int Removed)
{
    public bool Large => Added + Removed > Math.Max(100, Before / 10);
    public static Delta Between(string[] a, string[] b) => new(a.Distinct().Count(), b.Except(a).Count(), a.Except(b).Count());
}
public record Review(Delta Domains, Delta Ips, long AddedV4, long RemovedV4, bool AddedV6, bool Migration, bool NeedsApproval)
{
    public const string Bgp = "1c8c6059bbb034536df1cf0d8eb26474465cf4b00e278bab91a9357a9c12349d";
    public static bool ExceptionApplies(string oldUrl, Origin candidate, long added, long removed, bool v6) =>
        oldUrl == Bundle.IpUrl && candidate.Url == oldUrl && candidate.Sha256 == Bgp &&
        added is >= 0 and <= 2816 && removed > added && !v6;

    // Sweep half-open intervals separately for each family. A gap contains a /15
    // only if a complete aligned block fits, irrespective of the source split.
    static List<(BigInteger Start, BigInteger End)> Merge(string[] ips, int bits)
    {
        var result = new List<(BigInteger Start, BigInteger End)>();
        foreach (var n in ips.Select(s => Networks.Net(s, true)).Where(n => n.BaseAddress.GetAddressBytes().Length * 8 == bits)
            .OrderBy(n => new BigInteger(n.BaseAddress.GetAddressBytes(), true, true)))
        {
            var start = new BigInteger(n.BaseAddress.GetAddressBytes(), true, true);
            var end = start + (BigInteger.One << (bits - n.PrefixLength));
            if (result.Count == 0 || result[^1].End < start) result.Add((start, end));
            else result[^1] = (result[^1].Start, BigInteger.Max(result[^1].End, end));
        }
        return result;
    }
    static BigInteger Difference(List<(BigInteger Start, BigInteger End)> before,
        List<(BigInteger Start, BigInteger End)> after, int bits, bool check)
    {
        BigInteger total = 0, block = BigInteger.One << (bits - 15);
        void Add(BigInteger a, BigInteger b)
        {
            if (a >= b) return;
            Need(!check || ((a + block - 1) / block + 1) * block > b, "新增过宽覆盖，禁止发布");
            total += b - a;
        }
        int i = 0;
        foreach (var (start, end) in after)
        {
            var pos = start;
            while (i < before.Count && before[i].Start < end)
            {
                Add(pos, before[i].Start);
                pos = BigInteger.Max(pos, before[i].End);
                if (pos >= end) break;
                i++;
            }
            Add(pos, end);
        }
        return total;
    }
    public static Review Compare(Bundle old, Bundle next, bool scheduled)
    {
        var a = old.Lists; var b = next.Lists;
        bool migration = !old.Sources.Select(s => s.Url).SequenceEqual(next.Sources.Select(s => s.Url));
        Need(!migration || !scheduled, "首次迁移需手动更新");
        Need(a.Private.ToHashSet().SetEquals(b.Private) && a.Lan.ToHashSet().SetEquals(b.Lan), "私有域或 LAN 发生变化");
        var v4 = Merge(a.Ips, 32); var fresh = Merge(b.Ips, 32);
        long added = (long)Difference(v4, fresh, 32, true), removed = (long)Difference(fresh, v4, 32, false);
        bool v6 = Difference(Merge(a.Ips, 128), Merge(b.Ips, 128), 128, true) > 0;
        var domains = Delta.Between(a.Domains, b.Domains); var ips = Delta.Between(a.Ips, b.Ips);
        return new(domains, ips, added, removed, v6, migration, !migration && domains.Large ||
            ips.Large && !ExceptionApplies(old.Sources.ElementAtOrDefault(1)?.Url ?? "", next.Sources[1], added, removed, v6));
    }
}
