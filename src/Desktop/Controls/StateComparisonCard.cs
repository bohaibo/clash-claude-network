using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using NetworkManager.Core.Integration;

namespace NetworkManager;

internal sealed class StateComparisonCard : Border
{
    readonly Border modeBadge = new()
    {
        CornerRadius = new CornerRadius(5),
        BorderThickness = new Thickness(1),
        Padding = new Thickness(8, 2, 8, 2),
        Margin = new Thickness(8, 0, 0, 0),
        VerticalAlignment = VerticalAlignment.Center
    };
    readonly TextBlock modeBadgeText = new() { FontSize = 11.5, FontWeight = FontWeights.SemiBold };
    readonly WrapPanel summaryPills = new() { Margin = new Thickness(0, 6, 0, 0) };
    readonly Button refreshBtn = new() { Content = "重新读取", Padding = new Thickness(10, 5, 10, 5), MinHeight = 30, FontSize = 12.5, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
    readonly Button toggleBtn = new() { Padding = new Thickness(12, 5, 12, 5), MinHeight = 30, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock toggleLabel = new() { Text = "展开详情", VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock toggleChevron = new() { FontSize = 11, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, RenderTransformOrigin = new Point(0.5, 0.5) };
    readonly RotateTransform chevronRotate = new(0);

    readonly StackPanel body = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 12, 0, 0) };
    readonly TextBlock metaLine = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock recoveryLine = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 10) };
    readonly StackPanel groupsHost = new();
    readonly TextBlock loadingText = new()
    {
        Text = "正在读取本机各项网络、系统与浏览器状态…",
        FontSize = 13,
        Margin = new Thickness(0, 6, 0, 6),
        Visibility = Visibility.Collapsed
    };

    bool expanded;
    StateComparisonReport? currentReport;

    internal bool IsExpanded => expanded;
    internal StateComparisonReport? CurrentReport => currentReport;
    internal event Action? RefreshRequested;

    public StateComparisonCard()
    {
        if (Application.Current?.TryFindResource("Card") is Style cardStyle)
            Style = cardStyle;
        Margin = new Thickness(0, 0, 0, 16);

        var iconFont = Application.Current?.TryFindResource("IconFont") as FontFamily ?? new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");

        if (Application.Current?.TryFindResource("GhostButton") is Style ghost)
            refreshBtn.Style = ghost;
        if (Application.Current?.TryFindResource("SecondaryButton") is Style sec)
            toggleBtn.Style = sec;

        toggleChevron.Text = "\uE70D";
        toggleChevron.FontFamily = iconFont;
        toggleChevron.RenderTransform = chevronRotate;
        var toggleContent = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        toggleContent.Children.Add(toggleLabel);
        toggleContent.Children.Add(toggleChevron);
        toggleBtn.Content = toggleContent;
        AutomationProperties.SetName(toggleBtn, "展开或收起配置前后状态对比");

        var header = new DockPanel { LastChildFill = true };
        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        rightBtns.Children.Add(refreshBtn);
        rightBtns.Children.Add(toggleBtn);
        DockPanel.SetDock(rightBtns, Dock.Right);
        header.Children.Add(rightBtns);

        var leftInfo = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(new Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(8),
            Background = BrushOf("AccentSoft", "#F0EFEA"),
            Margin = new Thickness(0, 0, 9, 0),
            Child = new TextBlock
            {
                Text = "\uE9D9",
                FontFamily = iconFont,
                FontSize = 14,
                Foreground = BrushOf("AccentText", "#18181B"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        });
        titleRow.Children.Add(new TextBlock
        {
            Text = "配置前后电脑状态对比",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf("TextPrimary", "#141413"),
            VerticalAlignment = VerticalAlignment.Center
        });
        modeBadge.Child = modeBadgeText;
        ApplyBadge(modeBadge, modeBadgeText, "待读取", "#F4F3EF", "#E6E4DE", "#73726B");
        titleRow.Children.Add(modeBadge);
        leftInfo.Children.Add(titleRow);
        leftInfo.Children.Add(summaryPills);
        header.Children.Add(leftInfo);

        var divider = new Border { Height = 1, Background = BrushOf("SidebarBorder", "#E7E6E0"), Margin = new Thickness(0, 0, 0, 12) };
        var topMeta = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        var legend = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        legend.Children.Add(ValuePill("开启"));
        legend.Children.Add(ValuePill("关闭"));
        legend.Children.Add(ValuePill("未能确认"));
        DockPanel.SetDock(legend, Dock.Right);
        topMeta.Children.Add(legend);
        metaLine.Foreground = BrushOf("TextMuted", "#73726B");
        topMeta.Children.Add(metaLine);

        recoveryLine.Foreground = BrushOf("TextSecondary", "#52524C");
        loadingText.Foreground = BrushOf("TextMuted", "#73726B");

        body.Children.Add(divider);
        body.Children.Add(topMeta);
        body.Children.Add(recoveryLine);
        body.Children.Add(loadingText);
        body.Children.Add(groupsHost);

        var root = new StackPanel();
        root.Children.Add(header);
        root.Children.Add(body);
        Child = root;

        toggleBtn.Click += (_, _) =>
        {
            SetExpanded(!expanded, animate: true);
            if (expanded && currentReport == null) RefreshRequested?.Invoke();
        };
        refreshBtn.Click += (_, _) => RefreshRequested?.Invoke();
    }

    internal void SetExpanded(bool value, bool animate = true)
    {
        expanded = value;
        body.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        toggleLabel.Text = expanded ? "收起详情" : "展开详情";
        chevronRotate.Angle = expanded ? 180 : 0;
        if (expanded && animate)
            UiMotion.Reveal(body, offsetY: 6, durationMs: 160);
    }

    internal void ShowLoading()
    {
        ApplyBadge(modeBadge, modeBadgeText, "读取中…", "#F4F3EF", "#E6E4DE", "#73726B");
        loadingText.Visibility = Visibility.Visible;
        refreshBtn.IsEnabled = false;
    }

    internal void Display(StateComparisonReport report, bool isPostApply = false, bool isApplying = false)
    {
        currentReport = report;
        loadingText.Visibility = Visibility.Collapsed;
        refreshBtn.IsEnabled = !isApplying;

        if (isPostApply || report.IsPostApply)
            ApplyBadge(modeBadge, modeBadgeText, "配置前 / 配置后实测", "#EAF6EF", "#C9E5D5", "#157042");
        else if (isApplying)
            ApplyBadge(modeBadge, modeBadgeText, "正在配置 · 目标对照", "#FCF2DE", "#ECD9B3", "#8A5A00");
        else
            ApplyBadge(modeBadge, modeBadgeText, "配置前 / 目标对比", "#F0EFEA", "#D7D5CE", "#18181B");

        summaryPills.Children.Clear();
        if (report.ChangeCount > 0)
            summaryPills.Children.Add(MiniPill($"{(report.IsPostApply ? "已变更" : "预计变更")} {report.ChangeCount} 项", "#FCF2DE", "#ECD9B3", "#8A5A00"));
        if (report.MatchCount > 0)
            summaryPills.Children.Add(MiniPill($"{(report.IsPostApply ? "保持一致" : "一致")} {report.MatchCount} 项", "#EAF6EF", "#C9E5D5", "#157042"));
        if (report.UnknownCount > 0)
            summaryPills.Children.Add(MiniPill($"待核实 {report.UnknownCount} 项", "#F4F3EF", "#E6E4DE", "#52524C"));
        if (report.PendingCount > 0)
            summaryPills.Children.Add(MiniPill($"待选择 {report.PendingCount} 项", "#F4F3EF", "#E6E4DE", "#73726B"));

        metaLine.Text = report.IsPostApply
            ? $"实测对比于 {report.ReadAt.LocalDateTime:HH:mm:ss} · 左侧为配置前状态，右侧为配置后读取到的实际状态。"
            : $"读取于 {report.ReadAt.LocalDateTime:HH:mm:ss} · 左侧为当前电脑状态，右侧为应用后的目标状态。";
        recoveryLine.Text = report.RecoveryNote;

        groupsHost.Children.Clear();
        string afterHeader = report.IsPostApply ? "配置后（实际状态）" : "配置后（目标状态）";
        foreach (var group in report.Groups)
        {
            groupsHost.Children.Add(BuildGroupTable(group, afterHeader));
        }
    }

    UIElement BuildGroupTable(ComparisonGroup group, string afterHeader)
    {
        var table = new StackPanel();

        var grpHeader = new Border
        {
            Background = BrushOf("SurfaceMuted", "#F4F3EF"),
            BorderBrush = BrushOf("SidebarBorder", "#E7E6E0"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(14, 8, 14, 8),
            CornerRadius = new CornerRadius(10, 10, 0, 0)
        };
        var grpTitleStack = new DockPanel();
        if (!string.IsNullOrWhiteSpace(group.Description))
        {
            var desc = new TextBlock
            {
                Text = group.Description,
                FontSize = 11.5,
                Foreground = BrushOf("TextMuted", "#73726B"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            DockPanel.SetDock(desc, Dock.Right);
            grpTitleStack.Children.Add(desc);
        }
        grpTitleStack.Children.Add(new TextBlock
        {
            Text = group.Title,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf("TextPrimary", "#141413"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0)
        });
        grpHeader.Child = grpTitleStack;
        table.Children.Add(grpHeader);

        var cols = CreateRowGrid();
        cols.Margin = new Thickness(14, 6, 14, 6);
        AddColText(cols, 0, "配置项目", 11.5, FontWeights.SemiBold, BrushOf("TextMuted", "#73726B"));
        AddColText(cols, 1, "配置前（原状态）", 11.5, FontWeights.SemiBold, BrushOf("TextMuted", "#73726B"));
        AddColText(cols, 2, afterHeader, 11.5, FontWeights.SemiBold, BrushOf("TextMuted", "#73726B"));
        var statusHdr = new TextBlock { Text = "对比结果", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = BrushOf("TextMuted", "#73726B"), HorizontalAlignment = HorizontalAlignment.Right };
        Grid.SetColumn(statusHdr, 3);
        cols.Children.Add(statusHdr);
        table.Children.Add(cols);

        for (int i = 0; i < group.Rows.Length; i++)
        {
            var row = group.Rows[i];
            var line = CreateRowGrid();
            var labelText = new TextBlock
            {
                Text = row.Field,
                FontSize = 12.5,
                Foreground = BrushOf("TextPrimary", "#141413"),
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0),
                ToolTip = string.IsNullOrWhiteSpace(row.Hint) ? null : row.Hint
            };
            Grid.SetColumn(labelText, 0);
            line.Children.Add(labelText);

            var beforeBadge = ValuePill(row.Before, marginRight: 8);
            beforeBadge.HorizontalAlignment = HorizontalAlignment.Left;
            beforeBadge.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(beforeBadge, 1);
            line.Children.Add(beforeBadge);

            var afterBadge = ValuePill(row.After, marginRight: 8);
            afterBadge.HorizontalAlignment = HorizontalAlignment.Left;
            afterBadge.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(afterBadge, 2);
            line.Children.Add(afterBadge);

            var resultBadge = StatusBadge(row.Status);
            resultBadge.HorizontalAlignment = HorizontalAlignment.Right;
            resultBadge.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(resultBadge, 3);
            line.Children.Add(resultBadge);

            var rowBorder = new Border
            {
                Padding = new Thickness(14, 7, 14, 7),
                BorderBrush = HexBrush("#F0EFEA"),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Background = row.Status is "预计变更" or "已变更" ? HexBrush("#FFFCF5") : Brushes.Transparent,
                Child = line
            };
            table.Children.Add(rowBorder);
        }

        return new Border
        {
            Background = Brushes.White,
            BorderBrush = BrushOf("CardBorder", "#E6E4DE"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Margin = new Thickness(0, 0, 0, 10),
            Child = table
        };
    }

    static Grid CreateRowGrid()
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.25, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.05, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.05, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
        return g;
    }

    static void AddColText(Grid grid, int col, string text, double size, FontWeight weight, Brush fg)
    {
        var tb = new TextBlock { Text = text, FontSize = size, FontWeight = weight, Foreground = fg, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(tb, col);
        grid.Children.Add(tb);
    }

    static Border ValuePill(string value, double marginRight = 6)
    {
        var (bg, bd, fg) = value switch
        {
            "开启" or "已配置" => ("#EAF6EF", "#C9E5D5", "#157042"),
            "关闭" or "未设置" => ("#F1F0EC", "#E0DED6", "#52524C"),
            "未能确认" or "未完整开启" or "待核实" => ("#F4F3EF", "#E6E4DE", "#73726B"),
            "选择节点后确定" => ("#FCF2DE", "#ECD9B3", "#8A5A00"),
            _ => ("#F7F7F4", "#E4E2DB", "#18181B")
        };
        return new Border
        {
            Background = HexBrush(bg),
            BorderBrush = HexBrush(bd),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(7, 2, 7, 2),
            Margin = new Thickness(0, 0, marginRight, 0),
            Child = new TextBlock
            {
                Text = value,
                FontSize = 11.5,
                FontWeight = FontWeights.Medium,
                Foreground = HexBrush(fg),
                TextTrimming = TextTrimming.CharacterEllipsis
            }
        };
    }

    static Border StatusBadge(string status)
    {
        var (bg, bd, fg) = status switch
        {
            "预计变更" => ("#FCF2DE", "#ECD9B3", "#8A5A00"),
            "已变更" => ("#18181B", "#18181B", "#FFFFFF"),
            "一致" or "保持一致" => ("#EAF6EF", "#C9E5D5", "#157042"),
            "待选择" => ("#F4F3EF", "#E6E4DE", "#73726B"),
            _ => ("#F4F3EF", "#E0DED6", "#52524C")
        };
        return new Border
        {
            Background = HexBrush(bg),
            BorderBrush = HexBrush(bd),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(7, 2, 7, 2),
            Child = new TextBlock
            {
                Text = status,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = HexBrush(fg)
            }
        };
    }

    static Border MiniPill(string text, string bg, string bd, string fg) => new()
    {
        Background = HexBrush(bg),
        BorderBrush = HexBrush(bd),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(5),
        Padding = new Thickness(8, 2, 8, 2),
        Margin = new Thickness(0, 0, 6, 4),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = HexBrush(fg)
        }
    };

    static void ApplyBadge(Border badge, TextBlock text, string label, string bg, string bd, string fg)
    {
        badge.Background = HexBrush(bg);
        badge.BorderBrush = HexBrush(bd);
        text.Foreground = HexBrush(fg);
        text.Text = label;
    }

    static Brush BrushOf(string key, string fallback)
        => Application.Current?.TryFindResource(key) as Brush ?? HexBrush(fallback);

    static Brush HexBrush(string hex)
        => (Brush)new BrushConverter().ConvertFromString(hex)!;
}
