using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using NetworkManager.Core.Integration;
using NetworkManager.Core.Maintenance;
using Path = System.IO.Path;

namespace NetworkManager;

internal sealed partial class LiveWorkspace
{
    UIElement BuildNetworkAndRulesPage()
    {
        var stack = new StackPanel();

        // Card 1: Acceptance status + compact 2-column action strip
        var auditCard = new StackPanel();
        auditCard.Children.Add(TitleText("网络验收与连通性"));
        auditCard.Children.Add(MutedText("配置写入与实际联网验收分开记录。建议在首次配置、系统更新或网络异常后跑一次完整验收。", new Thickness(0, 3, 0, 4)));
        auditCard.Children.Add(acceptanceView);
        auditCard.Children.Add(new Border { Height = 1, Background = BrushOf("SidebarBorder", "#E7E6E0"), Margin = new Thickness(0, 14, 0, 14) });

        var actionsGrid = new UniformGrid { Columns = 2 };
        var fullCard = new StackPanel();
        fullCard.Children.Add(TitleText("完整网络验收（推荐）", 14));
        fullCard.Children.Add(MutedText("验证防火墙、节点故障保护、TUN 接管、IPv6 与恢复状态，约 1–2 分钟，期间公网短暂中断。", new Thickness(0, 4, 0, 12)));
        fullAuditBtn.HorizontalAlignment = HorizontalAlignment.Left;
        fullAuditBtn.Click += async (_, _) => await RunSimpleActionAsync(6, "完整网络验收会短暂中断公网（约 1–2 分钟），请先保存正在进行的工作。\n确认立即开始？");
        fullCard.Children.Add(fullAuditBtn);
        var fullBorder = Card(fullCard, "SubtleCard", 0);
        fullBorder.Margin = new Thickness(0, 0, 7, 0);
        actionsGrid.Children.Add(fullBorder);

        var quickCard = new StackPanel();
        quickCard.Children.Add(TitleText("快速连通性检查", 14));
        quickCard.Children.Add(MutedText("仅测试当前固定节点链路与 DNS 解析是否可用，不中断网络，也不代表通过完整验收。", new Thickness(0, 4, 0, 12)));
        quickVerifyBtn.HorizontalAlignment = HorizontalAlignment.Left;
        quickVerifyBtn.Click += async (_, _) => await RunSimpleActionAsync(7, "运行快速连通性检查？（不会中断本机网络）");
        quickCard.Children.Add(quickVerifyBtn);
        var quickBorder = Card(quickCard, "SubtleCard", 0);
        quickBorder.Margin = new Thickness(7, 0, 0, 0);
        actionsGrid.Children.Add(quickBorder);
        auditCard.Children.Add(actionsGrid);
        stack.Children.Add(Card(auditCard));

        // Card 2: Combined manual rules & scheduled auto update
        rulesSection = BuildRulesPage() as FrameworkElement;
        if (rulesSection != null) stack.Children.Add(rulesSection);

        // Card 3: Browser WebRTC records
        var browserPanel = new StackPanel();
        var bHeader = new DockPanel();
        ApplyStyle(readPolicyBtn, "SoftAccentButton");
        readPolicyBtn.Padding = new Thickness(12, 6, 12, 6);
        readPolicyBtn.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(readPolicyBtn, Dock.Right);
        bHeader.Children.Add(readPolicyBtn);
        bHeader.Children.Add(TitleText("浏览器 WebRTC 防护记录"));
        browserPanel.Children.Add(bHeader);
        policyNote.Text = "只读检查 Chrome、Edge、Firefox 的防泄漏策略与扩展安装记录（不代表实际浏览器运行效果）。";
        policyNote.FontSize = 13;
        policyNote.Foreground = BrushOf("TextMuted", "#73726B");
        policyNote.TextWrapping = TextWrapping.Wrap;
        policyNote.Margin = new Thickness(0, 4, 0, 0);
        browserPanel.Children.Add(policyNote);
        readPolicyBtn.Click += async (_, _) => await ReadPoliciesAsync();
        policyRows.Margin = new Thickness(0, 10, 0, 0);
        browserPanel.Children.Add(policyRows);
        stack.Children.Add(Card(browserPanel));

        return stack;
    }

