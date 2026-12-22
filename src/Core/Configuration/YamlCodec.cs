using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Configuration;

public static class YamlCodec
{
    public static JsonObject Load(string text) => Parse(text, false);
    internal static JsonObject Subscription(string text) => Parse(text, true);

    static JsonObject Parse(string text, bool subscription)
    {
        try
        {
            Need(text.Length <= 32_000_000);
            var parser = new Parser(new StringReader(text));
            int depth = 0, budget = 2_000_000;
            bool alias = false;
            while (parser.MoveNext())
            {
                if (parser.Current is AnchorAlias) alias = true;
                if (parser.Current is MappingStart or SequenceStart) Need(++depth <= 80);
                if (parser.Current is MappingEnd or SequenceEnd) depth--;
                if (parser.Current is NodeEvent node) Need(node.Tag.IsEmpty || node.Tag.ToString() == "tag:yaml.org,2002:str");
            }
            var stream = new YamlStream();
            stream.Load(new StringReader(text));
            Need(stream.Documents.Count == 1);
            JsonNode? ConvertNode(YamlNode node, int level)
            {
                Need(level < 96 && --budget > 0);
                if (node is YamlMappingNode map)
                {
                    var result = new JsonObject();
                    JsonObject? defaults = null;
                    foreach (var (k, v) in map.Children)
                    {
                        var key = ((YamlScalarNode)k).Value!;
                        if (key == "<<")
                        {
                            // Only inline mapping defaults in local subscription files.
                            Need(subscription && !alias && defaults == null && v is YamlMappingNode &&
                                ((YamlScalarNode)k).Style == ScalarStyle.Plain && k.Tag.IsEmpty);
                            defaults = ConvertNode(v, level + 1)!.AsObject();
                            continue;
                        }
                        Need(key != "__proto__" && !result.ContainsKey(key));
                        result.Add(key, ConvertNode(v, level + 1));
                    }
                    if (defaults != null)
                        foreach (var (key, value) in defaults)
                            if (!result.ContainsKey(key)) result.Add(key, value?.DeepClone());
                    return result;
                }
                if (node is YamlSequenceNode seq)
                    return new JsonArray(seq.Children.Select(x => ConvertNode(x, level + 1)).ToArray());
                var scalar = (YamlScalarNode)node;
                var val = scalar.Value ?? "";
                if (scalar.Style != ScalarStyle.Plain || !scalar.Tag.IsEmpty) return val;
                switch (val.ToLowerInvariant())
                {
                    case "null": case "": case "~": return null;
                    case "yes": case "on": case "true": return true;
                    case "no": case "off": case "false": return false;
                }
                if (long.TryParse(val, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer)) return integer is >= int.MinValue and <= int.MaxValue ? JsonValue.Create((int)integer) : JsonValue.Create(integer);
                if ((val.Contains('.') || val.Contains('e') || val.Contains('E'))
                    && val.Length > 0 && !char.IsWhiteSpace(val[0]) && !char.IsWhiteSpace(val[^1])
                    && double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                    && double.IsFinite(d)) return d;
                return val;
            }
            return ConvertNode(stream.Documents[0].RootNode, 0)!.AsObject();
        }
        catch (Exception e) when (e is not OutOfMemoryException) { Need(false, "YAML 无效，未输出原文"); throw; }
    }

    public static string Dump(JsonObject document)
    {
        YamlNode ToYaml(JsonNode? n)
        {
            if (n is JsonObject map)
            {
                var m = new YamlMappingNode();
                foreach (var (key, item) in map) m.Add(new YamlScalarNode(key) { Style = ScalarStyle.DoubleQuoted }, ToYaml(item));
                return m;
            }
            if (n is JsonArray list) return new YamlSequenceNode(list.Select(ToYaml));
            if (n is JsonValue scalar && scalar.TryGetValue<string>(out var text))
                return new YamlScalarNode(text) { Style = ScalarStyle.DoubleQuoted };
            return new YamlScalarNode(n?.ToJsonString() ?? "null") { Style = ScalarStyle.Plain };
        }
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        new YamlStream(new YamlDocument(ToYaml(document))).Save(writer, false);
        return writer.ToString();
    }
}
