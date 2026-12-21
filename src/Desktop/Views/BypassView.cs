using System.IO;
using System.Windows;
using System.Windows.Controls;
using NetworkManager.Core;
using NetworkManager.Core.Maintenance;
using NetworkManager.Core.Integration;

namespace NetworkManager;

public partial class MainWindow
{
    bool LiveGroups => HostProtocol.Live && !smoke;
    readonly BypassService bypass;
    BypassView? saved;
    void ReloadGroups(object sender, RoutedEventArgs e) => LoadGroups();
    void LoadGroups(string? selected = null)
    {
        try
        {
            saved = bypass.Load();
            GroupList.ItemsSource = saved.Groups.Select(g => (g.Enabled ? "开启" : "关闭") + "  ·  " + g.Name).ToArray();
            GroupList.SelectedIndex = selected == null ? (saved.Groups.Length > 0 ? 0 : -1) : Array.FindIndex(saved.Groups, g => g.Id == selected);
            ShowGroup();
            GroupNotice.Foreground = SystemColors.ControlTextBrush;
            GroupNotice.Text = $"已保存 {saved.Groups.Length} / 30 组，启用 {saved.Groups.Count(g => g.Enabled)} 组。" +
                (LiveGroups ? "保存会更新本机已托管的规则。" : "只用于一键配置样例。");
        }
        catch
        {
            saved = null;
            GroupList.ItemsSource = null;
            ShowGroup();
            GroupNotice.Text = "无法读取分组，已保留文件并停止写入。";
        }
    }
    PrivateGroup? Selected() => GroupList.SelectedIndex is int i && i >= 0 && i < saved?.Groups.Length ? saved.Groups[i] : null;
    void ShowGroup()
    {
        var item = Selected();
        RemoveGroup.IsEnabled = item != null;
        GroupTitle.Text = item?.Name ?? "";
        GroupNote.Text = item?.Note ?? "";
        GroupOn.IsChecked = item?.Enabled ?? false;
        GroupAddresses.Text = string.Join(Environment.NewLine, item?.Ips ?? []);
        GroupHosts.Text = string.Join(Environment.NewLine, item?.Domains ?? []);
        GroupApps.Text = string.Join(Environment.NewLine, item?.Processes ?? []);
    }
    void SelectGroup(object sender, SelectionChangedEventArgs e) => ShowGroup();
    void NewGroup(object sender, RoutedEventArgs e)
    {
        GroupList.SelectedIndex = -1;
        ShowGroup();
        GroupTitle.Focus();
    }
    void ShowCleanup(CleanupReport? report)
    {
        if (report is not { Complete: false }) return;
        GroupNotice.Foreground = System.Windows.Media.Brushes.DarkOrange;
        GroupNotice.Text = "规则已保存。" + (!report.Available ? "无法核实连接清理结果。" : $"{report.Failed} 条清理失败。") +
            (report.DnsFlushed ? "" : "DNS 缓存刷新未确认。");
    }
    async Task CommitGroups(string action)
    {
        if (busy || saved == null) return;
        var selected = Selected();
        var list = saved.Groups.ToList();
        string? id = selected?.Id;
        if (action == "save")
        {
            id ??= "custom-" + Guid.NewGuid().ToString("N")[..10];
            var group = new PrivateGroup(id, GroupTitle.Text, GroupOn.IsChecked == true, GroupAddresses.Text.Split('\n'),
                GroupHosts.Text.Split('\n'), GroupApps.Text.Split('\n'), GroupNote.Text);
            if (selected == null) list.Add(group); else list[GroupList.SelectedIndex] = group;
        }
        else if (action == "disable") list = list.Select(g => g with { Enabled = false }).ToList();
        else if (action == "delete" && selected != null)
        {
            if (!smoke && !LiveGroups && MessageBox.Show(this, "删除已选的样例分组？", "临时直连", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            list.Remove(selected);
            id = null;
        }
        else return;
        if (LiveGroups && MessageBox.Show(this, (action switch { "delete" => "删除已选分组", "disable" => "关闭全部分组", _ => "保存直连分组" }) +
            "并更新本机托管规则？受影响的连接可能中断。", "临时直连", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        busy = true;
        DirectPanel.IsEnabled = false;
        try
        {
            string revision = saved.Revision;
            var result = await Task.Run(() => (LiveGroups ? WindowsHost.Groups() : bypass).Save(revision, list));
            LoadGroups(id);
            ShowCleanup(result.Cleanup);
            ChangeMode(this, null!);
        }
        catch (InvalidDataException) { GroupNotice.Text = "保存失败。请检查名称、数量和保护范围。如清单已变化，请刷新。"; }
        catch { GroupNotice.Text = "无法保存，请检查分组格式及文件占用后重试。"; }
        finally { busy = false; DirectPanel.IsEnabled = true; }
    }
    async Task VerifyGroups()
    {
        var ids = new List<int>();
        void Check(int id, bool result) { if (!result) throw new InvalidDataException($"V1-{id:D4}"); ids.Add(id); }
        await CommitGroups("save");
        var prior = bypass.Load();
        if (!prior.Groups.Single().Enabled) throw new InvalidDataException();
        GroupTitle.Text = "编辑中";
        var external = await bypass.Save(prior.Revision, [prior.Groups.Single() with { Name = "更新版本" }]);
        await CommitGroups("save");
        Check(343, saved?.Revision == prior.Revision && bypass.Load().Groups.Single().Name == "更新版本");
        LoadGroups();
        Check(346, saved?.Revision == external.State.Revision);
        await CommitGroups("disable");
        Check(347, bypass.Load().Groups.All(g => !g.Enabled));
        ShowCleanup(new(0, 2, true, false));
        Check(344, GroupNotice.Text.Contains("2 条清理失败") && GroupNotice.Text.Contains("DNS 缓存刷新未确认"));
        Check(345, GroupNotice.Foreground == System.Windows.Media.Brushes.DarkOrange);
        data.Save("group-checks.json", System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(ids));
    }
    async void SaveGroup(object sender, RoutedEventArgs e) => await CommitGroups("save");
    async void DeleteGroup(object sender, RoutedEventArgs e) => await CommitGroups("delete");
    async void DisableGroups(object sender, RoutedEventArgs e) => await CommitGroups("disable");
}
