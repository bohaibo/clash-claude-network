using Microsoft.Win32;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Integration.Check;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Integration;

public interface IPolicies
{
    Dictionary<string, JsonObject> Read(string path);
    void Set(string path, string name, JsonObject value);
}

internal sealed class MachinePolicies : IPolicies
{
    public Dictionary<string, JsonObject> Read(string path)
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = machine.OpenSubKey(path);
        if (key == null) return new(Files.Names);
        That(!path.EndsWith("Firefox") || !key.GetSubKeyNames().Contains("Preferences", Files.Names));
        return key.GetValueNames().ToDictionary(n => n, n => new JsonObject
        {
            ["exists"] = true,
            ["kind"] = (int)key.GetValueKind(n),
            ["value"] = JsonSerializer.SerializeToNode(key.GetValue(n, null, RegistryValueOptions.DoNotExpandEnvironmentNames))
        }, Files.Names);
    }
    public void Set(string path, string name, JsonObject value)
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        if (value["exists"]!.GetValue<bool>())
        {
            using var key = machine.CreateSubKey(path);
            var kind = (RegistryValueKind)value["kind"]!.GetValue<int>();
            object raw = kind switch
            {
                RegistryValueKind.MultiString => value.Strings("value"),
                RegistryValueKind.DWord => value["value"]!.GetValue<int>(),
                RegistryValueKind.String or RegistryValueKind.ExpandString => value.Str("value"),
                _ => throw new InvalidDataException()
            };
            key.SetValue(name, raw, kind);
        }
        else
        {
            bool empty = false;
            using (var key = machine.OpenSubKey(path, true))
            {
                if (key == null) return;
                key.DeleteValue(name, false);
                empty = path.EndsWith(@"\ExtensionInstallForcelist", StringComparison.OrdinalIgnoreCase) &&
                        key.ValueCount == 0 && key.SubKeyCount == 0;
            }
            if (empty) machine.DeleteSubKey(path, false);
        }
    }
}

