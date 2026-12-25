using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using NetworkManager.Core;
using NetworkManager.Core.Integration;
using NetworkManager.Core.Maintenance;

namespace NetworkManager;

internal sealed class UpdatePanel : StackPanel
{
    readonly ComboBox frequency = new() { ItemsSource = new[] { "每天", "每 3 天", "每周", "每月", "每半年", "自定义天数" }, Width = 140, Margin = new Thickness(0, 0, 18, 6) };
    readonly TextBox days = new() { Width = 76, MaxLength = 3, Margin = new Thickness(0, 0, 0, 6) };
    readonly TextBox time = new() { Width = 96, MaxLength = 5, Tag = "04:00", Margin = new Thickness(0, 0, 18, 6) };
    readonly CheckBox sync = new() { Content = "规则更新后同步已授权的设备", Margin = new Thickness(0, 8, 0, 4) };
    readonly TextBlock summary = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), LineHeight = 21, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x33, 0x41, 0x55)) };
    readonly TextBlock scheduleHint = new()
    {
        Text = "安全提示：定时规则更新会作为管理员权限（高权限）计划任务在后台运行。",
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 2, 0, 4),
        Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x64, 0x74, 0x8B)),
        Visibility = Visibility.Collapsed
    };
    readonly WrapPanel fields = new() { Margin = new Thickness(0, 2, 0, 4) };
    static readonly int[] Presets = [1, 3, 7, 30, 180];
    string? root;
    bool selecting;
    public (string Id, Review[] Changes)? PendingReview { get; private set; }
    public event Action<bool>? SyncEnabledChanged;
    public UpdatePanel()
    {
        void Field(string title, Control control)
        {
            AutomationProperties.SetName(control, title);
            fields.Children.Add(new Label { Content = title, Target = control, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 6) });
            fields.Children.Add(control);
        }
        Field("更新时间", time);
        Field("更新间隔", frequency);
        Field("间隔天数", days);
        Children.Add(fields); Children.Add(scheduleHint); Children.Add(sync); Children.Add(summary);
        frequency.SelectionChanged += (_, _) =>
        {
            int i = frequency.SelectedIndex;
            bool custom = i == Presets.Length;
            days.Visibility = fields.Children[4].Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
            selecting = true;
            if (i >= 0 && !custom) days.Text = Presets[i].ToString();
            selecting = false;
        };
        days.TextChanged += (_, _) => { if (!selecting) frequency.SelectedIndex = Presets.Length; };
        sync.Click += (_, _) =>
        {
            bool enabled = sync.IsChecked == true;
            try
            {
                Sync.SetEnabled(root!, enabled);
                SyncEnabledChanged?.Invoke(enabled);
            }
            catch { sync.IsChecked = !enabled; summary.Text = "无法保存同步设置，请核实未完成的操作。"; }
        };
    }
    internal record PanelData(Schedule? Schedule, bool SyncEnabled, (string Id, Review[] Changes)? Review, UpdateResult? Last);
    internal static PanelData Fetch(string root, bool scheduling) => scheduling
        ? new(Schedule.Load(root), false, null, null)
        : new(null, Sync.IsEnabled(root), RuleJob.PendingReview(root), RuleJob.Last(root));
    public void Load(string directory, bool scheduling) => Display(directory, Fetch(directory, scheduling));
    internal void Display(string directory, PanelData data)
    {
        bool scheduling = data.Schedule != null;
        root = directory;
        fields.Visibility = scheduling ? Visibility.Visible : Visibility.Collapsed;
        scheduleHint.Visibility = scheduling ? Visibility.Visible : Visibility.Collapsed;
        sync.Visibility = scheduling ? Visibility.Collapsed : Visibility.Visible;
        summary.Text = "";
        PendingReview = null;
        if (scheduling)
        {
            var saved = data.Schedule!;
            time.Text = saved.Time;
            days.Text = saved.Days.ToString();
            int i = Array.IndexOf(Presets, saved.Days);
            frequency.SelectedIndex = i < 0 ? Presets.Length : i;
        }
        else
        {
            sync.IsChecked = data.SyncEnabled;
            PendingReview = data.Review;
            var last = data.Last;
            if (PendingReview is { } pending)
            {
                summary.Text = "待审核更新 · " + Describe(new("待审核", pending.Changes, pending.Id));
                if (last != null) summary.Text += "\n\n上次完成 · " + Describe(last);
            }
            else if (last != null)
            {
                summary.Text = "上次更新 · " + Describe(last);
            }
        }
    }
    public Schedule Read() => Schedule.FromFields(time.Text, days.Text);
    public static string Describe(UpdateResult result)
    {
        string status = result.Ticket != null ? "待人工审核" : result.Reviews.Any(r => r.Migration) ? "已切换来源" : result.State switch
        {
            "无变化" or "仅流量" => "已是最新",
            "关联已变化" => "已跳过",
            "已发布" => "成功",
            "已恢复" => "已恢复",
            _ => "未完成"
        };
        var rows = new List<string> { result.At is { } at ? $"{status}（{at.LocalDateTime:yyyy-MM-dd HH:mm}）" : status };
        if (result.State == "仅流量") rows.Add("链式流量 · 已更新缓存用量");
        if (result.ChainSynced) rows.Add("链式配置 · 已同步");
        if (result.SyncFailed) rows.Add("Secret Gist 同步失败，请检查设备绑定。");
        int reviewIndex = 0;
        foreach (var r in result.Reviews)
        {
            rows.Add($"配置 {++reviewIndex}  国内域名 {r.Domains.Before + (long)r.Domains.Added - r.Domains.Removed}（+{r.Domains.Added} / -{r.Domains.Removed}）");
            rows.Add($"IP 条目 +{r.Ips.Added} / -{r.Ips.Removed}    IPv4 地址覆盖 +{r.AddedV4} / -{r.RemovedV4}" + (r.AddedV6 ? "    新增 IPv6" : ""));
        }
        return string.Join("\n", rows);
    }
    public static ActionRequest? Approval(string id, Review[] changes, Func<string, bool> confirm)
    {
        var action = new ActionRequest(Operation.UpdateRules, "UPDATE-LARGE-DELTA", Review: id);
        action.Validate();
        return confirm(Describe(new("待审核", changes, id)) + "\n确认变化并应用更新？") ? action : null;
    }
    internal static void Verify(LocalStore parent, Action<int, bool> check)
    {
        var data = new LocalStore(Path.Combine(parent.Root, "updates-check-" + Guid.NewGuid().ToString("N")));
        var p = new UpdatePanel();
        p.Load(data.Root, true);
        foreach (var label in p.fields.Children.OfType<Label>())
        {
            check(947, label.Target is Control);
            check(948, AutomationProperties.GetName((Control)label.Target) == (string)label.Content);
        }
        p.frequency.SelectedIndex = 5;
        check(949, p.days.Text == "1" && p.days.Visibility == Visibility.Visible && p.frequency.SelectedIndex == 5);
        p.frequency.SelectedIndex = 2;
        check(950, p.Read().Days == 7 && p.frequency.SelectedIndex == 2);
        check(951, p.days.Visibility == Visibility.Collapsed);
        p.frequency.SelectedIndex = 5;
        p.days.Text = "9";
        check(952, p.frequency.SelectedIndex == 5 && p.Read().Days == 9);
        p.Load(data.Root, false);
        check(1105, p.sync.IsChecked == true);
        p.sync.IsChecked = false;
        p.sync.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        check(1106, !Sync.IsEnabled(data.Root));
        p.Load(data.Root, false);
        check(1107, p.sync.IsChecked == false);
        var review = new Review(new(110188, 2, 1), new(9735, 3135, 7468), 2816, 59089920, false, false, true);
        string id = new string('a', 64);
        string text = "";
        var cancelled = Approval(id, [review], s => { text = s; return false; });
        check(1100, text.Contains("待人工审核"));
        check(1101, text.Contains("IPv4 地址覆盖 +2816 / -59089920"));
        check(1102, cancelled == null);
        var action = Approval(id, [review], _ => true);
        check(1103, action?.Review == id);
        check(1104, action?.Confirmation == "UPDATE-LARGE-DELTA");
        p.summary.Text = Describe(new("已发布", [review], SyncFailed: true));
        check(1090, p.summary.Text.Contains("国内域名 110189"));
        check(1094, p.summary.Text.StartsWith("成功"));
        check(1095, p.summary.Text.Contains("Secret Gist 同步失败"));
        check(1092, Describe(new("已发布", [review], ChainSynced: true)).Contains("链式配置 · 已同步") &&
            !Describe(new("关联已变化", [])).Contains("已同步"));
        check(1093, Describe(new("仅流量", [])).Contains("缓存用量"));
        foreach (var (state, expected) in new[] { ("关联已变化", "已跳过"), ("无变化", "已是最新"), ("已发布", "成功"), ("仅流量", "已是最新"), ("失败", "未完成"), ("已恢复", "已恢复") })
            check(1089, Describe(new(state, [])).StartsWith(expected));
        check(1089, Describe(new("已发布", [review with { Migration = true }])).StartsWith("已切换来源"));
        var at = new DateTimeOffset(2026, 12, 22, 13, 45, 0, TimeSpan.Zero);
        var timedText = Describe(new("已发布", [review], At: at));
        check(1143, timedText.StartsWith("成功（") && timedText.Contains(at.LocalDateTime.ToString("yyyy-MM-dd HH:mm")));
        var pendingDir = new LocalStore(Path.Combine(parent.Root, "updates-review-" + Guid.NewGuid().ToString("N")));
        var summaryBytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { reviews = new[] { review }, ids = new[] { "main" } });
        File.WriteAllBytes(Path.Combine(pendingDir.Root, "review-summary.json"), summaryBytes);
        File.WriteAllBytes(Path.Combine(pendingDir.Root, "review.json"), System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            Id = id,
            Fingerprint = new string('f', 64),
            Summary = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(summaryBytes))
        }));
        p.Load(pendingDir.Root, false);
        check(1144, p.PendingReview?.Id == id && p.summary.Text.Contains("待审核更新") && p.summary.Text.Contains("国内域名 110189"));
        var syncedText = Describe(new("已发布", [review], ChainSynced: true));
        var skippedText = Describe(new("关联已变化", []));
        check(1142, skippedText.StartsWith("已跳过") && !skippedText.Contains("已同步") &&
            syncedText.StartsWith("成功") && syncedText.Contains("链式配置 · 已同步") &&
            syncedText.Contains("+2 / -1") && syncedText.Contains("IP 条目 +3135 / -7468"));
    }
}
