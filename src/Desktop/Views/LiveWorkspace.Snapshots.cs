using System.Windows;
using System.Windows.Controls;
using NetworkManager.Core.Integration;

namespace NetworkManager;

internal sealed partial class LiveWorkspace
{
    readonly Border baselineBadge = new() { CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Padding = new Thickness(9, 3, 9, 3), VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock baselineBadgeText = new() { FontSize = 12, FontWeight = FontWeights.SemiBold };
    readonly TextBlock baselineDetail = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap, LineHeight = 20, Margin = new Thickness(0, 6, 0, 0) };

    UIElement BuildSnapshotsPage()
    {
        var stack = new StackPanel();

        // Card 1: Baseline (首次配置前的备份) — V1 style
        var basePanel = new StackPanel();
        var baseHeader = new DockPanel();
        ApplyBadgeStyle(baselineBadge, baselineBadgeText, "待读取", "SurfaceMuted", "#F4F3EF", "CardBorder", "#E6E4DE", "TextMuted", "#73726B");
        baselineBadge.Child = baselineBadgeText;
        DockPanel.SetDock(baselineBadge, Dock.Right);
        baseHeader.Children.Add(baselineBadge);
        baseHeader.Children.Add(TitleText("首次配置前的备份"));
        basePanel.Children.Add(baseHeader);
        baselineDetail.Foreground = BrushOf("TextMuted", "#73726B");
        baselineDetail.Text = "首次配置前自动保存的原始系统状态，受到保护不会被覆盖或删除。";
        basePanel.Children.Add(baselineDetail);
        stack.Children.Add(Card(basePanel));

        // Card 2: Card-based snapshot library
        var card = new StackPanel();
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        var headerActions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        saveSnapBtn.Padding = new Thickness(12, 6, 12, 6);
        saveSnapBtn.Margin = new Thickness(0, 0, 8, 0);
        restoreSnapBtn.Padding = new Thickness(14, 6, 14, 6);
        headerActions.Children.Add(saveSnapBtn);
        headerActions.Children.Add(restoreSnapBtn);
        DockPanel.SetDock(headerActions, Dock.Right);
        header.Children.Add(headerActions);
        var titleStack = new StackPanel();
        titleStack.Children.Add(TitleText("全部恢复点快照"));
        titleStack.Children.Add(MutedText("点击卡片选中要还原的恢复点，再点右上角「恢复选中的快照」。", new Thickness(0, 2, 12, 0)));
        header.Children.Add(titleStack);
        card.Children.Add(header);

        card.Children.Add(snapshotHost);
        snapshotNote.FontSize = 12.5;
        snapshotNote.Foreground = BrushOf("TextMuted", "#73726B");
        snapshotNote.TextWrapping = TextWrapping.Wrap;
        snapshotNote.Margin = new Thickness(0, 6, 0, 0);
        card.Children.Add(snapshotNote);
        stack.Children.Add(Card(card));

        var recoveryBox = new StackPanel();
        manualRecoverNote.Text = "当前没有中断未完成的操作。";
        manualRecoverNote.FontSize = 13;
        manualRecoverNote.Foreground = BrushOf("TextMuted", "#73726B");
        manualRecoverNote.TextWrapping = TextWrapping.Wrap;
        recoveryBox.Children.Add(manualRecoverNote);
        manualRecoverBtn.Margin = new Thickness(0, 10, 0, 0);
        manualRecoverBtn.HorizontalAlignment = HorizontalAlignment.Left;
        manualRecoverBtn.Click += async (_, _) => await RecoverPendingAsync();
        recoveryBox.Children.Add(manualRecoverBtn);
        manualRecoverExpander.Content = recoveryBox;
        stack.Children.Add(manualRecoverExpander);

        saveSnapBtn.Click += async (_, _) =>
        {
            await RunSimpleActionAsync(3, "保存一份当前系统状态的快照？");
            await LoadSnapshotsAsync();
        };
        restoreSnapBtn.Click += async (_, _) => await RestoreSelectedSnapshotAsync();
        return stack;
    }

    void UpdateRestoreButton()
    {
        restoreSnapBtn.IsEnabled = !busy && currentPending == null && snapshotPicker?.SelectedSnapshot is { Valid: true };
    }

    int snapshotGen;

