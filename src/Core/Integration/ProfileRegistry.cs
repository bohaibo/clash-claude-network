using System.Text.Json;
using System.Text.Json.Nodes;
using NetworkManager.Core.Maintenance;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Integration;

// Owned by the plan transaction. A companion must keep the same uid, script and source.
internal static class ProfileRegistry
{
    static JsonObject Plan(string root) => Files.Read(Files.Child(root, "plan.json"));
    internal static JsonNode Stage(string root, ClientPatch patch, Request request, Candidate candidate)
    {
        var entries = YamlCodec.Load(Files.Text(patch.Targets["profiles.yaml"])).Rows("items").ToDictionary(r => r.Str("uid"));
        var item = entries[patch.Uid];
        var script = item.Obj("option").Str("script");
        var prior = Files.Exists(Files.Child(root, "plan.json")) ? Plan(root)["registered_profiles"]?.Deserialize<Link[]>() : null;
        var links = (prior ?? []).Where(l => l.Uid != patch.Uid && entries.ContainsKey(l.Uid)).ToList();
        links.Add(new(patch.Uid, script, Files.Leaf(entries[script].Str("file")), Files.Leaf(item.Str("file")), request.Choice, candidate.Profile.Node));
        Need(links.Select(l => l.Uid).Distinct(Files.Names).Count() == links.Count);
        return JsonSerializer.SerializeToNode(links)!;
    }
    internal static RuleContext Load(string root, Dictionary<string, string[]> cache)
    {
        var plan = Plan(root);
        var links = plan["registered_profiles"]!.Deserialize<Link[]>()!;
        Need(links.Count(l => l.Uid == plan.Str("subscription_uid") && l.Node == plan.Str("node")) == 1);
        Need(links.Select(l => Files.Leaf(l.Uid)).Distinct(Files.Names).Count() == links.Length);
        return new(links, new BypassService(root).Load().Rules, cache);
    }
}
