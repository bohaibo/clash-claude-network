using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using NetworkManager.Core;
using NetworkManager.Core.Integration;
using NetworkManager.Core.Maintenance;
using static NetworkManager.Core.Maintenance.GistLink;

namespace NetworkManager;

internal sealed partial class DeviceWindow : Window
{
    readonly Sync sync;
    readonly LocalStore store;
    readonly Func<PrivateGroup[]> groups;
    readonly StackPanel body = new() { Margin = new Thickness(24) }, local = new(), links = new(), advanced = new();
    readonly Expander more = new() { Header = "进阶设置", Margin = new Thickness(0, 12, 0, 0) };
    readonly TextBlock notice = new() { TextWrapping = TextWrapping.Wrap, LineHeight = 21, Margin = new Thickness(0, 0, 0, 10), Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3E, 0x3E, 0x39)) },
        instructions = new() { TextWrapping = TextWrapping.Wrap, LineHeight = 20, Margin = new Thickness(0, 6, 0, 6), Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x52, 0x52, 0x4C)) };
    readonly TextBox address = new();
    readonly ComboBox choices = new();
    readonly CheckBox include = new() { Content = "同时加密上传本机直连分组" }, remember = new() { Content = "为此绑定保存密码" },
        reuse = new() { Content = "使用本机已保存的上传密码" };
    readonly PasswordBox password = new(), repeat = new();
    readonly Button publish, android, ios;
    readonly Dictionary<string, string> downloads = new();
    DeviceSource? source;
    Binding? binding;
    Func<string, bool> confirm;
    readonly Func<string, string> readPassword;
    Action<string> copy = Clipboard.SetText;
    Action<string, string> save;
    public static void Open(Window owner, LocalStore store)
    {
        var editor = new BypassService(store.Root);
        var window = new DeviceWindow(owner, store, WindowsHost.Devices(), () => editor.Load().Groups);
        window.Loaded += async (_, _) => await window.Run(window.Refresh);
        window.ShowDialog();
    }
    DeviceWindow(Window owner, LocalStore store, Sync sync, Func<PrivateGroup[]> groups, Func<string, string>? readPassword = null)
    {
        Owner = owner; this.sync = sync; this.store = store; this.groups = groups;
        this.readPassword = readPassword ?? (page => Vault(page).Recall());
        AppBrand.ApplyWindowChrome(this);
        Title = "多设备同步与导出";
        Width = 540; Height = Math.Min(720, SystemParameters.WorkArea.Height * .9);
        Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF6, 0xF6, 0xF3));
        FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI");
        FontSize = 14;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        confirm = prompt => AppDialog.Confirm(this, prompt, Title, DialogTone.Warning, "确认继续", "取消");
        save = (file, text) =>
        {
            var dialog = new SaveFileDialog { FileName = file, OverwritePrompt = true };
            if (dialog.ShowDialog(this) == true) File.WriteAllText(dialog.FileName, text);
        };
        Closing += (_, e) => e.Cancel = !body.IsEnabled;
        body.Children.Add(notice);
        Add(body, "刷新当前配置", Refresh);
        android = Add(body, "导出 Android YAML", () => Export(Android));
        ios = Add(body, "导出 iPhone CONF", () => Export(Ios));
        body.Children.Add(instructions);
        body.Children.Add(local);
        publish = Add(body, "创建 Secret Gist", Publish);
        body.Children.Add(links);
        more.Content = advanced;
        body.Children.Add(more);
        Add(advanced, "复制 GitHub Gist 首页地址", () => { copy("https://gist.github.com/"); return Task.CompletedTask; });
        Add(advanced, "查找已有 Secret Gist", Find);
        Field("已有 Secret Gist", choices);
        choices.SelectionChanged += (_, _) => { if (choices.SelectedItem is string page) address.Text = page; };
        Field("Gist 地址（留空新建）", address);
        address.TextChanged += (_, _) => { UpdateLabel(); reuse.IsChecked = false; };
        Add(advanced, "从地址生成手动订阅链接", () =>
        {
            if (address.Text.Trim().Length == 0) { notice.Text = "请粘贴 Gist 地址。"; return Task.CompletedTask; }
            ShowLinks(GistLink.Manual(address.Text.Trim()), [Android, Ios], true);
            return Task.CompletedTask;
        });
        advanced.Children.Add(include);
        Field("上传密码", password); Field("再次输入密码", repeat);
        advanced.Children.Add(remember); advanced.Children.Add(reuse);
        include.Unchecked += (_, _) => ClearSecrets();
        Add(advanced, "清理旧导出", async () =>
        {
            if (downloads.Count == 0) { notice.Text = "请先生成本地文件。"; return; }
            if (!confirm("仅保留最新一批导出，清理其他未修改的导出文件？")) return;
            string id = downloads.Values.Last();
            await Task.Run(() => sync.Prune(id, 1));
            foreach (string key in downloads.Keys.Where(k => downloads[k] != id).ToArray()) downloads.Remove(key);
            ShowDownloads(); notice.Text = "已清理旧导出。";
        });
        SetEnabled(false);
    }
    void Field(string label, Control input)
    {
        AutomationProperties.SetName(input, label);
        advanced.Children.Add(new Label { Content = label, Target = input });
        advanced.Children.Add(input);
    }
    Button Add(Panel parent, string label, Func<Task> action)
    {
        var button = new Button { Content = label, Margin = new Thickness(0, 5, 0, 4) };
        button.Click += async (_, _) => await Run(action);
        parent.Children.Add(button);
        return button;
    }
    async Task Run(Func<Task> action)
    {
        if (!body.IsEnabled) return;
        body.IsEnabled = false;
        try { await action(); }
        catch (Exception e) when (e is not OutOfMemoryException)
        { notice.Text = "操作失败，请检查当前配置、授权及文件状态。"; }
        finally { body.IsEnabled = true; }
    }
    void ClearSecrets()
    {
        password.Clear(); repeat.Clear(); reuse.IsChecked = remember.IsChecked = false;
    }
    void UpdateLabel() => publish.Content = address.Text.Trim().Length == 0 ? "创建 Secret Gist" : "更新 Secret Gist";
    void SetEnabled(bool enabled) => android.IsEnabled = ios.IsEnabled = publish.IsEnabled = more.IsEnabled = enabled;
    async Task Refresh()
    {
        SetEnabled(false); source = null; binding = null;
        downloads.Clear(); local.Children.Clear(); links.Children.Clear(); instructions.Text = "";
        choices.ItemsSource = null; address.Clear(); ClearSecrets(); include.IsChecked = false;
        try
        {
            var preview = await Task.Run(sync.Preview);
            if (!preview.Active) throw new InvalidDataException();
            binding = sync.Get(preview.Scope); source = preview;
            SetEnabled(true);
            ios.IsEnabled = preview.Geo != null;
            notice.Text = ios.IsEnabled ? "导出文件和订阅链接包含节点凭据，请妥善保管。" : "缺少地理数据，仅可导出 Android。";
            if (binding != null) Bound(binding);
        }
        catch
        {
            SetEnabled(false); links.Children.Clear(); source = null; binding = null;
            notice.Text = "完成一键配置后可以导出。请核对活动配置和未完成事务。";
        }
    }
    async Task Find()
    {
        var found = await sync.Find(default);
        choices.ItemsSource = found.Select(x => x.Page).ToArray();
        notice.Text = $"找到 {found.Length} 个匹配项，请核对后选择。";
    }
    async Task Export(string file)
    {
        var preview = source!;
        try
        {
            var id = await Task.Run(() => sync.Export(preview, [file]));
            downloads.Clear(); downloads[file] = id;
            ShowDownloads();
            instructions.Text = file == Android ? "请用 Clash Meta 导入 YAML。" : "请用 Shadowrocket 导入 CONF。";
            await Save(file);
        }
        catch (InvalidDataException) when (file == Ios)
        { notice.Text = "当前配置无法导出到 iPhone。请检查地理数据和前置组兼容性。"; }
    }
    async Task Save(string file, bool clipboard = false)
    {
        string text;
        try { text = await Task.Run(() => sync.Read(downloads[file], file)); }
        catch (Exception e) when (e is IOException or InvalidDataException)
        {
            downloads.Remove(file); ShowDownloads(); notice.Text = "本地文件已过期，请重新生成。"; return;
        }
        if (clipboard) copy(text);
        else save(file, text);
    }
    void ShowDownloads()
    {
        local.Children.Clear();
        foreach (string file in downloads.Keys)
        {
            Add(local, file == Android ? "另存 Android YAML" : "另存 iOS CONF", () => Save(file));
            Add(local, file == Android ? "复制 Android YAML 内容" : "复制 iOS CONF 内容", () => Save(file, true));
        }
    }
    void ShowLinks(GistLink link, string[] platforms, bool manual)
    {
        links.Children.Clear();
        void Copy(string label, string value) => Add(links, "复制 " + label, () =>
        {
            copy(value); notice.Text = "已复制，请勿公开分享。"; return Task.CompletedTask;
        });
        Copy("Windows 导入链接", link.Page);
        foreach (var file in platforms)
            Copy((manual ? "手动生成的 " : "") + (file == Android ? "Android" : "iPhone") + " 订阅链接", link.Raw(file).AbsoluteUri);
        if (!manual)
        {
            Add(links, binding!.Auto ? "暂停自动同步" : "允许自动同步", () => Manage(!binding!.Auto));
            Add(links, "解除本机绑定", () => Manage(null));
        }
        else notice.Text = "手动链接未验证文件是否存在。刷新可返回已绑定链接。";
    }
    void Bound(Binding value)
    {
        binding = value; address.Text = value.Page; ShowLinks(new(value.Page), value.Platforms, false);
    }
    PasswordVault Vault(string page) => new(store.Root, source!.Scope + "/" + page, true);
    async Task Manage(bool? enabled)
    {
        if (!confirm(enabled switch { true => "允许规则更新后自动上传当前绑定的设备配置？", false => "暂停此绑定的自动同步？", null => "解除本机绑定并忘记上传密码？远端文件仍会保留。" })) return;
        string page = binding!.Page;
        await Task.Run(() => sync.Manage(source!, binding!, enabled));
        if (enabled == null) Vault(page).Forget();
        await Refresh();
    }
    async Task Publish()
    {
        try
        {
            var preview = source!;
            var expected = binding;
            var link = address.Text.Trim().Length == 0 ? null : new GistLink(address.Text.Trim());
            var files = new List<string> { Android };
            if (preview.Geo != null)
            {
                try { await Task.Run(() => Iphone.Build(Mobile.Profile(preview.Input), preview.Geo, "000000000000")); files.Add(Ios); }
                catch (InvalidDataException) { instructions.Text = "当前配置不支持 iPhone，仅上传 Android。"; }
            }
            string id = await Task.Run(() => sync.Export(preview, files.ToArray()));
            downloads.Clear(); foreach (string file in files) downloads[file] = id;
            ShowDownloads();
            var selected = include.IsChecked == true ? groups() : null;
            bool auto = expected is { Auto: true } && expected.Page == link?.Page && files.All(expected.Platforms.Contains);
            string destination = SyncDestination.Summary(preview, link, auto);
            if (!confirm($"{destination}\n上传 {string.Join("、", files)}，包含节点凭据。知道链接的人可以读取。" +
                (selected == null ? "" : $"\n另上传 {selected.Length} 个加密直连分组。"))) return;
            var secret = password.Password; var again = repeat.Password;
            if (selected != null && reuse.IsChecked == true)
            {
                if (link == null || link.Page != binding?.Page) throw new InvalidDataException();
                secret = again = readPassword(link.Page);
            }
            PrivateUpload? extra = selected == null ? null : await Task.Run(() => new PrivateUpload(selected, groups, secret, again));
            var result = await Task.Run(() => sync.Publish(preview, files.ToArray(), link, true, extra,
                expectedBindingRevision: Sync.BindingRevision(expected)));
            Bound(result);
            notice.Text = link == null ? "已创建 Secret Gist。" : "已更新 Secret Gist。";
            if (extra != null && remember.IsChecked == true)
            {
                try { Vault(result.Page).Remember(secret, again); }
                catch { notice.Text += "上传已完成，但密码保存失败。"; }
            }
        }
        finally { ClearSecrets(); include.IsChecked = false; }
    }
}
