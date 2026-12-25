using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using NetworkManager.Core.Maintenance;

namespace NetworkManager;

internal sealed record RunningApp(string ProcessName, string DisplayName, bool HasWindow);

internal sealed class ProcessPickerDialog : Window
{
    sealed class PickerItem(RunningApp app, bool alreadyAdded)
    {
        public RunningApp App { get; } = app;
        public bool AlreadyAdded { get; } = alreadyAdded;
        public bool IsChecked { get; set; }
        public CheckBox? CheckBox { get; set; }
    }

    readonly Func<IReadOnlyList<RunningApp>> scanProvider;
    readonly HashSet<string> existing;
    readonly List<PickerItem> allItems = [];
    readonly List<PickerItem> visibleItems = [];
    readonly TextBox searchBox = new() { Tag = "搜索程序名或窗口名称，如 dota、外星人、steam…" };
    readonly Button refreshBtn = new() { Content = "刷新列表", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 6, 12, 6) };
    readonly Button tabAll = new() { Content = "全部运行中 (0)", Padding = new Thickness(12, 5, 12, 5), MinHeight = 30 };
    readonly Button tabWindows = new() { Content = "仅窗口程序 (0)", Padding = new Thickness(12, 5, 12, 5), MinHeight = 30, Margin = new Thickness(4, 0, 0, 0) };
    readonly ListBox appList = new() { SelectionMode = SelectionMode.Single, MinHeight = 220 };
    readonly TextBlock emptyHint = new()
    {
        Text = "没有匹配的程序，可切换「全部运行中」或清空搜索词重试。",
        FontSize = 13,
        Foreground = BrushOf("TextMuted", "#73726B"),
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(16),
        Visibility = Visibility.Collapsed
    };
    readonly TextBlock selectionSummary = new()
    {
        Text = "已选择 0 个程序",
        FontSize = 13,
        Foreground = BrushOf("TextSecondary", "#52524C"),
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis
    };
    readonly Button confirmBtn = new() { Content = "添加到当前分组", IsEnabled = false, MinWidth = 128 };
    readonly Button cancelBtn = new() { Content = "取消", IsCancel = true, Margin = new Thickness(0, 0, 10, 0), MinWidth = 76 };
    bool windowsOnly;

    public string[] SelectedProcesses { get; private set; } = [];

    public ProcessPickerDialog(Window? owner, IReadOnlyCollection<string> existingProcesses, Func<IReadOnlyList<RunningApp>>? scanProvider = null)
    {
        this.scanProvider = scanProvider ?? ScanRunningApps;
        existing = new HashSet<string>(existingProcesses, StringComparer.OrdinalIgnoreCase);

        if (owner != null) Owner = owner;
        AppBrand.ApplyWindowChrome(this);
        Title = "选择要直连的程序";
        Width = 560;
        Height = 560;
        MinWidth = 460;
        MinHeight = 420;
        WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        Background = BrushOf("AppBg", "#F6F6F3");
        FontFamily = new FontFamily("Microsoft YaHei UI");
        FontSize = 13.5;

        ApplyStyle(refreshBtn, "SecondaryButton");
        ApplyStyle(cancelBtn, "SecondaryButton");
        AutomationProperties.SetName(searchBox, "搜索运行中的程序");
        AutomationProperties.SetName(appList, "运行中的程序列表");

        var root = new Grid { Margin = new Thickness(22, 18, 22, 18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        header.Children.Add(new TextBlock
        {
            Text = "勾选要加入当前分组的程序（可一次多选）",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf("TextPrimary", "#141413")
        });
        header.Children.Add(new TextBlock
        {
            Text = "支持按窗口标题或 .exe 进程名搜索，例如同时勾选 Dota 2 和加速器。已自动过滤浏览器、代理内核与系统关键进程。",
            FontSize = 12.5,
            Foreground = BrushOf("TextMuted", "#73726B"),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19,
            Margin = new Thickness(0, 4, 0, 0)
        });
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        var searchRow = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(refreshBtn, Dock.Right);
        searchRow.Children.Add(refreshBtn);
        searchRow.Children.Add(searchBox);
        Grid.SetRow(searchRow, 1);
        root.Children.Add(searchRow);

        var segBar = new Border { HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 10) };
        ApplyStyle(segBar, "SegmentedContainer");
        var segTabs = new StackPanel { Orientation = Orientation.Horizontal };
        segTabs.Children.Add(tabAll);
        segTabs.Children.Add(tabWindows);
        segBar.Child = segTabs;
        Grid.SetRow(segBar, 2);
        root.Children.Add(segBar);

        var listHost = new Grid();
        listHost.Children.Add(appList);
        listHost.Children.Add(emptyHint);
        Grid.SetRow(listHost, 3);
        root.Children.Add(listHost);

        var footer = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        var btns = new StackPanel { Orientation = Orientation.Horizontal };
        btns.Children.Add(cancelBtn);
        btns.Children.Add(confirmBtn);
        DockPanel.SetDock(btns, Dock.Right);
        footer.Children.Add(btns);
        footer.Children.Add(selectionSummary);
        Grid.SetRow(footer, 4);
        root.Children.Add(footer);

        Content = root;

        tabAll.Click += (_, _) => { windowsOnly = false; UpdateTabs(); ApplyFilter(); };
        tabWindows.Click += (_, _) => { windowsOnly = true; UpdateTabs(); ApplyFilter(); };
        searchBox.TextChanged += (_, _) => ApplyFilter();
        refreshBtn.Click += (_, _) => Reload();
        confirmBtn.Click += (_, _) =>
        {
            SelectedProcesses = allItems.Where(i => !i.AlreadyAdded && i.IsChecked).Select(i => i.App.ProcessName).ToArray();
            if (SelectedProcesses.Length > 0) DialogResult = true;
        };

        UpdateTabs();
        Reload();
    }

    static Brush BrushOf(string key, string fallback)
        => Application.Current?.TryFindResource(key) as Brush ?? (Brush)new BrushConverter().ConvertFromString(fallback)!;

    static void ApplyStyle(FrameworkElement element, string key)
    {
        if (Application.Current?.TryFindResource(key) is Style style) element.Style = style;
    }

    void UpdateTabs()
    {
        int total = allItems.Count;
        int winCount = allItems.Count(i => i.App.HasWindow);
        tabAll.Content = $"全部运行中 ({total})";
        tabWindows.Content = $"仅窗口程序 ({winCount})";
        ApplyStyle(tabAll, windowsOnly ? "SegmentedTabButton" : "SegmentedTabActive");
        ApplyStyle(tabWindows, windowsOnly ? "SegmentedTabActive" : "SegmentedTabButton");
    }

    void Reload()
    {
        var checkedNames = new HashSet<string>(allItems.Where(i => i.IsChecked).Select(i => i.App.ProcessName), StringComparer.OrdinalIgnoreCase);
        allItems.Clear();
        IReadOnlyList<RunningApp> raw;
        try { raw = scanProvider(); }
        catch { raw = []; }

        foreach (var app in raw)
        {
            if (BypassInput.IsBlockedProcess(app.ProcessName)) continue;
            if (!BypassInput.TryNormalizeProcess(app.ProcessName, out var exe, out _)) continue;
            if (allItems.Any(i => string.Equals(i.App.ProcessName, exe, StringComparison.OrdinalIgnoreCase))) continue;
            bool inGroup = existing.Contains(exe);
            var cleanApp = app with { ProcessName = exe };
            allItems.Add(new PickerItem(cleanApp, inGroup) { IsChecked = !inGroup && checkedNames.Contains(exe) });
        }

        UpdateTabs();
        ApplyFilter();
        UpdateSummary();
    }

    void ApplyFilter()
    {
        string term = searchBox.Text.Trim();
        visibleItems.Clear();
        appList.Items.Clear();

        foreach (var item in allItems)
        {
            if (windowsOnly && !item.App.HasWindow) continue;
            if (term.Length > 0 &&
                !item.App.ProcessName.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                !item.App.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase))
                continue;
            visibleItems.Add(item);
            appList.Items.Add(BuildRow(item));
        }

        emptyHint.Visibility = visibleItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    ListBoxItem BuildRow(PickerItem item)
    {
        var row = new DockPanel { LastChildFill = true, Margin = new Thickness(2, 2, 2, 2) };

        var check = new CheckBox
        {
            IsChecked = item.AlreadyAdded || item.IsChecked,
            IsEnabled = !item.AlreadyAdded,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
            Focusable = false
        };
        item.CheckBox = check;
        check.Click += (_, e) =>
        {
            e.Handled = true;
            if (item.AlreadyAdded) return;
            item.IsChecked = check.IsChecked == true;
            UpdateSummary();
        };
        DockPanel.SetDock(check, Dock.Left);
        row.Children.Add(check);

        var rightTags = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (item.AlreadyAdded)
        {
            rightTags.Children.Add(TagPill("已在本组", "#EAF6EF", "#157042", "#C9E5D5"));
        }
        else
        {
            rightTags.Children.Add(item.App.HasWindow
                ? TagPill("窗口", "#F0EFEA", "#18181B", "#D7D5CE")
                : TagPill("后台", "#F4F3EF", "#52524C", "#E6E4DE"));
        }
        DockPanel.SetDock(rightTags, Dock.Right);
        row.Children.Add(rightTags);

        var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        string title = string.IsNullOrWhiteSpace(item.App.DisplayName) ? item.App.ProcessName : item.App.DisplayName;
        textStack.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = item.AlreadyAdded ? BrushOf("TextMuted", "#73726B") : BrushOf("TextPrimary", "#141413"),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        textStack.Children.Add(new TextBlock
        {
            Text = item.App.ProcessName,
            FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
            FontSize = 12,
            Foreground = BrushOf("TextMuted", "#73726B"),
            Margin = new Thickness(0, 1, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        row.Children.Add(textStack);

        var lbi = new ListBoxItem { Content = row, Tag = item, Cursor = item.AlreadyAdded ? Cursors.Arrow : Cursors.Hand };
        lbi.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (item.AlreadyAdded) return;
            if (e.OriginalSource is DependencyObject obj && IsInside(obj, check)) return;
            item.IsChecked = !item.IsChecked;
            check.IsChecked = item.IsChecked;
            UpdateSummary();
        };
        return lbi;
    }

    static bool IsInside(DependencyObject? source, DependencyObject target)
    {
        var cur = source;
        while (cur != null)
        {
            if (ReferenceEquals(cur, target)) return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    static Border TagPill(string text, string bgHex, string fgHex, string borderHex) => new()
    {
        Background = (Brush)new BrushConverter().ConvertFromString(bgHex)!,
        BorderBrush = (Brush)new BrushConverter().ConvertFromString(borderHex)!,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(5),
        Padding = new Thickness(7, 2, 7, 2),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            Foreground = (Brush)new BrushConverter().ConvertFromString(fgHex)!
        }
    };

    void UpdateSummary()
    {
        var picked = allItems.Where(i => !i.AlreadyAdded && i.IsChecked).Select(i => i.App.ProcessName).ToArray();
        confirmBtn.IsEnabled = picked.Length > 0;
        confirmBtn.Content = picked.Length > 0 ? $"添加 {picked.Length} 个程序" : "添加到当前分组";
        selectionSummary.Text = picked.Length == 0
            ? "已选择 0 个程序"
            : $"已选择 {picked.Length} 个：" + string.Join("、", picked.Take(3)) + (picked.Length > 3 ? " 等" : "");
    }

    static IReadOnlyList<RunningApp> ScanRunningApps()
    {
        var map = new Dictionary<string, RunningApp>(StringComparer.OrdinalIgnoreCase);
        foreach (var proc in Process.GetProcesses())
        {
            using (proc)
            {
                try
                {
                    if (proc.Id <= 4) continue;
                    string baseName = proc.ProcessName;
                    if (string.IsNullOrWhiteSpace(baseName)) continue;
                    string exe = baseName + ".exe";
                    if (BypassInput.IsBlockedProcess(exe)) continue;
                    if (!BypassInput.TryNormalizeProcess(exe, out exe, out _)) continue;

                    string winTitle = "";
                    try { winTitle = proc.MainWindowTitle?.Trim() ?? ""; } catch { }

                    string fileDesc = "";
                    if (winTitle.Length == 0)
                    {
                        try { fileDesc = proc.MainModule?.FileVersionInfo?.FileDescription?.Trim() ?? ""; } catch { }
                    }

                    bool hasWindow = winTitle.Length > 0;
                    string label = winTitle.Length > 0 ? winTitle : fileDesc;

                    if (!map.TryGetValue(exe, out var prev))
                    {
                        map[exe] = new RunningApp(exe, label, hasWindow);
                    }
                    else
                    {
                        bool nextHasWindow = prev.HasWindow || hasWindow;
                        string nextLabel = prev.HasWindow
                            ? prev.DisplayName
                            : (hasWindow ? winTitle : (prev.DisplayName.Length > 0 ? prev.DisplayName : label));
                        map[exe] = new RunningApp(exe, nextLabel, nextHasWindow);
                    }
                }
                catch { }
            }
        }

        return map.Values
            .OrderByDescending(a => a.HasWindow)
            .ThenByDescending(a => a.DisplayName.Length > 0)
            .ThenBy(a => a.DisplayName.Length > 0 ? a.DisplayName : a.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    internal static void Verify(Window owner, Action<bool, string> require)
    {
        var sample = new RunningApp[]
        {
            new("dota2.exe", "Dota 2", true),
            new("AlienwareAcc.exe", "外星人加速器", false),
            new("chrome.exe", "Chrome", true)
        };
        var dlg = new ProcessPickerDialog(owner, [], () => sample)
        {
            ShowInTaskbar = false,
            ShowActivated = false,
            Opacity = 0
        };
        require(dlg.allItems.Count == 2 && dlg.allItems.All(i => !string.Equals(i.App.ProcessName, "chrome.exe", StringComparison.OrdinalIgnoreCase)),
            "process picker filters blocked chrome.exe");
        dlg.searchBox.Text = "外星人";
        require(dlg.visibleItems.Count == 1 && dlg.visibleItems[0].App.ProcessName == "AlienwareAcc.exe",
            "process picker searches display name");
        dlg.visibleItems[0].IsChecked = true;
        dlg.searchBox.Clear();
        var dota = dlg.allItems.Single(i => i.App.ProcessName == "dota2.exe");
        dota.IsChecked = true;
        dlg.UpdateSummary();
        require(dlg.confirmBtn.IsEnabled && dlg.selectionSummary.Text.Contains("2"), "process picker multi-select summary");
        var chosen = dlg.allItems.Where(i => !i.AlreadyAdded && i.IsChecked).Select(i => i.App.ProcessName).ToArray();
        require(chosen.Contains("dota2.exe") && chosen.Contains("AlienwareAcc.exe"), "process picker keeps both checked across search");
        dlg.Close();
    }
}
