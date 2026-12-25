using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace NetworkManager;

internal enum DialogTone { Info, Success, Warning, Danger, Question }

internal sealed class AppDialog : Window
{
    readonly Button primaryBtn;
    readonly Button? cancelBtn;
    readonly TextBlock titleText;
    readonly TextBlock bodyText;

    AppDialog(
        Window? owner,
        string title,
        string message,
        DialogTone tone,
        string primaryText,
        string? cancelText,
        bool dangerPrimary)
    {
        if (owner != null && owner.IsLoaded && owner.IsVisible)
            Owner = owner;
        AppBrand.ApplyWindowChrome(this);
        Title = title;
        Width = 460;
        SizeToContent = SizeToContent.Height;
        MaxHeight = Math.Max(320, SystemParameters.WorkArea.Height * 0.88);
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = Owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        Background = BrushOf("AppBg", "#F6F6F3");
        FontFamily = new FontFamily("Microsoft YaHei UI");
        FontSize = 13.5;

        var (glyph, bgHex, borderHex, fgHex) = ToneVisuals(tone);
        var iconFont = Application.Current?.TryFindResource("IconFont") as FontFamily ?? new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");

        var iconBadge = new Border
        {
            Width = 38,
            Height = 38,
            CornerRadius = new CornerRadius(10),
            Background = HexBrush(bgHex),
            BorderBrush = HexBrush(borderHex),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 0, 14, 0),
            Child = new TextBlock
            {
                Text = glyph,
                FontFamily = iconFont,
                FontSize = 17,
                Foreground = HexBrush(fgHex),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };

        titleText = new TextBlock
        {
            Text = title,
            FontSize = 16,
            FontWeight = FontWeights.Bold,
            Foreground = BrushOf("TextPrimary", "#141413"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        };

        bodyText = new TextBlock
        {
            Text = message,
            FontSize = 13.5,
            LineHeight = 22,
            Foreground = BrushOf("TextSecondary", "#52524C"),
            TextWrapping = TextWrapping.Wrap
        };
        AutomationProperties.SetName(bodyText, message);

        var bodyScroll = new ScrollViewer
        {
            Content = bodyText,
            MaxHeight = 360,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };

        var textCol = new StackPanel();
        textCol.Children.Add(titleText);
        textCol.Children.Add(bodyScroll);

        var headerRow = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(iconBadge, Dock.Left);
        headerRow.Children.Add(iconBadge);
        headerRow.Children.Add(textCol);

        var card = new Border
        {
            Background = BrushOf("CardBg", "#FFFFFF"),
            BorderBrush = BrushOf("CardBorder", "#E6E4DE"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(20, 18, 20, 18),
            Margin = new Thickness(20, 18, 20, 14),
            Child = headerRow
        };
        if (Application.Current?.TryFindResource("CardShadow") is System.Windows.Media.Effects.Effect shadow)
            card.Effect = shadow;

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        bool cautiousConfirm = cancelText != null && (dangerPrimary || tone is DialogTone.Warning or DialogTone.Danger);

        if (cancelText != null)
        {
            cancelBtn = new Button
            {
                Content = cancelText,
                IsCancel = true,
                MinWidth = 84,
                Margin = new Thickness(0, 0, 10, 0)
            };
            ApplyStyle(cancelBtn, "SecondaryButton");
            cancelBtn.Click += (_, _) => DialogResult = false;
            actions.Children.Add(cancelBtn);
        }

        primaryBtn = new Button
        {
            Content = primaryText,
            MinWidth = 96,
            IsDefault = !cautiousConfirm
        };
        if (dangerPrimary) ApplyStyle(primaryBtn, "DangerButton");
        primaryBtn.Click += (_, _) => DialogResult = true;
        actions.Children.Add(primaryBtn);

        var footer = new Border
        {
            Background = BrushOf("SidebarBg", "#FBFBF9"),
            BorderBrush = BrushOf("SidebarBorder", "#E7E6E0"),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(20, 12, 20, 14),
            Child = actions
        };

        var root = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(card);
        Content = root;

        Loaded += (_, _) =>
        {
            if (cautiousConfirm && cancelBtn != null) cancelBtn.Focus();
            else primaryBtn.Focus();
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                DialogResult = false;
                e.Handled = true;
            }
        };
    }

    internal static void Info(Window? owner, string message, string title = "网络配置中心", DialogTone tone = DialogTone.Info, string okText = "知道了")
    {
        if (Application.Current == null)
        {
            MessageBox.Show(message, title);
            return;
        }
        var dialog = new AppDialog(owner, title, message, tone, okText, cancelText: null, dangerPrimary: false);
        dialog.ShowDialog();
    }

    internal static bool Confirm(
        Window? owner,
        string message,
        string title = "确认操作",
        DialogTone tone = DialogTone.Warning,
        string confirmText = "确认继续",
        string cancelText = "取消",
        bool dangerConfirm = false)
    {
        if (Application.Current == null)
        {
            return MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
        }
        var dialog = new AppDialog(owner, title, message, tone, confirmText, cancelText, dangerConfirm);
        return dialog.ShowDialog() == true;
    }

    static (string Glyph, string Bg, string Border, string Fg) ToneVisuals(DialogTone tone) => tone switch
    {
        DialogTone.Success => ("\uE73E", "#EAF6EF", "#C9E5D5", "#157042"),
        DialogTone.Warning => ("\uE7BA", "#FCF2DE", "#ECD9B3", "#8A5A00"),
        DialogTone.Danger => ("\uEA39", "#FDECEA", "#F2C9C5", "#B42318"),
        DialogTone.Question => ("\uE897", "#F0EFEA", "#D7D5CE", "#18181B"),
        _ => ("\uE946", "#F0EFEA", "#D7D5CE", "#18181B")
    };

    static Brush BrushOf(string key, string fallback)
        => Application.Current?.TryFindResource(key) as Brush ?? HexBrush(fallback);

    static Brush HexBrush(string hex)
        => (Brush)new BrushConverter().ConvertFromString(hex)!;

    static void ApplyStyle(FrameworkElement element, string key)
    {
        if (Application.Current?.TryFindResource(key) is Style style) element.Style = style;
    }

    internal static void Verify(Window owner, Action<bool, string> require)
    {
        var info = new AppDialog(owner, "配置完成", "已写入并完成验收。", DialogTone.Success, "知道了", null, false)
        {
            ShowInTaskbar = false, ShowActivated = false, Opacity = 0
        };
        info.Loaded += (_, _) =>
        {
            require(info.cancelBtn == null && info.primaryBtn.IsDefault, "info dialog single default button");
            require(info.titleText.Text == "配置完成" && info.bodyText.Text.Contains("验收"), "info dialog text");
            info.primaryBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        };
        require(info.ShowDialog() == true, "info dialog closes true");

        var warn = new AppDialog(owner, "确认删除", "确定永久删除吗？", DialogTone.Danger, "确认删除", "取消", true)
        {
            ShowInTaskbar = false, ShowActivated = false, Opacity = 0
        };
        warn.Loaded += (_, _) =>
        {
            require(warn.cancelBtn != null && !warn.primaryBtn.IsDefault, "danger confirm disables default enter");
            warn.cancelBtn!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        };
        require(warn.ShowDialog() == false, "danger confirm cancel returns false");
    }
}
