using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;
using NetworkManager.Core;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Diagnostics;
using NetworkManager.Core.Integration;
using NetworkManager.Core.Maintenance;
using NetworkManager.Core.Recovery;
using AuditLab = NetworkManager.Core.Diagnostics.Lab;
using Path = System.IO.Path;

namespace NetworkManager;

internal sealed class LiveWorkspace : Grid
{
    internal sealed record LivePlan(string Node, string Region, DateTimeOffset? ConfiguredAt);
    internal sealed record NavEntry(string Name, string Subtitle, string Icon);

    static readonly NavEntry[] Entries =
    [
        new("一键配置", "跟着 3 步指引，快速为这台电脑完成海外固定节点与防漏流配置", "\uE713"),
        new("网络验收", "检查当前网络是否防漏流、节点链路是否正常以及浏览器策略记录", "\uE968"),
        new("临时直连", "让指定的国内网站、局域网地址或软件直接连接，不经过海外节点", "\uE8AB"),
        new("快照与恢复", "随时保存当前设置，或一键恢复到首次配置前的原始电脑状态", "\uE81C"),
        new("规则更新", "定期更新国内域名与 IP 直连名单，避免国内常用网站误走海外节点", "\uE895"),
        new("多设备同步", "把配置导出给 Android、iPhone，或通过加密链接同步到另一台电脑", "\uE772"),
        new("日志与诊断", "查看本机健康摘要、验收与错误记录，导出脱敏诊断包或清理旧文件", "\uE9D9"),
        new("帮助与更新", "查看软件更新、新手常见问题，必要时运行高级环境自检", "\uE897")
    ];

    readonly Window owner;
    readonly LocalStore data;
    readonly bool fixture;
    readonly Func<LivePlan?> readPlan;
    readonly Func<Task<LocalState>> readAcceptance;
    readonly Func<SourceChoices> readChoices;
    readonly Func<IReadOnlyList<SnapshotInfo>> readSnapshots;
    readonly Func<LiveActions.PendingAction?> readPending;
    readonly BypassService bypass;
    readonly AuditLab diagnostics;
    readonly Journal journal;

    readonly ListBox nav = new();
    readonly TextBlock heading = new();
    readonly TextBlock subtitle = new();
    readonly Button topRefresh = new() { Content = "刷新状态" };
    readonly Button updatePill = new() { Content = "发现新版本", Visibility = Visibility.Collapsed };
    readonly Border pendingBanner = new() { Visibility = Visibility.Collapsed };
    readonly TextBlock pendingTitle = new();
    readonly TextBlock pendingDetail = new();
    readonly Button pendingButton = new() { Content = "立即恢复" };
    readonly Border dockCard = new() { Visibility = Visibility.Collapsed };
    readonly JobDock dock = new();
    readonly ScrollViewer bodyScroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    readonly UIElement[] pages;

    // Setup page state
    readonly Border heroBadge = new();
    readonly TextBlock heroBadgeText = new();
    readonly TextBlock heroTitle = new();
    readonly TextBlock heroDesc = new();
    readonly WrapPanel heroMeta = new();
    readonly WrapPanel heroActions = new();
    readonly Grid stepperRow = new();
    readonly SelectionForm setupForm = new();
    readonly TextBlock setupLoadNote = new();
    readonly Button applyButton = new() { Content = "核对并开始一键配置", IsEnabled = false };
    readonly Button reloadSubsButton = new() { Content = "刷新订阅列表" };
    readonly Expander moreOps = new() { Header = "更多配置操作（日常无需打开）", Visibility = Visibility.Collapsed };
    readonly SingleFlight<SourceChoices> discovery = new();
    string? sourceRevision;
    bool sourcesLoaded;

    // Audit page state
    readonly AcceptanceView acceptanceView;
    readonly Button fullAuditBtn = new() { Content = "开始完整网络验收" };
    readonly Button quickVerifyBtn = new() { Content = "仅检查连通性" };
    readonly Button readPolicyBtn = new() { Content = "只读检查浏览器策略与扩展记录" };
    readonly TextBlock policyNote = new();
    readonly StackPanel policyRows = new();

    // Bypass page state
    BypassView? savedGroups;
    readonly ComboBox groupList = new();
    readonly TextBox groupTitle = new();
    readonly CheckBox groupOn = new() { Content = "在本机启用" };
    readonly TextBox groupIps = new() { AcceptsReturn = true, Height = 96, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Top };
    readonly TextBox groupDomains = new() { AcceptsReturn = true, Height = 96, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Top };
    readonly TextBox groupApps = new() { AcceptsReturn = true, Height = 96, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Top };
    readonly TextBox groupNote = new() { AcceptsReturn = true, MaxHeight = 68, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Top };
    readonly Button removeGroupBtn = new() { Content = "删除分组", IsEnabled = false };
    readonly TextBlock groupNotice = new();
    readonly Border bypassCard = new();

    // Snapshot page state
    readonly StackPanel snapshotHost = new();
    SnapshotPicker? snapshotPicker;
    readonly Button saveSnapBtn = new() { Content = "立即保存当前快照" };
    readonly Button restoreSnapBtn = new() { Content = "恢复选中的快照", IsEnabled = false };
    readonly TextBlock snapshotNote = new();
    readonly TextBlock manualRecoverNote = new();
    readonly Button manualRecoverBtn = new() { Content = "恢复待处理事务", Visibility = Visibility.Collapsed };

    // Rules update page state
    readonly UpdatePanel manualUpdatePanel = new();
    readonly UpdatePanel scheduleUpdatePanel = new();
    readonly Button updateNowBtn = new() { Content = "立即更新分流规则" };
    readonly Button saveScheduleBtn = new() { Content = "保存定时设置" };
    readonly Button disableScheduleBtn = new() { Content = "停用定时更新" };
    readonly TextBlock rulesNotice = new();

    // Logs page state
    readonly ComboBox logMode = new();
    readonly ComboBox recordList = new() { Visibility = Visibility.Collapsed };
    readonly WrapPanel cleanRow = new() { Visibility = Visibility.Collapsed };
    readonly ComboBox cleanType = new() { Width = 120 };
    readonly ComboBox cleanAge = new() { Width = 92 };
    readonly Button cleanScanBtn = new() { Content = "预览可清理文件" };
    readonly Button cleanConfirmBtn = new() { Content = "永久删除所选文件", IsEnabled = false };
    readonly Expander routineExpander = new() { Header = "常规任务日志", Visibility = Visibility.Collapsed };
    readonly TextBox routineText = new() { IsReadOnly = true, Height = 96, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Top };
    readonly TextBox logText = new() { IsReadOnly = true, Height = 230, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Top, FontFamily = new FontFamily("Consolas, Microsoft YaHei UI") };
    readonly TextBlock logNote = new();
    readonly Button openLogDirBtn = new() { Content = "打开目录" };
    Guid[] logRecords = [];
    FolderKind? openLogKind, currentRecordKind;
    Guid pendingCleanup;
    int logGen;

    // Help & updates page state
    readonly TextBlock releaseStatus = new();
    readonly Button checkReleaseBtn = new() { Content = "检查软件更新" };
    readonly Button installReleaseBtn = new() { Content = "退出并安装签名更新", Visibility = Visibility.Collapsed };
    readonly Button exportZipBtn = new() { Content = "导出纯净便携 ZIP 包" };
    readonly TextBlock packageNote = new();
    readonly Button selfCheckBtn = new() { Content = "运行环境自检" };
    readonly TextBlock selfCheckText = new();
    bool checkingSoftware;
    bool checkedSoftwareOnce;

    LiveActions.PendingAction? currentPending;
    bool busy;
    bool groupsLoaded;
    bool snapshotsLoaded;
    bool rulesLoaded;
    bool logsLoaded;

    public bool IsBusy => busy || (!fixture && setupForm.Importing);

    public LiveWorkspace(Window owner, LocalStore data)
        : this(owner, data, false, null, null, null, null, null)
    {
    }

    internal LiveWorkspace(
        Window owner,
        LocalStore data,
        bool previewFixture,
        Func<LivePlan?>? readPlan,
        Func<Task<LocalState>>? readAcceptance,
        Func<SourceChoices>? readChoices,
        Func<IReadOnlyList<SnapshotInfo>>? readSnapshots,
        Func<LiveActions.PendingAction?>? readPending)
    {
        this.owner = owner;
        this.data = data;
        fixture = previewFixture;
        this.readPlan = readPlan ?? (() => ReadDiskPlan(data.Root));
        this.readAcceptance = readAcceptance ?? (() => Task.Run(WindowsHost.ReadAcceptance));
        this.readChoices = readChoices ?? WindowsHost.Choices;
        this.readSnapshots = readSnapshots ?? WindowsHost.Snapshots;
        this.readPending = readPending ?? (() => LiveActions.InspectPending(data.Root));
        bypass = new BypassService(data.Root);
        diagnostics = new AuditLab(data);
        journal = new Journal(data.Root);
        acceptanceView = new AcceptanceView(this.readAcceptance);

        ApplyStyle(topRefresh, "SecondaryButton");
        ApplyStyle(reloadSubsButton, "SecondaryButton");
        ApplyStyle(quickVerifyBtn, "SecondaryButton");
        ApplyStyle(readPolicyBtn, "SecondaryButton");
        ApplyStyle(saveSnapBtn, "SecondaryButton");
        ApplyStyle(disableScheduleBtn, "SecondaryButton");
        ApplyStyle(openLogDirBtn, "SecondaryButton");
        ApplyStyle(cleanScanBtn, "SecondaryButton");
        ApplyStyle(cleanConfirmBtn, "DangerButton");
        ApplyStyle(removeGroupBtn, "DangerOutlineButton");
        ApplyStyle(pendingButton, "DangerButton");
        ApplyStyle(exportZipBtn, "SecondaryButton");
        ApplyStyle(selfCheckBtn, "SecondaryButton");
        ApplyStyle(updatePill, "GhostButton");
        ApplyStyle(manualRecoverBtn, "DangerOutlineButton");

        Background = BrushOf("AppBg", "#F5F7FB");
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(228) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var sidebar = BuildSidebar();
        SetColumn(sidebar, 0);
        Children.Add(sidebar);

        pages =
        [
            BuildSetupPage(),
            BuildAuditPage(),
            BuildBypassPage(),
            BuildSnapshotsPage(),
            BuildRulesPage(),
            BuildDevicesPage(),
            BuildLogsPage(),
            BuildHelpPage()
        ];

        var main = BuildMainShell();
        SetColumn(main, 1);
        Children.Add(main);

        if (!fixture) setupForm.EnableImport(data);
        setupForm.Changed += UpdateApplyEnabled;

        nav.ItemsSource = Entries;
        nav.SelectionChanged += (_, _) => OnNavigate();
        nav.SelectedIndex = 0;

        topRefresh.Click += async (_, _) => await RefreshCurrentPage();
        updatePill.Click += (_, _) => nav.SelectedIndex = 7;
        pendingButton.Click += async (_, _) => await RecoverPendingAsync();

        if (!fixture)
        {
            Loaded += async (_, _) =>
            {
                await RefreshHomeAndPendingAsync();
                await LoadSourcesAsync(false);
                _ = CheckSoftwareAsync(false);
            };
        }
    }

