using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using NetworkManager.Core;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Maintenance;
using NetworkManager.Core.Integration;

namespace NetworkManager;

internal sealed partial class SelectionForm
{
    sealed class MockDownload(Func<Uri, string> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(respond(request.RequestUri!)) });
    }
    static async Task VerifyImport(LocalStore parent, Action<int, bool> check)
    {
        var store = new LocalStore(Path.Combine(parent.Root, "import-" + Guid.NewGuid().ToString("N")));
        var link = new GistLink("https://gist.github.com/fixture/123");
        const string password = "offline test password";
        var yaml = Mobile.Export(Samples.Input(1) with { Choice = Samples.Input(1).Choice with { Name = "Imported", Region = "SG" } });
        PrivateGroup[] groups = [new("one", "样例甲", true, [], ["first.invalid"], []), new("two", "样例乙", false, [], ["second.invalid"], [])];
        var encoded = await Task.Run(() => PrivateSync.Seal(groups, password, password));
        List<Uri> reads = [];
        var f = new SelectionForm
        {
            local = new BypassService(store.Root),
            queue = new ImportQueue(store.Root, TimeProvider.System),
            downloader = new Downloads(mock: _ => new MockDownload(url =>
            {
                reads.Add(url);
                return url == link.Raw(GistLink.Android) ? yaml : url == link.Raw(GistLink.Private) ? encoded : throw new InvalidOperationException();
            }))
        };
        f.mode.SelectedIndex = 6;
        check(1025, AutomationProperties.GetName(f.gist) == "Secret Gist 链接" && f.rows[f.gist].Visibility == Visibility.Visible);
        check(1026, (string)f.fetch.Content == "读取并校验配置");
        check(1056, !f.Ready()); check(1057, !f.fetch.IsEnabled);
        f.gist.Text = link.Page; f.privateKey.Password = password; f.switches.IsChecked = true;
        check(1058, f.fetch.IsEnabled);
        var fetching = f.Fetch(); check(219, !f.Ready()); check(220, f.privateKey.Password == "");
        await f.Fetch(); await fetching;
        check(221, reads.Count(url => url == link.Raw(GistLink.Android)) == 1);
        check(222, !f.loading); check(223, reads.SequenceEqual(new[] { link.Raw(GistLink.Android), link.Raw(GistLink.Private) }));
        check(224, f.pending?.Enabled == 1);
        check(225, f.pending?.Added == 2);
        check(226, Guid.TryParseExact(f.pending?.Token, "N", out _));
        check(227, f.name.Text == "Imported"); check(228, f.region.Text == "SG"); check(230, f.Ready());
        var token = f.pending!.Token;
        var selected = f.Read();
        check(229, f.pending.Region == "SG" && f.pending.Region == selected.Value.Region);
        check(234, selected.Value.Exit == null && selected.Value.Front == null);
        check(236, token.Length == 32 && selected.Value.Imported != null && f.Matches(selected.Id, selected.Value));
        check(231, token == f.pending.Token); check(232, f.name.Text == "Imported");
        check(233, selected.Value.Name == "Imported"); check(235, selected.Value.Region == "SG");
        var summary = Summary(selected.Value);
        check(237, !System.Text.Json.JsonSerializer.Serialize(selected.Value).Contains(link.Page));
        check(248, !System.Text.Json.JsonSerializer.Serialize(selected.Value).Contains(password));
        check(253, !summary.Contains("gist.github.com"));
        check(1059, f.region.Text == "SG"); check(1060, f.Ready()); check(1061, summary.Contains("Imported"));
        check(1064, f.local.Load().Groups.Length == 0);
        f.gist.Text = link.Page + "4";
        check(1065, f.pending == null && !f.Ready() && !File.Exists(Path.Combine(store.Root, "gist-imports", token + ".json")));
        f.gist.Text = link.Page; await f.Fetch();
        check(238, f.Ready() && f.pending?.Added == 0);
        f.mode.SelectedIndex = 0;
        check(1068, f.pending == null && !f.Ready());
        f.mode.SelectedIndex = 6;
        check(1070, f.rows[f.gist].Visibility == Visibility.Visible);
        check(1071, !f.fetch.IsEnabled);
        var saved = new SavedSelection("ManagedChain111111111111", selected.Value with { Name = "Saved Gist" }, link);
        f.mode.SelectedIndex = 0;
        f.Load([], [saved]);
        check(1035, f.mode.SelectedIndex == -1 && !f.Ready());
        check(1036, f.rows.All(pair => pair.Key == f.mode || pair.Value.Visibility == Visibility.Collapsed));
        f.mode.SelectedIndex = 7;
        check(1037, !f.Ready() && f.rows[f.previousChoice].Visibility == Visibility.Visible);
        f.previousChoice.SelectedIndex = 0;
        check(239, f.Read().Value.Name == "Saved Gist");
        check(240, f.Read().Id == saved.Id);
        check(241, f.pending == null && f.Read().Value.Imported != null);
        int before = reads.Count;
        await f.Refetch();
        check(242, reads.Count == before + 1 && reads.Last() == link.Raw(GistLink.Android));
        check(243, f.replacement == saved.Id && f.uid.IsReadOnly);
        check(244, f.name.Text == "Saved Gist" && f.name.IsReadOnly);
        check(245, f.Read().Id == saved.Id);
        check(246, f.pending?.Token != token && f.pending?.Token.Length == 32 && f.Read().Value.Name == "Saved Gist" && f.Read().Id == saved.Id);
        f.mode.SelectedIndex = 7;
        f.previousChoice.SelectedIndex = 0;
        f.Load([]);
        check(1069, !f.Ready() && f.importNote.Text.Contains("原导入配置已不存在"));
        var proxy = Samples.Input(3);
        f.Load(proxy.Sources, [new("static", proxy.Choice with { Region = "US" }, null), new("direct", Samples.Input(5).Choice with { Region = "US" }, null)]);
        f.previousChoice.SelectedIndex = 0;
        check(208, f.Read().Value.Name == proxy.Choice.Name);
        check(209, f.Read().Id == "static");
        check(210, f.Read().Value.Static == proxy.Choice.Static && !f.refetch.IsEnabled);
        f.previousChoice.SelectedIndex = 1;
        check(217, f.Read().Id == "direct");
        check(218, f.Read().Value.Front == null && f.Read().Value.Static != null);
        f.Load([]);
        check(1067, !f.Ready() && f.importNote.Text.Contains("原静态代理已不存在"));
    }
}
