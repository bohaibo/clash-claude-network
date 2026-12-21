using System.IO;
using System.Windows;
using System.Windows.Controls;
using NetworkManager.Core;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Integration;
using NetworkManager.Core.Maintenance;

namespace NetworkManager;

internal sealed partial class SelectionForm
{
    readonly TextBox gist = new();
    readonly PasswordBox privateKey = new();
    readonly CheckBox switches = new() { Content = "恢复远端开关状态" };
    readonly Button fetch = new() { Content = "读取并校验配置" };
    readonly TextBlock importNote = new() { TextWrapping = TextWrapping.Wrap };
    ImportQueue? queue;
    BypassService? local;
    Downloads? downloader;
    ImportSummary? pending;
    bool loading;
    int generation;
    public bool Importing => loading;
    public void EnableImport(LocalStore data)
    {
        if (!HostProtocol.Live) throw new InvalidOperationException();
        queue = new ImportQueue(data.Root, TimeProvider.System);
        local = new BypassService(data.Root);
        downloader = new Downloads();
    }
    public void DiscardImport()
    {
        generation++;
        var old = pending; pending = null;
        if (old != null) queue!.Cancel(old.Token);
        importNote.Text = "";
        fetch.IsEnabled = !loading && !string.IsNullOrWhiteSpace(gist.Text);
        Notify();
    }
    async Task Refetch()
    {
        if (loading || previousChoice.SelectedItem is not SavedSelection { Source: not null } existing) return;
        mode.SelectedIndex = 6;
        replacement = existing.Id;
        uid.Text = existing.Id;
        name.Text = existing.Value.Name;
        gist.Text = existing.Source.Page;
        uid.IsReadOnly = name.IsReadOnly = gist.IsReadOnly = true;
        await Fetch();
    }
    async Task Fetch()
    {
        if (loading || queue == null || downloader == null || local == null || mode.SelectedIndex != 6) return;
        string url = gist.Text.Trim();
        string? key = privateKey.Password.Length == 0 ? null : privateKey.Password;
        bool restore = switches.IsChecked == true;
        privateKey.Clear();
        loading = true;
        try
        {
            DiscardImport();
            int start = generation;
            importNote.Text = "正在读取…";
            var item = await Task.Run(() => queue.Fetch(downloader, new GistLink(url), local.Load().Groups, key, restore));
            if (start != generation) { queue.Cancel(item.Token); return; }
            pending = item;
            if (replacement == null) name.Text = item.Name;
            region.Text = item.Region ?? "";
            importNote.Text = key == null ? "已校验，请核对节点和地区。" :
                $"新增 {item.Added} 组，更新 {item.Updated} 组，启用 {item.Enabled} 组。配置完成后另行确认保存分组。";
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        { importNote.Text = "读取失败，请核对链接、密码和导出文件。"; }
        finally { loading = false; fetch.IsEnabled = !string.IsNullOrWhiteSpace(gist.Text); Notify(); }
    }
    (string Id, Selection Value) ImportChoice()
    {
        if (!Ready()) throw new InvalidDataException();
        var value = queue!.Preview(pending!.Token, local!.Load().Groups) with { Name = Required(name.Text), Region = Required(region.Text).ToUpperInvariant() };
        _ = Topology.Resolve(new Request(value, sources, new([], [], [], []), new()));
        return (replacement ?? Required(uid.Text), value);
    }
    public async Task FinishImport(Window owner, string id)
    {
        if (pending == null) return;
        var summary = pending;
        pending = null;
        var before = local!.Load();
        PrivateGroup[]? edits = null;
        queue!.Consume(summary.Token, before.Groups, (_, groups, link) =>
        {
            WindowsHost.RecordImport(id, link);
            if (summary.Added + summary.Updated > 0) edits = groups;
        });
        if (edits != null && MessageBox.Show(owner, $"已完成导入。另保存 {edits.Length} 个直连分组并更新托管规则？其中 {summary.Enabled} 个启用。", "直连分组",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
        {
            var result = await Task.Run(() => WindowsHost.Groups().Save(before.Revision, edits));
            if (result.Cleanup is { Complete: false }) MessageBox.Show(owner, "已保存分组，连接清理或 DNS 刷新未确认。");
        }
    }
}
