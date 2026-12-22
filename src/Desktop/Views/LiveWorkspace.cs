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
using Path = System.IO.Path;

namespace NetworkManager;

internal sealed class LiveWorkspace : Grid
{
    internal sealed record LivePlan(string Node, string Region, DateTimeOffset? ConfiguredAt);
    internal sealed record NavEntry(string Name, string Subtitle, string Icon);

    static readonly NavEntry[] Entries =
    [
        new("一键配置", "选择海外节点或导入配置包，轻松完成电脑网络配置", "\uE713"),
        new("网络与规则", "检查防漏流效果、浏览器策略，并管理国内直连规则更新", "\uE968"),
        new("临时直连", "让指定的局域网、国内网站或软件直连，不经过海外节点", "\uE8AB"),
        new("多设备同步", "手机扫码导入、免密码配置包分享，或一步同步 GitHub Gist", "\uE772"),
        new("快照与恢复", "随时保存当前设置，或一键恢复到首次配置前的状态", "\uE81C"),
        new("帮助与排错", "软件更新、常见问题、运行日志与排错工具", "\uE897")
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
    readonly Records liveLogs;
    readonly Storage liveStorage;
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
    readonly Button dismissDockBtn = new() { Content = "收起", Padding = new Thickness(10, 3, 10, 3), MinHeight = 26, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right, Visibility = Visibility.Collapsed };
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
    readonly TextBlock setupCardTitle = new();
    readonly TextBlock setupCardSubtitle = new();
    readonly Button toggleSetupBtn = new() { Content = "展开配置表单", Visibility = Visibility.Collapsed };
    readonly StackPanel setupBody = new();
    readonly SelectionForm setupForm = new();
    readonly TextBlock setupLoadNote = new();
    readonly Button applyButton = new() { Content = "开始一键配置", IsEnabled = false };
    readonly TextBlock applyHint = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap, LineHeight = 20, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };
    readonly Button reloadSubsButton = new() { Content = "重新检测订阅", Visibility = Visibility.Collapsed };
    readonly Border whatCard = new();
    readonly Expander moreOps = new() { Header = "更多配置操作（日常无需打开）", Visibility = Visibility.Collapsed };
    readonly SingleFlight<SourceChoices> discovery = new();
    string? sourceRevision;
    bool sourcesLoaded;
    bool setupExpandedByUser;
    bool hasPlan;
    FrameworkElement? rulesSection;

    // Audit page state
    readonly AcceptanceView acceptanceView;
    readonly Button fullAuditBtn = new() { Content = "开始完整网络验收" };
    readonly Button quickVerifyBtn = new() { Content = "仅检查连通性" };
    readonly Button readPolicyBtn = new() { Content = "检查浏览器防泄漏策略" };
    readonly TextBlock policyNote = new();
    readonly StackPanel policyRows = new();

