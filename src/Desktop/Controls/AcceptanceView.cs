using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using NetworkManager.Core.Diagnostics;

namespace NetworkManager;

internal sealed class AcceptanceView : StackPanel
{
    readonly TextBlock state = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, FontSize = 14.5 };
    readonly TextBlock warning = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DarkRed, Margin = new Thickness(0, 4, 0, 0) };
    readonly Expander coverage = new() { Header = "历史验收范围", Visibility = Visibility.Collapsed, Margin = new Thickness(0, 10, 0, 0) };
    readonly TextBlock stages = new() { TextWrapping = TextWrapping.Wrap, LineHeight = 21 };
    readonly TextBlock loading = new() { Text = "正在读取配置、规则和验收记录…", Visibility = Visibility.Collapsed, Margin = new Thickness(0, 6, 0, 0), Foreground = new SolidColorBrush(Color.FromRgb(0x73, 0x72, 0x6B)) };
    readonly Button refresh = new() { Content = "刷新验收状态", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
    internal bool ShowRefreshButton
    {
        get => refresh.Visibility == Visibility.Visible;
        set => refresh.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }
    readonly Func<Task<LocalState>> read;
    Task? flight;
    bool again;
    int revision;
    LocalState? cache;
    public AcceptanceView(Func<Task<LocalState>> read)
    {
        this.read = read;
        if (Application.Current?.TryFindResource("SecondaryButton") is Style sec) refresh.Style = sec;
        Margin = new Thickness(0, 10, 0, 0);
        coverage.Content = stages;
        foreach (var child in new UIElement[] { state, warning, loading, refresh, coverage }) Children.Add(child);
        AutomationProperties.SetLiveSetting(loading, AutomationLiveSetting.Polite);
        refresh.Click += async (_, _) => await Refresh(true);
    }
    public void Invalidate()
    {
        coverage.Visibility = Visibility.Collapsed;
        revision++; cache = null; warning.Text = "";
        state.Text = "正在核对操作…"; state.Foreground = Brushes.DarkGoldenrod;
    }
    internal void ShowObservation(LocalState? next, bool hasPlan, bool pending)
    {
        revision++;
        if (next == null)
        {
            cache = null;
            coverage.Visibility = Visibility.Collapsed;
            state.Text = pending ? "请先处理未完成的恢复记录" : hasPlan ? "读取失败，状态待核实" : "未配置";
            state.Foreground = Brushes.DarkGoldenrod;
            warning.Text = "";
            return;
        }
        MainWindow.ShowAcceptance(next, state);
        ShowCoverage(next.Last);
        cache = next;
        warning.Text = "";
    }

    public Task Refresh(bool force = false)
    {
        if (flight is { IsCompleted: false }) { again |= force; return flight; }
        return flight = Collect();
    }
    async Task Collect()
    {
        do
        {
            again = false;
            int stamp = revision;
            loading.Visibility = warning.Text == "" ? Visibility.Visible : Visibility.Collapsed;
            refresh.IsEnabled = false;
            state.Foreground = Brushes.DarkGoldenrod;
            try
            {
                var next = await read().WaitAsync(TimeSpan.FromSeconds(15));
                if (stamp != revision) continue;
                if (next.Stale || next.Loading) { warning.Text = "本次读取未完成，状态待核实。"; continue; }
                ShowObservation(next, next.HasPlan, next.Pending.Length > 0);
            }
            catch
            {
                if (stamp == revision) warning.Text = cache == null ? "读取失败，请检查恢复记录。" :
                    $"当前显示上次成功读取的状态（{cache.ReadAt.LocalDateTime:HH:mm:ss}），请重试。";
            }
            finally { loading.Visibility = Visibility.Collapsed; refresh.IsEnabled = true; }
        } while (again);
    }
    void ShowCoverage(AuditRun? run)
    {
        bool full = run?.Coverage() == Coverage.Full;
        coverage.Visibility = run == null ? Visibility.Collapsed : Visibility.Visible;
        if (run?.Id != cache?.Last?.Id || !full) coverage.IsExpanded = !full;
        stages.Text = run == null ? "" : (full ? "" : "不代表完整网络验收。\n") +
            string.Join("\n", Enum.GetValues<Stage>().Where(s => s != Stage.Connectivity || run.Coverage() == Coverage.Connectivity).Select(stage =>
            {
                if (stage == Stage.Ipv6) return "复查 IPv6 · " + (run.Ipv6Restored ? "已恢复" : "待核实");
                var found = run.Reports.Where(r => r.Stage == stage).ToArray();
                return Lab.Label(stage) + " · " + (found.Length == 0 ? "未测试" :
                    found.Length != 1 ? "待核实" : found[0].Passed ? "通过" : "未通过");
            }));
    }
    internal static async Task Verify(LocalState fixture, Action<int, bool> check)
    {
        int reads = 0;
        var pending = new TaskCompletionSource<LocalState>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<LocalState> Read() { reads++; return reads == 2 ? Task.FromResult(fixture) : pending.Task; }
        var view = new AcceptanceView(Read);
        var first = view.Refresh();
        check(388, view.loading.Visibility == Visibility.Visible);
        check(392, AutomationProperties.GetLiveSetting(view.loading) == AutomationLiveSetting.Polite);
        check(393, view.loading.Text.Contains("规则") && view.loading.Text.Contains("验收"));
        check(368, first == view.Refresh());
        view.Invalidate();
        var second = view.Refresh(true);
        var third = view.Refresh(true);
        check(369, reads == 1 && second == third);
        pending.SetResult(fixture with { Configured = false });
        await first;
        check(370, reads == 2);
        check(371, view.cache == fixture && view.state.Text.Contains("通过"));
        check(985, !view.coverage.IsExpanded);
        view.ShowCoverage(fixture.Last! with { Reports = fixture.Last!.Reports[..1] });
        check(985, view.coverage.IsExpanded);
        check(986, view.stages.Text.Contains("不代表完整网络验收"));
        check(987, view.stages.Text.Contains("未测试"));
        view.ShowCoverage(null);
        check(1076, view.coverage.Visibility == Visibility.Collapsed);
        check(375, view.cache == fixture);
        check(394, view.loading.Visibility == Visibility.Collapsed);
        check(395, reads == 2);
        pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        pending.SetException(new System.IO.IOException("sensitive fixture"));
        await view.Refresh();
        check(383, view.warning.Text != "");
        check(397, ReferenceEquals(view.cache, fixture));
        check(398, view.warning.Text.Contains("上次成功读取"));
        check(399, view.refresh.IsEnabled);
        check(400, view.loading.Visibility == Visibility.Collapsed);
        check(401, view.warning.Text.Contains(fixture.ReadAt.LocalDateTime.ToString("HH:mm:ss")) && !view.warning.Text.Contains("sensitive"));
        pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovery = view.Refresh(true);
        check(402, view.loading.Visibility == Visibility.Collapsed && view.warning.Text != "");
        pending.SetResult(fixture); await recovery;
        check(385, view.warning.Text == "");
        check(403, view.warning.Text == "");
        pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        pending.SetResult(fixture with { Stale = true });
        await view.Refresh();
        check(384, view.warning.Text != "");
        check(389, view.loading.Visibility == Visibility.Collapsed);
        check(390, view.warning.Text.Contains("本次读取未完成"));
        check(391, reads == 5);
        var freshFail = new AcceptanceView(() => Task.FromException<LocalState>(new System.IO.IOException("raw-secret-437")));
        await freshFail.Refresh();
        check(437, freshFail.cache == null && freshFail.warning.Text.Contains("读取失败") &&
            !freshFail.warning.Text.Contains("raw-secret-437") && !freshFail.state.Text.Contains("通过") &&
            ReferenceEquals(view.cache, fixture) && view.warning.Text.Contains("本次读取未完成"));
    }
}
