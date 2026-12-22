using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using NetworkManager.Core;
using NetworkManager.Core.Recovery;

namespace NetworkManager;

internal sealed class SnapshotPicker : StackPanel
{
    readonly ListBox list = new() { MaxHeight = 200, Margin = new Thickness(0, 0, 0, 10) };
    readonly Button remove = new() { Content = "删除所选快照", IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Left };
    SnapshotInfo? Selected => (list.SelectedItem as ListBoxItem)?.Tag as SnapshotInfo;
    internal SnapshotInfo? SelectedSnapshot => Selected;
    internal event Action? SelectionChanged;
    public string RestoreId => Selected is { Valid: true } item ? item.Id : throw new InvalidDataException();

    public SnapshotPicker(
        Func<IReadOnlyList<SnapshotInfo>> read,
        Action<string, string> delete,
        Func<string, bool> confirm,
        IReadOnlyList<SnapshotInfo>? initialItems = null,
        bool offload = true)
    {
        if (Application.Current?.TryFindResource("DangerOutlineButton") is Style danger) remove.Style = danger;
        AutomationProperties.SetName(list, "可用快照");
        Children.Add(list);
        Children.Add(remove);
        list.SelectionChanged += (_, _) =>
        {
            remove.IsEnabled = Selected is { Valid: true, Protected: false, Default: false };
            SelectionChanged?.Invoke();
        };
        void Populate(IReadOnlyList<SnapshotInfo> items)
        {
            list.Items.Clear();
            foreach (var item in items)
            {
                string kindLabel = item.Kind == "auto" ? "自动快照" : item.Kind == "manual" ? "手动快照" : item.Kind;
                string status = !item.Valid ? "无法验证" : item.Default ? "首次恢复点（受保护）" : item.Protected ? "当前使用中" : kindLabel;
                string displayTime = DateTimeOffset.TryParse(item.Time, out var dt) ? dt.LocalDateTime.ToString("yyyy-MM-dd HH:mm") : item.Time;
                var row = new ListBoxItem { Tag = item, Content = $"{status}  ·  {displayTime}  （{item.Id}）", IsEnabled = item.Valid };
                list.Items.Add(row);
                if (item.Default && item.Valid) list.SelectedItem = row;
            }
            SelectionChanged?.Invoke();
        }
        void RefreshSync() => Populate(read());
        remove.Click += async (_, _) =>
        {
            if (!IsEnabled || !remove.IsEnabled || Selected is not { Valid: true, Protected: false, Default: false } item) return;
            IsEnabled = false;
            try
            {
                if (!confirm(item.Id)) return;
                if (offload)
                {
                    await Task.Run(() => delete(item.Id, item.Id));
                    var updated = await Task.Run(read);
                    Populate(updated);
                }
                else
                {
                    delete(item.Id, item.Id);
                    RefreshSync();
                }
            }
            catch
            {
                list.Items.Clear();
                Children.Add(new TextBlock { Text = "无法确认删除结果，请重新打开快照列表。" });
            }
            finally { IsEnabled = true; }
        };
        if (initialItems != null) Populate(initialItems);
        else RefreshSync();
    }

    internal static void Verify(LocalStore parent)
    {
        var store = new LocalStore(Path.Combine(parent.Root, "snapshots-check-" + Guid.NewGuid().ToString("N")));
        var vault = new SnapshotVault(store, OfflineExample.Synthetic);
        var first = vault.First(OfflineExample.Sample);
        var manual = vault.Manual(OfflineExample.Sample());
        int reads = 0, prompts = 0, writes = 0;
        bool accept = false;
        var picker = new SnapshotPicker(() => { reads++; return vault.List(); },
            (id, confirmation) => { vault.Delete(id, confirmation); writes++; },
            id => { prompts++; return accept && id == manual; },
            offload: false);
        void Click() => picker.remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        static void Check(bool ok, int id)
        {
            if (!ok) throw new InvalidDataException($"V1-{id:D4}");
        }
        Check(picker.list.Items.Count == 2, 743);
        Check(picker.RestoreId == first, 744);
        Check(!picker.remove.IsEnabled, 745);
        Click();
        Check(prompts == 0, 747);
        picker.list.SelectedItem = picker.list.Items.Cast<ListBoxItem>().Single(x => ((SnapshotInfo)x.Tag).Id == manual);
        Check(picker.Selected?.Id == manual, 746);
        Click();
        Check(writes == 0 && prompts == 1, 748);
        Check(picker.RestoreId == manual, 749);
        accept = true;
        Click();
        Check(writes == 1 && vault.List().Single().Id == first, 750);
        Check(reads == 2, 751);
        Check(picker.RestoreId == first, 752);
        Check(picker.list.Items.Count == 1, 753);
        var other = vault.Manual(OfflineExample.Sample());
        var busy = new SnapshotPicker(vault.List, (_, _) => writes++, _ => true);
        busy.list.SelectedItem = busy.list.Items.Cast<ListBoxItem>().Single(x => ((SnapshotInfo)x.Tag).Id == other);
        busy.IsEnabled = false;
        busy.remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(writes == 1, 754);
    }
}