    async Task LoadSnapshotsAsync()
    {
        int gen = ++snapshotGen;
        snapshotHost.Children.Clear();
        snapshotPicker = null;
        snapshotNote.Text = "正在读取快照列表…";
        try
        {
            var items = await Task.Run(readSnapshots);
            if (gen != snapshotGen) return;
            var baseline = items.FirstOrDefault(x => x.Default && x.Valid);
            if (baseline != null)
            {
                string timeText = DateTimeOffset.TryParse(baseline.Time, out var dt) ? dt.LocalDateTime.ToString("yyyy-MM-dd HH:mm") : baseline.Time;
                ApplyBadgeStyle(baselineBadge, baselineBadgeText, "已固定 · 受保护", "SuccessSoft", "#EAF6EF", "SuccessBorder", "#C9E5D5", "SuccessText", "#157042");
                baselineDetail.Text = $"首次恢复点创建于 {timeText}（编号 {baseline.Id}）。任何时候恢复此快照即可回到配置前的原始状态。";
            }
            else
            {
                ApplyBadgeStyle(baselineBadge, baselineBadgeText, hasPlan ? "未找到基线" : "尚未创建", hasPlan ? "DangerSoft" : "SurfaceMuted", hasPlan ? "#FDECEA" : "#F4F3EF", hasPlan ? "DangerBorder" : "CardBorder", hasPlan ? "#F2C9C5" : "#E6E4DE", hasPlan ? "DangerText" : "TextMuted", hasPlan ? "#B42318" : "#73726B");
                baselineDetail.Text = hasPlan
                    ? "未找到首次恢复点记录，请检查 .local/snapshots 目录。"
                    : "尚未创建首次恢复点；完成第一次「一键配置」时会自动保存本机原始状态。";
            }

            snapshotHost.Children.Clear();
            snapshotPicker = new SnapshotPicker(
                readSnapshots,
                WindowsHost.DeleteSnapshot,
                id => ConfirmDialog($"永久删除快照 {id}？此操作不可撤销。"),
                initialItems: items,
                offload: true);
            snapshotPicker.SelectionChanged += UpdateRestoreButton;
            snapshotHost.Children.Add(snapshotPicker);
            snapshotsLoaded = true;
            snapshotNote.Text = snapshotPicker.SelectedSnapshot == null
                ? "暂无恢复点。首次完成「一键配置」时会自动保存首次恢复点，也可点击右上角随时手动保存。"
                : "首次恢复点和使用中的快照受保护不可删除。";
        }
        catch
        {
            if (gen != snapshotGen) return;
            snapshotNote.Text = "无法读取快照列表，请检查任务状态和目录权限。";
        }
        UpdateRestoreButton();
    }

    async Task RestoreSelectedSnapshotAsync()
    {
        if (fixture || busy || snapshotPicker == null) return;
        string id;
        try { id = snapshotPicker.RestoreId; }
        catch { snapshotNote.Text = "请先选择一个有效的快照。"; return; }
        var info = snapshotPicker.SelectedSnapshot;
        string kindText = info == null ? "快照" : info.Default ? "首次恢复点（受保护）" : info.Kind == "auto" ? "自动快照" : "手动快照";
        string timeText = info != null && DateTimeOffset.TryParse(info.Time, out var dt) ? dt.LocalDateTime.ToString("yyyy-MM-dd HH:mm") : (info?.Time ?? "");
        string restoreSummary = $"即将把电脑恢复到：\n• 类型：{kindText}\n• 时间：{timeText}\n• 编号：{id}\n\n" +
            "将还原：Clash 配置文件、防火墙规则、IPv6 / 定位 / 地区 / 时区设置、关闭全部临时直连并移除定时更新任务。\n" +
            "恢复期间网络会短暂中断，完成后建议重启一次电脑。\n\n确认立即执行恢复？";
        SetBusy(true);
        try
        {
            int code = await LiveActions.Execute(2, id, "", _ => ConfirmDialog(restoreSummary), owner: owner, dock: dock);
            if (code != 3) InvalidatePages();
            AppDialog.Info(owner, code == 0 ? "快照恢复已完成！\n\n请重启一次电脑，以使原始网络、IPv6 与区域设置完全恢复生效。" : LiveActions.Result(code),
                "快照恢复", code == 0 ? DialogTone.Success : code == 3 ? DialogTone.Info : DialogTone.Warning);
            await LoadSnapshotsAsync();
        }
        catch (Exception error)
        {
            LogBrokerFailure(error);
            AppDialog.Info(owner, "无法完成恢复，请核对快照和恢复记录。", "快照恢复", DialogTone.Danger);
        }
        finally
        {
            SetBusy(false);
            await RefreshHomeAndPendingAsync();
        }
    }
}
