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
    readonly ComboBox previousChoice = new() { DisplayMemberPath = nameof(SavedSelection.Label) };
    readonly Button refetch = new() { Content = "从已保存的 Gist 重新读取" };
    string? replacement;
    readonly ComboBox frontSource = Sources(), exitSource = Sources(), front = new();
    readonly ListBox exit = new() { MaxHeight = 136, SelectionMode = SelectionMode.Single };
    readonly TextBox name = new(), search = new(), endpoint = new(), region = new() { MaxLength = 2 };
    readonly TextBlock count = new(), endpointNote = new() { TextWrapping = TextWrapping.Wrap };
    readonly PasswordBox account = new(), password = new();
    readonly Dictionary<FrameworkElement, FrameworkElement> rows = new();
    readonly Dictionary<int, (string? First, string? Front, string? Last, string? Exit, string Name, string Region, string Search, string Id)> drafts = new();
    Subscription[] sources = [];
    int previous = -1;
    readonly TextBox uid = new();
    bool changing;
    public event Action? Changed;
    static ComboBox Sources() => new() { DisplayMemberPath = nameof(Subscription.Name), SelectedValuePath = nameof(Subscription.Id) };
    static string[] Nodes(ComboBox source, bool group = false)
    {
        if (source.SelectedItem is not Subscription sub || sub.Profile[group ? "proxy-groups" : "proxies"] is not System.Text.Json.Nodes.JsonArray rows) return [];
        return rows.Select(n => n?["name"]?.GetValue<string>()).OfType<string>().Where(n => !string.IsNullOrWhiteSpace(n)).ToArray();
    }
    public SelectionForm()
    {
        void Field(string label, FrameworkElement control)
        {
            AutomationProperties.SetName(control, label);
            var line = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
            line.Children.Add(new TextBlock { Text = label, Width = 158, VerticalAlignment = VerticalAlignment.Center, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x33, 0x41, 0x55)), FontSize = 13.5 });
            line.Children.Add(control);
            rows.Add(control, line);
            Children.Add(line);
        }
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
        Field("Secret Gist 链接", gist);
        Field("私人分组密码（可选）", privateKey);
        Field("分组开关", switches);
        Field("导入", fetch);
        Field("校验结果", importNote);
        gist.TextChanged += (_, _) => DiscardImport();
        privateKey.PasswordChanged += (_, _) => DiscardImport();
        switches.Click += (_, _) => DiscardImport();
        fetch.Click += async (_, _) => await Fetch();
        Field("托管配置 UID", uid);
        Field("托管配置名称", name);
        Field("前置订阅", frontSource);
        Field("前置（第一跳）节点", front);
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
        frontSource.SelectionChanged += (_, _) => front.ItemsSource = Nodes(frontSource, mode.SelectedIndex is 2 or 4);
        exitSource.SelectionChanged += (_, _) => { search.Clear(); Filter(false); };
        search.TextChanged += (_, _) => Filter(true);
        exit.SelectionChanged += (_, _) => Hint();
        exit.PreviewKeyDown += (_, e) => { if (Keyboard.Modifiers == ModifierKeys.None && Move(e.Key)) e.Handled = true; };
        KeyboardNavigation.SetTabNavigation(exit, KeyboardNavigationMode.Once);
        foreach (var field in new[] { uid, name, endpoint, region }) field.TextChanged += (_, _) => Notify();
        foreach (var field in new[] { account, password }) field.PasswordChanged += (_, _) => Notify();
        front.SelectionChanged += (_, _) => Notify();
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
        changing = true;
        sources = values;
        frontSource.ItemsSource = exitSource.ItemsSource = values;
        previousChoice.ItemsSource = known ?? [];
        if (known is { Length: > 0 } && mode.SelectedIndex == 0 && node == null) mode.SelectedIndex = -1;
        else if (mode.SelectedIndex == -1 && known is not { Length: > 0 }) mode.SelectedIndex = 0;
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
        if (mode.SelectedIndex == 7 && prior != null && !previousChoice.Items.OfType<SavedSelection>().Any(p => p.Id == prior.Id))
            importNote.Text = prior.Value.Imported != null ? "原导入配置已不存在，请重新选择。" : prior.Value.Static != null ? "原静态代理已不存在，请重新选择。" : "原配置已不存在，请重新选择。";
    }
    public void Reset()
    {
        drafts.Clear();
        previous = -1;
        Switch();
    }
    void Switch()
    {
        changing = true;
        int i = mode.SelectedIndex;
        if (previous is >= 0 and <= 2)
            drafts[previous] = (frontSource.SelectedValue as string, front.SelectedItem as string, exitSource.SelectedValue as string, exit.SelectedItem as string, name.Text, region.Text, search.Text, uid.Text);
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
        foreach (var (control, row) in rows)
        {
            bool visible = control == mode || ((control == name || control == uid) && i is > 0 and < 7) ||
                (i == 7 && (control == previousChoice || control == refetch || control == importNote)) ||
                ((control == exitSource || control == exit || control == count || control == search) && i is >= 0 and < 3) ||
                ((control == frontSource || control == front) && entry) ||
                ((control == endpoint || control == endpointNote || control == account || control == password) && i is >= 3 and <= 5) ||
                (control == region && i >= 3) ||
                (i == 6 && (control == gist || control == privateKey || control == switches || control == fetch || control == importNote));
            row.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }
        AutomationProperties.SetName(exit, i == 0 ? "选择精确节点" : "后置 / 最终出口（第二跳）节点");
        frontSource.SelectedValue = saved ? draft.First : (sources.Length == 1 ? sources[0].Id : null);
        front.ItemsSource = Nodes(frontSource, i is 2 or 4);
        front.SelectedItem = saved ? draft.Front : null;
        exitSource.SelectedValue = saved ? draft.Last : (sources.Length == 1 ? sources[0].Id : null);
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
        var entry = i is >= 1 and <= 4 ? new Pick(Required(frontSource.SelectedValue), Required(front.SelectedItem), i is 2 or 4) : null;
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
    public bool Ready()
    {
        if (mode.SelectedIndex == 6) return !loading && pending != null && !string.IsNullOrWhiteSpace(uid.Text) &&
            !string.IsNullOrWhiteSpace(name.Text) && region.Text.Length == 2 && region.Text.All(char.IsAsciiLetter);
        try { Read(); return true; }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException or ArgumentException or FormatException) { return false; }
    }
    public static string Summary(Selection choice)
    {
        string target = choice.Imported != null ? "已校验的导入配置" : choice.Exit?.Node ?? $"{choice.Static!.Protocol}://{choice.Static.Address}:{choice.Static.Port}（拒绝 UDP）";
        string route = choice.Front is { } entry ? entry.Node + " → " + target : target;
        var profile = Regions.Resolve(Required(choice.Region));
        string sources = string.Join(" → ", new[] { choice.Front?.Subscription, choice.Exit?.Subscription }.OfType<string>());
        string node = choice.Name == "" ? choice.Exit!.Node : choice.Name;
        return $"订阅 {sources}\n电脑 → {route} → 目标网站\n国外连接节点 {node}\n地区 {choice.Region}\n时区 {profile["timezone_id"]}\n将启用严格防火墙、关闭 IPv6、定位和自动校时，并调整地区、代理和 WebRTC 策略。节点故障保留国内直连，内核停止时阻断公网。\n写入成功后自动执行完整网络验收和故障演练，公网会短暂中断。请先保存工作。";
    }
}
