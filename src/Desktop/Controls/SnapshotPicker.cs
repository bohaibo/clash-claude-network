using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using NetworkManager.Core;
using NetworkManager.Core.Recovery;

namespace NetworkManager;

internal sealed class SnapshotPicker : StackPanel
{
    readonly Border selectedBanner = new()
    {
        CornerRadius = new CornerRadius(12),
        BorderThickness = new Thickness(1),
        Padding = new Thickness(16, 13, 16, 13),
        Margin = new Thickness(0, 0, 0, 14),
        Visibility = Visibility.Collapsed
    };
    readonly TextBlock selectedTitle = new() { FontSize = 15.5, FontWeight = FontWeights.Bold };
    readonly TextBlock selectedId = new() { FontSize = 12, FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"), Margin = new Thickness(0, 2, 0, 0) };
    readonly Border selectedBadge = new() { CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(1), Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock selectedBadgeText = new() { FontSize = 11.5, FontWeight = FontWeights.SemiBold };

    readonly ListBox list = new() { Margin = new Thickness(0, 0, 0, 6), Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
    readonly Button remove = new() { Content = "删除所选快照", IsEnabled = false, VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(12, 6, 12, 6), MinHeight = 32 };
    readonly Dictionary<string, (Border Card, Border IconBox, TextBlock IconGlyph, Border Radio, TextBlock RadioCheck)> cardVisuals = new(StringComparer.OrdinalIgnoreCase);

    SnapshotInfo? Selected => (list.SelectedItem as ListBoxItem)?.Tag as SnapshotInfo;
    internal SnapshotInfo? SelectedSnapshot => Selected;
    internal event Action? SelectionChanged;
    public string RestoreId => Selected is { Valid: true } item ? item.Id : throw new InvalidDataException();

    static Brush BrushOf(string key, string fallback)
        => Application.Current?.TryFindResource(key) as Brush ?? (Brush)new BrushConverter().ConvertFromString(fallback)!;

    static void ApplyStyle(FrameworkElement element, string key)
    {
        if (Application.Current?.TryFindResource(key) is Style style) element.Style = style;
    }

    public SnapshotPicker(
        Func<IReadOnlyList<SnapshotInfo>> read,
        Action<string, string> delete,
        Func<string, bool> confirm,
        IReadOnlyList<SnapshotInfo>? initialItems = null,
        bool offload = true,
        bool compactHeight = false)
    {
        ApplyStyle(remove, "DangerOutlineButton");
        AutomationProperties.SetName(list, "可用快照");

        // Selected summary banner (V1 .snapshot-selection style)
        selectedBanner.Background = BrushOf("SurfaceMuted", "#F4F3EF");
        selectedBanner.BorderBrush = BrushOf("CardBorder", "#E6E4DE");
        var bannerRow = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(remove, Dock.Right);
        bannerRow.Children.Add(remove);
        var bannerText = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        var captionRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 3) };
        captionRow.Children.Add(new TextBlock { Text = "当前已选中的恢复点", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = BrushOf("TextMuted", "#73726B"), VerticalAlignment = VerticalAlignment.Center });
        selectedBadge.Child = selectedBadgeText;
        captionRow.Children.Add(selectedBadge);
        bannerText.Children.Add(captionRow);
        selectedTitle.Foreground = BrushOf("TextPrimary", "#141413");
        selectedId.Foreground = BrushOf("TextMuted", "#73726B");
        bannerText.Children.Add(selectedTitle);
        bannerText.Children.Add(selectedId);
        bannerRow.Children.Add(bannerText);
        selectedBanner.Child = bannerRow;
        Children.Add(selectedBanner);

        // Borderless 2-column card grid ListBox
        var listTemplate = new ControlTemplate(typeof(ListBox));
        var scroll = new FrameworkElementFactory(typeof(ScrollViewer));
        scroll.SetValue(FocusableProperty, false);
        scroll.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
        scroll.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        scroll.AppendChild(new FrameworkElementFactory(typeof(ItemsPresenter)));
        listTemplate.VisualTree = scroll;
        list.Template = listTemplate;

        var panelFactory = new FrameworkElementFactory(typeof(UniformGrid));
        panelFactory.SetValue(UniformGrid.ColumnsProperty, 2);
        list.ItemsPanel = new ItemsPanelTemplate(panelFactory);

        var itemStyle = new Style(typeof(ListBoxItem));
        itemStyle.Setters.Add(new Setter(CursorProperty, System.Windows.Input.Cursors.Hand));
        itemStyle.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        itemStyle.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Stretch));
        itemStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0)));
        itemStyle.Setters.Add(new Setter(MarginProperty, new Thickness(0)));
        var itemTemplate = new ControlTemplate(typeof(ListBoxItem));
        itemTemplate.VisualTree = new FrameworkElementFactory(typeof(ContentPresenter));
        itemStyle.Setters.Add(new Setter(Control.TemplateProperty, itemTemplate));
        list.ItemContainerStyle = itemStyle;

        if (compactHeight) list.MaxHeight = 360;
        Children.Add(list);

        void UpdateSelectionVisuals()
        {
            var sel = Selected;
            remove.IsEnabled = sel is { Valid: true, Protected: false, Default: false };
            selectedBanner.Visibility = sel != null ? Visibility.Visible : Visibility.Collapsed;
            if (sel != null)
            {
                string timeText = DateTimeOffset.TryParse(sel.Time, out var dt) ? dt.LocalDateTime.ToString("yyyy-MM-dd HH:mm") : sel.Time;
                string badgeText = !sel.Valid ? "无法验证" : sel.Default ? "首次恢复点 · 受保护" : sel.Protected ? "当前使用中" : sel.Kind == "manual" ? "手动快照" : "自动快照";
                var (bgHex, fgHex, bdHex) = BadgePalette(sel);
                selectedBanner.Background = sel.Default ? BrushOf("SuccessSoft", "#EAF6EF") : BrushOf("SurfaceMuted", "#F4F3EF");
                selectedBanner.BorderBrush = sel.Default ? BrushOf("SuccessBorder", "#C9E5D5") : BrushOf("CardBorder", "#E6E4DE");
                selectedBadge.Background = (Brush)new BrushConverter().ConvertFromString(bgHex)!;
                selectedBadge.BorderBrush = (Brush)new BrushConverter().ConvertFromString(bdHex)!;
                selectedBadgeText.Foreground = (Brush)new BrushConverter().ConvertFromString(fgHex)!;
                selectedBadgeText.Text = badgeText;
                selectedTitle.Text = timeText;
                selectedId.Text = sel.Id;
            }

            foreach (var (id, v) in cardVisuals)
            {
                bool active = sel != null && string.Equals(sel.Id, id, StringComparison.OrdinalIgnoreCase);
                v.Card.BorderBrush = active ? BrushOf("Accent", "#18181B") : BrushOf("CardBorder", "#E6E4DE");
                v.Card.BorderThickness = active ? new Thickness(1.6) : new Thickness(1);
                v.Card.Effect = active ? Application.Current?.TryFindResource("TabShadow") as System.Windows.Media.Effects.Effect : Application.Current?.TryFindResource("CardShadow") as System.Windows.Media.Effects.Effect;
                v.IconBox.Background = active ? BrushOf("Accent", "#18181B") : BrushOf("NeutralBg", "#F1F0EC");
                v.IconGlyph.Foreground = active ? Brushes.White : BrushOf("TextSecondary", "#52524C");
                v.Radio.Background = active ? BrushOf("Accent", "#18181B") : Brushes.Transparent;
                v.Radio.BorderBrush = active ? BrushOf("Accent", "#18181B") : BrushOf("InputHoverBorder", "#A8A69E");
                v.RadioCheck.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            }
            SelectionChanged?.Invoke();
        }

        async Task DeleteItemAsync(SnapshotInfo item)
        {
            if (!IsEnabled || item is not { Valid: true, Protected: false, Default: false }) return;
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
                    Populate(read());
                }
            }
            catch
            {
                list.Items.Clear();
                cardVisuals.Clear();
                Children.Add(new TextBlock { Text = "无法确认删除结果，请重新打开快照列表。", Foreground = BrushOf("DangerText", "#B42318") });
            }
            finally { IsEnabled = true; }
        }

        void Populate(IReadOnlyList<SnapshotInfo> items)
        {
            list.Items.Clear();
            cardVisuals.Clear();
            var iconFont = Application.Current?.TryFindResource("IconFont") as FontFamily ?? new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");

            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                bool canDelete = item is { Valid: true, Protected: false, Default: false };
                string kindLabel = item.Kind == "auto" ? "自动快照" : item.Kind == "manual" ? "手动快照" : item.Kind;
                string displayTime = DateTimeOffset.TryParse(item.Time, out var dt) ? dt.LocalDateTime.ToString("yyyy-MM-dd HH:mm") : item.Time;
                var (bgHex, fgHex, borderHex) = BadgePalette(item);

                var cardBody = new StackPanel { Margin = new Thickness(16, 14, 16, 12) };

                var topRow = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
                var radioCheck = new TextBlock
                {
                    Text = "\uE73E",
                    FontFamily = iconFont,
                    FontSize = 11,
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Visibility = Visibility.Collapsed
                };
                var radio = new Border
                {
                    Width = 20,
                    Height = 20,
                    CornerRadius = new CornerRadius(10),
                    BorderThickness = new Thickness(1.5),
                    BorderBrush = BrushOf("InputHoverBorder", "#A8A69E"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = radioCheck
                };
                DockPanel.SetDock(radio, Dock.Right);
                topRow.Children.Add(radio);

                var iconGlyph = new TextBlock
                {
                    Text = !item.Valid ? "\uE7BA" : item.Default ? "\uEA18" : "\uE81C",
                    FontFamily = iconFont,
                    FontSize = 16,
                    Foreground = BrushOf("TextSecondary", "#52524C"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var iconBox = new Border
                {
                    Width = 36,
                    Height = 36,
                    CornerRadius = new CornerRadius(10),
                    Background = BrushOf("NeutralBg", "#F1F0EC"),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Child = iconGlyph
                };
                topRow.Children.Add(iconBox);
                cardBody.Children.Add(topRow);

                cardBody.Children.Add(new TextBlock
                {
                    Text = displayTime,
                    FontSize = 15,
                    FontWeight = FontWeights.Bold,
                    Foreground = item.Valid ? BrushOf("TextPrimary", "#141413") : BrushOf("TextMuted", "#73726B")
                });
                cardBody.Children.Add(new TextBlock
                {
                    Text = item.Id,
                    FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
                    FontSize = 11.5,
                    Foreground = BrushOf("TextMuted", "#73726B"),
                    Margin = new Thickness(0, 2, 0, 8),
                    TextTrimming = TextTrimming.CharacterEllipsis
                });

                var tags = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
                tags.Children.Add(TagPill(item.Default ? "首次恢复点" : kindLabel, bgHex, fgHex, borderHex));
                if (item.Default) tags.Children.Add(TagPill("受保护", "#EAF6EF", "#157042", "#C9E5D5"));
                else if (item.Protected) tags.Children.Add(TagPill("当前使用中", "#FCF2DE", "#8A5A00", "#ECD9B3"));
                if (!item.Valid) tags.Children.Add(TagPill("记录不完整", "#FDECEA", "#B42318", "#F2C9C5"));
                cardBody.Children.Add(tags);

                string desc = !item.Valid ? "记录不完整，暂不可恢复"
                    : item.Default ? "首次配置前自动保存的原始系统状态"
                    : item.SystemRecorded ? "含客户端配置与系统设置备份" : "客户端配置快照";
                cardBody.Children.Add(new TextBlock
                {
                    Text = desc,
                    FontSize = 12,
                    Foreground = BrushOf("TextMuted", "#73726B"),
                    TextWrapping = TextWrapping.Wrap
                });

                var footerRow = new DockPanel();
                var inlineDelete = new Button
                {
                    Content = "删除",
                    FontSize = 12,
                    Padding = new Thickness(8, 3, 8, 3),
                    MinHeight = 24,
                    IsEnabled = canDelete,
                    Visibility = canDelete ? Visibility.Visible : Visibility.Collapsed
                };
                ApplyStyle(inlineDelete, "DangerOutlineButton");
                inlineDelete.Click += async (_, e) =>
                {
                    e.Handled = true;
                    await DeleteItemAsync(item);
                };
                DockPanel.SetDock(inlineDelete, Dock.Right);
                footerRow.Children.Add(inlineDelete);
                string protectionText = !item.Valid ? "已损坏" : item.Default ? "首次基线不可删除" : item.Protected ? "使用中不可删除" : "可删除此快照";
                footerRow.Children.Add(new TextBlock
                {
                    Text = protectionText,
                    FontSize = 11.5,
                    Foreground = BrushOf("TextMuted", "#73726B"),
                    VerticalAlignment = VerticalAlignment.Center
                });

                var footer = new Border
                {
                    Background = (Brush)new BrushConverter().ConvertFromString("#FAFAF8")!,
                    BorderBrush = BrushOf("CardBorder", "#E6E4DE"),
                    BorderThickness = new Thickness(0, 1, 0, 0),
                    CornerRadius = new CornerRadius(0, 0, 13, 13),
                    Padding = new Thickness(14, 9, 12, 9),
                    Child = footerRow
                };

                var cardInner = new StackPanel();
                cardInner.Children.Add(cardBody);
                cardInner.Children.Add(footer);

                var card = new Border
                {
                    Background = BrushOf("CardBg", "#FFFFFF"),
                    BorderBrush = BrushOf("CardBorder", "#E6E4DE"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(14),
                    Margin = new Thickness(i % 2 == 0 ? 0 : 6, 0, i % 2 == 0 ? 6 : 0, 12),
                    Child = cardInner,
                    Opacity = item.Valid ? 1.0 : 0.65
                };

                cardVisuals[item.Id] = (card, iconBox, iconGlyph, radio, radioCheck);
                var row = new ListBoxItem { Tag = item, Content = card, IsEnabled = item.Valid };
                list.Items.Add(row);
                if (item.Default && item.Valid) list.SelectedItem = row;
            }
            UpdateSelectionVisuals();
        }

        list.SelectionChanged += (_, _) => UpdateSelectionVisuals();
        remove.Click += async (_, _) =>
        {
            if (Selected is { Valid: true, Protected: false, Default: false } item)
                await DeleteItemAsync(item);
        };

        if (initialItems != null) Populate(initialItems);
        else Populate(read());
    }

    static (string Bg, string Fg, string Bd) BadgePalette(SnapshotInfo item)
        => !item.Valid
            ? ("#FDECEA", "#B42318", "#F2C9C5")
            : item.Default
                ? ("#EAF6EF", "#157042", "#C9E5D5")
                : item.Protected
                    ? ("#FCF2DE", "#8A5A00", "#ECD9B3")
                    : ("#F1F0EC", "#52524C", "#E6E4DE");

    static Border TagPill(string text, string bgHex, string fgHex, string borderHex) => new()
    {
        Background = (Brush)new BrushConverter().ConvertFromString(bgHex)!,
        BorderBrush = (Brush)new BrushConverter().ConvertFromString(borderHex)!,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(5),
        Padding = new Thickness(7, 2, 7, 2),
        Margin = new Thickness(0, 0, 6, 4),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)new BrushConverter().ConvertFromString(fgHex)!
        }
    };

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
