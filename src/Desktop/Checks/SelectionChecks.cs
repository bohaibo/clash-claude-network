using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Automation;
using System.Windows.Controls;
using NetworkManager.Core;
using NetworkManager.Core.Configuration;

namespace NetworkManager;

internal sealed partial class SelectionForm
{
    public static async Task Verify(LocalStore store, Window owner)
    {
        var ids = new SortedSet<int>();
        void Check(int id, bool ok)
        {
            if (!ok) throw new InvalidDataException($"V1-{id:D4}");
            ids.Add(id);
        }
        ApplyReview.Verify(owner, Check);
        await JobDock.Verify(owner, store, Check);
        await LiveActions.VerifyRecovery(owner, store, Check);
        UpdatePanel.Verify(store, Check);
        var f = new SelectionForm();
        Check(1017, f.mode.Items.Count == 8 && f.mode.Items.Cast<string>().Distinct().Count() == 8);
        bool Visible(FrameworkElement item) => f.rows[item].Visibility == Visibility.Visible;
        static Subscription Sub(string id, params string[] names)
        {
            var sample = Samples.Input(1).Sources[0];
            var nodes = sample.Profile["proxies"]!.AsArray();
            while (nodes.Count > names.Length) nodes.RemoveAt(nodes.Count - 1);
            while (nodes.Count < names.Length) nodes.Add(nodes[0]!.DeepClone());
            for (int i = 0; i < names.Length; i++) nodes[i]!["name"] = names[i];
            sample.Profile["proxy-groups"]![0]!["proxies"] = System.Text.Json.JsonSerializer.SerializeToNode(names);
            return sample with { Id = id, Name = "Source " + id };
        }
        for (int i = 0; i < 6; i++)
        {
            var sample = Samples.Input(i);
            f.mode.SelectedIndex = i;
            f.Load(sample.Sources);
            if (f.password.Password.Length != 0 || f.front.SelectedItem != null || f.exit.SelectedItem != null) throw new InvalidDataException();
            var choice = sample.Choice;
            f.name.Text = choice.Name;
            f.exit.SelectedItem = choice.Exit?.Node;
            f.front.SelectedItem = choice.Front?.Node;
            f.endpoint.Text = "11.22.33.44:8900";
            f.region.Text = Topology.Resolve(sample).RegionHint;
            var (id, selection) = f.Read();
            if (selection != (choice with { Region = f.region.Text }) || (i == 0 && id != "a") ||
                Topology.Resolve(sample with { Choice = selection }).Node != Topology.Resolve(sample).Node) throw new InvalidDataException();
            f.password.Password = "fixture";
        }
        f.mode.SelectedIndex = 0;
        f.Load([Sub("saved", "Exact JP", "Unknown"), Sub("other", "Exact JP")]);
        f.exitSource.SelectedValue = "saved";
        f.exit.SelectedIndex = 0;
        f.region.Text = "US";
        f.Load([Sub("other", "Exact JP"), Sub("saved", "Unknown", "Exact JP")]);
        Check(196, f.Read().Value.Exit == new Pick("saved", "Exact JP"));
        Check(199, f.region.Text == "US");
        f.exit.SelectedIndex = 0;
        f.region.Text = "HK";
        f.Load([Sub("saved", "Unknown", "Exact JP")]);
        Check(201, f.Read().Value.Region == "HK");
        f.exit.SelectedIndex = 1;
        var approved = f.Read();
        Check(912, approved.Id == "saved" && approved.Value.Exit == new Pick("saved", "Exact JP") &&
            approved.Value.Region == "JP" && LiveActions.RequestFor(1, approved.Id).Confirmation == "APPLY");
        Check(247, f.Matches(approved.Id, approved.Value));
        f.region.Text = "US";
        Check(249, !f.Matches(approved.Id, approved.Value));
        f.Load([Sub("saved", "Other JP"), Sub("other", "Exact JP")]);
        Check(195, (string?)f.exitSource.SelectedValue == "saved" && f.exit.SelectedIndex < 0);
        Check(194, !f.Ready() && !f.Matches(approved.Id, approved.Value));
        var req = LiveActions.RequestFor(1, approved.Id);
        Check(329, approved.Id == "saved" && approved.Value.Exit == new Pick("saved", "Exact JP") &&
            req.Action == Operation.Apply && req.Confirmation == "APPLY" && !f.Matches(approved.Id, approved.Value));
        f.Reset();
        f.Load([Sub("offline", "Node A", "Node B", "Node C")]);
        Check(1016, f.mode.SelectedIndex == 0);
        f.search.Text = "Node B";
        Check(917, f.exit.Items.Count == 1);
        Check(918, f.count.Text == "1 / 3 个节点");
        f.search.Clear();
        Check(919, f.count.Text == "3 / 3 个节点");
        Check(920, f.exit.SelectionMode == SelectionMode.Single);
        Check(921, AutomationProperties.GetName(f.exit) == "选择精确节点");
        f.exit.SelectedIndex = 1;
        Check(922, (string?)f.exit.SelectedItem == "Node B");
        foreach (var (key, expected) in new[] { (Key.Down, "Node C"), (Key.Down, "Node A"), (Key.End, "Node C"), (Key.Home, "Node A"), (Key.Left, "Node C") })
        {
            Check(926, f.Move(key) && (string?)f.exit.SelectedItem == expected);
            Check(928, KeyboardNavigation.GetTabNavigation(f.exit) == KeyboardNavigationMode.Once);
        }
        Check(929, !f.Move(Key.Tab));
        var host = new Window { Owner = owner, Content = f, ShowInTaskbar = false, ShowActivated = false, Opacity = 0, Height = 470, Width = 540 };
        host.Show();
        try
        {
            f.mode.Focus();
            f.mode.SelectedIndex = 1;
            Check(1038, FocusManager.GetFocusedElement(host) == f.mode);
            f.mode.SelectedIndex = 0;
            var many = Sub("many", "Node A");
            var proxies = many.Profile["proxies"]!.AsArray();
            for (int n = 1; n < 35; n++)
            {
                var item = proxies[0]!.DeepClone();
                item["name"] = "Node " + n + " JP"; proxies.Add(item);
            }
            f.Reset();
            f.Load([many]);
            f.exitSource.SelectedValue = "many";
            host.UpdateLayout();
            f.Move(Key.End); host.UpdateLayout();
            var last = (ListBoxItem)f.exit.ItemContainerGenerator.ContainerFromIndex(34);
            Check(927, last.IsSelected && FocusManager.GetFocusedElement(host) == last);
            var scroll = (ScrollViewer)System.Windows.Media.VisualTreeHelper.GetChild(
                System.Windows.Media.VisualTreeHelper.GetChild(f.exit, 0), 0);
            double offset = scroll.VerticalOffset;
            f.region.Text = "HK"; host.UpdateLayout();
            Check(923, FocusManager.GetFocusedElement(host) == last && last.IsSelected);
            Check(924, offset > 0 && scroll.VerticalOffset == offset);
            f.search.Text = "Node A"; host.UpdateLayout();
            Check(925, f.exit.ItemContainerGenerator.IndexFromContainer(last) < 0 && !f.Ready());
        }
        finally { host.Close(); }
        f.Reset();
        f.Load([Sub("a", "Shared JP", "Unknown"), Sub("b", "Shared", "Unknown")]);
        f.exitSource.SelectedValue = "a";
        Check(931, !Visible(f.region));
        Check(932, !f.Ready());
        f.exit.SelectedIndex = 0;
        Check(933, f.region.Text == "JP");
        Check(934, f.Ready());
        f.exitSource.SelectedValue = "b";
        Check(937, !Visible(f.region) && !f.Ready());
        f.exit.SelectedIndex = 0;
        Check(938, !f.Ready());
        f.region.Text = "US";
        Check(939, f.Ready());
        var picked = f.Read();
        Check(940, f.Matches(picked.Id, picked.Value));
        Check(941, picked.Id == "b" && picked.Value.Exit?.Subscription == "b");
        Check(942, picked.Value.Region == "US");
        Check(943, picked.Value.Exit?.Node == "Shared");
        f.Load([Sub("only", "Entry", "Exit JP", "Unknown") with { Name = "双节点 1" }]);
        f.mode.SelectedIndex = 1;
        Check(1040, (string?)f.frontSource.SelectedValue == "only");
        Check(1041, (string?)f.exitSource.SelectedValue == "only");
        Check(1042, f.name.Text == "双节点 2");
        Check(1043, f.front.SelectedIndex < 0 && f.exit.SelectedIndex < 0 && !f.Ready());
        f.front.SelectedIndex = f.exit.SelectedIndex = 0;
        Check(1044, !f.Ready());
        f.region.Text = "US";
        f.exit.SelectedIndex = 1;
        Check(1045, f.region.Text == "JP");
        Check(1077, f.region.Text == "JP");
        Check(1046, f.Ready());
        Check(1047, Summary(f.Read().Value).Contains("Entry → Exit JP"));
        f.exit.SelectedIndex = 2;
        Check(200, f.region.Text == "");
        f.Load([Sub("front", "First HK", "First JP"), Sub("exit", "Second SG")]);
        f.frontSource.SelectedValue = "front"; f.front.SelectedIndex = 0;
        f.exitSource.SelectedValue = "exit"; f.exit.SelectedIndex = 0;
        Check(1007, (string?)f.front.SelectedItem == "First HK");
        Check(1008, f.front.Items.Contains("First JP"));
        Check(1009, !f.exit.Items.Contains("Second US"));
        Check(1010, (string?)f.exit.SelectedItem == "Second SG");
        f.Load([Sub("front", "Entry HK"), Sub("exit", "Exit SG")]);
        f.frontSource.SelectedValue = "front"; f.front.SelectedIndex = 0;
        f.exitSource.SelectedValue = "exit"; f.exit.SelectedIndex = 0;
        f.name.Text = "My chain";
        Check(177, f.region.Text == "SG" && f.Ready());
        Check(426, !Summary(f.Read().Value).Contains("null"));
        Check(427, Summary(f.Read().Value).Contains("电脑 → Entry HK → Exit SG → 目标网站"));
        Check(428, !f.rows.Keys.Any(k => k is CheckBox && Visible(k)));
        Check(429, Visible(f.region) && AutomationProperties.GetName(f.region) == "出口地区代码");
        Check(430, f.region.Text == "SG");
        var chain = f.Read().Value;
        Check(178, chain.Exit?.Node == "Exit SG" && chain.Region == "SG");
        Check(179, chain.Name == "My chain" && chain.Front?.Node == "Entry HK");
        Check(180, Summary(chain).Contains("Entry HK → Exit SG"));
        Check(181, Summary(chain).Contains("国外连接节点 My chain"));
        var ipc = new NetworkManager.Core.Integration.HostMessage(
            NetworkManager.Core.Integration.HostMode.Operation,
            NetworkManager.Core.Recovery.Identity.Current(),
            LiveActions.RequestFor(1, "exit"),
            chain,
            "exit",
            SourceRevision: new string('a', 64));
        Check(542, ipc.NeedsAdmin() &&
            NetworkManager.Core.Integration.HostProtocol.RolesMatch(ipc, NetworkManager.Core.Recovery.Identity.Current(), false, true) &&
            NetworkManager.Core.Integration.HostProtocol.Authorize(ipc, NetworkManager.Core.Recovery.Identity.Current(), false, true) == NetworkManager.Core.Integration.HostProtocol.Live &&
            ipc.ToString() == "Operation" &&
            ipc.Choice?.Front?.Node == "Entry HK" && ipc.Choice?.Exit?.Node == "Exit SG" && ipc.Choice?.Region == "SG");
        f.mode.SelectedIndex = 2;
        f.frontSource.SelectedValue = "front"; f.front.SelectedIndex = 0;
        f.exitSource.SelectedValue = "exit"; f.exit.SelectedIndex = 0;
        Check(182, f.Ready());
        Check(183, f.Read().Value.Front?.Automatic == true);
        Check(184, Summary(f.Read().Value).Contains("automatic → Exit SG"));
        f.mode.SelectedIndex = 1;
        f.front.SelectedIndex = -1;
        Check(185, !f.Ready());
        f.front.SelectedItem = "Missing";
        Check(186, !f.Ready());
        f.front.SelectedIndex = 0; f.name.Text = "Saved chain";
        f.mode.SelectedIndex = 0;
        f.exitSource.SelectedValue = "front"; f.search.Text = "Entry"; f.exit.SelectedIndex = 0;
        Check(187, f.Read().Value.Front == null);
        f.mode.SelectedIndex = 1;
        Check(188, f.Read().Value.Exit?.Node == "Exit SG" && f.region.Text == "SG" && f.name.Text == "Saved chain");
        f.name.Text = "Another chain"; f.region.Text = "US";
        f.mode.SelectedIndex = 0;
        Check(189, f.Read().Value.Exit == new Pick("front", "Entry HK"));
        Check(190, f.region.Text == "HK" && f.search.Text == "Entry");
        Check(191, f.Read().Value is { Front: null, Exit.Node: "Entry HK" });
        f.mode.SelectedIndex = 1;
        Check(192, f.name.Text == "Another chain" && f.region.Text == "US" && f.Read().Value.Front?.Node == "Entry HK");
        Check(193, f.Read().Value.Exit?.Node == "Exit SG");
        f.Load([Sub("replacement", "Exit SG")]);
        f.mode.SelectedIndex = 0;
        Check(197, f.exit.SelectedIndex < 0);
        Check(198, f.region.Text == "");
        f.Load([Sub("front", "Entry HK")]);
        f.mode.SelectedIndex = 3;
        Check(1023, Visible(f.endpoint));
        Check(1024, Visible(f.front));
        f.front.SelectedIndex = 0; f.region.Text = "US"; f.endpoint.Text = "93.184.215.1:1080";
        f.account.Password = "test";
        Check(202, !f.Ready());
        f.password.Password = "test-secret";
        Check(203, f.Ready());
        var saved203 = f.endpoint.Text;
        f.endpoint.Text = "https://192.0.2.8:8443";
        if (f.Ready() || !f.endpointNote.Text.Contains("公网 IPv4")) throw new InvalidDataException();
        if (!f.PasteAddress("http://user:secret@192.0.2.8:443") || f.endpoint.Text != "" ||
            f.endpointNote.Text.Contains("secret") || f.Ready()) throw new InvalidDataException();
        f.endpoint.Text = saved203;
        if (!f.Ready() || f.endpointNote.Text != "") throw new InvalidDataException();
        var proxy = f.Read().Value;
        if (!Summary(proxy).Contains("自动执行完整网络验收") || !Summary(proxy).Contains("短暂中断")) throw new InvalidDataException();
        Check(204, proxy.Front?.Node == "Entry HK");
        Check(205, proxy.Front?.Subscription == "front");
        Check(206, proxy.Static?.Port == 1080);
        Check(207, !Summary(proxy).Contains("test-secret"));
        Check(252, !Summary(proxy).Contains(f.password.Password));
        f.mode.SelectedIndex = 5;
        Check(1027, Visible(f.endpoint));
        Check(1028, !Visible(f.front));
        Check(1029, !Visible(f.exit));
        if (f.account.Password != "" || f.password.Password != "") throw new InvalidDataException();
        Check(543, !Summary(proxy).Contains("test-secret") && !(proxy.Static?.ToString() ?? "").Contains("test-secret") &&
            !proxy.ToString().Contains("test-secret") && f.account.Password == "" && f.password.Password == "");
        f.name.Text = "Manual direct";
        Check(1048, !f.Ready());
        Check(1049, f.PasteAddress(" https://93.184.215.1:8443 ") && f.endpoint.Text == "https://93.184.215.1:8443");
        Check(1053, !f.Ready());
        f.region.Text = "US";
        Check(1054, f.Ready());
        var saved1054 = f.endpoint.Text;
        f.endpoint.Text = "https://192.0.2.8:8443";
        if (f.Ready() || !f.endpointNote.Text.Contains("公网 IPv4")) throw new InvalidDataException();
        if (!f.PasteAddress("http://user:secret@192.0.2.8:443") || f.endpoint.Text != "" ||
            f.endpointNote.Text.Contains("secret") || f.Ready()) throw new InvalidDataException();
        f.endpoint.Text = saved1054;
        if (!f.Ready() || f.endpointNote.Text != "") throw new InvalidDataException();
        var direct = f.Read().Value;
        Check(1050, direct.Static?.Protocol == "https");
        Check(1051, direct.Static?.Address == "93.184.215.1");
        Check(1052, direct.Static?.Port == 8443);
        Check(1055, Summary(direct).Contains("UDP"));
        Check(211, f.Ready());
        Check(212, direct.Name == "Manual direct");
        Check(214, Topology.Resolve(Samples.Input(5) with { Choice = direct }).Source["x-portable-chain"]!["direct"]!.GetValue<bool>());
        Check(213, direct.Exit == null && direct.Front == null);
        Check(215, direct.Front == null);
        Check(216, Summary(direct).Contains("电脑 → https://93.184.215.1:8443（拒绝 UDP） → 目标网站"));
        f.mode.SelectedIndex = 0;
        f.mode.SelectedIndex = 5;
        Check(1066, f.account.Password == "" && f.password.Password == "" && f.endpoint.Text == "" && !f.Ready());
        f.mode.SelectedIndex = 0;
        Check(1030, Visible(f.exit));
        Check(1031, !Visible(f.endpoint));
        f.mode.SelectedIndex = 1;
        Check(1032, Visible(f.front));
        Check(1033, Visible(f.exit));
        Check(1034, !Visible(f.endpoint));
        Check(1039, f.Children.Contains(f.rows[f.mode]));
        // Subscription info pseudo-nodes must be filtered from exit and front dropdowns.
        string[] realNodes = ["SG-01", "JP-01"];
        string[] infoNodes = ["\U0001F1E6\U0001F1F1 剩余流量：100.00 GB", "\U0001F1E6\U0001F1F1 距离下次重置剩余：15 天", "\U0001F1E6\U0001F1F1 套餐到期：2099-12-31", "\U0001F1E6\U0001F1F1 官网：example.invalid"];
        var subWithInfo = Sub("info", [..realNodes, ..infoNodes]);
        f.mode.SelectedIndex = 0;
        f.Load([subWithInfo]);
        f.exitSource.SelectedValue = "info";
        if (!f.exit.Items.Cast<string>().SequenceEqual(realNodes)) throw new InvalidDataException("Info pseudo-nodes leaked into exit picker");
        f.mode.SelectedIndex = 1;
        f.Load([subWithInfo]);
        f.frontSource.SelectedValue = "info";
        var frontNames = f.frontUnified.Items.Cast<FrontOption>().Where(o => !o.Automatic).Select(o => o.Name).ToArray();
        if (!frontNames.SequenceEqual(realNodes)) throw new InvalidDataException("Info pseudo-nodes leaked into front picker");
        var subOnlyInfo = Sub("only-info", infoNodes);
        f.mode.SelectedIndex = 0;
        f.Load([subOnlyInfo]);
        f.exitSource.SelectedValue = "only-info";
        if (!f.exit.Items.Cast<string>().SequenceEqual(infoNodes)) throw new InvalidDataException("All-info fallback missing");
        await VerifyImport(store, Check);
        store.Save("selection-checks.json", System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(ids));
    }
}