    async Task ReadPoliciesAsync()
    {
        if (fixture || !readPolicyBtn.IsEnabled) return;
        readPolicyBtn.IsEnabled = false;
        policyRows.Children.Clear();
        policyNote.Text = "正在只读检查浏览器策略与扩展记录…";
        try
        {
            var rows = await Task.Run(WindowsHost.BrowserRecords);
            policyNote.Text = "以下仅显示策略与默认用户目录安装记录；真实浏览器运行效果未验证。";
            foreach (var row in rows)
            {
                var p = new StackPanel();
                var top = new DockPanel();
                var pill = row.Policy
                    ? Pill("WebRTC 策略已配置", "#EAF6EF", "#157042", "#C9E5D5")
                    : Pill("WebRTC 策略未配置", "#FCF2DE", "#8A5A00", "#ECD9B3");
                pill.Margin = new Thickness(0);
                DockPanel.SetDock(pill, Dock.Right);
                top.Children.Add(pill);
                top.Children.Add(new TextBlock { Text = row.Browser, FontWeight = FontWeights.SemiBold, FontSize = 14, Foreground = BrushOf("TextPrimary", "#141413"), VerticalAlignment = VerticalAlignment.Center });
                p.Children.Add(top);
                string detail = $"配置记录：{(row.Configured ? "已配置" : "未完成")}";
                if (row.Browser != "Firefox")
                {
                    string ext = row.Installation switch { "installed" => "已安装", "disabled" => "有扩展已停用", "partial" => $"仅 {row.Installed}/{row.Profiles}", "no_profiles" => "无用户目录", "missing" => "未安装", _ => "待核实" };
                    detail += $"   ·   扩展记录：{ext}";
                }
                p.Children.Add(MutedText(detail, new Thickness(0, 5, 0, 0)));
                if (row.Help != "") p.Children.Add(MutedText(row.Help, new Thickness(0, 3, 0, 0)));
                policyRows.Children.Add(Card(p, "SubtleCard", 8));
            }
        }
        catch { policyNote.Text = "策略或安装记录不可读取，运行状态未验证。"; }
        finally { readPolicyBtn.IsEnabled = true; }
    }

    UIElement BuildRulesPage()
    {
        var combined = new StackPanel();
        combined.Children.Add(TitleText("分流规则与定时自动更新"));
        combined.Children.Add(MutedText("从可信规则源拉取最新国内域名与 IP 直连列表；变化幅度较大时会先暂停并请你人工确认。", new Thickness(0, 3, 0, 10)));
        combined.Children.Add(manualUpdatePanel);
        var manualBtns = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        updateNowBtn.Margin = new Thickness(0, 0, 10, 6);
        approveReviewBtn.Margin = new Thickness(0, 0, 0, 6);
        updateNowBtn.Click += async (_, _) => await UpdateRulesNowAsync();
        approveReviewBtn.Click += async (_, _) => await ApprovePendingReviewAsync();
        manualBtns.Children.Add(updateNowBtn);
        manualBtns.Children.Add(approveReviewBtn);
        combined.Children.Add(manualBtns);

        combined.Children.Add(new Border { Height = 1, Background = BrushOf("SidebarBorder", "#E7E6E0"), Margin = new Thickness(0, 14, 0, 14) });

        var schedHeader = new DockPanel();
        ApplyBadgeStyle(schedBadge, schedBadgeText, "未启用", "SurfaceMuted", "#F4F3EF", "CardBorder", "#E6E4DE", "TextMuted", "#73726B");
        schedBadge.Child = schedBadgeText;
        DockPanel.SetDock(schedBadge, Dock.Right);
        schedHeader.Children.Add(schedBadge);
        schedHeader.Children.Add(TitleText("定时自动更新", 14.5));
        combined.Children.Add(schedHeader);
        combined.Children.Add(MutedText("按你设定的时间与频率自动在后台刷新规则，无需手动操作。", new Thickness(0, 4, 0, 8)));
        combined.Children.Add(scheduleUpdatePanel);
        var btns = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        saveScheduleBtn.Margin = new Thickness(0, 0, 10, 6);
        disableScheduleBtn.Margin = new Thickness(0, 0, 0, 6);
        saveScheduleBtn.Click += async (_, _) => await SaveScheduleAsync();
        disableScheduleBtn.Click += async (_, _) => await DisableScheduleAsync();
        btns.Children.Add(saveScheduleBtn);
        btns.Children.Add(disableScheduleBtn);
        combined.Children.Add(btns);
        rulesNotice.FontSize = 13;
        rulesNotice.Foreground = BrushOf("TextMuted", "#73726B");
        rulesNotice.TextWrapping = TextWrapping.Wrap;
        rulesNotice.Margin = new Thickness(0, 8, 0, 0);
        combined.Children.Add(rulesNotice);
        return Card(combined);
    }

