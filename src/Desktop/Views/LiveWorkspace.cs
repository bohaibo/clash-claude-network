using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using NetworkManager.Core;
using NetworkManager.Core.Diagnostics;
using NetworkManager.Core.Integration;
using NetworkManager.Core.Maintenance;
using NetworkManager.Core.Recovery;
using Path = System.IO.Path;

namespace NetworkManager;

internal sealed partial class LiveWorkspace : Grid
{
    internal sealed record LivePlan(string Node, string Region, DateTimeOffset? ConfiguredAt, string? SubscriptionUid = null, string? SnapshotId = null);
    internal sealed record OverviewMeta(UpdateResult? LastRuleUpdate, bool PendingRuleReview, Schedule ScheduleConfig, bool ScheduleRegistered, bool ScheduleHasFile, DateTime? NextRuleRun, int BypassTotal, int BypassEnabled);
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
    readonly Ellipse footerDot = new() { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0) };
    readonly TextBlock footerStatus = new() { Text = "已就绪", FontSize = 12.5, FontWeight = FontWeights.Medium };
    readonly TextBlock heading = new();
    readonly TextBlock subtitle = new();
    readonly Button topRefresh = new() { Content = "刷新状态" };
    readonly Button updatePill = new() { Content = "发现新版本", Visibility = Visibility.Collapsed };
    readonly Border busyCloseBanner = new() { Visibility = Visibility.Collapsed };
    readonly TextBlock busyCloseText = new() { FontSize = 13, FontWeight = FontWeights.Medium, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    readonly Button dismissBusyCloseBtn = new() { Content = "知道了", Padding = new Thickness(10, 3, 10, 3), MinHeight = 26, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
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
    readonly System.Windows.Controls.Primitives.UniformGrid statusTilesGrid = new() { Columns = 4, Margin = new Thickness(0, 0, 0, 14) };
    (Button Card, Ellipse Dot, TextBlock Value, TextBlock Detail) tileNode;
    (Button Card, Ellipse Dot, TextBlock Value, TextBlock Detail) tileDrift;
    (Button Card, Ellipse Dot, TextBlock Value, TextBlock Detail) tileRules;
    (Button Card, Ellipse Dot, TextBlock Value, TextBlock Detail) tileAudit;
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
    int sourceLoadGen;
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
    bool hasPendingCleanup;
    readonly Border bypassDirtyBanner = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 12) };
    readonly Button discardDraftBtn = new() { Content = "放弃改动", Padding = new Thickness(10, 4, 10, 4), MinHeight = 28 };
    readonly ListBox groupList = new() { MinHeight = 280, MaxHeight = 420 };
    readonly TextBox groupTitle = new();
    readonly CheckBox groupOn = new() { Content = "启用此分组" };
    readonly TextBox groupNote = new() { AcceptsReturn = false, VerticalContentAlignment = VerticalAlignment.Center };
    readonly Button saveGroupsBtn = new() { Content = "保存并应用全部变更", Margin = new Thickness(0, 0, 10, 6) };
    readonly Button removeGroupBtn = new() { Content = "删除此分组", IsEnabled = false, Margin = new Thickness(0, 0, 10, 6) };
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
    readonly Button approveReviewBtn = new() { Content = "审核并应用待确认更新", Visibility = Visibility.Collapsed };
    readonly Button saveScheduleBtn = new() { Content = "保存定时设置" };
    readonly Button disableScheduleBtn = new() { Content = "停用定时更新" };
    readonly TextBlock rulesNotice = new();

    // Logs page state
    readonly ComboBox logMode = new();
    readonly ComboBox recordList = new() { Visibility = Visibility.Collapsed };
    readonly Button exportDiagBtn = new() { Content = "导出脱敏诊断包", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 6, 12, 6), VerticalAlignment = VerticalAlignment.Center };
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
    int recordGen;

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
    readonly CheckBox syncPlainDirect = new() { Content = "同时同步「临时直连」分组（明文免密码）", IsChecked = false };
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
    int syncGen;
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
    int activeOps;
    bool refreshing;
    int refreshGen;
    bool groupsLoaded;
    bool snapshotsLoaded;
    bool logsLoaded;

    public bool IsBusy => busy || activeOps > 0 || (!fixture && setupForm.Importing);
    internal bool HasUnsavedBypassDrafts => bypassDirty;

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
        ApplyStyle(dismissBusyCloseBtn, "GhostButton");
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

        AutomationProperties.SetLiveSetting(pendingTitle, AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(applyHint, AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(groupNotice, AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(syncNotice, AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(gistNotice, AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(releaseStatus, AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(busyCloseText, AutomationLiveSetting.Polite);

        Background = BrushOf("AppBg", "#F6F6F3");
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
        manualUpdatePanel.SyncEnabledChanged += OnGlobalSyncEnabledChanged;

        nav.ItemsSource = Entries;
        nav.SelectionChanged += (_, _) => OnNavigate();
        nav.SelectedIndex = 0;

        topRefresh.Click += async (_, _) => await RefreshCurrentPage();
        updatePill.Click += (_, _) => nav.SelectedIndex = 5;
        pendingButton.Click += async (_, _) => await RecoverPendingAsync();

        UpdateFooterStatus();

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

    internal void NotifyBusyCloseBlocked()
    {
        busyCloseText.Text = "有任务正在执行，暂时无法关闭窗口。请等待当前任务完成后再关闭。";
        busyCloseBanner.Visibility = Visibility.Visible;
    }

    void InvalidatePages()
    {
        groupsLoaded = false;
        syncLoaded = false;
        snapshotsLoaded = false;
        RefreshPendingCleanupFlag();
    }

    void BeginOp()
    {
        activeOps++;
        UpdateFooterStatus();
    }

    void EndOp()
    {
        if (activeOps > 0) activeOps--;
        if (!IsBusy) busyCloseBanner.Visibility = Visibility.Collapsed;
        UpdateFooterStatus();
    }

    void UpdateFooterStatus()
    {
        if (busy || activeOps > 0)
        {
            footerDot.Fill = BrushOf("WarningText", "#8A5A00");
            footerStatus.Foreground = BrushOf("WarningText", "#8A5A00");
            footerStatus.Text = "任务执行中…";
        }
        else if (currentPending != null)
        {
            footerDot.Fill = BrushOf("DangerText", "#B42318");
            footerStatus.Foreground = BrushOf("DangerText", "#B42318");
            footerStatus.Text = "有未完成的恢复";
        }
        else if (!fixture && sourcesLoaded && sourceRevision == null)
        {
            footerDot.Fill = BrushOf("WarningText", "#8A5A00");
            footerStatus.Foreground = BrushOf("WarningText", "#8A5A00");
            footerStatus.Text = "未检测到 Clash";
        }
        else
        {
            footerDot.Fill = BrushOf("SuccessText", "#157042");
            footerStatus.Foreground = BrushOf("TextPrimary", "#141413");
            footerStatus.Text = "已就绪";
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
        Foreground = BrushOf("TextPrimary", "#141413")
    };

    static TextBlock MutedText(string text, Thickness? margin = null) => new()
    {
        Text = text,
        FontSize = 13,
        Foreground = BrushOf("TextMuted", "#73726B"),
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

    static Border Pill(string text, string bgHex, string fgHex, string borderHex = "#E6E4DE")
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
            string? subUid = el.TryGetProperty("subscription_uid", out var su) && su.ValueKind == JsonValueKind.String ? su.GetString() : null;
            string? snapId = el.TryGetProperty("snapshot", out var sn) && sn.ValueKind == JsonValueKind.String ? sn.GetString() : null;
            DateTimeOffset? at = null;
            if (el.TryGetProperty("configured_at", out var c) && c.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(c.GetString(), out var parsed)) at = parsed;
            return new LivePlan(node, region, at, subUid, snapId);
        }
        catch { return null; }
    }

    Border BuildSidebar()
    {
        var dockPanel = new DockPanel { LastChildFill = true };

        // Brand Header
        var brand = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(18, 20, 16, 18) };
        var logo = AppBrand.CreateLogoBadge(38);
        var titles = new StackPanel { Margin = new Thickness(11, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(new TextBlock { Text = "网络配置中心", FontSize = 15.5, FontWeight = FontWeights.Bold, Foreground = BrushOf("TextPrimary", "#141413") });
        titles.Children.Add(new TextBlock { Text = "Windows 11 正式版", FontSize = 11.5, Foreground = BrushOf("TextMuted", "#73726B"), Margin = new Thickness(0, 1, 0, 0) });
        brand.Children.Add(logo);
        brand.Children.Add(titles);
        DockPanel.SetDock(brand, Dock.Top);
        dockPanel.Children.Add(brand);

        // Footer status card
        var footerStack = new StackPanel();
        var statusLine = new DockPanel();
        var verPill = new Border
        {
            Background = BrushOf("NeutralBg", "#F1F0EC"),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6, 2, 6, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = "v" + Program.Version, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = BrushOf("TextSecondary", "#52524C") }
        };
        DockPanel.SetDock(verPill, Dock.Right);
        statusLine.Children.Add(verPill);
        var dotWrap = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        dotWrap.Children.Add(footerDot);
        dotWrap.Children.Add(footerStatus);
        statusLine.Children.Add(dotWrap);
        footerStack.Children.Add(statusLine);
        updatePill.Margin = new Thickness(0, 8, 0, 0);
        updatePill.Padding = new Thickness(8, 4, 8, 4);
        updatePill.MinHeight = 26;
        updatePill.FontSize = 12;
        updatePill.HorizontalAlignment = HorizontalAlignment.Stretch;
        footerStack.Children.Add(updatePill);
        var footerCard = Card(footerStack, "SubtleCard", 0);
        footerCard.Padding = new Thickness(12, 10, 12, 10);
        footerCard.Margin = new Thickness(12, 10, 12, 14);
        DockPanel.SetDock(footerCard, Dock.Bottom);
        dockPanel.Children.Add(footerCard);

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
        itemFactory.SetValue(MarginProperty, new Thickness(2, 0, 0, 0));
        var ico = new FrameworkElementFactory(typeof(TextBlock));
        ico.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(NavEntry.Icon)));
        ico.SetValue(TextBlock.FontFamilyProperty, Application.Current?.TryFindResource("IconFont") as FontFamily ?? new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"));
        ico.SetValue(TextBlock.FontSizeProperty, 15.5);
        ico.SetValue(WidthProperty, 26.0);
        ico.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        ico.SetValue(AutomationProperties.NameProperty, string.Empty);
        ico.SetValue(IsHitTestVisibleProperty, false);
        var lbl = new FrameworkElementFactory(typeof(TextBlock));
        lbl.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(NavEntry.Name)));
        lbl.SetValue(TextBlock.FontSizeProperty, 14.0);
        lbl.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        itemFactory.AppendChild(ico);
        itemFactory.AppendChild(lbl);
        nav.ItemTemplate = new DataTemplate(typeof(NavEntry)) { VisualTree = itemFactory };

        var containerStyle = new Style(typeof(ListBoxItem));
        containerStyle.Setters.Add(new Setter(Control.ForegroundProperty, BrushOf("TextSecondary", "#52524C")));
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
        bar.SetValue(Border.BackgroundProperty, BrushOf("Accent", "#18181B"));
        bar.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Left);
        bar.SetValue(MarginProperty, new Thickness(-9, 0, 0, 0));
        bar.SetValue(VisibilityProperty, Visibility.Collapsed);
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        rowGrid.AppendChild(bar);
        rowGrid.AppendChild(presenter);
        rowBorder.AppendChild(rowGrid);
        rowTemplate.VisualTree = rowBorder;

        var hover = new Trigger { Property = ListBoxItem.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, BrushOf("NeutralBg", "#F1F0EC"), "Row"));
        hover.Setters.Add(new Setter(Control.ForegroundProperty, BrushOf("TextPrimary", "#141413")));
        rowTemplate.Triggers.Add(hover);

        var selected = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
        selected.Setters.Add(new Setter(Border.BackgroundProperty, BrushOf("Accent", "#18181B"), "Row"));
        selected.Setters.Add(new Setter(Control.ForegroundProperty, Brushes.White));
        selected.Setters.Add(new Setter(Control.FontWeightProperty, FontWeights.SemiBold));
        selected.Setters.Add(new Setter(Border.EffectProperty, Application.Current?.TryFindResource("TabShadow") as System.Windows.Media.Effects.Effect, "Row"));
        rowTemplate.Triggers.Add(selected);

        containerStyle.Setters.Add(new Setter(Control.TemplateProperty, rowTemplate));
        nav.ItemContainerStyle = containerStyle;

        dockPanel.Children.Add(nav);

        return new Border
        {
            Background = BrushOf("SidebarBg", "#FBFBF9"),
            BorderBrush = BrushOf("SidebarBorder", "#E7E6E0"),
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
        var header = new DockPanel { Margin = new Thickness(28, 18, 28, 10) };
        topRefresh.Padding = new Thickness(14, 7, 14, 7);
        topRefresh.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(topRefresh, Dock.Right);
        header.Children.Add(topRefresh);
        var headerText = new StackPanel();
        heading.FontSize = 22;
        heading.FontWeight = FontWeights.Bold;
        heading.Foreground = BrushOf("TextPrimary", "#141413");
        ApplyStyle(subtitle, "PageSubtitle");
        headerText.Children.Add(heading);
        headerText.Children.Add(subtitle);
        header.Children.Add(headerText);
        SetRow(header, 0);
        shell.Children.Add(header);

        // Alerts Host (busy close toast + pending recovery alert)
        var alertsHost = new StackPanel();

        var busyCloseInner = new DockPanel();
        dismissBusyCloseBtn.Margin = new Thickness(12, 0, 0, 0);
        dismissBusyCloseBtn.Click += (_, _) => busyCloseBanner.Visibility = Visibility.Collapsed;
        DockPanel.SetDock(dismissBusyCloseBtn, Dock.Right);
        busyCloseInner.Children.Add(dismissBusyCloseBtn);
        busyCloseText.Foreground = BrushOf("WarningText", "#8A5A00");
        busyCloseInner.Children.Add(busyCloseText);
        busyCloseBanner.Child = busyCloseInner;
        ApplyStyle(busyCloseBanner, "WarningCard");
        busyCloseBanner.Margin = new Thickness(28, 0, 28, 12);
        alertsHost.Children.Add(busyCloseBanner);

        var alertInner = new DockPanel();
        DockPanel.SetDock(pendingButton, Dock.Right);
        pendingButton.VerticalAlignment = VerticalAlignment.Center;
        pendingButton.Margin = new Thickness(14, 0, 0, 0);
        alertInner.Children.Add(pendingButton);
        var alertText = new StackPanel();
        pendingTitle.FontSize = 14.5;
        pendingTitle.FontWeight = FontWeights.SemiBold;
        pendingTitle.Foreground = BrushOf("DangerText", "#B42318");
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
        alertsHost.Children.Add(pendingBanner);

        SetRow(alertsHost, 1);
        shell.Children.Add(alertsHost);

        // Page Content
        var contentHost = new StackPanel { MaxWidth = 980, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(28, 4, 28, 22) };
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

    void OnNavigate()
    {
        int i = nav.SelectedIndex;
        if (i < 0 || i >= pages.Length) return;
        heading.Text = Entries[i].Name;
        subtitle.Text = Entries[i].Subtitle;
        for (int p = 0; p < pages.Length; p++)
            pages[p].Visibility = p == i ? Visibility.Visible : Visibility.Collapsed;
        bodyScroll.ScrollToTop();
        UiMotion.Reveal(pages[i], offsetY: 7, durationMs: 160, immediate: fixture);
        if (fixture) return;
        if (i == 0) _ = RefreshHomeAndPendingAsync();
        if (i == 1) { _ = acceptanceView.Refresh(true); _ = LoadRulesAsync(); }
        if (i == 2 && !groupsLoaded) LoadGroups();
        if (i == 3 && !syncLoaded) _ = RefreshSyncAsync();
        if (i == 4 && !snapshotsLoaded) _ = LoadSnapshotsAsync();
    }

    async Task RefreshCurrentPage()
    {
        if (refreshing || busy) return;
        if (!fixture && nav.SelectedIndex == 2 && bypassDirty &&
            !ConfirmDialog("临时直连分组有未保存的草稿改动，刷新将放弃这些改动。是否继续？"))
            return;

        refreshing = true;
        topRefresh.IsEnabled = false;
        try
        {
            await RefreshHomeAndPendingAsync();
            if (fixture) return;
            switch (nav.SelectedIndex)
            {
                case 0: await LoadSourcesAsync(true); break;
                case 1: await acceptanceView.Refresh(true); await LoadRulesAsync(); break;
                case 2: LoadGroups(); break;
                case 3: await RefreshSyncAsync(); break;
                case 4: await LoadSnapshotsAsync(); break;
                case 5: await CheckSoftwareAsync(true); if (logsLoaded) await ReadLogsAsync(); break;
            }
        }
        finally
        {
            refreshing = false;
            topRefresh.IsEnabled = !busy;
        }
    }

    internal async Task RefreshHomeAndPendingAsync()
    {
        int gen = ++refreshGen;
        var pending = await Task.Run(readPending);
        if (gen != refreshGen) return;

        var plan = await Task.Run(readPlan);
        if (gen != refreshGen) return;

        LocalState? state = null;
        if (plan != null)
        {
            try { state = await readAcceptance(); }
            catch { state = null; }
            if (gen != refreshGen) return;
        }

        var meta = await Task.Run(ReadOverviewMeta);
        if (gen != refreshGen) return;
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

        RenderHero(plan, state, pending, meta);
        UpdateApplyEnabled();
        UpdateActionButtons();
        UpdateFooterStatus();
    }

    OverviewMeta ReadOverviewMeta()
    {
        UpdateResult? lastRule = null;
        bool pendingReview = false;
        try
        {
            pendingReview = RuleJob.PendingReview(data.Root) != null;
            lastRule = RuleJob.Last(data.Root);
        }
        catch { }

        Schedule cfg = new();
        bool registered = false, hasFile = false;
        DateTime? next = null;
        try
        {
            (cfg, registered, hasFile, next) = fixture
                ? (Schedule.Load(data.Root), false, false, (DateTime?)null)
                : WindowsHost.ReadScheduleStatus();
        }
        catch { }

        int bypassTotal = 0, bypassEnabled = 0;
        try
        {
            var groups = bypass.Load().Groups;
            bypassTotal = groups.Length;
            bypassEnabled = groups.Count(g => g.Enabled);
        }
        catch { }

        return new OverviewMeta(lastRule, pendingReview, cfg, registered, hasFile, next, bypassTotal, bypassEnabled);
    }

    string[] ReadUpdateSummary()
    {
        var items = new List<string>();
        try
        {
            if (RuleJob.PendingReview(data.Root) != null) items.Add("规则变更待审核");
            items.Add(RuleJob.Last(data.Root)?.At is { } at ? $"上次规则检查 {at.LocalDateTime:MM-dd HH:mm}" : "暂无规则检查时间");
        }
        catch { items.Add("规则记录待核实"); }
        try
        {
            var (cfg, registered, exists, next) = fixture
                ? (Schedule.Load(data.Root), false, false, (DateTime?)null)
                : WindowsHost.ReadScheduleStatus();
            items.Add(registered ? next is { } time ? $"下次更新 {time:MM-dd HH:mm}" : "下次更新时间待核实"
                : exists && cfg.Mode == "scheduled" ? "定时更新待重新保存" : "定时更新未启用");
        }
        catch { items.Add("定时状态待核实"); }
        return items.ToArray();
    }

    void UpdateActionButtons()
    {
        bool ready = !busy && currentPending == null;
        fullAuditBtn.IsEnabled = ready;
        quickVerifyBtn.IsEnabled = ready;
        saveSnapBtn.IsEnabled = ready;
        UpdateRestoreButton();
        UpdateRuleButtons();
    }

    void SetBusy(bool value, bool showDock = true)
    {
        busy = value;
        nav.IsEnabled = !value;
        topRefresh.IsEnabled = !value && !refreshing;
        setupForm.IsEnabled = !value;
        reloadSubsButton.IsEnabled = !value;
        UpdateApplyEnabled();
        UpdateActionButtons();
        snapshotHost.IsEnabled = !value;
        bypassCard.IsEnabled = !value;
        UpdateBypassDirtyUi();
        pendingButton.IsEnabled = !value;
        manualRecoverBtn.IsEnabled = !value;

        checkReleaseBtn.IsEnabled = !value && !checkingSoftware;
        installReleaseBtn.IsEnabled = !value;
        exportZipBtn.IsEnabled = !value;
        selfCheckBtn.IsEnabled = !value;
        cleanScanBtn.IsEnabled = !value;
        cleanConfirmBtn.IsEnabled = !value && pendingCleanup != Guid.Empty;
        exportDiagBtn.IsEnabled = !value;

        syncAutoRules.IsEnabled = !value;
        syncPlainDirect.IsEnabled = !value;
        SetSyncButtons(!value && syncSource != null);
        syncLinksRow.IsEnabled = !value;
        saveTokenBtn.IsEnabled = !value;
        clearTokenBtn.IsEnabled = !value;

        if (!value && !IsBusy) busyCloseBanner.Visibility = Visibility.Collapsed;
        UpdateFooterStatus();

        if (value)
        {
            if (showDock)
            {
                dock.Reset();
                dockCard.Visibility = Visibility.Visible;
                dismissDockBtn.Visibility = Visibility.Collapsed;
            }
        }
        else if (dockCard.Visibility == Visibility.Visible)
        {
            if (dock.Visibility == Visibility.Collapsed) dockCard.Visibility = Visibility.Collapsed;
            dismissDockBtn.Visibility = Visibility.Visible;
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

    internal static async Task Verify(Window owner, LocalStore parent)
    {
        static void Require(bool ok, string label)
        {
            if (!ok) throw new InvalidDataException("LiveWorkspace.Verify failed: " + label);
        }
        var temp = new LocalStore(Path.Combine(parent.Root, "live-ui-check-" + Guid.NewGuid().ToString("N")));
        LivePlan? plan = null;
        LiveActions.PendingAction? pending = null;
        Dictionary<Topic, bool?> facts = new();
        var ws = new LiveWorkspace(
            owner, temp, true,
            () => plan,
            () => Task.FromResult(new LocalState(plan != null, plan != null, DateTimeOffset.UtcNow, plan?.ConfiguredAt, "rev", false, [], facts, null)),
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
            host.UpdateLayout();
            Require(ws.statusTilesGrid.IsVisible, "status dashboard tiles visible on setup page");
            Require(ws.tileNode.Value.Text == "尚未配置", "tileNode shows unconfigured");
            Require(ws.tileDrift.Value.Text == "等待首次配置", "tileDrift shows waiting");
            Require(ws.setupForm.SimplifiedUi, "simplified ui enabled");
            Require(!ws.acceptanceView.ShowRefreshButton, "duplicate acceptance refresh hidden");
            Require(ws.stepperRow.Visibility == Visibility.Visible, "beginner stepper visible");
            Require(ws.whatCard.Visibility == Visibility.Visible, "whatCard visible when unconfigured");
            Require(ws.setupBody.Visibility == Visibility.Visible, "setup body visible when unconfigured");
            Require(ws.pendingBanner.Visibility == Visibility.Collapsed, "pending hidden");
            Require(ws.manualRecoverExpander.Visibility == Visibility.Collapsed, "manual recovery hidden when clean");
            Require(ws.footerStatus.Text == "已就绪", "footer ready text");

            pending = new(9, new string('a', 32), "上次规则更新尚未完成", "请先恢复");
            await ws.RefreshHomeAndPendingAsync();
            Require(ws.pendingBanner.Visibility == Visibility.Visible, "pending shown");
            Require(ws.manualRecoverExpander.Visibility == Visibility.Visible, "manual recovery shown when pending");
            Require(ws.footerStatus.Text == "有未完成的恢复", "footer pending text");

            pending = null;
            plan = new("Tokyo-01", "JP", DateTimeOffset.UtcNow);
            facts = new() { [Topic.Node] = true, [Topic.Tun] = true, [Topic.Routing] = true, [Topic.Region] = true, [Topic.Service] = true };
            await ws.RefreshHomeAndPendingAsync();
            Require(ws.tileNode.Value.Text == "Tokyo-01", "tileNode shows configured node");
            Require(ws.tileDrift.Value.Text.Contains("本机一致"), "tileDrift shows consistent when facts true");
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

            // Verify live drift detection highlights changed node and timezone
            facts = new() { [Topic.Node] = false, [Topic.Region] = false, [Topic.Tun] = true };
            await ws.RefreshHomeAndPendingAsync();
            Require(ws.tileDrift.Value.Text == "检测到 2 项变化" && ws.tileDrift.Detail.Text.Contains("固定节点偏移") && ws.tileDrift.Detail.Text.Contains("系统时区偏移"),
                "tileDrift detects node and timezone drift");
            Require(ws.heroBadgeText.Text == "检测到配置偏移", "heroBadge warns on detected drift");
            facts = new();
            await ws.RefreshHomeAndPendingAsync();

            ws.SetBusy(true, showDock: false);
            Require(ws.IsBusy && ws.dockCard.Visibility == Visibility.Collapsed, "silent busy keeps dock hidden");
            ws.NotifyBusyCloseBlocked();
            Require(ws.busyCloseBanner.Visibility == Visibility.Visible, "busy close banner shown");
            ws.SetBusy(false, showDock: false);
            Require(!ws.IsBusy && ws.busyCloseBanner.Visibility == Visibility.Collapsed, "busy close banner cleared");

            ws.SetBusy(true);
            Require(ws.IsBusy && !ws.nav.IsEnabled && ws.footerStatus.Text == "任务执行中…", "busy locks nav and updates footer");
            Require(!ws.setupForm.IsEnabled && !ws.reloadSubsButton.IsEnabled, "busy locks setup controls");
            Require(ws.dismissDockBtn.Visibility == Visibility.Collapsed, "dismiss hidden while busy");
            Require(!ws.snapshotHost.IsEnabled && !ws.checkReleaseBtn.IsEnabled && !ws.syncAutoRules.IsEnabled, "busy locks secondary controls");
            ws.SetBusy(false);
            Require(!ws.IsBusy && ws.nav.IsEnabled && ws.footerStatus.Text == "已就绪", "idle unlocks nav");
            Require(ws.setupForm.IsEnabled && ws.reloadSubsButton.IsEnabled, "idle unlocks setup controls");
            Require(ws.dismissDockBtn.Visibility == Visibility.Visible, "dismiss visible after busy");
            ws.dismissDockBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(ws.dockCard.Visibility == Visibility.Collapsed, "dismiss hides dock");

            // Verify schedule badge, snapshot button gating, and bypass retry cleanup visibility
            ws.nav.SelectedIndex = 1;
            host.UpdateLayout();
            Require(ws.schedBadge.IsVisible && ws.schedBadgeText.Text == "未启用", "schedule status badge shows clear inactive text");
            ws.hasPlan = false;
            ws.scheduleActive = true;
            ws.UpdateRuleButtons();
            Require(!ws.updateNowBtn.IsEnabled && ws.disableScheduleBtn.IsEnabled, "disable schedule allowed without plan when active");
            ws.scheduleActive = false;
            ws.hasPlan = true;
            var sampleReview = new Review(new(10000, 100, 50), new(3000, 50, 20), 1024, 512, false, false, true);
            var reviewSummary = JsonSerializer.SerializeToUtf8Bytes(new { reviews = new[] { sampleReview }, ids = new[] { "main" } });
            File.WriteAllBytes(Path.Combine(temp.Root, "review-summary.json"), reviewSummary);
            File.WriteAllBytes(Path.Combine(temp.Root, "review.json"), JsonSerializer.SerializeToUtf8Bytes(new
            {
                Id = new string('d', 64),
                Fingerprint = new string('e', 64),
                Summary = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(reviewSummary))
            }));
            ws.manualUpdatePanel.Load(temp.Root, false);
            ws.UpdateRuleButtons();
            Require(ws.approveReviewBtn.Visibility == Visibility.Visible && ws.approveReviewBtn.IsEnabled, "approveReviewBtn visible when pending review exists");
            pending = new(9, new string('a', 32), "上次规则更新尚未完成", "请先恢复");
            await ws.RefreshHomeAndPendingAsync();
            Require(!ws.updateNowBtn.IsEnabled && !ws.approveReviewBtn.IsEnabled, "RefreshHomeAndPendingAsync disables rule buttons when pending");
            pending = null;
            await ws.RefreshHomeAndPendingAsync();
            Require(ws.updateNowBtn.IsEnabled && ws.approveReviewBtn.IsEnabled, "RefreshHomeAndPendingAsync re-enables rule buttons when clear");
            File.Delete(Path.Combine(temp.Root, "review.json"));
            File.Delete(Path.Combine(temp.Root, "review-summary.json"));
            ws.manualUpdatePanel.Load(temp.Root, false);
            ws.UpdateRuleButtons();
            Require(ws.approveReviewBtn.Visibility == Visibility.Collapsed, "approveReviewBtn hidden when review cleared");
            Require(ws.schedBadge.CornerRadius.TopLeft == 6 && ws.schedBadge.BorderThickness.Left == 1 &&
                    ws.heroBadge.CornerRadius.TopLeft == 6 && ws.heroBadge.BorderThickness.Left == 1, "badges use unified rounded-rect theme style");
            await ws.LoadSnapshotsAsync();
            Require(!ws.restoreSnapBtn.IsEnabled, "restore button disabled when empty snapshots");
            ws.RefreshPendingCleanupFlag();
            ws.UpdateBypassDirtyUi();
            Require(!ws.saveGroupsBtn.IsEnabled, "save bypass disabled when not dirty");
            Require(!ws.disableAllBypassBtn.IsEnabled, "disable all bypass disabled when empty");
            Require(ws.groupOn.Content.ToString() == "启用此分组", "bypass enable checkbox clear wording");
            Require(ws.retryCleanupBtn.Visibility == Visibility.Collapsed, "retry cleanup hidden without pending file");
            File.WriteAllText(Path.Combine(temp.Root, "direct-cleanup.json"), "{}");
            ws.RefreshPendingCleanupFlag();
            ws.UpdateBypassDirtyUi();
            Require(ws.retryCleanupBtn.Visibility == Visibility.Visible, "retry cleanup visible when pending file exists");
            File.Delete(Path.Combine(temp.Root, "direct-cleanup.json"));
            ws.RefreshPendingCleanupFlag();

            var history = new JobHistory(temp.Root);
            var failedJob = Guid.NewGuid();
            var start = DateTimeOffset.UtcNow.AddSeconds(-12);
            history.Begin(failedJob, Operation.Apply, start, true);
            var folder = Path.Combine(new Records(temp.Root).Folder(FolderKind.Jobs), failedJob.ToString("N"));
            var failedRecord = history.Load(failedJob) with
            {
                EndEvent = true, Exit = 1, Finished = start.AddSeconds(10), Failure = JobFailure.Access
            };
            File.WriteAllBytes(Path.Combine(folder, "job.json"), JsonSerializer.SerializeToUtf8Bytes(failedRecord));
            File.AppendAllText(Path.Combine(folder, "events.jsonl"), JsonSerializer.Serialize(new
                { type = "apply-step", stage = "Baseline", at = start.AddSeconds(2), secret = "fixture-private" }) + "\n");
            File.WriteAllText(Path.Combine(folder, "console.log"), "fixture-private");
            ws.logMode.SelectedIndex = 2;
            ws.failedOnly.IsChecked = true;
            await ws.ReadLogsAsync();
            await ws.ShowSelectedLogRecordAsync();
            Require(ws.logRecords.Contains(failedJob) && ws.safeSummary.Contains("一键配置") &&
                ws.safeSummary.Contains("访问被拒绝") && ws.safeSummary.Contains("8 秒") &&
                !ws.safeSummary.Contains("fixture-private") && ws.logText.Text.Contains("fixture-private"),
                "failed job filter, duration and redacted copy");
            Require(ws.ReadUpdateSummary().Contains("定时更新未启用"), "offline schedule summary");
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

            Require(AppBrand.IconSource != null, "app icon resource loaded");
            ProcessPickerDialog.Verify(owner, (ok, label) => Require(ok, label));

            // Verify redesigned bypass page (no quick templates, multi-program batch add, domain/IP normalization)
            ws.nav.SelectedIndex = 2;
            host.UpdateLayout();
            static IEnumerable<string> AllButtonTexts(DependencyObject root)
            {
                if (root is Button btn && btn.Content is string s) yield return s;
                foreach (var child in LogicalTreeHelper.GetChildren(root))
                {
                    if (child is DependencyObject d)
                    {
                        foreach (var nested in AllButtonTexts(d)) yield return nested;
                    }
                }
            }
            var bypassBtnLabels = AllButtonTexts(ws.bypassCard).ToArray();
            Require(!bypassBtnLabels.Any(t => t.Contains("局域网") || t.Contains("微信") || t.Contains("QQ")),
                "bypass page removed quick template buttons");
            ws.LoadGroups();
            ws.CreateNewDraftGroup();
            ws.groupTitle.Text = "游戏直连";
            Require(ws.AddRawProcessesForTest("dota2, \"C:\\Program Files\\Alienware\\AlienwareAcc.exe\""), "multi-program batch add succeeds");
            Require(ws.currentApps.Count == 2 && ws.currentApps.Contains("dota2.exe") && ws.currentApps.Contains("AlienwareAcc.exe"),
                "multi-program batch add normalizes both apps");
            Require(ws.bypassDirty && ws.saveGroupsBtn.IsEnabled, "bypass dirty enabled after batch add");
            Require(!ws.AddRawProcessesForTest("chrome.exe, Claude.exe"), "blocked processes rejected");
            Require(ws.currentApps.Count == 2 && ws.ruleInputFeedback.Visibility == Visibility.Visible && ws.ruleInputFeedback.Text.Length > 0,
                "blocked processes leave list unchanged with feedback");
            Require(ws.AddRawDomainsForTest("https://www.example.invalid/home, *.demo.invalid"), "domain batch add succeeds");
            Require(ws.currentDomains.Count == 2 && ws.currentDomains.Contains("www.example.invalid") && ws.currentDomains.Contains("+.demo.invalid"),
                "domain normalization works");
            Require(ws.AddRawIpsForTest("192.168.1.9/24"), "ip add succeeds");
            Require(ws.currentIps.Count == 1 && ws.currentIps[0] == "192.168.1.0/24", "ip normalization works");
            ws.RemoveRuleEntry(BypassRuleKind.Apps, "dota2.exe");
            Require(ws.currentApps.Count == 1 && ws.currentApps[0] == "AlienwareAcc.exe", "chip removal works");
            ws.LoadGroups();

            // Verify redesigned sync page controls render cleanly
            ws.nav.SelectedIndex = 0;
            ws.setupForm.VerifyUnifiedFirstHop((ok, label) => Require(ok, label));
            ws.nav.SelectedIndex = 3;
            host.UpdateLayout();
            Require(ws.qrShareBtn.IsVisible && ws.exportBundleBtn.IsVisible && ws.syncPublishBtn.IsVisible, "sync page buttons visible");
            Require(ws.syncPlainDirect.IsChecked == false, "sync plain direct defaults to opt-in false");
            ws.gistUrlBox.Text = "https://gist.github.com/fixture/123";
            Require(ws.syncPublishBtn.Content.ToString()!.Contains("更新并绑定"), "sync button updates label");
        }
        finally { host.Close(); }
    }
}
