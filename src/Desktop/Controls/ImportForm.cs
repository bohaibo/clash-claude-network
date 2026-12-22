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
    readonly StackPanel importSourceBar = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 2) };
    readonly Button pickLocalBtn = new() { Content = "选择本地配置包 (.nmcfg / .yaml)", Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(14, 7, 14, 7) };
    readonly Button switchGistBtn = new() { Content = "改用 Gist 链接", Padding = new Thickness(12, 7, 12, 7), Visibility = Visibility.Collapsed };
    readonly TextBlock importGistHint = new()
    {
        Text = "或者在下方粘贴 GitHub Secret Gist 链接读取：",
        FontSize = 12.5,
        Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x64, 0x74, 0x8B)),
        Margin = new Thickness(0, 10, 0, 2)
    };
    bool localStaged;
    ImportQueue? queue;
    BypassService? local;
    string? storeRoot;
    Downloads? downloader;
    ImportSummary? pending;
    (string Revision, PrivateGroup[] Groups, int Enabled)? pendingBypassSave;
    bool loading;
    int generation;
    internal bool AutoReadPlainDirect { get; set; }
    public bool Importing => loading;
    internal bool HasPendingBypassSave => pendingBypassSave != null;
    public void EnableImport(LocalStore data)
    {
        if (!HostProtocol.Live) throw new InvalidOperationException();
        queue = new ImportQueue(data.Root, TimeProvider.System);
        storeRoot = data.Root;
        local = new BypassService(data.Root);
        downloader = new Downloads(WindowsHost.ReadMixedPort());
    }
    void InitImportBar()
    {
        if (Application.Current?.TryFindResource("SecondaryButton") is Style sec) switchGistBtn.Style = sec;
        var row = new WrapPanel();
        row.Children.Add(pickLocalBtn);
        row.Children.Add(switchGistBtn);
        importSourceBar.Children.Add(row);
        importSourceBar.Children.Add(importGistHint);
        pickLocalBtn.Click += (_, _) => BrowseLocalFile(Window.GetWindow(this));
        switchGistBtn.Click += (_, _) => { DiscardImport(); UpdateImportModeVisibility(); };
        Children.Add(importSourceBar);
    }
    void UpdateImportModeVisibility()
    {
        bool showImport = simplifiedUi && mode.SelectedIndex == 6;
        importSourceBar.Visibility = showImport ? Visibility.Visible : Visibility.Collapsed;
        pickLocalBtn.Content = localStaged ? "重新选择本地文件" : "选择本地配置包 (.nmcfg / .yaml)";
        switchGistBtn.Visibility = showImport && localStaged ? Visibility.Visible : Visibility.Collapsed;
        importGistHint.Visibility = showImport && !localStaged ? Visibility.Visible : Visibility.Collapsed;
        if (!showImport || !rows.ContainsKey(gist)) return;
        bool showGist = !localStaged;
        bool showLegacy = showGist && legacyCryptoToggle.IsChecked == true;
        rows[gist].Visibility = showGist ? Visibility.Visible : Visibility.Collapsed;
        rows[fetch].Visibility = showGist ? Visibility.Visible : Visibility.Collapsed;
        legacyCryptoToggle.Visibility = showGist ? Visibility.Visible : Visibility.Collapsed;
        rows[privateKey].Visibility = showLegacy ? Visibility.Visible : Visibility.Collapsed;
        rows[switches].Visibility = showLegacy ? Visibility.Visible : Visibility.Collapsed;
        rows[importNote].Visibility = Visibility.Visible;
        rows[name].Visibility = Visibility.Visible;
        rows[region].Visibility = Visibility.Visible;
    }
    public bool BrowseLocalFile(Window? owner)
    {
        if (loading || queue == null || local == null) return false;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择配置包或 YAML 文件",
            Filter = "配置包或 YAML|*.nmcfg;*.json;*.yaml;*.yml|所有文件|*.*"
        };
        bool picked = owner != null ? dialog.ShowDialog(owner) == true : dialog.ShowDialog() == true;
        if (picked) _ = StageLocalFileAsync(dialog.FileName);
        return picked;
    }
    public void DiscardImport() => DiscardImportCore(keepReadOnly: false);
    void DiscardImportCore(bool keepReadOnly)
    {
        generation++;
        localStaged = false;
        var old = pending; pending = null;
        if (old != null) queue!.Cancel(old.Token);
        if (!keepReadOnly) uid.IsReadOnly = name.IsReadOnly = gist.IsReadOnly = false;
        importNote.Text = "";
        fetch.IsEnabled = !loading && !string.IsNullOrWhiteSpace(gist.Text);
        UpdateImportModeVisibility();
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
            DiscardImportCore(keepReadOnly: replacement != null);
            int start = generation;
            importNote.Text = "正在读取…";
            var item = await Task.Run(() => queue.Fetch(downloader, GistLink.Manual(url), local.Load().Groups, key, restore, includePlainDirect: AutoReadPlainDirect));
            if (start != generation) { queue.Cancel(item.Token); return; }
            pending = item;
            if (replacement == null) name.Text = item.Name;
            region.Text = item.Region ?? "";
            importNote.Text = item.Added + item.Updated > 0
                ? $"已校验，含新增 {item.Added} 组 / 更新 {item.Updated} 组直连分组（启用 {item.Enabled} 组）。配置完成后另行确认保存分组。"
                : "已校验，请核对节点和地区。";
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
    public void StageLocalFile(string path) => _ = StageLocalFileAsync(path);
    public async Task StageLocalFileAsync(string path)
    {
        if (loading || queue == null || local == null) return;
        mode.SelectedIndex = 6;
        DiscardImport();
        int start = generation;
        var activeQueue = queue;
        var activeLocal = local;
        loading = true;
        importNote.Text = "正在读取本地配置包…";
        Notify();
        try
        {
            var item = await Task.Run(() =>
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length is <= 0 or > ShareBundle.Limit) throw new InvalidDataException();
                byte[] bytes = File.ReadAllBytes(path);
                return activeQueue.StageLocal(bytes, activeLocal.Load().Groups, switches: true);
            });
            if (start != generation) { activeQueue.Cancel(item.Token); return; }
            pending = item;
            localStaged = true;
            replacement = null;
            name.Text = item.Name;
            region.Text = item.Region ?? "";
            importNote.Text = item.Added + item.Updated > 0
                ? $"已读取本地配置包，含新增 {item.Added} 组 / 更新 {item.Updated} 组直连分组（启用 {item.Enabled} 组）。请核对节点与地区后点击开始一键配置。"
                : "已读取本地配置包，请核对节点与地区后点击开始一键配置。";
            UpdateImportModeVisibility();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            if (start == generation)
                importNote.Text = "无法读取该配置包，请确认文件是有效的 .nmcfg 或 android-clash-meta.yaml。";
        }
        finally
        {
            loading = false;
            fetch.IsEnabled = !string.IsNullOrWhiteSpace(gist.Text);
            Notify();
        }
    }
    public async Task FinishImport(Window owner, string id, bool partialApply = false)
    {
        if (pending == null) return;
        var summary = pending;
        bool hasGroupEdits = summary.Added + summary.Updated > 0;
        if (partialApply && MessageBox.Show(owner,
                "主配置仅部分完成。是否仍继续处理导入来源记录" + (hasGroupEdits ? "和直连分组？" : "？"),
                "确认继续", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            return;
        }
        bool saveGroups = hasGroupEdits && MessageBox.Show(owner,
            $"已完成导入，含新增 {summary.Added} 组 / 更新 {summary.Updated} 组直连分组（启用 {summary.Enabled} 组）。另保存这些直连分组并更新托管规则？",
            "直连分组", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

        pending = null;
        var before = local!.Load();
        PrivateGroup[]? edits = null;
        queue!.ConsumeOptional(summary.Token, before.Groups, (_, groups, link) =>
        {
            if (link != null) WindowsHost.RecordImport(id, link);
            if (saveGroups) edits = groups;
        });
        if (edits != null)
        {
            pendingBypassSave = (before.Revision, edits, summary.Enabled);
            await RetryPendingBypassAsync(owner);
        }
    }
    internal async Task<bool> RetryPendingBypassAsync(Window owner)
    {
        if (pendingBypassSave is not { } job || local == null) return true;
        bool configured = storeRoot != null && File.Exists(Path.Combine(storeRoot, "plan.json"));
        while (true)
        {
            try
            {
                if (configured)
                {
                    var req = new HostMessage(HostMode.Bypass, NetworkManager.Core.Recovery.Identity.Current(), SourceRevision: job.Revision, Groups: job.Groups);
                    var (_, code) = await Task.Run(() => Broker.Send(req, default));
                    if (code == 14)
                    {
                        pendingBypassSave = null;
                        MessageBox.Show(owner, "已保存分组，部分连接清理或 DNS 刷新未确认。");
                        return true;
                    }
                    if (code != 0)
                    {
                        importNote.Text = "直连分组暂未保存，已保留在当前会话中，可稍后重试。";
                        MessageBox.Show(owner, "直连分组保存未完成，待保存的分组仍保留在当前会话中，请稍后重试或打开「临时直连」页保存。");
                        return false;
                    }
                }
                else
                {
                    var result = await Task.Run(() => local.Save(job.Revision, job.Groups));
                    if (result.Cleanup is { Complete: false })
                        MessageBox.Show(owner, "已保存分组，连接清理或 DNS 刷新未确认。");
                }
                pendingBypassSave = null;
                return true;
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                importNote.Text = "已取消管理员授权，直连分组暂未保存（已保留在当前会话中）。";
                if (MessageBox.Show(owner,
                        "已取消管理员授权，直连分组暂未保存。\n待保存的分组仍保留在当前会话中，是否立即重试保存？",
                        "直连分组", MessageBoxButton.YesNo, MessageBoxImage.Information, MessageBoxResult.No) == MessageBoxResult.Yes)
                    continue;
                return false;
            }
        }
    }
}
