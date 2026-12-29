using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using NetworkManager.Core;
using NetworkManager.Core.Diagnostics;
using NetworkManager.Core.Integration;
using NetworkManager.Core.Maintenance;
using NetworkManager.Core.Recovery;
using Path = System.IO.Path;

namespace NetworkManager;

internal sealed partial class LiveWorkspace
{
    internal static async Task Verify(Window owner, LocalStore parent)
    {
        static void Require(bool ok, string label)
        {
            if (!ok) throw new InvalidDataException("LiveWorkspace.Verify failed: " + label);
        }
        var temp = new LocalStore(Path.Combine(parent.Root, "live-ui-check-" + Guid.NewGuid().ToString("N")));
        LivePlan? plan = null;
        bool readDisk = false;
        Func<Task<LocalState>>? deferredRead = null;
        LiveActions.PendingAction? pending = null;
        Dictionary<Topic, bool?> facts = new();
        var sampleBefore = new StatePreview(
            null, "rule", false, false, true, false, false,
            false, 2, 2, false,
            "CN", "zh-CN", "China Standard Time", false, false, false,
            true, true, false, true, false, false,
            [new BrowserPreview("Chrome", false, false, "未安装"), new BrowserPreview("Edge", false, false, "未安装"), new BrowserPreview("Firefox", false, null, null)],
            null, DateTimeOffset.UtcNow);
        var ws = new LiveWorkspace(
            owner, temp, true,
            () => readDisk ? ReadDiskPlan(temp.Root) : plan,
            () => deferredRead?.Invoke() ?? Task.FromResult(new LocalState(plan != null, plan != null, DateTimeOffset.UtcNow, plan?.ConfiguredAt, "rev", false, [], facts, null)),
            () => new SourceChoices([], "rev", []),
            () => [],
            () => pending,
            () => sampleBefore);
        var host = new Window
        {
            Owner = owner,
            Content = ws,
            Width = 1040,
            Height = 720,
            Opacity = 0,
            ShowActivated = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -16000,
            Top = -16000
        };
        host.Show();
        try
        {
            Require(ws.nav.Items.Count == 6, "nav count");
            Require(ws.nav.SelectedIndex == 0, "default setup page");
            await ws.LoadStatePreviewAsync(autoExpand: false);
            Require(!ws.comparisonCard.IsExpanded && ws.comparisonCard.CurrentReport?.Groups.Length == 4,
                "comparison card collapsed by default with 4 groups");
            AppDialog.Verify(owner, Require);
            UpgradeWindow.Verify(owner, Require);
            for (int i = 0; i < Entries.Length; i++)
            {
                ws.nav.SelectedIndex = i;
                host.UpdateLayout();
                Require(ws.heading.Text == Entries[i].Name, "heading " + i);
                Require(ws.pages[i].Visibility == Visibility.Visible, "visible " + i);
                for (int j = 0; j < Entries.Length; j++)
                    if (j != i) Require(ws.pages[j].Visibility == Visibility.Collapsed, "collapsed " + j);
            }
            ws.nav.SelectedIndex = 0;
            await ws.RefreshHomeAndPendingAsync();
            host.UpdateLayout();
            Require(ws.statusTilesGrid.IsVisible, "status dashboard tiles visible on setup page");
            Require(ws.tileNode.Value.Text == "尚未配置", "tileNode shows unconfigured");
            Require(ws.tileDrift.Value.Text == "等待首次配置", "tileDrift shows waiting");
            Require(ws.setupForm.SimplifiedUi, "simplified ui enabled");
            Require(!ws.acceptanceView.ShowRefreshButton, "duplicate acceptance refresh hidden");
            Require(ws.stepperRow.Visibility == Visibility.Visible, "beginner stepper visible");
            Require(ws.whatCard.Visibility == Visibility.Visible, "whatCard visible when unconfigured");
            Require(ws.setupBody.Visibility == Visibility.Visible, "setup body visible when unconfigured");
            Require(ws.pendingBanner.Visibility == Visibility.Collapsed, "pending hidden");
            Require(ws.manualRecoverExpander.Visibility == Visibility.Collapsed, "manual recovery hidden when clean");
            Require(ws.footerStatus.Text == "已就绪", "footer ready text");

            readDisk = true;
            var damagedPlan = Path.Combine(temp.Root, "plan.json");
            File.WriteAllText(damagedPlan, "{");
            await ws.RefreshHomeAndPendingAsync();
            Require(ws.currentPending?.ReadFailure == true && !ws.applyButton.IsEnabled &&
                ws.tileNode.Value.Text == "待核实", "unreadable plan cannot appear unconfigured");
            File.Delete(damagedPlan);
            readDisk = false;

            pending = new(9, new string('a', 32), "上次规则更新尚未完成", "请先恢复");
            await ws.RefreshHomeAndPendingAsync();
            Require(ws.pendingBanner.Visibility == Visibility.Visible, "pending shown");
            Require(ws.manualRecoverExpander.Visibility == Visibility.Visible, "manual recovery shown when pending");
            Require(ws.footerStatus.Text == "有未完成的恢复", "footer pending text");

            pending = null;
            plan = new("Tokyo-01", "JP", DateTimeOffset.UtcNow);
            facts = new() { [Topic.Node] = true, [Topic.Tun] = true, [Topic.Routing] = true, [Topic.Region] = true,
                [Topic.Service] = true, [Topic.Baseline] = true, [Topic.Geo] = true, [Topic.WebRtc] = true };
            await ws.RefreshHomeAndPendingAsync();
            Require(ws.tileNode.Value.Text == "Tokyo-01", "tileNode shows configured node");
            Require(ws.tileDrift.Value.Text.Contains("本机一致"), "tileDrift shows consistent when facts true");
            Require(ws.pendingBanner.Visibility == Visibility.Collapsed, "pending cleared");
            Require(ws.stepperRow.Visibility == Visibility.Collapsed, "stepper hidden when configured");
            Require(ws.whatCard.Visibility == Visibility.Collapsed, "whatCard hidden when configured");
            Require(ws.toggleSetupBtn.Visibility == Visibility.Visible, "toggleSetupBtn visible when configured");
            Require(ws.setupBody.Visibility == Visibility.Collapsed, "setupBody collapsed when configured");
            ws.toggleSetupBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(ws.setupBody.Visibility == Visibility.Visible, "setupBody expands on toggle");
            Require(ws.comparisonCard.IsExpanded, "comparison card auto-expands when expanding setup form");
            var sampleAfter = sampleBefore with { FixedNode = "Tokyo-01", TunEnabled = true, StrictRoute = true, Ipv6GlobalDisabled = true, Ipv6EnabledBindings = 0, TimeZone = "Tokyo Standard Time" };
            var postChoice = new Core.Configuration.Selection("", new("sub", "Tokyo-01"), Region: "JP");
            ws.comparisonCard.Display(sampleBefore.Compare(postChoice, DateTimeOffset.UtcNow, sampleAfter), isPostApply: true);
            Require(ws.comparisonCard.CurrentReport is { IsPostApply: true, ChangeCount: > 0 }, "post-apply before/after comparison renders changes");
            ws.comparisonCard.SetExpanded(false, animate: false);
            ws.toggleSetupBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(ws.setupBody.Visibility == Visibility.Collapsed, "setupBody collapses on toggle");
            Require(ws.heroTitle.Text.Contains("Tokyo-01"), "configured node shown");
            Require(ws.moreOps.Visibility == Visibility.Visible, "moreOps visible when configured");

            ws.tileNode.Card.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(ws.setupBody.Visibility == Visibility.Visible && ws.comparisonCard.IsExpanded, "node tile opens setup and comparison");
            ws.toggleSetupBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            // A delayed read that predates a write cannot replace newer observations.
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var old = new TaskCompletionSource<LocalState>(TaskCreationOptions.RunContinuationsAsynchronously);
            deferredRead = () => { started.TrySetResult(); return old.Task; };
            var previousRead = ws.RefreshHomeAndPendingAsync();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            ws.SetBusy(true, showDock: false);
            deferredRead = null;
            ws.SetBusy(false, showDock: false);
            await ws.RefreshHomeAndPendingAsync();
            old.SetResult(new(true, true, DateTimeOffset.UtcNow, null, "old", false, [], new() { [Topic.Node] = false }, null));
            await previousRead;
            Require(ws.tileDrift.Value.Text.Contains("本机一致"), "out-of-order refresh retains newest facts");

            // Verify live drift detection highlights changed node and timezone
            facts = new() { [Topic.Node] = false, [Topic.Region] = false, [Topic.Tun] = true };
            await ws.RefreshHomeAndPendingAsync();
            Require(ws.tileDrift.Value.Text == "检测到 2 项变化" && ws.tileDrift.Detail.Text.Contains("固定节点偏移") && ws.tileDrift.Detail.Text.Contains("系统时区偏移"),
                "tileDrift detects node and timezone drift");
            Require(ws.heroBadgeText.Text == "检测到配置偏移", "heroBadge warns on detected drift");
            facts = new() { [Topic.Tun] = null };
            var reload = ws.RefreshHomeAndPendingAsync();
            Require(ReferenceEquals(reload, ws.RefreshHomeAndPendingAsync()), "overlapping home refreshes coalesce");
            await reload;
            Require(ws.tileDrift.Value.Text == "状态待核实" && ws.heroBadgeText.Text == "状态待核实",
                "missing TUN observations are never marked consistent");

            ws.SetBusy(true, showDock: false);
            Require(ws.IsBusy && ws.dockCard.Visibility == Visibility.Collapsed, "silent busy keeps dock hidden");
            ws.NotifyBusyCloseBlocked();
            Require(ws.busyCloseBanner.Visibility == Visibility.Visible, "busy close banner shown");
            ws.SetBusy(false, showDock: false);
            Require(!ws.IsBusy && ws.busyCloseBanner.Visibility == Visibility.Collapsed, "busy close banner cleared");

            ws.SetBusy(true);
            Require(ws.IsBusy && !ws.nav.IsEnabled && ws.footerStatus.Text == "任务执行中…", "busy locks nav and updates footer");
            Require(!ws.setupForm.IsEnabled && !ws.reloadSubsButton.IsEnabled, "busy locks setup controls");
            Require(ws.dismissDockBtn.Visibility == Visibility.Collapsed, "dismiss hidden while busy");
            Require(!ws.snapshotHost.IsEnabled && !ws.checkReleaseBtn.IsEnabled && !ws.syncAutoRules.IsEnabled, "busy locks secondary controls");
            ws.SetBusy(false);
            Require(!ws.IsBusy && ws.nav.IsEnabled && ws.footerStatus.Text == "已就绪", "idle unlocks nav");
            Require(ws.setupForm.IsEnabled && ws.reloadSubsButton.IsEnabled, "idle unlocks setup controls");
            Require(ws.dismissDockBtn.Visibility == Visibility.Visible, "dismiss visible after busy");
            ws.dismissDockBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(ws.dockCard.Visibility == Visibility.Collapsed, "dismiss hides dock");

            // Verify schedule badge, snapshot button gating, and bypass retry cleanup visibility
            ws.nav.SelectedIndex = 1;
            host.UpdateLayout();
            Require(ws.schedBadge.IsVisible && ws.schedBadgeText.Text == "未启用", "schedule status badge shows clear inactive text");
            ws.hasPlan = false;
            ws.scheduleActive = true;
            ws.UpdateRuleButtons();
            Require(!ws.updateNowBtn.IsEnabled && ws.disableScheduleBtn.IsEnabled, "disable schedule allowed without plan when active");
            ws.scheduleActive = false;
            ws.hasPlan = true;
            var sampleReview = new Review(new(10000, 100, 50), new(3000, 50, 20), 1024, 512, false, false, true);
            var reviewSummary = JsonSerializer.SerializeToUtf8Bytes(new { reviews = new[] { sampleReview }, ids = new[] { "main" } });
            File.WriteAllBytes(Path.Combine(temp.Root, "review-summary.json"), reviewSummary);
            File.WriteAllBytes(Path.Combine(temp.Root, "review.json"), JsonSerializer.SerializeToUtf8Bytes(new
            {
                Id = new string('d', 64),
                Fingerprint = new string('e', 64),
                Summary = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(reviewSummary))
            }));
            ws.manualUpdatePanel.Load(temp.Root, false);
            ws.UpdateRuleButtons();
            Require(ws.approveReviewBtn.Visibility == Visibility.Visible && ws.approveReviewBtn.IsEnabled, "approveReviewBtn visible when pending review exists");
            pending = new(9, new string('a', 32), "上次规则更新尚未完成", "请先恢复");
            await ws.RefreshHomeAndPendingAsync();
            Require(!ws.updateNowBtn.IsEnabled && !ws.approveReviewBtn.IsEnabled, "RefreshHomeAndPendingAsync disables rule buttons when pending");
            pending = null;
            await ws.RefreshHomeAndPendingAsync();
            Require(ws.updateNowBtn.IsEnabled && ws.approveReviewBtn.IsEnabled, "RefreshHomeAndPendingAsync re-enables rule buttons when clear");
            File.Delete(Path.Combine(temp.Root, "review.json"));
            File.Delete(Path.Combine(temp.Root, "review-summary.json"));
            ws.manualUpdatePanel.Load(temp.Root, false);
            ws.UpdateRuleButtons();
            Require(ws.approveReviewBtn.Visibility == Visibility.Collapsed, "approveReviewBtn hidden when review cleared");
            Require(ws.schedBadge.CornerRadius.TopLeft == 6 && ws.schedBadge.BorderThickness.Left == 1 &&
                    ws.heroBadge.CornerRadius.TopLeft == 6 && ws.heroBadge.BorderThickness.Left == 1, "badges use unified rounded-rect theme style");
            await ws.LoadSnapshotsAsync();
            Require(!ws.restoreSnapBtn.IsEnabled, "restore button disabled when empty snapshots");
            ws.RefreshPendingCleanupFlag();
            ws.UpdateBypassDirtyUi();
            Require(!ws.saveGroupsBtn.IsEnabled, "save bypass disabled when not dirty");
            Require(!ws.disableAllBypassBtn.IsEnabled, "disable all bypass disabled when empty");
            Require(ws.groupOn.Content.ToString() == "启用此分组", "bypass enable checkbox clear wording");
            Require(ws.retryCleanupBtn.Visibility == Visibility.Collapsed, "retry cleanup hidden without pending file");
            File.WriteAllText(Path.Combine(temp.Root, "direct-cleanup.json"), "{}");
            ws.RefreshPendingCleanupFlag();
            ws.UpdateBypassDirtyUi();
            Require(ws.retryCleanupBtn.Visibility == Visibility.Visible, "retry cleanup visible when pending file exists");
            File.Delete(Path.Combine(temp.Root, "direct-cleanup.json"));
            ws.RefreshPendingCleanupFlag();

            // Verify Help page has update progress controls and no raw log viewer
            ws.nav.SelectedIndex = 5;
            host.UpdateLayout();
            ws.ShowUpdateInlineProgress("正在下载测试", "步骤说明", 55, true);
            Require(ws.updateProgressBox.Visibility == Visibility.Visible && ws.updateProgressPct.Text == "55%" && ws.updateProgressBar.Value == 55,
                "help page inline update progress bar works");
            ws.HideUpdateInlineProgress();
            Require(ws.updateProgressBox.Visibility == Visibility.Collapsed, "help page inline update progress hides cleanly");
            Require(!ws.ReadOverviewMeta().ScheduleRegistered, "offline schedule summary");
            // Verify expanded InspectPending detection (upgrade-pending, restore-pending, guard-active)
            var pendDir = new LocalStore(Path.Combine(temp.Root, "pend-check"));
            File.WriteAllText(Path.Combine(pendDir.Root, "upgrade-pending.json"), "{\"Id\":\"" + Guid.NewGuid().ToString() + "\",\"Hash\":\"" + new string('a', 64) + "\"}");
            Require(LiveActions.InspectPending(pendDir.Root)?.Index == 14, "upgrade pending detected");
            File.Delete(Path.Combine(pendDir.Root, "upgrade-pending.json"));
            File.WriteAllText(Path.Combine(pendDir.Root, "restore-pending.json"), "{\"snapshot\":\"" + Path.Combine(pendDir.Root, "snapshots", "20261221-215039").Replace("\\", "\\\\") + "\"}");
            var rp = LiveActions.InspectPending(pendDir.Root);
            Require(rp is { Index: 2, Target: "20261221-215039" }, "restore pending detected");
            File.Delete(Path.Combine(pendDir.Root, "restore-pending.json"));
            File.WriteAllText(Path.Combine(pendDir.Root, "guard-active.json"), "{}");
            Require(LiveActions.InspectPending(pendDir.Root)?.Index == 0, "guard active detected");
            File.Delete(Path.Combine(pendDir.Root, "guard-active.json"));

            Require(AppBrand.IconSource != null, "app icon resource loaded");
            ProcessPickerDialog.Verify(owner, (ok, label) => Require(ok, label));

            // Verify redesigned bypass page (no quick templates, multi-program batch add, domain/IP normalization)
            ws.nav.SelectedIndex = 2;
            host.UpdateLayout();
            static IEnumerable<string> AllButtonTexts(DependencyObject root)
            {
                if (root is Button btn && btn.Content is string s) yield return s;
                foreach (var child in LogicalTreeHelper.GetChildren(root))
                {
                    if (child is DependencyObject d)
                    {
                        foreach (var nested in AllButtonTexts(d)) yield return nested;
                    }
                }
            }
            var bypassBtnLabels = AllButtonTexts(ws.bypassCard).ToArray();
            Require(!bypassBtnLabels.Any(t => t.Contains("局域网") || t.Contains("微信") || t.Contains("QQ")),
                "bypass page removed quick template buttons");
            ws.LoadGroups();
            ws.CreateNewDraftGroup();
            ws.groupTitle.Text = "游戏直连";
            Require(ws.AddRawProcessesForTest("dota2, \"C:\\Program Files\\Alienware\\AlienwareAcc.exe\""), "multi-program batch add succeeds");
            Require(ws.currentApps.Count == 2 && ws.currentApps.Contains("dota2.exe") && ws.currentApps.Contains("AlienwareAcc.exe"),
                "multi-program batch add normalizes both apps");
            Require(ws.bypassDirty && ws.saveGroupsBtn.IsEnabled, "bypass dirty enabled after batch add");
            Require(!ws.AddRawProcessesForTest("chrome.exe, Claude.exe"), "blocked processes rejected");
            Require(ws.currentApps.Count == 2 && ws.ruleInputFeedback.Visibility == Visibility.Visible && ws.ruleInputFeedback.Text.Length > 0,
                "blocked processes leave list unchanged with feedback");
            Require(ws.AddRawDomainsForTest("https://www.example.invalid/home, *.demo.invalid"), "domain batch add succeeds");
            Require(ws.currentDomains.Count == 2 && ws.currentDomains.Contains("www.example.invalid") && ws.currentDomains.Contains("+.demo.invalid"),
                "domain normalization works");
            Require(ws.AddRawIpsForTest("192.168.1.9/24"), "ip add succeeds");
            Require(ws.currentIps.Count == 1 && ws.currentIps[0] == "192.168.1.0/24", "ip normalization works");
            ws.RemoveRuleEntry(BypassRuleKind.Apps, "dota2.exe");
            Require(ws.currentApps.Count == 1 && ws.currentApps[0] == "AlienwareAcc.exe", "chip removal works");
            ws.domainInputBox.Text = "draft.invalid";
            ws.InvalidatePages();
            ws.LoadGroups();
            Require(ws.bypassDirty && ws.currentApps.Count == 1 && ws.domainInputBox.Text == "draft.invalid" &&
                ws.groupTitle.Text == "游戏直连", "navigation after rule refresh retains unsaved groups and raw input");
            var damagedGroups = Path.Combine(temp.Root, "direct-bypass.json");
            File.WriteAllText(damagedGroups, "{");
            ws.LoadGroups();
            Require(ws.bypassDirty && ws.draft.Conflict && ws.domainInputBox.Text == "draft.invalid" &&
                !ws.saveGroupsBtn.IsEnabled, "read failure preserves raw draft without enabling overwrite");
            File.Delete(damagedGroups);
            ws.LoadGroups();
            Require(!ws.draft.Conflict && ws.bypassDirty, "same revision returns without dropping draft");
            var revision = ws.savedGroups!.Revision;
            await ws.bypass.Save(revision, [new("changed", "本地改动", false, [], ["sample.invalid"], [])]);
            ws.LoadGroups();
            Require(ws.draft.Conflict && ws.bypassDirty && ws.savedGroups.Revision == revision &&
                !ws.saveGroupsBtn.IsEnabled, "disk conflict preserves edited revision and disables overwrite");
            ws.LoadGroups(replace: true);
            Require(!ws.bypassDirty && !ws.draft.Conflict && ws.groupTitle.Text == "本地改动", "explicit discard reloads disk");

            // Verify redesigned sync page controls render cleanly
            ws.nav.SelectedIndex = 0;
            ws.setupForm.VerifyUnifiedFirstHop((ok, label) => Require(ok, label));
            ws.nav.SelectedIndex = 3;
            host.UpdateLayout();
            Require(ws.qrShareBtn.IsVisible && ws.exportBundleBtn.IsVisible && ws.syncPublishBtn.IsVisible, "sync page buttons visible");
            Require(ws.syncPlainDirect.IsChecked == false, "sync plain direct defaults to opt-in false");
            ws.gistUrlBox.Text = "https://gist.github.com/fixture/123";
            Require(ws.syncPublishBtn.Content.ToString()!.Contains("更新并绑定"), "sync button updates label");
            var source = new DeviceSource("scope-A", NetworkManager.Core.Configuration.Samples.Input(0), null);
            var binding = new NetworkManager.Core.Maintenance.Binding("https://gist.github.com/fixture/123", "aabbccddeeff", [GistLink.Android], false, new());
            ws.ApplySyncDestination(source, binding);
            ws.syncPlainDirect.IsChecked = true;
            ws.foundGists.ItemsSource = new[] { binding.Page };
            ws.ApplySyncDestination(source with { Scope = "scope-B" }, null);
            Require(ws.gistUrlBox.Text == "" && ws.syncPlainDirect.IsChecked == false && ws.foundGists.ItemsSource == null &&
                ws.syncLinksRow.Children.Count == 0 && ws.syncAutoRules.IsChecked == true, "bound to unbound clears destination, plaintext and candidates");
            ws.gistUrlBox.Text = binding.Page;
            ws.ApplySyncDestination(source with { Scope = "scope-B" }, null);
            Require(ws.gistUrlBox.Text == binding.Page, "same unbound scope retains edited address");
            ws.syncPlainDirect.IsChecked = true;
            ws.ApplySyncDestination(source, binding);
            Require(ws.syncPlainDirect.IsChecked == false && ws.syncAutoRules.IsChecked == false, "scope switch restores only binding auto setting");
            ws.syncPlainDirect.IsChecked = true;
            var rebound = binding with { Page = "https://gist.github.com/fixture/0123456789abcdef0123", Auto = true };
            ws.ApplySyncDestination(source, rebound);
            Require(ws.gistUrlBox.Text == rebound.Page && ws.syncPlainDirect.IsChecked == false && ws.syncAutoRules.IsChecked == true,
                "binding replacement resets plaintext");
            ws.syncPlainDirect.IsChecked = true;
            ws.gistUrlBox.Text = binding.Page;
            Require(ws.syncPlainDirect.IsChecked == false, "manual target change revokes plaintext consent");
            ws.ApplySyncDestination(null, null);
            Require(!ws.syncLoaded && ws.gistUrlBox.Text == "" && ws.syncLinksRow.Children.Count == 0, "read failure clears target");
            var summary = SyncDestination.Summary(source, new GistLink(rebound.Page), true);
            Require(summary.Contains("fixture") && summary.Contains("ef0123") && !summary.Contains("0123456789") &&
                SyncDestination.Summary(source, null, false).Contains("新建"), "confirmation discloses masked destination");
            Require(CredentialError(new InvalidDataException("Token 格式无效")).Contains("格式") &&
                CredentialError(new System.Security.Cryptography.CryptographicException()).Contains("加密") &&
                CredentialError(new UnauthorizedAccessException()).Contains("写入"), "credential error categories");
            var mockGists = new DeviceWindow.Fixture();
            var firstSync = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var resumeSync = new ManualResetEventSlim();
            int calls = 0;
            DeviceSource NextSource()
            {
                switch (Interlocked.Increment(ref calls))
                {
                    case 1:
                        firstSync.TrySetResult();
                        if (!resumeSync.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                        return source;
                    case 2: return source with { Scope = "scope-B" };
                    default: throw new IOException();
                }
            }
            ws.syncClient = new Sync(temp.Root, new Remote(mockGists), NextSource);
            var delayedSync = ws.RefreshSyncAsync();
            await firstSync.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try { await ws.RefreshSyncAsync(); }
            finally { resumeSync.Set(); }
            await delayedSync;
            Require(ws.syncSource?.Scope == "scope-B" && ws.syncPublishBtn.IsEnabled, "slow old sync refresh cannot overwrite current selection");
            ws.gistUrlBox.Text = binding.Page;
            ws.syncPlainDirect.IsChecked = true;
            await ws.RefreshSyncAsync();
            Require(ws.gistUrlBox.Text == "" && ws.syncPlainDirect.IsChecked == false && !ws.syncPublishBtn.IsEnabled &&
                mockGists.Calls.Count == 0, "failed read clears destination without remote calls");
            var journal = new Journal(pendDir.Root);
            Require(Upgrade.FailureState(journal, false, new IOException()) == "before-write" &&
                Upgrade.FailureState(journal, true, new IOException()) == "unknown" &&
                Upgrade.FailureState(journal, true, new AppRestoredException(new IOException())) == "restored", "truthful update results");
            File.WriteAllText(Path.Combine(pendDir.Root, "upgrade-pending.json"), JsonSerializer.Serialize(new { Id = Guid.NewGuid() }));
            Require(Upgrade.FailureState(journal, true, new IOException()) == "pending", "pending app recovery takes precedence");
        }
        finally { host.Close(); }
    }
}
