using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using NetworkManager.Core.Diagnostics;
using static NetworkManager.Core.CatalogViewModel;
using AuditLab = NetworkManager.Core.Diagnostics.Lab;

namespace NetworkManager;

public partial class MainWindow
{
    readonly AuditLab diagnostics;
    Guid? pendingDrill;
    Guid pendingCleanup;
    Guid[] records = [];
    FolderKind? openKind, recordKind;
    int generation;
    int recordStamp;
    int guideReads;

    async void ReadPolicies(object sender, RoutedEventArgs args)
    {
        if (smoke || !NetworkManager.Core.Integration.HostProtocol.Live || !PolicyRead.IsEnabled) return;
        PolicyRead.IsEnabled = false;
        PolicyRows.Children.Clear();
        PolicyNote.Text = "正在读取本地记录…";
        try { ShowPolicies(await Task.Run(NetworkManager.Core.Integration.WindowsHost.BrowserRecords)); }
        catch { PolicyNote.Text = "策略或安装记录不可读取，运行状态未验证。"; }
        finally { PolicyRead.IsEnabled = true; }
    }
    void ShowPolicies(params NetworkManager.Core.Integration.BrowserStatus[] rows)
    {
        PolicyRows.Children.Clear();
        PolicyNote.Text = "以下只显示策略和安装记录，真实浏览器运行效果未验证。";
        foreach (var row in rows)
        {
            string name = row.Browser + " WebRTC ";
            string text = name + "策略 · " + (row.Policy ? "已配置" : "未配置") + "\n" + name + "配置 · " + (row.Configured ? "已配置" : "未完成");
            if (row.Browser != "Firefox")
            {
                string state = row.Installation switch { "installed" => "已安装", "disabled" => "有扩展已停用", "partial" => $"仅 {row.Installed}/{row.Profiles}", "no_profiles" => "无用户目录", "missing" => "未安装", _ => "待核实" };
                text += "\n安装记录 · " + state;
            }
            PolicyRows.Children.Add(new TextBlock { Text = text, ToolTip = "安装记录 · " + row.Installed + "/" + row.Profiles, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 6) });
            if (row.Help != "") PolicyRows.Children.Add(new TextBlock { Text = row.Help, TextWrapping = TextWrapping.Wrap });
        }
    }
    void SetupDiagnostics()
    {
        AuditCases.ItemsSource = AuditLab.Cases.Select(c => c.Label).ToArray();
        AuditCases.SelectedIndex = 0;
        CleanType.ItemsSource = new[] { "性能记录", "旧任务日志", "旧安装包" };
        CleanType.SelectedIndex = 0;
        Age.ItemsSource = new[] { "7 天", "30 天", "90 天", "180 天" };
        Age.SelectedIndex = 1;
        LogMode.ItemsSource = new[] { "本地健康摘要", "历史网络验收", "最近操作控制台", "错误日志", "演练恢复", "重配记录", "性能统计", "存储与清理" };
        LogMode.SelectedIndex = 0;
    }
    void ShowDiagnostics(string group)
    {
        generation++;
        AuditPanel.Visibility = IntegrationMore.Visibility = group == "EFGHO" ? Visibility.Visible : Visibility.Collapsed;
        LogPanel.Visibility = group == "BOP" ? Visibility.Visible : Visibility.Collapsed;
        TopicHelp.Visibility = group == "AQ" ? Visibility.Visible : Visibility.Collapsed;
        GuideStatus.Visibility = TopicHelp.Visibility;
        if (group == "AQ") RefreshGuide(diagnostics.State);
        if (group == "BOP") RefreshLogs();
        if (group is "" or "EFGHO") ShowLatest();
    }
    void RefreshGuide(Func<LocalState> read)
    {
        guideReads++;
        try { ShowAcceptance(read(), GuideStatus); }
        catch { GuideStatus.Text = "历史样例待核实"; GuideStatus.Foreground = System.Windows.Media.Brushes.DarkGoldenrod; }
    }
    void Recommend(IEnumerable<Finding> findings)
    {
        Recommendations.Children.Clear();
        var actions = findings.Where(r => r.Priority is Priority.Bad or Priority.Warning or Priority.Blocked).Take(5).ToArray();
        HealthLink.Content = actions.Length == 0 ? "打开演练  →" : $"{actions.Length} 项待查看  →";
        foreach (var item in actions)
        {
            var button = new Button { Content = item.Title + " · " + item.Label, Margin = new Thickness(0, 6, 6, 0) };
            button.Click += (_, _) => Nav.SelectedItem = Pages.Single(p => p.Groups == item.Destination);
            Recommendations.Children.Add(button);
        }
    }
    internal static void ShowAcceptance(LocalState state, params TextBlock[] labels)
    {
        var history = Health.Summarize(state, DateTimeOffset.UtcNow).FirstOrDefault(r => r.Topic == Topic.History);
        bool pending = state.Pending.Length != 0;
        bool ok = history?.Priority == Priority.Historical && !pending;
        string message = pending ? (state.Pending.Contains(Topic.Drill) ? "TUN 演练待恢复" : "操作待恢复") :
            !state.Configured ? "未配置" :
            state.Last == null ? "本次配置未验收" :
            state.Last.At < state.AppliedAt ? "本次配置未验收，历史记录早于本次配置" :
            state.Last.Revision != state.Revision ? "本次配置未验收，配置或规则已变化" :
            state.Last.Version != Audit.Version ? "旧版记录，范围待核对" :
            history?.Priority == Priority.Bad ? "验收未通过" :
            history?.Priority == Priority.Warning ? "上次完整验收超过 24 小时" :
            ok ? "完整网络验收通过" :
            state.Last.Coverage() == Coverage.Connectivity && state.Last.Passed(state.Revision, Audit.Version, state.Simulated) ?
                "连通性检查通过，不代表完整网络验收" : "网络未验收，证据不完整或待核实";
        foreach (var label in labels)
        {
            label.Text = (state.Simulated ? "样例 · " : "") + message;
            label.Foreground = ok ? System.Windows.Media.Brushes.DarkGreen : pending ? System.Windows.Media.Brushes.DarkRed : System.Windows.Media.Brushes.DarkGoldenrod;
        }
    }
    void ShowLatest()
    {
        try
        {
            pendingDrill = diagnostics.Pending().Select(id => (Guid?)id).FirstOrDefault();
            RetryGuard.Visibility = pendingDrill is Guid pending && diagnostics.CanRetry(pending) ? Visibility.Visible : Visibility.Collapsed;
            RunAudit.IsEnabled = !pendingDrill.HasValue;
            var run = diagnostics.Last();
            Recommend(run == null && pendingDrill == null ? [] : Health.Summarize(diagnostics.State(), DateTimeOffset.UtcNow));
            ShowAcceptance(new LocalState(run != null, run != null, DateTimeOffset.UtcNow, null, run?.Revision ?? "", true,
                pendingDrill == null ? [] : [Topic.Drill], new(), run), PriorityText, AuditState);
            if (run == null && pendingDrill == null) PriorityText.Text = AuditState.Text = "尚未运行验收样例";
            AuditDetails.Text = run == null ? "选择场景后运行。样例记录与真实验收隔离。" : diagnostics.Summary(run);
            if (pendingDrill != null)
                AuditDetails.Text = (RetryGuard.Visibility == Visibility.Visible ? "已报告恢复失败" : "等待看护确认") +
                    $" · .local/tun-drills/{pendingDrill:N}\n" + AuditDetails.Text;
        }
        catch
        {
            RetryGuard.Visibility = Visibility.Collapsed;
            Recommend([]);
            RunAudit.IsEnabled = false;
            PriorityText.Text = AuditState.Text = "历史样例不可核实，请查看日志。";
            AuditDetails.Text = "";
        }
    }
    async Task<bool> RunAuditAsync(bool recover = false)
    {
        if (busy) return false;
        busy = true;
        Nav.IsEnabled = AuditPanel.IsEnabled = IntegrationMore.IsEnabled = false;
        int selected = AuditCases.SelectedIndex;
        var retry = pendingDrill;
        try
        {
            AuditState.Text = recover ? "正在恢复样例…" : "正在准备离线验收…";
            AuditDetails.Text = "";
            await Task.Run(() =>
            {
                using var lease = data.Acquire();
                if (recover) diagnostics.Retry(retry!.Value);
                else diagnostics.Run(AuditLab.Cases[selected].Scenario, p =>
                {
                    Dispatcher.Invoke(() => AuditState.Text = $"{p.Number} / {p.Total}   {AuditLab.Label(p.Stage)}");
                });
            });
            ShowLatest();
            if (recover) AuditState.Text = "样例已恢复，请重新运行完整验收。";
            return true;
        }
        catch { ShowLatest(); AuditState.Text = "未能完成样例，请检查恢复记录。"; return false; }
        finally { busy = false; Nav.IsEnabled = AuditPanel.IsEnabled = IntegrationMore.IsEnabled = true; }
    }
    private async void AuditClick(object sender, RoutedEventArgs args) => await RunAuditAsync();
    private async void RetryGuardClick(object sender, RoutedEventArgs args) => await RunAuditAsync(true);
    private void GoLogs(object sender, RoutedEventArgs args)
    {
        Nav.SelectedItem = Pages.Single(p => p.Groups == "BOP");
        LogText.Focus();
        LogText.BringIntoView();
    }
    private void GoRules(object sender, RoutedEventArgs args) => Nav.SelectedItem = Pages.Single(p => p.Groups == "KL");
    private void LogChanged(object sender, SelectionChangedEventArgs args)
    {
        if (LogPanel.IsVisible) RefreshLogs();
    }
    private void RefreshLog(object sender, RoutedEventArgs args) => RefreshLogs();
    private void ResetClean(object sender, SelectionChangedEventArgs args)
    {
        pendingCleanup = Guid.Empty;
        CleanConfirm.IsEnabled = false;
    }
    private void SetFolder(FolderKind? kind, bool? exists = null)
    {
        openKind = kind;
        OpenLogs.IsEnabled = kind != null && (exists ?? Directory.Exists(diagnostics.Logs.Folder(kind.Value)));
    }
    private async void RefreshLogs() => await ReadLogs();
    private async Task ReadLogs(Func<string>? read = null)
    {
        int mode = LogMode.SelectedIndex, stamp = ++generation;
        recordStamp++;
        int old = RecordList.SelectedIndex;
        Guid? prior = old >= 0 && old < records.Length ? records[old] : null;
        Routine.Visibility = mode == 3 ? Visibility.Visible : Visibility.Collapsed;
        RoutineText.Clear();
        if (mode == 3) Routine.IsExpanded = false;
        RecordList.ItemsSource = null;
        RecordList.Visibility = Visibility.Collapsed;
        CleanRow.Visibility = mode == 7 ? Visibility.Visible : Visibility.Collapsed;
        CleanConfirm.IsEnabled = false; pendingCleanup = Guid.Empty;
        LogNote.Text = "仅保存在独立样例目录中。";
        LogText.Text = "正在读取…";
        try
        {
            FolderKind? folder = mode switch
            {
                1 => FolderKind.Audits,
                2 => FolderKind.Jobs,
                3 => FolderKind.Errors,
                4 => FolderKind.Drills,
                5 => FolderKind.Reconfigure,
                6 => FolderKind.Performance,
                _ => null
            };
            recordKind = folder;
            SetFolder(folder, false);
            if (folder != null && mode != 6)
            {
                (Guid[] ids, string routine, bool folderExists) LoadListing()
                {
                    string routineText = "";
                    if (mode == 3)
                    {
                        var latest = diagnostics.Logs.Recent(FolderKind.Jobs).FirstOrDefault();
                        routineText = latest == Guid.Empty ? "暂无常规日志。" : diagnostics.Logs.Read(FolderKind.Jobs, latest);
                    }
                    var list = diagnostics.Logs.Recent(folder.Value).Take(mode == 5 ? 8 : 400).ToArray();
                    return (list, routineText, Directory.Exists(diagnostics.Logs.Folder(folder.Value)));
                }
                var loaded = smoke ? LoadListing() : await Task.Run(LoadListing);
                if (stamp != generation) return;
                SetFolder(folder, loaded.folderExists);
                if (mode == 3) RoutineText.Text = loaded.routine;
                records = loaded.ids;
                if (records.Length == 0) { LogText.Text = "暂无此类样例记录。"; return; }
                RecordList.Visibility = Visibility.Visible;
                RecordList.ItemsSource = records.Select((id, i) => (i == 0 ? "最新" : "记录 " + (i + 1)) + "   ·   " + id.ToString("N")[..8]).ToArray();
                RecordList.SelectedIndex = prior.HasValue ? Math.Max(0, Array.IndexOf(records, prior.Value)) : 0;
                return;
            }
            var result = await Task.Run(() =>
            {
                bool folderExists = folder != null && Directory.Exists(diagnostics.Logs.Folder(folder.Value));
                if (read != null) return (read(), folderExists);
                if (mode == 0)
                {
                    var state = diagnostics.State();
                    return (string.Join("\n", Health.Summarize(state, DateTimeOffset.UtcNow).Select(r => r.Label + "    " + r.Title)) + "\n" + Health.Limit, folderExists);
                }
                var stats = diagnostics.Storage.Inspect();
                var m = stats.Performance;
                if (mode == 6) return ($"操作 {m.Operations}   样本 {m.Samples}   无效 {m.Invalid}   {(m.Limited ? "已截断" : "")}\n" +
                    string.Join("\n", m.Groups.Select(row => $"{row.Action} / {(row.Stage == "config.build" ? "生成候选" : row.Stage)}   平均 {row.Mean:F2} ms   P95 {row.P95:F2} ms   失败 {row.Failed}   取消 {row.Cancelled}")), folderExists);
                string[] labels = ["性能", "任务", "安装包", "恢复点（仅统计）", "恢复与验收（仅统计）", "浏览器（仅统计）", "其他（仅统计）"];
                return (string.Join("\n", stats.Rows.Select(r => $"{labels[(int)r.Category]}    {r.Count} 个文件    {r.Bytes:N0} 字节")) +
                    $"\n跳过 {stats.Skipped} 项。只清理预览中的样例文件，不经过回收站。", folderExists);
            });
            if (stamp == generation)
            {
                SetFolder(folder, result.folderExists);
                LogText.Text = result.Item1;
            }
        }
        catch { if (stamp == generation) LogText.Text = "资料缺失或损坏，状态待核实。"; }
    }
    private async void RecordChanged(object sender, SelectionChangedEventArgs args)
    {
        int i = RecordList.SelectedIndex;
        if (i < 0 || i >= records.Length || recordKind == null) return;
        var id = records[i]; var kind = recordKind.Value;
        int stamp = generation, currentRecord = ++recordStamp;
        if (!smoke) LogText.Text = "正在读取…";
        try
        {
            string LoadDetail()
            {
                if (kind == FolderKind.Audits)
                {
                    var scope = diagnostics.Logs.Scope(id);
                    return scope switch
                    {
                        Coverage.Legacy => "旧版记录，范围待核对，不代表完整网络验收。",
                        Coverage.Partial => "部分阶段记录，不代表完整网络验收。\n" + diagnostics.Logs.Read(kind, id),
                        _ => diagnostics.Summary(diagnostics.Logs.AuditRecord(id))
                    };
                }
                return diagnostics.Logs.Read(kind, id);
            }
            var text = smoke ? LoadDetail() : await Task.Run(LoadDetail);
            if (stamp != generation || currentRecord != recordStamp) return;
            LogText.Text = text == "" ? "缺少记录，待核实。" : text;
        }
        catch
        {
            if (stamp == generation && currentRecord == recordStamp) LogText.Text = "记录不可核实。";
        }
    }
    private async void ExportClick(object sender, RoutedEventArgs args) => await ExportDiagnostics(diagnostics.Export);
    private async Task ExportDiagnostics(Func<string> export)
    {
        if (busy) return;
        busy = true; LogPanel.IsEnabled = Nav.IsEnabled = false;
        try
        {
            generation++;
            await Task.Run(() =>
            {
                var file = export();
                if (!string.Equals(file, Path.Combine(diagnostics.Logs.Folder(FolderKind.Diagnostics), "network-diagnostics.zip"), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException();
                using var zip = System.IO.Compression.ZipFile.OpenRead(file);
                if (zip.Entries.Count != 2 || zip.GetEntry("summary.txt") is not { Length: > 0 } ||
                    zip.GetEntry("diagnostics.json") is not { Length: > 0 }) throw new InvalidDataException();
            });
            SetFolder(FolderKind.Diagnostics, true);
            LogNote.Text = "已生成 network-diagnostics.zip，未上传。";
        }
        catch { LogNote.Text = "诊断包生成失败，未上传。"; }
        finally { busy = false; LogPanel.IsEnabled = Nav.IsEnabled = true; }
    }
    private void OpenLogFolder(object sender, RoutedEventArgs args)
    {
        if (smoke || openKind == null) return;
        try
        {
            var path = diagnostics.Logs.Folder(openKind.Value);
            if (!Directory.Exists(path)) throw new DirectoryNotFoundException();
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch { LogNote.Text = "无法打开该样例目录。"; }
    }
    private async void ScanClick(object sender, RoutedEventArgs args) => await ScanCleanup();
    private async Task ScanCleanup()
    {
        if (busy) return;
        busy = true; LogPanel.IsEnabled = Nav.IsEnabled = false;
        int type = CleanType.SelectedIndex, age = Age.SelectedIndex;
        try
        {
            generation++;
            CleanConfirm.IsEnabled = false;
            var preview = await Task.Run(() => diagnostics.Storage.Preview(new[] { Bucket.Performance, Bucket.Jobs, Bucket.Packages }[type], new[] { 7, 30, 90, 180 }[age]));
            pendingCleanup = preview.Token; CleanConfirm.IsEnabled = pendingCleanup != Guid.Empty;
            LogText.Text = preview.Files.Length == 0 ? "没有符合条件的样例文件。" : string.Join("\n", preview.Files.Select(f => $"{f.Name}  {f.Bytes:N0} 字节"));
            LogNote.Text = $"将直接删除 {preview.Files.Length} 项，跳过 {preview.Skipped} 项。预览 5 分钟有效。";
        }
        catch { LogNote.Text = "扫描失败，请重新预览。"; }
        finally { busy = false; LogPanel.IsEnabled = Nav.IsEnabled = true; }
    }
    private async void CleanClick(object sender, RoutedEventArgs args) =>
        await CleanPreview(() => MessageBox.Show(this, "永久删除预览清单中的样例文件？", "清理样例", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes);
    private async Task CleanPreview(Func<bool> confirm)
    {
        if (busy || pendingCleanup == Guid.Empty || !confirm()) return;
        var token = pendingCleanup;
        busy = true; LogPanel.IsEnabled = Nav.IsEnabled = CleanConfirm.IsEnabled = false;
        try
        {
            var result = await Task.Run(() => diagnostics.Storage.Confirm(token));
            await ReadLogs();
            LogNote.Text = $"已删除 {result.Count} 个文件，释放 {result.Bytes:N0} 字节。" + (result.Incomplete ? "操作中断，请重新预览。" : "清理完成。");
        }
        catch { LogNote.Text = "未开始清理，请确认任务已结束并重新预览。"; }
        finally { pendingCleanup = Guid.Empty; busy = false; LogPanel.IsEnabled = Nav.IsEnabled = true; }
    }
}
