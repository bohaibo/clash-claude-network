using System.Text;
using System.Text.Json;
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

        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        Need(root.ValueKind == JsonValueKind.Object, "配置包格式无效");
        Need(root.TryGetProperty("format", out var fmt) && fmt.GetString() == Format, "不支持的配置包版本");
        Need(root.TryGetProperty("android_yaml", out var yamlEl) && yamlEl.ValueKind == JsonValueKind.String, "缺少节点配置");
        string yaml = yamlEl.GetString() ?? "";
        var choice = Mobile.Import(Encoding.UTF8.GetBytes(yaml));

        PrivateGroup[] groups = [];
        if (root.TryGetProperty("direct_groups", out var groupsEl))
        {
            string wrapped = JsonSerializer.Serialize(new { version = 1, groups = groupsEl });
            groups = PrivateSync.ParsePlain(wrapped);
        }
        return (choice, groups);
    }
}
