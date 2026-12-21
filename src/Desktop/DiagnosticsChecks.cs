using System.IO;
using System.Windows;
using NetworkManager.Core.Diagnostics;

namespace NetworkManager;

public partial class MainWindow
{
    async Task VerifyDiagnostics()
    {
        if (!smoke) throw new InvalidOperationException();
        var ids = new SortedSet<int>();
        void Check(int id, bool ok)
        {
            if (!ok) throw new InvalidDataException($"V1-{id:D4}");
            ids.Add(id);
        }
        ShowPolicies(new("Chrome", true, true, "partial", 1, 3), new("Edge", true, true, "installed", 1, 1), new("Firefox", true, false, "none", 0, 0));
        var labels = PolicyRows.Children.OfType<System.Windows.Controls.TextBlock>().ToArray();
        Check(410, labels.Any(t => t.Text.Contains("Chrome WebRTC 配置 · 已配置")));
        Check(411, labels.Any(t => t.Text.Contains("Edge WebRTC 配置 · 已配置")));
        Check(1211, labels.Any(t => t.Text.Contains("Chrome WebRTC 策略 · 已配置")));
        Check(1212, labels.Any(t => t.Text.Contains("Chrome WebRTC 配置 · 已配置")));
        Check(1213, labels.Any(t => t.Text.Contains("Edge WebRTC 配置 · 已配置")));
        Check(1214, !labels.Any(t => t.Text.Contains("Firefox WebRTC 扩展")));
        Check(424, labels.Any(t => t.Text.Contains("仅 1/3") && t.ToolTip.ToString()!.Contains("1/3")));
        Check(425, labels.All(t => !t.Text.Contains("配置完成")));
        Check(1215, labels.All(t => !t.Text.Contains("实际阻断未验证")) && PolicyNote.Text.Contains("未验证"));
        PolicyRows.Children.Clear();
        var run = diagnostics.Last()!;
        var current = new LocalState(true, true, DateTimeOffset.UtcNow, run.At.AddSeconds(-1), run.Revision, true, [], new(), run);
        int guideReads = 0;
        RefreshGuide(() => { guideReads++; return current; });
        Check(374, guideReads == 1 && GuideStatus.Text.Contains("通过"));
        RefreshGuide(() => current with { Configured = false, Last = null });
        Check(955, GuideStatus.Text.Contains("未配置") && !GuideStatus.Text.Contains("通过"));
        Recommend([new(Topic.Updates, Priority.Warning), new(Topic.Node, Priority.Bad), new(Topic.Recent, Priority.Warning)]);
        Check(969, HealthLink.Content.ToString()!.Contains("3 项待查看"));
        HealthLink.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        Check(970, AuditPanel.Visibility == Visibility.Visible);
        Recommend([new(Topic.Updates, Priority.Warning), new(Topic.Node, Priority.Bad)]);
        Check(5, Recommendations.Children.Count == 2);
        var destinations = new List<string>();
        foreach (int index in new[] { 0, 1 })
        {
            ((System.Windows.Controls.Button)Recommendations.Children[index]).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            destinations.Add(((NetworkManager.Core.CatalogViewModel.Section)Nav.SelectedItem).Groups);
        }
        Check(6, destinations.SequenceEqual(["KL", "CD"]));
        Recommend([]);
        Check(7, Recommendations.Children.Count == 0);
        Check(387, !HealthLink.Content.ToString()!.Contains("待查看"));
        Check(276, destinations.SequenceEqual(["KL", "CD"]) && Recommendations.Children.Count == 0 && !HealthLink.Content.ToString()!.Contains("待查看"));
        GoLogs(this, new RoutedEventArgs());
        UpdateLayout();
        Check(874, LogPanel.Visibility == Visibility.Visible);
        Check(1002, System.Windows.Input.FocusManager.GetFocusedElement(this) == LogText);
        var errors = Directory.CreateDirectory(Path.Combine(diagnostics.Logs.Folder(FolderKind.Errors), Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllText(Path.Combine(errors, "error.log"), "防火墙复核异常样例");
        LogMode.SelectedIndex = 3;
        Check(1003, !Routine.IsExpanded && Routine.Visibility == Visibility.Visible);
        Check(1004, LogText.Text.Contains("防火墙复核异常样例"));
        Check(1005, !RoutineText.Text.Contains("防火墙复核异常样例"));
        Check(1006, RoutineText.Text.Length > 0 && !RoutineText.Text.StartsWith("暂无"));
        Check(471, Routine.Visibility == Visibility.Visible && !Routine.IsExpanded &&
            LogText.Text.Contains("防火墙复核异常样例") && !RoutineText.Text.Contains("防火墙复核异常样例") &&
            RoutineText.Text.Length > 0 && !RoutineText.Text.StartsWith("暂无"));
        void Display(LocalState state) => ShowAcceptance(state, PriorityText, AuditState);
        await AcceptanceView.Verify(current, Check);
        var newer = current with { AppliedAt = run.At.AddSeconds(1) };
        Display(newer);
        Check(854, !PriorityText.Text.Contains("通过") && AuditState.Foreground != System.Windows.Media.Brushes.DarkGreen);
        Check(855, newer.AppliedAt == run.At.AddSeconds(1));
        Check(856, PriorityText.Text.Contains("本次配置未验收"));
        Check(857, AuditState.Text.Contains("本次配置未验收"));
        Check(858, AuditState.Foreground != System.Windows.Media.Brushes.DarkGreen);
        Check(1073, PriorityText.Text.Contains("早于本次配置"));
        Display(current);
        Check(1074, AuditState.Foreground == System.Windows.Media.Brushes.DarkGreen);
        Check(859, PriorityText.Text.Contains("完整网络验收通过"));
        Check(865, AuditState.Foreground == System.Windows.Media.Brushes.DarkGreen);
        Display(current with { Revision = "changed" });
        Check(1074, AuditState.Foreground != System.Windows.Media.Brushes.DarkGreen);
        Check(866, AuditState.Foreground != System.Windows.Media.Brushes.DarkGreen);
        Check(913, PriorityText.Text.Contains("未验收"));
        Check(914, PriorityText.Foreground == System.Windows.Media.Brushes.DarkGoldenrod);
        Display(current with { Last = null });
        Check(477, PriorityText.Text.Contains("本次配置未验收") && !PriorityText.Text.Contains("通过") &&
            AuditState.Foreground != System.Windows.Media.Brushes.DarkGreen);
        foreach (var topic in new[] { Topic.Drill, Topic.FirewallRecovery, Topic.RulesRecovery, Topic.SettingsRecovery, Topic.Restore })
        {
            Display(current with { Pending = [topic] });
            Check(863, AuditState.Foreground != System.Windows.Media.Brushes.DarkGreen);
            Check(864, !PriorityText.Text.Contains("验收通过"));
        }
        Display(current with { Pending = [Topic.Drill] });
        Check(915, PriorityText.Text.Contains("TUN 演练待恢复"));
        Check(916, PriorityText.Foreground == System.Windows.Media.Brushes.DarkRed);
        foreach (var (record, label) in new[] { (run with { Version = "previous" }, "旧版记录"), (run with { Reports = run.Reports[..1] }, "证据不完整") })
        {
            Display(current with { Last = record });
            Check(860, PriorityText.Text.Contains(label));
            Check(861, AuditState.Text.Contains(label));
            Check(862, AuditState.Foreground != System.Windows.Media.Brushes.DarkGreen);
        }
        Display(current);
        Check(1072, PriorityText.Text.Contains("完整网络验收通过"));
        LogMode.SelectedIndex = 7;
        foreach (bool fail in new[] { false, true })
        {
            using var release = new ManualResetEventSlim(false);
            var older = ReadLogs(() => { if (!release.Wait(10000) || fail) throw new IOException(); return "旧记录"; });
            await ReadLogs(() => "新记录");
            release.Set();
            await older;
            Check(fail ? 853 : 852, LogText.Text == "新记录");
        }
        int calls = 0;
        string Export() { Interlocked.Increment(ref calls); return diagnostics.Export(); }
        var task = ExportDiagnostics(Export);
        Check(963, !LogPanel.IsEnabled);
        await ExportDiagnostics(Export);
        await task;
        Check(349, openKind == FolderKind.Diagnostics);
        Check(351, !NetworkManager.Core.Integration.HostProtocol.Authorize(
            new(NetworkManager.Core.Integration.HostMode.Check, NetworkManager.Core.Recovery.Identity.Current()),
            NetworkManager.Core.Recovery.Identity.Current() with { Birth = 1 }, false, false));
        Check(352, ((Func<string>)diagnostics.Export).Method.GetParameters().Length == 0);
        Check(350, calls == 1 && LogNote.Text.Contains("未上传"));
        Check(964, calls == 1);
        Check(965, File.Exists(Path.Combine(diagnostics.Logs.Folder(FolderKind.Diagnostics), "network-diagnostics.zip")));
        Check(966, LogPanel.IsEnabled);
        await ExportDiagnostics(() => throw new IOException());
        Check(967, LogPanel.IsEnabled && LogNote.Text.Contains("失败"));
        await ExportDiagnostics(() => throw new IOException("secret-token-0510"));
        bool exportSafe = LogPanel.IsEnabled && LogNote.Text.Contains("失败") && !LogNote.Text.Contains("secret-token-0510");
        await ReadLogs(() => throw new InvalidDataException("raw-path-0510"));
        bool logSafe = LogText.Text.Contains("待核实") && !LogText.Text.Contains("raw-path-0510");
        RefreshGuide(() => throw new IOException("raw-guide-0510"));
        bool guideSafe = GuideStatus.Text.Contains("待核实") && !GuideStatus.Text.Contains("raw-guide-0510");
        Check(510, exportSafe && logSafe && guideSafe);
        await ExportDiagnostics(() => "wrong.zip");
        Check(354, LogNote.Text.Contains("失败"));
        await ExportDiagnostics(Export);
        Check(968, calls == 2 && LogPanel.IsEnabled);
        Check(353, LogNote.Text.Contains("已生成 network-diagnostics.zip"));
        var perf = Directory.CreateDirectory(diagnostics.Logs.Folder(FolderKind.Performance)).FullName;
        Check(989, pendingCleanup == Guid.Empty && !CleanConfirm.IsEnabled);
        string sample = Path.Combine(perf, Guid.NewGuid().ToString("N") + ".1.jsonl");
        using (var file = new StreamWriter(new FileStream(sample, FileMode.CreateNew, FileAccess.Write)))
            file.WriteLine("{\"action\":\"apply\",\"stage\":\"config.build\",\"elapsed_ms\":1,\"status\":\"passed\"}");
        LogMode.SelectedIndex = 6;
        await ReadLogs();
        Check(990, LogText.Text.Contains("生成候选"));
        LogMode.SelectedIndex = 7;
        File.SetLastWriteTimeUtc(sample, DateTime.UtcNow.AddDays(-40));
        await ReadLogs();
        Check(988, LogText.Text.Contains("性能") && LogText.Text.Contains("安装包"));
        Check(991, LogText.Text.Contains("仅统计"));
        Check(992, Age.SelectedIndex == 1 && Age.Text == "30 天");
        await ScanCleanup();
        Check(993, LogText.Text.Contains(Path.GetFileName(sample)) && CleanConfirm.IsEnabled);
        var token = pendingCleanup;
        await CleanPreview(() => false);
        Check(994, pendingCleanup == token && File.Exists(sample));
        var drill = Guid.NewGuid();
        var folder = Directory.CreateDirectory(Path.Combine(diagnostics.Logs.Folder(FolderKind.Drills), drill.ToString("N"))).FullName;
        File.WriteAllText(Path.Combine(folder, "armed"), "");
        File.WriteAllText(Path.Combine(folder, "ready"), "");
        ShowLatest();
        Check(1001, RetryGuard.Visibility == Visibility.Collapsed && !RunAudit.IsEnabled);
        File.WriteAllText(Path.Combine(folder, "recovery.json"), "{\"success\":false}");
        ShowLatest();
        Check(999, AuditDetails.Text.Contains("已报告恢复失败"));
        Check(1000, RetryGuard.Visibility == Visibility.Visible);
        Check(1075, AuditDetails.Text.Contains(".local/tun-drills/" + drill.ToString("N")));
        await CleanPreview(() => true);
        Check(995, File.Exists(sample) && pendingCleanup == Guid.Empty);
        File.WriteAllText(Path.Combine(folder, "recovery.json"), "{\"success\":true}");
        File.WriteAllText(Path.Combine(folder, "done"), "");
        ShowLatest();
        await ScanCleanup();
        Check(996, pendingCleanup != Guid.Empty && pendingCleanup != token);
        await CleanPreview(() => true);
        Check(997, LogText.Text.Contains("仅统计") && !LogText.Text.Contains(Path.GetFileName(sample)));
        Check(998, !File.Exists(sample) && LogNote.Text.Contains("已删除 1 个文件"));
        Check(449, pendingCleanup == Guid.Empty && !CleanConfirm.IsEnabled && !File.Exists(sample) && LogNote.Text.Contains("已删除 1 个文件"));
        Nav.SelectedItem = NetworkManager.Core.CatalogViewModel.Pages.Single(p => p.Groups == "KL");
        Scheduled.IsChecked = true;
        Interval.Text = "0";
        AtTime.Text = "25:00";
        bool knownRejected = !await RunTrialAsync(_ => Task.FromResult("unexpected"));
        Check(1079, knownRejected && TrialResult.Text.Contains("演练未完成") && TrialResult.Text.Contains("1–365") &&
            !TrialResult.Text.Contains("Exception") && RunTrial.IsEnabled && Nav.IsEnabled);
        Interval.Text = "1";
        AtTime.Text = "13:00";
        bool unknownKl = !await RunTrialAsync(_ => Task.FromException<string>(new InvalidOperationException("raw-secret-1080")));
        bool klSafe = unknownKl && TrialResult.Text.Contains("演练未完成") &&
            !TrialResult.Text.Contains("raw-secret-1080") && !TrialResult.Text.Contains("InvalidOperationException") && RunTrial.IsEnabled && Nav.IsEnabled;
        Nav.SelectedItem = NetworkManager.Core.CatalogViewModel.Pages.Single(p => p.Groups == "MN");
        bool unknownMn = !await RunTrialAsync(_ => Task.FromException<string>(new IOException("raw-secret-1080-mn")));
        bool mnSafe = unknownMn && TrialResult.Text.Contains("样例未通过") &&
            !TrialResult.Text.Contains("raw-secret-1080-mn") && !TrialResult.Text.Contains("IOException") && RunTrial.IsEnabled && Nav.IsEnabled;
        Check(1080, klSafe && mnSafe);
        Scheduled.IsChecked = false;
        Interval.Text = "1";
        AtTime.Text = "13:00";
        data.Save("diagnostics-checks.json", System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(ids));
    }
}
