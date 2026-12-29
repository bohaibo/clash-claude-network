using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using NetworkManager.Core.Diagnostics;
using NetworkManager.Core.Integration;

namespace NetworkManager;

internal sealed partial class LiveWorkspace
{
    UIElement BuildSetupPage()
    {
        var stack = new StackPanel();

        // Top 4-Card Live Status Dashboard (V1-inspired)
        tileNode = CreateStatusTile("当前节点", 0, () =>
        {
            if (hasPlan)
            {
                setupExpandedByUser = true;
                ApplySetupCardState(hasPlan);
                _ = LoadSourcesAsync(false);
                ExpandComparisonForConfig();
            }
            setupBody.BringIntoView();
        });
        tileDrift = CreateStatusTile("状态自动检测", 1, () => nav.SelectedIndex = 1);
        tileRules = CreateStatusTile("分流规则", 2, () => { nav.SelectedIndex = 1; _ = Dispatcher.BeginInvoke(() => rulesSection?.BringIntoView()); });
        tileAudit = CreateStatusTile("上次网络验收", 3, () => nav.SelectedIndex = 1);
        statusTilesGrid.Children.Add(tileNode.Card);
        statusTilesGrid.Children.Add(tileDrift.Card);
        statusTilesGrid.Children.Add(tileRules.Card);
        statusTilesGrid.Children.Add(tileAudit.Card);
        stack.Children.Add(statusTilesGrid);

        // Hero Status Card
        var heroStack = new StackPanel();
        var topRow = new DockPanel();
        heroBadge.CornerRadius = new CornerRadius(6);
        heroBadge.BorderThickness = new Thickness(1);
        heroBadge.Padding = new Thickness(10, 4, 10, 4);
        heroBadge.Margin = new Thickness(0, 0, 10, 0);
        heroBadge.VerticalAlignment = VerticalAlignment.Center;
        heroBadgeText.FontSize = 12;
        heroBadgeText.FontWeight = FontWeights.SemiBold;
        heroBadge.Child = heroBadgeText;
        DockPanel.SetDock(heroBadge, Dock.Left);
        topRow.Children.Add(heroBadge);
        heroTitle.FontSize = 19;
        heroTitle.FontWeight = FontWeights.Bold;
        heroTitle.Foreground = BrushOf("TextPrimary", "#141413");
        heroTitle.VerticalAlignment = VerticalAlignment.Center;
        topRow.Children.Add(heroTitle);
        heroStack.Children.Add(topRow);
        heroDesc.FontSize = 13.5;
        heroDesc.Foreground = BrushOf("TextSecondary", "#52524C");
        heroDesc.TextWrapping = TextWrapping.Wrap;
        heroDesc.LineHeight = 21;
        heroDesc.Margin = new Thickness(0, 8, 0, 0);
        heroStack.Children.Add(heroDesc);
        heroMeta.Margin = new Thickness(0, 10, 0, 0);
        heroStack.Children.Add(heroMeta);
        heroActions.Margin = new Thickness(0, 10, 0, 0);
        heroStack.Children.Add(heroActions);

        // 3-step beginner stepper (shown when not yet configured)
        stepperRow.Margin = new Thickness(0, 14, 0, 0);
        stepperRow.ColumnDefinitions.Add(new ColumnDefinition());
        stepperRow.ColumnDefinitions.Add(new ColumnDefinition());
        stepperRow.ColumnDefinitions.Add(new ColumnDefinition());
        (string Step, string Title, string Detail)[] steps =
        [
            ("1", "准备 Clash", "打开 Clash Verge Rev 并导入你的机场订阅"),
            ("2", "选节点与地区", "在下方挑一个稳定海外节点，核对地区代码"),
            ("3", "一键配置并重启", "点击开始配置，自动验收结束后重启一次电脑")
        ];
        for (int i = 0; i < steps.Length; i++)
        {
            var box = new StackPanel { Orientation = Orientation.Horizontal };
            var num = new Border
            {
                Width = 24,
                Height = 24,
                CornerRadius = new CornerRadius(12),
                Background = BrushOf("Accent", "#18181B"),
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 1, 9, 0),
                Child = new TextBlock { Text = steps[i].Step, Foreground = Brushes.White, FontSize = 12, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            };
            var txt = new StackPanel();
            txt.Children.Add(new TextBlock { Text = steps[i].Title, FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = BrushOf("TextPrimary", "#141413") });
            txt.Children.Add(new TextBlock { Text = steps[i].Detail, FontSize = 12, Foreground = BrushOf("TextSecondary", "#52524C"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
            box.Children.Add(num);
            box.Children.Add(txt);
            var cell = Card(box, "SubtleCard", 0);
            cell.Background = new SolidColorBrush(Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF));
            cell.Padding = new Thickness(12, 10, 12, 10);
            cell.Margin = new Thickness(i == 0 ? 0 : 6, 0, i == 2 ? 0 : 6, 0);
            SetColumn(cell, i);
            stepperRow.Children.Add(cell);
        }
        heroStack.Children.Add(stepperRow);
        stack.Children.Add(Card(heroStack, "HeroCard"));

        // Node Selection & Apply Card
        var formPanel = new StackPanel();
        var formHeader = new DockPanel();
        DockPanel.SetDock(toggleSetupBtn, Dock.Right);
        toggleSetupBtn.Padding = new Thickness(12, 6, 12, 6);
        toggleSetupBtn.VerticalAlignment = VerticalAlignment.Center;
        toggleSetupBtn.Click += (_, _) =>
        {
            setupExpandedByUser = !setupExpandedByUser;
            ApplySetupCardState(hasPlan);
            if (setupExpandedByUser)
            {
                UiMotion.Reveal(setupBody, offsetY: 6, durationMs: 150, immediate: fixture);
                _ = LoadSourcesAsync(false);
                ExpandComparisonForConfig();
            }
        };
        formHeader.Children.Add(toggleSetupBtn);
        DockPanel.SetDock(reloadSubsButton, Dock.Right);
        reloadSubsButton.Padding = new Thickness(12, 6, 12, 6);
        reloadSubsButton.Margin = new Thickness(0, 0, 8, 0);
        reloadSubsButton.VerticalAlignment = VerticalAlignment.Center;
        reloadSubsButton.Click += async (_, _) => await LoadSourcesAsync(true);
        formHeader.Children.Add(reloadSubsButton);
        var fTitles = new StackPanel();
        setupCardTitle.Text = "选择你的海外节点";
        setupCardTitle.FontSize = 15.5;
        setupCardTitle.FontWeight = FontWeights.SemiBold;
        setupCardTitle.Foreground = BrushOf("TextPrimary", "#141413");
        setupCardSubtitle.Text = "新手保持默认「选订阅节点」即可；如需导入配置包或设置链式 / 静态 IP，切换上方模式标签。";
        setupCardSubtitle.FontSize = 13;
        setupCardSubtitle.Foreground = BrushOf("TextMuted", "#73726B");
        setupCardSubtitle.TextWrapping = TextWrapping.Wrap;
        setupCardSubtitle.LineHeight = 20;
        setupCardSubtitle.Margin = new Thickness(0, 3, 12, 0);
        fTitles.Children.Add(setupCardTitle);
        fTitles.Children.Add(setupCardSubtitle);
        formHeader.Children.Add(fTitles);
        formPanel.Children.Add(formHeader);

        setupBody.Margin = new Thickness(0, 12, 0, 0);
        setupLoadNote.FontSize = 13;
        setupLoadNote.Foreground = BrushOf("AccentText", "#18181B");
        setupLoadNote.TextWrapping = TextWrapping.Wrap;
        setupLoadNote.Margin = new Thickness(0, 0, 0, 8);
        setupBody.Children.Add(setupLoadNote);

        setupBody.Children.Add(setupForm);

        var ctaRow = new DockPanel { Margin = new Thickness(0, 18, 0, 0) };
        applyButton.Padding = new Thickness(22, 10, 22, 10);
        applyButton.FontSize = 14;
        applyButton.VerticalAlignment = VerticalAlignment.Center;
        applyButton.Click += async (_, _) => await ApplyNowAsync();
        DockPanel.SetDock(applyButton, Dock.Left);
        ctaRow.Children.Add(applyButton);
        applyHint.Foreground = BrushOf("TextMuted", "#73726B");
        ctaRow.Children.Add(applyHint);
        setupBody.Children.Add(ctaRow);
        formPanel.Children.Add(setupBody);
        stack.Children.Add(Card(formPanel));

        // V1-style collapsible Before/After State Comparison Card (collapsed by default, auto-expands when configuring)
        comparisonCard.RefreshRequested += () => _ = LoadStatePreviewAsync(autoExpand: false);
        stack.Children.Add(comparisonCard);

        // 6-item What This Does Grid
        var whatPanel = new StackPanel();
        whatPanel.Children.Add(TitleText("一键配置会帮你完成什么"));
        whatPanel.Children.Add(MutedText("全部变更均保留首次恢复点，随时可以在左侧「快照与恢复」一键还原。", new Thickness(0, 3, 0, 12)));
        var grid = new UniformGrid { Columns = 3 };
        (string Icon, string Title, string Desc)[] effects =
        [
            ("\uE774", "固定海外节点分流", "海外流量固定走你选的节点，国内网站自动直连，不乱跳节点。"),
            ("\uEA18", "防漏流严格防火墙", "节点波动时保留国内直连；代理内核停止时自动阻断公网防泄漏。"),
            ("\uE839", "关闭系统 IPv6", "禁用系统与网卡 IPv6 绑定，减少双栈绕行漏出真实地址的风险。"),
            ("\uE823", "自动匹配地区与时区", "关闭自动定位与校时，按你选择的出口地区调整时区与区域格式。"),
            ("\uE74D", "清理旧代理冲突", "移除残留系统代理及 Git / npm / Docker 旧代理，统一由 TUN 接管。"),
            ("\uE773", "浏览器 WebRTC 防护", "为 Chrome、Edge、Firefox 开启可撤销的 WebRTC 防泄漏策略。")
        ];
        var iconFont = Application.Current?.TryFindResource("IconFont") as FontFamily ?? new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
        for (int idx = 0; idx < effects.Length; idx++)
        {
            var item = effects[idx];
            var mini = new StackPanel();
            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            titleRow.Children.Add(new Border
            {
                Width = 26,
                Height = 26,
                CornerRadius = new CornerRadius(7),
                Background = BrushOf("AccentSoft", "#F0EFEA"),
                Margin = new Thickness(0, 0, 8, 0),
                Child = new TextBlock
                {
                    Text = item.Icon,
                    FontFamily = iconFont,
                    FontSize = 13,
                    Foreground = BrushOf("AccentText", "#18181B"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            });
            titleRow.Children.Add(new TextBlock { Text = item.Title, FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = BrushOf("TextPrimary", "#141413"), VerticalAlignment = VerticalAlignment.Center });
            mini.Children.Add(titleRow);
            mini.Children.Add(MutedText(item.Desc, new Thickness(0, 6, 0, 0)));
            var border = Card(mini, "SubtleCard", 0);
            int col = idx % 3;
            border.Margin = new Thickness(col == 0 ? 0 : 5, 0, col == 2 ? 0 : 5, 10);
            grid.Children.Add(border);
        }
        whatPanel.Children.Add(grid);
        whatCard.Child = whatPanel;
        whatCard.Margin = new Thickness(0, 0, 0, 16);
        ApplyStyle(whatCard, "Card");
        stack.Children.Add(whatCard);

        // Advanced Ops (shown when configured)
        var moreStack = new StackPanel();
        moreStack.Children.Add(MutedText("仅在配置异常需要补全，或想先还原再重新配置时使用，日常无需打开。", new Thickness(0, 0, 0, 10)));
        var moreButtons = new WrapPanel();
        var supp = new Button { Content = "修复当前配置", Margin = new Thickness(0, 0, 10, 6) };
        var reconfig = new Button { Content = "重置并重新配置", Margin = new Thickness(0, 0, 0, 6) };
        ApplyStyle(supp, "SecondaryButton");
        ApplyStyle(reconfig, "SecondaryButton");
        supp.Click += async (_, _) =>
        {
            ExpandComparisonForConfig();
            await RunSimpleActionAsync(4, "按当前配置重新补全分流规则与系统设置？");
        };
        reconfig.Click += async (_, _) =>
        {
            ExpandComparisonForConfig();
            await RunSimpleActionAsync(5, "先还原到首次配置前状态，再按当前配置重新应用？此操作需要管理员权限。");
        };
        moreButtons.Children.Add(supp);
        moreButtons.Children.Add(reconfig);
        moreStack.Children.Add(moreButtons);
        moreOps.Content = moreStack;
        moreOps.Margin = new Thickness(0, 0, 0, 8);
        stack.Children.Add(moreOps);

        return stack;
    }

    void ApplySetupCardState(bool configured)
    {
        if (!configured)
        {
            setupCardTitle.Text = "选择你的海外节点";
            setupCardSubtitle.Text = "新手保持默认「选订阅节点」即可；如需导入配置包或设置链式 / 静态 IP，切换上方模式标签。";
            toggleSetupBtn.Visibility = Visibility.Collapsed;
            setupBody.Visibility = Visibility.Visible;
            return;
        }
        setupCardTitle.Text = "更换节点或重新配置";
        setupCardSubtitle.Text = "当前配置已生效；如需更换节点、导入配置包或切换连接方式，点击右侧展开。";
        toggleSetupBtn.Visibility = Visibility.Visible;
        toggleSetupBtn.Content = setupExpandedByUser ? "收起配置表单" : "展开配置表单";
        setupBody.Visibility = setupExpandedByUser ? Visibility.Visible : Visibility.Collapsed;
    }

    (Button Card, System.Windows.Shapes.Ellipse Dot, TextBlock Value, TextBlock Detail) CreateStatusTile(string label, int colIndex, Action onClick)
    {
        var iconFont = Application.Current?.TryFindResource("IconFont") as FontFamily ?? new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
        var dot = new System.Windows.Shapes.Ellipse
        {
            Width = 8,
            Height = 8,
            Fill = BrushOf("InputBorder", "#D6D4CC"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0)
        };
        var chevron = new TextBlock
        {
            Text = "\uE76C",
            FontFamily = iconFont,
            FontSize = 10,
            Foreground = BrushOf("TextMuted", "#73726B"),
            Opacity = 0.55,
            VerticalAlignment = VerticalAlignment.Center
        };
        var topRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        DockPanel.SetDock(chevron, Dock.Right);
        topRow.Children.Add(chevron);
        var labelRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        labelRow.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf("TextMuted", "#73726B"),
            VerticalAlignment = VerticalAlignment.Center
        });
        labelRow.Children.Add(dot);
        topRow.Children.Add(labelRow);

        var value = new TextBlock
        {
            Text = "—",
            FontSize = 16,
            FontWeight = FontWeights.Bold,
            Foreground = BrushOf("TextPrimary", "#141413"),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var detail = new TextBlock
        {
            Text = "正在读取…",
            FontSize = 11.5,
            Foreground = BrushOf("TextMuted", "#73726B"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17,
            Margin = new Thickness(0, 4, 0, 0)
        };

        var inner = new StackPanel();
        inner.Children.Add(topRow);
        inner.Children.Add(value);
        inner.Children.Add(detail);

        var card = new Button
        {
            Content = inner,
            Margin = new Thickness(colIndex == 0 ? 0 : 6, 0, colIndex == 3 ? 0 : 6, 0)
        };
        ApplyStyle(card, "StatusTileButton");
        card.Click += (_, _) => onClick();
        return (card, dot, value, detail);
    }

    void RenderStatusTiles(LivePlan? plan, LocalState? state, LiveActions.PendingAction? pending, OverviewMeta meta, OverviewStatus overview)
    {
        var drifts = overview.Changes;
        bool verified = overview.FullPassed && !overview.Pending && !state!.Simulated;
        Brush ok = BrushOf("SuccessText", "#157042");
        Brush warn = BrushOf("WarningText", "#8A5A00");
        Brush bad = BrushOf("DangerText", "#B42318");
        Brush idle = BrushOf("InputBorder", "#D6D4CC");

        // 1. 当前节点
        if (pending?.ReadFailure == true)
        {
            tileNode.Dot.Fill = warn;
            tileNode.Value.Text = "待核实";
            tileNode.Value.ToolTip = null;
            tileNode.Detail.Text = "无法读取已保存的配置";
        }
        else if (plan == null)
        {
            tileNode.Dot.Fill = idle;
            tileNode.Value.Text = "尚未配置";
            tileNode.Value.ToolTip = null;
            tileNode.Detail.Text = "在下方选择订阅节点即可开始";
        }
        else
        {
            bool? nodeOk = state != null && Health.IsFresh(state, DateTimeOffset.UtcNow) ? state.Facts.GetValueOrDefault(Topic.Node) : null;
            bool nodeDrifted = nodeOk == false;
            string nodeLabel = string.IsNullOrWhiteSpace(plan.Node) ? "已配置节点" : plan.Node;
            tileNode.Dot.Fill = nodeDrifted ? bad : nodeOk == true ? ok : warn;
            tileNode.Value.Text = nodeLabel;
            tileNode.Value.ToolTip = nodeLabel;
            tileNode.Detail.Text = nodeDrifted
                ? "当前运行节点已偏离配置，点击展开检查"
                : $"出口 {plan.Region}{(plan.ConfiguredAt is { } cfgAt ? $" · {cfgAt.LocalDateTime:MM-dd HH:mm} 配置" : "")}";
        }

        // 2. 状态自动检测
        if (pending != null)
        {
            tileDrift.Dot.Fill = bad;
            tileDrift.Value.Text = pending.ReadFailure ? "状态待核实" : "有未完成恢复";
            tileDrift.Detail.Text = pending.Title;
        }
        else if (plan == null)
        {
            tileDrift.Dot.Fill = idle;
            tileDrift.Value.Text = "等待首次配置";
            tileDrift.Detail.Text = "配置后每次打开自动对比状态";
        }
        else if (drifts.Length > 0)
        {
            tileDrift.Dot.Fill = bad;
            tileDrift.Value.Text = $"检测到 {drifts.Length} 项变化";
            tileDrift.Detail.Text = string.Join(" · ", drifts.Take(2)) + (drifts.Length > 2 ? " 等" : "");
        }
        else if (state == null || overview.Unknown.Length > 0)
        {
            tileDrift.Dot.Fill = warn;
            tileDrift.Value.Text = "状态待核实";
            tileDrift.Detail.Text = string.Join(" · ", overview.Unknown.Take(2));
        }
        else if (verified)
        {
            tileDrift.Dot.Fill = ok;
            tileDrift.Value.Text = "与配置一致";
            tileDrift.Detail.Text = "节点、TUN 与时区正常 · 验收通过";
        }
        else if (state.Last != null && state.Last.Revision != state.Revision)
        {
            tileDrift.Dot.Fill = warn;
            tileDrift.Value.Text = "配置已变更";
            tileDrift.Detail.Text = "自上次验收后有改动，建议复验";
        }
        else
        {
            tileDrift.Dot.Fill = overview.Failed ? bad : warn;
            tileDrift.Value.Text = overview.Failed ? "本机一致 · 检查失败" : "本机一致 · 待验收";
            tileDrift.Detail.Text = overview.AuditLabel;
        }

        // 3. 分流规则
        string schedLine = meta.ScheduleRegistered
            ? (meta.NextRuleRun is { } next ? $"每 {meta.ScheduleConfig.Days} 天 · 下次 {next:MM-dd HH:mm}" : $"每 {meta.ScheduleConfig.Days} 天 {meta.ScheduleConfig.Time} 自动")
            : (meta.ScheduleHasFile && meta.ScheduleConfig.Mode == "scheduled" ? "定时更新待重新保存" : "手动更新");
        if (meta.PendingRuleReview)
        {
            tileRules.Dot.Fill = warn;
            tileRules.Value.Text = "有变更待审核";
            tileRules.Detail.Text = "规则大幅变动，点击前往人工确认";
        }
        else if (meta.LastRuleUpdate?.At is { } ruleAt)
        {
            tileRules.Dot.Fill = meta.LastRuleUpdate.State is "已发布" or "无变化" or "仅流量" ? ok : warn;
            tileRules.Value.Text = $"{ruleAt.LocalDateTime:MM-dd HH:mm} 更新";
            tileRules.Detail.Text = schedLine;
        }
        else if (plan?.ConfiguredAt is { } initAt)
        {
            tileRules.Dot.Fill = ok;
            tileRules.Value.Text = $"{initAt.LocalDateTime:MM-dd HH:mm} 写入";
            tileRules.Detail.Text = schedLine;
        }
        else
        {
            tileRules.Dot.Fill = idle;
            tileRules.Value.Text = "尚未写入";
            tileRules.Detail.Text = "配置时自动拉取最新国内直连规则";
        }

        // 4. 上次网络验收
        tileAudit.Value.ToolTip = null;
        if (pending?.ReadFailure == true)
        {
            tileAudit.Dot.Fill = warn;
            tileAudit.Value.Text = "状态待核实";
            tileAudit.Detail.Text = pending.Title;
        }
        else if (plan == null)
        {
            tileAudit.Dot.Fill = idle;
            tileAudit.Value.Text = "尚未配置";
            tileAudit.Detail.Text = "完成配置后自动执行 7 阶段验收";
        }
        else if (pending != null || state == null)
        {
            tileAudit.Dot.Fill = warn;
            tileAudit.Value.Text = pending == null ? "状态待核实" : "待恢复";
            tileAudit.Detail.Text = pending?.Title ?? "暂时无法读取验收记录";
        }
        else
        {
            tileAudit.Dot.Fill = overview.Failed ? bad : verified ? ok : warn;
            tileAudit.Value.Text = overview.AuditLabel;
            tileAudit.Value.ToolTip = overview.AuditLabel;
            string prior = OverviewStatus.PreviousFull(state, DateTimeOffset.UtcNow);
            tileAudit.Detail.Text = prior.Length > 0 ? prior : state.Last is { } last
                ? $"{last.At.LocalDateTime:MM-dd HH:mm} · " + (overview.Failed ? "点击查看失败阶段" :
                    overview.Quick ? "未测故障保护" : "点击查看详情")
                : "点击前往「网络与规则」运行验收";
        }
    }

    void RenderHero(LivePlan? plan, LocalState? state, LiveActions.PendingAction? pending, OverviewMeta meta)
    {
        hasPlan = plan != null;
        ApplySetupCardState(hasPlan);
        heroMeta.Children.Clear();
        heroActions.Children.Clear();
        var overview = OverviewStatus.Read(state, DateTimeOffset.UtcNow);
        var drifts = overview.Changes;
        bool verified = overview.FullPassed && !state!.Simulated;
        RenderStatusTiles(plan, state, pending, meta, overview);
        if (plan != null && (pending != null || drifts.Length > 0 || overview.Unknown.Length > 0))
            setupCardSubtitle.Text = "已保存配置。请核对当前状态后再进行变更。";
        if (pending?.ReadFailure == true) setupCardSubtitle.Text = "请先检查配置记录后再刷新。";

        if (plan != null && pending != null)
        {
            heroMeta.Children.Add(Pill($"已配置节点 {plan.Node} · {plan.Region}", "#F4F3EF", "#52524C", "#E6E4DE"));
            if (plan.ConfiguredAt is { } previous) heroMeta.Children.Add(Pill($"配置时间 {previous.LocalDateTime:yyyy-MM-dd HH:mm}", "#F4F3EF", "#52524C", "#E6E4DE"));
        }
        if (pending != null)
        {
            ApplyBadgeStyle(heroBadge, heroBadgeText, pending.ReadFailure ? "状态待核实" : "需要恢复", "DangerSoft", "#FDECEA", "DangerBorder", "#F2C9C5", "DangerText", "#B42318");
            heroTitle.Text = pending.ReadFailure ? pending.Title : "请先处理未完成的恢复记录";
            whatCard.Visibility = Visibility.Collapsed;
            heroDesc.Text = pending.Detail;
            stepperRow.Visibility = Visibility.Collapsed;
            moreOps.Visibility = plan != null ? Visibility.Visible : Visibility.Collapsed;
            return;
        }
        if (plan == null)
        {
            ApplyBadgeStyle(heroBadge, heroBadgeText, "尚未配置", "WarningBg", "#FCF2DE", "WarningBorder", "#ECD9B3", "WarningText", "#8A5A00");
            heroTitle.Text = "开始配置你的 Windows 网络环境";
            heroDesc.Text = "按下面 3 步操作，即可完成固定海外节点分流、防漏流防火墙、IPv6 关闭与地区时区匹配。首次配置前会自动保存恢复点。";
            stepperRow.Visibility = Visibility.Visible;
            whatCard.Visibility = Visibility.Visible;
            moreOps.Visibility = Visibility.Collapsed;
            return;
        }

        stepperRow.Visibility = Visibility.Collapsed;
        whatCard.Visibility = Visibility.Collapsed;
        moreOps.Visibility = Visibility.Visible;
        if (drifts.Length > 0)
        {
            ApplyBadgeStyle(heroBadge, heroBadgeText, "检测到配置偏移", "DangerSoft", "#FDECEA", "DangerBorder", "#F2C9C5", "DangerText", "#B42318");
            heroTitle.Text = string.IsNullOrWhiteSpace(plan.Node) ? "当前环境与配置不一致" : $"当前节点：{plan.Node}";
            heroDesc.Text = $"打开软件时检测到以下 {drifts.Length} 项与刚配置完时不同：{string.Join("、", drifts)}。建议前往「网络与规则」核对，或展开下方「更多配置操作」修复。";
        }
        else if (overview.Unknown.Length > 0)
        {
            ApplyBadgeStyle(heroBadge, heroBadgeText, "状态待核实", "WarningBg", "#FCF2DE", "WarningBorder", "#ECD9B3", "WarningText", "#8A5A00");
            heroTitle.Text = $"已配置节点：{plan.Node}";
            heroDesc.Text = $"暂时无法确认{string.Join("、", overview.Unknown)}。请刷新后再核对。";
        }
        else if (overview.Failed)
        {
            ApplyBadgeStyle(heroBadge, heroBadgeText, "检查未通过", "DangerSoft", "#FDECEA", "DangerBorder", "#F2C9C5", "DangerText", "#B42318");
            heroTitle.Text = overview.AuditLabel;
            heroDesc.Text = "本机配置项正常，请到「网络与规则」查看失败阶段和验收详情。";
        }
        else if (verified)
        {
            ApplyBadgeStyle(heroBadge, heroBadgeText, "已配置 · 验收通过", "SuccessSoft", "#EAF6EF", "SuccessBorder", "#C9E5D5", "SuccessText", "#157042");
            heroTitle.Text = string.IsNullOrWhiteSpace(plan.Node) ? "已完成当前电脑配置" : $"当前节点：{plan.Node}";
            heroDesc.Text = "当前本机设置与配置一致，且最近一次完整网络验收已通过。你可以随时管理直连、更新规则或恢复快照。";
        }
        else
        {
            ApplyBadgeStyle(heroBadge, heroBadgeText, "已配置 · 待验收", "WarningBg", "#FCF2DE", "WarningBorder", "#ECD9B3", "WarningText", "#8A5A00");
            heroTitle.Text = string.IsNullOrWhiteSpace(plan.Node) ? "已完成当前电脑配置" : $"当前节点：{plan.Node}";
            heroDesc.Text = overview.AuditLabel + "。请到「网络与规则」核对详情。";
        }

        if (!string.IsNullOrWhiteSpace(plan.Region)) heroMeta.Children.Add(Pill("出口地区 " + plan.Region, "#F0EFEA", "#18181B", "#D7D5CE"));
        if (plan.ConfiguredAt is { } at) heroMeta.Children.Add(Pill($"配置时间 {at.LocalDateTime:yyyy-MM-dd HH:mm}", "#F4F3EF", "#52524C", "#E6E4DE"));
        if (meta.BypassEnabled > 0) heroMeta.Children.Add(Pill($"临时直连 · 已启用 {meta.BypassEnabled} 组", "#F0EFEA", "#18181B", "#D7D5CE"));
        if (!string.IsNullOrWhiteSpace(plan.SnapshotId)) heroMeta.Children.Add(Pill($"恢复点 {plan.SnapshotId}", "#F4F3EF", "#52524C", "#E6E4DE"));

        var goAudit = new Button { Content = "去网络验收", Margin = new Thickness(0, 0, 8, 6), Padding = new Thickness(14, 7, 14, 7) };
        var goRules = new Button { Content = "更新分流规则", Margin = new Thickness(0, 0, 8, 6), Padding = new Thickness(14, 7, 14, 7) };
        var goBypass = new Button { Content = "管理临时直连", Margin = new Thickness(0, 0, 8, 6), Padding = new Thickness(14, 7, 14, 7) };
        var goSnap = new Button { Content = "恢复快照", Margin = new Thickness(0, 0, 0, 6), Padding = new Thickness(14, 7, 14, 7) };
        ApplyStyle(goRules, "SecondaryButton");
        ApplyStyle(goBypass, "SecondaryButton");
        ApplyStyle(goSnap, "SecondaryButton");
        goAudit.Click += (_, _) => nav.SelectedIndex = 1;
        goRules.Click += (_, _) => { nav.SelectedIndex = 1; _ = Dispatcher.BeginInvoke(() => rulesSection?.BringIntoView()); };
        goBypass.Click += (_, _) => nav.SelectedIndex = 2;
        goSnap.Click += (_, _) => nav.SelectedIndex = 4;
        heroActions.Children.Add(goAudit);
        heroActions.Children.Add(goRules);
        heroActions.Children.Add(goBypass);
        heroActions.Children.Add(goSnap);
    }

    async Task LoadSourcesAsync(bool force)
    {
        if (fixture || (sourcesLoaded && !force)) return;
        int gen = ++sourceLoadGen;
        setupLoadNote.Text = "正在读取 Clash 订阅与已保存配置…";
        setupForm.IsEnabled = false;
        reloadSubsButton.IsEnabled = false;
        try
        {
            var choices = await discovery.Start(() => Task.Run(readChoices));
            if (gen != sourceLoadGen) return;
            setupForm.Load(choices.Sources, choices.Saved);
            sourceRevision = choices.Revision;
            sourcesLoaded = true;
            reloadSubsButton.Visibility = choices.Sources.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            setupLoadNote.Text = choices.Sources.Length == 0
                ? "暂未检测到 Clash 订阅，请先打开 Clash Verge Rev 导入订阅后再点「重新检测订阅」。"
                : $"已读取 {choices.Sources.Length} 个订阅，请选择海外节点并确认出口地区。";
        }
        catch
        {
            if (gen != sourceLoadGen) return;
            sourceRevision = null;
            sourcesLoaded = true;
            setupForm.Load([]);
            reloadSubsButton.Visibility = Visibility.Visible;
            setupLoadNote.Text = "未检测到已初始化的 Clash Verge Rev 配置目录。请先安装并打开一次 Clash Verge Rev（启用服务模式），再点击「重新检测订阅」。";
        }
        finally
        {
            if (gen == sourceLoadGen)
            {
                setupForm.IsEnabled = !busy;
                reloadSubsButton.IsEnabled = !busy;
                UpdateApplyEnabled();
                UpdateFooterStatus();
            }
        }
    }

    void ExpandComparisonForConfig()
    {
        RefreshComparisonDisplay(isPostApply: false, isApplying: busy);
        if (!comparisonCard.IsExpanded)
            comparisonCard.SetExpanded(true, animate: !fixture);
        if (latestStatePreview == null && !fixture)
            _ = LoadStatePreviewAsync(autoExpand: true);
    }

    Core.Configuration.Selection? TryReadCurrentSelection()
    {
        try { return setupForm.Ready() ? setupForm.Read().Value : null; }
        catch { return null; }
    }

    void RefreshComparisonDisplay(bool isPostApply = false, bool isApplying = false, StatePreview? beforeOverride = null, StatePreview? afterActual = null)
    {
        var source = beforeOverride ?? latestStatePreview;
        if (source == null) return;
        var report = source.Compare(TryReadCurrentSelection(), DateTimeOffset.UtcNow, afterActual);
        comparisonCard.Display(report, isPostApply: isPostApply, isApplying: isApplying);
    }

    async Task LoadStatePreviewAsync(bool autoExpand = false)
    {
        int gen = ++previewLoadGen;
        comparisonCard.ShowLoading();
        try
        {
            var preview = await previewReads.Start(() => Task.FromResult(readStatePreview())).WaitAsync(TimeSpan.FromSeconds(15));
            if (gen != previewLoadGen) return;
            latestStatePreview = preview;
            RefreshComparisonDisplay(isPostApply: false, isApplying: busy);
            if (autoExpand && !comparisonCard.IsExpanded)
                comparisonCard.SetExpanded(true, animate: !fixture);
        }
        catch
        {
            if (gen != previewLoadGen) return;
            latestStatePreview = StatePreview.Empty();
            RefreshComparisonDisplay(isPostApply: false, isApplying: busy);
        }
    }

    void UpdateApplyEnabled()
    {
        bool ready = setupForm.Ready();
        applyButton.IsEnabled = !busy && currentPending == null && sourceRevision != null && ready;
        if (ready && nav.SelectedIndex == 0 && latestStatePreview != null && !busy)
        {
            RefreshComparisonDisplay(isPostApply: false, isApplying: false);
            if (!comparisonCard.IsExpanded && !hasPlan)
                comparisonCard.SetExpanded(true, animate: !fixture);
        }
        else if (ready && nav.SelectedIndex == 0 && latestStatePreview == null && !busy && !fixture && !hasPlan)
        {
            _ = LoadStatePreviewAsync(autoExpand: true);
        }
        if (busy)
        {
            applyHint.Foreground = BrushOf("TextMuted", "#73726B");
            applyHint.Text = "任务正在执行，请稍候…";
        }
        else if (currentPending != null)
        {
            applyHint.Foreground = BrushOf("DangerText", "#B42318");
            applyHint.Text = "请先处理顶部提示的未完成操作。";
        }
        else if (sourceRevision == null)
        {
            applyHint.Foreground = BrushOf("WarningText", "#8A5A00");
            applyHint.Text = setupForm.IsImportMode
                ? "请先安装并启动一次 Clash Verge Rev（无需导入机场订阅），再点击「重新检测订阅」即可应用导入的配置。"
                : "尚未成功读取订阅列表，请先点击「重新检测订阅」。";
        }
        else if (!ready)
        {
            applyHint.Foreground = BrushOf("WarningText", "#8A5A00");
            applyHint.Text = setupForm.ReadinessHint();
        }
        else
        {
            applyHint.Foreground = BrushOf("TextMuted", "#73726B");
            applyHint.Text = "点击后先预览变更清单，再弹出 Windows 管理员授权（完成后自动验收约 1–2 分钟）。";
        }
    }

    async Task ApplyNowAsync()
    {
        if (fixture || busy || sourceRevision == null || !setupForm.Ready()) return;
        ++previewLoadGen;
        SetBusy(true);
        StatePreview? beforeSnapshot = latestStatePreview;
        if (beforeSnapshot != null && (beforeSnapshot.ReadAt > DateTimeOffset.UtcNow ||
            DateTimeOffset.UtcNow - beforeSnapshot.ReadAt > TimeSpan.FromMinutes(5))) beforeSnapshot = null;
        try
        {
            var (id, choice) = setupForm.Read();
            if (beforeSnapshot == null)
            {
                try { beforeSnapshot = await previewReads.Start(() => Task.FromResult(readStatePreview())).WaitAsync(TimeSpan.FromSeconds(15)); latestStatePreview = beforeSnapshot; }
                catch { beforeSnapshot = StatePreview.Empty(); }
            }
            comparisonCard.Display(beforeSnapshot.Compare(choice, DateTimeOffset.UtcNow), isPostApply: false, isApplying: true);
            if (!comparisonCard.IsExpanded) comparisonCard.SetExpanded(true, animate: !fixture);

            int code = await LiveActions.Execute(1, id, "", ConfirmDialog, choice, sourceRevision, owner, setupForm, dock);
            if (code is 0 or 4 or 12 or 13)
            {
                try
                {
                    await setupForm.FinishImport(owner, id, partialApply: code is 12 or 13);
                    while (setupForm.HasPendingBypassSave && ConfirmDialog("导入的临时直连分组尚未保存，是否立即重试保存？"))
                        await setupForm.RetryPendingBypassAsync(owner);
                }
                catch { AppDialog.Info(owner, "节点已应用，但导入来源记录或直连分组保存未完成。", "网络配置中心", DialogTone.Warning); }
                try
                {
                    var afterSnapshot = await Task.Run(readStatePreview).WaitAsync(TimeSpan.FromSeconds(15));
                    latestStatePreview = afterSnapshot;
                    comparisonCard.Display(beforeSnapshot.Compare(choice, DateTimeOffset.UtcNow, afterSnapshot), isPostApply: true);
                    if (!comparisonCard.IsExpanded) comparisonCard.SetExpanded(true, animate: !fixture);
                }
                catch
                {
                    latestStatePreview = StatePreview.Empty();
                    comparisonCard.Display(beforeSnapshot.Compare(choice, DateTimeOffset.UtcNow, latestStatePreview), isPostApply: true);
                }
                InvalidatePages();
                setupForm.Reset();
                setupExpandedByUser = false;
                sourcesLoaded = false;
                await LoadSourcesAsync(true);
            }
            string applyMsg = code switch
            {
                0 => "配置已完成并通过网络验收！\n\n请重启一次电脑，以使系统 IPv6 关闭、地区与时区设置完全生效。",
                4 => "配置已写入，但自动验收未全部通过。\n\n建议打开「网络与规则」查看验收详情；如需完整生效也请先重启一次电脑。",
                _ => LiveActions.Result(code)
            };
            AppDialog.Info(owner, applyMsg, "网络配置中心", code == 0 ? DialogTone.Success : code == 3 ? DialogTone.Info : DialogTone.Warning);
        }
        catch (Exception error)
        {
            LogBrokerFailure(error);
            AppDialog.Info(owner, "无法完成配置，请核对订阅状态、权限与事务记录。", "网络配置中心", DialogTone.Danger);
        }
        finally
        {
            SetBusy(false);
            await RefreshHomeAndPendingAsync();
        }
    }

    async Task RunSimpleActionAsync(int index, string confirmMessage)
    {
        if (fixture || busy) return;
        SetBusy(true);
        try
        {
            int code = await LiveActions.Execute(index, "", "", _ => ConfirmDialog(confirmMessage), owner: owner, dock: dock);
            if (index is 4 or 5 && code != 3) InvalidatePages();
            AppDialog.Info(owner, LiveActions.Result(code), "网络配置中心", code == 0 ? DialogTone.Success : code == 3 ? DialogTone.Info : DialogTone.Warning);
        }
        catch (Exception error)
        {
            LogBrokerFailure(error);
            AppDialog.Info(owner, "无法完成操作，请检查权限与事务记录。", "网络配置中心", DialogTone.Danger);
        }
        finally
        {
            SetBusy(false);
            await RefreshHomeAndPendingAsync();
        }
    }

    async Task RecoverPendingAsync()
    {
        if (fixture || busy || currentPending is not { Index: > 0 } p) return;
        SetBusy(true);
        try
        {
            int code = await LiveActions.Execute(p.Index, p.Target, "", _ => ConfirmDialog($"立即恢复：{p.Title}？"), owner: owner, dock: dock);
            if (p.Index == 14 && code == 0)
            {
                AppDialog.Info(owner, "即将退出并在更新进度窗口中自动完成恢复。", "软件更新恢复", DialogTone.Info);
                SetBusy(false);
                owner.Close();
                return;
            }
            if (code != 3) InvalidatePages();
            if (p.Index == 2)
            {
                await LoadSnapshotsAsync();
                AppDialog.Info(owner, code == 0 ? "快照恢复已完成！\n\n请重启一次电脑，以使原始网络、IPv6 与区域设置完全恢复生效。" : LiveActions.Result(code),
                    "快照恢复", code == 0 ? DialogTone.Success : code == 3 ? DialogTone.Info : DialogTone.Warning);
            }
            else AppDialog.Info(owner, LiveActions.Result(code), "网络配置中心", code == 0 ? DialogTone.Success : code == 3 ? DialogTone.Info : DialogTone.Warning);
        }
        catch (Exception error)
        {
            LogBrokerFailure(error);
            AppDialog.Info(owner, "恢复未完成，请核对事务记录。", "网络配置中心", DialogTone.Danger);
        }
        finally
        {
            SetBusy(false);
            await RefreshHomeAndPendingAsync();
        }
    }

    void ImportLocalBundle()
    {
        if (fixture || busy) return;
        setupForm.SelectImportTab();
        setupForm.IsEnabled = true;
        setupForm.BrowseLocalFile(owner);
        UpdateApplyEnabled();
    }
}
