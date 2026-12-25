using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using NetworkManager.Core.Integration;
using NetworkManager.Core.Maintenance;
using NetworkManager.Core.Recovery;
using Path = System.IO.Path;

namespace NetworkManager;

internal sealed partial class LiveWorkspace
{
    UIElement BuildBypassPage()
    {
        var stack = new StackPanel();
        var panel = new StackPanel();
        panel.Children.Add(TitleText("临时直连分组"));
        panel.Children.Add(MutedText("左侧选择或新建分组，右侧填写需要直连的内容（每行一条）。改动先留在草稿中，最后点「保存并应用全部变更」一次性生效。格式：IPv4 如 192.168.1.0/24；域名如 baidu.com 或 +.example.com；进程如 WeChat.exe。", new Thickness(0, 3, 0, 12)));

        var dirtyRow = new DockPanel();
        discardDraftBtn.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(discardDraftBtn, Dock.Right);
        dirtyRow.Children.Add(discardDraftBtn);
        dirtyRow.Children.Add(new TextBlock
        {
            Text = "有未保存的分组改动，完成后点击下方「保存并应用全部变更」一次性生效。",
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            Foreground = BrushOf("WarningText", "#92400E"),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0)
        });
        bypassDirtyBanner.Child = dirtyRow;
        ApplyStyle(bypassDirtyBanner, "WarningCard");
        panel.Children.Add(bypassDirtyBanner);

