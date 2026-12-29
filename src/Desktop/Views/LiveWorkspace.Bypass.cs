using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using NetworkManager.Core.Integration;
using NetworkManager.Core.Maintenance;
using NetworkManager.Core.Recovery;
using Path = System.IO.Path;

namespace NetworkManager;

internal sealed partial class LiveWorkspace
{
    sealed class BypassGroupItem(int index, string name, string meta, bool enabled)
    {
        public int Index { get; } = index;
        public string Name { get; } = name;
        public string Meta { get; } = meta;
        public bool Enabled { get; } = enabled;
    }

    const int MaxBypassApps = 30;
    const int MaxBypassDomains = 50;
    const int MaxBypassIps = 50;

    enum BypassRuleKind { Apps, Domains, Ips }

    readonly ObservableCollection<BypassGroupItem> bypassGroupItems = [];
    readonly TextBlock bypassSummaryText = new() { FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = BrushOf("AccentText", "#18181B"), VerticalAlignment = VerticalAlignment.Center };
    readonly Border bypassSummaryPill = new() { CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Padding = new Thickness(9, 3, 9, 3), VerticalAlignment = VerticalAlignment.Center };
    readonly StackPanel bypassEditorHost = new();
    BypassRuleKind activeRuleTab = BypassRuleKind.Apps;
    readonly Button tabBypassApps = new() { Content = "软件程序 (0)" };
    readonly Button tabBypassDomains = new() { Content = "网站域名 (0)", Margin = new Thickness(4, 0, 0, 0) };
    readonly Button tabBypassIps = new() { Content = "IP / 网段 (0)", Margin = new Thickness(4, 0, 0, 0) };
    readonly StackPanel appsComposerPanel = new();
    readonly StackPanel domainsComposerPanel = new();
    readonly StackPanel ipsComposerPanel = new();

    readonly TextBox appInputBox = new() { Tag = "也可输入进程名按回车添加（支持空格或逗号一次填多个），如 dota2.exe, uu.exe" };
    readonly Button addAppBtn = new() { Content = "+ 添加", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(14, 6, 14, 6) };
    readonly TextBox domainInputBox = new() { Tag = "输入域名或粘贴网址按回车添加（支持多个），如 baidu.com 或 +.example.com" };
    readonly Button addDomainBtn = new() { Content = "+ 添加", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(14, 6, 14, 6) };
    readonly TextBox ipInputBox = new() { Tag = "输入 IPv4 或网段按回车添加（支持多个），如 192.168.1.0/24 或 10.0.0.5" };
    readonly Button addIpBtn = new() { Content = "+ 添加", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(14, 6, 14, 6) };

    readonly TextBlock appCountText = new() { FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = BrushOf("TextSecondary", "#52524C"), VerticalAlignment = VerticalAlignment.Center };
    readonly Button clearAppsBtn = new() { Content = "清空", Padding = new Thickness(8, 2, 8, 2), MinHeight = 24, FontSize = 12, Visibility = Visibility.Collapsed };
    readonly WrapPanel appChipsPanel = new();

    readonly TextBlock domainCountText = new() { FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = BrushOf("TextSecondary", "#52524C"), VerticalAlignment = VerticalAlignment.Center };
    readonly Button clearDomainsBtn = new() { Content = "清空", Padding = new Thickness(8, 2, 8, 2), MinHeight = 24, FontSize = 12, Visibility = Visibility.Collapsed };
    readonly WrapPanel domainChipsPanel = new();

    readonly TextBlock ipCountText = new() { FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = BrushOf("TextSecondary", "#52524C"), VerticalAlignment = VerticalAlignment.Center };
    readonly Button clearIpsBtn = new() { Content = "清空", Padding = new Thickness(8, 2, 8, 2), MinHeight = 24, FontSize = 12, Visibility = Visibility.Collapsed };
    readonly WrapPanel ipChipsPanel = new();

