using System.Diagnostics;
using System.Windows.Threading;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using NetworkManager.Core;
using NetworkManager.Core.Diagnostics;
using NetworkManager.Core.Recovery;

namespace NetworkManager;

internal sealed class JobDock : StackPanel
{
    readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) };
    readonly TextBlock detail = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6), FontSize = 13, Foreground = new SolidColorBrush(Color.FromRgb(0x47, 0x55, 0x69)) };
    readonly ProgressBar bar = new() { Height = 7, Maximum = 100, Margin = new Thickness(0, 0, 0, 8) };
    readonly ScrollViewer events = new() { Height = 68, Margin = new Thickness(0, 0, 0, 8) };
    readonly TextBlock lines = new() { FontSize = 12.5, LineHeight = 19, Foreground = new SolidColorBrush(Color.FromRgb(0x33, 0x41, 0x55)) };
    readonly ScrollViewer log = new() { Height = 110, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
    readonly TextBlock output = new() { FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"), FontSize = 12 };
    readonly Expander more = new() { Header = "任务日志" };
    static readonly TimeSpan Retry = TimeSpan.FromSeconds(3);
    readonly Stopwatch elapsed = new();
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    string caption = "";
    bool tracking;
    void ShowStatus(string value)
    {
        caption = value;
        status.Text = $"{caption} · 已用时 {(long)elapsed.Elapsed.TotalSeconds} 秒";
    }
    public JobDock()
    {
        timer.Tick += (_, _) => ShowStatus(caption);
        Visibility = Visibility.Collapsed;
        Margin = new Thickness(24, 0, 24, 16);
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        events.Content = lines;
        log.Content = output;
        more.Content = log;
        foreach (var child in new UIElement[] { status, detail, bar, events, more }) Children.Add(child);
    }
    void Begin(bool admin)
    {
        Visibility = Visibility.Visible;
        more.IsExpanded = false;
        elapsed.Restart();
        ShowStatus(admin ? "等待管理员授权" : "正在启动任务");
        status.Foreground = Brushes.DarkGoldenrod;
        output.Text = detail.Text = "";
        lines.Text = caption;
        bar.Value = 0;
        bar.IsIndeterminate = true;
    }
    static void Replace(ScrollViewer viewer, TextBlock text, string next)
    {
        if (next == text.Text) return;
        double top = viewer.VerticalOffset, left = viewer.HorizontalOffset;
        bool follow = viewer.ScrollableHeight - top < 1;
        text.Text = next;
        viewer.UpdateLayout();
        viewer.ScrollToHorizontalOffset(left);
        if (follow) viewer.ScrollToBottom(); else viewer.ScrollToVerticalOffset(top);
    }
    static string Label(ApplyStage stage) => stage switch
    {
        ApplyStage.Preflight => "检查客户端与系统环境",
        ApplyStage.Compile => "生成并校验配置",
        ApplyStage.Baseline => "核对恢复基线与快照",
        ApplyStage.Guard => "准备客户端与恢复看护",
        ApplyStage.Client => "加载并写入客户端配置",
        ApplyStage.System => "应用系统设置",
        ApplyStage.Firewall => "配置防火墙与重启客户端",
        ApplyStage.Verify => "复核本机配置",
        ApplyStage.Publish => "提交配置记录",
        ApplyStage.Acceptance => "执行网络验收",
        _ => throw new InvalidDataException()
    };
    void Render(Job job, Progress[] steps, string console, DateTimeOffset now, ApplyStage[] stages)
    {
        var state = job.Resolve(now, _ => true);
        status.Foreground = state == JobState.Success ? Brushes.DarkGreen : Brushes.DarkGoldenrod;
        ShowStatus(state switch
        {
            JobState.Running => "执行中", JobState.Success => "任务完成", JobState.Failed => "任务失败",
            JobState.Cancelled => "已取消", _ => "结果待核实"
        });
        var rows = stages.Select(Label).ToList();
        int count = Enum.GetValues<ApplyStage>().Length;
        if (steps.LastOrDefault() is { } step)
        {
            detail.Text = $"验收阶段 {step.Number} / {step.Total} · {Lab.Label(step.Stage)}";
            bar.IsIndeterminate = false;
            double fraction = (double)step.Completed / step.Total;
            bar.Value = stages.Length == 0 ? Math.Round(100 * fraction) : 100 * (count - 1 + fraction) / count;
            rows.AddRange(steps.Select(s => Lab.Label(s.Stage) + " · " +
                (s.Status == "running" ? "执行中" : s.Status == "passed" ? "通过" : "未通过")));
        }
        else if (stages.Length > 0)
        {
            int index = (int)stages[^1];
            detail.Text = $"配置阶段 {index + 1} / {count} · {Label(stages[^1])}";
            bar.IsIndeterminate = false;
            bar.Value = 100.0 * index / count;
        }
        if (rows.Count == 0) rows.Add(caption);
        Replace(events, lines, string.Join("\n", rows));
        if (job.EndEvent && state != JobState.Unverified)
            rows.Add($"任务记录耗时 {(long)((job.Finished ?? now) - job.Started).TotalSeconds} 秒（按终止记录计算）");
        if (console.Length > 0) rows.Add(console);
        Replace(log, output, string.Join("\n", rows));
    }
    void Interrupted()
    {
        status.Foreground = Brushes.DarkGoldenrod;
        ShowStatus("记录连接中断，结果待核实");
    }
    static (Job Job, Progress[] Steps, string Console, ApplyStage[] Stages)? Read(string root, Identity worker)
    {
        var records = new Records(root);
        var history = new JobHistory(root);
        Job? latest = null, audit = null;
        Progress[] steps = [];
        ApplyStage[] stages = [];
        foreach (var id in records.Recent(FolderKind.Jobs).Take(32))
        {
            Job job;
            try { job = history.Load(id); } catch (Exception e) when (e is IOException or InvalidDataException or JsonException) { continue; }
            if (job.Worker != worker) continue;
            latest ??= job;
            var events = records.Events(id);
            if (job.Action == Operation.Apply)
            {
                stages = events.Where(r => r["type"]?.ToString() == "apply-step")
                    .Select(r => Enum.TryParse<ApplyStage>(r["stage"]?.ToString(), out var stage) && Enum.IsDefined(stage)
                        ? (ApplyStage?)stage : null).OfType<ApplyStage>().ToArray();
            }
            if (audit != null) continue;
            steps = events.Where(r => r["type"]?.ToString() == "audit-step")
                .Select(r => r.Deserialize<Progress>()!).Where(p => p.Id == id && Enum.IsDefined(p.Stage) &&
                    p.Total is 1 or 7 && p.Number > 0 && p.Number <= p.Total && p.Completed >= 0 && p.Completed <= p.Total).ToArray();
            if (steps.Length > 0) audit = job;
        }
        var selected = audit ?? latest;
        return selected == null ? null : (selected, steps, records.Read(FolderKind.Jobs, selected.Id), stages);
    }
    public async Task<int> Track(string journalRoot, bool admin, Func<Action<Identity>, Task<int>> submit, bool applying = false)
    {
        if (tracking) throw new InvalidOperationException();
        tracking = true;
        Begin(admin);
        timer.Start();
        var ready = new TaskCompletionSource<Identity>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var work = submit(id => ready.TrySetResult(id));
            await Task.WhenAny(work, ready.Task);
            if (ready.Task.IsCompletedSuccessfully)
            {
                var worker = await ready.Task;
                ShowStatus("执行中");
                lines.Text = output.Text = applying ? "准备配置 · 检查订阅与规则来源" : "正在准备任务";
                while (true)
                {
                    bool done = work.IsCompleted;
                    try
                    {
                        var snapshot = await Task.Run(() => Read(journalRoot, worker));
                        if (snapshot is { } row) Render(row.Job, row.Steps, row.Console, DateTimeOffset.UtcNow, row.Stages);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        Interrupted();
                    }
                    if (done) break;
                    await Task.WhenAny(work, Task.Delay(Retry));
                }
            }
            int code = await work;
            status.Foreground = code == 0 ? Brushes.DarkGreen : Brushes.DarkGoldenrod;
            if (code == 0) bar.Value = 100;
            ShowStatus(LiveActions.Result(code));
            Replace(log, output, (output.Text.Length == 0 ? "" : output.Text + "\n") + status.Text);
            if (bar.IsIndeterminate) lines.Text = caption;
            return code;
        }
        catch
        {
            ShowStatus("结果待核实");
            if (bar.IsIndeterminate) lines.Text = caption;
            status.Foreground = Brushes.DarkGoldenrod;
            throw;
        }
        finally { timer.Stop(); elapsed.Stop(); bar.IsIndeterminate = false; tracking = false; }
    }

    internal static async Task Verify(Window owner, LocalStore store, Action<int, bool> check)
    {
        var dock = new JobDock();
        var window = new Window { Owner = owner, Content = dock, Width = 420, Height = 410, Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            dock.Begin(true);
            check(884, dock.status.Text.Contains("等待管理员授权"));
            var now = DateTimeOffset.UtcNow;
            var id = Guid.NewGuid();
            var job = new Job(id, Operation.Audit, Identity.Current(), now.AddMinutes(-1), now, null, null, true, false, false);
            var step = new Progress(id, Stage.NodeOutage, 2, 7, 1, "running");
            var steps = Enumerable.Repeat(step, 40).ToArray();
            string text = string.Join("\n", Enumerable.Repeat("阶段输出" + new string('x', 120), 50));
            dock.more.IsExpanded = true;
            dock.Interrupted();
            check(359, dock.status.Text.Contains("连接中断"));
            dock.Render(job, steps, text, now, []);
            check(361, !dock.status.Text.Contains("连接中断"));
            check(885, !dock.status.Text.Contains("授权"));
            check(886, dock.detail.Text.Contains("验收阶段 2 / 7"));
            check(887, dock.bar.Value == 14);
            check(888, dock.output.Text.Contains("阶段输出"));
            var log = dock.log;
            window.UpdateLayout();
            log.ScrollToVerticalOffset(180); log.ScrollToHorizontalOffset(24); dock.events.ScrollToVerticalOffset(90);
            window.UpdateLayout();
            dock.Render(job, [..steps, step], text + "\n增加", now, []);
            window.UpdateLayout();
            check(373, ReferenceEquals(log, dock.more.Content) && dock.more.IsExpanded);
            check(876, dock.more.IsExpanded);
            check(877, Math.Abs(log.VerticalOffset - 180) < 1);
            check(878, Math.Abs(log.HorizontalOffset - 24) < 1);
            check(879, Math.Abs(dock.events.VerticalOffset - 90) < 1);
            log.ScrollToBottom(); window.UpdateLayout();
            var end = job with { Finished = now, EndEvent = true, Exit = 0 };
            dock.Render(end, steps, text + "\n增加\n完成", now.AddDays(1), []); window.UpdateLayout();
            check(880, log.ScrollableHeight > 0 && log.ScrollableHeight - log.VerticalOffset < 1);
            check(889, dock.output.Text.Contains("60 秒") && dock.output.Text.Contains("按终止记录计算"));
            dock.Begin(false);
            check(881, !dock.more.IsExpanded && dock.output.Text == "" && dock.status.Text.Contains("已用时 0 秒"));
            dock.Render(end with { Exit = null }, [], "", now, []);
            check(882, dock.status.Text.Contains("结果待核实") && dock.status.Text.Contains("已用时"));
            check(883, dock.status.Foreground == Brushes.DarkGoldenrod);
            check(360, Retry.TotalSeconds == 3);
            var isolated = new LocalStore(Path.Combine(store.Root, "dock-" + Guid.NewGuid().ToString("N")));
            var records = new Records(isolated.Root);
            new JobHistory(isolated.Root).Begin(id, Operation.Audit, job.Started, true);
            records.Event(step);
            new JobHistory(isolated.Root).Begin(Guid.NewGuid(), Operation.Apply, job.Started, true);
            var found = Read(isolated.Root, job.Worker);
            check(362, found?.Item1.Id == id && found.Value.Item2.Single() == step &&
                Read(isolated.Root, job.Worker with { Birth = job.Worker.Birth + 1 }) == null);
            var applyId = records.Recent(FolderKind.Jobs).Single(other => other != id);
            var path = Path.Combine(records.Folder(FolderKind.Jobs), applyId.ToString("N"), "events.jsonl");
            foreach (var stage in Enum.GetValues<ApplyStage>())
                File.AppendAllText(path, JsonSerializer.Serialize(new { type = "apply-step", stage = stage.ToString() }) + "\n");
            var combined = Read(isolated.Root, job.Worker)!.Value;
            dock.Render(new JobHistory(isolated.Root).Load(applyId), [], "", now, combined.Stages[..6]);
            if (dock.bar.Value != 50 || !dock.detail.Text.Contains("配置阶段 6 / 10") ||
                !dock.lines.Text.Contains("应用系统设置") || !dock.output.Text.Contains("检查客户端"))
                throw new InvalidDataException("Missing deployment progress");
            dock.Render(combined.Job, combined.Steps, "", now, combined.Stages);
            if (dock.bar.Value <= 90 || !dock.lines.Text.Contains("应用系统设置") || !dock.detail.Text.Contains("验收阶段"))
                throw new InvalidDataException("Missing progress during acceptance");
            var held = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var run = dock.Track(store.Root, false, callback => { callback(Identity.Current()); return held.Task; });
            bool refused = false;
            try { await dock.Track(store.Root, false, _ => Task.FromResult(0)); } catch (InvalidOperationException) { refused = true; }
            check(358, refused && dock.tracking);
            held.SetResult(0);
            check(367, await run == 0 && !dock.tracking);
            int submissions = 0;
            try
            {
                await dock.Track(isolated.Root, false, _ => { submissions++; return Task.FromException<int>(new UnauthorizedAccessException()); });
            }
            catch (UnauthorizedAccessException) { }
            check(364, dock.status.Text.Contains("待核实") && !dock.tracking);
            check(365, submissions == 1 && !dock.tracking);
            var cleanStart = new LocalStore(Path.Combine(store.Root, "dock-fail-" + Guid.NewGuid().ToString("N")));
            bool startFailed = false;
            try { await dock.Track(cleanStart.Root, false, _ => Task.FromException<int>(new InvalidOperationException("start-fail"))); }
            catch (InvalidOperationException) { startFailed = true; }
            check(485, startFailed && !dock.tracking && dock.status.Text.Contains("待核实") &&
                new Records(cleanStart.Root).Recent(FolderKind.Jobs).Length == 0);
            var lifeStore = new LocalStore(Path.Combine(store.Root, "dock-life-" + Guid.NewGuid().ToString("N")));
            var lifeId = Guid.NewGuid();
            var lifeHistory = new JobHistory(lifeStore.Root);
            lifeHistory.Begin(lifeId, Operation.Audit, now.AddSeconds(-30), true);
            new Records(lifeStore.Root).Event(new Progress(lifeId, Stage.NodeOutage, 2, 7, 1, "running"));
            var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var lifeTask = dock.Track(lifeStore.Root, false, cb => { cb(Identity.Current()); return gate.Task; });
            for (int n = 0; n < 50 && !dock.tracking; n++) await Task.Delay(1);
            bool concurrentBlocked = false;
            try { await dock.Track(lifeStore.Root, false, _ => Task.FromResult(0)); } catch (InvalidOperationException) { concurrentBlocked = true; }
            for (int n = 0; n < 30 && dock.status.Text.Contains("已用时 0 秒"); n++) await Task.Delay(100);
            check(486, concurrentBlocked && dock.tracking && dock.timer.IsEnabled &&
                dock.status.Text.Contains("已用时") && !dock.status.Text.Contains("已用时 0 秒"));
            var lifeEnded = DateTimeOffset.UtcNow;
            var lifeDir = Path.Combine(new Records(lifeStore.Root).Folder(FolderKind.Jobs), lifeId.ToString("N"));
            var lifeLoaded = lifeHistory.Load(lifeId);
            File.WriteAllBytes(Path.Combine(lifeDir, "status.json"), JsonSerializer.SerializeToUtf8Bytes(new { state = "success", finished = lifeEnded }));
            File.WriteAllBytes(Path.Combine(lifeDir, "job.json"), JsonSerializer.SerializeToUtf8Bytes(lifeLoaded with { Finished = lifeEnded, Heartbeat = lifeEnded, EndEvent = true, Exit = 0, Cancelled = false }));
            gate.SetResult(0);
            int exitCode = await lifeTask;
            check(487, exitCode == 0 && !dock.tracking && !dock.bar.IsIndeterminate &&
                dock.status.Text.Contains("操作完成") && dock.status.Text.Contains("已用时") && !dock.timer.IsEnabled && dock.bar.Value == 100);
            int cancelCode = await dock.Track(cleanStart.Root, false, _ => Task.FromResult(3));
            check(328, cancelCode == 3 && !dock.tracking && dock.status.Text.StartsWith("已取消。") &&
                dock.status.Text.Contains("已用时") && !dock.timer.IsEnabled && dock.bar.Value == 0);
        }
        finally { window.Close(); }
    }
}
