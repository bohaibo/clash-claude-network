using System.Windows;
using System.Windows.Controls;
using NetworkManager.Core.Integration;
using NetworkManager.Core.Configuration;

namespace NetworkManager;

internal sealed class ApplyReview : Window
{
    readonly CheckBox consent = new() { Content = "已核对订阅、节点和地区，同意应用到本机", Margin = new Thickness(0, 16, 0, 16) };
    readonly Button approve = new() { Content = "确认配置", IsEnabled = false, MinWidth = 100 };
    readonly Button cancel = new() { Content = "取消", IsCancel = true, MinWidth = 80, Margin = new Thickness(0, 0, 12, 0) };
    readonly TextBlock details = new() { TextWrapping = TextWrapping.Wrap };
    readonly StackPanel changes = new();
    internal static bool Unchanged(ApplyImpact before, ApplyImpact now)
        => before.ReadAt <= now.ReadAt && now.ReadAt - before.ReadAt <= TimeSpan.FromSeconds(30) &&
           (now with { ReadAt = before.ReadAt }) == before;
    public ApplyReview(Window owner, string description, ApplyImpact? impact = null, Selection? choice = null)
    {
        Owner = owner;
        AppBrand.ApplyWindowChrome(this);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = 520;
        SizeToContent = SizeToContent.Height;
        Title = "配置变更预览";
        Background = Application.Current?.TryFindResource("AppBg") as System.Windows.Media.Brush ?? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF6, 0xF6, 0xF3));
        FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI");
        FontSize = 14;
        details.Text = description;
        details.LineHeight = 22;
        var card = new Border
        {
            Background = System.Windows.Media.Brushes.White,
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE6, 0xE4, 0xDE)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(20, 16, 20, 16),
            Child = details
        };
        var panel = new StackPanel { Margin = new Thickness(24) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        if (Application.Current?.TryFindResource("SecondaryButton") is Style sec) cancel.Style = sec;
        actions.Children.Add(cancel);
        actions.Children.Add(approve);
        panel.Children.Add(card);
        if (impact != null && choice != null)
        {
            panel.Children.Add(new TextBlock { Text = impact.Recovery, Margin = new Thickness(4, 14, 4, 8), TextWrapping = TextWrapping.Wrap, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x52, 0x52, 0x4C)), FontSize = 13 });
            foreach (var group in impact.Compare(choice, DateTimeOffset.UtcNow).GroupBy(r => r.Status))
            {
                var rows = new TextBlock { TextWrapping = TextWrapping.Wrap, LineHeight = 21, Text = string.Join("\n", group.Select(r => $"{r.Field}    {r.Before ?? "未知"} → {r.After}")) };
                changes.Children.Add(new Expander { Header = $"{group.Key} · {group.Count()} 项", Content = rows, IsExpanded = false, Margin = new Thickness(0, 6, 0, 0) });
            }
            panel.Children.Add(changes);
            panel.Children.Add(new TextBlock
            {
                Text = "提示：为防止配置在核对期间变化，本预览 30 秒内有效；超时重新打开确认即可。",
                Margin = new Thickness(4, 12, 4, 0),
                TextWrapping = TextWrapping.Wrap,
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x73, 0x72, 0x6B)),
                FontSize = 12.5
            });
        }
        panel.Children.Add(consent);
        panel.Children.Add(actions);
        MaxHeight = SystemParameters.WorkArea.Height * .92;
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        consent.Checked += (_, _) => approve.IsEnabled = true;
        consent.Unchecked += (_, _) => approve.IsEnabled = false;
        approve.Click += (_, _) => { if (consent.IsChecked == true) DialogResult = true; };
        cancel.Click += (_, _) => DialogResult = false;
    }
    internal static void Verify(Window owner, Action<int, bool> check)
    {
        var choice = new NetworkManager.Core.Configuration.Selection("", new("a", "Exact JP"), Region: "JP");
        var now = DateTimeOffset.UtcNow;
        var impact = new ApplyImpact("Exact JP", false, true, null, "Singapore Standard Time", null, "original", now);
        var rows = impact.Compare(choice, now).ToDictionary(r => r.Field);
        check(422, rows["国外连接节点"].Before == "Exact JP");
        check(423, rows["国外连接节点"].After == rows["国外连接节点"].Before);
        check(890, rows["国外连接节点"].Status == "一致");
        foreach (var flag in new bool?[] { false, true, null })
        {
            var row = (impact with { Ipv6Enabled = flag }).Compare(choice, now).Single(r => r.Field == "网卡 IPv6 绑定");
            check(891, row.Status == (flag == null ? "待核实" : flag.Value ? "预计变更" : "一致"));
        }
        check(892, rows["TUN 接管"].Status == "预计变更");
        check(893, rows["时区"].After == "Tokyo Standard Time");
        check(894, rows["Git代理"].Before == "开启");
        check(895, rows["npm代理"].Status == "待核实");
        check(896, impact.Recovery.Contains("首次配置"));
        var expired = impact.Compare(choice, now.AddSeconds(90));
        check(897, expired.All(r => r.Status == "待核实"));
        check(898, expired.All(r => r.Before == null));
        check(904, (impact with { Baseline = "first" }).Recovery.Contains("first"));
        check(911, !Unchanged(impact, impact with { Revision = "changed" }) && !Unchanged(impact, impact with { Baseline = "other" }) &&
            !Unchanged(impact, impact with { ReadAt = now.AddSeconds(31) }));
        var dialog = new ApplyReview(owner, SelectionForm.Summary(choice), impact, choice) { ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
        dialog.Loaded += (_, _) =>
        {
            var sections = dialog.changes.Children.OfType<Expander>().ToArray();
            check(899, sections.Any(s => ((TextBlock)s.Content).Text.Contains("Tokyo Standard Time")));
            check(900, sections.Any(s => s.Header.ToString()!.Contains("预计变更") && !s.IsExpanded));
            check(901, sections.Any(s => s.Header.ToString()!.Contains("一致") && !s.IsExpanded));
            check(906, dialog.IsVisible && dialog.details.Text.Contains("Tokyo Standard Time"));
            check(935, dialog.details.Text.Contains("Exact JP") && dialog.details.Text.Contains("订阅 a") && !dialog.approve.IsEnabled);
            check(907, !dialog.approve.IsEnabled);
            check(250, dialog.Title == "配置变更预览");
            check(251, !dialog.approve.IsEnabled && dialog.consent.IsChecked != true);
            check(905, !dialog.approve.IsEnabled);
            dialog.consent.IsChecked = true;
            check(908, dialog.approve.IsEnabled);
            dialog.cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        };
        check(909, dialog.ShowDialog() == false);
        check(910, !dialog.IsVisible);
        check(903, dialog.DialogResult == false);
        check(936, dialog.DialogResult != true);
        int approvals = 0;
        foreach (int index in new[] { 0, 1, 3, 7 })
        {
            var example = Samples.Input(index).Choice with { Region = "JP" };
            var review = new ApplyReview(owner, SelectionForm.Summary(example), impact, example) { ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
            review.Loaded += (_, _) =>
            {
                check(1063, !review.approve.IsEnabled);
                review.approve.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                check(249, review.IsVisible && review.DialogResult != true);
                review.consent.IsChecked = true;
                review.approve.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            };
            if (review.ShowDialog() == true) approvals++;
        }
        check(1062, approvals == 4);
    }
}