    void OnGlobalSyncEnabledChanged(bool enabled)
    {
        if (fixture) return;
        if (syncBinding != null)
        {
            if (!enabled)
            {
                gistNotice.Foreground = BrushOf("WarningText", "#8A5A00");
                gistNotice.Text = "注意：已在「网络与规则」中关闭全局自动同步，规则更新后暂不会自动同步手机订阅。";
            }
            else if (syncBinding.Auto)
            {
                gistNotice.Foreground = BrushOf("AccentText", "#18181B");
                gistNotice.Text = "已恢复全局自动同步，规则更新后将继续自动同步手机订阅。";
            }
        }
    }

    void UpdateRuleButtons()
    {
        bool ready = !busy && currentPending == null;
        bool hasReview = manualUpdatePanel.PendingReview != null;
        approveReviewBtn.Visibility = hasReview ? Visibility.Visible : Visibility.Collapsed;
        updateNowBtn.IsEnabled = ready && hasPlan;
        approveReviewBtn.IsEnabled = ready && hasPlan && hasReview;
        saveScheduleBtn.IsEnabled = ready && hasPlan;
        disableScheduleBtn.IsEnabled = ready && scheduleActive;
    }

    int ruleLoad;
    async Task RefreshManualAsync()
    {
        int gen = ++ruleLoad;
        var snapshot = await Task.Run(() => UpdatePanel.Fetch(data.Root, false));
        if (gen == ruleLoad) manualUpdatePanel.Display(data.Root, snapshot);
    }
    async Task LoadRulesAsync()
    {
        int gen = ++ruleLoad;
        try
        {
            var (manual, planExists, schedule) = await Task.Run(() =>
            {
                var info = fixture
                    ? (Schedule.Load(data.Root), false, File.Exists(Path.Combine(data.Root, "ui-settings.json")), (DateTime?)null)
                    : WindowsHost.ReadScheduleStatus();
                return (UpdatePanel.Fetch(data.Root, false), File.Exists(Path.Combine(data.Root, "plan.json")), info);
            });
            if (gen != ruleLoad) return;
            var (cfg, registered, hasFile, _) = schedule;
            manualUpdatePanel.Display(data.Root, manual);
            scheduleUpdatePanel.Display(data.Root, new(cfg, false, null, null));
            hasPlan = planExists;
            if (registered)
            {
                scheduleActive = true;
                ApplyBadgeStyle(schedBadge, schedBadgeText, $"已开启 · 每 {cfg.Days} 天 {cfg.Time}", "AccentSoft", "#F0EFEA", "InfoBorder", "#D7D5CE", "AccentText", "#18181B");
            }
            else if (cfg.Mode == "scheduled" && hasFile && HostProtocol.Live)
            {
                scheduleActive = true;
                ApplyBadgeStyle(schedBadge, schedBadgeText, "待重新保存", "WarningBg", "#FCF2DE", "WarningBorder", "#ECD9B3", "WarningText", "#8A5A00");
            }
            else
            {
                scheduleActive = false;
                ApplyBadgeStyle(schedBadge, schedBadgeText, "未启用", "SurfaceMuted", "#F4F3EF", "CardBorder", "#E6E4DE", "TextMuted", "#73726B");
            }
            UpdateRuleButtons();
            rulesNotice.Text = !hasPlan && scheduleActive
                ? "检测到未停用的定时规则更新任务，可点击「停用定时更新」清除；完成「一键配置」后才可手动更新或重新配置定时。"
                : !hasPlan
                    ? "完成「一键配置」后才可手动更新或设置定时规则更新。"
                    : (cfg.Mode == "scheduled" && hasFile && HostProtocol.Live && !registered
                        ? "定时配置尚未注册到 Windows 计划任务，请点击「保存定时设置」重新启用。"
                        : manualUpdatePanel.PendingReview != null
                            ? "检测到规则大幅变更待人工确认，请点击「审核并应用待确认更新」查看差异并决定是否应用。"
                            : "");
        }
        catch
        {
            if (gen == ruleLoad) rulesNotice.Text = "无法读取规则更新设置，请检查本地文件状态。";
        }
    }

