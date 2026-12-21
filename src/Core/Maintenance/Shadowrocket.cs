using System.Net;
using Pinned = NetworkManager.Core.Configuration.Model;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Maintenance;

public record GeoData((int Type, string Value)[] Sites, string[] Networks)
{
    // Length-delimited fields and unsigned varints are the only encodings used here.
    record Field(int Id, int Number, ReadOnlyMemory<byte> Data);
    static IEnumerable<Field> Fields(ReadOnlyMemory<byte> data)
    {
        int pos = 0;
        int Var()
        {
            long n = 0;
            for (int shift = 0; shift <= 28; shift += 7)
            {
                Need(pos < data.Length);
                byte b = data.Span[pos++];
                n |= (long)(b & 127) << shift;
                if (b < 128) return checked((int)n);
            }
            throw new InvalidDataException();
        }
        while (pos < data.Length)
        {
            int tag = Var(), n = Var();
            Need(tag >= 8 && (tag & 7) is 0 or 2);
            if ((tag & 7) == 0) yield return new(tag >> 3, n, default);
            else
            {
                Need(n <= data.Length - pos);
                yield return new(tag >> 3, 0, data.Slice(pos, n));
                pos += n;
            }
        }
    }
    static IEnumerable<Dictionary<int, Field>> Entries(byte[] bytes, string country)
    {
        foreach (var entry in Fields(bytes).Where(e => e.Id == 1))
        {
            var fields = Fields(entry.Data);
            if (!fields.Any(f => f.Id == 1 && Encoding.ASCII.GetString(f.Data.Span).Equals(country, StringComparison.OrdinalIgnoreCase))) continue;
            foreach (var item in fields.Where(f => f.Id == 2))
                yield return Fields(item.Data).Where(f => f.Id <= 2).ToDictionary(f => f.Id);
            yield break;
        }
        throw new InvalidDataException("缺少地理库条目");
    }
    public static GeoData Decode(byte[] site, byte[] ip) => new(
        Entries(site, "geolocation-!cn").Select(d => (d.GetValueOrDefault(1)?.Number ?? 0, Files.Text(d[2].Data.ToArray()))).ToArray(),
        Entries(ip, "CN").Select(d => new IPAddress(d[1].Data.Span) + "/" + d[2].Number).ToArray());
}

