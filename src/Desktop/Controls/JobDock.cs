using System.Diagnostics;
using static NetworkManager.JobDisplay;
using Entry = NetworkManager.JobDisplay.Entry;
using System.Windows.Threading;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using NetworkManager.Core;
using NetworkManager.Core.Diagnostics;
using NetworkManager.Core.Recovery;
using Path = System.IO.Path;

namespace NetworkManager;

internal sealed class JobDock : StackPanel
{
    readonly Ellipse statusDot = new() { Width = 10, Height = 10, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 9, 0) };
    readonly TextBlock statusIcon = new() { FontSize = 13, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0), Visibility = Visibility.Collapsed };
    readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, FontSize = 14.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    readonly Border elapsedPill = new() { CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock elapsedText = new() { FontSize = 12, FontWeight = FontWeights.Medium };
    readonly Border percentPill = new() { CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
    readonly TextBlock percentText = new() { FontSize = 12, FontWeight = FontWeights.SemiBold };
    readonly ProgressBar bar = new() { Height = 8, Maximum = 100, Margin = new Thickness(0, 10, 0, 8) };
    readonly TextBlock detail = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8), FontSize = 12.5 };
    readonly ScrollViewer stepsScroll = new() { MaxHeight = 152, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    readonly StackPanel stepsList = new();
    readonly Border errorBanner = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 0) };
    readonly TextBlock errorText = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, LineHeight = 19 };

    static readonly TimeSpan Retry = TimeSpan.FromSeconds(1);
    static readonly Brush Carbon = FrozenBrush(0x18, 0x18, 0x1B);
    static readonly Brush Ink = FrozenBrush(0x14, 0x14, 0x13);
    static readonly Brush Secondary = FrozenBrush(0x52, 0x52, 0x4C);
    static readonly Brush Muted = FrozenBrush(0x73, 0x72, 0x6B);
    static readonly Brush SuccessFg = FrozenBrush(0x15, 0x70, 0x42);
    static readonly Brush WarnFg = FrozenBrush(0x8A, 0x5A, 0x00);
    static readonly Brush DangerFg = FrozenBrush(0xB4, 0x23, 0x18);
    static readonly Brush DangerBar = FrozenBrush(0xC0, 0x2B, 0x20);
    static readonly Brush ActiveRowBg = FrozenBrush(0xF0, 0xEF, 0xEA);
    static readonly Brush ActiveRowBorder = FrozenBrush(0xDC, 0xDA, 0xD2);
    static readonly Brush PillBg = FrozenBrush(0xF3, 0xF2, 0xEE);
    static readonly Brush PillBorder = FrozenBrush(0xE0, 0xDE, 0xD6);
    static readonly Brush PendingDot = FrozenBrush(0xC4, 0xC1, 0xB7);

    readonly Stopwatch elapsed = new();
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    string caption = "";
    string activeTaskLabel = "";
    bool tracking;
    string phase = "";
    string errorMessage = "";
    TimeSpan changed;
    DateTimeOffset? phaseStart;
    List<Entry> lastEntries = [];
    bool lastIsApply;
    bool lastIsFinished;

    static Brush FrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    internal void Reset()
    {
        if (tracking) return;
        Visibility = Visibility.Collapsed;
        UiMotion.StopPulse(statusDot);
        status.Text = detail.Text = errorText.Text = errorMessage = "";
        elapsedText.Text = percentText.Text = "";
        percentPill.Visibility = Visibility.Collapsed;
        errorBanner.Visibility = Visibility.Collapsed;
        stepsList.Children.Clear();
        lastEntries = [];
        lastIsApply = false;
        lastIsFinished = false;
        bar.Tag = null;
        bar.IsIndeterminate = false;
        bar.Value = 0;
        bar.Foreground = Carbon;
    }

    void UpdatePhase()
    {
        var parts = new List<string>(3);
        if (phase.Length > 0) parts.Add(phase);
        if (phaseStart is { } start) parts.Add("本步骤 " + Duration(DateTimeOffset.UtcNow - start));
        if (!lastIsFinished && elapsed.Elapsed - changed >= TimeSpan.FromSeconds(30))
            parts.Add("当前步骤耗时较长，仍在正常运行，请勿重复提交");
        detail.Text = string.Join("   ·   ", parts);
    }

    void ShowStatus(string value)
    {
        caption = value;
        status.Text = caption;
        elapsedText.Text = $"已用时 {Duration(elapsed.Elapsed)}";
    }

    void SetPercent(double value, bool visible)
    {
        percentPill.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (visible) percentText.Text = $"{Math.Clamp((int)Math.Round(value), 0, 100)}%";
    }

    void SetError(string message)
    {
        errorMessage = message;
        if (string.IsNullOrWhiteSpace(message))
        {
            errorBanner.Visibility = Visibility.Collapsed;
            errorText.Text = "";
        }
        else
        {
            errorText.Text = message;
            errorBanner.Visibility = Visibility.Visible;
        }
    }

    void SetIndicatorRunning(bool running, string glyph = "", Brush? color = null)
    {
        if (running)
        {
            statusIcon.Visibility = Visibility.Collapsed;
            statusDot.Visibility = Visibility.Visible;
            statusDot.Fill = color ?? Carbon;
            UiMotion.StartPulse(statusDot);
        }
        else
        {
            UiMotion.StopPulse(statusDot);
            statusDot.Visibility = Visibility.Collapsed;
            statusIcon.Visibility = Visibility.Visible;
            statusIcon.Text = glyph;
            statusIcon.Foreground = color ?? SuccessFg;
        }
    }

    public JobDock()
    {
        timer.Tick += (_, _) =>
        {
            elapsedText.Text = $"已用时 {Duration(elapsed.Elapsed)}";
            UpdatePhase();
            if (!lastIsFinished && lastEntries.Count > 0)
                RenderSteps(lastEntries, DateTimeOffset.UtcNow, lastIsApply, false);
        };
        Visibility = Visibility.Collapsed;
        Margin = new Thickness(24, 0, 24, 16);
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);

        // Header row: pulsing dot / icon + status title | percent pill + elapsed pill
        var header = new DockPanel { LastChildFill = true };
        elapsedPill.Background = PillBg;
        elapsedPill.BorderBrush = PillBorder;
        elapsedText.Foreground = Secondary;
        elapsedPill.Child = elapsedText;
        DockPanel.SetDock(elapsedPill, Dock.Right);
        header.Children.Add(elapsedPill);

        percentPill.Background = ActiveRowBg;
        percentPill.BorderBrush = ActiveRowBorder;
        percentText.Foreground = Carbon;
        percentPill.Child = percentText;
        DockPanel.SetDock(percentPill, Dock.Right);
        header.Children.Add(percentPill);

        var titleWrap = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        statusDot.Fill = Carbon;
        titleWrap.Children.Add(statusDot);
        titleWrap.Children.Add(statusIcon);
        status.Foreground = Ink;
        titleWrap.Children.Add(status);
        header.Children.Add(titleWrap);

        detail.Foreground = Secondary;
        stepsScroll.Content = stepsList;

        if (Application.Current?.TryFindResource("AlertCard") is Style alertStyle)
            errorBanner.Style = alertStyle;
        else
        {
            errorBanner.Background = FrozenBrush(0xFD, 0xEC, 0xEA);
            errorBanner.BorderBrush = FrozenBrush(0xF2, 0xC9, 0xC5);
            errorBanner.BorderThickness = new Thickness(1);
            errorBanner.CornerRadius = new CornerRadius(10);
            errorBanner.Padding = new Thickness(12, 9, 12, 9);
        }
        errorBanner.Padding = new Thickness(14, 10, 14, 10);
        errorText.Foreground = DangerFg;
        errorBanner.Child = errorText;

        foreach (var child in new UIElement[] { header, bar, detail, stepsScroll, errorBanner })
            Children.Add(child);
    }

    void Begin(bool admin, string? taskLabel = null)
    {
        Reset();
        activeTaskLabel = taskLabel ?? "";
        Visibility = Visibility.Visible;
        changed = TimeSpan.Zero;
        phaseStart = null;
        phase = "";
        lastIsFinished = false;
        detail.Foreground = Secondary;
        bar.Foreground = Carbon;
        bar.Tag = "Running";
        bar.Value = 0;
        bar.IsIndeterminate = true;
        SetPercent(0, false);
        SetError("");
        elapsed.Restart();
        string waiting = admin
            ? (activeTaskLabel.Length > 0 ? $"等待管理员授权 · {activeTaskLabel}" : "等待管理员授权")
            : (activeTaskLabel.Length > 0 ? $"正在启动 · {activeTaskLabel}" : "正在启动任务");
        ShowStatus(waiting);
        status.Foreground = Ink;
        SetIndicatorRunning(true, color: WarnFg);
        detail.Text = admin ? "请在弹出的 Windows 授权窗口中点击「是」继续。" : "正在准备执行环境…";
        RenderSteps([new Entry(waiting, DateTimeOffset.UtcNow, null, "running")], DateTimeOffset.UtcNow, false, false);
    }

    void RenderSteps(List<Entry> entries, DateTimeOffset now, bool showUpcomingApply, bool finished)
    {
        bool follow = stepsScroll.ScrollableHeight - stepsScroll.VerticalOffset < 8;
        double oldOffset = stepsScroll.VerticalOffset;
        stepsList.Children.Clear();

        var allRows = new List<(Entry Row, bool Upcoming)>(entries.Count + 10);
        foreach (var e in entries) allRows.Add((e, false));

        if (showUpcomingApply && !finished)
        {
            var seen = entries.Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var stage in Enum.GetValues<ApplyStage>())
            {
                string label = Label(stage);
                if (!seen.Contains(label))
                    allRows.Add((new Entry(label, null, null, "pending"), true));
            }
        }

        FrameworkElement? activeVisual = null;
        foreach (var (row, upcoming) in allRows)
        {
            bool isRunning = row.Status == "running" && !finished;
            bool isFailed = row.Status is "failed" or "stopped";
            bool isPassed = row.Status == "passed";
            bool isCancelled = row.Status == "cancelled";

            var rowGrid = new DockPanel { LastChildFill = true };

            var end = row.End ?? (isRunning ? now : null);
            string dur = row.At is { } start && end is { } fin && fin >= start ? Duration(fin - start) : "";
            var rightText = new TextBlock
            {
                Text = isRunning ? (dur.Length > 0 ? dur : "进行中") : isFailed ? "未通过" : isCancelled ? "已取消" : upcoming ? "待执行" : dur,
                FontSize = 11.5,
                Foreground = isFailed ? DangerFg : isRunning ? Carbon : upcoming ? PendingDot : Muted,
                FontWeight = isRunning || isFailed ? FontWeights.SemiBold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0)
            };
            DockPanel.SetDock(rightText, Dock.Right);
            rowGrid.Children.Add(rightText);

            UIElement marker;
            if (isRunning)
            {
                var dot = new Ellipse { Width = 7, Height = 7, Fill = Carbon, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(3, 0, 9, 0) };
                UiMotion.StartPulse(dot);
                marker = dot;
            }
            else
            {
                marker = new TextBlock
                {
                    Text = isPassed ? "✓" : isFailed ? "×" : isCancelled ? "–" : "○",
                    FontSize = isPassed ? 12 : 11.5,
                    FontWeight = FontWeights.Bold,
                    Foreground = isPassed ? SuccessFg : isFailed ? DangerFg : isCancelled ? WarnFg : PendingDot,
                    Width = 18,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 2, 0)
                };
            }
            DockPanel.SetDock(marker, Dock.Left);
            rowGrid.Children.Add(marker);

            rowGrid.Children.Add(new TextBlock
            {
                Text = row.Name,
                FontSize = 12.5,
                FontWeight = isRunning || isFailed ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = isFailed ? DangerFg : isRunning ? Ink : upcoming ? Muted : Secondary,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            });

            var container = new Border
            {
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(8, 4.5, 9, 4.5),
                Margin = new Thickness(0, 1.5, 0, 1.5),
                Background = isRunning ? ActiveRowBg : isFailed ? FrozenBrush(0xFD, 0xEC, 0xEA) : Brushes.Transparent,
                BorderBrush = isRunning ? ActiveRowBorder : isFailed ? FrozenBrush(0xF2, 0xC9, 0xC5) : Brushes.Transparent,
                BorderThickness = isRunning || isFailed ? new Thickness(1) : new Thickness(0),
                Child = rowGrid
            };
            stepsList.Children.Add(container);
            if (isRunning) activeVisual = container;
        }

        stepsScroll.UpdateLayout();
        if (follow)
        {
            if (activeVisual != null) activeVisual.BringIntoView();
            else stepsScroll.ScrollToBottom();
        }
        else stepsScroll.ScrollToVerticalOffset(oldOffset);
    }

    void Render(Job job, Progress[] steps, DateTimeOffset now, ApplyStage[] stages,
        List<Entry>? timeline = null, (int Number, int Total, string Label)? restoreStep = null,
        (int Number, int Total, string Label)? jobStep = null)
    {
        var state = job.Resolve(now, _ => true);
        bool running = state == JobState.Running;
        lastIsFinished = !running;
        lastIsApply = job.Action == Operation.Apply || stages.Length > 0;

        string taskPrefix = activeTaskLabel.Length > 0 ? activeTaskLabel + " · " : "";
        if (state == JobState.Success)
        {
            status.Foreground = SuccessFg;
            SetIndicatorRunning(false, "✓", SuccessFg);
            ShowStatus(taskPrefix + "已完成");
        }
        else if (state == JobState.Failed)
        {
            status.Foreground = DangerFg;
            SetIndicatorRunning(false, "×", DangerFg);
            ShowStatus(taskPrefix + "未完成");
        }
        else if (state == JobState.Cancelled)
        {
            status.Foreground = WarnFg;
            SetIndicatorRunning(false, "–", WarnFg);
            ShowStatus(taskPrefix + "已取消");
        }
        else if (running)
        {
            status.Foreground = Ink;
            SetIndicatorRunning(true, color: Carbon);
            ShowStatus(activeTaskLabel.Length > 0 ? $"正在执行 · {activeTaskLabel}" : "执行中");
        }
        else
        {
            status.Foreground = WarnFg;
            SetIndicatorRunning(false, "!", WarnFg);
            ShowStatus(taskPrefix + "结果待核实");
        }

        bar.Tag = running ? "Running" : null;
        int count = Enum.GetValues<ApplyStage>().Length;
        double? nextProgress = null;
        string nextPhase = phase;

        if (steps.LastOrDefault() is { } step)
        {
            nextPhase = $"验收阶段 {step.Number} / {step.Total} · {Lab.Label(step.Stage)}";
            double fraction = (double)step.Completed / step.Total;
            nextProgress = stages.Length == 0 ? Math.Round(100 * fraction) : 100 * (count - 1 + fraction) / count;
        }
        else if (stages.Length > 0)
        {
            int index = (int)stages[^1];
            nextPhase = $"配置阶段 {index + 1} / {count} · {Label(stages[^1])}";
            nextProgress = 100.0 * index / count;
        }
        else if (restoreStep is { Total: > 0 } rs)
        {
            nextPhase = $"恢复步骤 {rs.Number} / {rs.Total} · {rs.Label}";
            nextProgress = Math.Round(100.0 * Math.Max(0, rs.Number - 1) / rs.Total);
        }
        else if (jobStep is { Total: > 0 } js)
        {
            nextPhase = $"步骤 {js.Number} / {js.Total} · {js.Label}";
            nextProgress = Math.Round(100.0 * Math.Max(0, js.Number - 1) / js.Total);
        }

        if (nextProgress is { } pct)
        {
            bar.IsIndeterminate = false;
            UiMotion.AnimateProgress(bar, pct);
            SetPercent(pct, true);
        }

        var rows = timeline ?? (stages.Length > 0 ? stages.Select(s => new Entry(Label(s), null, null, "passed")).ToList() : []);
        if (rows.Count > 0)
        {
            var current = rows[^1];
            if (phase != nextPhase || phaseStart != current.At) changed = elapsed.Elapsed;
            phase = nextPhase;
            phaseStart = current.Status == "running" ? current.At : null;
            lastEntries = rows;
            UpdatePhase();
            RenderSteps(rows, now, lastIsApply, !running);
        }
        else
        {
            phase = nextPhase;
            detail.Text = nextPhase.Length > 0 ? nextPhase : caption;
            lastEntries = [new Entry(caption, null, null, running ? "running" : state == JobState.Success ? "passed" : "stopped")];
            RenderSteps(lastEntries, now, lastIsApply, !running);
        }

        if (state is JobState.Failed or JobState.Interrupted)
        {
            string reason = Reason(job.Failure);
            var failedEntry = rows.FirstOrDefault(r => r.Status is "failed" or "stopped");
            string where = failedEntry != null ? $"中断位置：{failedEntry.Name}" : "";
            SetError(string.Join("  ·  ", new[] { where, reason }.Where(s => s.Length > 0)));
        }
        else if (errorMessage.Length == 0)
        {
            SetError("");
        }
    }

    void Interrupted()
    {
        status.Foreground = WarnFg;
        SetIndicatorRunning(false, "!", WarnFg);
        ShowStatus("进度连接暂时中断，结果待核实");
    }

    static Progress? TryParseProgress(System.Text.Json.Nodes.JsonObject row)
    {
        try { return row.Deserialize<Progress>(); } catch (JsonException) { return null; }
    }

    sealed record Snapshot(
        Job Job,
        Progress[] Steps,
        ApplyStage[] Stages,
        List<Entry> Rows,
        (int Number, int Total, string Label)? RestoreStep,
        (int Number, int Total, string Label)? JobStep);

    static Snapshot? Read(string root, Identity worker) => new Feed().Read(root, worker);

    sealed class Feed
    {
        readonly Dictionary<Guid, Records.EventCursor> cursors = new();
        bool discover = true;
        internal bool Final { get; set; }
        internal Snapshot? Read(string root, Identity worker)
        {
            var records = new Records(root);
            var history = new JobHistory(root);
            Job? latest = null, audit = null;
            Progress[] steps = [];
            ApplyStage[] stages = [];
            List<Entry> applyRows = [], auditRows = [], otherRows = [];
            (int Number, int Total, string Label)? restoreStep = null, jobStep = null;
            var candidates = discover || Final ? records.Recent(FolderKind.Jobs).Take(32) : cursors.Keys.ToArray();
            foreach (var id in candidates)
            {
                Job job;
                try { job = history.Load(id); } catch (Exception e) when (e is IOException or InvalidDataException or JsonException) { continue; }
                if (job.Worker != worker) continue;
                latest ??= job;
                if (!cursors.TryGetValue(id, out var cursor)) cursors[id] = cursor = records.Follow(id);
                var events = cursor.Read();
                if (job.Action == Operation.Apply)
                {
                    applyRows = Timeline(job, events);
                    stages = events.Where(r => r["type"]?.ToString() == "apply-step")
                        .Select(r => Enum.TryParse<ApplyStage>(r["stage"]?.ToString(), out var stage) && Enum.IsDefined(stage)
                            ? (ApplyStage?)stage : null).OfType<ApplyStage>().ToArray();
                }
                else if (job.Action == Operation.Restore)
                {
                    otherRows = Timeline(job, events);
                    var lastRestore = events.LastOrDefault(r => r["type"]?.ToString() == "restore-step");
                    if (lastRestore != null &&
                        Enum.TryParse<Step>(lastRestore["step"]?.ToString(), out var rs) &&
                        int.TryParse(lastRestore["number"]?.ToString(), out int num) &&
                        int.TryParse(lastRestore["total"]?.ToString(), out int tot) && tot > 0)
                    {
                        restoreStep = (num, tot, Label(rs));
                    }
                }
                else if (job.Action is not (Operation.Audit or Operation.Verify))
                {
                    otherRows = Timeline(job, events);
                    var lastJob = events.LastOrDefault(r => r["type"]?.ToString() == "job-step");
                    if (lastJob != null &&
                        lastJob["label"]?.ToString() is { Length: > 0 } lbl &&
                        int.TryParse(lastJob["number"]?.ToString(), out int num) &&
                        int.TryParse(lastJob["total"]?.ToString(), out int tot) && tot > 0)
                    {
                        jobStep = (num, tot, lbl);
                    }
                }

                if (audit != null) continue;
                var parsed = events.Where(r => r["type"]?.ToString() == "audit-step")
                    .Select(TryParseProgress).OfType<Progress>().Where(p => p.Id == id && Enum.IsDefined(p.Stage) &&
                        p.Total is 1 or 7 && p.Number > 0 && p.Number <= p.Total && p.Completed >= 0 && p.Completed <= p.Total).ToArray();
                if (parsed.Length > 0)
                {
                    steps = parsed;
                    audit = job;
                    auditRows = Timeline(job, events);
                }
            }
            var selected = audit ?? latest;
            discover = selected == null || (audit == null && (latest!.Action is Operation.Audit or Operation.Verify ||
                stages.LastOrDefault() == ApplyStage.Acceptance));
            if (selected == null) return null;
            if (auditRows.Count > 0 && applyRows.Count > 0 && stages.Length > 0 && stages[^1] == ApplyStage.Acceptance)
                applyRows.RemoveAt(applyRows.Count - 1);
            List<Entry> combined = selected.Action == Operation.Apply || auditRows.Count > 0
                ? [..applyRows, ..auditRows]
                : otherRows;
            return new(selected, steps, stages, combined, restoreStep, jobStep);
        }
    }

    public async Task<int> Track(string journalRoot, bool admin, Func<Action<Identity>, Task<int>> submit, bool applying = false, string? taskLabel = null)
    {
        if (tracking) throw new InvalidOperationException();
        tracking = true;
        Begin(admin, taskLabel);
        timer.Start();
        var ready = new TaskCompletionSource<Identity>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            string reason = "";
            var work = submit(id => ready.TrySetResult(id));
            await Task.WhenAny(work, ready.Task);
            if (ready.Task.IsCompletedSuccessfully)
            {
                var worker = await ready.Task;
                changed = elapsed.Elapsed;
                ShowStatus(activeTaskLabel.Length > 0 ? $"正在执行 · {activeTaskLabel}" : "执行中");
                SetIndicatorRunning(true, color: Carbon);
                detail.Text = applying ? "准备配置 · 正在检查订阅与规则来源…" : "正在准备任务…";
                var feed = new Feed();
                while (true)
                {
                    bool done = work.IsCompleted;
                    try
                    {
                        feed.Final = done;
                        var snapshot = await Task.Run(() => feed.Read(journalRoot, worker));
                        if (snapshot is { } row)
                        {
                            reason = Reason(row.Job.Failure);
                            Render(row.Job, row.Steps, DateTimeOffset.UtcNow, row.Stages, row.Rows, row.RestoreStep, row.JobStep);
                            if (done && row.Rows.FirstOrDefault(x => x.Status is "failed" or "stopped") is { } failed)
                            {
                                detail.Text = "未通过 · " + failed.Name;
                                SetError($"中断步骤：{failed.Name}" + (reason.Length > 0 ? $"  ·  {reason}" : ""));
                            }
                        }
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
            timer.Stop();
            lastIsFinished = true;
            bar.Tag = null;
            bar.IsIndeterminate = false;

            if (code == 0)
            {
                bar.Foreground = SuccessFg;
                UiMotion.AnimateProgress(bar, 100);
                SetPercent(100, true);
                status.Foreground = SuccessFg;
                SetIndicatorRunning(false, "✓", SuccessFg);
                detail.Foreground = Secondary;
                detail.Text = phase.Length > 0 ? $"全部完成 · 最后步骤：{phase}" : "全部步骤已顺利完成";
                SetError("");
            }
            else if (code is 3 or 9 or 21)
            {
                bar.Foreground = WarnFg;
                status.Foreground = WarnFg;
                SetIndicatorRunning(false, "–", WarnFg);
                detail.Foreground = Secondary;
                detail.Text = phase;
                SetError("");
            }
            else
            {
                bar.Foreground = DangerBar;
                status.Foreground = DangerFg;
                detail.Foreground = DangerFg;
                SetIndicatorRunning(false, "×", DangerFg);
                if (!detail.Text.StartsWith("未通过") && phase.Length > 0) detail.Text = "中断步骤 · " + phase;
                string errText = LiveActions.Result(code) + (reason.Length > 0 ? $"（{reason}）" : "");
                SetError(errText);
            }

            ShowStatus(LiveActions.Result(code));
            if (lastEntries.Count > 0)
            {
                if (code == 0)
                    lastEntries = lastEntries.Select(e => e.Status == "running" ? e with { End = DateTimeOffset.UtcNow, Status = "passed" } : e).ToList();
                else if (code == 3)
                    lastEntries = lastEntries.Select(e => e.Status == "running" ? e with { End = DateTimeOffset.UtcNow, Status = "cancelled" } : e).ToList();
                RenderSteps(lastEntries, DateTimeOffset.UtcNow, lastIsApply, true);
            }
            return code;
        }
        catch
        {
            lastIsFinished = true;
            bar.Tag = null;
            bar.IsIndeterminate = false;
            ShowStatus("结果待核实");
            SetIndicatorRunning(false, "!", WarnFg);
            status.Foreground = WarnFg;
            SetError("任务连接异常中断，请刷新状态核对是否已完成。");
            throw;
        }
        finally
        {
            timer.Stop();
            elapsed.Stop();
            bar.Tag = null;
            bar.IsIndeterminate = false;
            tracking = false;
        }
    }

    internal static async Task Verify(Window owner, LocalStore store, Action<int, bool> check)
    {
        var dock = new JobDock();
        var window = new Window { Owner = owner, Content = dock, Width = 520, Height = 420, Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            dock.Begin(true, "一键配置");
            check(884, dock.status.Text.Contains("等待管理员授权") && dock.elapsedText.Text.Contains("已用时"));
            var now = DateTimeOffset.UtcNow;
            var id = Guid.NewGuid();
            var job = new Job(id, Operation.Audit, Identity.Current(), now.AddMinutes(-1), now, null, null, true, false, false);
            var step = new Progress(id, Stage.NodeOutage, 2, 7, 1, "running");
            var steps = Enumerable.Repeat(step, 40).ToArray();
            dock.Interrupted();
            check(359, dock.status.Text.Contains("中断"));
            dock.Render(job, steps, now, []);
            check(361, !dock.status.Text.Contains("中断"));
            check(885, !dock.status.Text.Contains("授权"));
            check(886, dock.detail.Text.Contains("验收阶段 2 / 7"));
            check(887, Math.Abs(dock.bar.Value - 14) < 0.5 && dock.percentText.Text == "14%");
            check(888, dock.stepsList.Children.Count > 0 && dock.Children.OfType<Expander>().Count() == 0);
            window.UpdateLayout();
            var end = job with { Finished = now, EndEvent = true, Exit = 0 };
            dock.Render(end, steps, now.AddDays(1), []);
            window.UpdateLayout();
            check(889, dock.status.Text.Contains("已完成") && dock.statusIcon.Text == "✓");
            dock.Begin(false);
            check(881, dock.elapsedText.Text.Contains("已用时 0 秒") && dock.errorBanner.Visibility == Visibility.Collapsed);
            dock.Render(end with { Exit = null }, [], now, []);
            check(882, dock.status.Text.Contains("结果待核实") && dock.elapsedText.Text.Contains("已用时"));
            check(883, dock.status.Foreground == WarnFg);
            check(360, Retry.TotalSeconds == 1);

            var isolated = new LocalStore(Path.Combine(store.Root, "dock-" + Guid.NewGuid().ToString("N")));
            var records = new Records(isolated.Root);
            new JobHistory(isolated.Root).Begin(id, Operation.Audit, job.Started, true);
            records.Event(step);
            new JobHistory(isolated.Root).Begin(Guid.NewGuid(), Operation.Apply, job.Started, true);
            var found = Read(isolated.Root, job.Worker);
            check(362, found?.Job.Id == id && found.Steps.Single() == step &&
                Read(isolated.Root, job.Worker with { Birth = job.Worker.Birth + 1 }) == null);
            var applyId = records.Recent(FolderKind.Jobs).Single(other => other != id);
            var path = Path.Combine(records.Folder(FolderKind.Jobs), applyId.ToString("N"), "events.jsonl");
            foreach (var stage in Enum.GetValues<ApplyStage>())
                File.AppendAllText(path, JsonSerializer.Serialize(new { type = "apply-step", stage = stage.ToString() }) + "\n");
            var combined = Read(isolated.Root, job.Worker)!;
            dock.Render(new JobHistory(isolated.Root).Load(applyId), [], now, combined.Stages[..6]);
            if (Math.Abs(dock.bar.Value - 50) > 0.5 || !dock.detail.Text.Contains("配置阶段 6 / 10"))
                throw new InvalidDataException("Missing deployment progress");
            dock.Render(combined.Job, combined.Steps, now, combined.Stages);
            if (dock.bar.Value <= 90 || !dock.detail.Text.Contains("验收阶段"))
                throw new InvalidDataException("Missing progress during acceptance");

            // Restore progress parsing & collapsed consecutive Write rows
            var restoreStore = new LocalStore(Path.Combine(store.Root, "dock-restore-" + Guid.NewGuid().ToString("N")));
            var restoreId = Guid.NewGuid();
            new JobHistory(restoreStore.Root).Begin(restoreId, Operation.Restore, job.Started, true);
            var rPath = Path.Combine(new Records(restoreStore.Root).Folder(FolderKind.Jobs), restoreId.ToString("N"), "events.jsonl");
            File.AppendAllText(rPath, JsonSerializer.Serialize(new { type = "restore-step", step = "Firewall", number = 2, total = 10, at = now }) + "\n");
            File.AppendAllText(rPath, JsonSerializer.Serialize(new { type = "restore-step", step = "Write", number = 3, total = 10, at = now }) + "\n");
            File.AppendAllText(rPath, JsonSerializer.Serialize(new { type = "restore-step", step = "Write", number = 4, total = 10, at = now }) + "\n");
            var restoreSnap = Read(restoreStore.Root, job.Worker)!;
            check(363, restoreSnap.RestoreStep is { Number: 4, Total: 10 } && restoreSnap.Rows.Count == 2);

            var safe = SafeLog(combined.Job, records.Events(id));
            if (!safe.Contains("完整验收") || !safe.Contains(Lab.Label(step.Stage))) throw new InvalidDataException("Job summary");
            if (Duration(TimeSpan.FromSeconds(65)) != "1 分 5 秒") throw new InvalidDataException("Duration formatting");

            var emptyId = Guid.NewGuid();
            Directory.CreateDirectory(Path.Combine(records.Folder(FolderKind.Jobs), emptyId.ToString("N")));
            if (new Records(isolated.Root).Follow(emptyId).Read().Length != 0)
                throw new InvalidDataException("Missing events file should return empty");
            var idPath = Path.Combine(records.Folder(FolderKind.Jobs), id.ToString("N"), "events.jsonl");
            File.AppendAllText(idPath, "{\"type\":\"audit-step\",\"Stage\":\"not-a-stage\"}\n{\"type\":\"audit-step\",\"Number\":\"bad\"}\n");
            var afterCorrupt = Read(isolated.Root, job.Worker);
            if (afterCorrupt?.Job.Id != id || afterCorrupt.Steps.Single() != step)
                throw new InvalidDataException("Corrupt audit-step broke feed");

            dock.Reset();
            if (dock.Visibility != Visibility.Collapsed || dock.stepsList.Children.Count > 0)
                throw new InvalidDataException("Stale job");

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
            for (int n = 0; n < 30 && dock.elapsedText.Text.Contains("已用时 0 秒"); n++) await Task.Delay(100);
            check(486, concurrentBlocked && dock.tracking && dock.timer.IsEnabled &&
                !dock.elapsedText.Text.Contains("已用时 0 秒"));
            var lifeEnded = DateTimeOffset.UtcNow;
            var lifeDir = Path.Combine(new Records(lifeStore.Root).Folder(FolderKind.Jobs), lifeId.ToString("N"));
            var lifeLoaded = lifeHistory.Load(lifeId);
            File.WriteAllBytes(Path.Combine(lifeDir, "status.json"), JsonSerializer.SerializeToUtf8Bytes(new { state = "success", finished = lifeEnded }));
            File.WriteAllBytes(Path.Combine(lifeDir, "job.json"), JsonSerializer.SerializeToUtf8Bytes(lifeLoaded with { Finished = lifeEnded, Heartbeat = lifeEnded, EndEvent = true, Exit = 0, Cancelled = false }));
            gate.SetResult(0);
            int exitCode = await lifeTask;
            check(487, exitCode == 0 && !dock.tracking && !dock.bar.IsIndeterminate &&
                dock.status.Text.Contains("操作完成") && !dock.timer.IsEnabled && dock.bar.Value == 100);

            var failedStep = new Progress(lifeId, Stage.NodeOutage, 2, 7, 1, "failed");
            new Records(lifeStore.Root).Event(failedStep);
            await dock.Track(lifeStore.Root, false, cb => { cb(Identity.Current()); return Task.FromResult(16); });
            if (dock.errorBanner.Visibility != Visibility.Visible || !dock.detail.Text.Contains(Lab.Label(failedStep.Stage)))
                throw new InvalidDataException("Failure banner not highlighted");

            dock.lastIsFinished = false;
            dock.changed = -TimeSpan.FromSeconds(31);
            dock.UpdatePhase();
            if (!dock.detail.Text.Contains("勿重复提交")) throw new InvalidDataException("Missing wait indicator");
            dock.phase = "";
            dock.phaseStart = null;
            dock.UpdatePhase();
            if (!dock.detail.Text.Contains("勿重复提交") || dock.detail.Text.StartsWith(' ') || dock.detail.Text.StartsWith('·'))
                throw new InvalidDataException("Empty phase separator");

            var cleanStart = new LocalStore(Path.Combine(store.Root, "dock-fail-" + Guid.NewGuid().ToString("N")));
            int cancelCode = await dock.Track(cleanStart.Root, false, _ => Task.FromResult(3));
            check(328, cancelCode == 3 && !dock.tracking && dock.status.Text.StartsWith("已取消。") &&
                !dock.timer.IsEnabled && dock.bar.Value == 0);
            if (dock.detail.Text.Contains("勿重复提交")) throw new InvalidDataException("Stale wait indicator after cancel");
        }
        finally { window.Close(); }
    }
}