public sealed record BrowserStatus(string Browser, bool Policy, bool Requested, string Installation, int Installed, int Profiles)
{
    public bool Configured => Policy && (Browser == "Firefox" || Requested);
    public bool Complete => Configured && (Browser == "Firefox" || Installation == "installed");
    public bool RuntimeVerified => false;
    public string Help => Browser != "Firefox" && Requested && Installation is "missing" or "partial" ?
        "可在扩展管理中选择加载已解压的扩展，目录为 .local/webrtc-addon/1.0.0。" : "";
}
public static class BrowserPolicy
{
    const string Pref = "media.peerconnection.enabled", Policy = "disable_non_proxied_udp";
    static readonly string[] Browsers = ["Chrome", "Edge", "Firefox"];
    static readonly string[] Roots = [@"SOFTWARE\Policies\Google\Chrome", @"SOFTWARE\Policies\Microsoft\Edge", @"SOFTWARE\Policies\Mozilla\Firefox"];
    static readonly string[] Targets = ["WebRtcIPHandling", "WebRtcIPHandlingUrl", "WebRtcLocalhostIpHandling", "WebRtcIPHandlingUrl", "Preferences"];
    static readonly string[] Store = [
        "fjkmabmdepjfammlpliljpnbhleegehm;https://clients2.google.com/service/update2/crx",
        "eepeadgljpkkjpbfecfkijnnliikglpl;https://edge.microsoft.com/extensionwebstorebase/v1/crx"];
    static string Expected(string name) => name.EndsWith("Url") ? JsonSerializer.Serialize(new[] { new { url = "*", handling = Policy } }) : Policy;
    static JsonObject Missing() => new() { ["exists"] = false };
    static JsonObject Entry(string value) => new() { ["exists"] = true, ["kind"] = 1, ["value"] = value };
    static JsonObject Preferences(JsonObject entry)
    {
        if (!entry["exists"]!.GetValue<bool>()) return new();
        That(entry["kind"]!.GetValue<int>() == 7);
        return Files.Json(Encoding.UTF8.GetBytes(string.Join('\n', entry.Strings("value"))));
    }
    static string[] Matches(Dictionary<string, JsonObject> slots, string value) => slots.Where(x =>
        x.Value["value"]?.ToString().Split(';')[0].Equals(value.Split(';')[0], StringComparison.OrdinalIgnoreCase) == true)
        .Select(x => x.Key).ToArray();
    public static JsonObject Capture(IPolicies registry, bool extension)
    {
        var rows = new JsonArray();
        for (int i = 0; i < (extension ? 2 : 5); i++)
        {
            int b = extension ? i : i / 2;
            string path = Roots[b] + (extension ? @"\ExtensionInstallForcelist" : "");
            var values = registry.Read(path);
            string name = Targets[i];
            if (extension)
            {
                var hits = Matches(values, Store[b]);
                That(hits.Length <= 1);
                name = hits.SingleOrDefault() ?? Enumerable.Range(1, 9999).Select(n => n.ToString()).First(n => !values.ContainsKey(n));
            }
            var before = values.GetValueOrDefault(name) ?? Missing();
            if (name == "Preferences") _ = Preferences(before);
            var row = new JsonObject { ["browser"] = Browsers[b], ["path"] = path, ["name"] = name, ["before"] = before.Copy() };
            if (extension) row["managed"] = Store[b];
            rows.Add(row);
        }
        return new() { ["version"] = extension ? 3 : 1, ["entries"] = rows };
    }
    public static void Change(IPolicies registry, JsonObject policies, JsonObject? extensions, bool restore)
    {
        var records = new Dictionary<string, byte[]> { { "webrtc-policies.json", JsonSerializer.SerializeToUtf8Bytes(policies) } };
        if (extensions != null) records["webrtc-extensions.json"] = JsonSerializer.SerializeToUtf8Bytes(extensions);
        else That(restore);
        RecoveryRecords.Validate(records);
        var edits = new List<(string Path, string Name, JsonObject Before, JsonObject After)>();
        That(restore || extensions!["version"]!.GetValue<int>() != 2, "只读扩展记录需另行封存安装槽位");
        foreach (var row in policies.Rows("entries").Concat(extensions != null && extensions["version"]!.GetValue<int>() != 2 ? extensions.Rows("entries") : []))
        {
            string path = row.Str("path"), name = row.Str("name");
            var values = registry.Read(path);
            var current = values.GetValueOrDefault(name) ?? Missing();
            var original = row.Obj("before");
            JsonObject desired;
            if (name == "Preferences")
            {
                var now = Preferences(current);
                var saved = Preferences(original);
                if (!restore) now[Pref] = new JsonObject { ["Value"] = false, ["Status"] = "locked" };
                else if (saved.ContainsKey(Pref)) now[Pref] = saved[Pref]?.DeepClone();
                else now.Remove(Pref);
                desired = restore && JsonNode.DeepEquals(now, saved) ? original :
                    new() { ["exists"] = true, ["kind"] = 7, ["value"] = new JsonArray(now.ToJsonString()) };
            }
            else if (row.ContainsKey("managed"))
            {
                var target = row.Str("managed");
                That(Matches(values, target).All(key => key == name));
                That(JsonNode.DeepEquals(current, original) || JsonNode.DeepEquals(current, Entry(target)), "扩展槽位已被其他策略占用");
                desired = restore ? original : Entry(target);
            }
            else desired = restore ? original : Entry(Expected(name));
            if (!JsonNode.DeepEquals(current, desired)) edits.Add((path, name, current.Copy(), desired));
        }
        var done = new Stack<(string Path, string Name, JsonObject Before, JsonObject After)>();
        try
        {
            foreach (var edit in edits)
            {
                That(JsonNode.DeepEquals(registry.Read(edit.Path).GetValueOrDefault(edit.Name) ?? Missing(), edit.Before));
                done.Push(edit);
                registry.Set(edit.Path, edit.Name, edit.After);
                That(JsonNode.DeepEquals(registry.Read(edit.Path).GetValueOrDefault(edit.Name) ?? Missing(), edit.After));
            }
        }
        catch
        {
            bool failed = false;
            foreach (var edit in done)
                try
                {
                    var current = registry.Read(edit.Path).GetValueOrDefault(edit.Name) ?? Missing();
                    if (JsonNode.DeepEquals(current, edit.After)) registry.Set(edit.Path, edit.Name, edit.Before);
                    failed |= !JsonNode.DeepEquals(registry.Read(edit.Path).GetValueOrDefault(edit.Name) ?? Missing(), edit.Before);
                }
                catch { failed = true; }
            throw new InvalidDataException(failed ? "策略补偿未完成" : "策略写入失败，已撤销");
        }
    }

