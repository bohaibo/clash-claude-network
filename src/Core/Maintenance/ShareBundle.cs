using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Maintenance;

public static class ShareBundle
{
    public const string Format = "network-manager-share-v1";
    public const int Limit = 4_500_000;

    public static string Export(Request input, PrivateGroup[] groups)
    {
        string yaml = Mobile.Export(input);
        string plain = PrivateSync.DumpPlain(groups);
        using var parsed = JsonDocument.Parse(plain);
        var json = JsonSerializer.Serialize(new
        {
            format = Format,
            exported_at = DateTimeOffset.UtcNow.ToString("O"),
            android_yaml = yaml,
            direct_groups = parsed.RootElement.GetProperty("groups")
        }, new JsonSerializerOptions { WriteIndented = true });
        Need(Encoding.UTF8.GetByteCount(json) <= Limit, "配置包超出大小限制");
        return json;
    }

    public static (Selection Choice, PrivateGroup[] Groups) Import(byte[] bytes)
    {
        Need(bytes.Length is > 0 and <= Limit, "配置包大小无效");
        string text = Files.Text(bytes);
        string trimmed = text.TrimStart();
        if (!trimmed.StartsWith('{'))
            return (Mobile.Import(bytes), []);

        JsonObject root;
        try { root = Files.Json(Encoding.UTF8.GetBytes(text)); }
        catch (JsonException) { throw new InvalidDataException("配置包格式无效"); }
        Need(root["format"] is JsonValue fmtVal && fmtVal.TryGetValue<string>(out var fmt) && fmt == Format, "不支持的配置包版本");
        string? yaml = null;
        Need(root["android_yaml"] is JsonValue yamlVal && yamlVal.TryGetValue(out yaml) && yaml != null, "缺少节点配置");
        var choice = Mobile.Import(Encoding.UTF8.GetBytes(yaml!));

        PrivateGroup[] groups = [];
        if (root.TryGetPropertyValue("direct_groups", out var groupsNode))
        {
            string wrapped = new JsonObject { ["version"] = 1, ["groups"] = groupsNode?.DeepClone() }.ToJsonString();
            groups = PrivateSync.ParsePlain(wrapped);
        }
        return (choice, groups);
    }
}
