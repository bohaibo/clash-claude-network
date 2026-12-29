using System.Security.Principal;
using System.Text.Json;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Diagnostics;
using NetworkManager.Core.Maintenance;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Integration;

public sealed record SavedSelection(string Id, Selection Value, GistLink? Source)
{
    public string Label => (Value.Name == "" ? Value.Exit?.Node : Value.Name) + "  ·  " + Id;
    public override string ToString() => Label;
}
public sealed record SourceChoices(Subscription[] Sources, string Revision, SavedSelection[] Saved);
public static class WindowsHost
{
    static Owner OwnerOf(string root)
    {
        using var user = WindowsIdentity.GetCurrent();
        return new(Environment.MachineName, user.User!.Value, root);
    }
    static EnvironmentView Client() => WindowsClient.Discover(WindowsClient.DefaultRoot, CoreService.Running);
    static string Tool(string name) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), name);
    static string? Optional(string name) => File.Exists(Tool(name)) ? Tool(name) : null;
    static void Restart(ImageId core)
    {
        using var pin = core.Pin();
        Need(Client().Core == core);
        CoreService.Change(false, TimeSpan.FromSeconds(15));
        CoreService.Change(true, TimeSpan.FromSeconds(30));
    }
    static WindowsRestore Restore(LocalStore store, EnvironmentView view, TaskSettings settings) =>
        new(store, view, settings.RemoveForRestore, Restart);

    public static void SaveSchedule(Schedule schedule)
    {
        Need(HostProtocol.Live);
        using var user = WindowsIdentity.GetCurrent();
        Need(new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator));
        var store = new LocalStore(AppContext.BaseDirectory);
        using var held = Lock(store.Root);
        var settings = new TaskSettings(store.Root, user.User!.Value, Environment.ProcessPath!, new WindowsTasks());
        if (schedule.Checked().Mode == "manual") settings.Disable();
        else settings.Save(schedule);
    }
    static DeviceSource Device(string clientRoot, RuleFiles files)
    {
        var inventory = files.Capture();
        var active = inventory.Profiles.Single(p => p.Id == inventory.Active);
        GeoData? geo = null;
        try
        {
            geo = GeoData.Decode(File.ReadAllBytes(Files.Child(clientRoot, "geosite.dat")), File.ReadAllBytes(Files.Child(clientRoot, "geoip.dat")));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { /* Android needs no GeoData. */ }
        return DeviceSource.FromPlan(clientRoot, active.Id, active.Request, geo, true);
    }
    sealed class ReadOnlyRuleFiles(string root, Func<RuleContext> context) : IRuleFiles
    {
        public Dictionary<string, byte[]> ClientFiles() => WindowsClient.ReadFiles(root);
        public RuleContext Context() => context();
        public Request WithCache(Request input) => LanCache.Read(root, input);
        public void ReplaceClient(string path, byte[]? expected, byte[]? value) => throw new NotSupportedException();
        public void Check(string yaml) => throw new NotSupportedException();
        public void ReloadAndConfirm(Candidate expected) => throw new NotSupportedException();
    }
    static WindowsTarget ManagedTarget(LocalStore store, EnvironmentView view)
    {
        var plan = Files.Read(Files.Child(store.Root, "plan.json"));
        Need(view.Running && plan["locally_verified"]?.GetValue<bool>() == true);
        return new WindowsTarget(store, view, plan.Str("region"), (_, _) => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException());
    }
    public static BypassService Groups()
    {
        Need(HostProtocol.Live);
        var store = new LocalStore(AppContext.BaseDirectory);
        return Files.Exists(Files.Child(store.Root, "plan.json"))
            ? ManagedTarget(store, Client()).Bypass(() => new())
            : new BypassService(store.Root);
    }
    public static BrowserStatus[] BrowserRecords()
    {
        Need(HostProtocol.Live);
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Need(Path.IsPathFullyQualified(root));
        return BrowserPolicy.Inspect(new MachinePolicies(), new LocalStore(AppContext.BaseDirectory),
            Path.Combine(root, @"Google\Chrome\User Data"), Path.Combine(root, @"Microsoft\Edge\User Data"));
    }
    public static LocalState ReadAcceptance()
    {
        Need(HostProtocol.Live);
        string root = new LocalStore(AppContext.BaseDirectory).Root;
        var journal = new Journal(root);
        using var held = journal.Enter();
        journal.Available();
        string path = Files.Child(root, "plan.json");
        if (!Files.Exists(path)) return new(false, false, DateTimeOffset.UtcNow, null, "", false, [], new(), null);
        var plan = Files.Read(path);
        Need(plan["locally_verified"]?.GetValue<bool>() == true);
        var applied = DateTimeOffset.ParseExact(plan.Str("configured_at"), "O", System.Globalization.CultureInfo.InvariantCulture);
        var clientRoot = WindowsClient.DefaultRoot;
        var revision = WindowsAudit.CurrentRevision(root, clientRoot);
        var evidence = new Evidence(root);
        var last = Files.Exists(Files.Child(root, "verification.json")) ? evidence.Latest() : null;
        AuditRun? lastFull = null;
        if (last?.Coverage() == Coverage.Connectivity)
        {
            try { lastFull = evidence.LatestFull(); }
            catch (Exception e) when (e is not OutOfMemoryException) { /* Discard unverified historical evidence. */ }
        }
        var facts = new Dictionary<Topic, bool?>();
        static bool? TryFact(Func<bool?> read) { try { return read(); } catch { return null; } }
        facts[Topic.Baseline] = TryFact(() => new SnapshotVault(new LocalStore(AppContext.BaseDirectory), OwnerOf(clientRoot)).Default() != null);
        facts[Topic.Bypass] = TryFact(() => !new BypassService(root).Load().Groups.Any(g => g.Enabled));
        facts[Topic.Geo] = TryFact(() =>
        {
            var gs = new FileInfo(Files.Child(clientRoot, "geosite.dat"));
            var gi = new FileInfo(Files.Child(clientRoot, "geoip.dat"));
            return gs.Exists && gs.Length > 0 && gi.Exists && gi.Length > 0;
        });
        facts[Topic.Service] = TryFact(() => CoreService.Running);
        facts[Topic.Region] = TryFact(() =>
        {
            string expectedZone = Regions.Resolve(plan.Str("region")).Str("timezone_id");
            return string.Equals(TimeZoneInfo.Local.Id, expectedZone, StringComparison.OrdinalIgnoreCase);
        });
        facts[Topic.WebRtc] = TryFact(() => Health.All(BrowserRecords().Select(r => (bool?)r.Policy).ToArray()));
        facts[Topic.Updates] = TryFact(() => RuleJob.Last(root) is { } u
            ? (u.Ticket == null && !u.SyncFailed && u.State is "已发布" or "无变化" or "仅流量")
            : (bool?)null);
        bool reviewPending = RuleJob.PendingReview(root) != null;
        try
        {
            var yamlPath = Files.Child(clientRoot, "clash-verge.yaml");
            if (File.Exists(yamlPath))
            {
                var cfg = YamlCodec.Load(Files.Text(File.ReadAllBytes(yamlPath)));
                facts[Topic.Node] = ApplyImpact.FixedNode(cfg) == plan.Str("node");
                facts[Topic.Tun] = cfg.Obj("tun")["enable"]?.GetValue<bool>() == true &&
                                   cfg.Obj("tun")["strict-route"]?.GetValue<bool>() == true;
                facts[Topic.Routing] = cfg.Str("mode") == "rule" && cfg["ipv6"]?.GetValue<bool>() == false;
            }
        }
        catch { }
        return new(true, true, DateTimeOffset.UtcNow, applied, revision, false, [], facts, last, UpdateWarning: reviewPending, LastFull: lastFull);
    }
    public static void RecordImport(string uid, GistLink link)
    {
        Need(HostProtocol.Live);
        string root = new LocalStore(AppContext.BaseDirectory).Root;
        var journal = new Journal(root);
        using var held = journal.Enter();
        journal.Available();
        var links = ProfileRegistry.Load(root, new()).Links;
        Need(links.Any(l => l.Uid == uid && l.Choice.Imported != null));
        new ImportSources(root).Record(uid, link, links.Select(l => l.Uid).ToHashSet());
    }
    public static bool HasGhCli() => File.Exists(Tool(@"GitHub CLI\gh.exe"));
    public static Sync Devices()
    {
        Need(HostProtocol.Live);
        var store = new LocalStore(AppContext.BaseDirectory);
        DeviceSource Current()
        {
            new Journal(store.Root).Available();
            var plan = Files.Read(Files.Child(store.Root, "plan.json"));
            Need(plan["locally_verified"]?.GetValue<bool>() == true);
            string root = WindowsClient.DefaultRoot;
            var client = new ReadOnlyRuleFiles(root, () => ProfileRegistry.Load(store.Root, new()));
            return Device(root, new RuleFiles(store.Root, client));
        }
        return new Sync(store.Root, new Remote(new AutoGistApi(Tool(@"GitHub CLI\gh.exe"), () => new TokenVault(store.Root).RecallOrNull(), ReadMixedPort)), Current);
    }
    public static (Schedule Config, bool Registered, bool HasFile, DateTime? Next) ReadScheduleStatus()
    {
        var store = new LocalStore(AppContext.BaseDirectory);
        bool hasFile = Files.Exists(Files.Child(store.Root, "ui-settings.json"));
        var cfg = Schedule.Load(store.Root);
        bool registered = false;
        DateTime? next = null;
        if (HostProtocol.Live && cfg.Mode == "scheduled")
        {
            try
            {
                using var user = WindowsIdentity.GetCurrent();
                var tasks = new WindowsTasks();
                registered = new TaskSettings(store.Root, user.User!.Value, Environment.ProcessPath!, tasks).Matches(cfg);
                if (registered) next = tasks.NextRun();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { registered = false; }
        }
        return (cfg, registered, hasFile, next);
    }
    public static int? ReadMixedPort()
    {
        try
        {
            string path = Files.Child(WindowsClient.DefaultRoot, "clash-verge.yaml");
            if (!File.Exists(path)) return null;
            var doc = YamlCodec.Load(Files.Text(File.ReadAllBytes(path)));
            return doc["mixed-port"] is System.Text.Json.Nodes.JsonValue value &&
                   value.TryGetValue<int>(out var port) && port is > 0 and <= 65535
                ? port
                : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }
    // Read-only binding inventory. Inaccessible or empty output is never evidence of disabled IPv6.
    static bool? ReadBindings()
    {
        Need(HostProtocol.Live);
        try
        {
            const string script = """
                $ErrorActionPreference='Stop'
                $rows=@(Get-NetAdapterBinding -IncludeHidden -AllBindings -ComponentID ms_tcpip6)
                if(!$rows.Count -or @($rows | Where-Object { $_.Enabled -isnot [bool] }).Count){exit 2}
                if(@($rows | Where-Object Enabled).Count){exit 11}
                exit 10
                """;
            var info = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true,
                WorkingDirectory = Environment.SystemDirectory,
                ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", script }
            };
            info.Environment["PSModulePath"] = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\Modules");
            using var child = System.Diagnostics.Process.Start(info)!;
            if (!child.WaitForExit(5000)) { child.Kill(true); return null; }
            return child.ExitCode switch { 10 => false, 11 => true, _ => null };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }
    // Deadline covers both process lifetime and EOF, including a child holding the pipe open.
    internal static async Task<string?> ReadSummaryOutput(System.Diagnostics.ProcessStartInfo info, TimeSpan timeout)
    {
        using var deadline = new CancellationTokenSource(timeout);
        using var child = System.Diagnostics.Process.Start(info) ?? throw new IOException();
        var token = deadline.Token;
        try
        {
            var output = child.StandardOutput.ReadToEndAsync(token);
            await Task.WhenAll(output, child.WaitForExitAsync(token)).WaitAsync(token).ConfigureAwait(false);
            return child.ExitCode == 0 ? await output.ConfigureAwait(false) : null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
        finally
        {
            try { if (!child.HasExited) child.Kill(true); }
            catch (InvalidOperationException) { /* already exited */ }
        }
    }

    static (int? Enabled, int? Total, bool? FirewallBlock) ReadAdapterAndFirewallSummary()
    {
        Need(HostProtocol.Live);
        try
        {
            const string script = """
                $ErrorActionPreference='SilentlyContinue'
                $en=-1; $tot=-1; $fw=-1
                try {
                  $rows=@(Get-NetAdapterBinding -IncludeHidden -AllBindings -ComponentID ms_tcpip6 -ErrorAction Stop)
                  if($rows.Count -and @($rows | Where-Object { $_.Enabled -isnot [bool] }).Count -eq 0){
                    $en=@($rows | Where-Object Enabled).Count
                    $tot=$rows.Count
                  }
                } catch {}
                try {
                  $prof=@(Get-NetFirewallProfile -ErrorAction Stop)
                  if($prof.Count -eq 3){
                    $fw=if(@($prof | Where-Object { $_.DefaultOutboundAction.ToString() -ne 'Block' }).Count -eq 0){1}else{0}
                  }
                } catch {}
                Write-Output "$en|$tot|$fw"
                """;
            var info = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true,
                WorkingDirectory = Environment.SystemDirectory,
                ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", script }
            };
            info.Environment["PSModulePath"] = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\Modules");
            var text = ReadSummaryOutput(info, TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            if (text == null) return (null, null, null);
            var parts = text.Trim().Split('|');
            if (parts.Length != 3) return (null, null, null);
            int? enabled = int.TryParse(parts[0], out var e) && e >= 0 ? e : null;
            int? total = int.TryParse(parts[1], out var t) && t >= 0 ? t : null;
            bool? fwBlock = parts[2] switch { "1" => true, "0" => false, _ => null };
            return (enabled, total, fwBlock);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return (null, null, null); }
    }
    public static StatePreview ReadStatePreview()
    {
        Need(HostProtocol.Live);
        static bool? ReadRegDwordEquals(Microsoft.Win32.RegistryKey hive, string subKey, string name, int expected, bool missingMeansFalse = false)
        {
            try
            {
                using var key = hive.OpenSubKey(subKey);
                var val = key?.GetValue(name);
                if (val == null) return missingMeansFalse ? false : null;
                return Convert.ToInt32(val, System.Globalization.CultureInfo.InvariantCulture) == expected;
            }
            catch { return null; }
        }
        static string? ReadRegString(Microsoft.Win32.RegistryKey hive, string subKey, string name)
        {
            try
            {
                using var key = hive.OpenSubKey(subKey);
                return key?.GetValue(name) as string;
            }
            catch { return null; }
        }
        static bool? ReadAppProxy(string file)
        {
            try
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                var path = Files.Child(home, file);
                return ApplyImpact.AppProxy(file, Files.Exists(path) ? LocalFile.Read(path, 4 * 1024 * 1024) : null);
            }
            catch (Exception e) when (e is not OutOfMemoryException) { return null; }
        }

        string? fixedNode = null, routingMode = null;
        bool? tunEnabled = null, strictRoute = null, dnsEnabled = null, dnsFilter = null, dnsProtection = null;
        try
        {
            var yamlPath = Files.Child(WindowsClient.DefaultRoot, "clash-verge.yaml");
            if (File.Exists(yamlPath))
            {
                var cfg = YamlCodec.Load(Files.Text(File.ReadAllBytes(yamlPath)));
                fixedNode = ApplyImpact.FixedNode(cfg);
                routingMode = cfg.Str("mode");
                var tun = cfg.Obj("tun");
                tunEnabled = tun["enable"]?.GetValue<bool>();
                strictRoute = tun["strict-route"]?.GetValue<bool>();
                var dns = cfg.Obj("dns");
                dnsEnabled = dns["enable"]?.GetValue<bool>();
                var nameservers = dns["nameserver"] is System.Text.Json.Nodes.JsonArray ns
                    ? ns.Select(x => x?.ToString() ?? "").Where(s => s.Length > 0).ToArray() : [];
                dnsFilter = nameservers.Length > 0 && nameservers.All(s =>
                    s.Contains("disable-qtype-64=true", StringComparison.OrdinalIgnoreCase) &&
                    s.Contains("disable-qtype-65=true", StringComparison.OrdinalIgnoreCase));
                var hijack = tun["dns-hijack"] is System.Text.Json.Nodes.JsonArray hj
                    ? hj.Select(x => x?.ToString() ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase) : [];
                dnsProtection = dnsEnabled == true &&
                                dns["ipv6"]?.GetValue<bool>() == false &&
                                string.Equals(dns.Str("enhanced-mode"), "fake-ip", StringComparison.OrdinalIgnoreCase) &&
                                tunEnabled == true &&
                                strictRoute == true &&
                                hijack.Contains("any:53") && hijack.Contains("tcp://any:53");
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }

        var (enabledBindings, totalBindings, fwBlock) = ReadAdapterAndFirewallSummary();
        bool? ipv6Disabled = ReadRegDwordEquals(Microsoft.Win32.Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters", "DisabledComponents", 255, missingMeansFalse: true);
        string? tz = null;
        try { tz = TimeZoneInfo.Local.Id; } catch { }
        string? culture = ReadRegString(Microsoft.Win32.Registry.CurrentUser, @"Control Panel\International", "LocaleName");
        string? country = ReadRegString(Microsoft.Win32.Registry.CurrentUser, @"Control Panel\International\Geo", "Name");
        bool? locDisabled = ReadRegDwordEquals(Microsoft.Win32.Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\LocationAndSensors", "DisableLocation", 1, missingMeansFalse: true);
        bool? autoTzDisabled = ReadRegDwordEquals(Microsoft.Win32.Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Services\tzautoupdate", "Start", 4);
        bool? w32Disabled = ReadRegDwordEquals(Microsoft.Win32.Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Services\W32Time", "Start", 4);
        string? w32Type = ReadRegString(Microsoft.Win32.Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Services\W32Time\Parameters", "Type");
        bool? autoTimeDisabled = (w32Disabled == null && w32Type == null) ? null
            : (w32Disabled == true && string.Equals(w32Type, "NoSync", StringComparison.OrdinalIgnoreCase));

        bool? manualProxy = ReadRegDwordEquals(Microsoft.Win32.Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Internet Settings", "ProxyEnable", 1, missingMeansFalse: true);
        bool? proxyEntries = null;
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
            string? server = k?.GetValue("ProxyServer") as string;
            string? pac = k?.GetValue("AutoConfigURL") as string;
            proxyEntries = !string.IsNullOrWhiteSpace(server) || !string.IsNullOrWhiteSpace(pac);
        }
        catch { }

        bool? envProxy = null;
        try
        {
            bool found = false;
            foreach (var scope in new[] { EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
                foreach (var name in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY" })
                    if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name, scope))) found = true;
            envProxy = found;
        }
        catch { }

        BrowserPreview[] browsers = [];
        try
        {
            browsers = BrowserRecords().Select(r => new BrowserPreview(
                r.Browser,
                r.Policy,
                r.Browser == "Firefox" ? null : (r.Requested || r.Installation == "installed"),
                r.Browser == "Firefox" ? null : (r.Installation switch
                {
                    "installed" => "已安装",
                    "disabled" => "已停用",
                    "partial" => $"仅 {r.Installed}/{r.Profiles}",
                    "no_profiles" => "无用户目录",
                    "missing" => "未安装",
                    _ => "待核实"
                }))).ToArray();
        }
        catch { }

        string? baseline = null;
        try
        {
            var store = new LocalStore(AppContext.BaseDirectory);
            baseline = new SnapshotVault(store, OwnerOf(WindowsClient.DefaultRoot)).Default();
        }
        catch { }

        return new StatePreview(
            fixedNode, routingMode, tunEnabled, strictRoute, dnsEnabled, dnsFilter, dnsProtection,
            ipv6Disabled, enabledBindings, totalBindings, fwBlock,
            country, culture, tz, locDisabled, autoTzDisabled, autoTimeDisabled,
            manualProxy, proxyEntries, envProxy,
            ReadAppProxy(".gitconfig"), ReadAppProxy(".npmrc"), ReadAppProxy(".docker/config.json"),
            browsers, baseline, DateTimeOffset.UtcNow);
    }
    public static ApplyImpact ReviewApply(string expected)
    {
        var image = ReadSources();
        Need(image.Revision == expected, "配置已变化，请重新选择");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        bool? Proxy(string file)
        {
            try
            {
                var path = Files.Child(home, file);
                return ApplyImpact.AppProxy(file, Files.Exists(path) ? LocalFile.Read(path, 4 * 1024 * 1024) : null);
            }
            catch (Exception e) when (e is not OutOfMemoryException) { return null; }
        }
        var store = new LocalStore(AppContext.BaseDirectory);
        var baseline = new SnapshotVault(store, OwnerOf(WindowsClient.DefaultRoot)).Default();
        var config = image.Effective;
        var bindings = ReadBindings();
        return new(ApplyImpact.FixedNode(config), config.Obj("tun")["enable"]?.GetValue<bool>(),
            Proxy(".gitconfig"), Proxy(".npmrc"), TimeZoneInfo.Local.Id, baseline, expected, DateTimeOffset.UtcNow, bindings);
    }
    public static SourceChoices Choices()
    {
        var image = ReadSources();
        string root = new LocalStore(AppContext.BaseDirectory).Root;
        var saved = new List<SavedSelection>();
        if (Files.Exists(Files.Child(root, "plan.json")))
        {
            var origins = new ImportSources(root);
            foreach (var link in ProfileRegistry.Load(root, new()).Links)
            {
                if (!image.Linked(link)) continue;
                GistLink? origin = null;
                if (link.Choice.Imported != null)
                {
                    try { origin = origins.Saved(link.Uid); }
                    catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException) { }
                }
                saved.Add(new(link.Uid, link.Choice, origin));
            }
        }
        return new(image.Sources(listing: true), image.Revision, saved.ToArray());
    }
    public static ClientImage ReadSources()
    {
        Need(HostProtocol.Live);
        return new ClientImage(WindowsClient.ReadFiles(WindowsClient.DefaultRoot));
    }
    public static IReadOnlyList<SnapshotInfo> Snapshots()
    {
        Need(HostProtocol.Live);
        var store = new LocalStore(AppContext.BaseDirectory);
        using var held = Lock(store.Root);
        return new SnapshotVault(store, OwnerOf(WindowsClient.DefaultRoot)).List();
    }
    public static void DeleteSnapshot(string id, string confirmation)
    {
        Need(HostProtocol.Live);
        var store = new LocalStore(AppContext.BaseDirectory);
        using var held = Lock(store.Root);
        new SnapshotVault(store, OwnerOf(WindowsClient.DefaultRoot)).Delete(id, confirmation);
    }
    sealed class ReadOnlyRestoreTarget(string root) : IRestoreTarget
    {
        public IReadOnlyDictionary<string, byte[]> ReadClient() => WindowsClient.ReadFiles(root);
        public bool Perform(Step step, Verified point, string? name, byte[]? payload) => throw new NotSupportedException();
        public bool ValidateRoute(string node) => throw new NotSupportedException();
    }
    public static string ReviewRestore(string snapshot)
    {
        Need(HostProtocol.Live);
        var store = new LocalStore(AppContext.BaseDirectory);
        string clientRoot = WindowsClient.DefaultRoot;
        var owner = OwnerOf(clientRoot);
        var pending = Files.Child(store.Root, "restore-pending.json");
        var vault = new SnapshotVault(store, owner);
        if (Files.Exists(pending))
        {
            var state = Files.Read(pending);
            Need(state.Str("snapshot") == vault.DirectoryOf(snapshot));
            return state.Str("checkpoint");
        }
        return vault.Inspect(snapshot, new ReadOnlyRestoreTarget(clientRoot)).Approval;
    }

    public static async Task<int> Run(HostMessage msg, Func<Task> ready,
        Func<HostMode, Guid, CancellationToken, Task<Identity>> launch, Func<Task<bool>> stopParent)
    {
        Need(HostProtocol.Live && msg.Mode is not (HostMode.Check or HostMode.Update));
        var store = new LocalStore(AppContext.BaseDirectory);
        string root = store.Root;
        var owner = OwnerOf(WindowsClient.DefaultRoot);
        using var user = WindowsIdentity.GetCurrent();
        Need(msg.NeedsAdmin() == new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator));
        var settings = new TaskSettings(root, owner.Sid, Environment.ProcessPath!, new WindowsTasks());
        if (msg.Mode == HostMode.Scheduled)
        {
            var wanted = Schedule.Load(root);
            if (wanted.Mode != "scheduled" || !settings.Matches(wanted)) return 2;
        }
        if (msg.Mode is HostMode.Operation or HostMode.Bypass or HostMode.BypassCleanup or HostMode.Schedule) await ready();
        if (msg.Action?.Action == Operation.RecoverSettings)
        {
            using var locked = Lock(root);
            var taskId = Guid.ParseExact(msg.Action.Target!, "N");
            var journal = new Journal(root);
            journal.BeforeSettingsRecovery(taskId);
            settings.Recover(taskId);
            return 0;
        }
        if (msg.Mode == HostMode.Schedule)
        {
            using var held = Lock(root);
            if (msg.Schedule!.Checked().Mode == "manual") settings.Disable();
            else settings.Save(msg.Schedule);
            return 0;
        }
        if (msg.Mode == HostMode.Scheduled)
        {
            EnvironmentView schedView;
            Downloads schedHttp;
            WindowsRuleFiles schedClient;
            Sync schedSync;
            try
            {
                schedView = Client();
                Need(schedView.Running && schedView.Admin == msg.NeedsAdmin());
                string schedRegion = Files.Read(Files.Child(root, "plan.json")).Str("region");
                int? schedLoopback = null;
                var current = new ClientImage(new WindowsClient(schedView.Root, store, schedView.Core).Read());
                if (current.Effective["mixed-port"] is System.Text.Json.Nodes.JsonValue portValue &&
                    portValue.TryGetValue<int>(out var portNum) && portNum is > 0 and <= 65535)
                    schedLoopback = portNum;
                schedHttp = new Downloads(schedLoopback);
                var schedTarget = new WindowsTarget(store, schedView, schedRegion, (_, _) => throw new InvalidOperationException(),
                    _ => throw new InvalidOperationException());
                schedClient = new WindowsRuleFiles(schedTarget, () => ProfileRegistry.Load(root, new()));
                var schedFiles = new RuleFiles(root, schedClient);
                DeviceSource SchedCurrent() => Device(schedView.Root, schedFiles);
                schedSync = new Sync(root, new Remote(new AutoGistApi(Tool(@"GitHub CLI\gh.exe"), () => new TokenVault(root).RecallOrNull(), ReadMixedPort)), SchedCurrent);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                MaintenanceWorker.RecordScheduledFailure(root, "定时规则更新 · 前置检查失败（请确认 Clash 服务已运行且已完成一键配置）", 1, Diagnostics.JobFailure.Validation);
                return 1;
            }
            FileStream held;
            try { held = Lock(root); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                MaintenanceWorker.RecordScheduledFailure(root, "定时规则更新 · 无法获取任务锁，请检查正在执行的任务或目录权限", 8, Diagnostics.JobFailure.File);
                return 8;
            }
            using (held) return await new MaintenanceWorker(root, settings, schedClient, schedHttp, schedSync).Scheduled(default);
        }
        var view = Client();
        Need(view.Running && view.Admin == msg.NeedsAdmin());
        if (msg.Mode == HostMode.Bypass)
        {
            var saved = await ManagedTarget(store, view).Bypass(() => new()).Save(msg.SourceRevision!, msg.Groups!);
            return saved.Cleanup is { Complete: false } ? 14 : 0;
        }
        if (msg.Mode == HostMode.BypassCleanup)
        {
            var report = await ManagedTarget(store, view).Bypass(() => new()).RetryCleanup(msg.SourceRevision!);
            return report.Complete ? 0 : 14;
        }
        var plan = Files.Child(root, "plan.json");
        bool usePlan = msg.Action?.Action is Operation.Reconfigure or Operation.Supplement or Operation.Verify or Operation.Audit or Operation.UpdateRules;
        string region = usePlan ? Files.Read(plan).Str("region") : "SG";
        int? loopback = null;
        if (msg.Action?.Action is Operation.Apply or Operation.UpdateRules)
        {
            var current = new ClientImage(new WindowsClient(view.Root, store, view.Core).Read());
            if (current.Effective["mixed-port"] is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<int>(out var port) && port is > 0 and <= 65535)
                loopback = port;
        }
        var http = new Downloads(loopback);
        var args = new OperationInputs(Approval: msg.Approval);
        if (msg.Action?.Action == Operation.Apply)
        {
            var image = new ClientImage(new WindowsClient(view.Root, store, view.Core).Read());
            msg.CheckRevision(image.Revision);
            var uid = Files.Leaf(msg.Uid!);
            using var reservation = Lock(root);
            new Journal(root).Available();
            var probe = new Request(msg.Choice!, image.Sources(msg.Choice!), new([], [], [], []), image.Effective, image.Previous(uid));
            _ = Topology.Resolve(probe);
            _ = LanCache.Read(view.Root, probe);
            Bundle rules;
            try { rules = await Bundle.Fetch(http.Rules, default); }
            catch (InvalidDataException) { return 15; }
            var request = probe with { Rules = rules.Lists };
            region = Topology.Resolve(request).RegionHint;
            args = new(request, uid, Origins: rules.Sources);
        }
        var target = new WindowsTarget(store, view, region, (_, _) => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException());
        var client = new WindowsRuleFiles(target, () => ProfileRegistry.Load(root, new()));
        var files = new RuleFiles(root, client);
        ProfileInput Active()
        {
            var inventory = files.Capture();
            return inventory.Profiles.Single(p => p.Id == inventory.Active);
        }
        DeviceSource Current() => Device(view.Root, files);
        var sync = new Sync(root, new Remote(new AutoGistApi(Tool(@"GitHub CLI\gh.exe"), () => new TokenVault(root).RecallOrNull(), ReadMixedPort)), Current);
        var vault = new Lazy<SnapshotVault>(() => new(store, owner));
        var restore = Restore(store, view, settings);
        var rescue = new Rescue(target, restore, vault);
        if (msg.Mode is HostMode.Firewall or HostMode.Reconfigure)
        {
            var token = msg.Token!.Value;
            var outer = Files.Child(root, "guard-active.json");
            var guard = Files.Read(outer);
            var watcher = vault.Value;
            string path = outer;
            if (guard.Str("token") != token.ToString("N"))
            {
                Need(msg.Mode == HostMode.Firewall && guard.Str("kind") == "Reconfigure");
                watcher = watcher.ObserveNested(Guid.ParseExact(guard.Str("token"), "N"));
                path = Files.Child(root, "nested-firewall.json");
                guard = Files.Read(path);
            }
            Need(guard.Str("kind") == msg.Mode.ToString() && guard.Str("token") == token.ToString("N") &&
                guard["Pid"]!.GetValue<int>() == msg.Parent.Pid && guard["Birth"]!.GetValue<long>() == msg.Parent.Birth &&
                guard.Str("phase") == "preparing" && msg.Parent.Alive());
            await ready();
            static bool Transient(IOException ex) => (ex.HResult & 0xFFFF) is 32 or 33;
            while (msg.Parent.Alive())
            {
                await Task.Delay(100);
                try
                {
                    if (!Files.Exists(path)) return 0;
                    guard = Files.Read(path);
                }
                catch (FileNotFoundException)
                {
                    if (!Files.Exists(path)) return 0;
                    continue;
                }
                catch (IOException ex) when (Transient(ex)) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                if (guard.Str("token") != token.ToString("N")) return 0;
                if (guard.Str("phase") is not ("preparing" or "armed")) break;
                if (!SnapshotVault.Expired(guard, Environment.TickCount64)) continue;
                Need(await stopParent());
                break;
            }
            if (msg.Mode == HostMode.Reconfigure)
            {
                var nested = Files.Child(root, "nested-firewall.json");
                if (!SpinWait.SpinUntil(() =>
                {
                    try
                    {
                        if (!Files.Exists(nested)) return true;
                        return Files.Read(nested).Str("phase") == "failed";
                    }
                    catch (FileNotFoundException) { return !Files.Exists(nested); }
                    catch (IOException ex) when (Transient(ex)) { return false; }
                    catch (UnauthorizedAccessException) { return false; }
                }, TimeSpan.FromSeconds(145))) return 8;
            }
            return await watcher.Watch(token, rescue) == Verdict.RetryRequired ? 8 : 0;
        }
        Request? selected = null;
        if (msg.Action?.Action == Operation.Reconfigure)
        {
            var active = Active();
            selected = active.Request;
            var saved = Files.Read(plan);
            var selectedOrigins = active.Previous.Sources.Length > 0 ? active.Previous.Sources : null;
            args = new(Reconfigure: new(vault.Value.Default()!, saved.Str("node"), active.Id, region, saved.Str("configuration_id")), Origins: selectedOrigins);
        }
        var ports = new WorkerDependencies(
            async (id, ct) => Need((await launch(HostMode.Firewall, id, ct)).Alive()),
            fault => launch(HostMode.Drill, fault.Id, default).GetAwaiter().GetResult(),
            async (id, ct) => (await launch(HostMode.Reconfigure, id, ct)).Alive(),
            id =>
            {
                var guard = Files.Read(Files.Child(root, "guard-active.json"));
                var current = Identity.Current();
                Need(guard.Str("token") == id.ToString("N") && guard["Pid"]!.GetValue<int>() == current.Pid &&
                    guard["Birth"]!.GetValue<long>() == current.Birth);
                return Task.CompletedTask; // Stages run inside this worker. Reconfigure waits for the active task.
            }, rescue, _ => selected!, Restart, () => new(), http, sync,
            Optional(@"Git\cmd\git.exe"), Optional(@"nodejs\node.exe"), Optional(@"nodejs\node_modules\npm\bin\npm-cli.js"));
        var operations = new WindowsOperations(store, owner, view, region, ports);
        if (msg.Mode == HostMode.Drill)
        {
            var id = msg.Token!.Value;
            var request = new ActionRequest(Operation.RecoverDrill, "RECOVER-DRILL", id.ToString("N"));
            await operations.Execute(request, new(), default, async drill =>
            {
                await ready();
                var who = Files.Child(root, "tun-drills/" + id.ToString("N") + "/watch-owner.json");
                Need(SpinWait.SpinUntil(() => Files.Exists(who), TimeSpan.FromSeconds(10)) &&
                    Files.Read(who).Deserialize<Identity>() == Identity.Current());
                return await drill.Supervise(id, msg.Parent.Alive, stopParent, TimeProvider.System);
            });
            return 0;
        }
        OperationResult result;
        try { result = await operations.Execute(msg.Action!, args, default); }
        catch (InvalidDataException ex) when (msg.Action!.Action == Operation.UpdateRules && RuleDownload.IsError(ex)) { return 15; }
        catch (InvalidDataException ex) when (msg.Action!.Action == Operation.UpdateRules &&
            ex.Message is "私有域或 LAN 发生变化" or "新增过宽覆盖，禁止发布" or "来源记录不足，停止发布") { return 18; }
        catch (InvalidDataException ex) when (msg.Action!.Action == Operation.UpdateRules &&
            ex.Message is "订阅、脚本或缓存已变化，请重新检查" or "审核已失效") { return 19; }
        catch (InvalidDataException ex) when (msg.Action!.Action == Operation.UpdateRules &&
            ex.Message == "保护策略变化，需重新配置") { return 20; }
        if (result.Publication is { } publication)
        {
            if (publication.NeedsRecovery) return publication.Committed ? 12 : 11;
            if (publication.FirewallOnly) return 10;
            if (publication.Committed && !publication.ClientRestored) return 13;
        }
        if (msg.Action!.Action == Operation.UpdateRules && result.Reference != null) return 9;
        if (msg.Action!.Action == Operation.UpdateRules && result.Skipped) return 21;
        if (msg.Action!.Action == Operation.Audit && !result.Completed) return 16;
        if (msg.Action!.Action == Operation.Verify && !result.Completed) return 17;
        return !result.Completed ? 1 : result.Accepted == false ? 4 : result.Synced == false ? 6 : 0;
    }
    static FileStream Lock(string root) => new(Files.Child(root, "worker.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    sealed class Rescue(WindowsTarget client, WindowsRestore restore, Lazy<SnapshotVault> vault) : IRescue
    {
        public bool Run(RescueAction action, Verified original, TimeSpan limit)
        {
            try
            {
                switch (action)
                {
                    case RescueAction.FirewallOnly:
                    case RescueAction.EmergencyFirewall: return client.Run(RescueAction.FirewallOnly, original, limit);
                    case RescueAction.Restore:
                        using (var timer = new CancellationTokenSource(limit))
                        using (restore.UseCancellation(timer.Token))
                            return vault.Value.RescueOriginal(original, restore);
                    case RescueAction.RestartCurrent:
                        if (!CoreService.Running) CoreService.Change(true, limit);
                        return restore.ReloadCurrent(limit);
                    case RescueAction.ConfirmBasicConnectivity:
                        var observed = client.Observe();
                        if (!observed.Running || !observed.Core.Process.Alive()) return false;
                        using (var timer = new CancellationTokenSource(limit))
                        {
                            var probes = new WindowsProbes(() => throw new InvalidOperationException(), () => true,
                                AppContext.BaseDirectory, null, null, null, timer.Token);
                            return ProbeRequests.RecoveryReady(host => probes.Http(host));
                        }
                    default: return false;
                }
            }
            catch { return false; }
        }
    }
}
