using System.Text.Json.Nodes;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;

namespace NetworkManager.Core.Integration;

public sealed record ApplyImpact(string? Node, bool? Tun, bool? Git, bool? Npm, string? Zone,
    string? Baseline, string Revision, DateTimeOffset ReadAt, bool? Ipv6Enabled = null)
{
    public static string? FixedNode(JsonObject config)
    {
        if (config["proxy-groups"] is not JsonArray groups) return null;
        var matching = groups.OfType<JsonObject>().Where(g => g["name"]?.ToString() == ClientMerge.Group).ToArray();
        if (matching.Length != 1 || matching[0]["proxies"] is not JsonArray { Count: 1 } list ||
            list[0] is not JsonValue value || !value.TryGetValue<string>(out var name) ||
            string.IsNullOrWhiteSpace(name) || Model.Reserved.Contains(name)) return null;
        return name;
    }
    public static bool? AppProxy(string key, byte[]? current)
    {
        if (current == null) return false;
        try { return !current.SequenceEqual(ApplicationProxies.Merge(key, current, null) ?? []); }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }
    public Difference[] Compare(Selection choice, DateTimeOffset now)
    {
        bool fresh = ReadAt <= now && now - ReadAt <= TimeSpan.FromSeconds(30);
        static string? Flag(bool? value) => value switch { true => "开启", false => "关闭", null => null };
        Difference Row(string field, string? current, string desired)
        {
            if (!fresh) current = null;
            return new(field, current == null ? "待核实" : current == desired ? "一致" : "预计变更", current, desired);
        }
        return [
            Row("国外连接节点",Node,choice.Name==""?choice.Exit!.Node:choice.Name),
            Row("TUN 接管",Flag(Tun),"开启"),
            Row("网卡 IPv6 绑定",Flag(Ipv6Enabled),"关闭"),
            Row("时区",Zone,Regions.Resolve(choice.Region!)["timezone_id"]!.ToString()),
            Row("Git代理",Flag(Git),"关闭"),
            Row("npm代理",Flag(Npm),"关闭")
        ];
    }
    public string Recovery => Baseline == null ? "首次配置将创建恢复点。" : "沿用首次恢复点 " + Baseline;
    public override string ToString() => "[configuration comparison]";
}
