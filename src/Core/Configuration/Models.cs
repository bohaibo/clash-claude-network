using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NetworkManager.Core.Configuration;

public sealed record Subscription(string Id, string Name, JsonObject Profile, Quota? Traffic = null)
{
    public override string ToString() => Name;
}
public sealed record Pick(string? Subscription, string Node, bool Automatic = false);
public sealed record Quota(ulong Upload, ulong Download, ulong Total, long Expiry);
public sealed record Usage(string Source, Quota Counters, ulong Remaining, bool Shared);
public sealed record Endpoint(string Protocol, string Address, int Port, string Username = "", string Password = "")
{
    public override string ToString() => "[private endpoint]";
    public static Endpoint Parse(string text, string protocol = "socks5", string user = "", string password = "")
    {
        var match = Regex.Match(text.Trim(), @"\A(?:(socks5|https?)://)?([0-9.]+):([0-9]{1,5})\z", RegexOptions.IgnoreCase);
        if (!match.Success) throw new InvalidDataException("请填写 IP:端口，可带 socks5://、http:// 或 https:// 前缀");
        var value = new Endpoint(match.Groups[1].Success ? match.Groups[1].Value.ToLowerInvariant() : protocol,
            match.Groups[2].Value, int.Parse(match.Groups[3].Value), user, password);
        _ = Topology.StaticNode(value);
        return value;
    }
}

public sealed record Selection(string Name, Pick? Exit = null, Pick? Front = null, Endpoint? Static = null,
    JsonObject? Imported = null, string? Region = null)
{
    public override string ToString() => "[private selection]";
}
public sealed record Lists(string[] Domains, string[] Ips, string[] Private, string[] Lan);
public sealed record Direct(string Id, string[] Ips, string[] Domains, string[] Processes, bool Enabled = true);
public sealed record Request(Selection Choice, Subscription[] Sources, Lists Rules, JsonObject Effective,
    string PreviousScript = "", Direct[]? Bypass = null, Dictionary<string, string[]>? Cache = null, bool RefreshBypass = false)
{
    public override string ToString() => "[detached input]";
}
public sealed record Resolved(JsonObject Source, string Node, string RegionHint, Usage? Traffic, bool Managed);
public sealed record Candidate(string Yaml, string Wrapper, JsonObject Document, Resolved Profile,
    string Fingerprint, string[] Audit, IReadOnlyList<Difference> Preview)
{
    public override string ToString() => "[unpublished candidate]";
}
public sealed record Difference(string Field, string Status, string? Before, string After);

internal static class Model
{
    public const string Group = Recovery.ClientMerge.Group, Front = "Chain-Front-Pinned", LocalGroup = "Chain-Exit";
    internal static readonly JsonObject Catalog = JsonNode.Parse(Asset("catalog.json"))!.AsObject();
    internal static readonly JsonObject Policy = JsonNode.Parse(Asset("claude-policy.json"))!.AsObject();
    internal static readonly HashSet<string> Reserved = new(["DIRECT", "REJECT", "REJECT-DROP", "PASS", "COMPATIBLE", "GLOBAL", Group, Front, LocalGroup], StringComparer.OrdinalIgnoreCase);
    internal static string Asset(string name)
    {
        using var reader = new StreamReader(typeof(Model).Assembly.GetManifestResourceStream("Config." + name)!);
        return reader.ReadToEnd();
    }
    internal static void Need(bool ok, string message = "配置输入未通过校验")
    {
        if (!ok) throw new InvalidDataException(message);
    }
    internal static bool Clean(string s, int max = 200) => s.Length > 0 && s.Length <= max && s.Trim() == s && !s.Any(char.IsControl);
    internal static string Str(this JsonObject o, string key) => o[key]?.GetValue<string>() ?? "";
    internal static JsonArray Arr(this JsonObject o, string key) => o[key]?.AsArray() ?? new();
    internal static JsonObject Obj(this JsonObject o, string key) => o[key]?.AsObject() ?? new();
    internal static IEnumerable<JsonObject> Rows(this JsonObject o, string key) => o.Arr(key).Select(n => n!.AsObject());
    internal static string[] Strings(this JsonObject o, string key) => o.Arr(key).Select(n => n!.GetValue<string>()).ToArray();
    internal static JsonArray ArrayOf(IEnumerable<string> s) => new(s.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
    internal static JsonObject Copy(this JsonObject o) => o.DeepClone().AsObject();
    internal static string Digest<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
    internal static bool Used(JsonNode? n) => n != null && n.ToJsonString() is not ("false" or "[]" or "{}" or "0" or "\"\"");
    internal static bool NodeValid(JsonObject n) => Clean(n.Str("name")) && Clean(n.Str("server"), 255) && Clean(n.Str("type"))
        && n["port"]?.GetValue<int>() is >= 1 and <= 65535;
}

public static class Regions
{
    public static string? Infer(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var codes = new HashSet<string>();
        var iso = Model.Strings(Model.Catalog, "iso").ToHashSet();
        var runes = name.EnumerateRunes().Select(c => c.Value - 0x1F1E6).ToArray();
        for (int i = 1; i < runes.Length; i++)
            if (runes[i - 1] is >= 0 and < 26 && runes[i] is >= 0 and < 26)
                codes.Add($"{(char)(65 + runes[i - 1])}{(char)(65 + runes[i])}");
        string lower = name.ToLowerInvariant();
        string stripped = name;
        foreach (var pair in Model.Catalog["names"]!.AsObject().OrderByDescending(p => p.Key.Length))
        {
            if (!lower.Contains(pair.Key, StringComparison.Ordinal)) continue;
            bool ascii = pair.Key.All(c => c < 128);
            if (!ascii)
            {
                codes.Add(pair.Value!.GetValue<string>());
                lower = lower.Replace(pair.Key, " ", StringComparison.Ordinal);
                stripped = Regex.Replace(stripped, Regex.Escape(pair.Key), " ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                continue;
            }
            string pattern = @"(?<![a-z])" + Regex.Escape(pair.Key) + @"(?![a-z])";
            if (!Regex.IsMatch(lower, pattern, RegexOptions.CultureInvariant)) continue;
            codes.Add(pair.Value!.GetValue<string>());
            lower = Regex.Replace(lower, pattern, " ", RegexOptions.CultureInvariant);
            stripped = Regex.Replace(stripped, pattern, " ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
        foreach (Match m in Regex.Matches(stripped, @"(?<![A-Za-z])([A-Z]{2}|[a-z]{2})(?![A-Za-z])"))
            codes.Add(m.Groups[1].Value.ToUpperInvariant());
        codes.IntersectWith(iso);
        return codes.Count == 1 ? codes.Single() : null;
    }

    public static JsonObject Resolve(string code)
    {
        code = code.Trim().ToUpperInvariant();
        Model.Need(Regex.IsMatch(code, @"\A[A-Z]{2}\z"), "出口地区代码无效");
        var table = Model.Catalog["profiles"]!.AsObject();
        var profile = (table[code] ?? table["SG"])!.DeepClone().AsObject();
        profile["region"] = code;
        profile["known"] = table.ContainsKey(code);
        profile["fallback_language_tag"] = profile["fallback"]!.DeepClone();
        return profile;
    }
}
