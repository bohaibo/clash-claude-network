using NetworkManager.Core.Maintenance;
using NetworkManager.Core.Configuration;
using System.Text;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Net;
using static NetworkManager.Core.Maintenance.GistLink;

static partial class MaintenanceChecks
{
    sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
            => Task.FromResult(send(request));
    }
    sealed class Paused(Task<HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop) => response;
    }
    sealed class Clock : TimeProvider
    {
        public long Seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }
    sealed class Api : IGistApi
    {
        public bool Public, Fail;
        public List<string> Writes = new();
        public JsonObject Files = new() { [Android] = new JsonObject() };
        public Task<JsonNode> Call(string route, JsonObject? body, CancellationToken stop)
        {
            if (route == "user") return Task.FromResult<JsonNode>(new JsonObject { ["login"] = "fixture" });
            if (body != null)
            {
                var files = body["files"]!.AsObject();
                Writes.Add(string.Join(',', files.Select(x => x.Key)));
                if (Fail && files.ContainsKey(Ios)) throw new IOException();
                foreach (var pair in files) Files[pair.Key] = pair.Value!.DeepClone();
            }
            return Task.FromResult<JsonNode>(new JsonObject
            {
                ["public"] = Public,
                ["owner"] = new JsonObject { ["login"] = "fixture" },
                ["id"] = "123",
                ["files"] = Files.DeepClone()
            });
        }
    }
    static async Task Devices(string root)
    {
        const string page = "https://gist.github.com/fixture/123";
        var link = new GistLink(page);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        int openedCount = 0;
        var delayed = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new Downloads(mock: _ => { openedCount++; return new Paused(delayed.Task); });
        await Refuse(() => fake.Gist(link, Android, cancelled.Token), "V1-0315 cancelled before starting");
        Check(openedCount == 0, "V1-0315 did not create transport");
        using (var timeout = new CancellationTokenSource())
        {
            var waiting = fake.Gist(link, Android, timeout.Token);
            timeout.Cancel();
            try { await waiting.WaitAsync(TimeSpan.FromSeconds(3)); throw new InvalidOperationException(); }
            catch (OperationCanceledException) { Check(!delayed.Task.IsCompleted && openedCount == 1, "V1-0314 bounded wait for stalled response"); }
            finally { delayed.TrySetCanceled(); }
        }
        var saved = new ImportSources(root);
        saved.Record("one", link, new HashSet<string> { "one" });
        Check(saved.Saved("one") == link, "M03 saved manual source");
        Check(new GistLink(link.Raw(Android).AbsoluteUri) == link, "M01 canonical");
        foreach (string bad in new[]{page+"?x",page+"/../123",page.Replace("fixture","user@host"),page.Replace("https","http"),
            page.Replace("com/","com:443/"),link.Raw(Ios).AbsoluteUri}) Reject(() => new GistLink(bad), "M01 invalid address");
        var evil = new Downloads(mock: _ => new Handler(_ => new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://invalid.invalid/") } }));
        await Refuse(() => evil.Gist(link, Android), "M01 redirect");
        var huge = new Downloads(mock: _ => new Handler(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[4000001]) }));
        await Refuse(() => huge.Gist(link, Android), "M01 size");
        var yaml = Mobile.Export(Samples.Input(3));
        var doc = YamlCodec.Load(yaml);
        doc["rules"]!.AsArray().RemoveAt(doc["rules"]!.AsArray().Count - 2);
        Reject(() => Mobile.Import(Encoding.UTF8.GetBytes(YamlCodec.Dump(doc))), "M02 incomplete UDP");
        doc = YamlCodec.Load(yaml);
        doc["proxies"]!.AsArray().Add(new JsonObject { ["name"] = "extra" });
        Reject(() => Mobile.Import(Encoding.UTF8.GetBytes(YamlCodec.Dump(doc))), "M02 extras");
        var http = new Downloads(mock: _ => new Handler(_ => new(HttpStatusCode.OK) { Content = new StringContent(yaml) }));
        var clock = new Clock();
        var queue = new ImportQueue(root, clock);
        var item = await queue.Fetch(http, link, []);
        clock.Seconds = 1801;
        Reject(() => queue.Consume(item.Token, [], (_, _, _) => { }), "M03 expiry");
        item = await queue.Fetch(http, link, []);
        File.AppendAllText(Path.Combine(root, "gist-imports", item.Token + ".json"), " ");
        Reject(() => queue.Consume(item.Token, [], (_, _, _) => { }), "M03 mutation");
        item = await queue.Fetch(http, link, []);
        queue.Consume(item.Token, [], (c, g, l) => Check(l == link && c.Imported != null && g.Length == 0, "M03 commit"));
        Reject(() => queue.Consume(item.Token, [], (_, _, _) => { }), "M03 replay");
        PrivateGroup[] groups = [new("demo", "样例", true, [], ["sample.invalid"], [])];
        const string pass = "sample password 🔒";
        string encoded = PrivateSync.Seal(groups, pass, pass);
        var sameLink = new Downloads(mock: _ => new Handler(r => new(HttpStatusCode.OK)
        {
            Content = new StringContent(r.RequestUri == link.Raw(Android) ? yaml : r.RequestUri == link.Raw(Private) ? encoded : throw new InvalidDataException())
        }));
        var privateItem = await queue.Fetch(sameLink, link, [], pass, true);
        var preview = queue.Preview(privateItem.Token, []);
        Check(preview.Imported != null && privateItem.Added == 1 && privateItem.Enabled == 1 &&
            !yaml.Contains("sample.invalid") && !privateItem.ToString().Contains(link.Page), "V1-0312 separate private preview");
        Reject(() => queue.Preview(privateItem.Token, groups), "V1-0312 local revision invalidates preview");
        queue.Consume(privateItem.Token, [], (choice, merged, origin) => Check(origin == link && merged.Single().Enabled &&
            choice.Name == preview.Name, "V1-0312 approved merge"));
        Check(!File.Exists(Path.Combine(root, "gist-imports", privateItem.Token + ".json")) &&
            !System.Text.Json.JsonSerializer.Serialize(privateItem).Contains("gist.github.com"), "V1-0320 summary redacted and queue consumed");
        var opened = PrivateSync.Open(encoded, pass);
        Check(opened.Single().Name == "样例", "M04 authentication");
        Reject(() => PrivateSync.Open(encoded, pass + "!"), "M04 wrong password");
        var raw = Convert.FromBase64String(encoded);
        raw[^1] ^= 1;
        Reject(() => PrivateSync.Open(Convert.ToBase64String(raw), pass), "M04 tampered");
        Reject(() => PrivateSync.Seal(groups, pass, "different"), "M05 confirmation");
        Reject(() => PrivateSync.Open(new string('a', 2000001), pass), "M04 size");
        Check(!PrivateSync.Merge([], opened, false)[0].Enabled && PrivateSync.Merge([], opened, true)[0].Enabled &&
            PrivateSync.Merge(groups, [groups[0] with { Enabled = false }], false)[0].Enabled, "M06 switches");
        Reject(() => PrivateSync.Merge([], [groups[0] with { Enabled = false, Domains = ["claude.ai"] }], false), "M06 disabled protected");
        var geo = new GeoData([(2, "example.invalid"), (1, "skip")], ["12.0.0.0/24"]);
        var source = new DeviceSource("one", Samples.Input(1), geo);
        var api = new Api(); var sync = new Sync(root, new Remote(api), () => source);
        var phone = Iphone.Build(Mobile.Profile(source.Input), geo, "123456789abc");
        Check(phone.Skipped == 1 && phone.Text.Contains("relay,CCN-") && phone.Text.Contains("FINAL,"), "N03 relay");
        Reject(() => Iphone.Build(Mobile.Profile(Samples.Input(2)), geo, "123456789abc"), "N03 automatic group");
        var id = sync.Export(source, [Android, Ios]);
        Check(sync.Read(id, Android).StartsWith("# ccn-region:"), "N04 local export");
        Reject(() => sync.Read("../x", Ios), "N04 path");
        source = source with { Active = false };
        Reject(() => sync.Read(id, Android), "N01 inactive");
        source = source with { Active = true };
        await Refuse(() => sync.Publish(source, [Android], link, false), "N05 cancelled");
        api.Public = true;
        await Refuse(() => sync.Publish(source, [Android], link, true), "N05 public");
        api.Public = false;
        Check(api.Writes.Count == 0, "N05 no writes");
        var stale = new PrivateUpload(groups, () => groups, pass, pass);
        groups[0] = groups[0] with { Name = "changed" };
        await Refuse(() => sync.Publish(source, [Android], link, true, stale), "M06 stale private upload");
        var b = await sync.Publish(source, [Android, Ios], null, true);
        Check(!b.Auto && sync.Global, "N06 defaults");
        await Refuse(() => sync.Publish(source, [Android], link, true,
            expectedBindingRevision: Sync.BindingRevision(null)), "3.1 stale unbound approval rejected");
        Check(api.Writes.Count == 1, "3.1 binding mismatch makes no additional write");
        await sync.AfterRules(default);
        Check(api.Writes.Count == 1, "S24 binding off");
        sync.Authorize(source.Scope, true);
        source = source with { Geo = geo with { Networks = ["13.0.0.0/24"] } };
        sync.Global = false;
        await sync.AfterRules(default);
        Check(api.Writes.Count == 1, "N06 paused");
        sync.Global = true; api.Fail = true;
        await Refuse(() => sync.AfterRules(default), "N07 failed iOS");
        Check(sync.Get("one")!.Results[Ios].Failed, "N07 failure stamp");
        api.Fail = false;
        await sync.AfterRules(default);
        await sync.AfterRules(default);
        Check(api.Writes.Skip(1).SequenceEqual([Ios, Ios]) && sync.Get("one")!.Alias == b.Alias, "N07 retry only failed");
        sync.Unbind("one");
        Check(sync.Get("one") == null && api.Files.Count == 2, "N05 local unbind");

        // Plaintext direct-bypass sync, ShareBundle (.nmcfg), autoSync, and pure-C# QR code
        PrivateGroup[] plainGroups = [new("home-lan", "内网直连", true, ["192.168.1.0/24"], ["+.example.invalid"], ["WeChat.exe"], "memo")];
        string plainJson = PrivateSync.DumpPlain(plainGroups);
        var parsedPlain = PrivateSync.ParsePlain(plainJson);
        Check(parsedPlain.Length == 1 && parsedPlain[0].Name == "内网直连" && parsedPlain[0].Enabled, "Plain bypass roundtrip");
        Check(PrivateSync.ParsePlain(PrivateSync.DumpPlain([])).Length == 0, "Plain bypass allows empty");
        Reject(() => PrivateSync.ParsePlain("{\"version\":2,\"groups\":[]}"), "Plain bypass rejects bad version");

        var plainApi = new Api();
        var plainSync = new Sync(root, new Remote(plainApi), () => source);
        var plainUpload = new PrivateUpload(plainGroups, () => plainGroups);
        var autoBound = await plainSync.Publish(source, [Android], null, true, plainUpload, autoSync: true);
        Check(autoBound.Auto && plainApi.Writes.Single() == Android + "," + GistLink.Direct, "One-step plain Gist publish with autoSync");
        plainSync.Unbind("one");

        var plainHttp = new Downloads(mock: _ => new Handler(r =>
            r.RequestUri == link.Raw(Android) ? new(HttpStatusCode.OK) { Content = new StringContent(yaml) } :
            r.RequestUri == link.Raw(GistLink.Direct) ? new(HttpStatusCode.OK) { Content = new StringContent(plainJson) } :
            new(HttpStatusCode.NotFound)));
        var plainFetched = await queue.Fetch(plainHttp, link, [], includePlainDirect: true);
        Check(plainFetched.Added == 1 && plainFetched.Enabled == 1, "Plain Gist fetch merges direct groups without password");
        queue.Consume(plainFetched.Token, [], (c, g, l) => Check(l == link && g.Single().Id == "home-lan", "Plain Gist consume"));

        var noDirectHttp = new Downloads(mock: _ => new Handler(r =>
            r.RequestUri == link.Raw(Android) ? new(HttpStatusCode.OK) { Content = new StringContent(yaml) } :
            new(HttpStatusCode.NotFound)));
        var missingDirect = await queue.Fetch(noDirectHttp, link, [], includePlainDirect: true);
        Check(missingDirect.Added == 0 && missingDirect.Updated == 0, "Plain Gist tolerates missing direct file");
        queue.Cancel(missingDirect.Token);

        string bundle = ShareBundle.Export(Samples.Input(1), plainGroups);
        var staged = queue.StageLocal(Encoding.UTF8.GetBytes(bundle), []);
        Check(staged.Added == 1 && staged.Enabled == 1 && staged.Region != null, "ShareBundle StageLocal roundtrip");
        queue.ConsumeOptional(staged.Token, [], (c, g, l) => Check(l == null && c.Imported != null && g.Single().Id == "home-lan", "ShareBundle consume with null link"));
        Reject(() => ShareBundle.Import(Encoding.UTF8.GetBytes("{\"format\":\"" + ShareBundle.Format + "\"," + bundle.TrimStart()[1..])), "ShareBundle rejects duplicate format key");
        Reject(() => ShareBundle.Import(Encoding.UTF8.GetBytes("{\"direct_groups\":[]," + bundle.TrimStart()[1..])), "ShareBundle rejects duplicate direct_groups key");

        var qr = QrCode.Encode("http://192.168.1.10:54321/0123456789abcdef/android-clash-meta.yaml");
        Check(qr.GetLength(0) >= 21 && qr.GetLength(0) == qr.GetLength(1) && qr[0, 0] && qr[qr.GetLength(0) - 1, 0], "QR code encodes LAN URL with finder patterns");
        var qrV1 = QrCode.Encode("hello");
        var qrV7 = QrCode.Encode(new string('A', 140));
        var qrV10 = QrCode.Encode(new string('B', 260));
        Check(qrV1.GetLength(0) == 21 && qrV7.GetLength(0) == 45 && qrV10.GetLength(0) == 57 && qrV7[0, 0] && qrV10[0, 0], "QR code encodes v1, v7, and v10 payloads");
        Reject(() => QrCode.Encode(new string('X', 300)), "QR code rejects oversized payload");
        try { QrCode.Encode(""); throw new InvalidOperationException("empty QR accepted"); }
        catch (ArgumentException) { Check(true, "QR code rejects empty payload"); }
    }
    static async Task Updates(string root)
    {
        string prefix = "https://github.com/" + Software.Repository + "/releases/tag/";
        byte[] Metadata(string tag) => Encoding.UTF8.GetBytes(new JsonObject
        {
            ["tag_name"] = tag,
            ["draft"] = false,
            ["prerelease"] = false,
            ["html_url"] = prefix + tag
        }.ToJsonString());
        var ports = new List<int?>();
        var http = new Downloads(7890, port => new Handler(req =>
        {
            ports.Add(port);
            if (port == null) throw new HttpRequestException();
            if (req.Headers.Authorization != null) throw new InvalidDataException();
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(Metadata("v3.1.0")) };
        }));
        var app = new Software(http, "3.0.0");
        Check(new Software(http, "2.13.0").Inspect(Metadata("2.9.0")).State == "current", "S28 numeric version");
        Check((await app.Check(default)).State == "available" && ports.SequenceEqual([null, 7890]), "Q02 fallback");
        Check(app.Inspect(Metadata("3.0.0")).State == "current" && app.Inspect(Metadata("v2.9.9")).State == "current", "Q01 version");
        foreach (string bad in new[] { "v3.01.0", "3.1.0-rc", "3.1", "../3.0.0" }) Reject(() => app.Inspect(Metadata(bad)), "Q01 stable");
        foreach (string tag in new[] { "v2.9.9", "3.0.0" })
            Check(app.Inspect(Metadata(tag)).State == "current", "V1-0091 no prompt older or equal");
        foreach (var status in new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound, HttpStatusCode.ServiceUnavailable })
        {
            var offline = new Software(new Downloads(mock: _ => new Handler(_ => new(status))), "3.0.0");
            Check((await offline.Check(default)).State == "unavailable", "V1-0094 no false latest");
        }
        var privateRepo = new Software(new Downloads(mock: _ => new Handler(r => r.RequestUri!.AbsolutePath.EndsWith("latest") ?
            new(HttpStatusCode.NotFound) : new(HttpStatusCode.OK) { Content = new StringContent("{\"private\":true}") })), "3.0.0");
        Check((await privateRepo.Check(default)).State == "unavailable", "V1-0096 inaccessible repository");
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var zip = Preview.Package(true);
        byte[] Sign(string tag) => key.SignData(Software.Message(tag, zip), HashAlgorithmName.SHA256);
        Reject(() => app.Install(root, "v3.1.0", zip, Sign("v3.1.0"), key.ExportSubjectPublicKeyInfo(), new Preview.Memory()), "U01 traversal");
        zip = Preview.Package();
        var expectedKey = key.ExportSubjectPublicKeyInfo();
        var unchanged = new Preview.Memory();
        var good = Sign("v3.1.0");
        var corrupt = zip.ToArray();
        corrupt[corrupt.Length / 2] ^= 1;
        Reject(() => app.Install(root, "v3.1.0", corrupt, good, expectedKey, unchanged), "V1-0114 altered release");
        Check(unchanged.State.Count == 0 && unchanged.Reloads == 0, "V1-0115 corrupt package not installed");
        using (var other = ECDsa.Create(ECCurve.NamedCurves.nistP256))
            Reject(() => app.Install(root, "v3.1.0", zip, good, other.ExportSubjectPublicKeyInfo(), unchanged), "V1-0116 untrusted release");
        Check(unchanged.State.Count == 0, "V1-0117 untrusted package rejected before write");
        Reject(() => app.Install(root, "v3.1.1", zip, good, expectedKey, unchanged), "V1-0136 changed version invalidates signed payload");
        foreach (string tag in new[] { "v3.1.0-rc1", "v3.1.0-preview", "3.1", "v3.01.00" })
            Reject(() => app.Inspect(Metadata(tag)), "V1-0120 no pre-release candidates");
        Check(app.Inspect(Metadata("v3.10.0")).State == "available", "V1-0119 stable numeric release");
        Check(new Software(http, "3.9.0").Inspect(Metadata("v3.12.0")).State == "available", "V1-0121 numeric comparison");
        Reject(() => app.Inspect(Metadata("")), "V1-0122 empty version rejected");
        int attempts = 0;
        var redirected = new Software(new Downloads(mock: _ => new Handler(_ =>
        {
            attempts++;
            return new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://example.invalid/releases") } };
        })), "3.0.0");
        Check((await redirected.Check(default)).State == "unavailable" && attempts == 1, "V1-0138 no metadata redirects");
        var otherHost = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Metadata("3.1.0")).Replace("github.com", "example.invalid"));
        Reject(() => app.Inspect(otherHost), "V1-0139 unrelated release source");
        int transport = 0;
        var untrusted = new Software(new Downloads(mock: _ => new Handler(_ =>
        {
            transport++;
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(otherHost) };
        })), "3.0.0");
        var rejection = await untrusted.Background(root, true, expectedKey, unchanged, default);
        Check(rejection.State == "unavailable" && transport == 1 && unchanged.State.Count == 0 && unchanged.Reloads == 0, "V1-0140 invalid source cannot fetch package");
        foreach (string kind in new[] { "duplicate", "missing", "renamed", "modified" })
        {
            using var stream = new MemoryStream();
            stream.Write(zip);
            using (var pkg = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Update, true))
            {
                var sums = pkg.GetEntry("SHA256SUMS.txt")!;
                string lines;
                using (var reader = new StreamReader(sums.Open())) lines = reader.ReadToEnd();
                sums.Delete();
                var first = lines.Split('\n')[0];
                lines = kind switch
                {
                    "duplicate" => lines + "\n" + first,
                    "missing" => lines[(first.Length + 1)..],
                    "renamed" => lines.Replace("NetworkManager.exe", "outside.exe"),
                    _ => lines.Replace(first, new string('0', 64) + "  NetworkManager.exe")
                };
                using var writer = new StreamWriter(pkg.CreateEntry("SHA256SUMS.txt").Open());
                writer.Write(lines);
            }
            byte[] invalid = stream.ToArray();
            byte[] validSignature = key.SignData(Software.Message("v3.1.0", invalid), HashAlgorithmName.SHA256);
            Reject(() => app.Install(root, "v3.1.0", invalid, validSignature, expectedKey, unchanged), "V1-0665 manifest " + kind);
            Check(unchanged.State.Count == 0 && unchanged.Reloads == 0, "V1-0128 invalid digest cannot register " + kind);
        }
        Reject(() => app.Install(root, "v2.1.0", zip, Sign("v2.1.0"), key.ExportSubjectPublicKeyInfo(), new Preview.Memory()), "U01 downgrade");
        var missing = new Downloads(mock: _ => new Handler(r => r.RequestUri!.AbsolutePath.EndsWith("latest") ?
            new(HttpStatusCode.NotFound) : new(HttpStatusCode.OK)
            {
                Content = new StringContent(new JsonObject
                {
                    ["private"] = false,
                    ["full_name"] = Software.Repository
                }.ToJsonString())
            }));
        Check((await new Software(missing, "3.0.0").Check(default)).State == "unpublished", "Q01 visible repository no release");
        var denied = new Downloads(mock: _ => new Handler(_ => new(HttpStatusCode.Forbidden)));
        Check((await new Software(denied, "3.0.0").Check(default)).State == "unavailable", "Q02 forbidden");
        var slots = new Preview.Memory();
        var feed = new Downloads(mock: _ => new Handler(r => new(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(
            r.RequestUri!.AbsolutePath.EndsWith("latest") ? Metadata("v3.1.0") : r.RequestUri.AbsolutePath.EndsWith(".sig") ? Sign("v3.1.0") : zip)
        }));
        var worker = new Software(feed, "3.0.0");
        await worker.Background(root, false, key.ExportSubjectPublicKeyInfo(), slots, default);
        Check(slots.State.Count == 0, "U01 notice only");
        await worker.Background(root, true, key.ExportSubjectPublicKeyInfo(), slots, default);
        Check(slots.State.Count == 10, "U01 silent mock");
        Check(slots.State["NetworkManager.exe"].SequenceEqual("synthetic fixture"u8.ToArray()), "V1-0113 accepted verified payload");
        Check(!slots.State.Keys.Any(path => path.EndsWith(".py") || path.EndsWith(".ps1") || path.Contains("pip")), "V1-0145 no interpreter package installation");
        var redirectSlots = new Preview.Memory();
        var objectsFeed = new Downloads(mock: _ => new Handler(r =>
        {
            if (r.RequestUri!.AbsolutePath.EndsWith("latest"))
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(Metadata("v3.1.0")) };
            if (r.RequestUri.Host == "github.com")
                return new(HttpStatusCode.Found) { Headers = { Location = new Uri("https://objects.githubusercontent.com/fixture" + r.RequestUri.AbsolutePath) } };
            if (r.RequestUri.Host == "objects.githubusercontent.com")
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(r.RequestUri.AbsolutePath.EndsWith(".sig") ? Sign("v3.1.0") : zip) };
            return new(HttpStatusCode.NotFound);
        }));
        var redirectedInstall = await new Software(objectsFeed, "3.0.0").Background(root, true, expectedKey, redirectSlots, default);
        Check(redirectedInstall.State == "installed" && redirectSlots.State.Count == 10, "Software.Background allows redirect host objects.githubusercontent.com");
        var badRedirectSlots = new Preview.Memory();
        var evilRedirectFeed = new Downloads(mock: _ => new Handler(r =>
            r.RequestUri!.AbsolutePath.EndsWith("latest")
                ? new(HttpStatusCode.OK) { Content = new ByteArrayContent(Metadata("v3.1.0")) }
                : new(HttpStatusCode.Found) { Headers = { Location = new Uri("https://evil.invalid/payload") } }));
        await Refuse(() => new Software(evilRedirectFeed, "3.0.0").Background(root, true, expectedKey, badRedirectSlots, default), "Software.Background rejects untrusted redirect host");
        Check(badRedirectSlots.State.Count == 0, "Software.Background writes nothing on untrusted redirect");
        var home = Directory.CreateDirectory(Path.Combine(root, "portable")).FullName;
        var local = new NetworkManager.Core.LocalStore(home);
        Directory.CreateDirectory(Path.Combine(home, "Runtime"));
        string program = Path.Combine(home, "NetworkManager.exe");
        File.WriteAllText(program, "previous");
        File.WriteAllText(Path.Combine(local.Root, "user-data"), "retained");
        var vault = new TokenVault(local.Root);
        Check(vault.RecallOrNull() == null, "M07 missing token allows optional CLI selection");
        Reject(() => vault.Remember("bad"), "M07 invalid token rejected before encryption");
        File.WriteAllBytes(Path.Combine(local.Root, "github-token.dpapi"), [0]);
        Reject(() => vault.RecallOrNull(), "M07 unreadable saved token does not fall back to another account");
        vault.Forget();
        var target = new PortableFiles(home, () => true, () => File.ReadAllText(program) == "previous");
        try
        {
            app.Install(local.Root, "v3.1.0", zip, Sign("v3.1.0"), key.ExportSubjectPublicKeyInfo(), target);
            throw new Exception("unexpected successful update");
        }
        catch (AppRestoredException) { Check(true, "U02 explicitly verified app recovery"); }
        var bothFail = new PortableFiles(home, () => true, () => false);
        try
        {
            app.Install(local.Root, "v3.1.0", zip, Sign("v3.1.0"), key.ExportSubjectPublicKeyInfo(), bothFail);
            throw new Exception("expected failed recovery");
        }
        catch (InvalidDataException)
        {
            var journal = new Journal(local.Root);
            using var lease = journal.Enter();
            var pending = journal.Pending("app") ?? throw new Exception("missing recovery marker");
            Check(true, "U02 second failure retains pending marker without claiming recovery");
            journal.Recover("app", pending, target);
        }
        Check(File.ReadAllText(program) == "previous" && new Journal(local.Root).Pending("app") == null &&
            File.ReadAllText(Path.Combine(local.Root, "user-data")) == "retained", "U02 file rollback and data retention");
        var ok = new PortableFiles(home, () => true, () => File.ReadAllText(program) == "synthetic fixture");
        var progressStages = new List<string>();
        app.Install(local.Root, "v3.1.0", zip, Sign("v3.1.0"), key.ExportSubjectPublicKeyInfo(), ok, p => progressStages.Add(p.Stage));
        Check(File.ReadAllText(program) == "synthetic fixture" && progressStages.SequenceEqual(["verify", "extract", "commit"]), "U02 file activation and progress");
        File.WriteAllText(Path.Combine(home, "not-in-package.txt"), "not approved");
        using (var pkg = new System.IO.Compression.ZipArchive(new MemoryStream(ok.Package())))
            Check(pkg.Entries.Count == 10 && pkg.Entries.All(e => !e.FullName.StartsWith(".") && !e.FullName.Contains("not-in-package")), "V1-0101 clean portable");
        foreach (var bad in new[] { ".local/user-data", "../outside", "not-in-package.txt" })
            Reject(() => ok.Read(bad), "V1-0102 reject unlisted paths");
        using (new Journal(local.Root).Enter()) Reject(() => ok.Package(), "V1-0105 busy export rejected");
        using (new Journal(local.Root).Enter()) ok.VerifyManifest();
        Check(true, "U02 installed health checks manifest inside worker lease");
        var sumsPath = Path.Combine(home, "SHA256SUMS.txt");
        var originalSums = File.ReadAllBytes(sumsPath);
        var rows = File.ReadAllLines(sumsPath);
        rows[0] = rows[1];
        File.WriteAllLines(sumsPath, rows);
        Reject(ok.VerifyManifest, "U02 duplicate and missing manifest entry rejected");
        File.WriteAllBytes(sumsPath, originalSums);
        File.AppendAllText(program, "fixture local change");
        Reject(ok.VerifyManifest, "U02 installed health detects changed file");
        Reject(() => ok.Package(), "V1-0103 modified payload rejected");
        File.Delete(program);
        Reject(ok.VerifyManifest, "U02 installed health detects missing file");
        Reject(() => ok.Package(), "V1-0104 missing executable rejected");
    }
}
