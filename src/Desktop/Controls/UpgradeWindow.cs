using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using NetworkManager.Core.Maintenance;

namespace NetworkManager;

internal sealed class UpgradeWindow : Window
{
    static readonly string[] StageLabels =
    [
        "等待主程序安全退出",
        "获取最新版本与发行签名",
        "下载官方签名安装包",
        "校验签名与文件完整性",
        "替换程序并完成自检"
    ];

    static readonly Brush Carbon = FrozenBrush(0x18, 0x18, 0x1B);
    static readonly Brush Ink = FrozenBrush(0x14, 0x14, 0x13);
    static readonly Brush Secondary = FrozenBrush(0x52, 0x52, 0x4C);
    static readonly Brush Muted = FrozenBrush(0x73, 0x72, 0x6B);
    static readonly Brush SuccessFg = FrozenBrush(0x15, 0x70, 0x42);
    static readonly Brush DangerFg = FrozenBrush(0xB4, 0x23, 0x18);
    static readonly Brush DangerBar = FrozenBrush(0xC0, 0x2B, 0x20);
    static readonly Brush PendingDot = FrozenBrush(0xC4, 0xC1, 0xB7);

    readonly TextBlock titleText = new() { FontSize = 16.5, FontWeight = FontWeights.Bold };
    readonly TextBlock subtitleText = new() { FontSize = 12.5, Margin = new Thickness(0, 2, 0, 0) };
    readonly TextBlock stageCaption = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    readonly TextBlock metricsText = new() { FontSize = 12, FontWeight = FontWeights.Medium, HorizontalAlignment = HorizontalAlignment.Right };
    readonly ProgressBar progressBar = new() { Height = 8, Maximum = 100, Margin = new Thickness(0, 10, 0, 12), Tag = "Running" };
    readonly StackPanel stepsPanel = new();
    readonly Border errorBanner = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 12, 0, 0) };
    readonly TextBlock errorText = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, LineHeight = 19 };
    readonly Border footerBar = new() { Visibility = Visibility.Collapsed };
    readonly Button primaryBtn = new() { MinWidth = 112 };
    readonly Button closeBtn = new() { Content = "关闭", MinWidth = 76, Margin = new Thickness(0, 0, 10, 0) };
    readonly Stopwatch stopwatch = Stopwatch.StartNew();
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly DispatcherTimer? autoLaunchTimer;

    string currentDetail = "正在准备更新…";
    int currentStepIndex;
    bool finished;
    bool succeeded;
    bool shouldRelaunch;
    Action? onRelaunch;

    public bool ShouldRelaunch => shouldRelaunch;

    static Brush FrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public UpgradeWindow(Action? onRelaunch = null)
    {
        this.onRelaunch = onRelaunch;
        AppBrand.ApplyWindowChrome(this);
        Title = "正在更新网络配置中心";
        Width = 476;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Application.Current?.TryFindResource("AppBg") as Brush ?? FrozenBrush(0xF6, 0xF6, 0xF3);
        FontFamily = new FontFamily("Microsoft YaHei UI");
        FontSize = 13.5;

        titleText.Text = "正在更新网络配置中心";
        titleText.Foreground = Ink;
        subtitleText.Text = "请勿关闭电源，完成后将自动重新启动";
        subtitleText.Foreground = Muted;

        var headerRow = new DockPanel { Margin = new Thickness(0, 0, 0, 16) };
        var logo = AppBrand.CreateLogoBadge(38);
        logo.Margin = new Thickness(0, 0, 12, 0);
        DockPanel.SetDock(logo, Dock.Left);
        headerRow.Children.Add(logo);
        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(titleText);
        titles.Children.Add(subtitleText);
        headerRow.Children.Add(titles);

        var statusRow = new DockPanel();
        metricsText.Foreground = Secondary;
        DockPanel.SetDock(metricsText, Dock.Right);
        statusRow.Children.Add(metricsText);
        stageCaption.Foreground = Ink;
        statusRow.Children.Add(stageCaption);
        AutomationProperties.SetLiveSetting(stageCaption, AutomationLiveSetting.Polite);

        errorBanner.Background = FrozenBrush(0xFD, 0xEC, 0xEA);
        errorBanner.BorderBrush = FrozenBrush(0xF2, 0xC9, 0xC5);
        errorBanner.BorderThickness = new Thickness(1);
        errorBanner.CornerRadius = new CornerRadius(10);
        errorBanner.Padding = new Thickness(14, 10, 14, 10);
        errorText.Foreground = DangerFg;
        errorBanner.Child = errorText;

        var cardBody = new StackPanel();
        cardBody.Children.Add(headerRow);
        cardBody.Children.Add(statusRow);
        cardBody.Children.Add(progressBar);
        cardBody.Children.Add(stepsPanel);
        cardBody.Children.Add(errorBanner);

        var card = new Border
        {
            Background = Brushes.White,
            BorderBrush = FrozenBrush(0xE6, 0xE4, 0xDE),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(22, 20, 22, 20),
            Margin = new Thickness(20, 18, 20, 18),
            Child = cardBody
        };
        if (Application.Current?.TryFindResource("CardShadow") is System.Windows.Media.Effects.Effect shadow)
            card.Effect = shadow;

        if (Application.Current?.TryFindResource("SecondaryButton") is Style sec)
            closeBtn.Style = sec;
        closeBtn.Click += (_, _) => Close();
        primaryBtn.Click += (_, _) =>
        {
            shouldRelaunch = true;
            this.onRelaunch?.Invoke();
            Close();
        };

        var footerBtns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        footerBtns.Children.Add(closeBtn);
        footerBtns.Children.Add(primaryBtn);
        footerBar.Background = FrozenBrush(0xFB, 0xFB, 0xF9);
        footerBar.BorderBrush = FrozenBrush(0xE7, 0xE6, 0xE0);
        footerBar.BorderThickness = new Thickness(0, 1, 0, 0);
        footerBar.Padding = new Thickness(20, 12, 20, 14);
        footerBar.Child = footerBtns;

        var root = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(footerBar, Dock.Bottom);
        root.Children.Add(footerBar);
        root.Children.Add(card);
        Content = root;

        autoLaunchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        autoLaunchTimer.Tick += (_, _) =>
        {
            autoLaunchTimer.Stop();
            if (!succeeded || shouldRelaunch) return;
            shouldRelaunch = true;
            this.onRelaunch?.Invoke();
            Close();
        };

        timer.Tick += (_, _) =>
        {
            if (finished) return;
            subtitleText.Text = $"请勿关闭电源，完成后将自动启动新版 · 已用时 {JobDisplay.Duration(stopwatch.Elapsed)}";
        };
        timer.Start();

        Closing += (_, e) =>
        {
            if (!finished) e.Cancel = true;
            else
            {
                timer.Stop();
                autoLaunchTimer?.Stop();
            }
        };

        RenderSteps(0, failed: false, allDone: false);
        stageCaption.Text = currentDetail;
        metricsText.Text = "0%";
    }

    static int StageToIndex(string stage) => stage switch
    {
        "exit" => 0,
        "check" or "signature" => 1,
        "download" => 2,
        "verify" or "extract" => 3,
        "commit" or "recover" => 4,
        "done" => 5,
        _ => 0
    };

    internal static string FormatMetrics(int percent, long received, long? total)
    {
        int p = Math.Clamp(percent, 0, 100);
        if (received <= 0) return $"{p}%";
        double gotMb = received / (1024.0 * 1024.0);
        if (total is > 0)
        {
            double totMb = total.Value / (1024.0 * 1024.0);
            return $"{p}% · {gotMb:F1} / {totMb:F1} MB";
        }
        return $"{p}% · {gotMb:F1} MB";
    }

    public void Report(UpdateProgress update)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => Report(update));
            return;
        }
        if (finished) return;
        currentDetail = update.Label;
        currentStepIndex = StageToIndex(update.Stage);
        stageCaption.Text = currentDetail;
        progressBar.IsIndeterminate = update.Stage == "download" && update.TotalBytes is not > 0;
        if (!progressBar.IsIndeterminate)
            UiMotion.AnimateProgress(progressBar, update.Percent);
        metricsText.Text = FormatMetrics(update.Percent, update.BytesReceived, update.TotalBytes);
        RenderSteps(currentStepIndex, failed: false, allDone: update.Stage == "done");
    }

    public void Complete(string message, bool relaunchAuto = true)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => Complete(message, relaunchAuto));
            return;
        }
        finished = true;
        succeeded = true;
        timer.Stop();
        progressBar.Tag = null;
        progressBar.IsIndeterminate = false;
        progressBar.Foreground = SuccessFg;
        UiMotion.AnimateProgress(progressBar, 100);
        titleText.Text = "更新已完成";
        subtitleText.Text = relaunchAuto ? "即将自动启动新版本…" : "请点击下方按钮重新打开程序。";
        stageCaption.Text = message;
        stageCaption.Foreground = SuccessFg;
        metricsText.Text = "100%";
        errorBanner.Visibility = Visibility.Collapsed;
        RenderSteps(StageLabels.Length, failed: false, allDone: true);
        primaryBtn.Content = "立即启动";
        closeBtn.Content = "稍后打开";
        footerBar.Visibility = Visibility.Visible;
        if (relaunchAuto) autoLaunchTimer?.Start();
    }

    public void Fail(string message)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => Fail(message));
            return;
        }
        finished = true;
        succeeded = false;
        timer.Stop();
        progressBar.Tag = null;
        progressBar.IsIndeterminate = false;
        progressBar.Foreground = DangerBar;
        titleText.Text = "更新未完成";
        subtitleText.Text = "原程序文件已受保护，可重新打开原版本。";
        stageCaption.Text = "未能完成更新";
        stageCaption.Foreground = DangerFg;
        errorText.Text = message;
        errorBanner.Visibility = Visibility.Visible;
        RenderSteps(currentStepIndex, failed: true, allDone: false);
        primaryBtn.Content = "重新打开原版本";
        closeBtn.Content = "关闭";
        footerBar.Visibility = Visibility.Visible;
    }

    void RenderSteps(int activeIndex, bool failed, bool allDone)
    {
        stepsPanel.Children.Clear();
        for (int i = 0; i < StageLabels.Length; i++)
        {
            bool passed = allDone || i < activeIndex;
            bool running = !allDone && !failed && i == activeIndex;
            bool isFailed = !allDone && failed && i == activeIndex;

            var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
            UIElement marker;
            if (running)
            {
                var dot = new Ellipse { Width = 7, Height = 7, Fill = Carbon, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 9, 0) };
                UiMotion.StartPulse(dot);
                marker = dot;
            }
            else
            {
                marker = new TextBlock
                {
                    Text = passed ? "✓" : isFailed ? "×" : "○",
                    FontSize = passed ? 12.5 : 11.5,
                    FontWeight = FontWeights.Bold,
                    Foreground = passed ? SuccessFg : isFailed ? DangerFg : PendingDot,
                    Width = 20,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }
            DockPanel.SetDock(marker, Dock.Left);
            row.Children.Add(marker);

            row.Children.Add(new TextBlock
            {
                Text = StageLabels[i],
                FontSize = 13,
                FontWeight = running || isFailed ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = passed ? Secondary : isFailed ? DangerFg : running ? Ink : Muted,
                VerticalAlignment = VerticalAlignment.Center
            });
            stepsPanel.Children.Add(row);
        }
    }

    internal static void Verify(Window owner, Action<bool, string> require)
    {
        var win = new UpgradeWindow
        {
            Owner = owner,
            ShowInTaskbar = false,
            ShowActivated = false,
            Opacity = 0,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -16000,
            Top = -16000
        };
        win.Show();
        try
        {
            win.Report(new("download", "正在下载 v3.0.9 安装包…", 46, 16_000_000, 35_000_000));
            win.UpdateLayout();
            require(win.metricsText.Text.Contains("46%") && win.metricsText.Text.Contains("MB"), "upgrade window download metrics");
            require(win.currentStepIndex == 2 && win.footerBar.Visibility == Visibility.Collapsed, "upgrade window step 2 active");

            win.Fail("网络超时，未改动原程序。");
            win.UpdateLayout();
            require(win.finished && win.errorBanner.Visibility == Visibility.Visible && win.footerBar.Visibility == Visibility.Visible, "upgrade window error state");

            // Also verify fresh completion state
            var okWin = new UpgradeWindow
            {
                Owner = owner,
                ShowInTaskbar = false,
                ShowActivated = false,
                Opacity = 0,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -16000,
                Top = -16000
            };
            okWin.Show();
            try
            {
                okWin.Complete("已更新至 v3.0.9", relaunchAuto: false);
                okWin.UpdateLayout();
                require(okWin.finished && okWin.succeeded && okWin.progressBar.Value == 100 && okWin.metricsText.Text == "100%",
                    "upgrade window complete state");
            }
            finally { okWin.Close(); }
        }
        finally { win.Close(); }
    }
}
