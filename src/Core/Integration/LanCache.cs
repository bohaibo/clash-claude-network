using NetworkManager.Core.Configuration;
using NetworkManager.Core.Diagnostics;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Integration;

// Only providers actually referenced by the selected topology are eligible for a file read.
public static class LanCache
{
    public static Request Read(string directory, Request input)
    {
        var profile = Topology.Resolve(input).Source;
        var cache = new Dictionary<string, string[]>(StringComparer.Ordinal);
        long remaining = 32_000_000;
        foreach (var rule in profile.Strings("rules"))
        {
            var parts = rule.Split(',');
            if (parts.Length < 3 || parts[0] != "RULE-SET" || parts[2] != "DIRECT" || !Networks.Provider(parts[1])) continue;
            var provider = profile.Obj("rule-providers").Obj(parts[1]);
            if (provider["payload"] != null) continue;
            var name = provider.Str("path");
            if (cache.ContainsKey(name)) continue;
            Need(cache.Count < 128 && !Path.IsPathRooted(name));
            var relative = name.Replace('\\', '/');
            if (relative.StartsWith("./", StringComparison.Ordinal)) relative = relative[2..];
            var path = Files.Child(directory, Files.Relative(relative));
            Need(Files.Exists(path) && remaining > 0, "缺少局域网缓存");
            var raw = LocalFile.Read(path, (int)remaining);
            remaining -= raw.Length;
            var source = YamlCodec.Load(Files.Text(raw));
            Need(source["payload"] is System.Text.Json.Nodes.JsonArray);
            cache.Add(name, source.Strings("payload"));
        }
        return input with { Cache = cache };
    }
}
