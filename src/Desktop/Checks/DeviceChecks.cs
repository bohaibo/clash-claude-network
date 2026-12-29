using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using NetworkManager.Core;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Maintenance;
using static NetworkManager.Core.Maintenance.GistLink;

namespace NetworkManager;

internal sealed partial class DeviceWindow
{
    internal sealed class Fixture : IGistApi
    {
        public bool Fail;
        public List<string> Calls = [];
        public List<JsonObject> Writes = [];
        public Task<JsonNode> Call(string route, JsonObject? body, CancellationToken stop)
        {
            Calls.Add(route);
            JsonObject Item(string id, bool visible = false, string file = Android) => new()
            {
                ["owner"] = new JsonObject { ["login"] = "fixture" },
                ["id"] = id,
                ["public"] = visible,
                ["files"] = new JsonObject { [file] = new JsonObject() }
            };
            if (route == "user") return Task.FromResult<JsonNode>(new JsonObject { ["login"] = "fixture" });
            if (route.StartsWith("gists?")) return Task.FromResult<JsonNode>(new JsonArray(Item("123"), Item("456"), Item("789"), Item("1", true), Item("2", false, "other")));
            var item = Item("123");
            if (body != null)
            {
                Writes.Add(body);
                if (Fail) throw new IOException("private detail");
                item["files"] = body["files"]!.DeepClone();
            }
            return Task.FromResult<JsonNode>(item);
        }
    }
    internal static async Task Verify(Window owner, LocalStore parent)
    {
        var ids = new SortedSet<int>();
        void Check(int id, bool ok)
        {
            if (!ok) throw new InvalidDataException($"V1-{id:D4}");
            ids.Add(id);
        }
        const string page = "https://gist.github.com/fixture/123";
        var link = new GistLink(page);
        Check(9, GistLink.Manual(page + "#file-android") == link);
        Check(10, GistLink.Manual("https://gist.githubusercontent.com/fixture/123/raw/" + new string('b', 40) + "/filename.yaml") == link);
        foreach (var url in new[] { page.Replace("https:", "http:"), page + "/revisions", page.Replace("com/", "com@example.invalid/"), page.Replace("//", "//user:pass@"), page.Replace("123", "not-a-gist") })
        {
            bool rejected = false;
            try { GistLink.Manual(url); } catch (InvalidDataException) { rejected = true; }
            Check(11, rejected);
        }
        var store = new LocalStore(Path.Combine(parent.Root, "devices-" + Guid.NewGuid().ToString("N")));
        var api = new Fixture();
        var preview = new DeviceSource("one", Samples.Input(1), new GeoData([(2, "example.invalid")], ["12.0.0.0/24"]), false);
        var sync = new Sync(store.Root, new Remote(api), () => preview);
        PrivateGroup[] groups = [new("sample", "样例", true, [], ["sample.invalid"], [])];
        const string pass = "offline test password";
        var w = new DeviceWindow(owner, store, sync, () => groups,
            requested => requested == page ? pass : throw new InvalidDataException());
        var saved = new List<string>(); var copied = new List<string>();
        w.save = (file, text) => { if (text.Length > 0) saved.Add(file); }; w.copy = copied.Add;
        bool accepted = false;
        w.confirm = _ => accepted;
        async Task Press(Button b)
        {
            if (!b.IsEnabled) throw new InvalidDataException("disabled " + b.Content);
            b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            while (!w.body.IsEnabled) await Task.Delay(10);
        }
        Button Find(Panel p, string name) => p.Children.OfType<Button>().Single(x => (string)x.Content == name);
        bool Has(Panel p, string name) => p.Children.OfType<Button>().Any(x => (string)x.Content == name);
        await w.Run(w.Refresh);
        Check(87, !w.publish.IsEnabled); Check(88, w.notice.Text.Contains("完成一键配置"));
        Check(1012, !w.android.IsEnabled); Check(1013, !w.ios.IsEnabled);
        preview = preview with { Active = true };
        await Press(Find(w.body, "刷新当前配置"));
        Check(1014, w.android.IsEnabled); Check(1015, w.ios.IsEnabled);
        Check(18, !w.more.IsExpanded); Check(19, Has(w.advanced, "查找已有 Secret Gist"));
        Check(20, Has(w.advanced, "清理旧导出")); Check(21, !Has(w.advanced, "创建 Secret Gist"));
        Check(22, Has(w.body, "创建 Secret Gist"));
        Check(32, !w.advanced.Children.Contains(w.publish)); Check(33, !w.body.Children.Contains(w.address));
        Check(34, w.publish.IsEnabled);
        await Press(w.android);
        Check(23, w.downloads.Keys.SequenceEqual([Android]) && api.Calls.Count == 0);
        Check(24, saved.SequenceEqual([Android])); Check(25, w.instructions.Text.Contains("Clash Meta"));
        Check(26, !w.instructions.Text.Contains("Shadowrocket")); Check(27, Has(w.local, "另存 Android YAML"));
        await Press(w.ios);
        Check(28, saved.SequenceEqual([Android, Ios])); Check(29, Directory.GetDirectories(Path.Combine(store.Root, "mobile-exports")).Length == 2);
        preview = preview with { Input = Samples.Input(2) };
        await w.Refresh(); await Press(w.ios);
        Check(30, saved.Count == 2); Check(31, w.notice.Text.Contains("无法导出到 iPhone"));
        preview = preview with { Input = Samples.Input(1) };
        await w.Refresh(); await Press(w.publish);
        Check(35, api.Writes.Count == 0 && w.downloads.Count == 2);
        Check(36, Has(w.local, "另存 Android YAML")); Check(37, Has(w.local, "另存 iOS CONF"));
        Check(38, w.links.Children.Count == 0); Check(39, w.binding == null);
        w.more.IsExpanded = true;
        Check(68, !Has(w.advanced, "更新 Secret Gist") && !Has(w.advanced, "创建 Secret Gist"));
        await Press(Find(w.advanced, "从地址生成手动订阅链接")); Check(67, w.notice.Text.Contains("请粘贴"));
        await Press(Find(w.advanced, "查找已有 Secret Gist"));
        Check(53, w.address.Text == ""); Check(54, w.choices.Items.Count == 3);
        Check(55, api.Calls.SequenceEqual(["gists?per_page=100&page=1"]));
        w.choices.SelectedIndex = 0;
        Check(56, w.address.Text == page); Check(57, (string)w.publish.Content == "更新 Secret Gist");
        Check(58, sync.Get("one") == null);
        w.address.Text = link.Raw(Android).AbsoluteUri;
        Check(59, (string)w.publish.Content == "更新 Secret Gist");
        Check(13, api.Writes.Count == 0 && !accepted);
        accepted = true;
        await Press(w.publish);
        Check(14, api.Calls.Last() == "gists/" + link.Page.Split('/').Last());
        Check(16, accepted && api.Writes.Count == 1);
        Check(35, api.Writes.Count == 1);
        Check(12, api.Calls.Last() == "gists/123"); Check(15, api.Writes.Single()["files"]!.AsObject().Select(p => p.Key).SequenceEqual([Android, Ios]));
        Check(17, w.binding?.Page == page); Check(40, api.Writes.Single()["files"]![Private] == null);
        Check(46, w.notice.Text.Contains("已更新 Secret Gist"));
        Check(60, sync.Get("one")?.Page == page);
        Check(49, Has(w.links, "复制 Windows 导入链接")); Check(50, Has(w.links, "复制 Android 订阅链接"));
        Check(51, Has(w.links, "复制 iPhone 订阅链接"));
        await Press(Find(w.links, "复制 Windows 导入链接")); Check(52, copied.Single() == page);
        int calls = api.Calls.Count;
        await Press(Find(w.links, "复制 Android 订阅链接"));
        Check(61, copied.Last() == link.Raw(Android).AbsoluteUri); Check(62, copied.Count == 2); Check(63, calls == api.Calls.Count);
        await Press(Find(w.advanced, "从地址生成手动订阅链接"));
        await Press(Find(w.local, "复制 Android YAML 内容"));
        Check(65, copied.Count == 3 && copied.Last() == sync.Read(w.downloads[Android], Android));
        Check(66, api.Calls.Count == calls);
        await Press(Find(w.advanced, "复制 GitHub Gist 首页地址"));
        Check(64, copied.Last() == "https://gist.github.com/");
        Check(69, Has(w.links, "复制 手动生成的 Android 订阅链接"));
        await Press(Find(w.links, "复制 手动生成的 iPhone 订阅链接")); Check(70, copied.Last() == link.Raw(Ios).AbsoluteUri);
        await w.Refresh();
        Check(41, w.advanced.Children.OfType<PasswordBox>().Count() == 2);
        w.include.IsChecked = true; w.password.Password = w.repeat.Password = pass;
        await Press(w.publish);
        Check(44, w.password.Password == "" && w.repeat.Password == "");
        Check(45, api.Writes.Count == 2);
        var encrypted = api.Writes.Last()["files"]![Private]!["content"]!.ToString();
        Check(42, PrivateSync.Open(encrypted, pass).Single().Id == "sample" && !api.Writes.Last().ToJsonString().Contains(pass));
        w.include.IsChecked = true; w.reuse.IsChecked = true;
        await Press(w.publish);
        Check(47, api.Writes.Count == 3 && PrivateSync.Open(api.Writes.Last()["files"]![Private]!["content"]!.ToString(), pass).Single().Id == "sample");
        Check(48, !api.Writes.Last().ToJsonString().Contains(pass) && w.password.Password == "");
        var before = groups;
        w.confirm = _ => { groups = [before[0] with { Enabled = false }]; return true; };
        w.include.IsChecked = true; w.reuse.IsChecked = true;
        await Press(w.publish);
        Check(43, api.Writes.Count == 3 && w.notice.Text.Contains("失败"));
        groups = before;
        w.confirm = _ => accepted;
        api.Fail = true;
        await Press(w.publish);
        Check(72, w.notice.Text.Contains("失败") && !w.notice.Text.Contains("private detail"));
        Check(73, Has(w.local, "另存 Android YAML")); Check(74, Has(w.links, "复制 iPhone 订阅链接"));
        preview = preview with { Active = false };
        await Press(Find(w.local, "另存 Android YAML"));
        Check(75, w.notice.Text.Contains("过期"));
        bool traversalRejected = false;
        try { sync.Read("../escape.yaml", Android); } catch (Exception) { traversalRejected = true; }
        Check(452, traversalRejected && w.notice.Text.Contains("过期") && copied.Count >= 3);
        preview = preview with { Active = true, Input = Samples.Input(2) };
        api.Fail = false;
        await w.Refresh(); accepted = false;
        await Press(w.publish);
        Check(76, Has(w.local, "另存 Android YAML")); Check(77, !Has(w.local, "另存 iOS CONF"));
        Check(78, Has(w.links, "复制 iPhone 订阅链接")); Check(79, Has(w.links, "复制 Android 订阅链接"));
        Check(80, w.instructions.Text.Contains("不支持 iPhone")); Check(81, w.downloads.Count == 1);
        calls = api.Calls.Count;
        await Press(Find(w.links, "允许自动同步")); Check(82, api.Calls.Count == calls && sync.Get("one")?.Auto == false);
        accepted = true;
        await Press(Find(w.links, "允许自动同步")); Check(83, sync.Get("one")?.Auto == true);
        await Press(Find(w.links, "暂停自动同步")); Check(84, sync.Get("one")?.Auto == false);
        await Press(Find(w.links, "解除本机绑定")); Check(85, sync.Get("one") == null && w.address.Text == "");
        Check(86, api.Calls.Count == calls);
        w.Close();
        parent.Save("device-checks.json", System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(ids));
    }
}
