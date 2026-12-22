using System.Windows;
using System.Windows.Controls;
using NetworkManager.Core.Integration;

namespace NetworkManager;

internal sealed partial class LiveWorkspace
{
    UIElement BuildSnapshotsPage()
    {
        var stack = new StackPanel();
        stack.Children.Add(Card(MutedText("首次配置前已自动封存「首次恢复点」，受到保护不可删除。随时选中恢复点并点击「恢复选中的快照」，即可把电脑还原到配置前的状态。"), "InfoCard"));

        var card = new StackPanel();
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(saveSnapBtn, Dock.Right);
        saveSnapBtn.Padding = new Thickness(12, 6, 12, 6);
        saveSnapBtn.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(saveSnapBtn);
        header.Children.Add(TitleText("已保存的快照"));
        card.Children.Add(header);

        card.Children.Add(snapshotHost);
        snapshotNote.FontSize = 13;
        snapshotNote.Foreground = BrushOf("TextMuted", "#64748B");
        snapshotNote.TextWrapping = TextWrapping.Wrap;
        snapshotNote.Margin = new Thickness(0, 8, 0, 12);
        card.Children.Add(snapshotNote);

        restoreSnapBtn.HorizontalAlignment = HorizontalAlignment.Left;
        card.Children.Add(restoreSnapBtn);
        stack.Children.Add(Card(card));

        var recoveryBox = new StackPanel();
        manualRecoverNote.Text = "当前没有中断未完成的操作。";
        manualRecoverNote.FontSize = 13;
        manualRecoverNote.Foreground = BrushOf("TextMuted", "#64748B");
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
            MessageBox.Show(owner, code == 0 ? "快照恢复已完成！\n\n请重启一次电脑，以使原始网络、IPv6 与区域设置完全恢复生效。" : LiveActions.Result(code), "网络配置中心");
            await LoadSnapshotsAsync();
        }
        catch (Exception error)
        {
            LogBrokerFailure(error);
            MessageBox.Show(owner, "无法完成恢复，请核对快照和恢复记录。", "网络配置中心");
        }
        finally
        {
            SetBusy(false);
            await RefreshHomeAndPendingAsync();
        }
    }
}