    internal readonly TextBlock ruleInputFeedback = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };

    readonly List<string> currentApps = [];
    readonly List<string> currentDomains = [];
    readonly List<string> currentIps = [];
    int lastSelectedGroupIndex = -1;

    static UIElement IconButtonContent(string glyph, string text)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(new TextBlock
        {
            Text = glyph,
            FontFamily = Application.Current?.TryFindResource("IconFont") as FontFamily ?? new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 13.5,
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        row.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        return row;
    }

    UIElement BuildBypassPage()
    {
        var stack = new StackPanel();
        var panel = new StackPanel();

        // Top header row + compact live summary pill
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        bypassSummaryPill.Background = BrushOf("AccentSoft", "#F0EFEA");
        bypassSummaryPill.BorderBrush = BrushOf("AccentBorder", "#D7D5CE");
        bypassSummaryPill.Child = bypassSummaryText;
        DockPanel.SetDock(bypassSummaryPill, Dock.Right);
        header.Children.Add(bypassSummaryPill);
        header.Children.Add(TitleText("临时直连分组"));
        panel.Children.Add(header);
        panel.Children.Add(MutedText("把不想走海外节点的软件、网站或局域网 IP 放进同一个分组里。点击「选择正在运行的程序」可一次勾选多个软件，改动先暂存，最后点「保存并应用全部变更」生效。", new Thickness(0, 2, 0, 14)));

        // Unsaved changes banner
        var dirtyRow = new DockPanel();
        discardDraftBtn.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(discardDraftBtn, Dock.Right);
        dirtyRow.Children.Add(discardDraftBtn);
        dirtyRow.Children.Add(new TextBlock
        {
            Text = "你有未保存的修改，点击下方「保存并应用全部变更」后正式生效。",
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            Foreground = BrushOf("WarningText", "#8A5A00"),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0)
        });
        bypassDirtyBanner.Child = dirtyRow;
        ApplyStyle(bypassDirtyBanner, "WarningCard");
        panel.Children.Add(bypassDirtyBanner);

        // 2-column Master-Detail Layout
        var split = new Grid();
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(240) });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Left Column: group list + inline toggles
        var left = new StackPanel();
        var newBtn = new Button { Content = IconButtonContent("\uE710", "新建分组"), Margin = new Thickness(0, 0, 0, 10), Padding = new Thickness(12, 8, 12, 8) };
        ApplyStyle(newBtn, "SoftAccentButton");
        AutomationProperties.SetName(groupList, "已保存的直连分组");
        groupList.MinHeight = 280;
        groupList.MaxHeight = 420;
        groupList.ItemsSource = bypassGroupItems;
        groupList.ItemTemplate = BuildBypassGroupItemTemplate();
        disableAllBypassBtn.Padding = new Thickness(12, 7, 12, 7);
        left.Children.Add(newBtn);
        left.Children.Add(groupList);
        left.Children.Add(disableAllBypassBtn);
        SetColumn(left, 0);
        split.Children.Add(left);

        // Right Column: streamlined editor
        ApplyStyle(groupOn, "ToggleSwitch");
        var nameRow = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        DockPanel.SetDock(groupOn, Dock.Right);
        groupOn.Margin = new Thickness(16, 0, 0, 0);
        groupOn.VerticalAlignment = VerticalAlignment.Center;
        nameRow.Children.Add(groupOn);
        groupTitle.Tag = "给分组起个名字，例如：游戏加速 / 公司内网";
        AutomationProperties.SetName(groupTitle, "分组名称");
        nameRow.Children.Add(groupTitle);
        bypassEditorHost.Children.Add(nameRow);

        // Segmented Rule Tabs
        var segWrap = new Border { HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 14) };
        ApplyStyle(segWrap, "SegmentedContainer");
        var segRow = new StackPanel { Orientation = Orientation.Horizontal };
        segRow.Children.Add(tabBypassApps);
        segRow.Children.Add(tabBypassDomains);
        segRow.Children.Add(tabBypassIps);
        segWrap.Child = segRow;
        bypassEditorHost.Children.Add(segWrap);

        // Panel 0: 软件程序 (Foolproof Multi-Program Composer)
        var pickerRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        var pickRunningBtn = new Button
        {
            Content = IconButtonContent("\uE74C", "选择正在运行的程序"),
            Margin = new Thickness(0, 0, 10, 6),
            Padding = new Thickness(14, 8, 14, 8)
        };
        ApplyStyle(pickRunningBtn, "SoftAccentButton");
        var browseExeBtn = new Button
        {
            Content = IconButtonContent("\uE8E5", "浏览选择程序 (.exe)"),
            Margin = new Thickness(0, 0, 0, 6),
            Padding = new Thickness(14, 8, 14, 8)
        };
        ApplyStyle(browseExeBtn, "SecondaryButton");
        pickerRow.Children.Add(pickRunningBtn);
        pickerRow.Children.Add(browseExeBtn);
        appsComposerPanel.Children.Add(pickerRow);

        ApplyStyle(addAppBtn, "SecondaryButton");
        AutomationProperties.SetName(appInputBox, "输入程序名或进程名");
        var appInputRow = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(addAppBtn, Dock.Right);
        appInputRow.Children.Add(addAppBtn);
        appInputRow.Children.Add(appInputBox);
        appsComposerPanel.Children.Add(appInputRow);

        var appDropZone = BuildChipBox(appCountText, clearAppsBtn, appChipsPanel, "支持直接拖入多个 .exe 文件到这里", allowDrop: true);
        appDropZone.DragOver += (_, e) =>
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effects = DragDropEffects.Copy;
                appDropZone.BorderBrush = BrushOf("Accent", "#18181B");
                appDropZone.Background = BrushOf("AccentSoft", "#F0EFEA");
            }
            else e.Effects = DragDropEffects.None;
            e.Handled = true;
        };
        appDropZone.DragLeave += (_, _) => ResetDropZoneStyle(appDropZone);
        appDropZone.Drop += (_, e) =>
        {
            ResetDropZoneStyle(appDropZone);
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            {
                AddBypassEntries(BypassRuleKind.Apps, files);
            }
        };
        appsComposerPanel.Children.Add(appDropZone);
        bypassEditorHost.Children.Add(appsComposerPanel);

        // Panel 1: 网站域名
        ApplyStyle(addDomainBtn, "SecondaryButton");
        AutomationProperties.SetName(domainInputBox, "输入网站域名");
        var domainInputRow = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(addDomainBtn, Dock.Right);
        domainInputRow.Children.Add(addDomainBtn);
        domainInputRow.Children.Add(domainInputBox);
        domainsComposerPanel.Children.Add(domainInputRow);
        domainsComposerPanel.Children.Add(BuildChipBox(domainCountText, clearDomainsBtn, domainChipsPanel, "支持粘贴网址自动提取域名；+.example.com 匹配全部子域名", allowDrop: false));
        domainsComposerPanel.Visibility = Visibility.Collapsed;
        bypassEditorHost.Children.Add(domainsComposerPanel);

        // Panel 2: IP / 网段
        ApplyStyle(addIpBtn, "SecondaryButton");
        AutomationProperties.SetName(ipInputBox, "输入 IPv4 或网段");
        var ipInputRow = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(addIpBtn, Dock.Right);
        ipInputRow.Children.Add(addIpBtn);
        ipInputRow.Children.Add(ipInputBox);
        ipsComposerPanel.Children.Add(ipInputRow);
        ipsComposerPanel.Children.Add(BuildChipBox(ipCountText, clearIpsBtn, ipChipsPanel, "单个 IP 自动补全为 /32；网段前缀范围 /16 到 /32", allowDrop: false));
        ipsComposerPanel.Visibility = Visibility.Collapsed;
        bypassEditorHost.Children.Add(ipsComposerPanel);

        // Inline feedback bar
        bypassEditorHost.Children.Add(ruleInputFeedback);

        // Note field (compact single-line)
        groupNote.AcceptsReturn = false;
        groupNote.VerticalContentAlignment = VerticalAlignment.Center;
        groupNote.Tag = "备注说明（可选）";
        groupNote.Margin = new Thickness(0, 14, 0, 14);
        AutomationProperties.SetName(groupNote, "分组备注");
        bypassEditorHost.Children.Add(groupNote);

        // Action row
        var actions = new WrapPanel();
        actions.Children.Add(saveGroupsBtn);
        actions.Children.Add(removeGroupBtn);
        actions.Children.Add(retryCleanupBtn);
        actions.Children.Add(goSyncAfterBypassBtn);
        bypassEditorHost.Children.Add(actions);

        groupNotice.FontSize = 13;
        groupNotice.TextWrapping = TextWrapping.Wrap;
        groupNotice.Foreground = BrushOf("TextMuted", "#73726B");
        groupNotice.Margin = new Thickness(0, 10, 0, 0);
        bypassEditorHost.Children.Add(groupNotice);

        var editorContainer = new Border
        {
            Background = BrushOf("CardBg", "#FFFFFF"),
            BorderBrush = BrushOf("SidebarBorder", "#E7E6E0"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(18, 16, 18, 16),
            Child = bypassEditorHost
        };
        SetColumn(editorContainer, 2);
        split.Children.Add(editorContainer);
        panel.Children.Add(split);

        // Wire events
        tabBypassApps.Click += (_, _) => SwitchRuleTab(BypassRuleKind.Apps, animate: true);
        tabBypassDomains.Click += (_, _) => SwitchRuleTab(BypassRuleKind.Domains, animate: true);
        tabBypassIps.Click += (_, _) => SwitchRuleTab(BypassRuleKind.Ips, animate: true);

        pickRunningBtn.Click += (_, _) => OpenRunningProcessPicker();
        browseExeBtn.Click += (_, _) => BrowseExecutableFiles();

        addAppBtn.Click += (_, _) => SubmitRuleInput(BypassRuleKind.Apps, appInputBox);
        addDomainBtn.Click += (_, _) => SubmitRuleInput(BypassRuleKind.Domains, domainInputBox);
        addIpBtn.Click += (_, _) => SubmitRuleInput(BypassRuleKind.Ips, ipInputBox);

        BindSmartInputBox(appInputBox, BypassRuleKind.Apps);
        BindSmartInputBox(domainInputBox, BypassRuleKind.Domains);
        BindSmartInputBox(ipInputBox, BypassRuleKind.Ips);

        clearAppsBtn.Click += (_, _) => ClearRuleBucket(BypassRuleKind.Apps);
        clearDomainsBtn.Click += (_, _) => ClearRuleBucket(BypassRuleKind.Domains);
        clearIpsBtn.Click += (_, _) => ClearRuleBucket(BypassRuleKind.Ips);

        groupTitle.TextChanged += (_, _) => OnBypassFieldEdited();
        groupNote.TextChanged += (_, _) => OnBypassFieldEdited();
        groupOn.Click += (_, _) => OnBypassFieldEdited();
        groupList.SelectionChanged += (_, _) => OnBypassGroupSelectionChanged();
        newBtn.Click += (_, _) => CreateNewDraftGroup();
        discardDraftBtn.Click += (_, _) => LoadGroups(replace: true);
        foreach (var field in new[] { appInputBox, domainInputBox, ipInputBox })
            field.TextChanged += (_, _) => UpdateBypassDirtyUi();
        saveGroupsBtn.Click += async (_, _) => await CommitGroupsAsync();
        disableAllBypassBtn.Click += (_, _) => DisableAllDraftGroups();
        removeGroupBtn.Click += (_, _) => RemoveSelectedDraftGroup();
        retryCleanupBtn.Click += async (_, _) => await RetryBypassCleanupAsync();
        goSyncAfterBypassBtn.Click += (_, _) => nav.SelectedIndex = 3;

        SwitchRuleTab(BypassRuleKind.Apps, animate: false);
        RenderAllRuleChips();

        bypassCard.Child = panel;
        ApplyStyle(bypassCard, "Card");
        stack.Children.Add(bypassCard);
        return stack;
    }

    DataTemplate BuildBypassGroupItemTemplate()
    {
        var template = new DataTemplate(typeof(BypassGroupItem));
        // Build via factory so inline toggle switches stay lightweight and responsive
        var root = new FrameworkElementFactory(typeof(DockPanel));
        root.SetValue(DockPanel.LastChildFillProperty, true);
        root.SetValue(MarginProperty, new Thickness(2, 2, 2, 2));

        var toggle = new FrameworkElementFactory(typeof(CheckBox));
        toggle.SetBinding(CheckBox.IsCheckedProperty, new System.Windows.Data.Binding(nameof(BypassGroupItem.Enabled)) { Mode = System.Windows.Data.BindingMode.OneWay });
        toggle.SetBinding(TagProperty, new System.Windows.Data.Binding(nameof(BypassGroupItem.Index)));
        toggle.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        toggle.SetValue(MarginProperty, new Thickness(8, 0, 0, 0));
        toggle.SetValue(FocusableProperty, false);
        if (Application.Current?.TryFindResource("CompactToggleSwitch") is Style sw)
            toggle.SetValue(StyleProperty, sw);
        toggle.SetValue(DockPanel.DockProperty, Dock.Right);
        toggle.AddHandler(CheckBox.ClickEvent, new RoutedEventHandler(OnInlineGroupToggleClick));
        root.AppendChild(toggle);

        var info = new FrameworkElementFactory(typeof(StackPanel));
        info.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);

        var title = new FrameworkElementFactory(typeof(TextBlock));
        title.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(BypassGroupItem.Name)));
        title.SetValue(TextBlock.FontSizeProperty, 13.5);
        title.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        title.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);

        var meta = new FrameworkElementFactory(typeof(TextBlock));
        meta.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(BypassGroupItem.Meta)));
        meta.SetValue(TextBlock.FontSizeProperty, 11.5);
        meta.SetValue(TextBlock.ForegroundProperty, BrushOf("TextMuted", "#73726B"));
        meta.SetValue(MarginProperty, new Thickness(0, 2, 0, 0));
        meta.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);

        info.AppendChild(title);
        info.AppendChild(meta);
        root.AppendChild(info);

        template.VisualTree = root;
        return template;
    }

    void OnInlineGroupToggleClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (syncingBypassForm || savedGroups == null) return;
        if (sender is not CheckBox cb || cb.Tag is not int idx || idx < 0 || idx >= draftGroups.Count) return;

        bool nextEnabled = cb.IsChecked == true;
        draftGroups[idx] = draftGroups[idx] with { Enabled = nextEnabled };
        if (idx == editingIndex)
        {
            syncingBypassForm = true;
            try { groupOn.IsChecked = nextEnabled; }
            finally { syncingBypassForm = false; }
        }
        draft.Dirty = true;
        RefreshDraftListLabels();
        UpdateBypassDirtyUi();
    }

    static void ResetDropZoneStyle(Border zone)
    {
        zone.BorderBrush = (Brush)new BrushConverter().ConvertFromString("#D6D4CC")!;
        zone.Background = BrushOf("SurfaceMuted", "#F4F3EF");
    }

    Border BuildChipBox(TextBlock countText, Button clearBtn, WrapPanel chipsPanel, string hint, bool allowDrop)
    {
        ApplyStyle(clearBtn, "GhostButton");
        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(clearBtn, Dock.Right);
        top.Children.Add(clearBtn);
        top.Children.Add(countText);
        if (!string.IsNullOrWhiteSpace(hint))
        {
            top.Children.Add(new TextBlock
            {
                Text = "  ·  " + hint,
                FontSize = 11.5,
                Foreground = BrushOf("TextMuted", "#73726B"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
        }

        var content = new StackPanel();
        content.Children.Add(top);
        content.Children.Add(chipsPanel);

        return new Border
        {
            Background = BrushOf("SurfaceMuted", "#F4F3EF"),
            BorderBrush = (Brush)new BrushConverter().ConvertFromString("#D6D4CC")!,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 10, 12, 10),
            MinHeight = 112,
            AllowDrop = allowDrop,
            Child = content
        };
    }

    void BindSmartInputBox(TextBox box, BypassRuleKind kind)
    {
        box.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            SubmitRuleInput(kind, box);
        };
        DataObject.AddPastingHandler(box, (_, e) =>
        {
            if (e.DataObject.GetData(DataFormats.UnicodeText) is string pasted &&
                (pasted.Contains('\n') || pasted.Contains('\r')))
            {
                e.CancelCommand();
                string[] tokens = kind == BypassRuleKind.Apps
                    ? BypassInput.SplitProcessInputs(pasted)
                    : BypassInput.SplitSimpleInputs(pasted);
                AddBypassEntries(kind, tokens);
            }
        });
    }

    void SwitchRuleTab(BypassRuleKind kind, bool animate)
    {
        activeRuleTab = kind;
        ApplyStyle(tabBypassApps, kind == BypassRuleKind.Apps ? "SegmentedTabActive" : "SegmentedTabButton");
        ApplyStyle(tabBypassDomains, kind == BypassRuleKind.Domains ? "SegmentedTabActive" : "SegmentedTabButton");
        ApplyStyle(tabBypassIps, kind == BypassRuleKind.Ips ? "SegmentedTabActive" : "SegmentedTabButton");

        appsComposerPanel.Visibility = kind == BypassRuleKind.Apps ? Visibility.Visible : Visibility.Collapsed;
        domainsComposerPanel.Visibility = kind == BypassRuleKind.Domains ? Visibility.Visible : Visibility.Collapsed;
        ipsComposerPanel.Visibility = kind == BypassRuleKind.Ips ? Visibility.Visible : Visibility.Collapsed;

        if (animate)
        {
            UIElement target = kind switch
            {
                BypassRuleKind.Apps => appsComposerPanel,
                BypassRuleKind.Domains => domainsComposerPanel,
                _ => ipsComposerPanel
            };
            UiMotion.Reveal(target, offsetY: 4, durationMs: 130, immediate: fixture);
        }
    }

    void OpenRunningProcessPicker()
    {
        if (savedGroups == null) return;
        var dlg = new ProcessPickerDialog(owner, currentApps);
        if (dlg.ShowDialog() == true && dlg.SelectedProcesses.Length > 0)
        {
            AddPickedProcesses(dlg.SelectedProcesses);
        }
    }

    internal void AddPickedProcesses(IEnumerable<string> names)
        => AddBypassEntries(BypassRuleKind.Apps, names.ToArray());

    void BrowseExecutableFiles()
    {
        if (savedGroups == null) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择一个或多个程序文件 (.exe)",
            Filter = "程序或快捷方式|*.exe;*.lnk|所有文件|*.*",
            Multiselect = true,
            DereferenceLinks = true
        };
        if (dlg.ShowDialog(owner) == true && dlg.FileNames.Length > 0)
        {
            AddBypassEntries(BypassRuleKind.Apps, dlg.FileNames);
        }
    }

    internal bool AddRawProcessesForTest(string raw)
        => AddBypassEntries(BypassRuleKind.Apps, BypassInput.SplitProcessInputs(raw));

    internal bool AddRawDomainsForTest(string raw)
        => AddBypassEntries(BypassRuleKind.Domains, BypassInput.SplitSimpleInputs(raw));

    internal bool AddRawIpsForTest(string raw)
        => AddBypassEntries(BypassRuleKind.Ips, BypassInput.SplitSimpleInputs(raw));

    bool SubmitRuleInput(BypassRuleKind kind, TextBox box)
    {
        string raw = box.Text.Trim();
        if (raw.Length == 0) return true;
        string[] tokens = kind == BypassRuleKind.Apps
            ? BypassInput.SplitProcessInputs(raw)
            : BypassInput.SplitSimpleInputs(raw);
        if (tokens.Length == 0)
        {
            box.Clear();
            return true;
        }
        bool ok = AddBypassEntries(kind, tokens);
        if (ok) box.Clear();
        return ok;
    }

    bool AddBypassEntries(BypassRuleKind kind, string[] rawTokens)
    {
        if (savedGroups == null) return false;
        var target = kind switch
        {
            BypassRuleKind.Apps => currentApps,
            BypassRuleKind.Domains => currentDomains,
            _ => currentIps
        };
        int limit = kind switch
        {
            BypassRuleKind.Apps => MaxBypassApps,
            BypassRuleKind.Domains => MaxBypassDomains,
            _ => MaxBypassIps
        };
        StringComparer cmp = StringComparer.OrdinalIgnoreCase;

        int added = 0;
        int duplicates = 0;
        var errors = new List<string>();
        bool hitLimit = false;

        foreach (var raw in rawTokens)
        {
            string normalized, err;
            bool valid = kind switch
            {
                BypassRuleKind.Apps => BypassInput.TryNormalizeProcess(raw, out normalized, out err),
                BypassRuleKind.Domains => BypassInput.TryNormalizeDomain(raw, out normalized, out err),
                _ => BypassInput.TryNormalizeIp(raw, out normalized, out err)
            };
            if (!valid)
            {
                errors.Add(err);
                continue;
            }
            if (target.Contains(normalized, cmp))
            {
                duplicates++;
                continue;
            }
            if (target.Count >= limit)
            {
                hitLimit = true;
                continue;
            }
            target.Add(normalized);
            added++;
        }

        if (added > 0)
        {
            RenderAllRuleChips();
            OnBypassFieldEdited();
        }

        if (errors.Count > 0 || hitLimit)
        {
            var parts = new List<string>();
            if (added > 0) parts.Add($"已添加 {added} 项");
            if (duplicates > 0) parts.Add($"跳过重复 {duplicates} 项");
            if (hitLimit) parts.Add($"已达本类上限（{limit} 项）");
            parts.Add(errors.Count > 0 ? string.Join("；", errors.Take(2)) : "");
            ShowRuleFeedback(string.Join(" · ", parts.Where(s => s.Length > 0)),
                added > 0 ? "WarningText" : "DangerText",
                added > 0 ? "#8A5A00" : "#B42318");
            return false;
        }

        if (added > 0 && duplicates > 0)
        {
            ShowRuleFeedback($"已添加 {added} 项，跳过 {duplicates} 个重复项。", "WarningText", "#8A5A00");
        }
        else if (added > 0)
        {
            ShowRuleFeedback($"已添加 {added} 项。", "AccentText", "#18181B");
        }
        else if (duplicates > 0)
        {
            ShowRuleFeedback($"输入的 {duplicates} 项已在当前分组中，未重复添加。", "WarningText", "#8A5A00");
        }
        return true;
    }

    void RemoveRuleEntry(BypassRuleKind kind, string value)
    {
        var target = kind switch
        {
            BypassRuleKind.Apps => currentApps,
            BypassRuleKind.Domains => currentDomains,
            _ => currentIps
        };
        if (!target.Remove(value)) return;
        HideRuleFeedback();
        RenderAllRuleChips();
        OnBypassFieldEdited();
    }

    void ClearRuleBucket(BypassRuleKind kind)
    {
        var target = kind switch
        {
            BypassRuleKind.Apps => currentApps,
            BypassRuleKind.Domains => currentDomains,
            _ => currentIps
        };
        if (target.Count == 0) return;
        target.Clear();
        HideRuleFeedback();
        RenderAllRuleChips();
        OnBypassFieldEdited();
    }

    void ShowRuleFeedback(string text, string brushKey, string fallback)
    {
        ruleInputFeedback.Text = text;
        ruleInputFeedback.Foreground = BrushOf(brushKey, fallback);
        ruleInputFeedback.Visibility = Visibility.Visible;
    }

    void HideRuleFeedback()
    {
        ruleInputFeedback.Text = "";
        ruleInputFeedback.Visibility = Visibility.Collapsed;
    }

    void RenderAllRuleChips()
    {
        tabBypassApps.Content = $"软件程序 ({currentApps.Count})";
        tabBypassDomains.Content = $"网站域名 ({currentDomains.Count})";
        tabBypassIps.Content = $"IP / 网段 ({currentIps.Count})";

        RenderChipBucket(BypassRuleKind.Apps, currentApps, MaxBypassApps, appCountText, clearAppsBtn, appChipsPanel,
            "尚未添加程序。点击上方「选择正在运行的程序」可一次勾选多个，也可以直接拖入 .exe 文件。");
        RenderChipBucket(BypassRuleKind.Domains, currentDomains, MaxBypassDomains, domainCountText, clearDomainsBtn, domainChipsPanel,
            "尚未添加域名。输入 baidu.com 或 +.example.com 后按回车即可添加。");
        RenderChipBucket(BypassRuleKind.Ips, currentIps, MaxBypassIps, ipCountText, clearIpsBtn, ipChipsPanel,
            "尚未添加 IP 或网段。输入如 192.168.1.0/24 后按回车即可添加。");
    }

    void RenderChipBucket(BypassRuleKind kind, List<string> items, int max, TextBlock counter, Button clearBtn, WrapPanel panel, string emptyText)
    {
        string label = kind switch { BypassRuleKind.Apps => "已添加的程序", BypassRuleKind.Domains => "已添加的域名", _ => "已添加的 IP / 网段" };
        counter.Text = $"{label} ({items.Count} / {max})";
        clearBtn.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        panel.Children.Clear();

        if (items.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = emptyText,
                FontSize = 12.5,
                Foreground = BrushOf("TextMuted", "#73726B"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 4)
            });
            return;
        }

        foreach (var value in items)
        {
            var captured = value;
            var chipContent = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            chipContent.Children.Add(new TextBlock
            {
                Text = captured,
                FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
                FontSize = 12.5,
                Foreground = BrushOf("AccentText", "#18181B"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 5, 0)
            });
            var remove = new Button { Content = "×", ToolTip = $"移除 {captured}" };
            ApplyStyle(remove, "ChipRemoveButton");
            AutomationProperties.SetName(remove, "移除 " + captured);
            remove.Click += (_, _) => RemoveRuleEntry(kind, captured);
            chipContent.Children.Add(remove);

            var chip = new Border
            {
                Background = BrushOf("ChipBg", "#F3F2EE"),
                BorderBrush = BrushOf("ChipBorder", "#DAD8D0"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(8, 3, 4, 3),
                Margin = new Thickness(0, 0, 7, 7),
                Child = chipContent
            };
            panel.Children.Add(chip);
        }
    }

    bool FlushPendingRuleInputs(bool reportError)
    {
        (BypassRuleKind Kind, TextBox Box)[] pairs =
        [
            (BypassRuleKind.Apps, appInputBox),
            (BypassRuleKind.Domains, domainInputBox),
            (BypassRuleKind.Ips, ipInputBox)
        ];
        foreach (var (kind, box) in pairs)
        {
            if (string.IsNullOrWhiteSpace(box.Text)) continue;
            if (!SubmitRuleInput(kind, box))
            {
                if (reportError) SwitchRuleTab(kind, animate: true);
                return false;
            }
        }
        return true;
    }

    void OnBypassGroupSelectionChanged()
    {
        if (syncingBypassForm) return;
        int targetIndex = groupList.SelectedIndex;
        if (targetIndex == lastSelectedGroupIndex) return;
        if (!FlushPendingRuleInputs(reportError: false))
        {
            // Keep edits safely inside current group only if invalid; notify user gently
            ShowRuleFeedback("当前输入框有未添加的无效条目，切换分组时已跳过。", "WarningText", "#8A5A00");
            appInputBox.Clear();
            domainInputBox.Clear();
            ipInputBox.Clear();
        }
        ShowSelectedGroup(isNew: targetIndex < 0, animate: true);
    }

    static string FormatGroupMeta(PrivateGroup g)
    {
        var parts = new List<string>(3);
        int apps = g.Processes.Count(s => !string.IsNullOrWhiteSpace(s));
        int domains = g.Domains.Count(s => !string.IsNullOrWhiteSpace(s));
        int ips = g.Ips.Count(s => !string.IsNullOrWhiteSpace(s));
        if (apps > 0) parts.Add($"{apps} 个程序");
        if (domains > 0) parts.Add($"{domains} 个网站");
        if (ips > 0) parts.Add($"{ips} 个 IP");
        return parts.Count == 0 ? "尚未添加规则" : string.Join(" · ", parts);
    }

    void RefreshPendingCleanupFlag()
    {
        try { hasPendingCleanup = File.Exists(Path.Combine(data.Root, "direct-cleanup.json")); }
        catch { hasPendingCleanup = false; }
    }

    void UpdateBypassDirtyUi()
    {
        bypassDirtyBanner.Visibility = bypassDirty ? Visibility.Visible : Visibility.Collapsed;
        saveGroupsBtn.Content = bypassDirty ? "保存并应用全部变更 *" : "保存并应用全部变更";
        saveGroupsBtn.IsEnabled = !busy && savedGroups != null && bypassDirty && !draft.Conflict;
        disableAllBypassBtn.IsEnabled = !busy && savedGroups != null && draftGroups.Any(g => g.Enabled);
        retryCleanupBtn.Visibility = hasPendingCleanup ? Visibility.Visible : Visibility.Collapsed;

        int totalRules = draftGroups.Sum(g =>
            g.Processes.Count(s => !string.IsNullOrWhiteSpace(s)) +
            g.Domains.Count(s => !string.IsNullOrWhiteSpace(s)) +
            g.Ips.Count(s => !string.IsNullOrWhiteSpace(s)));
        bypassSummaryText.Text = $"共 {draftGroups.Count} 组 · 已启用 {draftGroups.Count(g => g.Enabled)} 组 · {totalRules} 条规则";
    }

    void RefreshDraftListLabels()
    {
        bool prev = syncingBypassForm;
        syncingBypassForm = true;
        try
        {
            bypassGroupItems.Clear();
            for (int i = 0; i < draftGroups.Count; i++)
            {
                var g = draftGroups[i];
                string displayName = string.IsNullOrWhiteSpace(g.Name) ? "（未命名分组）" : g.Name;
                bypassGroupItems.Add(new BypassGroupItem(i, displayName, FormatGroupMeta(g), g.Enabled));
            }
            groupList.SelectedIndex = editingIndex >= 0 && editingIndex < draftGroups.Count ? editingIndex : -1;
            lastSelectedGroupIndex = groupList.SelectedIndex;
        }
        finally { syncingBypassForm = prev; }
    }

    void LoadGroups(string? selectedId = null, bool replace = false)
    {
        RefreshPendingCleanupFlag();
        BypassView disk;
        try { disk = bypass.Load(); }
        catch
        {
            groupsLoaded = false;
            draft.ReadFailed();
            UpdateBypassDirtyUi();
            groupNotice.Foreground = BrushOf("DangerText", "#B42318");
            groupNotice.Text = "无法读取直连分组，已保留原文件和草稿。请检查文件权限后重试。";
            return;
        }
        groupsLoaded = true;
        if (!draft.Accept(disk, bypassDirty, replace))
        {
            UpdateBypassDirtyUi();
            groupNotice.Foreground = BrushOf("WarningText", "#8A5A00");
            groupNotice.Text = draft.Conflict
                ? "磁盘中的分组已变化，草稿已保留。请先核对并复制要保留的内容，再点「放弃改动」载入最新分组。"
                : "已保留未保存的改动。";
            return;
        }
        HideRuleFeedback();
        goSyncAfterBypassBtn.Visibility = Visibility.Collapsed;
        editingIndex = selectedId == null ? (draftGroups.Count > 0 ? 0 : -1) : draftGroups.FindIndex(g => g.Id == selectedId);
        RefreshDraftListLabels();
        ShowSelectedGroup(isNew: draftGroups.Count == 0, animate: false);
        UpdateBypassDirtyUi();
        groupNotice.Foreground = BrushOf("TextMuted", "#73726B");
        groupNotice.Text = $"已保存 {disk.Groups.Length} / 30 组，启用 {disk.Groups.Count(g => g.Enabled)} 组。支持一次编辑多个分组后统一保存。";
    }

    PrivateGroup? SelectedGroup()
        => editingIndex >= 0 && editingIndex < draftGroups.Count ? draftGroups[editingIndex] : null;

    void ShowSelectedGroup(bool isNew = false, bool animate = false)
    {
        syncingBypassForm = true;
        try
        {
            editingIndex = isNew ? -1 : groupList.SelectedIndex;
            lastSelectedGroupIndex = editingIndex;
            var item = SelectedGroup();
            removeGroupBtn.IsEnabled = item != null;
            groupTitle.Text = item?.Name ?? "";
            groupNote.Text = item?.Note ?? "";
            groupOn.IsChecked = item?.Enabled ?? isNew;

            currentApps.Clear();
            currentDomains.Clear();
            currentIps.Clear();
            if (item != null)
            {
                currentApps.AddRange(item.Processes.Where(s => !string.IsNullOrWhiteSpace(s)));
                currentDomains.AddRange(item.Domains.Where(s => !string.IsNullOrWhiteSpace(s)));
                currentIps.AddRange(item.Ips.Where(s => !string.IsNullOrWhiteSpace(s)));
            }
            appInputBox.Clear();
            domainInputBox.Clear();
            ipInputBox.Clear();
            HideRuleFeedback();
            RenderAllRuleChips();
        }
        finally { syncingBypassForm = false; }

        if (animate) UiMotion.Reveal(bypassEditorHost, offsetY: 5, durationMs: 140, immediate: fixture);
    }

    void CreateNewDraftGroup()
    {
        if (savedGroups == null) return;
        syncingBypassForm = true;
        try { groupList.SelectedIndex = -1; }
        finally { syncingBypassForm = false; }
        ShowSelectedGroup(isNew: true, animate: true);
        SwitchRuleTab(BypassRuleKind.Apps, animate: false);
        groupTitle.Focus();
    }

    void OnBypassFieldEdited()
    {
        if (syncingBypassForm || savedGroups == null) return;
        if (editingIndex < 0)
        {
            if (draftGroups.Count >= 30)
            {
                groupNotice.Foreground = BrushOf("DangerText", "#B42318");
                groupNotice.Text = "最多支持 30 个临时直连分组。";
                return;
            }
            string id = "custom-" + Guid.NewGuid().ToString("N")[..10];
            var created = new PrivateGroup(id, groupTitle.Text, groupOn.IsChecked == true,
                currentIps.ToArray(), currentDomains.ToArray(), currentApps.ToArray(), groupNote.Text);
            draftGroups.Add(created);
            editingIndex = draftGroups.Count - 1;
            removeGroupBtn.IsEnabled = true;
            RefreshDraftListLabels();
        }
        else if (editingIndex < draftGroups.Count)
        {
            var old = draftGroups[editingIndex];
            var updated = new PrivateGroup(old.Id, groupTitle.Text, groupOn.IsChecked == true,
                currentIps.ToArray(), currentDomains.ToArray(), currentApps.ToArray(), groupNote.Text);
            draftGroups[editingIndex] = updated;
            RefreshDraftListLabels();
        }
        draft.Dirty = true;
        UpdateBypassDirtyUi();
    }

    void DisableAllDraftGroups()
    {
        if (fixture || busy || savedGroups == null || draftGroups.Count == 0) return;
        for (int i = 0; i < draftGroups.Count; i++) draftGroups[i] = draftGroups[i] with { Enabled = false };
        draft.Dirty = true;
        RefreshDraftListLabels();
        ShowSelectedGroup(isNew: editingIndex < 0, animate: false);
        UpdateBypassDirtyUi();
        groupNotice.Foreground = BrushOf("WarningText", "#8A5A00");
        groupNotice.Text = "已将全部分组设为关闭，点击「保存并应用全部变更」后生效。";
    }

    void RemoveSelectedDraftGroup()
    {
        if (fixture || busy || savedGroups == null || editingIndex < 0 || editingIndex >= draftGroups.Count) return;
        string removedName = draftGroups[editingIndex].Name;
        draftGroups.RemoveAt(editingIndex);
        editingIndex = draftGroups.Count > 0 ? Math.Min(editingIndex, draftGroups.Count - 1) : -1;
        draft.Dirty = true;
        RefreshDraftListLabels();
        ShowSelectedGroup(isNew: editingIndex < 0, animate: true);
        UpdateBypassDirtyUi();
        groupNotice.Foreground = BrushOf("WarningText", "#8A5A00");
        groupNotice.Text = $"已从草稿中移除「{removedName}」，点击「保存并应用全部变更」后生效。";
    }

    bool HasGistBindingFile()
    {
        try { return Directory.EnumerateFiles(data.Root, "binding-*.json").Any(); }
        catch { return false; }
    }

    async Task CommitGroupsAsync()
    {
        if (fixture || busy || savedGroups == null || draft.Conflict) return;
        if (!FlushPendingRuleInputs(reportError: true))
        {
            groupNotice.Foreground = BrushOf("DangerText", "#B42318");
            groupNotice.Text = "输入框中还有未添加且格式有误的内容，请修正或清空后再保存。";
            return;
        }
        if (draftGroups.Count > 30)
        {
            groupNotice.Foreground = BrushOf("DangerText", "#B42318");
            groupNotice.Text = "最多支持 30 个临时直连分组，请先删除多余分组。";
            return;
        }
        var normalized = new List<PrivateGroup>(draftGroups.Count);
        for (int idx = 0; idx < draftGroups.Count; idx++)
        {
            try { normalized.Add(draftGroups[idx].Normalize()); }
            catch (Exception ex) when (ex is InvalidDataException or FormatException or OverflowException)
            {
                editingIndex = idx;
                RefreshDraftListLabels();
                ShowSelectedGroup(animate: false);
                groupNotice.Foreground = BrushOf("DangerText", "#B42318");
                groupNotice.Text = $"第 {idx + 1} 个分组无法保存：" + (string.IsNullOrWhiteSpace(ex.Message) ? "请检查名称、格式或保护域名。" : ex.Message);
                if (string.IsNullOrWhiteSpace(groupTitle.Text)) groupTitle.Focus();
                return;
            }
        }

        // Pre-validate combined rules (Networks.Temporary via public PrivateSync.DumpPlain) before confirmation / UAC
        try { _ = PrivateSync.DumpPlain(normalized.ToArray()); }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or OverflowException)
        {
            groupNotice.Foreground = BrushOf("DangerText", "#B42318");
            groupNotice.Text = "组合规则校验未通过：" + (string.IsNullOrWhiteSpace(ex.Message) ? "请检查分组总数、规则数量上限、名称长度或保护范围。" : ex.Message);
            return;
        }

        string? keepId = SelectedGroup()?.Id;
        if (!ConfirmDialog($"保存并应用全部 {normalized.Count} 个直连分组（启用 {normalized.Count(g => g.Enabled)} 个）？受影响的连接可能短暂中断。")) return;

        SetBusy(true, showDock: false);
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
                if (code is not (0 or 14)) { groupNotice.Foreground = BrushOf("DangerText", "#B42318"); groupNotice.Text = LiveActions.Result(code); return; }
            }
            else
            {
                await Task.Run(() => bypass.Save(revision, normalized));
            }
            InvalidateSync();
            LoadGroups(keepId, replace: true);
            if (draft.Conflict) return;
            if (code == 14)
            {
                hasPendingCleanup = true;
                groupNotice.Foreground = BrushOf("WarningText", "#8A5A00");
                groupNotice.Text = LiveActions.Result(14) + " 可点击「重试清理连接与刷新 DNS」。";
                retryCleanupBtn.Visibility = Visibility.Visible;
            }
            else if (HasGistBindingFile())
            {
                goSyncAfterBypassBtn.Visibility = Visibility.Visible;
                groupNotice.Foreground = BrushOf("AccentText", "#18181B");
                groupNotice.Text = $"已保存 {normalized.Count} 组（启用 {normalized.Count(g => g.Enabled)} 组）。如需同步到其他设备，可点击「去多设备同步」。";
            }
        }
        catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            groupNotice.Text = "已取消保存，草稿已保留。";
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or OverflowException)
        {
            groupNotice.Foreground = BrushOf("DangerText", "#B42318");
            groupNotice.Text = "保存失败，请检查名称、格式、数量与保护范围；如列表已变化请先刷新。";
        }
        catch { groupNotice.Foreground = BrushOf("DangerText", "#B42318"); groupNotice.Text = "无法保存，请检查分组格式、权限及文件占用后重试。"; }
        finally { SetBusy(false, showDock: false); }
    }

    async Task RetryBypassCleanupAsync()
    {
        if (fixture || busy) return;
        SetBusy(true, showDock: false);
        try
        {
            string revision = await Task.Run(() => bypass.Load().Revision);
            var req = new HostMessage(HostMode.BypassCleanup, Identity.Current(), SourceRevision: revision);
            var (_, code) = await Task.Run(() => Broker.Send(req, default));
            if (code == 0)
            {
                hasPendingCleanup = false;
                groupNotice.Foreground = BrushOf("AccentText", "#18181B");
                groupNotice.Text = "已完成残留连接清理与 DNS 刷新。";
                retryCleanupBtn.Visibility = Visibility.Collapsed;
            }
            else if (code == 3)
            {
                groupNotice.Text = "已取消重试清理。";
            }
            else
            {
                RefreshPendingCleanupFlag();
                groupNotice.Foreground = BrushOf("WarningText", "#8A5A00");
                groupNotice.Text = LiveActions.Result(code);
            }
        }
        catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            groupNotice.Text = "已取消重试清理。";
        }
        catch
        {
            groupNotice.Foreground = BrushOf("DangerText", "#B42318");
            groupNotice.Text = "重试清理未完成，请稍后重试或查看日志。";
        }
        finally { SetBusy(false, showDock: false); }
    }
}