    internal static byte[] Resource(string name)
    {
        using var stream = typeof(BrowserPolicy).Assembly.GetManifestResourceStream(name)!;
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
    public static BrowserStatus[] Inspect(IPolicies registry, LocalStore store, string chrome, string edge)
    {
        var rows = new List<BrowserStatus>();
        for (int i = 0; i < 2; i++)
        {
            var policy = registry.Read(Roots[i]);
            var force = registry.Read(Roots[i] + @"\ExtensionInstallForcelist");
            bool configured = Targets.Skip(i * 2).Take(2).All(key => JsonNode.DeepEquals(policy.GetValueOrDefault(key), Entry(Expected(key))));
            bool requested = Matches(force, Store[i]).Length == 1 && force.Any(p => p.Key.All(char.IsAsciiDigit) && p.Key.Length > 0 && JsonNode.DeepEquals(p.Value, Entry(Store[i])));
            var state = Installation(i == 0 ? chrome : edge, i == 1, store, out var installed, out var total);
            rows.Add(new(Browsers[i], configured, requested, state, installed, total));
        }
        var pref = Preferences(registry.Read(Roots[2]).GetValueOrDefault("Preferences") ?? Missing());
        bool locked = pref[Pref] is JsonObject item && item.Str("Status") == "locked" && item["Value"]?.GetValue<bool>() == false;
        rows.Add(new(Browsers[2], locked, false, "none", 0, 0));
        return rows.ToArray();
    }
    public static string Installation(string root, bool edge, LocalStore store) => Installation(root, edge, store, out _, out _);
    static string Installation(string root, bool edge, LocalStore store, out int installed, out int total)
    {
        const string localId = "emjiefookpomoonibkiaighloejfambf";
        string storeId = Store[edge ? 1 : 0].Split(';')[0];
        total = installed = 0;
        int disabled = 0;
        try
        {
            if (!Files.Exists(root)) return "no_profiles";
            foreach (string profile in Directory.EnumerateDirectories(root))
            {
                if (!System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(profile), @"\A(Default|Profile [0-9]+)\z")) continue;
                if (!Files.Exists(Files.Child(profile, "Preferences"))) continue;
                total++;
                var registrations = new Dictionary<string, JsonObject>();
                foreach (string file in new[] { "Preferences", "Secure Preferences" })
                {
                    var path = Files.Child(profile, file);
                    if (!Files.Exists(path)) continue;
                    That(new FileInfo(path).Length <= 32 * 1024 * 1024);
                    var settings = Files.Read(path).Obj("extensions").Obj("settings");
                    foreach (string id in new[] { localId, storeId })
                        if (settings[id] is JsonObject { Count: > 0 } entry) registrations[id] = entry;
                }
                bool found = false, active = false;
                foreach (var (id, value) in registrations)
                {
                    if (id == localId)
                    {
                        var folder = Files.Child(store.Root, "webrtc-addon/1.0.0");
                        if (!Files.Names.Equals(value.Str("path"), folder) || !Directory.Exists(folder)) continue;
                        if (!new[] { "README.md", "manifest.json", "background.js", "block.js" }.All(n =>
                            File.ReadAllBytes(Files.Child(folder, n)).SequenceEqual(Resource("Addon." + n)))) continue;
                    }
                    else
                    {
                        var baseDir = Files.Child(profile, "Extensions/" + id);
                        if (!Directory.Exists(baseDir) || !Directory.EnumerateDirectories(baseDir).Any(dir =>
                        {
                            var file = Files.Child(dir, "manifest.json");
                            return Files.Exists(file) && new FileInfo(file).Length < 1024 * 1024 && Files.Read(file).Str("version").Length > 0;
                        })) continue;
                    }
                    found = true;
                    active |= !Used(value["disable_reasons"]) && value["state"]?.ToString() != "0";
                }
                if (found) { installed++; if (!active) disabled++; }
            }
            return total == 0 ? "no_profiles" : disabled > 0 ? "disabled" : installed == total ? "installed" : installed > 0 ? "partial" : "missing";
        }
        catch (Exception) { return "unknown"; }
    }