    async Task UpdateRulesNowAsync()
    {
        if (fixture || busy) return;
        SetBusy(true);
        try
        {
            int code = await LiveActions.Execute(8, "", "", _ => ConfirmDialog("立即检查并更新本机国内分流规则？"), owner: owner, dock: dock, reviewConfirm: ConfirmDialog);
            try { await RefreshManualAsync(); } catch { }
            if (code is 0 or 6)
            {
                InvalidatePages();
                await acceptanceView.Refresh(true);
            }
            rulesNotice.Text = LiveActions.Result(code);
            AppDialog.Info(owner, LiveActions.Result(code), "分流规则更新", code == 0 ? DialogTone.Success : code == 3 ? DialogTone.Info : DialogTone.Warning);
        }
        catch (Exception error)
        {
            LogBrokerFailure(error);
            rulesNotice.Text = "规则更新未完成，请查看事务与错误日志。";
        }
        finally
        {
            SetBusy(false);
            await RefreshHomeAndPendingAsync();
            UpdateRuleButtons();
        }
    }

    async Task ApprovePendingReviewAsync()
    {
        if (fixture || busy) return;
        try { await RefreshManualAsync(); }
        catch { rulesNotice.Text = "无法读取待审核记录，请刷新后重试。"; return; }
        if (busy || currentPending != null) return;
        var pending = manualUpdatePanel.PendingReview;
        if (pending == null)
        {
            UpdateRuleButtons();
            rulesNotice.Text = "当前没有待确认的规则更新。";
            return;
        }
        var approved = UpdatePanel.Approval(pending.Value.Id, pending.Value.Changes, ConfirmDialog);
        if (approved == null)
        {
            rulesNotice.Text = "已取消。";
            return;
        }
        SetBusy(true);
        try
        {
            int code = await LiveActions.Execute(8, pending.Value.Id, "", _ => true, owner: owner, dock: dock);
            try { await RefreshManualAsync(); } catch { }
            if (code is 0 or 6)
            {
                InvalidatePages();
                await acceptanceView.Refresh(true);
            }
            rulesNotice.Text = LiveActions.Result(code);
            AppDialog.Info(owner, LiveActions.Result(code), "分流规则更新", code == 0 ? DialogTone.Success : code == 3 ? DialogTone.Info : DialogTone.Warning);
        }
        catch (Exception error)
        {
            LogBrokerFailure(error);
            rulesNotice.Text = "规则更新未完成，请查看事务与错误日志。";
        }
        finally
        {
            SetBusy(false);
            await RefreshHomeAndPendingAsync();
            UpdateRuleButtons();
        }
    }

    async Task SaveScheduleAsync()
    {
        if (fixture || busy) return;
        Schedule sched;
        try { sched = scheduleUpdatePanel.Read(); }
        catch { rulesNotice.Text = "请检查 1–365 天及 HH:MM 时间格式。"; return; }
        SetBusy(true);
        try
        {
            int code = await LiveActions.Execute(12, sched.Time, sched.Days.ToString(), ConfirmDialog, owner: owner, dock: dock);
            rulesNotice.Text = code == 0 ? $"已保存定时更新：每 {sched.Days} 天 {sched.Time}。" : LiveActions.Result(code);
            if (code == 0) await LoadRulesAsync();
        }
        catch (Exception error)
        {
            LogBrokerFailure(error);
            rulesNotice.Text = "保存定时设置未完成，请查看事务与错误日志。";
        }
        finally
        {
            SetBusy(false);
            await RefreshHomeAndPendingAsync();
            UpdateRuleButtons();
        }
    }

    async Task DisableScheduleAsync()
    {
        if (fixture || busy) return;
        SetBusy(true);
        try
        {
            int code = await LiveActions.Execute(13, "", "", ConfirmDialog, owner: owner, dock: dock);
            rulesNotice.Text = code == 0 ? "已停用定时规则更新。" : LiveActions.Result(code);
            if (code == 0) await LoadRulesAsync();
        }
        catch (Exception error)
        {
            LogBrokerFailure(error);
            rulesNotice.Text = "无法停用定时任务，请核对事务与错误日志。";
        }
        finally
        {
            SetBusy(false);
            await RefreshHomeAndPendingAsync();
            UpdateRuleButtons();
        }
    }
}
