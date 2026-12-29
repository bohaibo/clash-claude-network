using NetworkManager.Core;
using NetworkManager.Core.Integration;
using NetworkManager.Core.Configuration;
using System.Text;
using System.Text.Json.Nodes;

internal static class IntegrationChecks
{
    sealed class Duplex(string response) : MemoryStream(Encoding.UTF8.GetBytes(response))
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken stop = default) => ValueTask.CompletedTask;
    }
    sealed class MockPipe(params string[] responses) : IChannel
    {
        public int Opens;
        public Task<Stream> Connect(CancellationToken stop) => Task.FromResult<Stream>(new Duplex(responses[Opens++]));
    }
    sealed class BlockedPipe : IChannel
    {
        public Task<Stream> Connect(CancellationToken stop) => new TaskCompletionSource<Stream>().Task;
    }
    sealed class Registry : IPolicies
    {
        readonly Dictionary<string, Dictionary<string, JsonObject>> keys = new();
        public int FailAt, Calls;
        public Dictionary<string, JsonObject> Read(string path)
        {
            if (!keys.TryGetValue(path, out var values)) keys[path] = values = new();
            return values;
        }
        public void Set(string path, string name, JsonObject value)
        {
            if (++Calls == FailAt) throw new IOException();
            if (value["exists"]!.GetValue<bool>()) Read(path)[name] = value; else Read(path).Remove(name);
        }
        public bool Empty => keys.Values.All(x => x.Count == 0);
    }
    public static async Task Run()
    {
        var store = new LocalStore(Path.GetFullPath(Path.Combine(".local", "tests", Guid.NewGuid().ToString("N"))));
        int count = 0;
        string requestId = Guid.NewGuid().ToString("N");
        ActionRequest[] contracts = [new(Operation.Apply,"APPLY"),new(Operation.Supplement,"SUPPLEMENT"),
            new(Operation.Audit,"AUDIT"),new(Operation.Snapshot,"SNAPSHOT"),new(Operation.Reconfigure,"RECONFIGURE"),
            new(Operation.Restore,"manual-1","manual-1"),new(Operation.RecoverDrill,"RECOVER-DRILL",requestId),
            new(Operation.UpdateRules,"UPDATE"),new(Operation.RecoverRules,"RECOVER-RULES",requestId),
            new(Operation.Verify,"VERIFY"),new(Operation.RecoverSettings,requestId,requestId)];
        Test(contracts.Select(c => c.Action).Distinct().Count() == Enum.GetValues<Operation>().Length, "B01 all contracts");
        var profiles = new Dictionary<string, bool?>();
        foreach (var members in new string[][] { ["demo-sg"], ["DIRECT"], ["a", "b"], [] })
        {
            var group = new JsonObject { ["name"] = NetworkManager.Core.Recovery.ClientMerge.Group, ["proxies"] = System.Text.Json.JsonSerializer.SerializeToNode(members) };
            var config = new JsonObject { ["proxy-groups"] = new JsonArray(group) };
            Test(ApplyImpact.FixedNode(config) == (members.Length == 1 && members[0] == "demo-sg" ? "demo-sg" : null), "V1-0576 exact pinned group");
            group["name"] = "other";
            Test(ApplyImpact.FixedNode(config) == null, "V1-0576 ignore other groups");
        }
        Test(ApplyImpact.AppProxy(".npmrc", null) == false && ApplyImpact.AppProxy(".npmrc", Encoding.UTF8.GetBytes("https-proxy=https://fixture.invalid")) == true, "V1-0579 detect proxy without returning value");
        Test(ConfigurationReview.Firewall(profiles) == "未能确认", "D01 empty firewall inventory");
        profiles["Domain"] = profiles["Private"] = profiles["Public"] = true;
        Test(ConfigurationReview.Firewall(profiles) == "开启", "D01 all three profiles");
        profiles["Domain"] = false;
        Test(ConfigurationReview.Firewall(profiles) == "部分开启", "D01 mixed firewall");
        profiles["Domain"] = null;
        Test(ConfigurationReview.Firewall(profiles) == "未能确认", "D01 inaccessible profile");
        var redacted = ConfigurationReview.Proxy("读取失败（未验证）", "未设置", "fixture.invalid");
        Test(redacted == ("未能确认", "已设置"), "D01 unreadable proxy with PAC");
        Test(!redacted.ToString().Contains("fixture"), "D01 proxy value hidden");
        Test(ConfigurationReview.Proxy("1", "https://fixture:secret@host.invalid", "未设置") == ("开启", "已设置") &&
            ConfigurationReview.Proxy("0", null, null) == ("关闭", "未能确认"), "V1-0579 hidden proxy and missing entries");
        var self = NetworkManager.Core.Recovery.Identity.Current();
        var handshake = new HostMessage(HostMode.Check, self);
        Test(HostProtocol.Authorize(handshake, self, false, false), "B02 same session handshake");
        Test(!HostProtocol.Authorize(handshake, self with { Birth = self.Birth + 1 }, false, false), "B02 reused parent PID");
        Test(!HostProtocol.Authorize(handshake, self, true, true), "B02 elevated handshake refused");
        Test(HostProtocol.Background(["--scheduled-rules"]) == "rules" && HostProtocol.Background(["--scheduled-rules", "extra"]) == null, "L04 strict background entry");
        Test(HostProtocol.Background(["--silent-update"]) == "software" && HostProtocol.Background(["--silent-update", "x"]) == null, "Q04 strict update entry");
        foreach (var mode in new[] { HostMode.Firewall, HostMode.Drill, HostMode.Reconfigure })
        {
            var watch = new HostMessage(mode, self, Token: Guid.NewGuid());
            Test(HostProtocol.RolesMatch(watch, self, true, true) && !HostProtocol.RolesMatch(watch, self, false, true)
                && !HostProtocol.RolesMatch(watch, self, true, false), "G08 watcher requires both administrator identities " + mode);
            Test(watch.NeedsAdmin() && HostProtocol.Authorize(watch, self, true, true) == HostProtocol.Live, "G08 build mode watcher gate " + mode);
            Reject(() => (watch with { Token = Guid.Empty }).NeedsAdmin(), "G08 invalid token " + mode);
            Reject(() => (watch with { Action = contracts[0] }).NeedsAdmin(), "G08 mixed request " + mode);
        }
        foreach (var c in contracts)
        {
            var role = c.Validate();
            Reject(() => (c with { Confirmation = "" }).Validate(), "V1-0459 missing authorization " + c.Action);
            var packet = new HostMessage(HostMode.Operation, self, c, c.Action == Operation.Apply ? Samples.Input(0).Choice : null,
                c.Action == Operation.Apply ? "sample" : null, c.Action == Operation.Restore ? new string('a', 64) : null,
                SourceRevision: c.Action == Operation.Apply ? new string('b', 64) : null);
            if (c.Action == Operation.Apply)
            {
                Reject(() => (packet with { SourceRevision = null }).NeedsAdmin(), "B01 missing selection revision");
                Reject(() => packet.CheckRevision(new string('c', 64)), "B01 changed subscription after review");
                packet.CheckRevision(new string('b', 64));
            }
            var rawPacket = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(packet);
            var copied = HostProtocol.Decode(rawPacket);
            var jsonPacket = Encoding.UTF8.GetString(rawPacket);
            Reject(() => HostProtocol.Decode(Encoding.UTF8.GetBytes("{\"Mode\":0," + jsonPacket[1..])), "V1-0459 ambiguous message " + c.Action);
            Reject(() => HostProtocol.Decode(Encoding.UTF8.GetBytes("{\"url\":\"https://example.invalid\"," + jsonPacket[1..])), "V1-0262 no external management URL");
            Test(HostProtocol.RolesMatch(copied, self, false, packet.NeedsAdmin()) &&
                !HostProtocol.RolesMatch(copied, self, false, !packet.NeedsAdmin()) && !HostProtocol.RolesMatch(copied, self, true, packet.NeedsAdmin()),
                "B02 IPC roles " + c.Action);
            Test(packet.NeedsAdmin() == (role == WorkerRole.Administrator) && HostProtocol.Authorize(packet, self, false, packet.NeedsAdmin()) == HostProtocol.Live, "B02 broker build mode " + c.Action);
            Test(!HostProtocol.RolesMatch(packet, self with { Birth = self.Birth + 1 }, false, packet.NeedsAdmin()), "V1-0460 cross-process identity " + c.Action);
            Test(!HostProtocol.RolesMatch(packet, self with { Pid = self.Pid + 1 }, false, packet.NeedsAdmin()), "V1-0446 unknown peer " + c.Action);
            Reject(() => (packet with { Token = Guid.NewGuid() }).NeedsAdmin(), "B01 mixed watch " + c.Action);
            Test(role == WorkerRole.Administrator, "B02 " + c.Action);
            Reject(() => (c with { Confirmation = "invalid" }).Validate(), "B01 confirmation " + c.Action);
            Reject(() => (c with { Target = "../bad" }).Validate(), "B01 invalid target " + c.Action);
        }
        var bypassMsg = new HostMessage(HostMode.Bypass, self, SourceRevision: new string('a', 64), Groups: []);
        Test(bypassMsg.NeedsAdmin() && HostProtocol.Authorize(bypassMsg, self, false, true) == HostProtocol.Live &&
            !HostProtocol.RolesMatch(bypassMsg, self, false, false), "B02 bypass requires admin");
        var decodedBypass = HostProtocol.Decode(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(bypassMsg));
        Test(decodedBypass.Mode == HostMode.Bypass && decodedBypass.Groups is { Length: 0 }, "B02 bypass roundtrip");
        Reject(() => (bypassMsg with { SourceRevision = null }).NeedsAdmin(), "B02 bypass requires revision");
        Reject(() => new HostMessage(HostMode.Check, self, Groups: []).NeedsAdmin(), "B02 groups rejected on non-bypass");
        var bypassCleanMsg = new HostMessage(HostMode.BypassCleanup, self, SourceRevision: new string('b', 64));
        Test(bypassCleanMsg.NeedsAdmin() && HostProtocol.Authorize(bypassCleanMsg, self, false, true) == HostProtocol.Live &&
            !HostProtocol.RolesMatch(bypassCleanMsg, self, false, false), "B02 bypass cleanup requires admin");
        var decodedClean = HostProtocol.Decode(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(bypassCleanMsg));
        Test(decodedClean.Mode == HostMode.BypassCleanup && decodedClean.SourceRevision == new string('b', 64), "B02 bypass cleanup roundtrip");
        Reject(() => (bypassCleanMsg with { Groups = [] }).NeedsAdmin(), "B02 bypass cleanup rejects groups");
        Reject(() => (bypassCleanMsg with { SourceRevision = null }).NeedsAdmin(), "B02 bypass cleanup requires revision");
        var schedMsg = new HostMessage(HostMode.Schedule, self, Schedule: new NetworkManager.Core.Maintenance.Schedule("scheduled", "04:30", 7));
        Test(schedMsg.NeedsAdmin() && HostProtocol.Authorize(schedMsg, self, false, true) == HostProtocol.Live &&
            !HostProtocol.RolesMatch(schedMsg, self, false, false), "B02 schedule requires admin");
        var decodedSched = HostProtocol.Decode(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(schedMsg));
        Test(decodedSched.Mode == HostMode.Schedule && decodedSched.Schedule is { Mode: "scheduled", Time: "04:30", Days: 7 }, "B02 schedule roundtrip");
        Reject(() => (schedMsg with { Schedule = new NetworkManager.Core.Maintenance.Schedule("bad") }).NeedsAdmin(), "B02 schedule rejects invalid");
        var scheduledMsg = new HostMessage(HostMode.Scheduled, self);
        Test(scheduledMsg.NeedsAdmin() && !HostProtocol.Authorize(scheduledMsg, self, false, true), "B02 scheduled requires admin and blocks IPC");
        Reject(() => new ActionRequest((Operation)99, "").Validate(), "B01 invalid action");
        Reject(() => HostProtocol.Decode("{}"u8), "V1-0462 missing host identity");
        Reject(() => HostProtocol.Decode("null"u8), "V1-0458 no anonymous session");
        Reject(() => HostProtocol.Decode(new byte[1024 * 1024 + 1]), "B02 oversized packet");
        foreach (var incomplete in new[] { "{\"Mode\":6}", "{\"Mode\":6,\"Parent\":{}}" })
            Reject(() => HostProtocol.Decode(Encoding.UTF8.GetBytes(incomplete)), "V1-0446 missing parent identity");
        foreach (string value in new[] { "--browser", "--open-browser", "--open-url", "https://example.invalid", "../outside" })
            Test(HostProtocol.Background([value]) == null && Gate.MenuResponse(value).Contains("无效"), "V1-0263 reject retired commands");
        foreach (string path in new[] { "../outside", "..\\escape", "C:\\outside", "file:///outside" })
        {
            Reject(() => new ActionRequest(Operation.RecoverRules, "RECOVER-RULES", path).Validate(), "V1-0505 path-like recovery token");
            Reject(() => new ActionRequest(Operation.Restore, path, path).Validate(), "V1-0461 reject external path");
        }
        Reject(() => new ActionRequest(Operation.UpdateRules, "UPDATE-LARGE-DELTA", Review: requestId).Validate(), "K07 short id");
        Test(new ActionRequest(Operation.UpdateRules, "UPDATE-LARGE-DELTA", Review: requestId + requestId).Validate() == WorkerRole.Administrator, "K07 review role");
        void Test(bool ok, string name)
        {
            if (!ok) throw new InvalidOperationException(name);
            Console.WriteLine("PASS " + name);
            count++;
        }
        void Reject(Action action, string name)
        {
            try { action(); } catch (InvalidDataException) { Test(true, name); return; }
            throw new InvalidOperationException(name);
        }
        foreach (var kind in new[] { 1, 64, 65 })
        {
            var query = ProbeRequests.Dns("cloudflare.com", kind, 0xabcd);
            Test(Convert.ToHexString(query) == "ABCD010000010000000000000A636C6F7564666C61726503636F6D0000" + kind.ToString("X2") + "0001", "O03 DNS request " + kind);
        }
        Test(ProbeRequests.WebAddress("ipinfo.io", "11.22.33.44").AbsolutePath == "/11.22.33.44/json", "O05 pinned lookup");
        Test(ProbeRequests.WebAddress("2606:4700:4700::1111", null).AbsolutePath == "/cdn-cgi/trace", "O03 IPv6 endpoint");
        Reject(() => ProbeRequests.WebAddress("ipinfo.io", "127.0.0.1"), "O12 reject private lookup");
        Reject(() => ProbeRequests.WebAddress("not-approved.invalid", null), "O12 fixed endpoints only");
        Reject(() => ProbeRequests.Dns("claude.ai", 1, 1), "O12 reject restricted DNS before transport");
        Reject(() => ProbeRequests.Binding(new byte[13]), "O11 invalid transaction");
        Test(Convert.ToHexString(ProbeRequests.Binding(new byte[12])) == "000100002112A442" + new string('0', 24), "O11 binding request");
        var routes = ProbeRequests.Routes(JsonNode.Parse("""
            {"connections":[{"metadata":{"network":"udp","sourcePort":3000,"destinationPort":"3478","destinationIP":"11.22.33.44","host":"server.invalid"},"chains":["one","two"]}]}
            """)!.AsObject());
        Test(routes.Single() is { SourcePort: 3000, DestinationPort: 3478, Chain.Length: 2 }, "O05 route port handling");
        var mock = new MockPipe("HTTP/1.1 204 No Content\r\n\r\n");
        var local = new Controller(mock, "fixture");
        Reject(() => local.Send(Call.DisableTun, default, "other").GetAwaiter().GetResult(), "O07 no custom patch");
        Test(await local.Send(Call.DisableTun, default) == null && mock.Opens == 1, "O07 single pipe mutation");
        for (int mode = 0; mode < Samples.Labels.Length; mode++)
        {
            var candidate = Compiler.Generate(Samples.Input(mode));
            var plan = NetworkManager.Core.Diagnostics.TestPlan.From(candidate);
            Test(plan.Node == candidate.Profile.Node && (plan.StaticIp != null) == (mode % 6 >= 3), "O01 registered plan " + mode);
        }
        Test(await Rehearsal.RecoverSettings(store), "B01 B02 B03 L03 resume exact task after restart");
        foreach (var fault in Enum.GetValues<Scenario>())
        {
            Simulation trial;
            try { trial = await Rehearsal.Run(store, fault); }
            catch (InvalidDataException) when (fault is Scenario.DisabledService or Scenario.CoreRejected or Scenario.MissingGeo)
            { Test(true, "preflight " + fault); continue; }
            var result = trial.Result;
            Test(trial.BaselineKept && trial.HasStamp == result.Committed, "baseline " + fault);
            Test(fault switch
            {
                Scenario.Normal => result.Committed && result.ClientRestored && trial.HasJournal && trial.Steps.Contains("补充")
                    && trial.Steps.Contains("手动快照") && trial.Steps.Contains("手动快照、分组发布与连通性复核") && trial.Steps.Contains("样例六阶段通过") && result.Accepted == null && result.FilesChanged == 6,
                Scenario.Reconfigure => result.Committed && trial.Steps.Contains("恢复原始配置后重新应用") && !trial.Steps.Contains("验收请求"),
                Scenario.NewProcess => !trial.HasJournal && trial.FilesRestored && !result.Committed,
                Scenario.ChangedSubscription => !trial.HasJournal && !trial.FilesRestored && !result.Committed,
                Scenario.InterruptedWrite => trial.HasJournal && trial.FilesRestored && !result.Committed && !result.NeedsRecovery && !result.FirewallOnly,
                Scenario.RestartFailed => !result.ClientRestored && !result.Committed && trial.FilesRestored,
                Scenario.FirewallFailure or Scenario.OldRules => result.FirewallOnly && !result.Committed && result.NeedsRecovery && trial.FilesRestored,
                Scenario.GuardFailure => !trial.HasJournal && !result.Committed && trial.FilesRestored && !trial.Steps.Contains("仅撤销防火墙"),
                Scenario.FailedRollback => !result.Committed && !result.FirewallOnly && result.NeedsRecovery,
                Scenario.AcceptanceFailed => result.Committed && trial.Steps.Contains("样例验收未通过") && result.Accepted == false,
                _ => false
            }, "deployment " + fault);
        }
        static byte[] B(string s) => Encoding.UTF8.GetBytes(s);
        static async Task<string> Response(string data) => Encoding.UTF8.GetString(await Controller.Read(new MemoryStream(B(data)), default));
        const string ok = "HTTP/1.1 200 OK\r\n";
        const string chunk = ok + "Transfer-Encoding: chunked\r\n\r\n";
        Test(await Response("HTTP/1.1 204 No Content\r\n\r\n") == "", "204");
        Test(await Response("HTTP/1.1 100 Continue\r\n\r\n" + ok + "Content-Length: 2\r\n\r\n{}") == "{}", "interim");
        Test(await Response(chunk + "1;x=y\r\na\r\n2\r\nbc\r\n0\r\nX-End: yes\r\n\r\n") == "abc", "chunks");
        int n = 0;
        foreach (string data in new[]{"","HTTP/1.1 404 Error\r\n\r\n",chunk+"0\r\n",chunk+"0\r\nX: a\r\n",
            chunk+"2\r\nxyXX0\r\n\r\n",chunk+"-1\r\n",ok+"Content-Length: 4\r\n\r\nabc",
            ok+"Content-Length: -1\r\n\r\n",ok+"Content-Length: 0\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n",
            ok+"Content-Length: 1\r\nContent-Length: 2\r\n\r\nab",ok+"Content-Length: 40000000\r\n\r\n",
            "HTTP/1.1 204 No Content\r\nContent-Length: 4\r\n\r\n"})
        {
            try { await Response(data); throw new Exception("bad frame accepted"); }
            catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException) { Test(true, "refuse frame " + (++n)); }
        }
        Reject(() => Controller.UniquePipe(["verge-mihomo-1", "verge-mihomo-2"]), "ambiguous pipe");
        Reject(() => Controller.UniquePipe(["verge-mihomo-../x"]), "pipe name");
        using (var deadline = new CancellationTokenSource(100))
        {
            try
            {
                await new Controller(new BlockedPipe(), "fixture").Send(Call.Config, deadline.Token).WaitAsync(TimeSpan.FromSeconds(3));
                throw new InvalidOperationException();
            }
            catch (OperationCanceledException) { Test(deadline.IsCancellationRequested, "V1-0684 V1-0721 V1-0807 unresponsive controller deadline"); }
        }
        var channel = new MockPipe("", ok + "Content-Length: 2\r\n\r\n{}", "HTTP/1.1 204 No Content\r\n\r\n", "");
        var api = new Controller(channel, "fixture");
        Test(await api.Send(Call.Config, default) != null && channel.Opens == 2, "startup retry");
        Test(await api.Send(Call.Reload, default, "mode: rule") == null, "reload no content");
        Reject(() => api.Send(Call.Reload, default, "mode: rule").GetAwaiter().GetResult(), "no retry mutation");
        Reject(() => new Controller(channel, "a\r\nx: leak").Send(Call.Config, default).GetAwaiter().GetResult(), "invalid header");
        Test(channel.Opens == 4, "no extra request");
        var connections = new JsonArray();
        foreach (var host in new[] { "ok.test.invalid", "othertest.invalid", "example.invalid", "test.invalid" })
            connections.Add(new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["metadata"] = new JsonObject { ["host"] = host } });
        var message = new JsonObject { ["connections"] = connections }.ToJsonString();
        var cleanupChannel = new MockPipe(ok + "Content-Length: " + B(message).Length + "\r\n\r\n" + message,
            "HTTP/1.1 204 No Content\r\n\r\n", "HTTP/1.1 503 Error\r\n\r\n");
        var report = await Cleanup.Run(new Controller(cleanupChannel, ""), [], [new("g", [], ["+.test.invalid"], [])], _ => Task.FromResult(true), default);
        Test(report is { Closed: 1, Failed: 1, Complete: false, DnsFlushed: true } && cleanupChannel.Opens == 3, "limited cleanup");
        var rescueCalls = new List<string>();
        Test(ProbeRequests.RecoveryReady(host => { rescueCalls.Add(host); return new(NetworkManager.Core.Diagnostics.Wire.Connected, 0, 200); }) &&
            rescueCalls.SequenceEqual(["www.baidu.com"]), "V1-0671 first domestic response is enough");
        rescueCalls.Clear();
        Test(ProbeRequests.RecoveryReady(host =>
        {
            rescueCalls.Add(ProbeRequests.WebAddress(host, null).AbsoluteUri);
            return rescueCalls.Count switch { 1 => throw new TimeoutException(), 2 => new(NetworkManager.Core.Diagnostics.Wire.Error, 7), _ => new(NetworkManager.Core.Diagnostics.Wire.Connected, 0, 302) };
        }) && rescueCalls.SequenceEqual(["https://www.baidu.com/", "https://www.taobao.com/", "https://www.cloudflare.com/cdn-cgi/trace"]), "V1-0673 ordered recovery fallback");
        foreach (var bad in new[] { (7, 200), (0, 403), (0, 0) })
        {
            rescueCalls.Clear();
            Test(!ProbeRequests.RecoveryReady(host => { rescueCalls.Add(host); return new(NetworkManager.Core.Diagnostics.Wire.Connected, bad.Item1, bad.Item2); }) &&
                rescueCalls.Count == 3, "V1-0673 reject failed responses");
        }
        var peer = new ImageId(new(10, 42), @"C:\Fixture\verge-mihomo.exe", new('A', 64));
        Reject(() => EnvironmentView.Inspect(@"C:\Demo", [peer, peer with { Process = new(11, 43) }], ["verge-mihomo-1"], true, true), "duplicate image path");
        var noDesktop = EnvironmentView.Inspect(@"C:\Demo", [peer], ["verge-mihomo-1"], true, true);
        Test(noDesktop.Desktop == null, "V1-0257 no client allowed");
        var desktop = peer with { Path = @"C:\Demo\clash-verge.exe", Process = new(40, 50) };
        var active = noDesktop with { Desktop = desktop };
        active.RequireStable(noDesktop, true);
        Test(active.Desktop != null && noDesktop.Desktop == null, "V1-0254 exited client");
        Reject(() => active.RequireStable(active, true), "V1-0256 still running after wait");
        Reject(() => active.RequireStable(active with { Desktop = desktop with { Process = new(40, 60) } }, true), "V1-0255 PID reused after wait");
        var keys = new Registry();
        var policies = BrowserPolicy.Capture(keys, false);
        var extensions = BrowserPolicy.Capture(keys, true);
        BrowserPolicy.OfflinePackage(store);
        var bundleDir = Path.Combine(store.Root, "webrtc-addon", "1.0.0");
        var savedFiles = Directory.GetFiles(bundleDir).ToDictionary(x => x, x => (File.GetLastWriteTimeUtc(x), File.ReadAllBytes(x)));
        BrowserPolicy.OfflinePackage(store);
        Test(savedFiles.Count == 4 && savedFiles.All(x => File.GetLastWriteTimeUtc(x.Key) == x.Value.Item1 &&
            File.ReadAllBytes(x.Key).SequenceEqual(x.Value.Item2)), "V1-1216 exact bundle reuse");
        Test(File.Exists(Path.Combine(bundleDir, "block.js")), "bundle");
        var addon = JsonNode.Parse(File.ReadAllBytes(Path.Combine(bundleDir, "manifest.json")))!;
        Test(addon["update_url"] == null && addon["permissions"]!.ToJsonString() == "[\"privacy\"]" &&
            addon["content_scripts"]![0]!["all_frames"]!.GetValue<bool>() && addon["content_scripts"]![0]!["world"]!.ToString() == "MAIN", "V1-1218 offline manifest");
        keys.FailAt = 3;
        Reject(() => BrowserPolicy.Change(keys, policies, extensions, false), "V1-1223 core write failure");
        Test(keys.Empty, "V1-1223 no partial policy");
        keys.Calls = 0;
        keys.FailAt = 6;
        Reject(() => BrowserPolicy.Change(keys, policies, extensions, false), "slot failure");
        Test(keys.Empty, "policy compensation");
        Test(keys.Calls == 11, "V1-1228 extension failure compensation");
        BrowserPolicy.Change(keys, policies, extensions, false);
        string firefox = policies["entries"]![4]!["path"]!.ToString();
        var preferences = keys.Read(firefox)["Preferences"]!["value"]!;
        var json = JsonNode.Parse(preferences[0]!.ToString())!;
        Test(json["media.peerconnection.enabled"]!["Status"]!.ToString() == "locked", "preferences");
        json["other"] = true;
        preferences[0] = json.ToJsonString();
        BrowserPolicy.Change(keys, policies, extensions, true);
        Test(preferences != null && keys.Read(firefox)["Preferences"]["value"]![0]!.ToString() == "{\"other\":true}", "V1-1222 preserve later Firefox field");
        var badKeys = new Registry();
        badKeys.Read(firefox)["Preferences"] = new JsonObject { ["exists"] = true, ["kind"] = 1, ["value"] = "invalid" };
        Reject(() => BrowserPolicy.Change(badKeys, policies, extensions, false), "V1-1224 malformed Firefox value");
        Test(badKeys.Calls == 0, "V1-1224 no writes");
        var unrelated = policies.DeepClone().AsObject();
        unrelated["entries"]![0]!["name"] = "Unrelated";
        Reject(() => BrowserPolicy.Change(badKeys, unrelated, extensions, true), "invalid policy name");
        var roundtrip = new Registry();
        Reject(() => BrowserPolicy.Change(roundtrip, unrelated, extensions, true), "V1-1226 unrelated target");
        BrowserPolicy.Change(roundtrip, policies, extensions, false);
        Test(roundtrip.Calls == 7, "V1-1220 five policies and two extensions");
        var missingRoot = Path.Combine(store.Root, "missing-profiles");
        var layers = BrowserPolicy.Inspect(roundtrip, store, missingRoot, missingRoot);
        Test(layers.All(x => x.Configured && !x.RuntimeVerified), "V1-1232 runtime unverified");
        Test(!layers[0].Complete && !layers[1].Complete && layers[2].Complete, "V1-1240 extension required for Chromium");
        BrowserPolicy.Change(roundtrip, policies, extensions, true);
        Test(roundtrip.Empty, "V1-1220 clean restore");
        var slot = extensions["entries"]![0]!;
        var root = Path.Combine(store.Root, "mock-profiles");
        Test(BrowserPolicy.Installation(root, false, store) == "no_profiles", "V1-1234 missing profiles");
        var slotPath = slot["path"]!.ToString();
        var preexisting = roundtrip.Read(slotPath);
        preexisting["1"] = new JsonObject { ["exists"] = true, ["kind"] = 1, ["value"] = "other" };
        var free = BrowserPolicy.Capture(roundtrip, true);
        BrowserPolicy.Change(roundtrip, policies, free, false);
        Test(preexisting.Count == 2 && preexisting.ContainsKey("2"), "V1-1227 select unused slot");
        var installedValue = preexisting["2"].DeepClone();
        BrowserPolicy.Change(roundtrip, policies, free, true);
        Test(preexisting.Count == 1 && preexisting["1"]["value"]!.ToString() == "other", "V1-1227 preserve unrelated extension");
        preexisting["4"] = installedValue.AsObject();
        var existing = BrowserPolicy.Capture(roundtrip, true);
        BrowserPolicy.Change(roundtrip, policies, existing, false);
        BrowserPolicy.Change(roundtrip, policies, existing, true);
        Test(preexisting.Count == 2 && JsonNode.DeepEquals(preexisting["4"], installedValue), "V1-1230 prior extension retained");
        var directory = Directory.CreateDirectory(Path.Combine(root, "Default")).FullName;
        var identifier = slot["managed"]!.ToString().Split(';')[0];
        string preferencesFile = Path.Combine(directory, "Preferences");
        File.WriteAllText(preferencesFile, "{\"extensions\":{\"settings\":{\"" + identifier + "\":{\"state\":1}}}}");
        Test(BrowserPolicy.Installation(root, false, store) == "missing", "V1-1233 registration without manifest");
        var webKeys = new Registry();
        BrowserPolicy.Change(webKeys, policies, extensions, false);
        var chrome = BrowserPolicy.Inspect(webKeys, store, root, missingRoot)[0];
        Test(chrome.Requested && !chrome.Complete && chrome.Help.Contains("加载已解压的扩展"), "V1-1242 manual fallback");
        var badExtension = extensions.DeepClone().AsObject();
        badExtension["entries"]![0]!["path"] = "unrelated";
        Reject(() => BrowserPolicy.Change(webKeys, policies, badExtension, true), "V1-1231 reject unrelated extension path");
        var offline = extensions.DeepClone().AsObject();
        offline["version"] = 2;
        offline["read_only"] = true;
        Reject(() => BrowserPolicy.Change(webKeys, policies, offline, false), "V1-1238 offline record cannot write force list");
        Test(webKeys.Calls == 7, "V1-1238 no partial writes");
        var manifestFolder = Directory.CreateDirectory(Path.Combine(directory, "Extensions", identifier, "1.0")).FullName;
        File.WriteAllText(Path.Combine(manifestFolder, "manifest.json"), "{\"version\":\"1.0\"}");
        Test(BrowserPolicy.Installation(root, false, store) == "installed", "registration and manifest");
        chrome = BrowserPolicy.Inspect(webKeys, store, root, missingRoot)[0];
        Test(chrome.Complete && chrome.Help == "", "V1-1242 installed clears fallback");
        Test(!BrowserPolicy.Inspect(new Registry(), store, root, missingRoot)[0].Configured, "V1-1240 installation alone insufficient");
        BrowserPolicy.Change(webKeys, policies, offline, true);
        Test(webKeys.Read(slotPath).Count == 1 && webKeys.Read(firefox).Count == 0, "V1-1236 offline restore leaves force list untouched");
        var otherProfile = Directory.CreateDirectory(Path.Combine(root, "Profile 2")).FullName;
        File.WriteAllText(Path.Combine(otherProfile, "Preferences"), "{}");
        Test(BrowserPolicy.Installation(root, false, store) == "partial", "V1-1241 partial profile coverage");
        File.WriteAllText(preferencesFile, File.ReadAllText(preferencesFile).Replace(":1", ":0"));
        Test(BrowserPolicy.Installation(root, false, store) == "disabled", "registration disabled");
        File.WriteAllText(preferencesFile, "{");
        Test(BrowserPolicy.Installation(root, false, store) == "unknown", "registration unreadable");
        keys.Read(slot["path"]!.ToString())["1"] = new JsonObject { ["exists"] = true, ["kind"] = 1, ["value"] = "different" };
        int beforeConflict = keys.Calls;
        Reject(() => BrowserPolicy.Change(keys, policies, extensions, false), "slot conflict");
        Reject(() => BrowserPolicy.Change(keys, policies, extensions, true), "restore conflict");
        Test(keys.Calls == beforeConflict, "V1-1229 changed slot blocks both operations before writes");
        var localEntry = new JsonObject { ["state"] = 1, ["path"] = directory };
        var localRegistration = new JsonObject { ["extensions"] = new JsonObject { ["settings"] = new JsonObject { ["emjiefookpomoonibkiaighloejfambf"] = localEntry } } };
        File.WriteAllText(preferencesFile, localRegistration.ToJsonString());
        Test(BrowserPolicy.Installation(root, false, store) == "missing", "V1-1243 wrong local folder");
        localEntry["path"] = bundleDir;
        File.WriteAllText(preferencesFile, localRegistration.ToJsonString());
        Test(BrowserPolicy.Installation(root, false, store) == "partial", "V1-1243 verified local folder");
        var blockFile = Path.Combine(bundleDir, "block.js");
        File.SetAttributes(blockFile, FileAttributes.Normal);
        File.WriteAllText(blockFile, "changed");
        Reject(() => BrowserPolicy.OfflinePackage(store), "V1-1216 changed file rejected");
        Test(File.ReadAllText(blockFile) == "changed", "V1-1216 changed file preserved");
        Test(BrowserPolicy.Installation(root, false, store) == "missing", "V1-1243 changed local file");
        string Merge(string key, string now, string? saved = null) => Encoding.UTF8.GetString(ApplicationProxies.Merge(key, B(now), saved == null ? null : B(saved))!);
        Test(Merge(".npmrc", "proxy=old\nname=test\n", "https-proxy=saved\n") == "name=test\nhttps-proxy=saved\n", "npm");
        var git = Merge(".gitconfig", "[user]\nproxy=keep\n[http]\nproxy=old\n", "[http \"https://example.invalid\"]\nproxy=first\nproxy=second\n");
        Test(git.Contains("proxy=keep") && git.Contains("proxy=second") && git.Contains("proxy=first") && !git.Contains("old"), "git");
        Test(Merge(".docker/config.json", "{\"other\":1,\"proxies\":{}}") == "{\"other\":1}", "docker");
        Test(Merge(".npmrc", "proxy=old\nother=yes\n") == "other=yes\n" &&
            Merge(".gitconfig", "[user]\nname=after\n[http]\nproxy=old\n").Contains("name=after") &&
            Merge(".docker/config.json", "{\"auths\":{\"sample\":{}},\"proxies\":{}}").Contains("auths"), "V1-0512 keep later app settings without original");
        var damaged = B("{broken");
        try { ApplicationProxies.Merge(".docker/config.json", damaged, null); throw new InvalidOperationException(); }
        catch (Exception e) when (e is InvalidDataException or System.Text.Json.JsonException)
        { Test(Encoding.UTF8.GetString(damaged) == "{broken", "V1-0516 invalid Docker config left unchanged"); }
        Test(new Drift(true, true, false, false, false, false).Suggest() == Scope.Review, "scope review");
        Test(new Drift(false, true, false, false, false, false).Suggest() == Scope.RestoreFirst &&
            new Drift(false, false, false, false, false, false).Suggest() == Scope.Full, "V1-0275 no baseline is not no change");
        Test(new Drift(true, true, false, false, false, true).Suggest() == Scope.Supplement, "scope supplement");
        Test(new Drift(true, true, false, true, false, false).Suggest() == Scope.RestoreFirst, "scope selection");
        var sample = Samples.Input(0);
        var files = new Dictionary<string, byte[]>
        {
            ["config.yaml"] = B("{}"),
            ["verge.yaml"] = B("{}"),
            ["clash-verge.yaml"] = B(YamlCodec.Dump(sample.Effective)),
            ["profiles.yaml"] = B("current: a\nitems:\n- {uid: a, type: remote, name: A, file: a.yaml, option: {script: PortableClaude1}}\n- {uid: b, type: remote, name: B, file: b.yaml, option: {script: PortableClaude1}}\n- {uid: PortableClaude1, type: script, file: shared.js}"),
            ["profiles/a.yaml"] = B(YamlCodec.Dump(sample.Sources[0].Profile)),
            ["profiles/b.yaml"] = B(YamlCodec.Dump(sample.Sources[0].Profile)),
            ["profiles/shared.js"] = B(Compiler.Generate(sample).Wrapper)
        };
        var client = new ClientImage(files);
        var inline = YamlCodec.Subscription("x: {b: 2, <<: {a: 1, b: 1}}");
        Test(inline["x"]!["a"]!.GetValue<int>() == 1 && inline["x"]!["b"]!.GetValue<int>() == 2, "Subscription inline defaults preserve explicit values");
        Reject(() => YamlCodec.Load("x: {<<: {a: 1}}"), "Strict config rejects merge");
        Reject(() => YamlCodec.Subscription("x: &z {a: 1}\ny: {<<: *z}"), "Subscription rejects alias merge");
        Reject(() => YamlCodec.Subscription("x: {<<: {__proto__: 1}}"), "Subscription rejects unsafe defaults");
        var previewRoot = Path.Combine(store.Root, "preview-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(previewRoot, "profiles"));
        foreach (var entry in files) File.WriteAllBytes(Path.Combine(previewRoot, entry.Key), entry.Value);
        var previewImage = new ClientImage(WindowsClient.ReadFiles(previewRoot));
        Test(previewImage.Sources(listing: true).Length == 2 && previewImage.Revision == client.Revision,
            "Unprivileged file-only preview without access to service process");
        File.AppendAllText(Path.Combine(previewRoot, "profiles", "a.yaml"), "\n");
        Test(new ClientImage(WindowsClient.ReadFiles(previewRoot)).Revision != previewImage.Revision,
            "Changed file invalidates preview before elevated deployment");
        var request = sample with { Sources = client.Sources(), PreviousScript = client.Previous("a"), Effective = client.Effective };
        var patch = client.Stage("a", request, Compiler.Generate(request), new(), Guid.NewGuid());
        Test(!patch.Targets.ContainsKey("profiles/shared.js"), "shared script isolated");
        foreach (var (key, data) in patch.Targets) files[key] = data;
        var published = new ClientImage(files);
        Test(published.Previous("b") == client.Previous("b") && patch.Journal["subscriptions"]!["a"]!["script"]!.ToString() == "PortableClaude1", "unselected association preserved");
        var repeat = request with { Effective = published.Effective, PreviousScript = published.Previous("a") };
        var again = published.Stage("a", repeat, Compiler.Generate(repeat), patch.Journal, Guid.NewGuid());
        Test(again.Journal["subscriptions"]!["a"]!["applied_scripts"]!.AsArray().Count == 1, "repeat journal");
        var journal = patch.Journal;
        NetworkManager.Core.Maintenance.Link StageProfile(string uid, Selection selection)
        {
            var image = new ClientImage(files);
            var input = sample with { Sources = image.Sources(), Choice = selection, PreviousScript = image.Previous(uid), Effective = image.Effective };
            var candidate = Compiler.Generate(input);
            var edit = image.Stage(uid, input, candidate, journal, Guid.NewGuid());
            journal = edit.Journal;
            foreach (var (key, data) in edit.Targets) files[key] = data;
            var rows = YamlCodec.Load(Encoding.UTF8.GetString(files["profiles.yaml"]))["items"]!.AsArray()
                .ToDictionary(row => row!["uid"]!.ToString(), row => row!);
            var script = rows[uid]["option"]!["script"]!.ToString();
            return new(uid, script, rows[script]["file"]!.ToString(), rows[uid]["file"]!.ToString(), selection, candidate.Profile.Node);
        }
        var partialFiles = new Dictionary<string, byte[]>(files) { ["profiles/b.yaml"] = B("proxies: [") };
        var partial = new ClientImage(partialFiles);
        var picked = partial.Sources(sample.Choice);
        Test(picked.Length == 1 && picked[0].Id == "a", "V1-0271 unrelated broken YAML skipped");
        Test(partial.Sources(listing: true).Single(x => x.Id == "b").Profile.Count == 0, "V1-0271 invalid listing unavailable");
        Reject(() => partial.Sources(sample.Choice with { Exit = new("b", "Missing") }), "V1-0271 selected invalid source");
        Reject(() => partial.Sources(sample.Choice with { Exit = new("B", "Missing") }), "V1-0271 never substitute display name for UID");
        Reject(() => partial.Sources(sample.Choice with { Exit = new(null, "Unknown") }), "V1-0271 ambiguous selection needs all sources");
        byte[] originalA = files["profiles/a.yaml"].ToArray(), originalB = files["profiles/b.yaml"].ToArray();
        var chainItem = StageProfile("chain01", Samples.Input(1).Choice);
        var activeImage = new ClientImage(files);
        Test(activeImage.Current == "chain01" && activeImage.Linked(chainItem) &&
            files["profiles/a.yaml"].SequenceEqual(originalA) && files["profiles/b.yaml"].SequenceEqual(originalB), "V1-0523 managed identity and unmodified inputs");
        Test(!activeImage.Linked(chainItem with { Script = "other" }) && !activeImage.Linked(chainItem with { SourceFile = "other.yaml" }), "V1-0273 stale registration discarded");
        var directItem = StageProfile("static01", Samples.Input(5).Choice);
        var handoff = new ClientImage(files);
        Test(handoff.Linked(chainItem) && handoff.Linked(directItem) && handoff.Current == "static01", "V1-0519 independent static and chain profiles");
        var regular = StageProfile("a", sample.Choice);
        var switched = new ClientImage(files);
        Test(switched.Current == "a" && switched.Linked(regular) && switched.Linked(chainItem) && switched.Linked(directItem), "V1-0546 single chain single retains companions");
        var imported = Samples.Input(7).Choice;
        var firstImport = StageProfile("import01", imported);
        var refreshedImport = StageProfile("import01", imported with { Region = "JP" });
        Test(firstImport.Script == refreshedImport.Script && new ClientImage(files).Linked(refreshedImport), "V1-0318 import replacement reuses original script");
        var changedScript = files["profiles/" + refreshedImport.ScriptFile];
        files["profiles/" + refreshedImport.ScriptFile] = B("function main(c){return c;}");
        Test(!new ClientImage(files).Linked(refreshedImport), "V1-0318 changed import association blocked");
        files["profiles/" + refreshedImport.ScriptFile] = changedScript;
        files.Remove("profiles/" + refreshedImport.SourceFile);
        Test(!new ClientImage(files).Linked(refreshedImport), "V1-0549 missing managed file no longer offered");
        files["profiles.yaml"] = B("current: a\nitems:\n- {uid: a, type: remote, file: '../outside.yaml'}");
        Reject(() => new ClientImage(files).Sources(), "profile path escape");
        foreach (var path in new[] { "../escape.yaml", Path.GetFullPath("escape.yaml"), ".." })
        {
            files["profiles.yaml"] = B("current: a\nitems:\n- {uid: a, type: remote, file: '" + path + "'}");
            Reject(() => new ClientImage(files).Sources(), "V1-0175 profile escape");
        }
        {
            var migStore = new LocalStore(Path.Combine(store.Root, "v1-1237-migration"));
            var migVault = new NetworkManager.Core.Recovery.SnapshotVault(migStore, NetworkManager.Core.Recovery.OfflineExample.Synthetic);
            var baseId = migVault.First(NetworkManager.Core.Recovery.OfflineExample.Sample);
            var basePolicies = new JsonObject { ["version"] = 1, ["entries"] = policies["entries"]!.DeepClone() };
            var baseOffline = extensions.DeepClone().AsObject();
            baseOffline["version"] = 2;
            baseOffline["read_only"] = true;
            var origExtBytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(baseOffline);
            migVault.Supplement(baseId, new Dictionary<string, byte[]>
            {
                ["webrtc-policies.json"] = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(basePolicies),
                ["webrtc-extensions.json"] = origExtBytes
            });
            var migReg = new Registry();
            var firstEntry = baseOffline["entries"]![0]!;
            var laterAddon = new JsonObject { ["exists"] = true, ["kind"] = 1, ["value"] = new string('e', 32) };
            migReg.Read(firstEntry["path"]!.ToString())[firstEntry["name"]!.ToString()] = laterAddon.DeepClone().AsObject();
            var additions = BrowserPolicy.Additions(migReg, migVault.Verify(baseId));
            Test(additions.ContainsKey("webrtc-auto-extensions.json") && !additions.ContainsKey("webrtc-extensions.json"), "V1-1237 migration adds separate auto record");
            migVault.Supplement(baseId, additions);
            var migrated = migVault.Verify(baseId);
            var autoExt = JsonNode.Parse(migrated.Records["webrtc-auto-extensions.json"])!.AsObject();
            Test(migrated.Records["webrtc-extensions.json"].SequenceEqual(origExtBytes) &&
                autoExt["entries"]![0]!["name"]!.ToString() == "2", "V1-1237 free slot chosen without touching original");
            BrowserPolicy.Change(migReg, basePolicies, autoExt, false);
            var migStatus = BrowserPolicy.Inspect(migReg, migStore, missingRoot, missingRoot);
            Test(migStatus[0].Requested && migStatus[1].Requested, "V1-1237 both Chromium browsers requested");
            BrowserPolicy.Change(migReg, basePolicies, autoExt, true);
            var slotMap = migReg.Read(firstEntry["path"]!.ToString());
            Test(JsonNode.DeepEquals(slotMap[firstEntry["name"]!.ToString()], laterAddon) && !slotMap.ContainsKey("2") &&
                migrated.Records["webrtc-extensions.json"].SequenceEqual(origExtBytes), "V1-1237 offline baseline migration preserves original and later addons");

            File.Delete(Path.Combine(migStore.Root, "snapshots", baseId, "webrtc-auto-extensions.json"));
            bool missingAutoRejected = false;
            try { migVault.Verify(baseId); }
            catch (Exception ex) when (ex is FileNotFoundException or InvalidDataException) { missingAutoRejected = true; }
            Test(missingAutoRejected, "V1-1239 missing sealed automatic migration record rejected");
        }
        {
            var logsDir = Directory.CreateDirectory(Path.Combine(store.Root, "v1-1167-logs")).FullName;
            var pidFile = Path.Combine(logsDir, "grandchild.pid");
            var psExe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            System.Diagnostics.ProcessStartInfo SummaryChild(string code) => new(psExe)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                WorkingDirectory = logsDir, ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", code }
            };
            var inventorySample = await WindowsHost.ReadSummaryOutput(SummaryChild("Write-Output '0|1|1'"), TimeSpan.FromSeconds(6));
            Test(inventorySample?.Trim() == "0|1|1", "3.1 inventory reads output to EOF");
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            var delayed = await WindowsHost.ReadSummaryOutput(SummaryChild("Start-Sleep -Seconds 8"), TimeSpan.FromMilliseconds(450));
            Test(delayed == null && elapsed.Elapsed < TimeSpan.FromSeconds(4), "3.1 inventory timeout includes blocked stdout");
            var escapedPid = pidFile.Replace("'", "''");
            var script =
                "[Console]::Out.WriteLine('fixture-output'); [Console]::Out.Flush(); " +
                "[Console]::Error.WriteLine('fixture-error'); [Console]::Error.Flush(); " +
                "$p = Start-Process -FilePath '" + psExe.Replace("'", "''") + "' -ArgumentList '-NoProfile','-NonInteractive','-Command','Start-Sleep -Seconds 60' -NoNewWindow -PassThru; " +
                "Set-Content -LiteralPath '" + escapedPid + "' -Value $p.Id -Encoding ascii; " +
                "Start-Sleep -Seconds 60";
            var info = new System.Diagnostics.ProcessStartInfo(psExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = logsDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", script }
            };
            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool timedOut = false;
            try
            {
                await Worker.Run(info, TimeSpan.FromSeconds(4), default, logsDir);
            }
            catch (OperationCanceledException) { timedOut = true; }
            sw.Stop();
            int? grandchildPid = File.Exists(pidFile) && int.TryParse(File.ReadAllText(pidFile).Trim(), out var parsed) ? parsed : null;
            bool grandchildExited = true;
            if (grandchildPid is { } gpid)
            {
                try
                {
                    using var proc = System.Diagnostics.Process.GetProcessById(gpid);
                    grandchildExited = proc.HasExited || proc.WaitForExit(1500);
                    if (!grandchildExited) { try { proc.Kill(true); proc.WaitForExit(2000); } catch { } }
                }
                catch (ArgumentException) { grandchildExited = true; }
            }
            string ReadLog(string name)
            {
                var p = Path.Combine(logsDir, name);
                for (int i = 0; i < 20; i++)
                {
                    if (!File.Exists(p)) { Thread.Sleep(50); continue; }
                    try
                    {
                        using var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var sr = new StreamReader(fs);
                        return sr.ReadToEnd();
                    }
                    catch (IOException) when (i < 19) { Thread.Sleep(50); }
                }
                return "";
            }
            var outText = ReadLog("candidate-validation.stdout.log");
            var errText = ReadLog("candidate-validation.stderr.log");
            Test(timedOut && sw.Elapsed.TotalSeconds < 12 && grandchildPid != null && grandchildExited &&
                outText.Contains("fixture-output") && errText.Contains("fixture-error"), "V1-1167 timeout stops inherited child process");
        }
        {
            // Offline parity check for MachinePolicies empty ExtensionInstallForcelist cleanup (never touches real HKLM).
            var mockReg = new Registry();
            var pol = BrowserPolicy.Capture(mockReg, false);
            var ext = BrowserPolicy.Capture(mockReg, true);
            string chromeForce = ext["entries"]![0]!["path"]!.ToString();
            string edgeForce = ext["entries"]![1]!["path"]!.ToString();
            BrowserPolicy.Change(mockReg, pol, ext, false);
            Test(mockReg.Read(chromeForce).Count == 1 && mockReg.Read(edgeForce).Count == 1,
                "ExtensionInstallForcelist populated on apply (fake registry)");
            BrowserPolicy.Change(mockReg, pol, ext, true);
            static bool WouldDeleteEmpty(string path, Dictionary<string, JsonObject> values) =>
                path.EndsWith(@"\ExtensionInstallForcelist", StringComparison.OrdinalIgnoreCase) && values.Count == 0;
            Test(WouldDeleteEmpty(chromeForce, mockReg.Read(chromeForce)) && WouldDeleteEmpty(edgeForce, mockReg.Read(edgeForce)),
                "ExtensionInstallForcelist empty after restore qualifies for empty-subkey cleanup");

            // With an unrelated pre-existing slot, the subkey remains non-empty and must not be deleted.
            var keepReg = new Registry();
            keepReg.Read(chromeForce)["1"] = new JsonObject { ["exists"] = true, ["kind"] = 1, ["value"] = "unrelated" };
            var keepPol = BrowserPolicy.Capture(keepReg, false);
            var keepExt = BrowserPolicy.Capture(keepReg, true);
            BrowserPolicy.Change(keepReg, keepPol, keepExt, false);
            BrowserPolicy.Change(keepReg, keepPol, keepExt, true);
            Test(!WouldDeleteEmpty(chromeForce, keepReg.Read(chromeForce)) && keepReg.Read(chromeForce).Count == 1,
                "ExtensionInstallForcelist with unrelated slot stays non-empty after restore");
        }
        Console.WriteLine($"{count} integration checks passed.");
    }
}
