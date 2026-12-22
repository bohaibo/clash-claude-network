using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Integration.Check;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Integration;

internal enum NativeStep
{
    Preflight, Snapshot, Manual, System, Firewall, Audit, Supplement, Location, RegionTime, ServiceStartup,
    Ipv6, LegacyRegion, Languages, Environment, Proxy, WinHttp, Rollback, Repair, Recheck, Incremental, SupplementCheck, ReapplyCheck, VerifyFirewall, VerifyFirewallWait
}

internal static class WindowsSystem
{
    // Only the embedded functions are executable. Operation data is independently serialized.
    internal static async Task Run(NativeStep operation, string directory, string core, string region, CancellationToken stop)
    {
        That(Enum.IsDefined(operation) && Path.IsPathFullyQualified(directory) && Directory.Exists(directory));
        Files.CheckTree(directory);
        var profile = Regions.Resolve(region);
        var storeRoot = new LocalStore(AppContext.BaseDirectory).Root;
        var request = new { action = operation.ToString(), failure = Files.Child(storeRoot, "native-failure-" + Guid.NewGuid().ToString("N") + ".json"), directory, core, region, culture = profile.Str("culture"), zone = profile.Str("timezone_id") };
        var code = string.Join("\n", new[] { "Firewall", "Region", "System" }.Select(n => Files.Text(BrowserPolicy.Resource("Native." + n + ".ps1"))));
        const string driver = """
        $ErrorActionPreference='Stop'
        try {
          $native=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String([Console]::ReadLine()))
          $job=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String([Console]::ReadLine())) | ConvertFrom-Json
          . ([scriptblock]::Create($native))
          Invoke-IntegrationStep $job.action $job.directory $job.core $job.region $job.culture $job.zone
          exit 0
        }catch{
          try {
            $failure=[ordered]@{step=$job.action;line=$_.InvocationInfo.ScriptLineNumber;kind=$_.Exception.GetType().Name}
            [IO.File]::WriteAllText($job.failure,($failure|ConvertTo-Json -Compress))
          } catch {}
          exit 1
        }
        """;
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            ArgumentList = { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", driver },
            WorkingDirectory = Environment.SystemDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        info.Environment["PSModulePath"] = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\Modules");
        string input = Convert.ToBase64String(Encoding.UTF8.GetBytes(code)) + "\n" + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(request)) + "\n";
        try { await Worker.Run(info, TimeSpan.FromSeconds(110), stop, input: input); }
        finally { PruneFailureLogs(storeRoot); }
    }
    static void PruneFailureLogs(string storeRoot)
    {
        try
        {
            var old = new DirectoryInfo(storeRoot)
                .EnumerateFiles("native-failure-*.json")
                .Where(f => !f.Attributes.HasFlag(FileAttributes.ReparsePoint))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ThenByDescending(f => f.Name, StringComparer.Ordinal)
                .Skip(10);
            foreach (var file in old)
                try { file.Delete(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
    internal static async Task<Recovery.Capture> Snapshot(LocalStore store, WindowsClient client, string core, string region, CancellationToken stop,bool manual=false)
    {
        var directory = Files.Child(store.Root, "capture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var keys = new MachinePolicies();
        await Run(manual?NativeStep.Manual:NativeStep.Snapshot, directory, core, region, stop);
        var records = Directory.GetFiles(directory).ToDictionary(p => Path.GetFileName(p)!, File.ReadAllBytes, Files.Names);
        records.Add("webrtc-policies.json", JsonSerializer.SerializeToUtf8Bytes(BrowserPolicy.Capture(keys, false)));
        records.Add("webrtc-extensions.json", JsonSerializer.SerializeToUtf8Bytes(BrowserPolicy.Capture(keys, true)));
        RecoveryRecords.Validate(records);
        return new(client.Backup(), records);
    }
}

public static class ApplicationProxies
{
    static string Git(string current, string original)
    {
        // Keep entire unrelated sections byte for byte. Refuse ambiguous multiline directives.
        static string Filter(string input, bool restore)
        {
            var result = new StringBuilder();
            string? header = null;
            bool include = false;
            foreach (Match line in Regex.Matches(input, @"[^\r\n]+(?:\r\n|\r|\n|$)|\r\n|\r|\n"))
            {
                var trimmed = line.Value.Trim();
                That(!trimmed.EndsWith('\\'), "Git 配置续行需单独审核");
                if (trimmed.StartsWith('['))
                {
                    header = Regex.IsMatch(trimmed, @"^\[https?(?:\s+""(?:[^""\\]|\\.)*""|\.[^\]]+)?\]\s*(?:[#;].*)?$", RegexOptions.IgnoreCase)
                        ? line.Value.TrimEnd('\r', '\n') : null;
                    include = false;
                }
                bool proxy = header != null && Regex.IsMatch(trimmed, @"^proxy\s*(=|$|[#;])", RegexOptions.IgnoreCase);
                if (restore && proxy && !include) { result.AppendLine(header); include = true; }
                if (proxy == restore) result.Append(line.Value);
            }
            return result.ToString();
        }
        string keep = Filter(current, false), add = Filter(original, true);
        return keep + (keep.Length != 0 && add.Length != 0 && keep[^1] is not ('\r' or '\n') ? Environment.NewLine : "") + add;
    }
    public static byte[]? Merge(string key, byte[]? current, byte[]? backup)
    {
        if (current == null && backup == null) return null;
        string now = current == null ? "" : Files.Text(current), old = backup == null ? "" : Files.Text(backup);
        var after = key.Replace('\\', '/') switch
        {
            ".gitconfig" => Git(now, old),
            ".npmrc" => SystemMerge.Npm(now, old),
            ".docker/config.json" => SystemMerge.Docker(current == null ? new() : Files.Json(current), backup == null ? new() : Files.Json(backup)).ToJsonString(),
            _ => throw new InvalidDataException()
        };
        if (current == null && after is "" or "{}") return null;
        if (key.EndsWith(".json") && current != null && JsonNode.DeepEquals(Files.Json(current), JsonNode.Parse(after))) return current;
        if (after == now) return current;
        return Encoding.UTF8.GetBytes(after);
    }
    internal static void Apply(Verified snapshot, bool restore)
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var apps = Files.Json(snapshot.Records["system.json"]).Obj("appFiles");
        var changes = new List<(string Path, byte[]? Old, byte[] New)>();
        foreach (var (key, meta) in apps)
        {
            var path = Files.Child(root, key);
            var before = Files.Exists(path) ? File.ReadAllBytes(path) : null;
            var old = meta!["exists"]!.GetValue<bool>() ? snapshot.Records[meta["copy"]!.GetValue<string>()] : null;
            var after = Merge(key, before, restore ? old : null);
            if (after != null && (before == null || !after.SequenceEqual(before))) changes.Add((path, before, after));
        }
        foreach (var edit in changes)
        {
            var parent = Path.GetDirectoryName(edit.Path)!;
            if (!Files.Exists(parent))
            {
                Directory.CreateDirectory(parent);
                That(Files.Exists(parent) && Directory.Exists(parent), "目标目录无效");
            }
            That(edit.Old == null ? !Files.Exists(edit.Path) : File.ReadAllBytes(edit.Path).SequenceEqual(edit.Old));
            Files.Atomic(edit.Path, edit.New, edit.Old != null);
        }
    }
}