public record Iphone(string Text, int Skipped, string[] Manual)
{
    public override string ToString() => "[private conf]";
    static string Atom(string s)
    {
        Need(Clean(s, 2048) && s.IndexOfAny([',', '#', ';', '\\', '"']) < 0);
        return s;
    }
    static string Proxy(JsonObject n)
    {
        string kind = n.Str("type");
        string allowed = kind switch
        {
            "http" or "socks5" => "tls username password skip-cert-verify sni",
            "ss" => "cipher password",
            "trojan" => "password sni skip-cert-verify network",
            "vmess" => "uuid cipher alterId tls servername skip-cert-verify network",
            "vless" => "uuid tls servername skip-cert-verify network",
            _ => throw new InvalidDataException()
        };
        Need(!n.Select(x => x.Key).Except(("type name server port udp tfo dialer-proxy " + allowed).Split()).Any() &&
            n.Str("network") is "" or "tcp" && Regex.IsMatch(n.Str("server"), @"\A[A-Za-z0-9._-]+\z") && NodeValid(n));
        bool Flag(string k) => n[k]?.GetValue<bool>() ?? false;
        bool tls = Flag("tls"), basic = kind is "socks5" or "http";
        var fields = new List<string> { tls && basic ? (kind == "http" ? "https" : "socks5-tls") : kind, n.Str("server"), n["port"]!.ToString() };
        if (basic)
        {
            Need((n.Str("username") == "") == (n.Str("password") == ""));
            if (n.Str("username") != "") fields.AddRange([Atom(n.Str("username")), Atom(n.Str("password"))]);
        }
        else fields.Add("password=" + Atom(n.Str(kind is "vmess" or "vless" ? "uuid" : "password")));
        if (kind is "ss" or "vmess") fields.Add("method=" + Atom(kind == "vmess" && !n.ContainsKey("cipher") ? "auto" : n.Str("cipher")));
        if (kind == "vmess") fields.Add("alterId=" + (n["alterId"]?.GetValue<int>() ?? 0));
        if (kind is "vmess" or "vless") fields.Add("tls=" + (tls ? "true" : "false"));
        var peer = n.Str("sni") + n.Str("servername");
        if (peer != "") fields.Add("peer=" + Atom(peer));
        if (Flag("skip-cert-verify")) fields.Add(basic ? "skip-common-name-verify=true" : "allowInsecure=1");
        fields.Add("udp=" + (Flag("udp") ? "1" : "0"));
        if (Flag("tfo")) fields.Add("tfo=1");
        return string.Join(',', fields);
    }
    public static Iphone Build(JsonObject profile, GeoData geo, string alias)
    {
        const string group = Pinned.Group;
        Need(Regex.IsMatch(alias, @"\A[a-f0-9]{12}\z"));
        var nodes = profile.Rows("proxies").ToArray();
        Need(profile.Arr("proxy-groups").Count == 1 && nodes.Length is 1 or 2, "自动前置仅支持 Android");
        var names = nodes.Select((_, i) => "CCN-" + alias + "-" + (i + 1)).ToArray();
        var lines = new List<string>();
        bool manual = false;
        for (int i = 0; i < nodes.Length; i++)
        {
            try { lines.Add(names[i] + " = " + Proxy(nodes[i])); }
            catch (Exception e) when (e is InvalidDataException or InvalidOperationException) { manual = true; }
        }
        var sites = geo.Sites.Where(t => t.Type is 0 or 2 or 3).Select(t => (t.Type switch
        {
            0 => "DOMAIN-KEYWORD",
            2 => "DOMAIN-SUFFIX",
            _ => "DOMAIN"
        }) + "," + Atom(t.Value)).ToArray();
        int skipped = geo.Sites.Length - sites.Length;
        Need(sites.Length > 0 && geo.Networks.Length > 0);
        string Ip(string v) => (v.Contains(':') ? "IP-CIDR6," : "IP-CIDR,") + Configuration.Networks.Net(v, true);
        IEnumerable<string> Expand(string kind, string value)
        {
            if (kind == "GEOSITE" && value == "geolocation-!cn") return sites;
            if (kind == "GEOIP" && value == "CN") return geo.Networks.Select(Ip);
            if (kind != "RULE-SET") return [kind + "," + value];
            var p = profile.Obj("rule-providers").Obj(value);
            Need(p.Str("type") == "inline");
            return p.Strings("payload").Select(v => p.Str("behavior") switch
            {
                "domain" => v.StartsWith("+.") ? "DOMAIN-SUFFIX," + v[2..] : "DOMAIN," + v,
                "ipcidr" => Ip(v),
                "classical" => v,
                _ => throw new InvalidDataException()
            });
        }
        var result = new List<string>{"# Config mode. GeoSite regex omitted: "+skipped,"[General]","ipv6 = false",
            "udp-policy-not-supported-behaviour = REJECT",""};
        if (!manual) { result.Add("[Proxy]"); result.AddRange(lines); }
        else result.Add("# Import exact servers as " + string.Join(", ", names));
        result.AddRange(["", "[Proxy Group]", group + " = " + (nodes.Length == 1 ? "select," : "relay,") + string.Join(',', names), "", "[Rule]"]);
        foreach (var rule in profile.Strings("rules"))
        {
            if (rule == "MATCH," + group) { result.Add("FINAL," + group); continue; }
            if (rule == "NETWORK,udp,REJECT") { result.Add("PROTOCOL,UDP,REJECT"); continue; }
            var guard = Regex.Match(rule, @"\AAND,\(\(NETWORK,udp\),\(([^()]+)\)\),REJECT\z");
            var parts = (guard.Success ? guard.Groups[1].Value : rule).Split(',');
            string policy = guard.Success ? "REJECT" : parts[2];
            Need(policy is "DIRECT" or "REJECT" or group);
            foreach (var match in Expand(parts[0], parts[1]))
            {
                var f = match.Split(',');
                Need(f[0] is "DOMAIN" or "DOMAIN-KEYWORD" or "DOMAIN-SUFFIX" or "IP-CIDR" or "IP-CIDR6");
                string cond = f[0] + "," + Atom(f[1]);
                var flags = f.Skip(2).Concat(parts.Skip(guard.Success ? 2 : 3)).Distinct().ToArray();
                Need(flags.All(s => s == "no-resolve"));
                string tail = flags.Length == 0 ? "" : ",no-resolve";
                result.Add(guard.Success ? "AND,((PROTOCOL,UDP),(" + cond + tail + ")),REJECT" : cond + "," + policy + tail);
            }
        }
        return new(string.Join('\n', result) + "\n", skipped, manual ? names : []);
    }
}
