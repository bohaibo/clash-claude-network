using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using NetworkManager.Core;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Integration;
using NetworkManager.Core.Maintenance;
using NetworkManager.Core.Recovery;

namespace NetworkManager;

internal static class LiveActions
{
    static readonly string[] Labels = [..Gate.Menu.Select(p=>p.Label),"完整验收与故障演练","仅验证连通性","更新规则",
        "恢复规则事务","恢复任务设置","恢复故障演练","设置定时规则更新","停用定时更新","退出后检查并安装签名更新"];
    static string Prompt(int index) => index switch
    {
        1 => "输入订阅 UID，下一栏输入节点完整名称",
        2 => "输入要恢复的快照完整编号",
        8 => "大幅变更会暂停更新，等待人工确认。",
        9 or 10 or 11 => "输入未完成事务的 32 位编号",
        12 => "按本机时间 HH:mm 定时更新规则",
        _ => "此操作无需额外参数"
    };
    internal sealed record PendingAction(int Index, string Target, string Title, string Detail, bool ReadFailure = false);
    internal static PendingAction? InspectPending(string root)
    {
        try
        {
            var journal = new Journal(root);
            if (journal.Pending("rules") is Guid rule)
                return new(9, rule.ToString("N"), "上次规则更新尚未完成", "请先恢复规则事务，再继续其他配置或更新操作。");
            if (journal.Pending("task") is Guid task)
                return new(10, task.ToString("N"), "定时更新设置尚未恢复", "请先恢复上次中断的定时任务设置，再继续其他操作。");
            if (journal.Pending("app") != null)
                return new(14, "", "上次软件更新尚未完成", "检测到中断的软件更新记录，请点击「立即恢复」退出并自动完成恢复。");
            string restorePending = Path.Combine(root, "restore-pending.json");
            if (File.Exists(restorePending))
            {
                string snapId = "";
                try
                {
                    var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(restorePending));
                    string? snapPath = node?["snapshot"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(snapPath)) snapId = Path.GetFileName(snapPath.TrimEnd('\\', '/'));
                }
                catch { }
                return new(snapId.Length > 0 ? 2 : 0, snapId, "上次快照恢复尚未完成",
                    snapId.Length > 0
                        ? $"检测到中断的快照恢复事务（{snapId}），请点击「立即恢复」继续完成恢复。"
                        : "检测到无法解析的快照恢复记录，已暂停修改操作。请检查 .local 目录和日志。");
            }
            var drill = FindPendingDrill(root);
            if (drill != Guid.Empty)
            {
                string dir = Path.Combine(root, "tun-drills", drill.ToString("N"));
                string receipt = Path.Combine(dir, "recovery.json");
                if (File.Exists(receipt) && File.Exists(Path.Combine(dir, "armed")) &&
                    System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(receipt))?["success"]?.GetValue<bool>() == true)
                    return new(11, drill.ToString("N"), "网络演练待核实", "已有恢复成功记录，但缺少完成标记。继续时仅核对备份、看护和运行状态，核对通过后补记完成。");
                return new(11, drill.ToString("N"), "上次网络演练待恢复", "检测到未完成恢复的故障演练记录，请先恢复本机网络状态。");
            }
            bool unresolvedGuard = File.Exists(Path.Combine(root, "guard-active.json")) ||
                                   File.Exists(Path.Combine(root, "reconfigure-active.json")) ||
                                   File.Exists(Path.Combine(root, "nested-firewall.json"));
            if (!unresolvedGuard)
            {
                string fw = Path.Combine(root, "pending-firewall.json");
                if (File.Exists(fw))
                {
                    try
                    {
                        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(fw));
                        string? token = node?["token"]?.GetValue<string>();
                        unresolvedGuard = string.IsNullOrWhiteSpace(token) || !File.Exists(Path.Combine(root, token + ".commit"));
                    }
                    catch { unresolvedGuard = true; }
                }
            }
            if (unresolvedGuard)
                return new(0, "", "检测到未清理的看护或防火墙保护记录",
                    "上次配置或重配可能异常中断，已暂停修改操作。请等待约 3 分钟让后台看护自动回滚，或前往「帮助与排错 → 高级工具」导出脱敏诊断包查看状态。");
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new(0, "", "恢复记录待核实", "无法确认未完成的事务记录，已暂停修改操作。请检查 .local 目录权限和日志。");
        }
    }
    internal static Guid FindPendingDrill(string root)
    {
        var records = new NetworkManager.Core.Diagnostics.Records(root);
        foreach (var id in records.Recent(NetworkManager.Core.Diagnostics.FolderKind.Drills))
        {
            string folder = Path.Combine(root, "tun-drills", id.ToString("N"));
            bool armed = File.Exists(Path.Combine(folder, "armed"));
            bool ready = File.Exists(Path.Combine(folder, "ready"));
            bool done = File.Exists(Path.Combine(folder, "done"));
            if (done) continue;
            string guardPath = Path.Combine(folder, "guard.json");
            if (File.Exists(guardPath))
            {
                System.Text.Json.Nodes.JsonObject? guard = null;
                try { guard = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(guardPath))?.AsObject(); }
                catch { return id; }
                if (guard != null && guard.ContainsKey("Installation"))
                {
                    if (!armed) continue;
                    return id;
                }
                if (!ready) continue;
                string? kind = guard?["kind"]?.GetValue<string>();
                if (kind is "node-outage" or "core-exit" && !armed) continue;
            }
            else if (!armed && !ready) continue;
            string recovery = Path.Combine(folder, "recovery.json");
            bool ok = false;
            if (File.Exists(recovery))
            {
                try { ok = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(recovery))?["success"]?.GetValue<bool>() == true; }
                catch { ok = false; }
            }
            if (!ok) return id;
        }
        return Guid.Empty;
    }
    // The worker checks the journal again under the operation lock.
    internal static bool Available(Journal journal, int index, out string message, out string target)
    {
        message = ""; target = "";
        try
        {
            if (index == 11) return true; // DrillStore verifies ownership and readiness.
            if (index == 14 && journal.Pending("app") != null) return true;
            if (journal.Pending("rules") is Guid rule)
            {
                message = "上次规则更新尚未恢复，请选择恢复规则事务。";
                if (index != 9) return false;
                journal.BeforeRuleRecovery(rule);
                target = rule.ToString("N");
                return true;
            }
            if (journal.Pending("task") is Guid task)
            {
                message = "定时任务设置尚未恢复，请选择恢复任务设置。";
                if (index != 10) return false;
                journal.BeforeSettingsRecovery(task);
                target = task.ToString("N");
                return true;
            }
            if (index is 9 or 10) { message = "没有对应的待恢复事务。"; return false; }
            if (index == 2) journal.BeforeRestore(); else journal.Available();
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            message = "操作已暂停，请核实未完成的事务和演练恢复记录。";
            return false;
        }
    }
    internal static ActionRequest RequestFor(int i, string first)
    {
        ActionRequest action = i switch
        {
            1 => new(Operation.Apply, "APPLY"),
            2 => new(Operation.Restore, first, first),
            3 => new(Operation.Snapshot, "SNAPSHOT"),
            4 => new(Operation.Supplement, "SUPPLEMENT"),
            5 => new(Operation.Reconfigure, "RECONFIGURE"),
            6 => new(Operation.Audit, "AUDIT"),
            7 => new(Operation.Verify, "VERIFY"),
            8 when first.Length > 0 => new(Operation.UpdateRules, "UPDATE-LARGE-DELTA", Review: first),
            8 => new(Operation.UpdateRules, "UPDATE"),
            9 => new(Operation.RecoverRules, "RECOVER-RULES", first),
            10 => new(Operation.RecoverSettings, first, first),
            11 => new(Operation.RecoverDrill, "RECOVER-DRILL", first),
            _ => throw new InvalidDataException()
        };
        action.Validate();
        return action;
    }
    internal static async Task<int> Execute(int i, string first, string second, Func<string, bool> confirm, Selection? choice = null, string? revision = null, Window? owner = null, SelectionForm? form = null, JobDock? dock = null, Func<string, bool>? reviewConfirm = null)
    {
        if (!HostProtocol.Live || Session.Elevated || i < 1 || i > Labels.Length) return 2;
        if (i is not (1 or 12) && second != "" || i is not (1 or 2 or 8 or 9 or 10 or 11 or 12) && first != "") return 2;
        var journal = new Journal(new LocalStore(AppContext.BaseDirectory).Root);
        if (!Available(journal, i, out _, out var expected) || expected != "" && first != expected) return 2;
        var label = Labels[i - 1];
        if (i >= 12)
        {
            if (i == 12)
            {
                var schedule = Schedule.FromFields(first, second);
                label += $" · 每 {schedule.Days} 天 {schedule.Time}";
            }
            if (!confirm(label)) return 3;
            if (i == 14) { await Task.Run(() => Upgrade.Start(new LocalStore(AppContext.BaseDirectory), interactive: owner != null)); return 0; }
            var schedReq = new HostMessage(HostMode.Schedule, Identity.Current(),
                Schedule: i == 13 ? new("manual") : Schedule.FromFields(first, second));
            try
            {
                if (dock == null) return (await Task.Run(() => Broker.Send(schedReq, default))).Code;
                return await dock.Track(journalRoot: new LocalStore(AppContext.BaseDirectory).Root, true,
                    ready => Task.Run(async () => (await Broker.Send(schedReq, default, ready)).Code),
                    taskLabel: i == 13 ? "停用定时更新" : "保存定时设置");
            }
            catch (Win32Exception e) when (e.NativeErrorCode == 1223) { return 3; }
        }
        var action = RequestFor(i, first);
        if (i == 1 && (choice == null && string.IsNullOrWhiteSpace(second) || string.IsNullOrWhiteSpace(first))) return 2;
        if (i == 1)
        {
            if (choice == null)
            {
                var image = await Task.Run(WindowsHost.ReadSources);
                revision = image.Revision;
                var region = Regions.Infer(second);
                if (region == null) { Console.WriteLine("请输入两位出口地区代码"); region = Console.ReadLine()?.Trim().ToUpperInvariant(); }
                if (string.IsNullOrWhiteSpace(region)) return 2;
                choice = new Selection("", new Pick(first, second), Region: region);
                _ = Topology.Resolve(new Request(choice, image.Sources(choice), new([], [], [], []), image.Effective));
            }
            second = SelectionForm.Summary(choice);
        }
        var approval = i == 2 ? await Task.Run(() => WindowsHost.ReviewRestore(first)) : null;
        string summary = label + "\n" + first + "\n" + second;
        if (i == 1 && owner != null)
        {
            var impact = await Task.Run(() => WindowsHost.ReviewApply(revision!));
            if (new ApplyReview(owner, summary, impact, choice).ShowDialog() != true) return 3;
            var latest = await Task.Run(() => WindowsHost.ReviewApply(revision!));
            if (!ApplyReview.Unchanged(impact, latest) || choice == null || form?.Matches(first, choice) != true)
            {
                bool onlyExpired = choice != null && form?.Matches(first, choice) == true &&
                    impact.ReadAt <= latest.ReadAt && latest.ReadAt - impact.ReadAt > TimeSpan.FromSeconds(30) &&
                    (latest with { ReadAt = impact.ReadAt }) == impact;
                AppDialog.Info(owner, onlyExpired
                    ? "配置预览已超过 30 秒有效期，请重新点击「开始一键配置」确认。"
                    : "配置或来源已变更，请重新打开预览并确认。", "配置预览", DialogTone.Warning);
                return 3;
            }
        }
        else if (!confirm(summary)) return 3;
        var msg = new HostMessage(HostMode.Operation, Identity.Current(), action,
            i == 1 ? choice : null, i == 1 ? first : null, approval, SourceRevision: i == 1 ? revision : null);
        _ = msg.NeedsAdmin();
        try
        {
            async Task<int> Submit(HostMessage request)
            {
                if (dock == null) return (await Task.Run(() => Broker.Send(request, default))).Code;
                return await dock.Track(journalRoot: new LocalStore(AppContext.BaseDirectory).Root, request.NeedsAdmin(),
                    ready => Task.Run(async () => (await Broker.Send(request, default, ready)).Code),
                    applying: request.Action?.Action == Operation.Apply,
                    taskLabel: label);
            }
            int status = await Submit(msg);
            if (status != 9 || i != 8 || first.Length != 0) return status;
            var review = RuleJob.ReviewTicket(new LocalStore(AppContext.BaseDirectory).Root);
            var actionToApply = UpdatePanel.Approval(review.Id, review.Changes, reviewConfirm ?? confirm);
            if (actionToApply == null) return 3;
            var approved = msg with { Action = actionToApply };
            return await Submit(approved);
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223) { return 3; }
    }
    internal static string Result(int code) => code switch
    {
        0 => "操作完成。",
        3 => "已取消。",
        4 => "已应用，验收未通过。",
        6 => "规则更新完成，设备同步失败。",
        9 => "规则变化幅度较大，已暂停等待人工确认。",
        10 => "配置未提交，防火墙已回滚。其他系统设置仍需复核。",
        11 => "配置未提交，恢复未确认。请先检查恢复记录。",
        12 => "配置已提交，看护状态待核实。请检查恢复及验收记录。",
        13 => "配置已提交，客户端未确认重启。请检查客户端和验收记录。",
        14 => "直连规则已保存，部分连接清理或 DNS 刷新未确认。",
        15 => "规则下载失败或超时，请检查网络连接与代理状态后重试。",
        16 => "完整网络验收未通过，请在「网络与规则」查看各阶段详情。",
        17 => "快速连通性检查未通过，请检查当前代理节点与网络状态。",
        18 => "规则来源校验未通过（可能存在来源异常、过宽网段或私有/LAN 规则变化），已阻止发布。",
        19 => "订阅配置或规则来源已变化，本次审核已失效，请重新检查并更新。",
        20 => "当前配置保护策略已变化，请先在「一键配置」重新应用配置。",
        21 => "当前激活的订阅关联已变化，规则更新已跳过；请确认 Clash 当前配置或重新执行一键配置。",
        _ => "操作未完成，请核对任务记录及待恢复事务。"
    };
    static int SelectNumber(string[] options, string title, TextReader input, TextWriter output)
    {
        if (options.Length == 0) { output.WriteLine($"没有可用的{title}。"); return -1; }
        for (int i = 0; i < options.Length; i++) output.WriteLine($"{i + 1}. {options[i]}");
        while (true)
        {
            output.WriteLine($"{title}编号应为 1 到 {options.Length}，直接回车取消");
            string? line = input.ReadLine();
            if (string.IsNullOrWhiteSpace(line)) return -1;
            if (int.TryParse(line, out int n) && n > 0 && n <= options.Length) return n - 1;
            output.WriteLine($"请输入 1 到 {options.Length} 之间的编号。");
        }
    }
    static (string Id, string Node)? PickNode(Subscription[] sources, TextReader input, TextWriter output)
    {
        int i = SelectNumber(sources.Select(s => $"{s.Name} · {s.Id}").ToArray(), "订阅", input, output);
        if (i < 0) return null;
        var names = Topology.SelectableNodes(sources[i].Profile["proxies"]?.AsArray().Select(n => n?["name"]?.GetValue<string>())
            .OfType<string>() ?? []);
        int index = SelectNumber(names, "节点", input, output);
        return index < 0 ? null : (sources[i].Id, names[index]);
    }
    public static int Menu()
    {
        var store = new LocalStore(AppContext.BaseDirectory);
        while (true)
        {
            Console.WriteLine();
            for (int n = 0; n < Labels.Length; n++) Console.WriteLine($"{n + 1}. {Labels[n]}");
            Console.WriteLine("0. 退出");
            Console.Write("请选择 > ");
            var raw = Console.ReadLine();
            if (raw is null) return 0;
            if (!int.TryParse(raw.Trim(), out int i))
            {
                Console.WriteLine($"输入无效，请输入 0 到 {Labels.Length} 之间的数字。");
                continue;
            }
            if (i == 0) return 0;
            if (i < 1 || i > Labels.Length)
            {
                Console.WriteLine($"请输入 0 到 {Labels.Length} 之间的编号。");
                continue;
            }
            try
            {
                string first = "", second = "";
                if (i is 1 or 2)
                {
                    if (!Available(new Journal(store.Root), i, out var why, out _))
                    { Console.WriteLine(why); continue; }
                    if (i == 1)
                    {
                        var picked = PickNode(WindowsHost.Choices().Sources, Console.In, Console.Out);
                        if (picked == null) { Console.WriteLine("已取消配置。"); continue; }
                        (first, second) = picked.Value;
                    }
                    else
                    {
                        var ids = WindowsHost.Snapshots().Where(s => s.Valid).Select(s => s.Id).ToArray();
                        int index = SelectNumber(ids, "恢复点", Console.In, Console.Out);
                        if (index < 0) { Console.WriteLine("已取消恢复。"); continue; }
                        first = ids[index];
                    }
                }
                else
                {
                    Console.WriteLine(i == 12 ? "输入时间 HH:mm，下一栏输入间隔天数" : i == 8 ? "首次检查请留空，已有审核摘要可输入编号" : Prompt(i));
                    if (i is 8 or 9 or 10 or 11 or 12) first = Console.ReadLine() ?? "";
                    if (i == 12) second = Console.ReadLine() ?? "";
                }
                int result = Execute(i, first, second, label => { Console.WriteLine(label + "\n输入 YES 确认"); return Console.ReadLine() == "YES"; }).GetAwaiter().GetResult();
                Console.WriteLine(i == 14 && result == 0 ? "升级检查已安排，程序退出后执行。" : Result(result));
                if (i == 14 && result == 0) return 0;
            }
            catch (Exception error)
            {
                Program.RecordFailure(store, "broker-failure.json", error);
                Console.WriteLine(error is FormatException or ArgumentException or InvalidDataException
                    ? $"输入或配置无效：{error.Message}"
                    : $"操作未完成（{error.GetType().Name}），请检查输入、权限和事务记录。");
            }
        }
    }
    public static void Show(Window owner) => Build(owner, new LocalStore(AppContext.BaseDirectory), false).Window.ShowDialog();
    static (Window Window, ComboBox List, Button Run, TextBlock Note, TextBox Target) Build(Window owner, LocalStore store, bool smoke, Func<SourceChoices>? lookup = null)
    {
        var panel = new StackPanel { Margin = new Thickness(24) };
        var window = new Window
        {
            Owner = owner,
            Title = "本机操作",
            Width = 560,
            MaxHeight = SystemParameters.WorkArea.Height * 0.94,
            SizeToContent = SizeToContent.Height,
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF6, 0xF6, 0xF3)),
            FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI"),
            FontSize = 14,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        AppBrand.ApplyWindowChrome(window);
        var list = new ComboBox { ItemsSource = Labels };
        var note = new TextBlock { Margin = new Thickness(0, 14, 0, 8) };
        var form = new SelectionForm();
        SnapshotPicker? snapshots = null;
        string? revision = null;
        var first = new TextBox();
        var second = new TextBox { Margin = new Thickness(0, 8, 0, 0) };
        var run = new Button { Content = "核对操作", Margin = new Thickness(0, 18, 0, 0) };
        var updates = new UpdatePanel();
        foreach (var item in new UIElement[] { list, note, form, first, second, updates, run }) panel.Children.Add(item);
        var devices = new Button { Content = "多设备同步与导出", Margin = new Thickness(0, 12, 0, 0) };
        panel.Children.Add(devices);
        var journal = new Journal(store.Root);
        var recovery = new Button { Content = "去恢复上次更新", Visibility = Visibility.Collapsed, Margin = new Thickness(24, 8, 24, 8) };
        void RefreshRecovery()
        {
            try { recovery.Visibility = journal.Pending("rules") == null ? Visibility.Collapsed : Visibility.Visible; }
            catch { recovery.Visibility = Visibility.Collapsed; }
        }
        recovery.Click += (_, _) =>
        {
            if (panel.IsEnabled) { list.SelectedIndex = -1; list.SelectedIndex = 8; }
            else note.BringIntoView();
        };
        var acceptance = new AcceptanceView(() => Task.Run(WindowsHost.ReadAcceptance));
        panel.Children.Add(acceptance);
        var dock = new JobDock();
        window.Content = new ScrollViewer { Content = new StackPanel { Children = { recovery, panel, dock } }, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        if (!smoke)
        {
            devices.Click += (_, _) => DeviceWindow.Open(window, store);
            window.Loaded += async (_, _) => await acceptance.Refresh(true);
        }
        form.Changed += () => { if (list.SelectedIndex == 0) run.IsEnabled = revision != null && form.Ready(); };
        var discovery = new SingleFlight<SourceChoices>();
        int selectedVersion = 0;
        list.SelectionChanged += async (_, _) =>
        {
            RefreshRecovery();
            int version = ++selectedVersion;
            revision = null;
            int i = list.SelectedIndex + 1; note.Text = Prompt(i); first.Clear(); second.Clear();
            run.Content = i switch { 8 => "立即手动更新", 9 => "恢复上次更新", 6 => "完整网络验收", _ => "核对操作" };
            devices.Visibility = i == 1 ? Visibility.Visible : Visibility.Collapsed;
            devices.IsEnabled = Available(journal, 1, out _, out _);
            form.Reset();
            form.Visibility = i == 1 ? Visibility.Visible : Visibility.Collapsed;
            if (snapshots != null) { panel.Children.Remove(snapshots); snapshots = null; }
            first.Visibility = second.Visibility = updates.Visibility = Visibility.Collapsed;
            first.IsReadOnly = i is 9 or 10;
            if (!Available(journal, i, out var why, out var pending))
            {
                note.Text = why; form.Visibility = Visibility.Collapsed; run.IsEnabled = false; return;
            }
            if (pending != "") { first.Text = pending; note.Text = "恢复尚未完成，请核对事务编号后恢复。"; }
            if (i is >= 4 and <= 8 && !File.Exists(Path.Combine(store.Root, "plan.json")))
            { run.IsEnabled = false; note.Text = "完成一键配置后才可使用此操作。"; return; }
            if (i == 1 && (!smoke || lookup != null))
            {
                note.Text = "正在读取订阅和已保存配置…";
                form.IsEnabled = run.IsEnabled = false;
                try
                {
                    var choices = await discovery.Start(() => Task.Run(() => lookup != null ? lookup() : WindowsHost.Choices()));
                    if (version != selectedVersion) return;
                    form.Load(choices.Sources, choices.Saved);
                    revision = choices.Revision;
                    note.Text = "请选择精确节点，并核对出口地区。切换模式会清除静态凭据。";
                }
                catch
                {
                    if (version != selectedVersion) return;
                    revision = null; form.Load([]); note.Text = "无法读取订阅，请核对客户端状态。";
                }
            }
            if (i == 2 && !smoke)
            {
                note.Text = "选择要恢复的快照。首次恢复点和使用中的快照不可删除。";
                try
                {
                    snapshots = new SnapshotPicker(WindowsHost.Snapshots, WindowsHost.DeleteSnapshot,
                        id => AppDialog.Confirm(window, "永久删除快照 " + id + "？", "删除快照", DialogTone.Danger, "永久删除", "取消", dangerConfirm: true),
                        compactHeight: true);
                    panel.Children.Insert(3, snapshots);
                }
                catch { note.Text = "无法读取快照，请检查任务状态和文件权限。"; }
            }
            form.IsEnabled = revision != null;
            run.IsEnabled = i == 1 ? revision != null && form.Ready() : i != 2 || snapshots != null;
            first.Visibility = i is 9 or 10 or 11 ? Visibility.Visible : Visibility.Collapsed;
            if (i is 8 or 12)
            {
                try { updates.Load(store.Root, i == 12); updates.Visibility = Visibility.Visible; }
                catch { note.Text = "无法读取原设置，已停止操作。"; run.IsEnabled = false; }
            }
        };
        list.SelectedIndex = 0;
        window.Closing += (_, e) => e.Cancel = !panel.IsEnabled || form.Importing;
        window.Closed += (_, _) => { selectedVersion++; form.DiscardImport(); };
        if (smoke) return (window, list, run, note, first);
        form.EnableImport(store);
        BindRun(run, panel, async () =>
        {
            acceptance.Invalidate();
            try
            {
                int i = list.SelectedIndex + 1;
                if (i == 12) { var saved = updates.Read(); first.Text = saved.Time; second.Text = saved.Days.ToString(); }
                var fields = i == 1 ? form.Read() : (i == 2 ? snapshots!.RestoreId : first.Text, (Selection?)null);
                int code = await Execute(i, fields.Item1, second.Text, label => AppDialog.Confirm(window, label + "\n确认在本机执行？",
                    "确认操作", DialogTone.Warning, "确认继续", "取消"), fields.Item2, revision, window, form, dock);
                if (i == 1 && code is 0 or 4 or 12 or 13)
                {
                    try { await form.FinishImport(window, fields.Item1); }
                    catch { AppDialog.Info(window, "节点已应用，导入来源记录或直连分组保存未完成。", "网络配置中心", DialogTone.Warning); }
                    form.Reset(); list.SelectedIndex = -1; list.SelectedIndex = 0;
                }
                if (i == 8 && code is 0 or 6) updates.Load(store.Root, false);
                AppDialog.Info(window, i == 14 && code == 0 ? "即将退出并打开更新进度窗口。" : Result(code),
                    "网络配置中心", code == 0 ? DialogTone.Success : code == 3 ? DialogTone.Info : DialogTone.Warning);
                if (i == 14 && code == 0) { panel.IsEnabled = true; window.Close(); owner.Close(); }
            }
            catch (Exception error) {
                Program.RecordFailure(store, "broker-failure.json", error);
                AppDialog.Info(window, "无法完成操作，请检查输入、权限和事务记录。", "网络配置中心", DialogTone.Danger);
            }
        }, async () => { RefreshRecovery(); if (window.IsVisible) await acceptance.Refresh(true); });
        return (window, list, run, note, first);
    }
    static void BindRun(Button run, Panel panel, Func<Task> perform, Func<Task>? refresh = null)
    {
        run.Click += async (_, _) =>
        {
            if (!panel.IsEnabled || !run.IsEnabled) return;
            panel.IsEnabled = false;
            try { await perform(); }
            finally
            {
                try { if (refresh != null) await refresh(); }
                finally { panel.IsEnabled = true; }
            }
        };
    }
    internal static async Task VerifyRecovery(Window owner, LocalStore parent, Action<int, bool> check)
    {
        var source = Samples.Input(0).Sources[0];
        var output = new StringWriter();
        check(653, PickNode([source], new StringReader("1\n99\n\n"), output) == null && output.ToString().Contains("请输入 1 到"));
        output.GetStringBuilder().Clear();
        check(654, PickNode([source], new StringReader("99\n\n"), output) == null && output.ToString().Contains("订阅编号应为"));
        var picked = PickNode([source, source with { Id = "second" }], new StringReader("2\n1\n"), output);
        check(655, picked?.Id == "second" && picked?.Node == source.Profile["proxies"]![0]!["name"]!.GetValue<string>());
        output.GetStringBuilder().Clear();
        check(656, SelectNumber(["earlier", "later"], "恢复点", new StringReader("bad\n3\n\n"), output) < 0 &&
            output.ToString().Split("请输入 1 到 2").Length == 3);
        check(657, !Result(1).Contains("操作完成") && Result(15).Contains("规则下载") &&
            Result(9).Contains("待人工确认") && !Result(9).Contains("操作未完成") &&
            Result(18).Contains("来源校验") && Result(19).Contains("审核已失效") &&
            Result(20).Contains("保护策略") && Result(21).Contains("订阅关联已变化") &&
            Result(16).Contains("完整网络验收未通过") && !Result(16).Contains("操作未完成") &&
            Result(17).Contains("快速连通性检查未通过"));
        check(662, Result(10).Contains("防火墙已回滚") && !Result(11).Contains("已回滚") && Result(12).Contains("待核实"));
        check(659, Result(3) == "已取消。" && !Result(3).Contains("失败"));
        var store = new LocalStore(Path.Combine(parent.Root, "pending-check-" + Guid.NewGuid().ToString("N")));
        using var finish = new ManualResetEventSlim();
        int reads = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SourceChoices Lookup()
        {
            Interlocked.Increment(ref reads);
            entered.TrySetResult();
            if (!finish.Wait(5000)) throw new InvalidDataException();
            return new(Samples.Input(1).Sources, new string('a', 64), []);
        }
        var (window, list, run, note, target) = Build(owner, store, true, Lookup);
        window.Opacity = 0;
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -16000;
        window.Top = -16000;
        bool closeCancelled = false;
        window.Closing += (_, e) => closeCancelled = e.Cancel;
        var panel = (StackPanel)list.Parent;
        window.Show();
        try
        {
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var host = (StackPanel)list.Parent;
        var form = host.Children.OfType<SelectionForm>().Single();
        var mobile = host.Children.OfType<Button>().Single(b => (string)b.Content == "多设备同步与导出");
        check(1011, host.Children.IndexOf(mobile) > host.Children.IndexOf(form));
        check(2, mobile.Visibility == Visibility.Visible);
        check(1018, note.Text.Contains("正在读取") && !run.IsEnabled);
        check(1019, reads == 1);
        list.SelectedIndex = 2;
        check(4, mobile.Visibility == Visibility.Collapsed);
        list.SelectedIndex = 0;
        check(1020, note.Text.Contains("正在读取")); check(1021, !form.IsEnabled);
        finish.Set();
        for (int n = 0; n < 200 && !form.IsEnabled; n++) await Task.Delay(10);
        check(902, reads == 1);
        check(1022, reads == 1 && form.IsEnabled);
        check(3, mobile.Visibility == Visibility.Visible && mobile.IsEnabled);
        check(372, host.Children.Contains(form));
        bool Allowed(int index)
        {
            list.SelectedIndex = -1;
            list.SelectedIndex = index - 1;
            return run.IsEnabled;
        }
        check(386, !Allowed(8));
        var plan = Path.Combine(store.Root, "plan.json");
        File.WriteAllText(plan, "{}");
        check(1078, Allowed(12) && run.IsEnabled);
        check(377, Allowed(8)); check(376, (string)run.Content == "立即手动更新");
        var update = RequestFor(8, "");
        check(380, update.Action == Operation.UpdateRules); check(381, update.Confirmation == "UPDATE");
        check(405, Allowed(6) && (string)run.Content == "完整网络验收");
        var audit = RequestFor(6, "");
        check(407, audit.Action == Operation.Audit); check(408, audit.Confirmation == "AUDIT");
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<ActionRequest>();
        int refreshes = 0;
        BindRun(run, panel, () => { calls.Add(RequestFor(list.SelectedIndex + 1, target.Text)); return completion.Task; },
            () => { refreshes++; return Task.CompletedTask; });
        void Click() => run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        check(404, calls.Count == 0);
        Click();
        check(8, !list.IsEnabled && !mobile.IsEnabled && !run.IsEnabled);
        check(406, calls.Single().Action == Operation.Audit);
        closeCancelled = false;
        window.Close();
        check(431, closeCancelled && window.IsVisible);
        check(470, closeCancelled && !panel.IsEnabled);
        Click();
        check(409, !run.IsEnabled && calls.Count == 1);
        check(433, !run.IsEnabled && !panel.IsEnabled && calls.Count == 1);
        completion.SetResult();
        while (!panel.IsEnabled) await Task.Delay(1);
        check(356, refreshes == 1);
        check(355, run.IsEnabled);
        list.SelectedIndex = 7;
        completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Click();
        check(378, !run.IsEnabled);
        Click();
        check(379, calls.Count == 2 && calls.Last().Action == Operation.UpdateRules);
        check(382, !run.IsEnabled);
        completion.SetResult();
        while (!panel.IsEnabled) await Task.Delay(1);
        string rules = Path.Combine(store.Root, "rule-update-pending.json");
        string settings = Path.Combine(store.Root, "schedule-pending.json");
        var id = Guid.NewGuid();
        string marker = System.Text.Json.JsonSerializer.Serialize(new { Id = id, Hash = new string('a', 64) });
        File.WriteAllText(rules, marker);
        check(867, !Allowed(1) && note.Text.Contains("上次规则更新尚未恢复"));
        var shortcut = ((StackPanel)panel.Parent).Children.OfType<Button>().Single();
        check(972, shortcut.IsEnabled && shortcut.Visibility == Visibility.Visible);
        shortcut.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        check(868, list.SelectedIndex == 8 && target.Text == id.ToString("N"));
        check(962, (string)run.Content == "恢复上次更新");
        panel.IsEnabled = false;
        check(871, shortcut.IsEnabled);
        panel.IsEnabled = true;
        check(869, Enumerable.Range(1, 8).All(i => !Allowed(i)));
        check(870, Allowed(9) && target.Text == id.ToString("N") && target.IsReadOnly);
        check(930, !Allowed(1));
        check(944, !Allowed(8));
        check(945, !Allowed(12) && !Allowed(13));
        check(946, Allowed(9));
        check(971, !Allowed(4) && !Allowed(5) && !Allowed(6));
        check(973, !Allowed(3));
        check(960, !Allowed(4)); check(961, !Allowed(6));
        check(1096, Allowed(9));
        check(959, (string)run.Content == "恢复上次更新");
        check(1091, note.Text.Contains("恢复尚未完成"));
        var recover = RequestFor(9, target.Text);
        check(1097, recover.Action == Operation.RecoverRules && recover.Confirmation == "RECOVER-RULES" && recover.Target == id.ToString("N"));
        panel.IsEnabled = false;
        check(1098, !run.IsEnabled);
        panel.IsEnabled = true;
        File.WriteAllText(settings, marker);
        check(983, !Allowed(2));
        check(984, Allowed(9) && !Allowed(10));
        File.Delete(rules);
        check(1099, !Allowed(9) && !note.Text.Contains("恢复尚未完成"));
        check(872, !Allowed(1));
        check(979, Allowed(10));
        check(873, Allowed(10) && target.Text == id.ToString("N"));
        var recoverSettings = RequestFor(10, target.Text);
        check(436, recoverSettings.Action == Operation.RecoverSettings &&
            recoverSettings.Confirmation == id.ToString("N") && recoverSettings.Target == id.ToString("N") && target.IsReadOnly);
        var folder = Directory.CreateDirectory(Path.Combine(store.Root, "tun-drills", Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllText(Path.Combine(folder, "ready"), "");
        File.WriteAllText(Path.Combine(folder, "recovery.json"), "{\"success\":false}");
        check(875, !Allowed(10));
        for (int n = 0; n < 2; n++)
        {
            check(976, !Allowed(4));
            check(977, !Allowed(5));
            check(978, !Allowed(3));
            check(980, !Allowed(12) && !Allowed(8));
            check(982, !Allowed(1));
            File.Delete(settings);
        }
        var failedRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool caught = false;
        var errBtn = new Button();
        var errPanel = new StackPanel();
        errPanel.Children.Add(errBtn);
        BindRun(errBtn, errPanel, async () => { try { await failedRun.Task; } catch (InvalidOperationException) { caught = true; } });
        errBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        bool lockedDuringErr = !errPanel.IsEnabled;
        failedRun.SetException(new InvalidOperationException("simulated"));
        while (!errPanel.IsEnabled) await Task.Delay(1);
        closeCancelled = true;
        window.Close();
        check(435, lockedDuringErr && caught && errPanel.IsEnabled && !closeCancelled && !window.IsVisible);
        }
        finally { if (window.IsVisible) { panel.IsEnabled = true; window.Close(); } }
    }
}
