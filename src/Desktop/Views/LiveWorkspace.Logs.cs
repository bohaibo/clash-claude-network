using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using NetworkManager.Core.Diagnostics;
using NetworkManager.Core.Integration;
using NetworkManager.Core.Maintenance;
using Path = System.IO.Path;

namespace NetworkManager;

internal sealed partial class LiveWorkspace
{
    readonly CheckBox failedOnly = new() { Content = "仅显示失败或中断", VerticalAlignment = VerticalAlignment.Center };
    readonly Button copySummary = new() { Content = "复制脱敏日志", Margin = new Thickness(14, 0, 0, 0), Padding = new Thickness(10, 5, 10, 5) };
    readonly WrapPanel jobTools = new() { Margin = new Thickness(0, 0, 0, 8), Visibility = Visibility.Collapsed };
    string safeSummary = "";

    (Guid Id, string Label)[] JobChoices(Guid[] ids, bool failures)
    {
        var history = new JobHistory(data.Root);
        var choices = new List<(Guid, string)>();
        foreach (var id in ids)
        {
            try
            {
                var job = history.Load(id);
                string caption = JobDisplay.Summary(job, out bool failed);
                if (!failures || failed) choices.Add((id, caption));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!failures) choices.Add((id, "记录待核实 · " + id.ToString("N")[..8]));
            }
        }
        return choices.ToArray();
    }

    UIElement BuildLogsPage()
    {
        var stack = new StackPanel();
        var panel = new StackPanel();
        ApplyStyle(exportDiagBtn, "SoftAccentButton");
        ApplyStyle(copySummary, "SecondaryButton");
        ApplyStyle(failedOnly, "CompactToggleSwitch");
        var toolbar = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(exportDiagBtn, Dock.Right);
        toolbar.Children.Add(exportDiagBtn);
        logMode.ItemsSource = new[] { "本地健康摘要", "历史网络验收", "最近操作日志", "错误日志", "演练恢复", "重配记录", "性能统计", "存储与清理" };
        logMode.SelectedIndex = 0;
        AutomationProperties.SetName(logMode, "日志类别");
        toolbar.Children.Add(logMode);
        panel.Children.Add(toolbar);
        jobTools.Children.Add(failedOnly);
        jobTools.Children.Add(copySummary);
        panel.Children.Add(jobTools);
        failedOnly.Click += async (_, _) => await ReadLogsAsync();
        copySummary.Click += (_, _) =>
        {
            if (safeSummary.Length == 0) return;
            logNote.Text = UiClipboard.TrySetText(safeSummary)
                ? "已复制操作、状态、阶段与时间，不含原始输出。"
                : "剪贴板正忙，请重试。";
        };

        recordList.Margin = new Thickness(0, 0, 0, 8);
        AutomationProperties.SetName(recordList, "本地历史记录");
        panel.Children.Add(recordList);

        cleanType.ItemsSource = new[] { "性能记录", "旧任务日志", "旧安装包" };
        cleanType.SelectedIndex = 0;
        AutomationProperties.SetName(cleanType, "清理文件类型");
        cleanAge.ItemsSource = new[] { "7 天", "30 天", "90 天", "180 天" };
        cleanAge.SelectedIndex = 1;
        AutomationProperties.SetName(cleanAge, "文件保留时长");
        cleanRow.Margin = new Thickness(0, 0, 0, 8);
        cleanType.Margin = new Thickness(0, 0, 8, 6);
        cleanType.VerticalAlignment = VerticalAlignment.Center;
        cleanAge.Margin = new Thickness(0, 0, 8, 6);
        cleanAge.VerticalAlignment = VerticalAlignment.Center;
        cleanScanBtn.Margin = new Thickness(0, 0, 8, 6);
        cleanScanBtn.VerticalAlignment = VerticalAlignment.Center;
        cleanConfirmBtn.Margin = new Thickness(0, 0, 0, 6);
        cleanConfirmBtn.VerticalAlignment = VerticalAlignment.Center;
        cleanRow.Children.Add(cleanType);
        cleanRow.Children.Add(cleanAge);
        cleanRow.Children.Add(cleanScanBtn);
        cleanRow.Children.Add(cleanConfirmBtn);
        panel.Children.Add(cleanRow);

        routineExpander.Content = routineText;
        routineExpander.Margin = new Thickness(0, 0, 0, 8);
        panel.Children.Add(routineExpander);

        AutomationProperties.SetName(logText, "本地记录详情");
        logText.Background = BrushOf("SurfaceMuted", "#F4F3EF");
        panel.Children.Add(logText);

        var foot = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(openLogDirBtn, Dock.Right);
        openLogDirBtn.Padding = new Thickness(12, 6, 12, 6);
        openLogDirBtn.VerticalAlignment = VerticalAlignment.Center;
        foot.Children.Add(openLogDirBtn);
        logNote.FontSize = 13;
        logNote.Foreground = BrushOf("TextMuted", "#73726B");
        logNote.VerticalAlignment = VerticalAlignment.Center;
        logNote.TextWrapping = TextWrapping.Wrap;
        foot.Children.Add(logNote);
        panel.Children.Add(foot);

        logMode.SelectionChanged += (_, _) => { if (logsLoaded) _ = ReadLogsAsync(); };
        recordList.SelectionChanged += (_, _) => _ = ShowSelectedLogRecordAsync();
        cleanType.SelectionChanged += (_, _) => ResetCleanup();
        cleanAge.SelectionChanged += (_, _) => ResetCleanup();
        cleanScanBtn.Click += async (_, _) => await ScanCleanupAsync();
        cleanConfirmBtn.Click += async (_, _) => await ConfirmCleanupAsync();
        exportDiagBtn.Click += async (_, _) => await ExportDiagnosticsAsync();
        openLogDirBtn.Click += (_, _) => OpenLogFolder();

        stack.Children.Add(Card(panel));
        return stack;
    }

    UIElement BuildHelpAndLogsPage()
    {
        var stack = new StackPanel();
        stack.Children.Add(BuildHelpPage());
        return stack;
    }

    UIElement BuildHelpPage()
    {
        var stack = new StackPanel();

        // Software Update Card
        var updateCard = new StackPanel();
        var uHeader = new DockPanel();
        var vPill = Pill("当前 v" + Program.Version, "#F0EFEA", "#18181B", "#D7D5CE");
        vPill.Margin = new Thickness(0);
        DockPanel.SetDock(vPill, Dock.Right);
        uHeader.Children.Add(vPill);
        uHeader.Children.Add(TitleText("软件版本与更新"));
        updateCard.Children.Add(uHeader);
        releaseStatus.Text = "启动后会自动检查 GitHub 官方稳定版更新；安装包均使用签名校验。";
        releaseStatus.FontSize = 13.5;
        releaseStatus.Foreground = BrushOf("TextSecondary", "#52524C");
        releaseStatus.TextWrapping = TextWrapping.Wrap;
        releaseStatus.Margin = new Thickness(0, 6, 0, 12);
        updateCard.Children.Add(releaseStatus);
        var uBtns = new WrapPanel();
        checkReleaseBtn.Margin = new Thickness(0, 0, 10, 6);
        installReleaseBtn.Margin = new Thickness(0, 0, 10, 6);
        exportZipBtn.Margin = new Thickness(0, 0, 0, 6);
        uBtns.Children.Add(checkReleaseBtn);
        uBtns.Children.Add(installReleaseBtn);
        uBtns.Children.Add(exportZipBtn);
        updateCard.Children.Add(uBtns);
        packageNote.FontSize = 13;
        packageNote.Foreground = BrushOf("TextMuted", "#73726B");
        packageNote.TextWrapping = TextWrapping.Wrap;
        packageNote.Margin = new Thickness(0, 6, 0, 0);
        updateCard.Children.Add(packageNote);
        checkReleaseBtn.Click += async (_, _) => await CheckSoftwareAsync(true);
        installReleaseBtn.Click += async (_, _) => await InstallReleaseAsync();
        exportZipBtn.Click += async (_, _) => await ExportPackageAsync();
        stack.Children.Add(Card(updateCard));

        // Beginner FAQ Card
        var faqCard = new StackPanel();
        faqCard.Children.Add(TitleText("新手常见问题"));
        faqCard.Children.Add(MutedText("展开查看每一步的原因和处理方式。", new Thickness(0, 3, 0, 10)));
        (string Q, string A)[] faqs =
        [
            ("配置之前需要准备什么？", "1. Windows 11 64 位电脑；\n2. 已安装并打开 Clash Verge Rev，启用了服务模式；\n3. 已导入你的订阅，且至少有一个可用的海外节点。"),
            ("为什么配置和验收时会短暂断网？", "为了确认防漏流防火墙确实有效，程序会模拟一次内核关闭和节点切换来验证「断网保护」是否生效。整个过程约 1–2 分钟，完成后自动恢复。"),
            ("为什么提示配置完成后要重启电脑？", "禁用系统全局 IPv6 和修改区域格式后，Windows 需要重启一次才能让所有系统组件和软件完全按新设置生效。"),
            ("不想用了，怎么彻底还原电脑？", "打开左侧「快照与恢复」，选中标有「首次恢复点」的那一行，点击「恢复选中的快照」并确认，重启电脑即可回到配置前的状态。"),
            ("为什么不能右键「以管理员身份运行」？", "出于安全设计，主界面只用普通权限打开；只有真正修改网络或防火墙时才会弹出 Windows 授权框。这样既更安全，也能正确读写你的普通用户目录。")
        ];
        foreach (var (q, a) in faqs)
        {
            faqCard.Children.Add(new Expander
            {
                Header = q,
                Content = MutedText(a),
                Margin = new Thickness(0, 0, 0, 8),
                IsExpanded = false
            });
        }
        stack.Children.Add(Card(faqCard));

        // Logs & Diagnostics (collapsed by default inside Help & Troubleshooting)
        var logsExp = new Expander
        {
            Header = "运行日志、诊断包与旧文件清理",
            Content = BuildLogsPage(),
            Margin = new Thickness(0, 0, 0, 12),
            IsExpanded = false
        };
        logsExp.Expanded += (_, _) => { if (!fixture && !logsLoaded) _ = ReadLogsAsync(); };
        stack.Children.Add(logsExp);

        // Advanced tools (self-check + legacy encrypted sync)
        var diagPanel = new StackPanel();
        diagPanel.Children.Add(MutedText("检查程序目录权限与后台通信是否正常，不联网也不修改系统设置。", new Thickness(0, 0, 0, 10)));
        var advBtns = new WrapPanel();
        selfCheckBtn.Margin = new Thickness(0, 0, 10, 6);
        selfCheckBtn.Click += async (_, _) => await RunSelfCheckAsync();
        var legacySyncBtn = new Button { Content = "旧版密码加密同步向导", Margin = new Thickness(0, 0, 0, 6) };
        ApplyStyle(legacySyncBtn, "SecondaryButton");
        legacySyncBtn.Click += (_, _) => { if (!fixture && !busy) DeviceWindow.Open(owner, data); };
        advBtns.Children.Add(selfCheckBtn);
        advBtns.Children.Add(legacySyncBtn);
        diagPanel.Children.Add(advBtns);
        selfCheckText.FontSize = 13;
        selfCheckText.Foreground = BrushOf("TextSecondary", "#52524C");
        selfCheckText.TextWrapping = TextWrapping.Wrap;
        selfCheckText.Margin = new Thickness(0, 10, 0, 0);
        diagPanel.Children.Add(selfCheckText);
        stack.Children.Add(new Expander { Header = "高级工具：环境自检与旧版加密同步", Content = diagPanel, IsExpanded = false });
        return stack;
    }

    // Logs & Diagnostics (real local data)
    IReadOnlySet<Guid> ProtectedRecordIds()
    {
        var keep = new HashSet<Guid>();
        var drill = LiveActions.FindPendingDrill(data.Root);
        if (drill != Guid.Empty) keep.Add(drill);
        if (File.Exists(Path.Combine(data.Root, "verification.json")))
        {
            try { keep.Add(new Evidence(data.Root).Latest().Id); } catch { }
        }
        return keep;
    }

    async Task<LocalState> ReadRealLocalStateAsync()
    {
        LocalState state;
        try { state = await readAcceptance(); }
        catch
        {
            bool hasPlanFile = await Task.Run(() => File.Exists(Path.Combine(data.Root, "plan.json")));
            state = new LocalState(false, hasPlanFile, DateTimeOffset.UtcNow, null, "", false, [], new(), null, Stale: true);
        }
        var pendingTopics = new List<Topic>();
        var p = await Task.Run(() => LiveActions.InspectPending(data.Root));
        if (p != null)
        {
            pendingTopics.Add(p.Index switch
            {
                9 => Topic.RulesRecovery,
                10 => Topic.SettingsRecovery,
                11 => Topic.Drill,
                _ => Topic.Restore
            });
        }
        return state with { Pending = pendingTopics.ToArray() };
    }

    static string FormatAuditSummary(AuditRun run)
    {
        string sourceLabel = run.Simulated ? "离线历史样例" : "本机网络验收";
        var lines = new List<string>
        {
            run.At.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") + "  ·  " + sourceLabel,
            string.Join("   ", run.Reports.Select(r => NetworkManager.Core.Diagnostics.Lab.Label(r.Stage) + (r.Passed ? " ✓" : " ×")))
        };
        if (run.Failed is { } failure) lines.Add("未通过 · " + NetworkManager.Core.Diagnostics.Lab.Label(failure));
        else if (run.Coverage() == Coverage.Connectivity) lines.Add("只检查了连通性，不代表完整网络验收。故障演练未测试。");
        if (run.Reports.LastOrDefault(r => r.Network != null)?.Network is { } net)
        {
            static string Tool(ToolState? status) => status switch { ToolState.Missing => "未安装，未测", ToolState.Passed => "通过", null => "未测", _ => "失败" };
            string dns = net.Check is "runtime" or "domestic" or "egress" ? "未测" : $"{net.DnsPassed}/6";
            lines.Add($"DNS {dns}    UDP 尝试 {net.Attempts.Length} 次    Git {Tool(net.Git)}    npm {Tool(net.Npm)}");
            if (net.GitAttempts?.Length > 1 || net.NpmAttempts?.Length > 1)
                lines.Add($"Git 尝试 {net.GitAttempts?.Length} 次    npm 尝试 {net.NpmAttempts?.Length} 次");
            if (!net.Passed) lines.Add("检查中止 · " + (net.Check switch
            {
                "runtime" => "运行配置",
                "domestic" => "国内访问",
                "egress" => "出口",
                "dns" => "DNS 报文",
                "fake_ip" => "Fake-IP",
                "ipv6" => "IPv6",
                "tools" => "工具",
                "udp_egress" => "UDP 路由或地区",
                _ => "未核实"
            }));
        }
        return string.Join("\n", lines);
    }

    void ResetCleanup()
    {
        pendingCleanup = Guid.Empty;
        cleanConfirmBtn.IsEnabled = false;
    }

    async Task ReadLogsAsync()
    {
        int mode = logMode.SelectedIndex, stamp = ++logGen;
        recordGen++;
        jobTools.Visibility = mode == 2 ? Visibility.Visible : Visibility.Collapsed;
        bool failures = mode == 2 && failedOnly.IsChecked == true;
        copySummary.IsEnabled = false;
        safeSummary = "";
        logsLoaded = true;
        routineExpander.Visibility = mode == 3 ? Visibility.Visible : Visibility.Collapsed;
        routineText.Clear();
        recordList.ItemsSource = null;
        recordList.Visibility = Visibility.Collapsed;
        cleanRow.Visibility = mode == 7 ? Visibility.Visible : Visibility.Collapsed;
        ResetCleanup();
        logNote.Text = "数据仅保存在本机 .local 目录中，不会自动上传。";
        logText.Text = "正在读取…";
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
            currentRecordKind = openLogKind = folder;
            openLogPathOverride = null;
            bool dirExists = folder != null && await Task.Run(() => Directory.Exists(liveLogs.Folder(folder.Value)));
            if (stamp != logGen) return;
            openLogDirBtn.IsEnabled = dirExists;

            if (folder != null && mode != 6)
            {
                var loaded = await Task.Run(() =>
                {
                    string crash = "";
                    string routine = "";
                    bool rootExists = false;
                    if (mode == 3)
                    {
                        var crashParts = new List<string>();
                        foreach (var (file, label) in new[] { ("worker-failure.json", "后台工作进程"), ("deployment-failure.json", "配置发布"), ("broker-failure.json", "桌面通信") })
                        {
                            string path = Path.Combine(data.Root, file);
                            if (!File.Exists(path)) continue;
                            try
                            {
                                var content = File.ReadAllText(path);
                                crashParts.Add($"【{label}异常 · {file}】\n{content}");
                            }
                            catch { crashParts.Add($"【{label}异常 · {file}】（无法读取）"); }
                        }
                        crash = string.Join("\n\n", crashParts);
                        var latest = liveLogs.Recent(FolderKind.Jobs).FirstOrDefault();
                        string jobTail = latest == Guid.Empty ? "暂无常规任务日志。" : liveLogs.Read(FolderKind.Jobs, latest);
                        routine = crash.Length > 0 ? crash + "\n\n--- 最近任务日志 ---\n" + jobTail : jobTail;
                        rootExists = crash.Length > 0 && Directory.Exists(data.Root);
                    }
                    var ids = liveLogs.Recent(folder.Value).Take(mode == 5 ? 8 : 400).ToArray();
                    var choices = mode == 2 ? JobChoices(ids, failures) : null;
                    return (crash, routine, rootExists, ids, choices);
                });
                if (stamp != logGen) return;

                if (mode == 3)
                {
                    routineText.Text = loaded.routine;
                    if (!openLogDirBtn.IsEnabled && loaded.rootExists)
                    {
                        openLogPathOverride = data.Root;
                        openLogDirBtn.IsEnabled = true;
                    }
                }
                logRecords = loaded.choices?.Select(row => row.Id).ToArray() ?? loaded.ids;
                if (logRecords.Length == 0)
                {
                    logText.Text = failures ? "最近 400 条记录中没有失败或中断的任务。" : loaded.crash.Length > 0 ? loaded.crash : "暂无此类本机记录。";
                    return;
                }
                recordList.Visibility = Visibility.Visible;
                recordList.ItemsSource = loaded.choices?.Select(row => row.Label).ToArray() ?? logRecords.Select((id, idx) => (idx == 0 ? "最新" : "记录 " + (idx + 1)) + "   ·   " + id.ToString("N")[..8]).ToArray();
                recordList.SelectedIndex = 0;
                return;
            }
            if (mode == 0)
            {
                var state = await ReadRealLocalStateAsync();
                string summary = string.Join("\n", Health.Summarize(state, DateTimeOffset.UtcNow).Select(r => r.Label + "    " + r.Title)) + "\n" + Health.Limit;
                if (stamp == logGen) logText.Text = summary;
                return;
            }
            string text = await Task.Run(() =>
            {
                var stats = liveStorage.Inspect();
                var m = stats.Performance;
                if (mode == 6) return $"操作 {m.Operations}   样本 {m.Samples}   无效 {m.Invalid}   {(m.Limited ? "已截断" : "")}\n" +
                    string.Join("\n", m.Groups.Select(row => $"{row.Action} / {(row.Stage == "config.build" ? "生成候选" : row.Stage)}   平均 {row.Mean:F2} ms   P95 {row.P95:F2} ms   失败 {row.Failed}   取消 {row.Cancelled}"));
                string[] labels = ["性能", "任务", "安装包", "恢复点（仅统计）", "恢复与验收（仅统计）", "浏览器（仅统计）", "其他（仅统计）"];
                return string.Join("\n", stats.Rows.Select(r => $"{labels[(int)r.Category]}    {r.Count} 个文件    {r.Bytes:N0} 字节")) +
                    $"\n跳过 {stats.Skipped} 项。仅清理预览清单中的过期文件，不经过回收站。";
            });
            if (stamp == logGen) logText.Text = text;
        }
        catch { if (stamp == logGen) logText.Text = "记录缺失或损坏，状态待核实。"; }
    }

    async Task ShowSelectedLogRecordAsync()
    {
        int i = recordList.SelectedIndex;
        if (i < 0 || i >= logRecords.Length || currentRecordKind == null) return;
        int stamp = ++recordGen;
        safeSummary = "";
        copySummary.IsEnabled = false;
        string safe = "";
        var id = logRecords[i];
        var kind = currentRecordKind.Value;
        logText.Text = "正在读取记录…";
        try
        {
            string content = await Task.Run(() =>
            {
                if (kind == FolderKind.Jobs)
                {
                    var job = new JobHistory(data.Root).Load(id);
                    safe = JobDisplay.SafeLog(job, liveLogs.Events(id));
                    string raw = liveLogs.Read(kind, id);
                    return raw.Length == 0 ? safe : safe + "\n\n" + raw;
                }
                if (kind == FolderKind.Audits)
                {
                    var scope = liveLogs.Scope(id);
                    return scope switch
                    {
                        Coverage.Legacy => "旧版记录，范围待核对，不代表完整网络验收。",
                        Coverage.Partial => "部分阶段记录，不代表完整网络验收。\n" + liveLogs.Read(kind, id),
                        _ => FormatAuditSummary(liveLogs.AuditRecord(id))
                    };
                }
                return liveLogs.Read(kind, id);
            });
            if (stamp != recordGen) return;
            safeSummary = safe;
            copySummary.IsEnabled = safe.Length > 0;
            logText.Text = string.IsNullOrEmpty(content) ? "缺少记录内容，待核实。" : content;
        }
        catch { if (stamp == recordGen) logText.Text = "记录不可核实。"; }
    }

    async Task ScanCleanupAsync()
    {
        if (fixture || busy || activeOps > 0) return;
        ResetCleanup();
        int typeIdx = cleanType.SelectedIndex;
        int ageIdx = cleanAge.SelectedIndex;
        cleanScanBtn.IsEnabled = false;
        BeginOp();
        try
        {
            var preview = await Task.Run(() => liveStorage.Preview(
                new[] { Bucket.Performance, Bucket.Jobs, Bucket.Packages }[typeIdx],
                new[] { 7, 30, 90, 180 }[ageIdx]));
            pendingCleanup = preview.Token;
            cleanConfirmBtn.IsEnabled = !busy && pendingCleanup != Guid.Empty;
            logText.Text = preview.Files.Length == 0 ? "没有符合条件的过期文件。" : string.Join("\n", preview.Files.Select(f => $"{f.Name}  {f.Bytes:N0} 字节"));
            logNote.Text = $"将直接删除 {preview.Files.Length} 项，跳过 {preview.Skipped} 项。预览 5 分钟内有效。";
        }
        catch { logNote.Text = "扫描失败，请重新预览。"; }
        finally
        {
            EndOp();
            cleanScanBtn.IsEnabled = !busy;
        }
    }

    async Task ConfirmCleanupAsync()
    {
        if (fixture || busy || activeOps > 0 || pendingCleanup == Guid.Empty) return;
        if (!ConfirmDialog("永久删除预览清单中的过期文件？不会经过回收站。")) return;
        var token = pendingCleanup;
        ResetCleanup();
        cleanScanBtn.IsEnabled = false;
        cleanConfirmBtn.IsEnabled = false;
        BeginOp();
        try
        {
            var result = await Task.Run(() => liveStorage.Confirm(token));
            await ReadLogsAsync();
            logNote.Text = $"已删除 {result.Count} 个文件，释放 {result.Bytes:N0} 字节。" + (result.Incomplete ? "操作中断，请重新预览。" : "清理完成。");
        }
        catch { logNote.Text = "未开始清理，请确认任务已结束并重新预览。"; }
        finally
        {
            EndOp();
            cleanScanBtn.IsEnabled = !busy;
            cleanConfirmBtn.IsEnabled = !busy && pendingCleanup != Guid.Empty;
        }
    }

    async Task ExportDiagnosticsAsync()
    {
        if (fixture || busy || activeOps > 0) return;
        exportDiagBtn.IsEnabled = false;
        BeginOp();
        try
        {
            var state = await ReadRealLocalStateAsync();
            bool dirExists = await Task.Run(() =>
            {
                var zip = Health.Package(state, DateTimeOffset.UtcNow);
                var folder = Directory.CreateDirectory(liveLogs.Folder(FolderKind.Diagnostics)).FullName;
                string file = Path.Combine(folder, "network-diagnostics.zip");
                string tmp = file + ".tmp";
                File.WriteAllBytes(tmp, zip);
                File.Move(tmp, file, true);
                return Directory.Exists(folder);
            });
            openLogKind = FolderKind.Diagnostics;
            openLogPathOverride = null;
            openLogDirBtn.IsEnabled = dirExists;
            logNote.Text = "已生成本机脱敏诊断包 network-diagnostics.zip，未自动上传。";
        }
        catch { logNote.Text = "诊断包生成失败，未上传。"; }
        finally
        {
            EndOp();
            exportDiagBtn.IsEnabled = !busy;
        }
    }

    void OpenLogFolder()
    {
        if (fixture) return;
        try
        {
            var path = openLogPathOverride ?? (openLogKind != null ? liveLogs.Folder(openLogKind.Value) : null);
            if (path != null && Directory.Exists(path)) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch { logNote.Text = "无法打开该目录。"; }
    }

    // Software Update & Self Check
    async Task CheckSoftwareAsync(bool manual)
    {
        if (fixture || checkingSoftware || (!manual && checkedSoftwareOnce)) return;
        checkingSoftware = true;
        checkReleaseBtn.IsEnabled = false;
        updatePill.Visibility = Visibility.Collapsed;
        installReleaseBtn.Visibility = Visibility.Collapsed;
        releaseStatus.Text = "正在检查软件更新…";
        try
        {
            var value = await new Software(new Downloads(HostProtocol.Live ? WindowsHost.ReadMixedPort() : null), Program.Version.Split('-')[0]).Check(default);
            bool available = value.State == "available" &&
                Regex.IsMatch(value.Tag, @"\Av?[0-9]+\.[0-9]+\.[0-9]+\z") &&
                value.Url == "https://github.com/" + Software.Repository + "/releases/tag/" + value.Tag;
            checkedSoftwareOnce = available || value.State is "current" or "unpublished";
            releaseStatus.Text = available ? $"发现新版本 {value.Tag}，可点击下方按钮退出并安装签名更新。\n{value.Notes}" :
                value.State switch { "current" => "当前已是最新稳定版。", "unpublished" => "尚未发布稳定版。", _ => "发布源暂不可访问，稍后可重试。" };
            if (available)
            {
                updatePill.Content = $"发现新版 {value.Tag}";
                updatePill.Visibility = Visibility.Visible;
                installReleaseBtn.Visibility = Visibility.Visible;
            }
        }
        catch { checkedSoftwareOnce = false; releaseStatus.Text = "无法检查更新，请稍后重试。"; }
        finally { checkingSoftware = false; checkReleaseBtn.IsEnabled = !busy; }
    }

    async Task InstallReleaseAsync()
    {
        if (fixture || busy) return;
        SetBusy(true);
        try
        {
            int code = await LiveActions.Execute(14, "", "", ConfirmDialog, owner: owner, dock: dock);
            if (code == 0) { MessageBox.Show(owner, "即将退出并检查签名更新。", "网络配置中心"); SetBusy(false); owner.Close(); }
            else MessageBox.Show(owner, LiveActions.Result(code), "网络配置中心");
        }
        catch { MessageBox.Show(owner, "无法启动更新，请检查事务记录与网络状态。", "网络配置中心"); }
        finally { SetBusy(false); }
    }

    async Task ExportPackageAsync()
    {
        if (fixture || busy || activeOps > 0) return;
        try { journal.Available(); }
        catch { packageNote.Text = "请先恢复未完成的操作。"; return; }
        var target = new Microsoft.Win32.SaveFileDialog { FileName = $"NetworkManager-{Program.Version}-win-x64.zip", Filter = "ZIP 文件|*.zip" };
        if (target.ShowDialog(owner) != true) return;
        exportZipBtn.IsEnabled = false;
        BeginOp();
        packageNote.Text = "正在核对程序文件并打包…";
        try
        {
            var bytes = await Task.Run(() => new PortableFiles(AppContext.BaseDirectory, () => true, () => true).Package());
            using (var file = new FileStream(target.FileName, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await file.WriteAsync(bytes);
            }
            packageNote.Text = "已生成纯净便携 ZIP 安装包，未包含任何本机配置或隐私数据。";
        }
        catch { packageNote.Text = "未能生成安装包，请检查文件完整性并选择新的文件名。"; }
        finally
        {
            EndOp();
            exportZipBtn.IsEnabled = !busy;
        }
    }

    async Task RunSelfCheckAsync()
    {
        if (fixture || busy || activeOps > 0) return;
        selfCheckBtn.IsEnabled = false;
        BeginOp();
        selfCheckText.Text = "正在检查…";
        try
        {
            var check = await Program.Inspect(data);
            selfCheckText.Text = $"{(check.Passed ? "自检通过" : "自检未通过")}  ·  {check.ElapsedMs} ms\n" +
                $"便携目录：本地读写正常\n独立进程通信：{(check.Channel ? "握手通过" : "未通过")}\n系统操作限制：{(check.Restricted ? "逐项授权" : "未通过")}";
        }
        catch { selfCheckText.Text = "自检失败，请检查目录权限后重试。"; }
        finally
        {
            EndOp();
            selfCheckBtn.IsEnabled = !busy;
        }
    }
}
