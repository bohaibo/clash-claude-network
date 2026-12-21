using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

using NetworkManager.Core.Maintenance;
namespace NetworkManager.Core.Diagnostics;

public static class ProbePolicy
{
    static readonly string[] Denied = Policy.Strings("claude").Concat(new[]{
        "claude.ai","claude.com","clau.de","anthropic.com","anthropic.ai","claudeusercontent.com",
        "claudemcpclient.com","claudemcpcontent.com","modelcontextprotocol.io","anthropic.auth0.com",
        "anthropic.com.cdn.cloudflare.net"}).ToArray();
    public static void Check(string host)
    {
        Need(Clean(host, 254) && host.IndexOfAny(['@', '/', '\\', '%', '?', '#']) < 0);
        string name = host.TrimEnd('.');
        if (IPAddress.TryParse(name, out var ip))
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            Need(!IPNetwork.Parse("160.79.104.0/23").Contains(ip) &&
                 !Policy.Strings("claudeIpv4").Any(s => IPNetwork.Parse(s).Contains(ip)), "受限测试地址");
            return;
        }
        name = new System.Globalization.IdnMapping { UseStd3AsciiRules = true }.GetAscii(name).TrimEnd('.').ToLowerInvariant();
        Need(Uri.CheckHostName(name) == UriHostNameType.Dns && !Denied.Any(s => name == s || name.EndsWith("." + s, StringComparison.Ordinal)),
            "受限测试目标");
    }
    public static Dictionary<string, string> CleanEnvironment(IReadOnlyDictionary<string, string> inherited) =>
        inherited.Where(p => !new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY" }.Contains(p.Key, StringComparer.OrdinalIgnoreCase))
        .ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
}

public static class Packets
{
    static ushort U16(ReadOnlySpan<byte> b, int off)
    {
        Need(off >= 0 && b.Length - off >= 2, "报文截断");
        return BinaryPrimitives.ReadUInt16BigEndian(b[off..]);
    }
    static string Name(ReadOnlySpan<byte> b, ref int p)
    {
        var labels = new List<string>();
        int cur = p, resume = -1;
        for (int hops = 0; hops < 128; hops++)
        {
            Need(cur < b.Length);
            int n = b[cur++];
            if (n == 0) { p = resume < 0 ? cur : resume; return string.Join('.', labels); }
            if ((n & 192) == 192)
            {
                int target = U16(b, cur - 1) & 16383;
                Need(target >= 12 && target < cur - 1);
                if (resume < 0) resume = cur + 1;
                cur = target; continue;
            }
            Need(n <= 63 && cur + n <= b.Length);
            var label = Encoding.ASCII.GetString(b.Slice(cur, n));
            Need(label.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
            labels.Add(label); cur += n;
        }
        throw new InvalidDataException("无效 DNS 名称");
    }
    public static IPAddress[] Dns(ReadOnlySpan<byte> raw, ushort id, string host, int kind)
    {
        ProbePolicy.Check(host);
        Need(kind is 1 or 64 or 65 && raw.Length is >= 12 and <= 65535 && U16(raw, 0) == id &&
            (U16(raw, 2) & 0xfa0f) == 0x8000 && U16(raw, 4) == 1);
        int p = 12, count = U16(raw, 6);
        Need(Name(raw, ref p).Equals(host, StringComparison.OrdinalIgnoreCase) && U16(raw, p) == kind && U16(raw, p + 2) == 1);
        p += 4;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { host };
        var ips = new List<IPAddress>();
        for (int i = 0; i < count + U16(raw, 8) + U16(raw, 10); i++)
        {
            var name = Name(raw, ref p);
            int type = U16(raw, p), cls = U16(raw, p + 2), size = U16(raw, p + 8);
            p += 10;
            Need(size <= raw.Length - p);
            if (i < count)
            {
                Need(kind == 1 && cls == 1 && names.Contains(name));
                if (type == 5) { int cursor = p; Need(names.Add(Name(raw, ref cursor)) && cursor == p + size); }
                else { Need(type == 1 && size == 4); ips.Add(new IPAddress(raw.Slice(p, 4))); }
            }
            p += size;
        }
        Need(p == raw.Length && (kind == 1 ? ips.Count > 0 : count == 0));
        return ips.ToArray();
    }

    public static IPEndPoint Mapping(ReadOnlySpan<byte> b, ReadOnlySpan<byte> transaction, IPEndPoint intended, IPEndPoint sender)
    {
        ProbePolicy.Check(intended.Address.ToString());
        Need(sender.Equals(intended) && intended.Port > 0 && transaction.Length == 12 && b.Length >= 20 && U16(b, 0) == 0x101 &&
            b.Length == 20 + U16(b, 2) && b.Length % 4 == 0 && BinaryPrimitives.ReadUInt32BigEndian(b[4..]) == 0x2112a442 &&
            b.Slice(8, 12).SequenceEqual(transaction));
        IPEndPoint? result = null;
        for (int p = 20; p < b.Length;)
        {
            int type = U16(b, p), size = U16(b, p + 2); p += 4;
            Need(size <= b.Length - p);
            if (type is 1 or 0x20)
            {
                Need(size == 8 && U16(b, p) == 1);
                int port = U16(b, p + 2);
                var bytes = b.Slice(p + 4, 4).ToArray();
                if (type == 0x20) { port ^= 0x2112; for (int i = 0; i < 4; i++) bytes[i] ^= b[4 + i]; }
                var mapped = new IPEndPoint(new IPAddress(bytes), port);
                Need(port > 0 && Networks.Public(mapped.Address.ToString()) && (result == null || result.Equals(mapped)));
                ProbePolicy.Check(mapped.Address.ToString());
                result = mapped;
            }
            p += (size + 3) & ~3;
            Need(p <= b.Length);
        }
        return result ?? throw new InvalidDataException("缺少公网映射");
    }
}
