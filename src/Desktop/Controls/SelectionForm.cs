using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Integration;

namespace NetworkManager;

internal sealed partial class SelectionForm : StackPanel
{
    readonly ComboBox mode = new() { ItemsSource = new[] { "单节点", "双节点", "自动前置组与固定出口", "前置节点与静态出口", "自动前置组与静态出口", "独立静态出口", "从 Secret Gist 导入", "重新应用已保存配置" } };
    readonly Border modeBarWrap = new() { HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 6), Visibility = Visibility.Collapsed };
    readonly WrapPanel modeBar = new();
    readonly Button tabSingle = new() { Content = "选订阅节点（推荐）", Margin = new Thickness(0, 0, 4, 0) };
    readonly Button tabImport = new() { Content = "导入配置", Margin = new Thickness(0, 0, 4, 0) };
    readonly Button tabAdvanced = new() { Content = "链式 / 静态 IP", Margin = new Thickness(0, 0, 4, 0) };
    readonly Button tabSaved = new() { Content = "已保存配置", Visibility = Visibility.Collapsed };
    readonly StackPanel advancedModeBar = new() { Visibility = Visibility.Collapsed };
    readonly ComboBox advExitKind = new() { ItemsSource = new[] { "订阅里的固定节点", "自备静态 IP（SOCKS5 / HTTP）" } };
    sealed record FrontOption(string Name, bool Automatic, string Display);
    readonly ComboBox advFrontKind = new();
    FrameworkElement? advFrontRow;
    readonly ComboBox frontUnified = new() { DisplayMemberPath = nameof(FrontOption.Display) };
    readonly TextBlock singleSubNote = new()
    {
        FontSize = 12.5,
        Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x52, 0x52, 0x4C)),
        Margin = new Thickness(0, 8, 0, 2),
        Visibility = Visibility.Collapsed
    };
    int lastAdvancedMode = 1;
    bool syncingMode;
    readonly ComboBox previousChoice = new() { DisplayMemberPath = nameof(SavedSelection.Label) };
    readonly Button refetch = new() { Content = "从已保存的 Gist 重新读取" };
    string? replacement;
    readonly ComboBox frontSource = Sources(), exitSource = Sources(), front = new();
    readonly ListBox exit = new() { MaxHeight = 136, SelectionMode = SelectionMode.Single };
    readonly TextBox name = new(), search = new(), endpoint = new(), region = new() { MaxLength = 2 };
    readonly ComboBox regionPicker = new() { Width = 190, Margin = new Thickness(0, 0, 8, 0), Visibility = Visibility.Collapsed };
    readonly CheckBox legacyCryptoToggle = new() { Content = "旧版密码加密 Gist（需要填写密码）", Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };
    static readonly (string Code, string Label)[] RegionPresets =
    [
        ("JP", "日本 JP"), ("SG", "新加坡 SG"), ("US", "美国 US"), ("HK", "中国香港 HK"),
        ("TW", "中国台湾 TW"), ("KR", "韩国 KR"), ("GB", "英国 GB"), ("DE", "德国 DE"),
        ("FR", "法国 FR"), ("NL", "荷兰 NL"), ("CA", "加拿大 CA"), ("AU", "澳大利亚 AU"),
        ("IN", "印度 IN"), ("TR", "土耳其 TR"), ("", "其他地区（手动输入代码）")
    ];
    bool syncingRegion;
    bool simplifiedUi;
    internal bool SimplifiedUi
    {
        get => simplifiedUi;
        set
        {
            if (simplifiedUi == value) return;
            simplifiedUi = value;
            exit.MaxHeight = value ? 216 : 136;
            Switch();
        }
    }
    readonly TextBlock count = new(), endpointNote = new() { TextWrapping = TextWrapping.Wrap };
    readonly PasswordBox account = new(), password = new();
    readonly Dictionary<FrameworkElement, FrameworkElement> rows = new();
    readonly Dictionary<int, (string? First, string? Front, string? Last, string? Exit, string Name, string Region, string Search, string Id)> drafts = new();
    readonly Dictionary<int, FrontOption?> unifiedFrontDrafts = new();
    Subscription[] sources = [];
    int previous = -1;
    readonly TextBox uid = new();
    bool changing;
    public event Action? Changed;
    static ComboBox Sources() => new() { DisplayMemberPath = nameof(Subscription.Name), SelectedValuePath = nameof(Subscription.Id) };
    Subscription? ResolveSubscription(ComboBox source)
        => source.SelectedItem as Subscription ??
           (source.SelectedValue is string sid ? sources.FirstOrDefault(s => s.Id == sid) : null);
    string[] Nodes(ComboBox source, bool group = false)
    {
        if (ResolveSubscription(source) is not Subscription sub || sub.Profile[group ? "proxy-groups" : "proxies"] is not System.Text.Json.Nodes.JsonArray rows) return [];
        var raw = rows.Select(n => n?["name"]?.GetValue<string>()).OfType<string>().Where(n => !string.IsNullOrWhiteSpace(n)).ToArray();
        return group ? raw : Topology.SelectableNodes(raw);
    }
    void PopulateFrontUnified(FrontOption? prefer = null)
    {
        var keep = prefer ?? frontUnified.SelectedItem as FrontOption;
        var list = new List<FrontOption>();
        var sub = ResolveSubscription(frontSource);
        if (sub != null)
        {
            if (sub.Profile["proxy-groups"] is System.Text.Json.Nodes.JsonArray groups)
            {
                foreach (var node in groups)
                {
                    string? gName = node?["name"]?.GetValue<string>();
                    string? gType = node?["type"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(gName) &&
                        (string.Equals(gType, "url-test", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(gType, "fallback", StringComparison.OrdinalIgnoreCase)))
                    {
                        list.Add(new FrontOption(gName, true, $"⚡ 自动组 · {gName}"));
                    }
                }
            }
            if (sub.Profile["proxies"] is System.Text.Json.Nodes.JsonArray proxies)
            {
                var names = Topology.SelectableNodes(proxies.Select(n => n?["name"]?.GetValue<string>()).OfType<string>());
                foreach (var pName in names)
                    list.Add(new FrontOption(pName, false, pName));
            }
        }
        frontUnified.ItemsSource = list;
        if (keep != null)
            frontUnified.SelectedItem = list.FirstOrDefault(x => x.Name == keep.Name && x.Automatic == keep.Automatic)
                ?? list.FirstOrDefault(x => string.Equals(x.Display, keep.Display, StringComparison.Ordinal));
    }
    public SelectionForm()
    {
        void Field(string label, FrameworkElement control)
        {
            AutomationProperties.SetName(control, label);
            var line = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
            line.Children.Add(new TextBlock { Text = label, Width = 172, Margin = new Thickness(0, 0, 12, 0), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3E, 0x3E, 0x39)), FontSize = 13.5 });
            if (ReferenceEquals(control, region))
            {
                DockPanel.SetDock(regionPicker, Dock.Left);
                line.Children.Add(regionPicker);
            }
            line.Children.Add(control);
            rows.Add(control, line);
            Children.Add(line);
        }
        AutomationProperties.SetName(regionPicker, "出口地区预设");
        regionPicker.ItemsSource = RegionPresets.Select(p => p.Label).ToArray();
        regionPicker.SelectionChanged += (_, _) =>
        {
            if (syncingRegion || regionPicker.SelectedIndex < 0) return;
            syncingRegion = true;
            try
            {
                string code = RegionPresets[regionPicker.SelectedIndex].Code;
                if (code.Length == 2) region.Text = code;
                else region.Focus();
            }
            finally { syncingRegion = false; }
        };
        search.Tag = "输入关键词筛选节点，如 日本 / 新加坡 / 美国";
        gist.Tag = "粘贴 Gist 链接（如 https://gist.github.com/...）";
        endpoint.Tag = "例如 1.2.3.4:1080 或 https://1.2.3.4:8443";
        region.Tag = "两位代码，如 JP / SG / US";
        modeBar.Children.Add(tabSingle);
        modeBar.Children.Add(tabImport);
        modeBar.Children.Add(tabAdvanced);
        modeBar.Children.Add(tabSaved);
        if (Application.Current?.TryFindResource("SegmentedContainer") is Style segStyle) modeBarWrap.Style = segStyle;
        modeBarWrap.Child = modeBar;
        tabSingle.Click += (_, _) => mode.SelectedIndex = 0;
        tabImport.Click += (_, _) => mode.SelectedIndex = 6;
        tabAdvanced.Click += (_, _) => mode.SelectedIndex = lastAdvancedMode is >= 1 and <= 5 ? lastAdvancedMode : 1;
        tabSaved.Click += (_, _) => { if (previousChoice.Items.Count > 0) mode.SelectedIndex = 7; };
        Children.Add(modeBarWrap);

        FrameworkElement AdvRow(string label, FrameworkElement control)
        {
            AutomationProperties.SetName(control, label);
            var line = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
            line.Children.Add(new TextBlock { Text = label, Width = 172, Margin = new Thickness(0, 0, 12, 0), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3E, 0x3E, 0x39)), FontSize = 13.5 });
            line.Children.Add(control);
            advancedModeBar.Children.Add(line);
            return line;
        }
        AdvRow("出口类型", advExitKind);
        advFrontRow = AdvRow("中转前置", advFrontKind);
        advExitKind.SelectionChanged += (_, _) =>
        {
            if (syncingMode) return;
            syncingMode = true;
            try
            {
                bool isStatic = advExitKind.SelectedIndex == 1;
                if (advFrontRow != null) advFrontRow.Visibility = isStatic ? Visibility.Visible : Visibility.Collapsed;
                if (isStatic)
                {
                    advFrontKind.ItemsSource = new[] { "通过订阅节点或自动组中转（推荐）", "不中转（直连静态 IP）" };
                    advFrontKind.SelectedIndex = 0;
                    mode.SelectedIndex = 3;
                }
                else
                {
                    mode.SelectedIndex = 1;
                }
            }
            finally { syncingMode = false; }
        };
        advFrontKind.SelectionChanged += (_, _) =>
        {
            if (syncingMode || advFrontKind.SelectedIndex < 0 || advExitKind.SelectedIndex != 1) return;
            int target = advFrontKind.SelectedIndex == 1 ? 5 : 3;
            syncingMode = true;
            try { mode.SelectedIndex = target; }
            finally { syncingMode = false; }
        };
        Children.Add(advancedModeBar);

        Field("连接方式", mode);
        Field("已保存配置", previousChoice);
        Field("重新导入", refetch);
        previousChoice.SelectionChanged += (_, _) =>
        {
            var selected = previousChoice.SelectedItem as SavedSelection;
            refetch.IsEnabled = selected?.Source != null;
            if (mode.SelectedIndex == 7) region.Text = selected?.Value.Region ?? Regions.Infer(selected?.Value.Exit?.Node) ?? "";
            Notify();
        };
        refetch.Click += async (_, _) => await Refetch();
        InitImportBar();
        Field("Secret Gist 链接", gist);
        Children.Add(legacyCryptoToggle);
        Field("私人分组密码（可选）", privateKey);
        Field("分组开关", switches);
        legacyCryptoToggle.Click += (_, _) =>
        {
            bool show = SimplifiedUi && mode.SelectedIndex == 6 && legacyCryptoToggle.IsChecked == true;
            rows[privateKey].Visibility = rows[switches].Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (!show) { privateKey.Clear(); switches.IsChecked = false; }
        };
        Field("导入", fetch);
        Field("校验结果", importNote);
        gist.TextChanged += (_, _) => DiscardImport();
        privateKey.PasswordChanged += (_, _) => DiscardImport();
        switches.Click += (_, _) => DiscardImport();
        fetch.Click += async (_, _) => await Fetch();
        Field("托管配置 UID", uid);
        Field("配置名称", name);
        Children.Add(singleSubNote);
        Field("前置订阅", frontSource);
        Field("前置（第一跳）节点", front);
        Field("第一跳节点 / 自动组", frontUnified);
        Field("出口订阅", exitSource);
        Field("搜索节点", search);
        Field("", count);
        Field("选择精确节点", exit);
        Field("公网静态 IPv4 和端口", endpoint);
        Field("静态账号（可选）", account);
        Field("静态密码（可选）", password);
        Field("静态代理校验", endpointNote);
        Field("出口地区代码", region);
        DataObject.AddPastingHandler(endpoint, (_, args) =>
        {
            if (args.DataObject.GetData(DataFormats.UnicodeText) is string text && PasteAddress(text))
                args.CancelCommand();
        });
        mode.SelectionChanged += (_, _) => Switch();
        frontSource.SelectionChanged += (_, _) =>
        {
            front.ItemsSource = Nodes(frontSource, mode.SelectedIndex is 2 or 4);
            PopulateFrontUnified();
            Notify();
        };
        exitSource.SelectionChanged += (_, _) => { search.Clear(); Filter(false); };
        search.TextChanged += (_, _) => Filter(true);
        exit.SelectionChanged += (_, _) => Hint();
        exit.PreviewKeyDown += (_, e) => { if (Keyboard.Modifiers == ModifierKeys.None && Move(e.Key)) e.Handled = true; };
        KeyboardNavigation.SetTabNavigation(exit, KeyboardNavigationMode.Once);
        foreach (var field in new[] { uid, name, endpoint, region }) field.TextChanged += (_, _) =>
        {
            if (ReferenceEquals(field, region) && !syncingRegion)
            {
                syncingRegion = true;
                try
                {
                    string code = region.Text.Trim().ToUpperInvariant();
                    int idx = Array.FindIndex(RegionPresets, p => p.Code == code && code.Length == 2);
                    regionPicker.SelectedIndex = idx >= 0 ? idx : RegionPresets.Length - 1;
                }
                finally { syncingRegion = false; }
            }
            Notify();
        };
        foreach (var field in new[] { account, password }) field.PasswordChanged += (_, _) => Notify();
        front.SelectionChanged += (_, _) => Notify();
        frontUnified.SelectionChanged += (_, _) => Notify();
        mode.SelectedIndex = 0;
    }
    bool PasteAddress(string text)
    {
        if (mode.SelectedIndex is < 3 or > 5) return false;
        if (text.Contains('@') || text.Count(c => c == ':') > (text.Contains("://") ? 2 : 1))
        {
            endpoint.Clear();
            endpointNote.Text = "请只粘贴 IP 和端口，账号和密码请分开填写";
            return true;
        }
        if (!text.Contains(':')) return false;
        endpoint.Text = text.Trim();
        endpoint.CaretIndex = endpoint.Text.Length;
        return true;
    }
    void Notify()
    {
        if (changing) return;
        endpointNote.Text = "";
        if (mode.SelectedIndex is >= 3 and <= 5)
        {
            try { _ = Endpoint.Parse(endpoint.Text, "socks5", account.Password, password.Password); }
            catch (InvalidDataException error) { endpointNote.Text = error.Message; }
        }
        Changed?.Invoke();
    }
    void Filter(bool keep)
    {
        var before = keep ? exit.SelectedItem : null;
        var nodes = Nodes(exitSource);
        exit.ItemsSource = nodes.Where(n => n.Contains(search.Text, StringComparison.OrdinalIgnoreCase)).ToArray();
        exit.SelectedItem = before;
        count.Text = $"{exit.Items.Count} / {nodes.Length} 个节点";
        if (exit.SelectedItem == null) Hint();
    }
    bool Move(Key key)
    {
        int n = exit.Items.Count;
        if (n == 0) return false;
        int next = key switch
        {
            Key.Home => 0,
            Key.End => n - 1,
            Key.Down or Key.Right => (exit.SelectedIndex + 1) % n,
            Key.Up or Key.Left => exit.SelectedIndex < 0 ? n - 1 : (exit.SelectedIndex + n - 1) % n,
            _ => -1
        };
        if (next < 0) return false;
        exit.SelectedIndex = next;
        exit.ScrollIntoView(exit.SelectedItem);
        exit.UpdateLayout();
        (exit.ItemContainerGenerator.ContainerFromIndex(next) as ListBoxItem)?.Focus();
        return true;
    }
    void Hint()
    {
        if (mode.SelectedIndex >= 3) return;
        rows[region].Visibility = exit.SelectedItem == null ? Visibility.Collapsed : Visibility.Visible;
        region.Text = Regions.Infer(exit.SelectedItem as string) ?? "";
        Notify();
    }
    public void Load(Subscription[] values, SavedSelection[]? known = null)
    {
        var prior = previousChoice.SelectedItem as SavedSelection;
        var source = exitSource.SelectedValue as string;
        var node = exit.SelectedItem as string;
        string area = region.Text;
        string filter = search.Text;
        var entry = frontSource.SelectedValue as string;
        var hop = front.SelectedItem as string;
        var hopUnified = frontUnified.SelectedItem as FrontOption;
        changing = true;
        sources = values;
        frontSource.ItemsSource = exitSource.ItemsSource = values;
        previousChoice.ItemsSource = known ?? [];
        if (!simplifiedUi)
        {
            if (known is { Length: > 0 } && mode.SelectedIndex == 0 && node == null) mode.SelectedIndex = -1;
            else if (mode.SelectedIndex == -1 && known is not { Length: > 0 }) mode.SelectedIndex = 0;
        }
        else
        {
            if (mode.SelectedIndex < 0 || (mode.SelectedIndex == 7 && known is not { Length: > 0 })) mode.SelectedIndex = 0;
        }
        Reset();
        if (mode.SelectedIndex is >= 0 and <= 2 && source != null)
        {
            changing = true;
            exitSource.SelectedValue = values.Count(s => s.Id == source) == 1 ? source : null;
            search.Text = filter;
            if (node != null && Nodes(exitSource).Count(n => n == node) == 1)
            {
                exit.SelectedItem = node;
                if (exit.SelectedItem != null) region.Text = area;
            }
            if (mode.SelectedIndex != 0 && entry != null)
            {
                frontSource.SelectedValue = values.Count(s => s.Id == entry) == 1 ? entry : null;
                if (Nodes(frontSource, mode.SelectedIndex == 2).Count(n => n == hop) == 1) front.SelectedItem = hop;
            }
            changing = false;
            Notify();
        }
        if (simplifiedUi && mode.SelectedIndex is >= 1 and <= 4 && entry != null && hopUnified != null)
        {
            changing = true;
            frontSource.SelectedValue = values.Count(s => s.Id == entry) == 1 ? entry : null;
            if (frontSource.SelectedValue is string fsid)
                frontSource.SelectedItem = values.FirstOrDefault(s => s.Id == fsid);
            PopulateFrontUnified(hopUnified);
            changing = false;
            Notify();
        }
        if (mode.SelectedIndex == 7 && prior != null && !previousChoice.Items.OfType<SavedSelection>().Any(p => p.Id == prior.Id))
            importNote.Text = prior.Value.Imported != null ? "原导入配置已不存在，请重新选择。" : prior.Value.Static != null ? "原静态代理已不存在，请重新选择。" : "原配置已不存在，请重新选择。";
    }
    public void Reset()
    {
        drafts.Clear();
        unifiedFrontDrafts.Clear();
        previous = -1;
        Switch();
    }
    void Switch()
    {
        changing = true;
        int i = mode.SelectedIndex;
        var prevFrontSub = frontSource.SelectedValue as string;
        var prevExitSub = exitSource.SelectedValue as string;
        var prevFrontOpt = frontUnified.SelectedItem as FrontOption;
        if (previous is >= 0 and <= 2)
            drafts[previous] = (frontSource.SelectedValue as string, front.SelectedItem as string, exitSource.SelectedValue as string, exit.SelectedItem as string, name.Text, region.Text, search.Text, uid.Text);
        if (simplifiedUi && previous is >= 1 and <= 4)
            unifiedFrontDrafts[previous] = prevFrontOpt;
        previous = i;
        previousChoice.SelectedIndex = -1;
        refetch.IsEnabled = false;
        replacement = null;
        uid.IsReadOnly = name.IsReadOnly = gist.IsReadOnly = false;
        DiscardImport();
        gist.Clear(); privateKey.Clear(); switches.IsChecked = false;
        bool entry = i is >= 1 and <= 4;
        bool saved = drafts.TryGetValue(i, out var draft);
        account.Clear(); password.Clear(); endpoint.Clear(); region.Clear(); search.Clear();
        uid.Text = saved ? draft.Id : "ManagedChain" + Guid.NewGuid().ToString("N")[..12];
        string prefix = i < 3 ? "双节点" : "静态出口";
        int number = 1;
        while (sources.Any(s => s.Name == $"{prefix} {number}")) number++;
        name.Text = saved ? draft.Name : $"{prefix} {number}";
        regionPicker.Visibility = simplifiedUi ? Visibility.Visible : Visibility.Collapsed;
        legacyCryptoToggle.Visibility = simplifiedUi && i == 6 ? Visibility.Visible : Visibility.Collapsed;
        if (i != 6) legacyCryptoToggle.IsChecked = false;
        bool hideSingleSub = simplifiedUi && sources.Length == 1 && i is >= 0 and <= 4;
        singleSubNote.Visibility = hideSingleSub ? Visibility.Visible : Visibility.Collapsed;
        if (hideSingleSub) singleSubNote.Text = $"当前订阅：{sources[0].Name}";
        UpdateModeBar(i);
        SyncAdvancedControls(i);
        foreach (var (control, row) in rows)
        {
            bool showLegacy = !simplifiedUi || legacyCryptoToggle.IsChecked == true;
            bool visible = (control == mode && !simplifiedUi) || ((control == name || (control == uid && !simplifiedUi)) && i is > 0 and < 7) ||
                (i == 7 && (control == previousChoice || control == refetch || control == importNote)) ||
                (((control == exitSource && !hideSingleSub) || control == exit || control == count || control == search) && i is >= 0 and < 3) ||
                (((control == frontSource && !hideSingleSub) || (control == front && !simplifiedUi) || (control == frontUnified && simplifiedUi)) && entry) ||
                ((control == endpoint || control == endpointNote || control == account || control == password) && i is >= 3 and <= 5) ||
                (control == region && i >= 3) ||
                (i == 6 && (control == gist || (control == privateKey && showLegacy) || (control == switches && showLegacy) || control == fetch || control == importNote));
            row.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }
        UpdateImportModeVisibility();
        AutomationProperties.SetName(exit, i == 0 ? "选择精确节点" : "后置 / 最终出口（第二跳）节点");
        string? frontSubId = saved ? draft.First : (sources.Length == 1 ? sources[0].Id : (simplifiedUi && i is >= 1 and <= 4 && prevFrontSub != null && sources.Any(s => s.Id == prevFrontSub) ? prevFrontSub : null));
        frontSource.SelectedValue = frontSubId;
        if (frontSubId != null) frontSource.SelectedItem = sources.FirstOrDefault(s => s.Id == frontSubId);
        front.ItemsSource = Nodes(frontSource, i is 2 or 4);
        front.SelectedItem = saved ? draft.Front : null;
        FrontOption? preferUnified = unifiedFrontDrafts.TryGetValue(i, out var savedUnified) && savedUnified != null
            ? savedUnified
            : (saved && draft.Front != null ? new FrontOption(draft.Front, i is 2 or 4, draft.Front) : prevFrontOpt);
        PopulateFrontUnified(preferUnified);
        string? exitSubId = saved ? draft.Last : (sources.Length == 1 ? sources[0].Id : (simplifiedUi && i is >= 0 and <= 2 && prevExitSub != null && sources.Any(s => s.Id == prevExitSub) ? prevExitSub : null));
        exitSource.SelectedValue = exitSubId;
        if (exitSubId != null) exitSource.SelectedItem = sources.FirstOrDefault(s => s.Id == exitSubId);
        Filter(false);
        if (saved)
        {
            search.Text = draft.Search;
            exit.SelectedItem = draft.Exit;
            if (exit.SelectedItem != null) region.Text = draft.Region;
        }
        changing = false;
        Notify();
    }
    static string Required(object? field) => field is string value && !string.IsNullOrWhiteSpace(value) ? value : throw new InvalidDataException();
    public (string Id, Selection Value) Read()
    {
        int i = mode.SelectedIndex;
        if (i == 7)
        {
            if (previousChoice.SelectedItem is not SavedSelection previousItem) throw new InvalidDataException();
            var value = previousItem.Value with { Region = Required(region.Text).ToUpperInvariant() };
            _ = Topology.Resolve(new Request(value, sources, new([], [], [], []), new()));
            return (previousItem.Id, value);
        }
        if (i == 6) return ImportChoice();
        if (i is < 0 or > 5) throw new InvalidDataException();
        Pick? entry = null;
        if (i is >= 1 and <= 4)
        {
            if (simplifiedUi)
            {
                if (frontUnified.SelectedItem is not FrontOption opt) throw new InvalidDataException();
                entry = new Pick(Required(frontSource.SelectedValue), opt.Name, opt.Automatic);
            }
            else
            {
                entry = new Pick(Required(frontSource.SelectedValue), Required(front.SelectedItem), i is 2 or 4);
            }
        }
        var target = i < 3 ? new Pick(Required(exitSource.SelectedValue), Required(exit.SelectedItem)) : null;
        var address = i >= 3 ? Endpoint.Parse(Required(endpoint.Text), "socks5", account.Password, password.Password) : null;
        var choice = new Selection(i == 0 ? "" : Required(name.Text), target, entry, address, Region: Required(region.Text).ToUpperInvariant());
        _ = Topology.Resolve(new Request(choice, sources, new([], [], [], []), new()));
        return (i == 0 ? target!.Subscription! : Required(uid.Text), choice);
    }
    internal bool Matches(string id, Selection approved)
    {
        try
        {
            var current = Read();
            return current.Id == id && System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(current.Value)
                .AsSpan().SequenceEqual(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(approved));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
    }
    void UpdateModeBar(int i)
    {
        modeBarWrap.Visibility = simplifiedUi ? Visibility.Visible : Visibility.Collapsed;
        if (i is >= 1 and <= 5) lastAdvancedMode = i;
        void Paint(Button btn, bool active)
        {
            string key = active ? "SegmentedTabActive" : "SegmentedTabButton";
            if (Application.Current?.TryFindResource(key) is Style st) btn.Style = st;
        }
        Paint(tabSingle, i == 0);
        Paint(tabImport, i == 6);
        Paint(tabAdvanced, i is >= 1 and <= 5);
        Paint(tabSaved, i == 7);
        int savedCount = previousChoice.Items.Count;
        tabSaved.Visibility = simplifiedUi && savedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (savedCount > 0) tabSaved.Content = $"已保存配置 ({savedCount})";
    }
    void SyncAdvancedControls(int i)
    {
        advancedModeBar.Visibility = simplifiedUi && i is >= 1 and <= 5 ? Visibility.Visible : Visibility.Collapsed;
        if (i is < 1 or > 5 || syncingMode) return;
        syncingMode = true;
        try
        {
            bool isStatic = i is >= 3 and <= 5;
            advExitKind.SelectedIndex = isStatic ? 1 : 0;
            if (advFrontRow != null) advFrontRow.Visibility = isStatic ? Visibility.Visible : Visibility.Collapsed;
            if (isStatic)
            {
                advFrontKind.ItemsSource = new[] { "通过订阅节点或自动组中转（推荐）", "不中转（直连静态 IP）" };
                advFrontKind.SelectedIndex = i == 5 ? 1 : 0;
            }
        }
        finally { syncingMode = false; }
    }
    internal bool IsImportMode => mode.SelectedIndex == 6;
    internal void SelectImportTab() => mode.SelectedIndex = 6;
    internal string ReadinessHint()
    {
        if (Ready()) return "";
        int i = mode.SelectedIndex;
        if (i == 0)
        {
            if (sources.Length == 0) return "请先在 Clash Verge Rev 中导入订阅，再点击「重新检测订阅」。";
            if (exitSource.SelectedValue is not string s || string.IsNullOrWhiteSpace(s)) return "请先选择一个订阅。";
            if (exit.SelectedItem is not string n || string.IsNullOrWhiteSpace(n)) return "请先在上方节点列表中点击选择一个海外节点。";
            if (region.Text.Length != 2 || !region.Text.All(char.IsAsciiLetter)) return "未能自动识别该节点的地区，请在上方选择出口地区。";
        }
        else if (i is 1 or 2)
        {
            bool frontMissing = simplifiedUi
                ? (frontSource.SelectedValue is not string || frontUnified.SelectedItem is not FrontOption)
                : (frontSource.SelectedValue is not string || front.SelectedItem is not string fn || string.IsNullOrWhiteSpace(fn));
            if (frontMissing) return "请先选择前置订阅与前置节点（或自动组）。";
            if (exitSource.SelectedValue is not string || exit.SelectedItem is not string en || string.IsNullOrWhiteSpace(en)) return "请先选择出口订阅与最终出口节点。";
            if (simplifiedUi)
            {
                var opt = (FrontOption)frontUnified.SelectedItem!;
                if (!opt.Automatic && frontSource.SelectedValue as string == exitSource.SelectedValue as string && opt.Name == en)
                    return "前置节点与出口节点不能相同，请分别选择不同节点。";
            }
            else if (i == 1 && frontSource.SelectedValue as string == exitSource.SelectedValue as string && front.SelectedItem as string == en)
                return "前置节点与出口节点不能相同，请分别选择不同节点。";
            if (string.IsNullOrWhiteSpace(name.Text)) return "请填写配置名称。";
            if (region.Text.Length != 2 || !region.Text.All(char.IsAsciiLetter)) return "请选择出口地区。";
        }
        else if (i is >= 3 and <= 5)
        {
            bool frontMissing = i is 3 or 4 && (simplifiedUi
                ? (frontSource.SelectedValue is not string || frontUnified.SelectedItem is not FrontOption)
                : (frontSource.SelectedValue is not string || front.SelectedItem is not string fn || string.IsNullOrWhiteSpace(fn)));
            if (frontMissing) return "请先选择前置订阅与前置节点（或自动组）。";
            if (string.IsNullOrWhiteSpace(endpoint.Text)) return "请填写静态出口的公网 IPv4 和端口（如 1.2.3.4:1080）。";
            if (!string.IsNullOrWhiteSpace(endpointNote.Text)) return endpointNote.Text;
            if ((account.Password.Length == 0) != (password.Password.Length == 0)) return "静态代理的账号和密码需要同时填写或同时留空。";
            if (string.IsNullOrWhiteSpace(name.Text)) return "请填写配置名称。";
            if (region.Text.Length != 2 || !region.Text.All(char.IsAsciiLetter)) return "请选择出口地区。";
        }
        else if (i == 6)
        {
            if (loading) return "正在读取并校验配置，请稍候…";
            if (pending == null) return "请先选择本地配置包，或粘贴 Gist 链接并点击「读取并校验配置」。";
            if (region.Text.Length != 2 || !region.Text.All(char.IsAsciiLetter)) return "请核对并选择出口地区。";
        }
        else if (i == 7)
        {
            if (previousChoice.SelectedItem == null) return "请先在上方选择一条已保存的配置。";
            if (region.Text.Length != 2 || !region.Text.All(char.IsAsciiLetter)) return "请核对并选择出口地区。";
        }
        try { Read(); }
        catch (InvalidDataException ex) when (!string.IsNullOrWhiteSpace(ex.Message)) { return ex.Message; }
        return "请补全必填项后再点击开始配置。";
    }
    public bool Ready()
    {
        if (mode.SelectedIndex == 6) return !loading && pending != null && !string.IsNullOrWhiteSpace(uid.Text) &&
            !string.IsNullOrWhiteSpace(name.Text) && region.Text.Length == 2 && region.Text.All(char.IsAsciiLetter);
        try { Read(); return true; }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException or ArgumentException or FormatException) { return false; }
    }
    internal void VerifyUnifiedFirstHop(Action<bool, string> require)
    {
        var baseSub = Samples.Input(1).Sources[0];
        var sub1 = baseSub with { Id = "front-sub", Name = "Front Subscription" };
        var sub2 = baseSub with { Id = "other", Name = "Other Sub" };
        Load([sub1, sub2]);
        tabAdvanced.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        require(rows[frontUnified].Visibility == Visibility.Visible && rows[front].Visibility == Visibility.Collapsed, "unified first-hop shown in simplified chain mode");
        require(advFrontRow?.Visibility == Visibility.Collapsed, "redundant front kind row hidden for subscription exit");
        frontSource.SelectedValue = "front-sub";
        var items = frontUnified.Items.Cast<FrontOption>().ToArray();
        require(items.Length >= 2 && items[0].Automatic && items[0].Display.StartsWith("⚡ 自动组 · "), "auto group listed first");
        require(items.Any(x => !x.Automatic), "individual nodes listed after auto groups");
        frontUnified.SelectedIndex = 0;
        exitSource.SelectedValue = "other";
        exit.SelectedIndex = 0;
        region.Text = "JP";
        var autoChoice = Read().Value;
        require(autoChoice.Front?.Automatic == true && autoChoice.Front.Subscription == "front-sub", "selected auto group resolves automatic pick");
        advExitKind.SelectedIndex = 1;
        require(advFrontRow?.Visibility == Visibility.Visible && mode.SelectedIndex == 3, "static exit defaults to relayed mode");
        require(frontSource.SelectedValue as string == "front-sub", "switching to static exit preserves front subscription");
        require(frontUnified.SelectedItem is FrontOption opt && opt.Automatic, "switching to static exit preserves auto group selection");
        Reset();
        tabSingle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
    public static string Summary(Selection choice)
    {
        string target = choice.Imported != null ? "已校验的导入配置" : choice.Exit?.Node ?? $"{choice.Static!.Protocol}://{choice.Static.Address}:{choice.Static.Port}（拒绝 UDP）";
        string route = choice.Front is { } entry ? entry.Node + " → " + target : target;
        var profile = Regions.Resolve(Required(choice.Region));
        string zoneId = profile["timezone_id"]!.ToString();
        string zoneLabel = zoneId;
        try { zoneLabel = $"{zoneId}（{TimeZoneInfo.FindSystemTimeZoneById(zoneId).DisplayName}）"; }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        string sources = string.Join(" → ", new[] { choice.Front?.Subscription, choice.Exit?.Subscription }.OfType<string>());
        string node = choice.Name == "" ? choice.Exit!.Node : choice.Name;
        return $"订阅 {sources}\n电脑 → {route} → 目标网站\n国外连接节点 {node}\n地区 {choice.Region}\n时区 {zoneLabel}\n将启用严格防火墙、关闭 IPv6、定位和自动校时，并调整地区、代理和 WebRTC 策略。节点故障保留国内直连，内核停止时阻断公网。\n写入成功后自动执行完整网络验收和故障演练，公网会短暂中断。请先保存工作。";
    }
}