    // Bypass page state
    BypassView? savedGroups;
    readonly List<PrivateGroup> draftGroups = [];
    int editingIndex = -1;
    bool bypassDirty;
    bool syncingBypassForm;
    readonly Border bypassDirtyBanner = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 12) };
    readonly Button discardDraftBtn = new() { Content = "放弃改动", Padding = new Thickness(10, 4, 10, 4), MinHeight = 28 };
    readonly ListBox groupList = new() { MinHeight = 220, MaxHeight = 320 };
    readonly TextBox groupTitle = new();
    readonly CheckBox groupOn = new() { Content = "启用此分组" };
    readonly TextBox groupIps = new() { AcceptsReturn = true, Height = 96, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Top };
    readonly TextBox groupDomains = new() { AcceptsReturn = true, Height = 96, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Top };
    readonly TextBox groupApps = new() { AcceptsReturn = true, Height = 96, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Top };
    readonly TextBox groupNote = new() { AcceptsReturn = true, MaxHeight = 68, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Top };
    readonly Button saveGroupsBtn = new() { Content = "保存并应用全部变更", Margin = new Thickness(0, 0, 10, 6) };
    readonly Button removeGroupBtn = new() { Content = "删除分组", IsEnabled = false, Margin = new Thickness(0, 0, 10, 6) };
    readonly Button retryCleanupBtn = new() { Content = "重试清理连接与刷新 DNS", Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 10, 6) };
    readonly Button goSyncAfterBypassBtn = new() { Content = "去多设备同步", Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 6) };
    readonly Button disableAllBypassBtn = new() { Content = "全部关闭", Margin = new Thickness(0, 8, 0, 0), IsEnabled = false };
    readonly TextBlock groupNotice = new();
    readonly Border bypassCard = new();

    // Snapshot page state
    readonly StackPanel snapshotHost = new();
    SnapshotPicker? snapshotPicker;
    readonly Button saveSnapBtn = new() { Content = "立即保存当前快照" };
    readonly Button restoreSnapBtn = new() { Content = "恢复选中的快照", IsEnabled = false };
    readonly TextBlock snapshotNote = new();
    readonly Expander manualRecoverExpander = new() { Header = "异常恢复：继续上次未完成的操作", IsExpanded = false, Visibility = Visibility.Collapsed };
    readonly TextBlock manualRecoverNote = new();
    readonly Button manualRecoverBtn = new() { Content = "继续处理未完成操作", Visibility = Visibility.Collapsed };

    // Rules update page state
    readonly UpdatePanel manualUpdatePanel = new();
    readonly UpdatePanel scheduleUpdatePanel = new();
    readonly Border schedBadge = new() { CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Padding = new Thickness(10, 4, 10, 4), VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock schedBadgeText = new() { FontSize = 12, FontWeight = FontWeights.SemiBold };
    bool scheduleActive;
    readonly Button updateNowBtn = new() { Content = "立即更新分流规则" };
    readonly Button saveScheduleBtn = new() { Content = "保存定时设置" };
    readonly Button disableScheduleBtn = new() { Content = "停用定时更新" };
    readonly TextBlock rulesNotice = new();

    // Logs page state
    readonly ComboBox logMode = new();
    readonly ComboBox recordList = new() { Visibility = Visibility.Collapsed };
    readonly WrapPanel cleanRow = new() { Visibility = Visibility.Collapsed };
    readonly ComboBox cleanType = new() { Width = 136 };
    readonly ComboBox cleanAge = new() { Width = 104 };
    readonly Button cleanScanBtn = new() { Content = "预览可清理文件" };
    readonly Button cleanConfirmBtn = new() { Content = "永久删除所选文件", IsEnabled = false };
    readonly Expander routineExpander = new() { Header = "常规任务日志", Visibility = Visibility.Collapsed };
    readonly TextBox routineText = new() { IsReadOnly = true, Height = 96, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Top };
    readonly TextBox logText = new() { IsReadOnly = true, Height = 230, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Top, FontFamily = new FontFamily("Consolas, Microsoft YaHei UI") };
    readonly TextBlock logNote = new();
    readonly Button openLogDirBtn = new() { Content = "打开目录" };
    Guid[] logRecords = [];
    FolderKind? openLogKind, currentRecordKind;
    string? openLogPathOverride;
    Guid pendingCleanup;
    int logGen;

    // Devices / Sync page state
    readonly TextBlock syncNotice = new();
    readonly Button qrShareBtn = new() { Content = "局域网扫码导入", IsEnabled = false };
    readonly Button exportAndroidBtn = new() { Content = "导出 Android (YAML)", IsEnabled = false };
    readonly Button exportIosBtn = new() { Content = "导出 iPhone (CONF)", IsEnabled = false };
    readonly Button exportBundleBtn = new() { Content = "导出完整配置包 (.nmcfg)", IsEnabled = false };
    readonly TextBlock bundleNotice = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    readonly TextBox gistUrlBox = new();
    readonly Button findGistBtn = new() { Content = "查找已有 Gist", IsEnabled = false };
    readonly ComboBox foundGists = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 6, 0, 0) };
    readonly CheckBox syncPlainDirect = new() { Content = "同时同步「临时直连」分组（明文免密码）", IsChecked = true };
    readonly CheckBox syncAutoRules = new() { Content = "规则更新后自动同步手机订阅", IsChecked = true };
    readonly Button syncPublishBtn = new() { Content = "一键创建并同步", IsEnabled = false };
    readonly TextBlock gistNotice = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    readonly WrapPanel syncLinksRow = new() { Margin = new Thickness(0, 10, 0, 0) };
    readonly TextBlock authHint = new();
    readonly PasswordBox tokenBox = new();
    readonly Button saveTokenBtn = new() { Content = "保存 Token" };
    readonly Button clearTokenBtn = new() { Content = "清除 Token" };
    Sync? syncClient;
    DeviceSource? syncSource;
    NetworkManager.Core.Maintenance.Binding? syncBinding;
    bool syncLoaded;

    // Help & updates page state
    readonly TextBlock releaseStatus = new();
    readonly Button checkReleaseBtn = new() { Content = "检查软件更新" };
    readonly Button installReleaseBtn = new() { Content = "下载并安装更新", Visibility = Visibility.Collapsed };
    readonly Button exportZipBtn = new() { Content = "导出纯净安装包 (ZIP)" };
    readonly TextBlock packageNote = new();
    readonly Button selfCheckBtn = new() { Content = "运行环境自检" };
    readonly TextBlock selfCheckText = new();
    bool checkingSoftware;
    bool checkedSoftwareOnce;

    LiveActions.PendingAction? currentPending;
    bool busy;
    bool groupsLoaded;
    bool snapshotsLoaded;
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
        liveLogs = new Records(data.Root);
        liveStorage = new Storage(data.Root, ProtectedRecordIds);
        journal = new Journal(data.Root);
        acceptanceView = new AcceptanceView(this.readAcceptance) { ShowRefreshButton = false };

        ApplyStyle(topRefresh, "SecondaryButton");
        ApplyStyle(reloadSubsButton, "SecondaryButton");
        ApplyStyle(toggleSetupBtn, "SecondaryButton");
        ApplyStyle(dismissDockBtn, "GhostButton");
        ApplyStyle(exportAndroidBtn, "SecondaryButton");
        ApplyStyle(exportIosBtn, "SecondaryButton");
        ApplyStyle(findGistBtn, "SecondaryButton");
        ApplyStyle(saveTokenBtn, "SecondaryButton");
        ApplyStyle(clearTokenBtn, "DangerOutlineButton");
        ApplyStyle(quickVerifyBtn, "SecondaryButton");
        ApplyStyle(readPolicyBtn, "SecondaryButton");
        ApplyStyle(saveSnapBtn, "SecondaryButton");
        ApplyStyle(disableScheduleBtn, "SecondaryButton");
        ApplyStyle(openLogDirBtn, "SecondaryButton");
        ApplyStyle(cleanScanBtn, "SecondaryButton");
        ApplyStyle(cleanConfirmBtn, "DangerButton");
        ApplyStyle(removeGroupBtn, "DangerOutlineButton");
        ApplyStyle(disableAllBypassBtn, "SecondaryButton");
        ApplyStyle(discardDraftBtn, "SecondaryButton");
        ApplyStyle(retryCleanupBtn, "SecondaryButton");
        ApplyStyle(goSyncAfterBypassBtn, "GhostButton");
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
            BuildNetworkAndRulesPage(),
            BuildBypassPage(),
            BuildDevicesPage(),
            BuildSnapshotsPage(),
            BuildHelpAndLogsPage()
        ];

        var main = BuildMainShell();
        SetColumn(main, 1);
        Children.Add(main);

        setupForm.SimplifiedUi = true;
        if (!fixture)
        {
            setupForm.AutoReadPlainDirect = true;
            setupForm.EnableImport(data);
        }
        setupForm.Changed += UpdateApplyEnabled;

        nav.ItemsSource = Entries;
        nav.SelectionChanged += (_, _) => OnNavigate();
        nav.SelectedIndex = 0;

        topRefresh.Click += async (_, _) => await RefreshCurrentPage();
        updatePill.Click += (_, _) => nav.SelectedIndex = 5;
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

    static void ApplyBadgeStyle(Border badge, TextBlock text, string label, string bgKey, string bgFallback, string borderKey, string borderFallback, string fgKey, string fgFallback)
    {
        badge.CornerRadius = new CornerRadius(6);
        badge.BorderThickness = new Thickness(1);
        badge.Background = BrushOf(bgKey, bgFallback);
        badge.BorderBrush = BrushOf(borderKey, borderFallback);
        text.Foreground = BrushOf(fgKey, fgFallback);
        text.Text = label;
    }

    static Border Pill(string text, string bgHex, string fgHex, string borderHex = "#E4EAF2")
    {
        return new Border
        {
            Background = (Brush)new BrushConverter().ConvertFromString(bgHex)!,
            BorderBrush = (Brush)new BrushConverter().ConvertFromString(borderHex)!,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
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
        titles.Children.Add(new TextBlock { Text = "Windows 11 正式版", FontSize = 11.5, Foreground = BrushOf("TextMuted", "#64748B"), Margin = new Thickness(0, 1, 0, 0) });
        brand.Children.Add(logo);
        brand.Children.Add(titles);
        DockPanel.SetDock(brand, Dock.Top);
        dockPanel.Children.Add(brand);

        // Footer
        var footer = new StackPanel { Margin = new Thickness(18, 12, 18, 18) };
        var statusLine = new StackPanel { Orientation = Orientation.Horizontal };
        statusLine.Children.Add(new Ellipse { Width = 8, Height = 8, Fill = BrushOf("Accent", "#0D7A6F"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0) });
        statusLine.Children.Add(new TextBlock { Text = "已就绪", FontSize = 12.5, Foreground = BrushOf("AccentText", "#0F5E56"), FontWeight = FontWeights.Medium });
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
        var dockWrapper = new StackPanel();
        dismissDockBtn.Margin = new Thickness(0, 0, 0, 4);
        dismissDockBtn.Click += (_, _) => dockCard.Visibility = Visibility.Collapsed;
        dockWrapper.Children.Add(dismissDockBtn);
        dock.Margin = new Thickness(0);
        dockWrapper.Children.Add(dock);
        dockCard.Child = dockWrapper;
        ApplyStyle(dockCard, "Card");
        dockCard.Margin = new Thickness(28, 0, 28, 16);
        dockCard.Padding = new Thickness(18, 12, 18, 14);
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
        var formHeader = new DockPanel();
        DockPanel.SetDock(toggleSetupBtn, Dock.Right);
        toggleSetupBtn.Padding = new Thickness(12, 6, 12, 6);
        toggleSetupBtn.VerticalAlignment = VerticalAlignment.Center;
        toggleSetupBtn.Click += (_, _) =>
        {
            setupExpandedByUser = !setupExpandedByUser;
            ApplySetupCardState(hasPlan);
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
        setupCardTitle.Foreground = BrushOf("TextPrimary", "#0F172A");
        setupCardSubtitle.Text = "新手保持默认「选订阅节点」即可；如需导入配置包或设置链式 / 静态 IP，切换上方模式标签。";
        setupCardSubtitle.FontSize = 13;
        setupCardSubtitle.Foreground = BrushOf("TextMuted", "#64748B");
        setupCardSubtitle.TextWrapping = TextWrapping.Wrap;
        setupCardSubtitle.LineHeight = 20;
        setupCardSubtitle.Margin = new Thickness(0, 3, 12, 0);
        fTitles.Children.Add(setupCardTitle);
        fTitles.Children.Add(setupCardSubtitle);
        formHeader.Children.Add(fTitles);
        formPanel.Children.Add(formHeader);

        setupBody.Margin = new Thickness(0, 12, 0, 0);
        setupLoadNote.FontSize = 13;
        setupLoadNote.Foreground = BrushOf("AccentText", "#0F5E56");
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
        applyHint.Foreground = BrushOf("TextMuted", "#64748B");
        ctaRow.Children.Add(applyHint);
        setupBody.Children.Add(ctaRow);
        formPanel.Children.Add(setupBody);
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
            ("浏览器 WebRTC 防护", "为 Chrome、Edge、Firefox 开启可撤销的 WebRTC 防泄漏策略。")
        ];
        for (int idx = 0; idx < effects.Length; idx++)
        {
            var item = effects[idx];
            var mini = new StackPanel();
            mini.Children.Add(new TextBlock { Text = item.Title, FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = BrushOf("TextPrimary", "#0F172A") });
            mini.Children.Add(MutedText(item.Desc, new Thickness(0, 4, 0, 0)));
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
        supp.Click += async (_, _) => await RunSimpleActionAsync(4, "按当前配置重新补全分流规则与系统设置？");
        reconfig.Click += async (_, _) => await RunSimpleActionAsync(5, "先还原到首次配置前状态，再按当前配置重新应用？此操作需要管理员权限。");
        moreButtons.Children.Add(supp);
        moreButtons.Children.Add(reconfig);
        moreStack.Children.Add(moreButtons);
        moreOps.Content = moreStack;
        moreOps.Margin = new Thickness(0, 0, 0, 8);
        stack.Children.Add(moreOps);

        return stack;
    }

    UIElement BuildNetworkAndRulesPage()
    {
        var stack = new StackPanel();
        stack.Children.Add(BuildAuditPage());
        rulesSection = BuildRulesPage() as FrameworkElement;
        if (rulesSection != null) stack.Children.Add(rulesSection);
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
        policyNote.Text = "只读检查 Chrome、Edge、Firefox 的防泄漏策略与扩展安装记录（不代表实际浏览器运行效果）。";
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
        panel.Children.Add(TitleText("临时直连分组"));
        panel.Children.Add(MutedText("左侧选择或新建分组，右侧填写需要直连的内容（每行一条）。改动先留在草稿中，最后点「保存并应用全部变更」一次性生效。格式：IPv4 如 192.168.1.0/24；域名如 baidu.com 或 +.example.com；进程如 WeChat.exe。", new Thickness(0, 3, 0, 12)));

        var dirtyRow = new DockPanel();
        discardDraftBtn.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(discardDraftBtn, Dock.Right);
        dirtyRow.Children.Add(discardDraftBtn);
        dirtyRow.Children.Add(new TextBlock
        {
            Text = "有未保存的分组改动，完成后点击下方「保存并应用全部变更」一次性生效。",
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            Foreground = BrushOf("WarningText", "#92400E"),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0)
        });
        bypassDirtyBanner.Child = dirtyRow;
        ApplyStyle(bypassDirtyBanner, "WarningCard");
        panel.Children.Add(bypassDirtyBanner);

        var split = new Grid();
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(210) });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Left: visible group list + quick actions
        var left = new StackPanel();
        var newBtn = new Button { Content = "+ 新建分组", Margin = new Thickness(0, 0, 0, 8) };
        newBtn.Padding = new Thickness(12, 7, 12, 7);
        AutomationProperties.SetName(groupList, "已保存的直连分组");
        disableAllBypassBtn.Padding = new Thickness(12, 6, 12, 6);
        left.Children.Add(newBtn);
        left.Children.Add(groupList);
        left.Children.Add(disableAllBypassBtn);
        SetColumn(left, 0);
        split.Children.Add(left);

        // Right: editor + quick templates
        var right = new StackPanel();
        var nameRow = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(groupOn, Dock.Right);
        groupOn.Margin = new Thickness(14, 0, 0, 0);
        groupOn.VerticalAlignment = VerticalAlignment.Center;
        nameRow.Children.Add(groupOn);
        groupTitle.Tag = "分组名称，如：公司内网 / 微信直连";
        AutomationProperties.SetName(groupTitle, "分组名称");
        nameRow.Children.Add(groupTitle);
        right.Children.Add(nameRow);

        var tplRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        tplRow.Children.Add(new TextBlock { Text = "常用快捷添加：", FontSize = 12.5, Foreground = BrushOf("TextMuted", "#64748B"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 4) });
        void AddTemplate(string label, Action fill)
        {
            var b = new Button { Content = label, Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(10, 4, 10, 4), MinHeight = 28, FontSize = 12.5 };
            ApplyStyle(b, "SecondaryButton");
            b.Click += (_, _) => fill();
            tplRow.Children.Add(b);
        }
        static void AppendLine(TextBox box, string line)
        {
            var lines = box.Text.Split('\n').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
            if (!lines.Contains(line, StringComparer.OrdinalIgnoreCase)) lines.Add(line);
            box.Text = string.Join(Environment.NewLine, lines);
        }
        AddTemplate("+ 局域网", () =>
        {
            if (string.IsNullOrWhiteSpace(groupTitle.Text)) groupTitle.Text = "局域网直连";
            AppendLine(groupIps, "192.168.0.0/16");
            groupOn.IsChecked = true;
        });
        AddTemplate("+ 微信", () =>
        {
            if (string.IsNullOrWhiteSpace(groupTitle.Text)) groupTitle.Text = "微信直连";
            AppendLine(groupApps, "WeChat.exe");
            AppendLine(groupApps, "Weixin.exe");
            groupOn.IsChecked = true;
        });
        AddTemplate("+ QQ", () =>
        {
            if (string.IsNullOrWhiteSpace(groupTitle.Text)) groupTitle.Text = "QQ 直连";
            AppendLine(groupApps, "QQ.exe");
            groupOn.IsChecked = true;
        });
        right.Children.Add(tplRow);

        var cols = new UniformGrid { Columns = 3, Margin = new Thickness(0, 0, 0, 10) };
        UIElement Box(string title, string placeholder, TextBox input, Thickness margin)
        {
            var s = new StackPanel { Margin = margin };
            s.Children.Add(new TextBlock { Text = title, FontSize = 12.5, Foreground = BrushOf("TextSecondary", "#475569"), Margin = new Thickness(0, 0, 0, 5) });
            input.Tag = placeholder;
            AutomationProperties.SetName(input, title);
            s.Children.Add(input);
            return s;
        }
        cols.Children.Add(Box("IPv4 或网段", "如 192.168.1.0/24", groupIps, new Thickness(0, 0, 6, 0)));
        cols.Children.Add(Box("网站域名", "如 +.example.com", groupDomains, new Thickness(3, 0, 3, 0)));
        cols.Children.Add(Box("软件进程名", "如 WeChat.exe", groupApps, new Thickness(6, 0, 0, 0)));
        right.Children.Add(cols);

        groupNote.Tag = "备注说明（可选）";
        groupNote.Margin = new Thickness(0, 0, 0, 12);
        AutomationProperties.SetName(groupNote, "分组备注");
        right.Children.Add(groupNote);

        var actions = new WrapPanel();
        actions.Children.Add(saveGroupsBtn);
        actions.Children.Add(removeGroupBtn);
        actions.Children.Add(retryCleanupBtn);
        actions.Children.Add(goSyncAfterBypassBtn);
        right.Children.Add(actions);

        groupNotice.FontSize = 13;
        groupNotice.TextWrapping = TextWrapping.Wrap;
        groupNotice.Foreground = BrushOf("TextMuted", "#64748B");
        groupNotice.Margin = new Thickness(0, 10, 0, 0);
        right.Children.Add(groupNotice);

        SetColumn(right, 2);
        split.Children.Add(right);
        panel.Children.Add(split);

        foreach (var box in new[] { groupTitle, groupIps, groupDomains, groupApps, groupNote })
            box.TextChanged += (_, _) => OnBypassFieldEdited();
        groupOn.Click += (_, _) => OnBypassFieldEdited();
        groupList.SelectionChanged += (_, _) => { if (!syncingBypassForm) ShowSelectedGroup(); };
        newBtn.Click += (_, _) => CreateNewDraftGroup();
        discardDraftBtn.Click += (_, _) => LoadGroups();
        saveGroupsBtn.Click += async (_, _) => await CommitGroupsAsync();
        disableAllBypassBtn.Click += (_, _) => DisableAllDraftGroups();
        removeGroupBtn.Click += (_, _) => RemoveSelectedDraftGroup();
        retryCleanupBtn.Click += async (_, _) => await RetryBypassCleanupAsync();
        goSyncAfterBypassBtn.Click += (_, _) => nav.SelectedIndex = 3;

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
        DockPanel.SetDock(saveSnapBtn, Dock.Right);
        saveSnapBtn.Padding = new Thickness(12, 6, 12, 6);
        saveSnapBtn.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(saveSnapBtn);
        header.Children.Add(TitleText("已保存的快照"));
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
        manualRecoverNote.Text = "当前没有中断未完成的操作。";
        manualRecoverNote.FontSize = 13;
        manualRecoverNote.Foreground = BrushOf("TextMuted", "#64748B");
        manualRecoverNote.TextWrapping = TextWrapping.Wrap;
        recoveryBox.Children.Add(manualRecoverNote);
        manualRecoverBtn.Margin = new Thickness(0, 10, 0, 0);
        manualRecoverBtn.HorizontalAlignment = HorizontalAlignment.Left;
        manualRecoverBtn.Click += async (_, _) => await RecoverPendingAsync();
        recoveryBox.Children.Add(manualRecoverBtn);
        manualRecoverExpander.Content = recoveryBox;
        stack.Children.Add(manualRecoverExpander);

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
        var schedHeader = new DockPanel();
        ApplyBadgeStyle(schedBadge, schedBadgeText, "未启用", "SurfaceMuted", "#F8FAFC", "CardBorder", "#E4EAF2", "TextMuted", "#64748B");
        schedBadge.Child = schedBadgeText;
        DockPanel.SetDock(schedBadge, Dock.Right);
        schedHeader.Children.Add(schedBadge);
        schedHeader.Children.Add(TitleText("定时自动更新"));
        schedCard.Children.Add(schedHeader);
        schedCard.Children.Add(MutedText("按你设定的时间与频率自动在后台刷新规则，无需手动操作。", new Thickness(0, 4, 0, 10)));
        schedCard.Children.Add(scheduleUpdatePanel);
        var btns = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        saveScheduleBtn.Margin = new Thickness(0, 0, 10, 6);
        disableScheduleBtn.Margin = new Thickness(0, 0, 0, 6);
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

        // Card 1: Mobile QR & File Export
        var mobileCard = new StackPanel();
        mobileCard.Children.Add(TitleText("手机扫码或文件导入（无需 GitHub）"));
        syncNotice.Text = "正在准备多设备同步状态…";
        syncNotice.FontSize = 13;
        syncNotice.Foreground = BrushOf("TextMuted", "#64748B");
        syncNotice.TextWrapping = TextWrapping.Wrap;
        syncNotice.Margin = new Thickness(0, 4, 0, 12);
        mobileCard.Children.Add(syncNotice);

        var mBtns = new WrapPanel();
        qrShareBtn.Margin = new Thickness(0, 0, 10, 6);
        exportAndroidBtn.Margin = new Thickness(0, 0, 10, 6);
        exportIosBtn.Margin = new Thickness(0, 0, 0, 6);
        mBtns.Children.Add(qrShareBtn);
        mBtns.Children.Add(exportAndroidBtn);
        mBtns.Children.Add(exportIosBtn);
        mobileCard.Children.Add(mBtns);
        stack.Children.Add(Card(mobileCard));

        // Card 2: One-Click Passwordless Share Bundle (.nmcfg)
        var bundleCard = new StackPanel();
        bundleCard.Children.Add(TitleText("打包分享给其他电脑（.nmcfg）"));
        bundleCard.Children.Add(MutedText("一键打包当前节点、出口地区和全部「临时直连」分组为一个 .nmcfg 文件，不需要 GitHub 也不需要设密码。", new Thickness(0, 4, 0, 12)));
        var bBtns = new WrapPanel();
        exportBundleBtn.Margin = new Thickness(0, 0, 10, 6);
        var goImportBtn = new Button { Content = "去导入配置包", Margin = new Thickness(0, 0, 0, 6) };
        ApplyStyle(goImportBtn, "SecondaryButton");
        goImportBtn.Click += (_, _) =>
        {
            setupExpandedByUser = true;
            ApplySetupCardState(hasPlan);
            nav.SelectedIndex = 0;
            ImportLocalBundle();
        };
        bBtns.Children.Add(exportBundleBtn);
        bBtns.Children.Add(goImportBtn);
        bundleCard.Children.Add(bBtns);
        bundleNotice.Foreground = BrushOf("TextMuted", "#64748B");
        bundleCard.Children.Add(bundleNotice);
        stack.Children.Add(Card(bundleCard));

        // Card 3: One-Step Passwordless Gist Sync
        var gistCard = new StackPanel();
        gistCard.Children.Add(TitleText("云端自动同步（GitHub Gist）"));
        gistCard.Children.Add(MutedText("用于让手机远程订阅链接自动保持最新。留空将自动新建私有 Gist；粘贴已有链接则直接绑定更新。", new Thickness(0, 4, 0, 12)));

        var urlRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        findGistBtn.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(findGistBtn, Dock.Right);
        findGistBtn.Margin = new Thickness(8, 0, 0, 0);
        findGistBtn.Padding = new Thickness(12, 6, 12, 6);
        urlRow.Children.Add(findGistBtn);
        gistUrlBox.Tag = "粘贴已有 Gist 链接，或留空自动新建";
        AutomationProperties.SetName(gistUrlBox, "Gist 地址（留空新建）");
        urlRow.Children.Add(gistUrlBox);
        gistCard.Children.Add(urlRow);
        gistCard.Children.Add(foundGists);

        syncPlainDirect.Margin = new Thickness(0, 10, 0, 6);
        syncAutoRules.Margin = new Thickness(0, 0, 0, 12);
        gistCard.Children.Add(syncPlainDirect);
        gistCard.Children.Add(syncAutoRules);

        syncPublishBtn.HorizontalAlignment = HorizontalAlignment.Left;
        gistCard.Children.Add(syncPublishBtn);
        gistNotice.Foreground = BrushOf("TextMuted", "#64748B");
        gistCard.Children.Add(gistNotice);
        gistCard.Children.Add(syncLinksRow);

        var authBox = new StackPanel();
        authHint.FontSize = 12.5;
        authHint.Foreground = BrushOf("TextMuted", "#64748B");
        authHint.TextWrapping = TextWrapping.Wrap;
        authHint.Margin = new Thickness(0, 0, 0, 8);
        authBox.Children.Add(authHint);
        var tokRow = new DockPanel();
        clearTokenBtn.VerticalAlignment = VerticalAlignment.Center;
        saveTokenBtn.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(clearTokenBtn, Dock.Right);
        DockPanel.SetDock(saveTokenBtn, Dock.Right);
        clearTokenBtn.Margin = new Thickness(8, 0, 0, 0);
        saveTokenBtn.Margin = new Thickness(8, 0, 0, 0);
        clearTokenBtn.Padding = new Thickness(12, 6, 12, 6);
        saveTokenBtn.Padding = new Thickness(12, 6, 12, 6);
        tokRow.Children.Add(clearTokenBtn);
        tokRow.Children.Add(saveTokenBtn);
        AutomationProperties.SetName(tokenBox, "GitHub Token");
        tokRow.Children.Add(tokenBox);
        authBox.Children.Add(tokRow);
        gistCard.Children.Add(new Expander
        {
            Header = "使用 GitHub Token 登录（可选，仅需 gist 权限）",
            Content = authBox,
            Margin = new Thickness(0, 14, 0, 0),
            IsExpanded = false
        });
        stack.Children.Add(Card(gistCard));

        qrShareBtn.Click += async (_, _) => await OpenQrShareAsync();
        exportAndroidBtn.Click += async (_, _) => await ExportMobileFileAsync(GistLink.Android);
        exportIosBtn.Click += async (_, _) => await ExportMobileFileAsync(GistLink.Ios);
        exportBundleBtn.Click += async (_, _) => await ExportShareBundleAsync();
        findGistBtn.Click += async (_, _) => await FindGistsAsync();
        foundGists.SelectionChanged += (_, _) => { if (foundGists.SelectedItem is string page) gistUrlBox.Text = page; };
        gistUrlBox.TextChanged += (_, _) => syncPublishBtn.Content = gistUrlBox.Text.Trim().Length == 0 ? "一键创建并同步" : "一键更新并绑定";
        syncPublishBtn.Click += async (_, _) => await PublishGistOneStepAsync();
        syncAutoRules.Click += async (_, _) => await ToggleAutoSyncAsync();
        saveTokenBtn.Click += (_, _) => SaveGithubToken();
        clearTokenBtn.Click += (_, _) => ClearGithubToken();
        return stack;
    }

    UIElement BuildLogsPage()
    {
        var stack = new StackPanel();
        var panel = new StackPanel();
        var toolbar = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var exportBtn = new Button { Content = "导出脱敏诊断包", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 6, 12, 6), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(exportBtn, Dock.Right);
        toolbar.Children.Add(exportBtn);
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
        logText.Background = BrushOf("SurfaceMuted", "#F8FAFC");
        panel.Children.Add(logText);

        var foot = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(openLogDirBtn, Dock.Right);
        openLogDirBtn.Padding = new Thickness(12, 6, 12, 6);
        openLogDirBtn.VerticalAlignment = VerticalAlignment.Center;
        foot.Children.Add(openLogDirBtn);
        logNote.FontSize = 13;
        logNote.Foreground = BrushOf("TextMuted", "#64748B");
        logNote.VerticalAlignment = VerticalAlignment.Center;
        logNote.TextWrapping = TextWrapping.Wrap;
        foot.Children.Add(logNote);
        panel.Children.Add(foot);

        logMode.SelectionChanged += (_, _) => { if (logsLoaded) _ = ReadLogsAsync(); };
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
        selfCheckText.Foreground = BrushOf("TextSecondary", "#475569");
        selfCheckText.TextWrapping = TextWrapping.Wrap;
        selfCheckText.Margin = new Thickness(0, 10, 0, 0);
        diagPanel.Children.Add(selfCheckText);
        stack.Children.Add(new Expander { Header = "高级工具：环境自检与旧版加密同步", Content = diagPanel, IsExpanded = false });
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
        if (i == 1) { _ = acceptanceView.Refresh(true); LoadRules(); }
        if (i == 2 && !groupsLoaded) LoadGroups();
        if (i == 3 && !syncLoaded) _ = RefreshSyncAsync();
        if (i == 4 && !snapshotsLoaded) LoadSnapshots();
    }

    async Task RefreshCurrentPage()
    {
        await RefreshHomeAndPendingAsync();
        if (fixture) return;
        switch (nav.SelectedIndex)
        {
            case 0: await LoadSourcesAsync(true); break;
            case 1: await acceptanceView.Refresh(true); LoadRules(); break;
            case 2: LoadGroups(); break;
            case 3: await RefreshSyncAsync(); break;
            case 4: LoadSnapshots(); break;
            case 5: await CheckSoftwareAsync(true); if (logsLoaded) await ReadLogsAsync(); break;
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
            manualRecoverExpander.Visibility = Visibility.Visible;
        }
        else
        {
            manualRecoverNote.Text = "当前没有中断未完成的操作。";
            manualRecoverBtn.Visibility = Visibility.Collapsed;
            manualRecoverExpander.Visibility = Visibility.Collapsed;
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

    void RenderHero(LivePlan? plan, LocalState? state, LiveActions.PendingAction? pending)
    {
        hasPlan = plan != null;
        ApplySetupCardState(hasPlan);
        heroMeta.Children.Clear();
        heroActions.Children.Clear();
        if (pending != null)
        {
            ApplyBadgeStyle(heroBadge, heroBadgeText, "需要恢复", "DangerSoft", "#FEF2F2", "DangerBorder", "#FECACA", "DangerText", "#B91C1C");
            heroTitle.Text = "请先处理未完成的恢复记录";
            heroDesc.Text = pending.Detail;
            stepperRow.Visibility = Visibility.Collapsed;
            moreOps.Visibility = plan != null ? Visibility.Visible : Visibility.Collapsed;
            return;
        }
        if (plan == null)
        {
            ApplyBadgeStyle(heroBadge, heroBadgeText, "尚未配置", "WarningBg", "#FFFBEB", "WarningBorder", "#FDE68A", "WarningText", "#92400E");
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
        bool verified = state?.Last != null && state.Last.At >= state.AppliedAt &&
                        state.Last.Revision == state.Revision &&
                        state.Last.Coverage() == Coverage.Full &&
                        state.Last.Passed(state.Revision, Audit.Version, false);
        if (verified)
            ApplyBadgeStyle(heroBadge, heroBadgeText, "已配置 · 验收通过", "AccentSoft", "#E8F7F4", "InfoBorder", "#CCFBF1", "AccentText", "#0F5E56");
        else
            ApplyBadgeStyle(heroBadge, heroBadgeText, "已配置 · 待验收", "WarningBg", "#FFFBEB", "WarningBorder", "#FDE68A", "WarningText", "#92400E");
        heroTitle.Text = string.IsNullOrWhiteSpace(plan.Node) ? "已完成当前电脑配置" : $"当前节点：{plan.Node}";
        heroDesc.Text = verified
            ? "当前网络配置已写入，且最近一次完整网络验收已通过。你可以随时在左侧管理直连、更新规则或恢复快照。"
            : "当前配置已写入，但尚未检测到与当前配置匹配的完整验收记录。建议点击下方按钮执行一次验收。";

        if (!string.IsNullOrWhiteSpace(plan.Region)) heroMeta.Children.Add(Pill("出口地区 " + plan.Region, "#E8F7F4", "#0F5E56", "#CCFBF1"));
        if (plan.ConfiguredAt is { } at) heroMeta.Children.Add(Pill($"配置时间 {at.LocalDateTime:yyyy-MM-dd HH:mm}", "#F8FAFC", "#475569", "#E4EAF2"));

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
            reloadSubsButton.Visibility = choices.Sources.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            setupLoadNote.Text = choices.Sources.Length == 0
                ? "暂未检测到 Clash 订阅，请先打开 Clash Verge Rev 导入订阅后再点「重新检测订阅」。"
                : $"已读取 {choices.Sources.Length} 个订阅，请选择海外节点并确认出口地区。";
        }
        catch
        {
            sourceRevision = null;
            setupForm.Load([]);
            reloadSubsButton.Visibility = Visibility.Visible;
            setupLoadNote.Text = "未检测到已初始化的 Clash Verge Rev 配置目录。请先安装并打开一次 Clash Verge Rev（启用服务模式），再点击「重新检测订阅」。";
        }
        finally
        {
            reloadSubsButton.IsEnabled = true;
            UpdateApplyEnabled();
        }
    }

    void UpdateApplyEnabled()
    {
        bool ready = setupForm.Ready();
        applyButton.IsEnabled = !busy && currentPending == null && sourceRevision != null && ready;
        if (busy)
        {
            applyHint.Foreground = BrushOf("TextMuted", "#64748B");
            applyHint.Text = "任务正在执行，请稍候…";
        }
        else if (currentPending != null)
        {
            applyHint.Foreground = BrushOf("DangerText", "#B91C1C");
            applyHint.Text = "请先处理顶部提示的未完成操作。";
        }
        else if (sourceRevision == null)
        {
            applyHint.Foreground = BrushOf("WarningText", "#92400E");
            applyHint.Text = setupForm.IsImportMode
                ? "请先安装并启动一次 Clash Verge Rev（无需导入机场订阅），再点击「重新检测订阅」即可应用导入的配置。"
                : "尚未成功读取订阅列表，请先点击「重新检测订阅」。";
        }
        else if (!ready)
        {
            applyHint.Foreground = BrushOf("WarningText", "#92400E");
            applyHint.Text = setupForm.ReadinessHint();
        }
        else
        {
            applyHint.Foreground = BrushOf("TextMuted", "#64748B");
            applyHint.Text = "点击后先预览变更清单，再弹出 Windows 管理员授权（完成后自动验收约 1–2 分钟）。";
        }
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
        restoreSnapBtn.IsEnabled = !value && currentPending == null && snapshotPicker?.SelectedSnapshot is { Valid: true };
        updateNowBtn.IsEnabled = !value && currentPending == null && hasPlan;
        saveScheduleBtn.IsEnabled = !value && currentPending == null && hasPlan;
        disableScheduleBtn.IsEnabled = !value && currentPending == null && hasPlan && scheduleActive;
        bypassCard.IsEnabled = !value;
        UpdateBypassDirtyUi();
        pendingButton.IsEnabled = !value;
        manualRecoverBtn.IsEnabled = !value;
        if (value)
        {
            dockCard.Visibility = Visibility.Visible;
            dismissDockBtn.Visibility = Visibility.Collapsed;
        }
        else if (dockCard.Visibility == Visibility.Visible)
        {
            dismissDockBtn.Visibility = Visibility.Visible;
        }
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
            MessageBox.Show(owner, applyMsg, "网络配置中心");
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
            if (p.Index == 14 && code == 0)
            {
                MessageBox.Show(owner, "即将退出并自动完成软件更新恢复。", "网络配置中心");
                SetBusy(false);
                owner.Close();
                return;
            }
            if (p.Index == 2)
            {
                LoadSnapshots();
                MessageBox.Show(owner, code == 0 ? "快照恢复已完成！\n\n请重启一次电脑，以使原始网络、IPv6 与区域设置完全恢复生效。" : LiveActions.Result(code), "网络配置中心");
            }
            else MessageBox.Show(owner, LiveActions.Result(code), "网络配置中心");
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

    // Bypass groups (draft batch editor)
    void UpdateBypassDirtyUi()
    {
        bypassDirtyBanner.Visibility = bypassDirty ? Visibility.Visible : Visibility.Collapsed;
        saveGroupsBtn.Content = bypassDirty ? "保存并应用全部变更 *" : "保存并应用全部变更";
        saveGroupsBtn.IsEnabled = !busy && savedGroups != null && bypassDirty;
        disableAllBypassBtn.IsEnabled = !busy && savedGroups != null && draftGroups.Any(g => g.Enabled);
        retryCleanupBtn.Visibility = File.Exists(Path.Combine(data.Root, "direct-cleanup.json")) ? Visibility.Visible : Visibility.Collapsed;
    }

    void RefreshDraftListLabels()
    {
        bool prev = syncingBypassForm;
        syncingBypassForm = true;
        try
        {
            groupList.ItemsSource = draftGroups.Select(g => (g.Enabled ? "● " : "○ ") + (string.IsNullOrWhiteSpace(g.Name) ? "（未命名分组）" : g.Name)).ToArray();
            groupList.SelectedIndex = editingIndex >= 0 && editingIndex < draftGroups.Count ? editingIndex : -1;
        }
        finally { syncingBypassForm = prev; }
    }

    void LoadGroups(string? selectedId = null)
    {
        try
        {
            savedGroups = bypass.Load();
            groupsLoaded = true;
            draftGroups.Clear();
            draftGroups.AddRange(savedGroups.Groups);
            bypassDirty = false;
            goSyncAfterBypassBtn.Visibility = Visibility.Collapsed;
            editingIndex = selectedId == null ? (draftGroups.Count > 0 ? 0 : -1) : draftGroups.FindIndex(g => g.Id == selectedId);
            RefreshDraftListLabels();
            ShowSelectedGroup(isNew: draftGroups.Count == 0);
            UpdateBypassDirtyUi();
            groupNotice.Foreground = BrushOf("TextMuted", "#64748B");
            groupNotice.Text = $"已保存 {savedGroups.Groups.Length} / 30 组，启用 {savedGroups.Groups.Count(g => g.Enabled)} 组。支持一次编辑多个分组后统一保存。";
        }
        catch
        {
            savedGroups = null;
            draftGroups.Clear();
            editingIndex = -1;
            bypassDirty = false;
            RefreshDraftListLabels();
            ShowSelectedGroup();
            UpdateBypassDirtyUi();
            groupNotice.Foreground = BrushOf("DangerText", "#B91C1C");
            groupNotice.Text = "无法读取直连分组，已保留原文件并停止写入。";
        }
    }

    PrivateGroup? SelectedGroup()
        => editingIndex >= 0 && editingIndex < draftGroups.Count ? draftGroups[editingIndex] : null;

    void ShowSelectedGroup(bool isNew = false)
    {
        syncingBypassForm = true;
        try
        {
            editingIndex = isNew ? -1 : groupList.SelectedIndex;
            var item = SelectedGroup();
            removeGroupBtn.IsEnabled = item != null;
            groupTitle.Text = item?.Name ?? "";
            groupNote.Text = item?.Note ?? "";
            groupOn.IsChecked = item?.Enabled ?? isNew;
            groupIps.Text = string.Join(Environment.NewLine, item?.Ips ?? []);
            groupDomains.Text = string.Join(Environment.NewLine, item?.Domains ?? []);
            groupApps.Text = string.Join(Environment.NewLine, item?.Processes ?? []);
        }
        finally { syncingBypassForm = false; }
    }

    void CreateNewDraftGroup()
    {
        if (savedGroups == null) return;
        syncingBypassForm = true;
        try { groupList.SelectedIndex = -1; }
        finally { syncingBypassForm = false; }
        ShowSelectedGroup(isNew: true);
        groupTitle.Focus();
    }

    void OnBypassFieldEdited()
    {
        if (syncingBypassForm || savedGroups == null) return;
        if (editingIndex < 0)
        {
            if (draftGroups.Count >= 30)
            {
                groupNotice.Foreground = BrushOf("DangerText", "#B91C1C");
                groupNotice.Text = "最多支持 30 个临时直连分组。";
                return;
            }
            string id = "custom-" + Guid.NewGuid().ToString("N")[..10];
            draftGroups.Add(new PrivateGroup(id, groupTitle.Text, groupOn.IsChecked == true,
                groupIps.Text.Split('\n'), groupDomains.Text.Split('\n'), groupApps.Text.Split('\n'), groupNote.Text));
            editingIndex = draftGroups.Count - 1;
            removeGroupBtn.IsEnabled = true;
        }
        else if (editingIndex < draftGroups.Count)
        {
            var old = draftGroups[editingIndex];
            draftGroups[editingIndex] = new PrivateGroup(old.Id, groupTitle.Text, groupOn.IsChecked == true,
                groupIps.Text.Split('\n'), groupDomains.Text.Split('\n'), groupApps.Text.Split('\n'), groupNote.Text);
        }
        bypassDirty = true;
        RefreshDraftListLabels();
        UpdateBypassDirtyUi();
    }

    void DisableAllDraftGroups()
    {
        if (fixture || busy || savedGroups == null || draftGroups.Count == 0) return;
        for (int i = 0; i < draftGroups.Count; i++) draftGroups[i] = draftGroups[i] with { Enabled = false };
        bypassDirty = true;
        RefreshDraftListLabels();
        ShowSelectedGroup(isNew: editingIndex < 0);
        UpdateBypassDirtyUi();
        groupNotice.Foreground = BrushOf("WarningText", "#92400E");
        groupNotice.Text = "已将全部分组设为关闭，点击「保存并应用全部变更」后生效。";
    }

    void RemoveSelectedDraftGroup()
    {
        if (fixture || busy || savedGroups == null || editingIndex < 0 || editingIndex >= draftGroups.Count) return;
        string removedName = draftGroups[editingIndex].Name;
        draftGroups.RemoveAt(editingIndex);
        editingIndex = draftGroups.Count > 0 ? Math.Min(editingIndex, draftGroups.Count - 1) : -1;
        bypassDirty = true;
        RefreshDraftListLabels();
        ShowSelectedGroup(isNew: editingIndex < 0);
        UpdateBypassDirtyUi();
        groupNotice.Foreground = BrushOf("WarningText", "#92400E");
        groupNotice.Text = $"已从草稿中移除「{removedName}」，点击「保存并应用全部变更」后生效。";
    }

    bool HasGistBindingFile()
    {
        try { return Directory.EnumerateFiles(data.Root, "binding-*.json").Any(); }
        catch { return false; }
    }

    async Task CommitGroupsAsync()
    {
        if (fixture || busy || savedGroups == null) return;
        if (draftGroups.Count > 30)
        {
            groupNotice.Foreground = BrushOf("DangerText", "#B91C1C");
            groupNotice.Text = "最多支持 30 个临时直连分组，请先删除多余分组。";
            return;
        }
        var normalized = new List<PrivateGroup>(draftGroups.Count);
        for (int idx = 0; idx < draftGroups.Count; idx++)
        {
            try { normalized.Add(draftGroups[idx].Normalize()); }
            catch (InvalidDataException ex)
            {
                editingIndex = idx;
                RefreshDraftListLabels();
                ShowSelectedGroup();
                groupNotice.Foreground = BrushOf("DangerText", "#B91C1C");
                groupNotice.Text = $"第 {idx + 1} 个分组无法保存：" + (string.IsNullOrWhiteSpace(ex.Message) ? "请检查名称、格式或保护域名。" : ex.Message);
                if (string.IsNullOrWhiteSpace(groupTitle.Text)) groupTitle.Focus();
                return;
            }
        }

        string? keepId = SelectedGroup()?.Id;
        if (!ConfirmDialog($"保存并应用全部 {normalized.Count} 个直连分组（启用 {normalized.Count(g => g.Enabled)} 个）？受影响的连接可能短暂中断。")) return;

        SetBusy(true);
        try
        {
            string revision = savedGroups.Revision;
            bool configured = File.Exists(Path.Combine(data.Root, "plan.json"));
            int code = 0;
            if (configured)
            {
                var req = new HostMessage(HostMode.Bypass, Identity.Current(), SourceRevision: revision, Groups: normalized.ToArray());
                (_, code) = await Task.Run(() => Broker.Send(req, default));
                if (code == 3) return;
                if (code is not (0 or 14)) { groupNotice.Foreground = BrushOf("DangerText", "#B91C1C"); groupNotice.Text = LiveActions.Result(code); return; }
            }
            else
            {
                await Task.Run(() => bypass.Save(revision, normalized));
            }
            LoadGroups(keepId);
            if (code == 14)
            {
                groupNotice.Foreground = BrushOf("WarningText", "#92400E");
                groupNotice.Text = LiveActions.Result(14) + " 可点击「重试清理连接与刷新 DNS」。";
                retryCleanupBtn.Visibility = Visibility.Visible;
            }
            else if (HasGistBindingFile())
            {
                goSyncAfterBypassBtn.Visibility = Visibility.Visible;
                groupNotice.Foreground = BrushOf("AccentText", "#0F5E56");
                groupNotice.Text = $"已保存 {normalized.Count} 组（启用 {normalized.Count(g => g.Enabled)} 组）。如需同步到其他设备，可点击「去多设备同步」。";
            }
        }
        catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            groupNotice.Text = "已取消保存，草稿已保留。";
        }
        catch (InvalidDataException) { groupNotice.Foreground = BrushOf("DangerText", "#B91C1C"); groupNotice.Text = "保存失败，请检查名称、格式、数量与保护范围；如列表已变化请先刷新。"; }
        catch { groupNotice.Foreground = BrushOf("DangerText", "#B91C1C"); groupNotice.Text = "无法保存，请检查分组格式、权限及文件占用后重试。"; }
        finally { SetBusy(false); }
    }

    async Task RetryBypassCleanupAsync()
    {
        if (fixture || busy) return;
        SetBusy(true);
        try
        {
            string revision = bypass.Load().Revision;
            var req = new HostMessage(HostMode.BypassCleanup, Identity.Current(), SourceRevision: revision);
            var (_, code) = await Task.Run(() => Broker.Send(req, default));
            if (code == 0)
            {
                groupNotice.Foreground = BrushOf("AccentText", "#0F5E56");
                groupNotice.Text = "已完成残留连接清理与 DNS 刷新。";
                retryCleanupBtn.Visibility = Visibility.Collapsed;
            }
            else if (code == 3)
            {
                groupNotice.Text = "已取消重试清理。";
            }
            else
            {
                groupNotice.Foreground = BrushOf("WarningText", "#92400E");
                groupNotice.Text = LiveActions.Result(code);
            }
        }
        catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            groupNotice.Text = "已取消重试清理。";
        }
        catch
        {
            groupNotice.Foreground = BrushOf("DangerText", "#B91C1C");
            groupNotice.Text = "重试清理未完成，请稍后重试或查看日志。";
        }
        finally { SetBusy(false); }
    }

    // Snapshots
    void UpdateRestoreButton()
    {
        restoreSnapBtn.IsEnabled = !busy && currentPending == null && snapshotPicker?.SelectedSnapshot is { Valid: true };
    }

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
            snapshotPicker.SelectionChanged += UpdateRestoreButton;
            snapshotHost.Children.Add(snapshotPicker);
            snapshotsLoaded = true;
            snapshotNote.Text = snapshotPicker.SelectedSnapshot == null
                ? "暂无恢复点。首次完成「一键配置」时会自动保存首次恢复点，也可点击右上角随时手动保存。"
                : "首次恢复点和使用中的快照受保护不可删除。";
        }
        catch
        {
            snapshotNote.Text = "无法读取快照列表，请检查任务状态和目录权限。";
        }
        UpdateRestoreButton();
    }

    async Task RestoreSelectedSnapshotAsync()
    {
        if (fixture || busy || snapshotPicker == null) return;
        string id;
        try { id = snapshotPicker.RestoreId; }
        catch { snapshotNote.Text = "请先选择一个有效的快照。"; return; }
        var info = snapshotPicker.SelectedSnapshot;
        string kindText = info == null ? "快照" : info.Default ? "首次恢复点（受保护）" : info.Kind == "auto" ? "自动快照" : "手动快照";
        string timeText = info != null && DateTimeOffset.TryParse(info.Time, out var dt) ? dt.LocalDateTime.ToString("yyyy-MM-dd HH:mm") : (info?.Time ?? "");
        string restoreSummary = $"即将把电脑恢复到：\n• 类型：{kindText}\n• 时间：{timeText}\n• 编号：{id}\n\n" +
            "将还原：Clash 配置文件、防火墙规则、IPv6 / 定位 / 地区 / 时区设置、关闭全部临时直连并移除定时更新任务。\n" +
            "恢复期间网络会短暂中断，完成后建议重启一次电脑。\n\n确认立即执行恢复？";
        SetBusy(true);
        try
        {
            int code = await LiveActions.Execute(2, id, "", _ => ConfirmDialog(restoreSummary), owner: owner, dock: dock);
            MessageBox.Show(owner, code == 0 ? "快照恢复已完成！\n\n请重启一次电脑，以使原始网络、IPv6 与区域设置完全恢复生效。" : LiveActions.Result(code), "网络配置中心");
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
            hasPlan = File.Exists(Path.Combine(data.Root, "plan.json"));
            var (cfg, registered, hasFile) = fixture
                ? (Schedule.Load(data.Root), false, File.Exists(Path.Combine(data.Root, "ui-settings.json")))
                : WindowsHost.ReadScheduleStatus();
            if (registered)
            {
                scheduleActive = true;
                ApplyBadgeStyle(schedBadge, schedBadgeText, $"已开启 · 每 {cfg.Days} 天 {cfg.Time}", "AccentSoft", "#E8F7F4", "InfoBorder", "#CCFBF1", "AccentText", "#0F5E56");
            }
            else if (cfg.Mode == "scheduled" && hasFile && HostProtocol.Live)
            {
                scheduleActive = true;
                ApplyBadgeStyle(schedBadge, schedBadgeText, "待重新保存", "WarningBg", "#FFFBEB", "WarningBorder", "#FDE68A", "WarningText", "#92400E");
            }
            else
            {
                scheduleActive = false;
                ApplyBadgeStyle(schedBadge, schedBadgeText, "未启用", "SurfaceMuted", "#F8FAFC", "CardBorder", "#E4EAF2", "TextMuted", "#64748B");
            }
            updateNowBtn.IsEnabled = !busy && currentPending == null && hasPlan;
            saveScheduleBtn.IsEnabled = !busy && currentPending == null && hasPlan;
            disableScheduleBtn.IsEnabled = !busy && currentPending == null && hasPlan && scheduleActive;
            rulesNotice.Text = !hasPlan
                ? "完成「一键配置」后才可手动更新或设置定时规则更新。"
                : (cfg.Mode == "scheduled" && hasFile && HostProtocol.Live && !registered
                    ? "定时配置尚未注册到 Windows 计划任务，请点击「保存定时设置」重新启用。"
                    : "");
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
            if (code == 0) LoadRules();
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
            if (code == 0) LoadRules();
        }
        catch { rulesNotice.Text = "无法停用定时任务，请核对事务记录。"; }
        finally { SetBusy(false); await RefreshHomeAndPendingAsync(); }
    }

    void ImportLocalBundle()
    {
        if (fixture || busy) return;
        setupForm.SelectImportTab();
        setupForm.IsEnabled = true;
        setupForm.BrowseLocalFile(owner);
        UpdateApplyEnabled();
    }

    // Multi-device Sync & Share (in-page, passwordless)
    void SetSyncButtons(bool enabled)
    {
        qrShareBtn.IsEnabled = enabled;
        exportAndroidBtn.IsEnabled = enabled;
        exportIosBtn.IsEnabled = enabled && syncSource?.Geo != null;
        exportBundleBtn.IsEnabled = enabled;
        findGistBtn.IsEnabled = enabled;
        syncPublishBtn.IsEnabled = enabled;
    }

    void UpdateAuthHint()
    {
        if (fixture) return;
        bool hasToken = new TokenVault(data.Root).Exists;
        bool hasGh = WindowsHost.HasGhCli();
        authHint.Text = hasToken
            ? "当前已保存 GitHub Token（已在本机加密存储），上传 Gist 时优先使用。"
            : hasGh
                ? "检测到本机已安装 GitHub CLI（gh），可直接同步；也可在此填入 Token 替代。"
                : "未检测到 GitHub CLI，可在此粘贴一个勾选了 gist 权限的 GitHub Token 来启用云端同步。";
    }

    async Task RefreshSyncAsync()
    {
        if (fixture) return;
        syncLoaded = true;
        SetSyncButtons(false);
        syncLinksRow.Children.Clear();
        bundleNotice.Text = "";
        gistNotice.Text = "";
        foundGists.Visibility = Visibility.Collapsed;
        UpdateAuthHint();
        try
        {
            syncClient ??= WindowsHost.Devices();
            var preview = await Task.Run(syncClient.Preview);
            if (!preview.Active) throw new InvalidDataException();
            syncSource = preview;
            syncBinding = syncClient.Get(preview.Scope);
            SetSyncButtons(true);
            syncNotice.Foreground = BrushOf("AccentText", "#0F5E56");
            syncNotice.Text = preview.Geo != null
                ? "当前配置已就绪，可扫码导入手机、导出免密码配置包，或一步同步到 GitHub Gist。"
                : "当前配置已就绪（缺少地理数据，仅支持 Android 导出与扫码）。";
            if (syncBinding != null)
            {
                gistUrlBox.Text = syncBinding.Page;
                syncAutoRules.IsChecked = syncBinding.Auto;
                RenderSyncLinks(new GistLink(syncBinding.Page), syncBinding.Platforms);
            }
        }
        catch
        {
            syncSource = null;
            syncBinding = null;
            syncNotice.Foreground = BrushOf("TextMuted", "#64748B");
            syncNotice.Text = "完成「一键配置」后即可导出手机配置、配置包和同步 Gist。";
        }
    }

    void RenderSyncLinks(GistLink link, string[] platforms)
    {
        syncLinksRow.Children.Clear();
        void AddCopy(string label, string value)
        {
            var btn = new Button { Content = label, Margin = new Thickness(0, 0, 8, 6), Padding = new Thickness(12, 6, 12, 6) };
            ApplyStyle(btn, "SecondaryButton");
            btn.Click += (_, _) => { Clipboard.SetText(value); gistNotice.Foreground = BrushOf("AccentText", "#0F5E56"); gistNotice.Text = "已复制：" + label + "。"; };
            syncLinksRow.Children.Add(btn);
        }
        foreach (var file in platforms)
            AddCopy(file == GistLink.Android ? "复制 Android 订阅链接" : "复制 iPhone 订阅链接", link.Raw(file).AbsoluteUri);
        AddCopy("复制 Windows 分享链接", link.Page);
        var unbind = new Button { Content = "解除绑定", Margin = new Thickness(0, 0, 0, 6), Padding = new Thickness(12, 6, 12, 6) };
        ApplyStyle(unbind, "DangerOutlineButton");
        unbind.Click += async (_, _) =>
        {
            if (syncClient == null || syncSource == null || syncBinding == null) return;
            if (!ConfirmDialog("解除本机与该 Gist 的绑定？远端文件不会删除。")) return;
            try
            {
                await Task.Run(() => syncClient.Manage(syncSource, syncBinding, null));
                gistUrlBox.Clear();
                await RefreshSyncAsync();
            }
            catch { gistNotice.Foreground = BrushOf("DangerText", "#B91C1C"); gistNotice.Text = "解除绑定失败，请刷新后重试。"; }
        };
        syncLinksRow.Children.Add(unbind);
    }

    async Task OpenQrShareAsync()
    {
        if (fixture || busy || syncSource == null) return;
        var preview = syncSource;
        try
        {
            string androidYaml = await Task.Run(() => Mobile.Export(preview.Input));
            string? iosConf = null;
            if (preview.Geo != null)
            {
                try { iosConf = await Task.Run(() => Iphone.Build(Mobile.Profile(preview.Input), preview.Geo, syncBinding?.Alias ?? "000000000000").Text); }
                catch (InvalidDataException) { iosConf = null; }
            }
            new QrShareDialog(owner, androidYaml, iosConf, isIos => ExportMobileFileAsync(isIos ? GistLink.Ios : GistLink.Android)).ShowDialog();
        }
        catch { syncNotice.Text = "无法生成二维码，请刷新当前配置后重试。"; }
    }

    async Task ExportMobileFileAsync(string file)
    {
        if (fixture || busy || syncClient == null || syncSource == null) return;
        try
        {
            var id = await Task.Run(() => syncClient.Export(syncSource, [file]));
            string text = await Task.Run(() => syncClient.Read(id, file));
            var dlg = new Microsoft.Win32.SaveFileDialog { FileName = file, OverwritePrompt = true };
            if (dlg.ShowDialog(owner) == true)
            {
                File.WriteAllText(dlg.FileName, text);
                syncNotice.Text = file == GistLink.Android ? "已导出 Android YAML（用 Clash Meta 导入）。" : "已导出 iPhone CONF（用 Shadowrocket 导入）。";
            }
        }
        catch { syncNotice.Text = file == GistLink.Ios ? "当前配置不支持导出到 iPhone（请检查地理数据与前置组兼容性）。" : "导出失败，请刷新后重试。"; }
    }

    async Task ExportShareBundleAsync()
    {
        if (fixture || busy || syncSource == null) return;
        try
        {
            var groups = bypass.Load().Groups;
            string json = await Task.Run(() => ShareBundle.Export(syncSource.Input, groups));
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                FileName = "network-share.nmcfg",
                Filter = "网络配置包|*.nmcfg|JSON 文件|*.json",
                OverwritePrompt = true
            };
            if (dlg.ShowDialog(owner) == true)
            {
                File.WriteAllText(dlg.FileName, json);
                bundleNotice.Foreground = BrushOf("AccentText", "#0F5E56");
                bundleNotice.Text = $"已导出完整配置包（含 {groups.Length} 个临时直连分组，免密码）。";
            }
        }
        catch { bundleNotice.Foreground = BrushOf("DangerText", "#B91C1C"); bundleNotice.Text = "导出配置包失败，请检查当前配置和直连分组格式。"; }
    }

    async Task FindGistsAsync()
    {
        if (fixture || busy || syncClient == null) return;
        findGistBtn.IsEnabled = false;
        gistNotice.Foreground = BrushOf("TextMuted", "#64748B");
        gistNotice.Text = "正在查找你账号下的 Secret Gist…";
        try
        {
            var found = await syncClient.Find(default);
            foundGists.ItemsSource = found.Select(x => x.Page).ToArray();
            foundGists.Visibility = found.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            gistNotice.Text = found.Length > 0 ? $"找到 {found.Length} 个 Gist，请选择后点「一键更新并绑定」。" : "未找到包含移动配置的 Gist，留空地址可直接新建。";
        }
        catch { gistNotice.Foreground = BrushOf("DangerText", "#B91C1C"); gistNotice.Text = "查找失败，请确认已登录 GitHub CLI 或已在下方填入有效的 GitHub Token。"; }
        finally { findGistBtn.IsEnabled = syncSource != null; }
    }

    async Task PublishGistOneStepAsync()
    {
        if (fixture || busy || syncClient == null || syncSource == null) return;
        SetSyncButtons(false);
        gistNotice.Foreground = BrushOf("TextMuted", "#64748B");
        gistNotice.Text = "正在同步到 GitHub Gist…";
        try
        {
            string rawUrl = gistUrlBox.Text.Trim();
            GistLink? link = rawUrl.Length == 0 ? null : GistLink.Manual(rawUrl);
            var preview = syncSource;
            var files = new List<string> { GistLink.Android };
            if (preview.Geo != null)
            {
                try { await Task.Run(() => Iphone.Build(Mobile.Profile(preview.Input), preview.Geo, "000000000000")); files.Add(GistLink.Ios); }
                catch (InvalidDataException) { }
            }
            PrivateUpload? upload = null;
            if (syncPlainDirect.IsChecked == true)
            {
                var groups = bypass.Load().Groups;
                upload = await Task.Run(() => new PrivateUpload(groups, () => bypass.Load().Groups));
            }
            bool auto = syncAutoRules.IsChecked == true;
            var result = await Task.Run(() => syncClient.Publish(preview, files.ToArray(), link, true, upload, autoSync: auto));
            syncBinding = result;
            gistUrlBox.Text = result.Page;
            RenderSyncLinks(new GistLink(result.Page), result.Platforms);
            gistNotice.Foreground = BrushOf("AccentText", "#0F5E56");
            gistNotice.Text = (link == null ? "已创建并绑定新 Gist" : "已更新并绑定原 Gist") +
                (upload != null ? "（含免密码直连分组）" : "") +
                (auto ? "，且已开启规则更新后自动同步。" : "。");
        }
        catch (InvalidDataException ex) { gistNotice.Foreground = BrushOf("DangerText", "#B91C1C"); gistNotice.Text = string.IsNullOrWhiteSpace(ex.Message) ? "同步失败：请检查 Gist 链接格式及 GitHub 认证。" : "同步失败：" + ex.Message; }
        catch { gistNotice.Foreground = BrushOf("DangerText", "#B91C1C"); gistNotice.Text = "同步失败，请确认网络可用且 GitHub CLI / Token 具有 gist 权限。"; }
        finally { SetSyncButtons(syncSource != null); }
    }

    async Task ToggleAutoSyncAsync()
    {
        if (fixture || busy || syncBinding == null || syncClient == null || syncSource == null) return;
        bool nextAuto = syncAutoRules.IsChecked == true;
        syncAutoRules.IsEnabled = false;
        try
        {
            var preview = syncSource;
            var binding = syncBinding;
            await Task.Run(() => syncClient.Manage(preview, binding, nextAuto));
            syncBinding = syncClient.Get(preview.Scope);
            gistNotice.Foreground = BrushOf("AccentText", "#0F5E56");
            gistNotice.Text = nextAuto ? "已开启：规则更新后自动同步手机订阅。" : "已关闭：规则更新后不再自动同步手机订阅。";
        }
        catch
        {
            syncAutoRules.IsChecked = !nextAuto;
            gistNotice.Foreground = BrushOf("DangerText", "#B91C1C");
            gistNotice.Text = "无法更新自动同步开关，请刷新当前状态后重试。";
        }
        finally { syncAutoRules.IsEnabled = true; }
    }

    void SaveGithubToken()
    {
        if (fixture) return;
        string tok = tokenBox.Password;
        tokenBox.Clear();
        try
        {
            new TokenVault(data.Root).Remember(tok);
            UpdateAuthHint();
            gistNotice.Foreground = BrushOf("AccentText", "#0F5E56");
            gistNotice.Text = "已加密保存 GitHub Token 到本机。";
        }
        catch { gistNotice.Foreground = BrushOf("DangerText", "#B91C1C"); gistNotice.Text = "Token 格式无效，请粘贴完整的 GitHub Personal Access Token。"; }
    }

    void ClearGithubToken()
    {
        if (fixture) return;
        tokenBox.Clear();
        new TokenVault(data.Root).Forget();
        UpdateAuthHint();
        gistNotice.Foreground = BrushOf("TextMuted", "#64748B");
        gistNotice.Text = "已清除本机保存的 GitHub Token。";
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
            bool hasPlanFile = File.Exists(Path.Combine(data.Root, "plan.json"));
            state = new LocalState(false, hasPlanFile, DateTimeOffset.UtcNow, null, "", false, [], new(), null, Stale: true);
        }
        var pendingTopics = new List<Topic>();
        var p = LiveActions.InspectPending(data.Root);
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
            openLogDirBtn.IsEnabled = folder != null && Directory.Exists(liveLogs.Folder(folder.Value));
            if (folder != null && mode != 6)
            {
                string crashSummary = "";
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
                    crashSummary = string.Join("\n\n", crashParts);
                    var latest = liveLogs.Recent(FolderKind.Jobs).FirstOrDefault();
                    string jobTail = latest == Guid.Empty ? "暂无常规任务日志。" : liveLogs.Read(FolderKind.Jobs, latest);
                    routineText.Text = crashSummary.Length > 0 ? crashSummary + "\n\n--- 最近任务日志 ---\n" + jobTail : jobTail;
                    if (!openLogDirBtn.IsEnabled && crashSummary.Length > 0 && Directory.Exists(data.Root))
                    {
                        openLogPathOverride = data.Root;
                        openLogDirBtn.IsEnabled = true;
                    }
                }
                logRecords = liveLogs.Recent(folder.Value).Take(mode == 5 ? 8 : 400).ToArray();
                if (logRecords.Length == 0)
                {
                    logText.Text = crashSummary.Length > 0 ? crashSummary : "暂无此类本机记录。";
                    return;
                }
                recordList.Visibility = Visibility.Visible;
                recordList.ItemsSource = logRecords.Select((id, idx) => (idx == 0 ? "最新" : "记录 " + (idx + 1)) + "   ·   " + id.ToString("N")[..8]).ToArray();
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
                var scope = liveLogs.Scope(id);
                logText.Text = scope switch
                {
                    Coverage.Legacy => "旧版记录，范围待核对，不代表完整网络验收。",
                    Coverage.Partial => "部分阶段记录，不代表完整网络验收。\n" + liveLogs.Read(kind, id),
                    _ => FormatAuditSummary(liveLogs.AuditRecord(id))
                };
            }
            else logText.Text = liveLogs.Read(kind, id);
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
            var preview = await Task.Run(() => liveStorage.Preview(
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
            var result = await Task.Run(() => liveStorage.Confirm(token));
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
            var state = await ReadRealLocalStateAsync();
            await Task.Run(() =>
            {
                var zip = Health.Package(state, DateTimeOffset.UtcNow);
                var folder = Directory.CreateDirectory(liveLogs.Folder(FolderKind.Diagnostics)).FullName;
                string file = Path.Combine(folder, "network-diagnostics.zip");
                string tmp = file + ".tmp";
                File.WriteAllBytes(tmp, zip);
                File.Move(tmp, file, true);
            });
            openLogKind = FolderKind.Diagnostics;
            openLogDirBtn.IsEnabled = Directory.Exists(liveLogs.Folder(FolderKind.Diagnostics));
            logNote.Text = "已生成本机脱敏诊断包 network-diagnostics.zip，未自动上传。";
        }
        catch { logNote.Text = "诊断包生成失败，未上传。"; }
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
            Require(ws.nav.Items.Count == 6, "nav count");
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
            Require(ws.setupForm.SimplifiedUi, "simplified ui enabled");
            Require(!ws.acceptanceView.ShowRefreshButton, "duplicate acceptance refresh hidden");
            Require(ws.stepperRow.Visibility == Visibility.Visible, "beginner stepper visible");
            Require(ws.whatCard.Visibility == Visibility.Visible, "whatCard visible when unconfigured");
            Require(ws.setupBody.Visibility == Visibility.Visible, "setup body visible when unconfigured");
            Require(ws.pendingBanner.Visibility == Visibility.Collapsed, "pending hidden");
            Require(ws.manualRecoverExpander.Visibility == Visibility.Collapsed, "manual recovery hidden when clean");

            pending = new(9, new string('a', 32), "上次规则更新尚未完成", "请先恢复");
            await ws.RefreshHomeAndPendingAsync();
            Require(ws.pendingBanner.Visibility == Visibility.Visible, "pending shown");
            Require(ws.manualRecoverExpander.Visibility == Visibility.Visible, "manual recovery shown when pending");

            pending = null;
            plan = new("Tokyo-01", "JP", DateTimeOffset.UtcNow);
            await ws.RefreshHomeAndPendingAsync();
            Require(ws.pendingBanner.Visibility == Visibility.Collapsed, "pending cleared");
            Require(ws.stepperRow.Visibility == Visibility.Collapsed, "stepper hidden when configured");
            Require(ws.whatCard.Visibility == Visibility.Collapsed, "whatCard hidden when configured");
            Require(ws.toggleSetupBtn.Visibility == Visibility.Visible, "toggleSetupBtn visible when configured");
            Require(ws.setupBody.Visibility == Visibility.Collapsed, "setupBody collapsed when configured");
            ws.toggleSetupBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(ws.setupBody.Visibility == Visibility.Visible, "setupBody expands on toggle");
            ws.toggleSetupBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(ws.setupBody.Visibility == Visibility.Collapsed, "setupBody collapses on toggle");
            Require(ws.heroTitle.Text.Contains("Tokyo-01"), "configured node shown");
            Require(ws.moreOps.Visibility == Visibility.Visible, "moreOps visible when configured");

            ws.SetBusy(true);
            Require(ws.IsBusy && !ws.nav.IsEnabled, "busy locks nav");
            Require(ws.dismissDockBtn.Visibility == Visibility.Collapsed, "dismiss hidden while busy");
            ws.SetBusy(false);
            Require(!ws.IsBusy && ws.nav.IsEnabled, "idle unlocks nav");
            Require(ws.dismissDockBtn.Visibility == Visibility.Visible, "dismiss visible after busy");
            ws.dismissDockBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(ws.dockCard.Visibility == Visibility.Collapsed, "dismiss hides dock");

            // Verify schedule badge, snapshot button gating, and bypass retry cleanup visibility
            ws.nav.SelectedIndex = 1;
            host.UpdateLayout();
            Require(ws.schedBadge.IsVisible && ws.schedBadgeText.Text == "未启用", "schedule status badge shows clear inactive text");
            Require(ws.schedBadge.CornerRadius.TopLeft == 6 && ws.schedBadge.BorderThickness.Left == 1 &&
                    ws.heroBadge.CornerRadius.TopLeft == 6 && ws.heroBadge.BorderThickness.Left == 1, "badges use unified rounded-rect theme style");
            ws.LoadSnapshots();
            Require(!ws.restoreSnapBtn.IsEnabled, "restore button disabled when empty snapshots");
            ws.UpdateBypassDirtyUi();
            Require(!ws.saveGroupsBtn.IsEnabled, "save bypass disabled when not dirty");
            Require(!ws.disableAllBypassBtn.IsEnabled, "disable all bypass disabled when empty");
            Require(ws.groupOn.Content.ToString() == "启用此分组", "bypass enable checkbox clear wording");
            Require(ws.retryCleanupBtn.Visibility == Visibility.Collapsed, "retry cleanup hidden without pending file");
            File.WriteAllText(Path.Combine(temp.Root, "direct-cleanup.json"), "{}");
            ws.UpdateBypassDirtyUi();
            Require(ws.retryCleanupBtn.Visibility == Visibility.Visible, "retry cleanup visible when pending file exists");
            File.Delete(Path.Combine(temp.Root, "direct-cleanup.json"));

            // Verify expanded InspectPending detection (upgrade-pending, restore-pending, guard-active)
            var pendDir = new LocalStore(Path.Combine(temp.Root, "pend-check"));
            File.WriteAllText(Path.Combine(pendDir.Root, "upgrade-pending.json"), "{\"Id\":\"" + Guid.NewGuid().ToString() + "\",\"Hash\":\"" + new string('a', 64) + "\"}");
            Require(LiveActions.InspectPending(pendDir.Root)?.Index == 14, "upgrade pending detected");
            File.Delete(Path.Combine(pendDir.Root, "upgrade-pending.json"));
            File.WriteAllText(Path.Combine(pendDir.Root, "restore-pending.json"), "{\"snapshot\":\"" + Path.Combine(pendDir.Root, "snapshots", "20261221-215039").Replace("\\", "\\\\") + "\"}");
            var rp = LiveActions.InspectPending(pendDir.Root);
            Require(rp is { Index: 2, Target: "20261221-215039" }, "restore pending detected");
            File.Delete(Path.Combine(pendDir.Root, "restore-pending.json"));
            File.WriteAllText(Path.Combine(pendDir.Root, "guard-active.json"), "{}");
            Require(LiveActions.InspectPending(pendDir.Root)?.Index == 0, "guard active detected");
            File.Delete(Path.Combine(pendDir.Root, "guard-active.json"));

            // Verify redesigned sync page controls render cleanly
            ws.nav.SelectedIndex = 0;
            ws.setupForm.VerifyUnifiedFirstHop((ok, label) => Require(ok, label));
            ws.nav.SelectedIndex = 3;
            host.UpdateLayout();
            Require(ws.qrShareBtn.IsVisible && ws.exportBundleBtn.IsVisible && ws.syncPublishBtn.IsVisible, "sync page buttons visible");
            ws.gistUrlBox.Text = "https://gist.github.com/fixture/123";
            Require(ws.syncPublishBtn.Content.ToString()!.Contains("更新并绑定"), "sync button updates label");
        }
        finally { host.Close(); }
    }
}