    internal static Dictionary<string, byte[]> Additions(IPolicies registry, Verified original)
    {
        var extra = new Dictionary<string, byte[]>();
        var records = original.Records;
        if (!records.ContainsKey("webrtc-policies.json"))
            extra.Add("webrtc-policies.json", JsonSerializer.SerializeToUtf8Bytes(Capture(registry, false)));
        if (!records.TryGetValue("webrtc-extensions.json", out var slots))
            extra.Add("webrtc-extensions.json", JsonSerializer.SerializeToUtf8Bytes(Capture(registry, true)));
        else if (Files.Json(slots)["version"]!.GetValue<int>() == 2 && !records.ContainsKey("webrtc-auto-extensions.json"))
            extra.Add("webrtc-auto-extensions.json", JsonSerializer.SerializeToUtf8Bytes(Capture(registry, true)));
        return extra;
    }
    public static void OfflinePackage(LocalStore store) => OfflinePackage(store, Directory.Move);

    internal static void OfflinePackage(LocalStore store, Action<string, string> move)
    {
        var hashes = Files.Json(Resource("Addon.bundle.json")).Obj("sha256");
        var manifest = Files.Json(Resource("Addon.manifest.json"));
        var content = manifest.Rows("content_scripts").Single();
        That(hashes.Count == 4 && manifest.Str("version") == "1.0.0" && !manifest.ContainsKey("update_url") &&
            content.Str("world") == "MAIN" && content.Str("run_at") == "document_start" &&
            manifest.Obj("background").Str("service_worker") == "background.js");
        That(manifest.Strings("permissions").SequenceEqual(["privacy"]) && content["all_frames"]?.GetValue<bool>() == true &&
            content.Strings("js").SequenceEqual(["block.js"]));
        var payload = new Dictionary<string, byte[]>();
        foreach (var name in new[] { "README.md", "manifest.json", "background.js", "block.js" })
        {
            var bytes = Resource("Addon." + name);
            That(Files.Hash(bytes) == hashes.Str(name));
            payload.Add(name, bytes);
        }
        var root = Files.Child(store.Root, "webrtc-addon");
        Directory.CreateDirectory(root);
        var folder = Files.Child(root, "1.0.0");
        if (!Files.Exists(folder))
        {
            var stage = Files.Child(root, "prepare-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            try
            {
                foreach (var (name, bytes) in payload)
                {
                    var path = Files.Child(stage, name);
                    Files.Atomic(path, bytes, false);
                    File.SetAttributes(path, FileAttributes.ReadOnly);
                }
                AtomicReplacement.Retry(() =>
                {
                    That(!Files.Exists(folder), "扩展目录已出现，请重新核对");
                    Verify(stage);
                    move(stage, folder);
                });
            }
            finally
            {
                // Only clean files created here. Never follow a link or remove a competing installation.
                if (Files.Exists(stage))
                {
                    foreach (var name in payload.Keys)
                    {
                        var path = Files.Child(stage, name);
                        if (!Files.Exists(path)) continue;
                        File.SetAttributes(path, FileAttributes.Normal);
                        AtomicReplacement.Retry(() => File.Delete(path));
                    }
                    Directory.Delete(stage);
                }
            }
        }
        Verify(folder);

        void Verify(string directory)
        {
            That(Files.Exists(directory) && Directory.GetFileSystemEntries(directory).Length == payload.Count);
            foreach (var (name, bytes) in payload)
            {
                var path = Files.Child(directory, name);
                That(File.ReadAllBytes(path).SequenceEqual(bytes) && File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly));
            }
        }
    }
}