    static Brush BrushOf(string key, string fallback)
        => Application.Current?.TryFindResource(key) as Brush ?? (Brush)new BrushConverter().ConvertFromString(fallback)!;

    static void ApplyStyle(FrameworkElement element, string key)
    {
        if (Application.Current?.TryFindResource(key) is Style style) element.Style = style;
    }

    static Border Card(UIElement child, string styleKey = "Card", double bottomMargin = 16)
    {
        var border = new Border { Child = child, Margin = new Thickness(0, 0, 0, bottomMargin) };
        ApplyStyle(border, styleKey);
        return border;
    }

    static TextBlock TitleText(string text, double size = 15.5) => new()
    {
        Text = text,
        FontSize = size,
        FontWeight = FontWeights.SemiBold,
        Foreground = BrushOf("TextPrimary", "#0F172A")
    };

    static TextBlock MutedText(string text, Thickness? margin = null) => new()
    {
        Text = text,
        FontSize = 13,
        Foreground = BrushOf("TextMuted", "#64748B"),
        TextWrapping = TextWrapping.Wrap,
        LineHeight = 20,
        Margin = margin ?? new Thickness(0)
    };

    static Border Pill(string text, string bgHex, string fgHex)
    {
        return new Border
        {
            Background = (Brush)new BrushConverter().ConvertFromString(bgHex)!,
            CornerRadius = new CornerRadius(99),
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 0, 8, 6),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)new BrushConverter().ConvertFromString(fgHex)!
            }
        };
    }

    static LivePlan? ReadDiskPlan(string root)
    {
        try
        {
            string file = Path.Combine(root, "plan.json");
            if (!File.Exists(file)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
            var el = doc.RootElement;
            string node = el.TryGetProperty("node", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";
            string region = el.TryGetProperty("region", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() ?? "" : "";
            DateTimeOffset? at = null;
            if (el.TryGetProperty("configured_at", out var c) && c.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(c.GetString(), out var parsed)) at = parsed;
            return new LivePlan(node, region, at);
        }
        catch { return null; }
    }

    Border BuildSidebar()
    {
        var dockPanel = new DockPanel { LastChildFill = true };

        // Brand Header
        var brand = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(18, 22, 16, 20) };
        var iconPath = new System.Windows.Shapes.Path
        {
            Stroke = Brushes.White,
            StrokeThickness = 2.2,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Data = Geometry.Parse("M 1,15 L 1,1 L 17,15 L 17,1 M 5,1 L 12,1 M 5,15 L 12,15")
        };
        var logo = new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(10),
            Background = BrushOf("Accent", "#0D7A6F"),
            Child = iconPath
        };
        var titles = new StackPanel { Margin = new Thickness(11, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(new TextBlock { Text = "网络配置中心", FontSize = 15.5, FontWeight = FontWeights.Bold, Foreground = BrushOf("TextPrimary", "#0F172A") });
        titles.Children.Add(new TextBlock { Text = "Windows 11 本机版", FontSize = 11.5, Foreground = BrushOf("TextMuted", "#64748B"), Margin = new Thickness(0, 1, 0, 0) });
        brand.Children.Add(logo);
        brand.Children.Add(titles);
        DockPanel.SetDock(brand, Dock.Top);
        dockPanel.Children.Add(brand);

        // Footer
        var footer = new StackPanel { Margin = new Thickness(18, 12, 18, 18) };
        var statusLine = new StackPanel { Orientation = Orientation.Horizontal };
        statusLine.Children.Add(new Ellipse { Width = 8, Height = 8, Fill = BrushOf("Accent", "#0D7A6F"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0) });
        statusLine.Children.Add(new TextBlock { Text = "本机版已就绪", FontSize = 12.5, Foreground = BrushOf("AccentText", "#0F5E56"), FontWeight = FontWeights.Medium });
        footer.Children.Add(statusLine);
        footer.Children.Add(new TextBlock { Text = "版本 v" + Program.Version, FontSize = 12, Foreground = BrushOf("TextMuted", "#64748B"), Margin = new Thickness(0, 5, 0, 0) });
        updatePill.Margin = new Thickness(0, 10, 0, 0);
        updatePill.HorizontalAlignment = HorizontalAlignment.Left;
        footer.Children.Add(updatePill);
        DockPanel.SetDock(footer, Dock.Bottom);
        dockPanel.Children.Add(footer);

        // Nav ListBox Template (custom clean pill + left bar)
        nav.Background = Brushes.Transparent;
        nav.BorderThickness = new Thickness(0);
        nav.Margin = new Thickness(10, 0, 10, 0);
        nav.Padding = new Thickness(0);
        AutomationProperties.SetName(nav, "功能导航");
        var navTemplate = new ControlTemplate(typeof(ListBox));
        var navScroll = new FrameworkElementFactory(typeof(ScrollViewer));
        navScroll.SetValue(FocusableProperty, false);
        navScroll.AppendChild(new FrameworkElementFactory(typeof(ItemsPresenter)));
        navTemplate.VisualTree = navScroll;
        nav.Template = navTemplate;

        var itemFactory = new FrameworkElementFactory(typeof(StackPanel));
        itemFactory.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        var ico = new FrameworkElementFactory(typeof(TextBlock));
        ico.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(NavEntry.Icon)));
        ico.SetValue(TextBlock.FontFamilyProperty, new FontFamily("Segoe MDL2 Assets"));
        ico.SetValue(TextBlock.FontSizeProperty, 15.5);
        ico.SetValue(WidthProperty, 28.0);
        ico.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        var lbl = new FrameworkElementFactory(typeof(TextBlock));
        lbl.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(NavEntry.Name)));
        lbl.SetValue(TextBlock.FontSizeProperty, 14.0);
        lbl.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        itemFactory.AppendChild(ico);
        itemFactory.AppendChild(lbl);
        nav.ItemTemplate = new DataTemplate(typeof(NavEntry)) { VisualTree = itemFactory };

        var containerStyle = new Style(typeof(ListBoxItem));
        containerStyle.Setters.Add(new Setter(Control.ForegroundProperty, BrushOf("TextSecondary", "#475569")));
        containerStyle.Setters.Add(new Setter(CursorProperty, System.Windows.Input.Cursors.Hand));
        var rowTemplate = new ControlTemplate(typeof(ListBoxItem));
        var rowBorder = new FrameworkElementFactory(typeof(Border), "Row");
        rowBorder.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        rowBorder.SetValue(Border.CornerRadiusProperty, new CornerRadius(9));
        rowBorder.SetValue(Border.PaddingProperty, new Thickness(12, 10, 12, 10));
        rowBorder.SetValue(MarginProperty, new Thickness(0, 2, 0, 2));
        var rowGrid = new FrameworkElementFactory(typeof(Grid));
        var bar = new FrameworkElementFactory(typeof(Border), "Bar");
        bar.SetValue(WidthProperty, 3.0);
        bar.SetValue(HeightProperty, 16.0);
        bar.SetValue(Border.CornerRadiusProperty, new CornerRadius(2));
        bar.SetValue(Border.BackgroundProperty, BrushOf("Accent", "#0D7A6F"));
        bar.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Left);
        bar.SetValue(MarginProperty, new Thickness(-8, 0, 0, 0));
        bar.SetValue(VisibilityProperty, Visibility.Collapsed);
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        rowGrid.AppendChild(bar);
        rowGrid.AppendChild(presenter);
        rowBorder.AppendChild(rowGrid);
        rowTemplate.VisualTree = rowBorder;

        var hover = new Trigger { Property = ListBoxItem.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, BrushOf("NeutralBg", "#F1F5F9"), "Row"));
        rowTemplate.Triggers.Add(hover);

        var selected = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
        selected.Setters.Add(new Setter(Border.BackgroundProperty, BrushOf("AccentSoft", "#E8F7F4"), "Row"));
        selected.Setters.Add(new Setter(Control.ForegroundProperty, BrushOf("AccentText", "#0F5E56")));
        selected.Setters.Add(new Setter(Control.FontWeightProperty, FontWeights.SemiBold));
        selected.Setters.Add(new Setter(VisibilityProperty, Visibility.Visible, "Bar"));
        rowTemplate.Triggers.Add(selected);

        containerStyle.Setters.Add(new Setter(Control.TemplateProperty, rowTemplate));
        nav.ItemContainerStyle = containerStyle;

        dockPanel.Children.Add(nav);

        return new Border
        {
            Background = BrushOf("SidebarBg", "#FFFFFF"),
            BorderBrush = BrushOf("SidebarBorder", "#E6ECF4"),
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = dockPanel
        };
    }

    Grid BuildMainShell()
    {
        var shell = new Grid();
        shell.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        shell.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        shell.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        shell.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Header
        var header = new DockPanel { Margin = new Thickness(28, 22, 28, 12) };
        topRefresh.Padding = new Thickness(14, 7, 14, 7);
        topRefresh.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(topRefresh, Dock.Right);
        header.Children.Add(topRefresh);
        var headerText = new StackPanel();
        heading.FontSize = 22;
        heading.FontWeight = FontWeights.Bold;
        heading.Foreground = BrushOf("TextPrimary", "#0F172A");
        ApplyStyle(subtitle, "PageSubtitle");
        headerText.Children.Add(heading);
        headerText.Children.Add(subtitle);
        header.Children.Add(headerText);
        SetRow(header, 0);
        shell.Children.Add(header);

        // Global Pending Recovery Alert
        var alertInner = new DockPanel();
        DockPanel.SetDock(pendingButton, Dock.Right);
        pendingButton.VerticalAlignment = VerticalAlignment.Center;
        pendingButton.Margin = new Thickness(14, 0, 0, 0);
        alertInner.Children.Add(pendingButton);
        var alertText = new StackPanel();
        pendingTitle.FontSize = 14.5;
        pendingTitle.FontWeight = FontWeights.SemiBold;
        pendingTitle.Foreground = BrushOf("DangerText", "#B91C1C");
        pendingDetail.FontSize = 13;
        pendingDetail.Foreground = new SolidColorBrush(Color.FromRgb(0x7F, 0x1D, 0x1D));
        pendingDetail.TextWrapping = TextWrapping.Wrap;
        pendingDetail.Margin = new Thickness(0, 3, 0, 0);
        alertText.Children.Add(pendingTitle);
        alertText.Children.Add(pendingDetail);
        alertInner.Children.Add(alertText);
        pendingBanner.Child = alertInner;
        ApplyStyle(pendingBanner, "AlertCard");
        pendingBanner.Margin = new Thickness(28, 0, 28, 12);
        SetRow(pendingBanner, 1);
        shell.Children.Add(pendingBanner);

        // Page Content
        var contentHost = new StackPanel { MaxWidth = 920, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(28, 4, 28, 22) };
        foreach (var p in pages) contentHost.Children.Add(p);
        bodyScroll.Content = contentHost;
        SetRow(bodyScroll, 2);
        shell.Children.Add(bodyScroll);

        // Job Dock Drawer
        dock.Margin = new Thickness(0);
        dockCard.Child = dock;
        ApplyStyle(dockCard, "Card");
        dockCard.Margin = new Thickness(28, 0, 28, 16);
        dockCard.Padding = new Thickness(18, 14, 18, 14);
        SetRow(dockCard, 3);
        shell.Children.Add(dockCard);

        return shell;
    }

    UIElement BuildSetupPage()
    {
        var stack = new StackPanel();

        // Hero Status Card
        var heroStack = new StackPanel();
        var topRow = new DockPanel();
        heroBadge.CornerRadius = new CornerRadius(99);
        heroBadge.Padding = new Thickness(11, 4, 11, 4);
        heroBadge.Margin = new Thickness(0, 0, 10, 0);
        heroBadge.VerticalAlignment = VerticalAlignment.Center;
        heroBadgeText.FontSize = 12;
        heroBadgeText.FontWeight = FontWeights.SemiBold;
        heroBadge.Child = heroBadgeText;
        DockPanel.SetDock(heroBadge, Dock.Left);
        topRow.Children.Add(heroBadge);
        heroTitle.FontSize = 19;
        heroTitle.FontWeight = FontWeights.Bold;
        heroTitle.Foreground = BrushOf("TextPrimary", "#0F172A");
        heroTitle.VerticalAlignment = VerticalAlignment.Center;
        topRow.Children.Add(heroTitle);
        heroStack.Children.Add(topRow);
        heroDesc.FontSize = 13.5;
        heroDesc.Foreground = BrushOf("TextSecondary", "#475569");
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
                Background = BrushOf("Accent", "#0D7A6F"),
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 1, 9, 0),
                Child = new TextBlock { Text = steps[i].Step, Foreground = Brushes.White, FontSize = 12, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            };
            var txt = new StackPanel();
            txt.Children.Add(new TextBlock { Text = steps[i].Title, FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = BrushOf("TextPrimary", "#0F172A") });
            txt.Children.Add(new TextBlock { Text = steps[i].Detail, FontSize = 12, Foreground = BrushOf("TextSecondary", "#475569"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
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
        var formHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(reloadSubsButton, Dock.Right);
        reloadSubsButton.Padding = new Thickness(12, 6, 12, 6);
        reloadSubsButton.Click += async (_, _) => await LoadSourcesAsync(true);
        formHeader.Children.Add(reloadSubsButton);
        var fTitles = new StackPanel();
        fTitles.Children.Add(TitleText("选择你的海外节点"));
        fTitles.Children.Add(MutedText("新手保持默认「单节点」即可；支持双节点链式、静态 IP 出口与加密链接导入。", new Thickness(0, 3, 12, 0)));
        formHeader.Children.Add(fTitles);
        formPanel.Children.Add(formHeader);

        setupLoadNote.FontSize = 13;
        setupLoadNote.Foreground = BrushOf("AccentText", "#0F5E56");
        setupLoadNote.TextWrapping = TextWrapping.Wrap;
        setupLoadNote.Margin = new Thickness(0, 0, 0, 8);
        formPanel.Children.Add(setupLoadNote);

        formPanel.Children.Add(setupForm);

        var ctaRow = new DockPanel { Margin = new Thickness(0, 18, 0, 0) };
        applyButton.Padding = new Thickness(22, 10, 22, 10);
        applyButton.FontSize = 14;
        applyButton.Click += async (_, _) => await ApplyNowAsync();
        DockPanel.SetDock(applyButton, Dock.Left);
        ctaRow.Children.Add(applyButton);
        var ctaHint = MutedText("点击后先预览变更清单，再弹出 Windows 管理员授权。配置完成后会自动进行约 1–2 分钟网络验收（会短暂断网）。", new Thickness(14, 0, 0, 0));
        ctaHint.VerticalAlignment = VerticalAlignment.Center;
        ctaRow.Children.Add(ctaHint);
        formPanel.Children.Add(ctaRow);
        stack.Children.Add(Card(formPanel));

        // 6-item What This Does Grid
        var whatPanel = new StackPanel();
        whatPanel.Children.Add(TitleText("一键配置会帮你完成什么"));
        whatPanel.Children.Add(MutedText("全部变更均保留首次恢复点，随时可以在左侧「快照与恢复」一键还原。", new Thickness(0, 3, 0, 12)));
        var grid = new UniformGrid { Columns = 3 };
        (string Title, string Desc)[] effects =
        [
            ("固定海外节点分流", "海外流量固定走你选的节点，国内网站自动直连，不乱跳节点。"),
            ("防漏流严格防火墙", "节点波动时保留国内直连；代理内核停止时自动阻断公网防泄漏。"),
            ("关闭系统 IPv6", "禁用系统与网卡 IPv6 绑定，减少双栈绕行漏出真实地址的风险。"),
            ("自动匹配地区与时区", "关闭自动定位与校时，按你选择的出口地区调整时区与区域格式。"),
            ("清理旧代理冲突", "移除残留系统代理及 Git / npm / Docker 旧代理，统一由 TUN 接管。"),
            ("浏览器 WebRTC 防护", "为 Chrome、Edge、Firefox 写入可逆的受管 WebRTC 防护策略。")
        ];
        foreach (var item in effects)
        {
            var mini = new StackPanel();
            mini.Children.Add(new TextBlock { Text = item.Title, FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = BrushOf("TextPrimary", "#0F172A") });
            mini.Children.Add(MutedText(item.Desc, new Thickness(0, 4, 0, 0)));
            var border = Card(mini, "SubtleCard", 0);
            border.Margin = new Thickness(0, 0, 10, 10);
            grid.Children.Add(border);
        }
        whatPanel.Children.Add(grid);
        stack.Children.Add(Card(whatPanel));

        // Advanced Ops (shown when configured)
        var moreStack = new StackPanel();
        moreStack.Children.Add(MutedText("通常不需要用到这些按钮，仅在你修复当前配置或需要按首次基线重配时使用。", new Thickness(0, 0, 0, 10)));
        var moreButtons = new WrapPanel();
        var supp = new Button { Content = "补充配置（修复规则与设置）", Margin = new Thickness(0, 0, 10, 6) };
        var reconfig = new Button { Content = "恢复最早状态并重新配置", Margin = new Thickness(0, 0, 0, 6) };
        ApplyStyle(supp, "SecondaryButton");
        ApplyStyle(reconfig, "SecondaryButton");
        supp.Click += async (_, _) => await RunSimpleActionAsync(4, "按当前配置记录补充规则与系统设置？");
        reconfig.Click += async (_, _) => await RunSimpleActionAsync(5, "先恢复首次原始状态，再按当前记录重新配置？此操作需要管理员权限。");
        moreButtons.Children.Add(supp);
        moreButtons.Children.Add(reconfig);
        moreStack.Children.Add(moreButtons);
        moreOps.Content = moreStack;
        moreOps.Margin = new Thickness(0, 0, 0, 8);
        stack.Children.Add(moreOps);

        return stack;
    }

    UIElement BuildAuditPage()
    {
        var stack = new StackPanel();
        var statusPanel = new StackPanel();
        statusPanel.Children.Add(TitleText("当前验收状态"));
        statusPanel.Children.Add(MutedText("配置写入与实际联网验收分开记录。建议在首次配置、系统更新或网络异常后跑一次完整验收。", new Thickness(0, 3, 0, 6)));
        statusPanel.Children.Add(acceptanceView);
        stack.Children.Add(Card(statusPanel));

        var actionsGrid = new UniformGrid { Columns = 2, Margin = new Thickness(0, 0, 0, 16) };
        var fullCard = new StackPanel();
        fullCard.Children.Add(TitleText("完整网络验收（推荐）"));
        fullCard.Children.Add(MutedText("依次验证防火墙、节点故障保护、TUN 接管、IPv6 与恢复后状态，全程约 1–2 分钟，期间公网会短暂中断。", new Thickness(0, 5, 0, 14)));
        fullAuditBtn.HorizontalAlignment = HorizontalAlignment.Left;
        fullAuditBtn.Click += async (_, _) => await RunSimpleActionAsync(6, "完整网络验收会短暂中断公网（约 1–2 分钟），请先保存正在进行的工作。\n确认立即开始？");
        fullCard.Children.Add(fullAuditBtn);
        var fullBorder = Card(fullCard, "Card", 0);
        fullBorder.Margin = new Thickness(0, 0, 8, 0);
        actionsGrid.Children.Add(fullBorder);

        var quickCard = new StackPanel();
        quickCard.Children.Add(TitleText("快速连通性检查"));
        quickCard.Children.Add(MutedText("仅测试当前固定节点链路与 DNS 解析是否可用，不中断网络，也不代表通过完整防漏流验收。", new Thickness(0, 5, 0, 14)));
        quickVerifyBtn.HorizontalAlignment = HorizontalAlignment.Left;
        quickVerifyBtn.Click += async (_, _) => await RunSimpleActionAsync(7, "运行快速连通性检查？（不会中断本机网络）");
        quickCard.Children.Add(quickVerifyBtn);
        var quickBorder = Card(quickCard, "Card", 0);
        quickBorder.Margin = new Thickness(8, 0, 0, 0);
        actionsGrid.Children.Add(quickBorder);
        stack.Children.Add(actionsGrid);

        var browserPanel = new StackPanel();
        browserPanel.Children.Add(TitleText("浏览器 WebRTC 防护记录"));
        policyNote.Text = "仅只读检查 Chrome、Edge、Firefox 的受管策略和默认用户目录扩展记录；真实浏览器运行效果未验证。";
        policyNote.FontSize = 13;
        policyNote.Foreground = BrushOf("TextMuted", "#64748B");
        policyNote.TextWrapping = TextWrapping.Wrap;
        policyNote.Margin = new Thickness(0, 4, 0, 10);
        browserPanel.Children.Add(policyNote);
        readPolicyBtn.HorizontalAlignment = HorizontalAlignment.Left;
        readPolicyBtn.Click += async (_, _) => await ReadPoliciesAsync();
        browserPanel.Children.Add(readPolicyBtn);
        policyRows.Margin = new Thickness(0, 12, 0, 0);
        browserPanel.Children.Add(policyRows);
        stack.Children.Add(Card(browserPanel));
        return stack;
    }

    UIElement BuildBypassPage()
    {
        var stack = new StackPanel();
        var panel = new StackPanel();
        panel.Children.Add(TitleText("直连分组管理"));
        panel.Children.Add(MutedText("每行填写一条规则。保存后将更新本机托管规则，受影响连接可能会短暂重连。", new Thickness(0, 3, 0, 12)));

        var toolbar = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var refreshBtn = new Button { Content = "刷新", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 6, 12, 6) };
        var newBtn = new Button { Content = "新建分组", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 6, 12, 6) };
        var disableBtn = new Button { Content = "全部关闭", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 6, 12, 6) };
        ApplyStyle(refreshBtn, "SecondaryButton");
        ApplyStyle(newBtn, "SecondaryButton");
        ApplyStyle(disableBtn, "SecondaryButton");
        DockPanel.SetDock(disableBtn, Dock.Right);
        DockPanel.SetDock(refreshBtn, Dock.Right);
        DockPanel.SetDock(newBtn, Dock.Right);
        toolbar.Children.Add(disableBtn);
        toolbar.Children.Add(refreshBtn);
        toolbar.Children.Add(newBtn);
        AutomationProperties.SetName(groupList, "已保存的直连分组");
        toolbar.Children.Add(groupList);
        panel.Children.Add(toolbar);

        var nameRow = new DockPanel { Margin = new Thickness(0, 2, 0, 12) };
        DockPanel.SetDock(groupOn, Dock.Right);
        groupOn.Margin = new Thickness(16, 0, 0, 0);
        groupOn.VerticalAlignment = VerticalAlignment.Center;
        nameRow.Children.Add(groupOn);
        var nameLbl = new TextBlock { Text = "分组名称", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0), Foreground = BrushOf("TextSecondary", "#475569") };
        nameRow.Children.Add(nameLbl);
        AutomationProperties.SetName(groupTitle, "分组名称");
        nameRow.Children.Add(groupTitle);
        panel.Children.Add(nameRow);

        var cols = new UniformGrid { Columns = 3, Margin = new Thickness(0, 0, 0, 12) };
        UIElement Box(string title, TextBox input, Thickness margin)
        {
            var s = new StackPanel { Margin = margin };
            s.Children.Add(new TextBlock { Text = title, FontSize = 12.5, Foreground = BrushOf("TextSecondary", "#475569"), Margin = new Thickness(0, 0, 0, 5) });
            AutomationProperties.SetName(input, title);
            s.Children.Add(input);
            return s;
        }
        cols.Children.Add(Box("IPv4 或网段（如 192.168.1.0/24）", groupIps, new Thickness(0, 0, 8, 0)));
        cols.Children.Add(Box("域名或 +.后缀（如 +.example.com）", groupDomains, new Thickness(4, 0, 4, 0)));
        cols.Children.Add(Box("进程文件名（如 WeChat.exe）", groupApps, new Thickness(8, 0, 0, 0)));
        panel.Children.Add(cols);

        var noteRow = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        noteRow.Children.Add(new TextBlock { Text = "备注说明", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0), Foreground = BrushOf("TextSecondary", "#475569") });
        AutomationProperties.SetName(groupNote, "分组备注");
        noteRow.Children.Add(groupNote);
        panel.Children.Add(noteRow);

        var actions = new WrapPanel();
        var saveBtn = new Button { Content = "保存分组", Margin = new Thickness(0, 0, 10, 0) };
        actions.Children.Add(saveBtn);
        actions.Children.Add(removeGroupBtn);
        panel.Children.Add(actions);

        groupNotice.FontSize = 13;
        groupNotice.TextWrapping = TextWrapping.Wrap;
        groupNotice.Foreground = BrushOf("TextMuted", "#64748B");
        groupNotice.Margin = new Thickness(0, 10, 0, 0);
        panel.Children.Add(groupNotice);

        groupList.SelectionChanged += (_, _) => ShowSelectedGroup();
        refreshBtn.Click += (_, _) => LoadGroups();
        newBtn.Click += (_, _) => { groupList.SelectedIndex = -1; ShowSelectedGroup(); groupTitle.Focus(); };
        saveBtn.Click += async (_, _) => await CommitGroupsAsync("save");
        disableBtn.Click += async (_, _) => await CommitGroupsAsync("disable");
        removeGroupBtn.Click += async (_, _) => await CommitGroupsAsync("delete");

        bypassCard.Child = panel;
        ApplyStyle(bypassCard, "Card");
        stack.Children.Add(bypassCard);
        return stack;
    }

    UIElement BuildSnapshotsPage()
    {
        var stack = new StackPanel();
        stack.Children.Add(Card(MutedText("首次配置前已自动封存「首次恢复点」，受到保护不可删除。随时选中恢复点并点击「恢复选中的快照」，即可把电脑还原到配置前的状态。"), "InfoCard"));

        var card = new StackPanel();
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var reloadBtn = new Button { Content = "刷新列表", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 6, 12, 6) };
        ApplyStyle(reloadBtn, "SecondaryButton");
        DockPanel.SetDock(reloadBtn, Dock.Right);
        DockPanel.SetDock(saveSnapBtn, Dock.Right);
        saveSnapBtn.Padding = new Thickness(12, 6, 12, 6);
        header.Children.Add(reloadBtn);
        header.Children.Add(saveSnapBtn);
        header.Children.Add(TitleText("本机恢复点"));
        card.Children.Add(header);

        card.Children.Add(snapshotHost);
        snapshotNote.FontSize = 13;
        snapshotNote.Foreground = BrushOf("TextMuted", "#64748B");
        snapshotNote.TextWrapping = TextWrapping.Wrap;
        snapshotNote.Margin = new Thickness(0, 8, 0, 12);
        card.Children.Add(snapshotNote);

        restoreSnapBtn.HorizontalAlignment = HorizontalAlignment.Left;
        card.Children.Add(restoreSnapBtn);
        stack.Children.Add(Card(card));

        var recoveryBox = new StackPanel();
        manualRecoverNote.Text = "当前没有待恢复的中断事务。只有极少数异常中断后才需要在这里手动处理。";
        manualRecoverNote.FontSize = 13;
        manualRecoverNote.Foreground = BrushOf("TextMuted", "#64748B");
        manualRecoverNote.TextWrapping = TextWrapping.Wrap;
        recoveryBox.Children.Add(manualRecoverNote);
        manualRecoverBtn.Margin = new Thickness(0, 10, 0, 0);
        manualRecoverBtn.HorizontalAlignment = HorizontalAlignment.Left;
        manualRecoverBtn.Click += async (_, _) => await RecoverPendingAsync();
        recoveryBox.Children.Add(manualRecoverBtn);
        stack.Children.Add(new Expander { Header = "异常处理：未完成事务恢复", Content = recoveryBox, IsExpanded = false });

        reloadBtn.Click += (_, _) => LoadSnapshots();
        saveSnapBtn.Click += async (_, _) => { await RunSimpleActionAsync(3, "保存一份当前系统状态的快照？"); LoadSnapshots(); };
        restoreSnapBtn.Click += async (_, _) => await RestoreSelectedSnapshotAsync();
        return stack;
    }

    UIElement BuildRulesPage()
    {
        var stack = new StackPanel();

        var manualCard = new StackPanel();
        manualCard.Children.Add(TitleText("手动更新分流规则"));
        manualCard.Children.Add(MutedText("从可信规则源拉取最新国内域名与 IP 直连列表；如果变化幅度较大，会先暂停并请你人工确认。", new Thickness(0, 3, 0, 10)));
        manualCard.Children.Add(manualUpdatePanel);
        updateNowBtn.Margin = new Thickness(0, 12, 0, 0);
        updateNowBtn.HorizontalAlignment = HorizontalAlignment.Left;
        updateNowBtn.Click += async (_, _) => await UpdateRulesNowAsync();
        manualCard.Children.Add(updateNowBtn);
        stack.Children.Add(Card(manualCard));

        var schedCard = new StackPanel();
        schedCard.Children.Add(TitleText("定时自动更新"));
        schedCard.Children.Add(MutedText("按你设定的时间与频率自动在后台刷新规则，无需手动操作。", new Thickness(0, 3, 0, 10)));
        schedCard.Children.Add(scheduleUpdatePanel);
        var btns = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        saveScheduleBtn.Margin = new Thickness(0, 0, 10, 0);
        saveScheduleBtn.Click += async (_, _) => await SaveScheduleAsync();
        disableScheduleBtn.Click += async (_, _) => await DisableScheduleAsync();
        btns.Children.Add(saveScheduleBtn);
        btns.Children.Add(disableScheduleBtn);
        schedCard.Children.Add(btns);
        rulesNotice.FontSize = 13;
        rulesNotice.Foreground = BrushOf("TextMuted", "#64748B");
        rulesNotice.TextWrapping = TextWrapping.Wrap;
        rulesNotice.Margin = new Thickness(0, 10, 0, 0);
        schedCard.Children.Add(rulesNotice);
        stack.Children.Add(Card(schedCard));
        return stack;
    }

    UIElement BuildDevicesPage()
    {
        var stack = new StackPanel();
        var grid = new UniformGrid { Columns = 3, Margin = new Thickness(0, 0, 0, 16) };
        (string Title, string Desc)[] platforms =
        [
            ("Android 手机", "导出 YAML 文件，用 Clash Meta 直接导入使用。"),
            ("iPhone / iPad", "导出 CONF 文件，用 Shadowrocket 导入使用。"),
            ("其他 Windows 电脑", "上传到你的私密 Secret Gist，在新电脑上一键导入（直连分组支持密码加密）。")
        ];
        foreach (var item in platforms)
        {
            var p = new StackPanel();
            p.Children.Add(TitleText(item.Title, 14.5));
            p.Children.Add(MutedText(item.Desc, new Thickness(0, 6, 0, 0)));
            var c = Card(p, "Card", 0);
            c.Margin = new Thickness(0, 0, 10, 0);
            grid.Children.Add(c);
        }
        stack.Children.Add(grid);

        var openCard = new StackPanel();
        openCard.Children.Add(TitleText("导出与同步向导"));
        openCard.Children.Add(MutedText("请先在本机完成「一键配置」。导出的文件和 Secret Gist 链接包含节点凭据，请妥善保管、切勿公开分享。", new Thickness(0, 4, 0, 14)));
        var openBtn = new Button { Content = "打开多设备导出与同步向导", HorizontalAlignment = HorizontalAlignment.Left };
        openBtn.Click += (_, _) => { if (!fixture && !busy) DeviceWindow.Open(owner, data); };
        openCard.Children.Add(openBtn);
        stack.Children.Add(Card(openCard));
        return stack;
    }

    UIElement BuildLogsPage()
    {
        var stack = new StackPanel();
        var panel = new StackPanel();
        var toolbar = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var exportBtn = new Button { Content = "导出脱敏诊断包", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 6, 12, 6) };
        var refreshBtn = new Button { Content = "刷新", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 6, 12, 6) };
        ApplyStyle(refreshBtn, "SecondaryButton");
        DockPanel.SetDock(exportBtn, Dock.Right);
        DockPanel.SetDock(refreshBtn, Dock.Right);
        toolbar.Children.Add(exportBtn);
        toolbar.Children.Add(refreshBtn);
        logMode.ItemsSource = new[] { "本地健康摘要", "历史网络验收", "最近操作日志", "错误日志", "演练恢复", "重配记录", "性能统计", "存储与清理" };
        logMode.SelectedIndex = 0;
        AutomationProperties.SetName(logMode, "日志类别");
        toolbar.Children.Add(logMode);
        panel.Children.Add(toolbar);

        recordList.Margin = new Thickness(0, 0, 0, 8);
        AutomationProperties.SetName(recordList, "本地历史记录");
        panel.Children.Add(recordList);

        cleanType.ItemsSource = new[] { "性能记录", "旧任务日志", "旧安装包" };
        cleanType.SelectedIndex = 0;
        cleanAge.ItemsSource = new[] { "7 天", "30 天", "90 天", "180 天" };
        cleanAge.SelectedIndex = 1;
        cleanRow.Margin = new Thickness(0, 0, 0, 8);
        cleanAge.Margin = new Thickness(8, 0, 8, 0);
        cleanConfirmBtn.Margin = new Thickness(8, 0, 0, 0);
        cleanRow.Children.Add(cleanType);
        cleanRow.Children.Add(cleanAge);
        cleanRow.Children.Add(cleanScanBtn);
        cleanRow.Children.Add(cleanConfirmBtn);
        panel.Children.Add(cleanRow);

        routineExpander.Content = routineText;
        routineExpander.Margin = new Thickness(0, 0, 0, 8);
        panel.Children.Add(routineExpander);

        AutomationProperties.SetName(logText, "本地记录详情");
        logText.Background = BrushOf("SurfaceMuted", "#F8FAFC");
        panel.Children.Add(logText);

        var foot = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(openLogDirBtn, Dock.Right);
        openLogDirBtn.Padding = new Thickness(12, 6, 12, 6);
        foot.Children.Add(openLogDirBtn);
        logNote.FontSize = 13;
        logNote.Foreground = BrushOf("TextMuted", "#64748B");
        logNote.VerticalAlignment = VerticalAlignment.Center;
        logNote.TextWrapping = TextWrapping.Wrap;
        foot.Children.Add(logNote);
        panel.Children.Add(foot);

        logMode.SelectionChanged += (_, _) => { if (logsLoaded) _ = ReadLogsAsync(); };
        refreshBtn.Click += (_, _) => _ = ReadLogsAsync();
        recordList.SelectionChanged += (_, _) => ShowSelectedLogRecord();
        cleanType.SelectionChanged += (_, _) => ResetCleanup();
        cleanAge.SelectionChanged += (_, _) => ResetCleanup();
        cleanScanBtn.Click += async (_, _) => await ScanCleanupAsync();
        cleanConfirmBtn.Click += async (_, _) => await ConfirmCleanupAsync();
        exportBtn.Click += async (_, _) => await ExportDiagnosticsAsync();
        openLogDirBtn.Click += (_, _) => OpenLogFolder();

        stack.Children.Add(Card(panel));
        return stack;
    }

    UIElement BuildHelpPage()
    {
        var stack = new StackPanel();

        // Software Update Card
        var updateCard = new StackPanel();
        updateCard.Children.Add(TitleText($"软件版本与更新（当前 v{Program.Version}）"));
        releaseStatus.Text = "启动后会自动检查 GitHub 官方稳定版更新；安装包均使用签名校验。";
        releaseStatus.FontSize = 13.5;
        releaseStatus.Foreground = BrushOf("TextSecondary", "#475569");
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
        packageNote.Foreground = BrushOf("TextMuted", "#64748B");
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

        // Advanced Self-check (collapsed by default!)
        var diagPanel = new StackPanel();
        diagPanel.Children.Add(MutedText("仅检查本机便携目录权限、进程通信和权限限制。不访问网络，也不修改任何设置。", new Thickness(0, 0, 0, 10)));
        selfCheckBtn.HorizontalAlignment = HorizontalAlignment.Left;
        selfCheckBtn.Click += async (_, _) => await RunSelfCheckAsync();
        diagPanel.Children.Add(selfCheckBtn);
        selfCheckText.FontSize = 13;
        selfCheckText.Foreground = BrushOf("TextSecondary", "#475569");
        selfCheckText.TextWrapping = TextWrapping.Wrap;
        selfCheckText.Margin = new Thickness(0, 10, 0, 0);
        diagPanel.Children.Add(selfCheckText);
        stack.Children.Add(new Expander { Header = "高级：运行程序环境自检", Content = diagPanel, IsExpanded = false });
        return stack;
    }

    void OnNavigate()
    {
        int i = nav.SelectedIndex;
        if (i < 0 || i >= pages.Length) return;
        heading.Text = Entries[i].Name;
        subtitle.Text = Entries[i].Subtitle;
        for (int p = 0; p < pages.Length; p++)
            pages[p].Visibility = p == i ? Visibility.Visible : Visibility.Collapsed;
        bodyScroll.ScrollToTop();
        if (fixture) return;
        if (i == 0) _ = RefreshHomeAndPendingAsync();
        if (i == 1) _ = acceptanceView.Refresh(true);
        if (i == 2 && !groupsLoaded) LoadGroups();
        if (i == 3 && !snapshotsLoaded) LoadSnapshots();
        if (i == 4 && !rulesLoaded) LoadRules();
        if (i == 6 && !logsLoaded) _ = ReadLogsAsync();
    }

    async Task RefreshCurrentPage()
    {
        await RefreshHomeAndPendingAsync();
        if (fixture) return;
        switch (nav.SelectedIndex)
        {
            case 0: await LoadSourcesAsync(true); break;
            case 1: await acceptanceView.Refresh(true); break;
            case 2: LoadGroups(); break;
            case 3: LoadSnapshots(); break;
            case 4: LoadRules(); break;
            case 6: await ReadLogsAsync(); break;
            case 7: await CheckSoftwareAsync(true); break;
        }
    }

    internal async Task RefreshHomeAndPendingAsync()
    {
        var pending = await Task.Run(readPending);
        currentPending = pending;
        pendingBanner.Visibility = pending != null ? Visibility.Visible : Visibility.Collapsed;
        if (pending != null)
        {
            pendingTitle.Text = pending.Title;
            pendingDetail.Text = pending.Detail;
            pendingButton.Visibility = pending.Index > 0 ? Visibility.Visible : Visibility.Collapsed;
            manualRecoverNote.Text = $"{pending.Title}：{pending.Detail}";
            manualRecoverBtn.Visibility = pending.Index > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            manualRecoverNote.Text = "当前没有待恢复的中断事务。只有极少数异常中断后才需要在这里手动处理。";
            manualRecoverBtn.Visibility = Visibility.Collapsed;
        }

        var plan = await Task.Run(readPlan);
        LocalState? state = null;
        if (plan != null)
        {
            try { state = await readAcceptance(); }
            catch { state = null; }
        }
        RenderHero(plan, state, pending);
        UpdateApplyEnabled();
    }

    void RenderHero(LivePlan? plan, LocalState? state, LiveActions.PendingAction? pending)
    {
        heroMeta.Children.Clear();
        heroActions.Children.Clear();
        if (pending != null)
        {
            heroBadge.Background = BrushOf("DangerSoft", "#FEF2F2");
            heroBadgeText.Foreground = BrushOf("DangerText", "#B91C1C");
            heroBadgeText.Text = "需要恢复";
            heroTitle.Text = "请先处理未完成的恢复记录";
            heroDesc.Text = pending.Detail;
            stepperRow.Visibility = Visibility.Collapsed;
            moreOps.Visibility = plan != null ? Visibility.Visible : Visibility.Collapsed;
            return;
        }
        if (plan == null)
        {
            heroBadge.Background = BrushOf("WarningBg", "#FFFBEB");
            heroBadgeText.Foreground = BrushOf("WarningText", "#92400E");
            heroBadgeText.Text = "尚未配置";
            heroTitle.Text = "开始配置你的 Windows 网络环境";
            heroDesc.Text = "按下面 3 步操作，即可完成固定海外节点分流、防漏流防火墙、IPv6 关闭与地区时区匹配。首次配置前会自动保存恢复点。";
            stepperRow.Visibility = Visibility.Visible;
            moreOps.Visibility = Visibility.Collapsed;
            return;
        }

        stepperRow.Visibility = Visibility.Collapsed;
        moreOps.Visibility = Visibility.Visible;
        bool verified = state?.Last != null && state.Last.At >= state.AppliedAt &&
                        state.Last.Revision == state.Revision &&
                        state.Last.Coverage() == Coverage.Full &&
                        state.Last.Passed(state.Revision, Audit.Version, false);
        heroBadge.Background = verified ? BrushOf("AccentSoft", "#E8F7F4") : BrushOf("WarningBg", "#FFFBEB");
        heroBadgeText.Foreground = verified ? BrushOf("AccentText", "#0F5E56") : BrushOf("WarningText", "#92400E");
        heroBadgeText.Text = verified ? "已配置 · 验收通过" : "已配置 · 待验收";
        heroTitle.Text = string.IsNullOrWhiteSpace(plan.Node) ? "已完成本机配置" : $"当前节点：{plan.Node}";
        heroDesc.Text = verified
            ? "本机网络配置已写入，且最近一次完整网络验收已通过。你可以随时在左侧切换直连、更新规则或恢复快照。"
            : "本机配置已写入，但尚未检测到与当前配置匹配的完整验收记录。建议点击下方按钮执行一次验收。";

        if (!string.IsNullOrWhiteSpace(plan.Region)) heroMeta.Children.Add(Pill("出口地区 " + plan.Region, "#E8F7F4", "#0F5E56"));
        if (plan.ConfiguredAt is { } at) heroMeta.Children.Add(Pill($"配置时间 {at.LocalDateTime:yyyy-MM-dd HH:mm}", "#F1F5F9", "#334155"));

        var goAudit = new Button { Content = "去网络验收", Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(14, 7, 14, 7) };
        var goRules = new Button { Content = "更新规则", Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(14, 7, 14, 7) };
        var goSnap = new Button { Content = "恢复快照", Padding = new Thickness(14, 7, 14, 7) };
        ApplyStyle(goRules, "SecondaryButton");
        ApplyStyle(goSnap, "SecondaryButton");
        goAudit.Click += (_, _) => nav.SelectedIndex = 1;
        goRules.Click += (_, _) => nav.SelectedIndex = 4;
        goSnap.Click += (_, _) => nav.SelectedIndex = 3;
        heroActions.Children.Add(goAudit);
        heroActions.Children.Add(goRules);
        heroActions.Children.Add(goSnap);
    }

    async Task LoadSourcesAsync(bool force)
    {
        if (fixture || (sourcesLoaded && !force)) return;
        setupLoadNote.Text = "正在读取 Clash 订阅与已保存配置…";
        setupForm.IsEnabled = false;
        reloadSubsButton.IsEnabled = false;
        try
        {
            var choices = await discovery.Start(() => Task.Run(readChoices));
            setupForm.Load(choices.Sources, choices.Saved);
            sourceRevision = choices.Revision;
            sourcesLoaded = true;
            setupForm.IsEnabled = true;
            setupLoadNote.Text = choices.Sources.Length == 0
                ? "暂未检测到 Clash 订阅，请先打开 Clash Verge Rev 导入订阅后再点「刷新订阅列表」。"
                : $"已读取 {choices.Sources.Length} 个订阅，请选择海外节点并确认出口地区。";
        }
        catch
        {
            sourceRevision = null;
            setupForm.Load([]);
            setupLoadNote.Text = "无法读取订阅列表，请确认 Clash Verge Rev 已安装并导入订阅后重试。";
        }
        finally
        {
            reloadSubsButton.IsEnabled = true;
            UpdateApplyEnabled();
        }
    }

    void UpdateApplyEnabled()
    {
        applyButton.IsEnabled = !busy && currentPending == null && sourceRevision != null && setupForm.Ready();
    }

    void SetBusy(bool value)
    {
        busy = value;
        nav.IsEnabled = !value;
        topRefresh.IsEnabled = !value;
        UpdateApplyEnabled();
        fullAuditBtn.IsEnabled = !value && currentPending == null;
        quickVerifyBtn.IsEnabled = !value && currentPending == null;
        saveSnapBtn.IsEnabled = !value && currentPending == null;
        restoreSnapBtn.IsEnabled = !value && currentPending == null && snapshotPicker != null;
        updateNowBtn.IsEnabled = !value && currentPending == null;
        saveScheduleBtn.IsEnabled = !value && currentPending == null;
        disableScheduleBtn.IsEnabled = !value && currentPending == null;
        bypassCard.IsEnabled = !value;
        pendingButton.IsEnabled = !value;
        manualRecoverBtn.IsEnabled = !value;
        if (value) dockCard.Visibility = Visibility.Visible;
    }

    async Task ApplyNowAsync()
    {
        if (fixture || busy || sourceRevision == null || !setupForm.Ready()) return;
        SetBusy(true);
        try
        {
            var (id, choice) = setupForm.Read();
            int code = await LiveActions.Execute(1, id, "", ConfirmDialog, choice, sourceRevision, owner, setupForm, dock);
            if (code is 0 or 4 or 12 or 13)
            {
                try { await setupForm.FinishImport(owner, id); }
                catch { MessageBox.Show(owner, "节点已应用，但导入来源记录或直连分组保存未完成。", "网络配置中心"); }
                setupForm.Reset();
                sourcesLoaded = false;
                await LoadSourcesAsync(true);
            }
            MessageBox.Show(owner, LiveActions.Result(code), "网络配置中心");
        }
        catch (Exception error)
        {
            LogBrokerFailure(error);
            MessageBox.Show(owner, "无法完成配置，请核对订阅状态、权限与事务记录。", "网络配置中心");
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
            MessageBox.Show(owner, LiveActions.Result(code), "网络配置中心");
        }
        catch (Exception error)
        {
            LogBrokerFailure(error);
            MessageBox.Show(owner, "无法完成操作，请检查权限与事务记录。", "网络配置中心");
        }
        finally
        {
            SetBusy(false);
            await RefreshHomeAndPendingAsync();
            if (nav.SelectedIndex == 1) await acceptanceView.Refresh(true);
        }
    }

    async Task RecoverPendingAsync()
    {
        if (fixture || busy || currentPending is not { Index: > 0 } p) return;
        SetBusy(true);
        try
        {
            int code = await LiveActions.Execute(p.Index, p.Target, "", _ => ConfirmDialog($"立即恢复：{p.Title}？"), owner: owner, dock: dock);
            MessageBox.Show(owner, LiveActions.Result(code), "网络配置中心");
        }
        catch (Exception error)
        {
            LogBrokerFailure(error);
            MessageBox.Show(owner, "恢复未完成，请查看日志与事务记录。", "网络配置中心");
        }
        finally
        {
            SetBusy(false);
            await RefreshHomeAndPendingAsync();
        }
    }

    bool ConfirmDialog(string prompt)
        => MessageBox.Show(owner, prompt, "确认操作", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    void LogBrokerFailure(Exception error)
    {
        try
        {
            var frames = new StackTrace(error, false).GetFrames()
                .Where(f => f.GetMethod()?.DeclaringType?.Namespace?.StartsWith("NetworkManager", StringComparison.Ordinal) == true)
                .Select(f => f.GetMethod()!.DeclaringType!.Name + "." + f.GetMethod()!.Name + ":" + f.GetILOffset()).Take(12).ToArray();
            data.Save("broker-failure.json", JsonSerializer.SerializeToUtf8Bytes(new
            { Time = DateTimeOffset.UtcNow, Error = error.GetType().Name, error.HResult, Frames = frames }));
        }
        catch { }
    }

    // Browser policies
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
                p.Children.Add(new TextBlock { Text = row.Browser, FontWeight = FontWeights.SemiBold, Foreground = BrushOf("TextPrimary", "#0F172A") });
                string detail = $"WebRTC 策略：{(row.Policy ? "已配置" : "未配置")}   ·   配置记录：{(row.Configured ? "已配置" : "未完成")}";
                if (row.Browser != "Firefox")
                {
                    string ext = row.Installation switch { "installed" => "已安装", "disabled" => "有扩展已停用", "partial" => $"仅 {row.Installed}/{row.Profiles}", "no_profiles" => "无用户目录", "missing" => "未安装", _ => "待核实" };
                    detail += $"   ·   扩展记录：{ext}";
                }
                p.Children.Add(MutedText(detail, new Thickness(0, 4, 0, 0)));
                if (row.Help != "") p.Children.Add(MutedText(row.Help, new Thickness(0, 3, 0, 0)));
                policyRows.Children.Add(Card(p, "SubtleCard", 8));
            }
        }
        catch { policyNote.Text = "策略或安装记录不可读取，运行状态未验证。"; }
        finally { readPolicyBtn.IsEnabled = true; }
    }

    // Bypass groups
    void LoadGroups(string? selectedId = null)
    {
        try
        {
            savedGroups = bypass.Load();
            groupsLoaded = true;
            groupList.ItemsSource = savedGroups.Groups.Select(g => (g.Enabled ? "已开启" : "已关闭") + "  ·  " + g.Name).ToArray();
            groupList.SelectedIndex = selectedId == null ? (savedGroups.Groups.Length > 0 ? 0 : -1) : Array.FindIndex(savedGroups.Groups, g => g.Id == selectedId);
            ShowSelectedGroup();
            groupNotice.Foreground = BrushOf("TextMuted", "#64748B");
            groupNotice.Text = $"已保存 {savedGroups.Groups.Length} / 30 组，启用 {savedGroups.Groups.Count(g => g.Enabled)} 组。保存后会更新本机已托管规则。";
        }
        catch
        {
            savedGroups = null;
            groupList.ItemsSource = null;
            ShowSelectedGroup();
            groupNotice.Text = "无法读取直连分组，已保留原文件并停止写入。";
        }
    }

    PrivateGroup? SelectedGroup()
        => groupList.SelectedIndex is int i && i >= 0 && i < savedGroups?.Groups.Length ? savedGroups.Groups[i] : null;

    void ShowSelectedGroup()
    {
        var item = SelectedGroup();
        removeGroupBtn.IsEnabled = item != null;
        groupTitle.Text = item?.Name ?? "";
        groupNote.Text = item?.Note ?? "";
        groupOn.IsChecked = item?.Enabled ?? false;
        groupIps.Text = string.Join(Environment.NewLine, item?.Ips ?? []);
        groupDomains.Text = string.Join(Environment.NewLine, item?.Domains ?? []);
        groupApps.Text = string.Join(Environment.NewLine, item?.Processes ?? []);
    }

    async Task CommitGroupsAsync(string action)
    {
        if (fixture || busy || savedGroups == null) return;
        var selected = SelectedGroup();
        var list = savedGroups.Groups.ToList();
        string? id = selected?.Id;
        if (action == "save")
        {
            id ??= "custom-" + Guid.NewGuid().ToString("N")[..10];
            var group = new PrivateGroup(id, groupTitle.Text, groupOn.IsChecked == true, groupIps.Text.Split('\n'),
                groupDomains.Text.Split('\n'), groupApps.Text.Split('\n'), groupNote.Text);
            if (selected == null) list.Add(group); else list[groupList.SelectedIndex] = group;
        }
        else if (action == "disable") list = list.Select(g => g with { Enabled = false }).ToList();
        else if (action == "delete" && selected != null) { list.Remove(selected); id = null; }
        else return;

        string opLabel = action switch { "delete" => "删除已选分组", "disable" => "关闭全部分组", _ => "保存直连分组" };
        if (!ConfirmDialog($"{opLabel}并更新本机托管规则？受影响的连接可能短暂中断。")) return;

        SetBusy(true);
        try
        {
            string revision = savedGroups.Revision;
            var result = await Task.Run(() => WindowsHost.Groups().Save(revision, list));
            LoadGroups(id);
            if (result.Cleanup is { Complete: false } report)
            {
                groupNotice.Foreground = Brushes.DarkOrange;
                groupNotice.Text = "规则已保存。" + (!report.Available ? "无法核实连接清理结果。" : $"{report.Failed} 条清理失败。") +
                    (report.DnsFlushed ? "" : "DNS 缓存刷新未确认。");
            }
        }
        catch (InvalidDataException) { groupNotice.Text = "保存失败，请检查名称、格式、数量与保护范围；如列表已变化请先刷新。"; }
        catch { groupNotice.Text = "无法保存，请检查分组格式及文件占用后重试。"; }
        finally { SetBusy(false); }
    }

    // Snapshots
    void LoadSnapshots()
    {
        snapshotHost.Children.Clear();
        snapshotPicker = null;
        try
        {
            snapshotPicker = new SnapshotPicker(
                readSnapshots,
                WindowsHost.DeleteSnapshot,
                id => ConfirmDialog($"永久删除快照 {id}？此操作不可撤销。"));
            snapshotHost.Children.Add(snapshotPicker);
            snapshotsLoaded = true;
            snapshotNote.Text = "首次恢复点和使用中的快照受保护不可删除。";
        }
        catch
        {
            snapshotNote.Text = "无法读取快照列表，请检查任务状态和目录权限。";
        }
        restoreSnapBtn.IsEnabled = !busy && currentPending == null && snapshotPicker != null;
    }

    async Task RestoreSelectedSnapshotAsync()
    {
        if (fixture || busy || snapshotPicker == null) return;
        string id;
        try { id = snapshotPicker.RestoreId; }
        catch { snapshotNote.Text = "请先选择一个有效的快照。"; return; }
        SetBusy(true);
        try
        {
            int code = await LiveActions.Execute(2, id, "", ConfirmDialog, owner: owner, dock: dock);
            MessageBox.Show(owner, LiveActions.Result(code), "网络配置中心");
            LoadSnapshots();
        }
        catch (Exception error)
        {
            LogBrokerFailure(error);
            MessageBox.Show(owner, "无法完成恢复，请核对快照和恢复记录。", "网络配置中心");
        }
        finally
        {
            SetBusy(false);
            await RefreshHomeAndPendingAsync();
        }
    }

    // Rules update
    void LoadRules()
    {
        try
        {
            manualUpdatePanel.Load(data.Root, false);
            scheduleUpdatePanel.Load(data.Root, true);
            rulesLoaded = true;
            bool hasPlan = File.Exists(Path.Combine(data.Root, "plan.json"));
            updateNowBtn.IsEnabled = !busy && currentPending == null && hasPlan;
            rulesNotice.Text = hasPlan ? "" : "完成「一键配置」后才可手动更新或设置定时规则更新。";
        }
        catch
        {
            rulesNotice.Text = "无法读取规则更新设置，请检查本地文件状态。";
        }
    }

    async Task UpdateRulesNowAsync()
    {
        if (fixture || busy) return;
        SetBusy(true);
        try
        {
            int code = await LiveActions.Execute(8, "", "", _ => ConfirmDialog("立即检查并更新本机国内分流规则？"), owner: owner, dock: dock);
            if (code is 0 or 6) manualUpdatePanel.Load(data.Root, false);
            rulesNotice.Text = LiveActions.Result(code);
            MessageBox.Show(owner, LiveActions.Result(code), "网络配置中心");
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
        }
    }

    async Task SaveScheduleAsync()
    {
        if (fixture || busy) return;
        SetBusy(true);
        try
        {
            var sched = scheduleUpdatePanel.Read();
            int code = await LiveActions.Execute(12, sched.Time, sched.Days.ToString(), ConfirmDialog, owner: owner, dock: dock);
            rulesNotice.Text = code == 0 ? $"已保存定时更新：每 {sched.Days} 天 {sched.Time}。" : LiveActions.Result(code);
        }
        catch { rulesNotice.Text = "请检查 1–365 天及 HH:MM 时间格式。"; }
        finally { SetBusy(false); await RefreshHomeAndPendingAsync(); }
    }

    async Task DisableScheduleAsync()
    {
        if (fixture || busy) return;
        SetBusy(true);
        try
        {
            int code = await LiveActions.Execute(13, "", "", ConfirmDialog, owner: owner, dock: dock);
            rulesNotice.Text = code == 0 ? "已停用定时规则更新。" : LiveActions.Result(code);
        }
        catch { rulesNotice.Text = "无法停用定时任务，请核对事务记录。"; }
        finally { SetBusy(false); await RefreshHomeAndPendingAsync(); }
    }

    // Logs & Diagnostics
    void ResetCleanup()
    {
        pendingCleanup = Guid.Empty;
        cleanConfirmBtn.IsEnabled = false;
    }

    async Task ReadLogsAsync()
    {
        int mode = logMode.SelectedIndex, stamp = ++logGen;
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
            openLogDirBtn.IsEnabled = folder != null && Directory.Exists(diagnostics.Logs.Folder(folder.Value));
            if (folder != null && mode != 6)
            {
                if (mode == 3)
                {
                    var latest = diagnostics.Logs.Recent(FolderKind.Jobs).FirstOrDefault();
                    routineText.Text = latest == Guid.Empty ? "暂无常规任务日志。" : diagnostics.Logs.Read(FolderKind.Jobs, latest);
                }
                logRecords = diagnostics.Logs.Recent(folder.Value).Take(mode == 5 ? 8 : 400).ToArray();
                if (logRecords.Length == 0) { logText.Text = "暂无此类本机记录。"; return; }
                recordList.Visibility = Visibility.Visible;
                recordList.ItemsSource = logRecords.Select((id, idx) => (idx == 0 ? "最新" : "记录 " + (idx + 1)) + "   ·   " + id.ToString("N")[..8]).ToArray();
                recordList.SelectedIndex = 0;
                return;
            }
            string text = await Task.Run(() =>
            {
                if (mode == 0)
                {
                    var state = diagnostics.State();
                    return string.Join("\n", Health.Summarize(state, DateTimeOffset.UtcNow).Select(r => r.Label + "    " + r.Title)) + "\n" + Health.Limit;
                }
                var stats = diagnostics.Storage.Inspect();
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

    void ShowSelectedLogRecord()
    {
        int i = recordList.SelectedIndex;
        if (i < 0 || i >= logRecords.Length || currentRecordKind == null) return;
        try
        {
            var id = logRecords[i];
            var kind = currentRecordKind.Value;
            if (kind == FolderKind.Audits)
            {
                var scope = diagnostics.Logs.Scope(id);
                logText.Text = scope switch
                {
                    Coverage.Legacy => "旧版记录，范围待核对，不代表完整网络验收。",
                    Coverage.Partial => "部分阶段记录，不代表完整网络验收。\n" + diagnostics.Logs.Read(kind, id),
                    _ => diagnostics.Summary(diagnostics.Logs.AuditRecord(id))
                };
            }
            else logText.Text = diagnostics.Logs.Read(kind, id);
            if (logText.Text == "") logText.Text = "缺少记录内容，待核实。";
        }
        catch { logText.Text = "记录不可核实。"; }
    }

    async Task ScanCleanupAsync()
    {
        if (fixture || busy) return;
        ResetCleanup();
        try
        {
            var preview = await Task.Run(() => diagnostics.Storage.Preview(
                new[] { Bucket.Performance, Bucket.Jobs, Bucket.Packages }[cleanType.SelectedIndex],
                new[] { 7, 30, 90, 180 }[cleanAge.SelectedIndex]));
            pendingCleanup = preview.Token;
            cleanConfirmBtn.IsEnabled = pendingCleanup != Guid.Empty;
            logText.Text = preview.Files.Length == 0 ? "没有符合条件的过期文件。" : string.Join("\n", preview.Files.Select(f => $"{f.Name}  {f.Bytes:N0} 字节"));
            logNote.Text = $"将直接删除 {preview.Files.Length} 项，跳过 {preview.Skipped} 项。预览 5 分钟内有效。";
        }
        catch { logNote.Text = "扫描失败，请重新预览。"; }
    }

    async Task ConfirmCleanupAsync()
    {
        if (fixture || busy || pendingCleanup == Guid.Empty) return;
        if (!ConfirmDialog("永久删除预览清单中的过期文件？不会经过回收站。")) return;
        var token = pendingCleanup;
        ResetCleanup();
        try
        {
            var result = await Task.Run(() => diagnostics.Storage.Confirm(token));
            await ReadLogsAsync();
            logNote.Text = $"已删除 {result.Count} 个文件，释放 {result.Bytes:N0} 字节。" + (result.Incomplete ? "操作中断，请重新预览。" : "清理完成。");
        }
        catch { logNote.Text = "未开始清理，请确认任务已结束并重新预览。"; }
    }

    async Task ExportDiagnosticsAsync()
    {
        if (fixture || busy) return;
        try
        {
            await Task.Run(() => diagnostics.Export());
            openLogKind = FolderKind.Diagnostics;
            openLogDirBtn.IsEnabled = Directory.Exists(diagnostics.Logs.Folder(FolderKind.Diagnostics));
            logNote.Text = "已生成脱敏诊断包 network-diagnostics.zip，未自动上传。";
        }
        catch { logNote.Text = "诊断包生成失败，未上传。"; }
    }

    void OpenLogFolder()
    {
        if (fixture || openLogKind == null) return;
        try
        {
            var path = diagnostics.Logs.Folder(openLogKind.Value);
            if (Directory.Exists(path)) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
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
            var value = await new Software(new Downloads(), Program.Version.Split('-')[0]).Check(default);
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
        finally { checkReleaseBtn.IsEnabled = true; checkingSoftware = false; }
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
        if (fixture || busy) return;
        try { journal.Available(); }
        catch { packageNote.Text = "请先恢复未完成的操作。"; return; }
        var target = new Microsoft.Win32.SaveFileDialog { FileName = $"NetworkManager-{Program.Version}-win-x64.zip", Filter = "ZIP 文件|*.zip" };
        if (target.ShowDialog(owner) != true) return;
        exportZipBtn.IsEnabled = false;
        packageNote.Text = "正在核对程序文件并打包…";
        try
        {
            var bytes = await Task.Run(() => new PortableFiles(AppContext.BaseDirectory, () => true, () => true).Package());
            using var file = new FileStream(target.FileName, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            file.Write(bytes);
            packageNote.Text = "已生成纯净便携 ZIP 安装包，未包含任何本机配置或隐私数据。";
        }
        catch { packageNote.Text = "未能生成安装包，请检查文件完整性并选择新的文件名。"; }
        finally { exportZipBtn.IsEnabled = true; }
    }

    async Task RunSelfCheckAsync()
    {
        if (fixture || busy) return;
        selfCheckBtn.IsEnabled = false;
        selfCheckText.Text = "正在检查…";
        try
        {
            var check = await Program.Inspect(data);
            selfCheckText.Text = $"{(check.Passed ? "自检通过" : "自检未通过")}  ·  {check.ElapsedMs} ms\n" +
                $"便携目录：本地读写正常\n独立进程通信：{(check.Channel ? "握手通过" : "未通过")}\n系统操作限制：{(check.Restricted ? "逐项授权" : "未通过")}";
        }
        catch { selfCheckText.Text = "自检失败，请检查目录权限后重试。"; }
        finally { selfCheckBtn.IsEnabled = true; }
    }

    internal static async Task Verify(Window owner, LocalStore parent)
    {
        static void Require(bool ok, string label)
        {
            if (!ok) throw new InvalidDataException("LiveWorkspace.Verify failed: " + label);
        }
        var temp = new LocalStore(Path.Combine(parent.Root, "live-ui-check-" + Guid.NewGuid().ToString("N")));
        LivePlan? plan = null;
        LiveActions.PendingAction? pending = null;
        var ws = new LiveWorkspace(
            owner, temp, true,
            () => plan,
            () => Task.FromResult(new LocalState(plan != null, plan != null, DateTimeOffset.UtcNow, plan?.ConfiguredAt, "rev", false, [], new(), null)),
            () => new SourceChoices([], "rev", []),
            () => [],
            () => pending);
        var host = new Window
        {
            Owner = owner,
            Content = ws,
            Width = 1040,
            Height = 720,
            Opacity = 0,
            ShowActivated = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -16000,
            Top = -16000
        };
        host.Show();
        try
        {
            Require(ws.nav.Items.Count == 8, "nav count");
            Require(ws.nav.SelectedIndex == 0, "default setup page");
            for (int i = 0; i < Entries.Length; i++)
            {
                ws.nav.SelectedIndex = i;
                host.UpdateLayout();
                Require(ws.heading.Text == Entries[i].Name, "heading " + i);
                Require(ws.pages[i].Visibility == Visibility.Visible, "visible " + i);
                for (int j = 0; j < Entries.Length; j++)
                    if (j != i) Require(ws.pages[j].Visibility == Visibility.Collapsed, "collapsed " + j);
            }
            ws.nav.SelectedIndex = 0;
            await ws.RefreshHomeAndPendingAsync();
            Require(ws.stepperRow.Visibility == Visibility.Visible, "beginner stepper visible");
            Require(ws.pendingBanner.Visibility == Visibility.Collapsed, "pending hidden");

            pending = new(9, new string('a', 32), "上次规则更新尚未完成", "请先恢复");
            await ws.RefreshHomeAndPendingAsync();
            Require(ws.pendingBanner.Visibility == Visibility.Visible, "pending shown");

            pending = null;
            plan = new("Tokyo-01", "JP", DateTimeOffset.UtcNow);
            await ws.RefreshHomeAndPendingAsync();
            Require(ws.pendingBanner.Visibility == Visibility.Collapsed, "pending cleared");
            Require(ws.stepperRow.Visibility == Visibility.Collapsed, "stepper hidden when configured");
            Require(ws.heroTitle.Text.Contains("Tokyo-01"), "configured node shown");
            Require(ws.moreOps.Visibility == Visibility.Visible, "moreOps visible when configured");

            ws.SetBusy(true);
            Require(ws.IsBusy && !ws.nav.IsEnabled, "busy locks nav");
            ws.SetBusy(false);
            Require(!ws.IsBusy && ws.nav.IsEnabled, "idle unlocks nav");
        }
        finally { host.Close(); }
    }
}