        var split = new Grid();
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(210) });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Left: visible group list + quick actions
        var left = new StackPanel();
        var newBtn = new Button { Content = "+ 新建分组", Margin = new Thickness(0, 0, 0, 8) };
        newBtn.Padding = new Thickness(12, 7, 12, 7);
        AutomationProperties.SetName(groupList, "已保存的直连分组");
        groupList.ItemsSource = groupLabels;
        disableAllBypassBtn.Padding = new Thickness(12, 6, 12, 6);
        left.Children.Add(newBtn);
        left.Children.Add(groupList);
        left.Children.Add(disableAllBypassBtn);
        SetColumn(left, 0);
        split.Children.Add(left);

        // Right: editor + quick templates
        var right = new StackPanel();
        var nameRow = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(groupOn, Dock.Right);
        groupOn.Margin = new Thickness(14, 0, 0, 0);
        groupOn.VerticalAlignment = VerticalAlignment.Center;
        nameRow.Children.Add(groupOn);
        groupTitle.Tag = "分组名称，如：公司内网 / 微信直连";
        AutomationProperties.SetName(groupTitle, "分组名称");
        nameRow.Children.Add(groupTitle);
        right.Children.Add(nameRow);

        var tplRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        tplRow.Children.Add(new TextBlock { Text = "常用快捷添加：", FontSize = 12.5, Foreground = BrushOf("TextMuted", "#64748B"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 4) });
        void AddTemplate(string label, Action fill)
        {
            var b = new Button { Content = label, Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(10, 4, 10, 4), MinHeight = 28, FontSize = 12.5 };
            ApplyStyle(b, "SecondaryButton");
            b.Click += (_, _) =>
            {
                bool prev = syncingBypassForm;
                syncingBypassForm = true;
                try { fill(); }
                finally { syncingBypassForm = prev; }
                OnBypassFieldEdited();
            };
            tplRow.Children.Add(b);
        }
        static void AppendLine(TextBox box, string line)
        {
            var lines = box.Text.Split('\n').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
            if (!lines.Contains(line, StringComparer.OrdinalIgnoreCase)) lines.Add(line);
            box.Text = string.Join(Environment.NewLine, lines);
        }
        AddTemplate("+ 局域网", () =>
        {
            if (string.IsNullOrWhiteSpace(groupTitle.Text)) groupTitle.Text = "局域网直连";
            AppendLine(groupIps, "192.168.0.0/16");
            groupOn.IsChecked = true;
        });
        AddTemplate("+ 微信", () =>
        {
            if (string.IsNullOrWhiteSpace(groupTitle.Text)) groupTitle.Text = "微信直连";
            AppendLine(groupApps, "WeChat.exe");
            AppendLine(groupApps, "Weixin.exe");
            groupOn.IsChecked = true;
        });
        AddTemplate("+ QQ", () =>
        {
            if (string.IsNullOrWhiteSpace(groupTitle.Text)) groupTitle.Text = "QQ 直连";
            AppendLine(groupApps, "QQ.exe");
            groupOn.IsChecked = true;
        });
        right.Children.Add(tplRow);

        var cols = new UniformGrid { Columns = 3, Margin = new Thickness(0, 0, 0, 10) };
        UIElement Box(string title, string placeholder, TextBox input, Thickness margin)
        {
            var s = new StackPanel { Margin = margin };
            s.Children.Add(new TextBlock { Text = title, FontSize = 12.5, Foreground = BrushOf("TextSecondary", "#475569"), Margin = new Thickness(0, 0, 0, 5) });
            input.Tag = placeholder;
            AutomationProperties.SetName(input, title);
            s.Children.Add(input);
            return s;
        }
        cols.Children.Add(Box("IPv4 或网段", "如 192.168.1.0/24", groupIps, new Thickness(0, 0, 6, 0)));
        cols.Children.Add(Box("网站域名", "如 +.example.com", groupDomains, new Thickness(3, 0, 3, 0)));
        cols.Children.Add(Box("软件进程名", "如 WeChat.exe", groupApps, new Thickness(6, 0, 0, 0)));
        right.Children.Add(cols);

        groupNote.Tag = "备注说明（可选）";
        groupNote.Margin = new Thickness(0, 0, 0, 12);
        AutomationProperties.SetName(groupNote, "分组备注");
        right.Children.Add(groupNote);

        var actions = new WrapPanel();
        actions.Children.Add(saveGroupsBtn);
        actions.Children.Add(removeGroupBtn);
        actions.Children.Add(retryCleanupBtn);
        actions.Children.Add(goSyncAfterBypassBtn);
        right.Children.Add(actions);

        groupNotice.FontSize = 13;
        groupNotice.TextWrapping = TextWrapping.Wrap;
        groupNotice.Foreground = BrushOf("TextMuted", "#64748B");
        groupNotice.Margin = new Thickness(0, 10, 0, 0);
        right.Children.Add(groupNotice);

        SetColumn(right, 2);
        split.Children.Add(right);
        panel.Children.Add(split);

        foreach (var box in new[] { groupTitle, groupIps, groupDomains, groupApps, groupNote })
            box.TextChanged += (_, _) => OnBypassFieldEdited();
        groupOn.Click += (_, _) => OnBypassFieldEdited();
        groupList.SelectionChanged += (_, _) => { if (!syncingBypassForm) ShowSelectedGroup(); };
        newBtn.Click += (_, _) => CreateNewDraftGroup();
        discardDraftBtn.Click += (_, _) => LoadGroups();
        saveGroupsBtn.Click += async (_, _) => await CommitGroupsAsync();
        disableAllBypassBtn.Click += (_, _) => DisableAllDraftGroups();
        removeGroupBtn.Click += (_, _) => RemoveSelectedDraftGroup();
        retryCleanupBtn.Click += async (_, _) => await RetryBypassCleanupAsync();
        goSyncAfterBypassBtn.Click += (_, _) => nav.SelectedIndex = 3;

        bypassCard.Child = panel;
        ApplyStyle(bypassCard, "Card");
        stack.Children.Add(bypassCard);
        return stack;
    }

    static string FormatGroupLabel(PrivateGroup g)
        => (g.Enabled ? "● " : "○ ") + (string.IsNullOrWhiteSpace(g.Name) ? "（未命名分组）" : g.Name);

    void RefreshPendingCleanupFlag()
    {
        try { hasPendingCleanup = File.Exists(Path.Combine(data.Root, "direct-cleanup.json")); }
        catch { hasPendingCleanup = false; }
    }

    void UpdateBypassDirtyUi()
    {
        bypassDirtyBanner.Visibility = bypassDirty ? Visibility.Visible : Visibility.Collapsed;
        saveGroupsBtn.Content = bypassDirty ? "保存并应用全部变更 *" : "保存并应用全部变更";
        saveGroupsBtn.IsEnabled = !busy && savedGroups != null && bypassDirty;
        disableAllBypassBtn.IsEnabled = !busy && savedGroups != null && draftGroups.Any(g => g.Enabled);
        retryCleanupBtn.Visibility = hasPendingCleanup ? Visibility.Visible : Visibility.Collapsed;
    }

    void RefreshDraftListLabels()
    {
        bool prev = syncingBypassForm;
        syncingBypassForm = true;
        try
        {
            groupLabels.Clear();
            foreach (var g in draftGroups) groupLabels.Add(FormatGroupLabel(g));
            groupList.SelectedIndex = editingIndex >= 0 && editingIndex < draftGroups.Count ? editingIndex : -1;
        }
        finally { syncingBypassForm = prev; }
    }

    void LoadGroups(string? selectedId = null)
    {
        RefreshPendingCleanupFlag();
        try
        {
            savedGroups = bypass.Load();
            groupsLoaded = true;
            draftGroups.Clear();
            draftGroups.AddRange(savedGroups.Groups);
            bypassDirty = false;
            goSyncAfterBypassBtn.Visibility = Visibility.Collapsed;
            editingIndex = selectedId == null ? (draftGroups.Count > 0 ? 0 : -1) : draftGroups.FindIndex(g => g.Id == selectedId);
            RefreshDraftListLabels();
            ShowSelectedGroup(isNew: draftGroups.Count == 0);
            UpdateBypassDirtyUi();
            groupNotice.Foreground = BrushOf("TextMuted", "#64748B");
            groupNotice.Text = $"已保存 {savedGroups.Groups.Length} / 30 组，启用 {savedGroups.Groups.Count(g => g.Enabled)} 组。支持一次编辑多个分组后统一保存。";
        }
        catch
        {
            savedGroups = null;
            draftGroups.Clear();
            editingIndex = -1;
            bypassDirty = false;
            RefreshDraftListLabels();
            ShowSelectedGroup();
            UpdateBypassDirtyUi();
            groupNotice.Foreground = BrushOf("DangerText", "#B91C1C");
            groupNotice.Text = "无法读取直连分组，已保留原文件并停止写入。";
        }
    }

    PrivateGroup? SelectedGroup()
        => editingIndex >= 0 && editingIndex < draftGroups.Count ? draftGroups[editingIndex] : null;

    void ShowSelectedGroup(bool isNew = false)
    {
        syncingBypassForm = true;
        try
        {
            editingIndex = isNew ? -1 : groupList.SelectedIndex;
            var item = SelectedGroup();
            removeGroupBtn.IsEnabled = item != null;
            groupTitle.Text = item?.Name ?? "";
            groupNote.Text = item?.Note ?? "";
            groupOn.IsChecked = item?.Enabled ?? isNew;
            groupIps.Text = string.Join(Environment.NewLine, item?.Ips ?? []);
            groupDomains.Text = string.Join(Environment.NewLine, item?.Domains ?? []);
            groupApps.Text = string.Join(Environment.NewLine, item?.Processes ?? []);
        }
        finally { syncingBypassForm = false; }
    }

    void CreateNewDraftGroup()
    {
        if (savedGroups == null) return;
        syncingBypassForm = true;
        try { groupList.SelectedIndex = -1; }
        finally { syncingBypassForm = false; }
        ShowSelectedGroup(isNew: true);
        groupTitle.Focus();
    }

    void OnBypassFieldEdited()
    {
        if (syncingBypassForm || savedGroups == null) return;
        if (editingIndex < 0)
        {
            if (draftGroups.Count >= 30)
            {
                groupNotice.Foreground = BrushOf("DangerText", "#B91C1C");
                groupNotice.Text = "最多支持 30 个临时直连分组。";
                return;
            }
            string id = "custom-" + Guid.NewGuid().ToString("N")[..10];
            var created = new PrivateGroup(id, groupTitle.Text, groupOn.IsChecked == true,
                groupIps.Text.Split('\n'), groupDomains.Text.Split('\n'), groupApps.Text.Split('\n'), groupNote.Text);
            draftGroups.Add(created);
            editingIndex = draftGroups.Count - 1;
            removeGroupBtn.IsEnabled = true;

            bool prev = syncingBypassForm;
            syncingBypassForm = true;
            try
            {
                groupLabels.Add(FormatGroupLabel(created));
                groupList.SelectedIndex = editingIndex;
            }
            finally { syncingBypassForm = prev; }
        }
        else if (editingIndex < draftGroups.Count)
        {
            var old = draftGroups[editingIndex];
            var updated = new PrivateGroup(old.Id, groupTitle.Text, groupOn.IsChecked == true,
                groupIps.Text.Split('\n'), groupDomains.Text.Split('\n'), groupApps.Text.Split('\n'), groupNote.Text);
            draftGroups[editingIndex] = updated;

            string newLabel = FormatGroupLabel(updated);
            if (editingIndex < groupLabels.Count && groupLabels[editingIndex] != newLabel)
            {
                bool prev = syncingBypassForm;
                syncingBypassForm = true;
                try
                {
                    groupLabels[editingIndex] = newLabel;
                    groupList.SelectedIndex = editingIndex;
                }
                finally { syncingBypassForm = prev; }
            }
        }
        bypassDirty = true;
        UpdateBypassDirtyUi();
    }

    void DisableAllDraftGroups()
    {
        if (fixture || busy || savedGroups == null || draftGroups.Count == 0) return;
        for (int i = 0; i < draftGroups.Count; i++) draftGroups[i] = draftGroups[i] with { Enabled = false };
        bypassDirty = true;
        RefreshDraftListLabels();
        ShowSelectedGroup(isNew: editingIndex < 0);
        UpdateBypassDirtyUi();
        groupNotice.Foreground = BrushOf("WarningText", "#92400E");
        groupNotice.Text = "已将全部分组设为关闭，点击「保存并应用全部变更」后生效。";
    }

    void RemoveSelectedDraftGroup()
    {
        if (fixture || busy || savedGroups == null || editingIndex < 0 || editingIndex >= draftGroups.Count) return;
        string removedName = draftGroups[editingIndex].Name;
        draftGroups.RemoveAt(editingIndex);
        editingIndex = draftGroups.Count > 0 ? Math.Min(editingIndex, draftGroups.Count - 1) : -1;
        bypassDirty = true;
        RefreshDraftListLabels();
        ShowSelectedGroup(isNew: editingIndex < 0);
        UpdateBypassDirtyUi();
        groupNotice.Foreground = BrushOf("WarningText", "#92400E");
        groupNotice.Text = $"已从草稿中移除「{removedName}」，点击「保存并应用全部变更」后生效。";
    }

    bool HasGistBindingFile()
    {
        try { return Directory.EnumerateFiles(data.Root, "binding-*.json").Any(); }
        catch { return false; }
    }

    async Task CommitGroupsAsync()
    {
        if (fixture || busy || savedGroups == null) return;
        if (draftGroups.Count > 30)
        {
            groupNotice.Foreground = BrushOf("DangerText", "#B91C1C");
            groupNotice.Text = "最多支持 30 个临时直连分组，请先删除多余分组。";
            return;
        }
        var normalized = new List<PrivateGroup>(draftGroups.Count);
        for (int idx = 0; idx < draftGroups.Count; idx++)
        {
            try { normalized.Add(draftGroups[idx].Normalize()); }
            catch (Exception ex) when (ex is InvalidDataException or FormatException or OverflowException)
            {
                editingIndex = idx;
                RefreshDraftListLabels();
                ShowSelectedGroup();
                groupNotice.Foreground = BrushOf("DangerText", "#B91C1C");
                groupNotice.Text = $"第 {idx + 1} 个分组无法保存：" + (string.IsNullOrWhiteSpace(ex.Message) ? "请检查名称、格式或保护域名。" : ex.Message);
                if (string.IsNullOrWhiteSpace(groupTitle.Text)) groupTitle.Focus();
                return;
            }
        }

        // Pre-validate combined rules (Networks.Temporary via public PrivateSync.DumpPlain) before confirmation / UAC
        try { _ = PrivateSync.DumpPlain(normalized.ToArray()); }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or OverflowException)
        {
            groupNotice.Foreground = BrushOf("DangerText", "#B91C1C");
            groupNotice.Text = "组合规则校验未通过：" + (string.IsNullOrWhiteSpace(ex.Message) ? "请检查分组总数、规则数量上限、名称长度或保护范围。" : ex.Message);
            return;
        }

        string? keepId = SelectedGroup()?.Id;
        if (!ConfirmDialog($"保存并应用全部 {normalized.Count} 个直连分组（启用 {normalized.Count(g => g.Enabled)} 个）？受影响的连接可能短暂中断。")) return;

        SetBusy(true, showDock: false);
        try
        {
            string revision = savedGroups.Revision;
            bool configured = File.Exists(Path.Combine(data.Root, "plan.json"));
            int code = 0;
            if (configured)
            {
                var req = new HostMessage(HostMode.Bypass, Identity.Current(), SourceRevision: revision, Groups: normalized.ToArray());
                (_, code) = await Task.Run(() => Broker.Send(req, default));
                if (code == 3) return;
                if (code is not (0 or 14)) { groupNotice.Foreground = BrushOf("DangerText", "#B91C1C"); groupNotice.Text = LiveActions.Result(code); return; }
            }
            else
            {
                await Task.Run(() => bypass.Save(revision, normalized));
            }
            LoadGroups(keepId);
            syncLoaded = false;
            if (code == 14)
            {
                hasPendingCleanup = true;
                groupNotice.Foreground = BrushOf("WarningText", "#92400E");
                groupNotice.Text = LiveActions.Result(14) + " 可点击「重试清理连接与刷新 DNS」。";
                retryCleanupBtn.Visibility = Visibility.Visible;
            }
            else if (HasGistBindingFile())
            {
                goSyncAfterBypassBtn.Visibility = Visibility.Visible;
                groupNotice.Foreground = BrushOf("AccentText", "#0F5E56");
                groupNotice.Text = $"已保存 {normalized.Count} 组（启用 {normalized.Count(g => g.Enabled)} 组）。如需同步到其他设备，可点击「去多设备同步」。";
            }
        }
        catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            groupNotice.Text = "已取消保存，草稿已保留。";
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or OverflowException)
        {
            groupNotice.Foreground = BrushOf("DangerText", "#B91C1C");
            groupNotice.Text = "保存失败，请检查名称、格式、数量与保护范围；如列表已变化请先刷新。";
        }
        catch { groupNotice.Foreground = BrushOf("DangerText", "#B91C1C"); groupNotice.Text = "无法保存，请检查分组格式、权限及文件占用后重试。"; }
        finally { SetBusy(false, showDock: false); }
    }

    async Task RetryBypassCleanupAsync()
    {
        if (fixture || busy) return;
        SetBusy(true, showDock: false);
        try
        {
            string revision = await Task.Run(() => bypass.Load().Revision);
            var req = new HostMessage(HostMode.BypassCleanup, Identity.Current(), SourceRevision: revision);
            var (_, code) = await Task.Run(() => Broker.Send(req, default));
            if (code == 0)
            {
                hasPendingCleanup = false;
                groupNotice.Foreground = BrushOf("AccentText", "#0F5E56");
                groupNotice.Text = "已完成残留连接清理与 DNS 刷新。";
                retryCleanupBtn.Visibility = Visibility.Collapsed;
            }
            else if (code == 3)
            {
                groupNotice.Text = "已取消重试清理。";
            }
            else
            {
                RefreshPendingCleanupFlag();
                groupNotice.Foreground = BrushOf("WarningText", "#92400E");
                groupNotice.Text = LiveActions.Result(code);
            }
        }
        catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            groupNotice.Text = "已取消重试清理。";
        }
        catch
        {
            groupNotice.Foreground = BrushOf("DangerText", "#B91C1C");
            groupNotice.Text = "重试清理未完成，请稍后重试或查看日志。";
        }
        finally { SetBusy(false, showDock: false); }
    }
}
