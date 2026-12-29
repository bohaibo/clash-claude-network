using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using NetworkManager.Core.Diagnostics;
using NetworkManager.Core.Integration;
using NetworkManager.Core.Maintenance;
using Path = System.IO.Path;

namespace NetworkManager;

internal sealed partial class LiveWorkspace
{
    readonly StackPanel updateProgressBox = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 12, 0, 4) };
    readonly TextBlock updateProgressLabel = new() { FontSize = 13, FontWeight = FontWeights.SemiBold };
    readonly TextBlock updateProgressPct = new() { FontSize = 12, FontWeight = FontWeights.Medium, HorizontalAlignment = HorizontalAlignment.Right };
    readonly ProgressBar updateProgressBar = new() { Height = 8, Maximum = 100, Margin = new Thickness(0, 6, 0, 4) };
    readonly TextBlock updateProgressHint = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    readonly TextBlock diagNote = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    string latestAvailableTag = "";

    UIElement BuildHelpAndLogsPage() => BuildHelpPage();

    UIElement BuildHelpPage()
    {
        var stack = new StackPanel();

        // Software Update Card with inline progress bar
        var updateCard = new StackPanel();
        var uHeader = new DockPanel();
        var vPill = Pill("当前 v" + Program.Version, "#F0EFEA", "#18181B", "#D7D5CE");
        vPill.Margin = new Thickness(0);
        DockPanel.SetDock(vPill, Dock.Right);
        uHeader.Children.Add(vPill);
        uHeader.Children.Add(TitleText("软件版本与更新"));
        updateCard.Children.Add(uHeader);
        releaseStatus.Text = "启动后会自动检查 GitHub 官方稳定版更新；安装包均使用 ECDSA 签名校验。";
        releaseStatus.FontSize = 13.5;
        releaseStatus.Foreground = BrushOf("TextSecondary", "#52524C");
        releaseStatus.TextWrapping = TextWrapping.Wrap;
        releaseStatus.LineHeight = 21;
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

        // Inline progress panel for checking & launching updater
        var progressHeader = new DockPanel();
        updateProgressPct.Foreground = BrushOf("TextSecondary", "#52524C");
        DockPanel.SetDock(updateProgressPct, Dock.Right);
        progressHeader.Children.Add(updateProgressPct);
        updateProgressLabel.Foreground = BrushOf("TextPrimary", "#141413");
        progressHeader.Children.Add(updateProgressLabel);
        updateProgressHint.Foreground = BrushOf("TextMuted", "#73726B");
        updateProgressBox.Children.Add(progressHeader);
        updateProgressBox.Children.Add(updateProgressBar);
        updateProgressBox.Children.Add(updateProgressHint);
        updateCard.Children.Add(updateProgressBox);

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

        // Advanced tools (self-check, sanitized diagnostics export, legacy encrypted sync)
        var diagPanel = new StackPanel();
        diagPanel.Children.Add(MutedText("检查程序目录权限与后台通信是否正常，或导出不含敏感信息的脱敏诊断包。", new Thickness(0, 0, 0, 10)));
        var advBtns = new WrapPanel();
        selfCheckBtn.Margin = new Thickness(0, 0, 10, 6);
        selfCheckBtn.Click += async (_, _) => await RunSelfCheckAsync();
        ApplyStyle(exportDiagBtn, "SoftAccentButton");
        exportDiagBtn.Margin = new Thickness(0, 0, 10, 6);
        exportDiagBtn.Padding = new Thickness(14, 7, 14, 7);
        exportDiagBtn.Click += async (_, _) => await ExportDiagnosticsAsync();
        var legacySyncBtn = new Button { Content = "旧版密码加密同步向导", Margin = new Thickness(0, 0, 0, 6) };
        ApplyStyle(legacySyncBtn, "SecondaryButton");
        legacySyncBtn.Click += (_, _) => { if (!fixture && !busy) DeviceWindow.Open(owner, data); };
        advBtns.Children.Add(selfCheckBtn);
        advBtns.Children.Add(exportDiagBtn);
        advBtns.Children.Add(legacySyncBtn);
        diagPanel.Children.Add(advBtns);
        selfCheckText.FontSize = 13;
        selfCheckText.Foreground = BrushOf("TextSecondary", "#52524C");
        selfCheckText.TextWrapping = TextWrapping.Wrap;
        selfCheckText.Margin = new Thickness(0, 8, 0, 0);
        diagPanel.Children.Add(selfCheckText);
        diagNote.Foreground = BrushOf("TextMuted", "#73726B");
        diagPanel.Children.Add(diagNote);
        stack.Children.Add(new Expander { Header = "高级工具：环境自检、诊断包与旧版同步", Content = diagPanel, IsExpanded = false });
        return stack;
    }

    void ShowUpdateInlineProgress(string label, string hint, double? percent = null, bool running = true)
    {
        updateProgressBox.Visibility = Visibility.Visible;
        updateProgressLabel.Text = label;
        updateProgressHint.Text = hint;
        updateProgressBar.Tag = running ? "Running" : null;
        if (percent is { } pct)
        {
            updateProgressBar.IsIndeterminate = false;
            UiMotion.AnimateProgress(updateProgressBar, pct);
            updateProgressPct.Text = $"{Math.Clamp((int)Math.Round(pct), 0, 100)}%";
        }
        else
        {
            updateProgressBar.IsIndeterminate = true;
            updateProgressPct.Text = "";
        }
    }

    void HideUpdateInlineProgress()
    {
        updateProgressBar.Tag = null;
        updateProgressBar.IsIndeterminate = false;
        updateProgressBox.Visibility = Visibility.Collapsed;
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

    async Task ExportDiagnosticsAsync()
    {
        if (fixture || busy || activeOps > 0) return;
        exportDiagBtn.IsEnabled = false;
        BeginOp();
        diagNote.Text = "正在生成脱敏诊断包…";
        try
        {
            var state = await ReadRealLocalStateAsync();
            string filePath = await Task.Run(() =>
            {
                var zip = Health.Package(state, DateTimeOffset.UtcNow);
                var folder = Directory.CreateDirectory(liveLogs.Folder(FolderKind.Diagnostics)).FullName;
                string file = Path.Combine(folder, "network-diagnostics.zip");
                string tmp = file + ".tmp";
                File.WriteAllBytes(tmp, zip);
                File.Move(tmp, file, true);
                return folder;
            });
            diagNote.Text = "已生成本机脱敏诊断包 network-diagnostics.zip，未自动上传。";
            try { Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true }); } catch { }
        }
        catch { diagNote.Text = "诊断包生成失败，未上传。"; }
        finally
        {
            EndOp();
            exportDiagBtn.IsEnabled = !busy;
        }
    }

    // Software Update & Self Check
    async Task CheckSoftwareAsync(bool manual)
    {
        if (fixture || checkingSoftware || (!manual && checkedSoftwareOnce)) return;
        checkingSoftware = true;
        checkReleaseBtn.IsEnabled = false;
        updatePill.Visibility = Visibility.Collapsed;
        installReleaseBtn.Visibility = Visibility.Collapsed;
        latestAvailableTag = "";
        releaseStatus.Text = "正在检查软件更新…";
        if (manual) ShowUpdateInlineProgress("正在连接官方发布源…", "检查 GitHub 最新稳定版及发行签名信息", percent: null, running: true);
        try
        {
            var value = await Task.Run(() => new Software(new Downloads(HostProtocol.Live ? WindowsHost.ReadMixedPort() : null),
                Program.Version.Split('-')[0]).Check(default));
            bool available = value.State == "available" &&
                Regex.IsMatch(value.Tag, @"\Av?[0-9]+\.[0-9]+\.[0-9]+\z") &&
                value.Url == "https://github.com/" + Software.Repository + "/releases/tag/" + value.Tag;
            checkedSoftwareOnce = available || value.State is "current" or "unpublished";
            releaseStatus.Text = available ? $"发现新版本 {value.Tag}，点击下方「一键更新到 {value.Tag}」即可自动下载、校验签名并完成安装。\n{value.Notes}" :
                value.State switch { "current" => "当前已是最新稳定版。", "unpublished" => "尚未发布稳定版。", _ => "发布源暂不可访问，稍后可重试。" };
            if (available)
            {
                latestAvailableTag = value.Tag;
                updatePill.Content = $"发现新版 {value.Tag}";
                updatePill.Visibility = Visibility.Visible;
                installReleaseBtn.Content = $"一键更新到 {value.Tag}";
                installReleaseBtn.Visibility = Visibility.Visible;
            }
        }
        catch { checkedSoftwareOnce = false; releaseStatus.Text = "无法检查更新，请稍后重试。"; }
        finally
        {
            if (manual) HideUpdateInlineProgress();
            checkingSoftware = false;
            checkReleaseBtn.IsEnabled = !busy;
        }
    }

    async Task InstallReleaseAsync()
    {
        if (fixture || busy) return;
        string target = latestAvailableTag.Length > 0 ? $" {latestAvailableTag}" : "";
        if (!AppDialog.Confirm(owner,
                $"即将退出主窗口并打开独立更新进度窗口，自动完成：\n• 下载官方{target}安装包\n• 校验 ECDSA 签名与文件哈希\n• 原子替换程序并通过自检\n\n确认立即开始一键更新？",
                "一键更新", DialogTone.Question, "立即更新", "稍后再说"))
            return;
        SetBusy(true, showDock: false);
        ShowUpdateInlineProgress("正在启动独立更新程序…", "主程序即将安全退出，更新窗口将实时显示下载与安装进度", percent: 15, running: true);
        try
        {
            int code = await LiveActions.Execute(14, "", "", _ => true, owner: owner, dock: null);
            if (code == 0)
            {
                ShowUpdateInlineProgress("更新窗口已启动，正在切换…", "请在新弹出的更新窗口中查看实时进度", percent: 100, running: false);
                await Task.Delay(250);
                SetBusy(false, showDock: false);
                owner.Close();
            }
            else
            {
                HideUpdateInlineProgress();
                AppDialog.Info(owner, LiveActions.Result(code), "一键更新", DialogTone.Warning);
            }
        }
        catch
        {
            HideUpdateInlineProgress();
            AppDialog.Info(owner, "无法启动更新，请检查事务记录与网络状态。", "一键更新", DialogTone.Danger);
        }
        finally { SetBusy(false, showDock: false); }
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
