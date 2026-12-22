using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NetworkManager.Core.Maintenance;

namespace NetworkManager;

internal sealed class QrShareDialog : Window
{
    readonly string token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
    readonly byte[] androidBytes;
    readonly byte[]? iosBytes;
    readonly TcpListener listener;
    readonly int port;
    readonly CancellationTokenSource stop = new();
    readonly DispatcherTimer expiryTimer;

    readonly ComboBox ipList = new() { Margin = new Thickness(0, 0, 0, 10) };
    readonly ComboBox platformList = new() { Margin = new Thickness(0, 0, 0, 12) };
    readonly Image qrImage = new() { Width = 248, Height = 248, Stretch = Stretch.Uniform };
    readonly TextBox urlBox = new() { IsReadOnly = true, FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"), FontSize = 12.5 };
    readonly TextBlock statusText = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
    readonly Button copyBtn = new() { Content = "复制链接", Margin = new Thickness(8, 0, 0, 0) };
    readonly DateTimeOffset expiresAt;
    int servedCount;

    readonly Func<bool, Task>? onFallbackExport;
    readonly bool hasLanIp;

    public QrShareDialog(Window owner, string androidYaml, string? iosConf, Func<bool, Task>? onFallbackExport = null)
    {
        this.onFallbackExport = onFallbackExport;
        Owner = owner;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Title = "局域网扫码导入";
        Width = 440;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        Background = TryBrush("AppBg", "#F5F7FB");
        FontFamily = new FontFamily("Microsoft YaHei UI");
        FontSize = 13.5;

        androidBytes = Encoding.UTF8.GetBytes(androidYaml);
        iosBytes = iosConf == null ? null : Encoding.UTF8.GetBytes(iosConf);

        listener = new TcpListener(IPAddress.Any, 0);
        listener.Start(4);
        port = ((IPEndPoint)listener.LocalEndpoint).Port;
        expiresAt = DateTimeOffset.UtcNow.AddMinutes(5);

        RenderOptions.SetBitmapScalingMode(qrImage, BitmapScalingMode.NearestNeighbor);

        var ips = DetectLanIps();
        hasLanIp = ips.Length > 0;
        if (hasLanIp)
        {
            ipList.ItemsSource = ips;
            ipList.SelectedIndex = 0;
        }

        var platforms = new List<string> { "Android（Clash Meta）" };
        if (iosBytes != null) platforms.Add("iPhone（Shadowrocket）");
        platformList.ItemsSource = platforms;
        platformList.SelectedIndex = 0;

        var body = new StackPanel { Margin = new Thickness(24) };
        body.Children.Add(new TextBlock
        {
            Text = "用手机扫码即可导入，无需 GitHub 和密码",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = TryBrush("TextPrimary", "#0F172A"),
            Margin = new Thickness(0, 0, 0, 6)
        });
        body.Children.Add(new TextBlock
        {
            Text = "请确认手机与电脑连接同一个 Wi-Fi。此链接包含节点信息，关闭窗口或 5 分钟后自动失效。",
            FontSize = 12.5,
            Foreground = TryBrush("TextMuted", "#64748B"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });

        body.Children.Add(new TextBlock { Text = "目标设备", FontSize = 12.5, Foreground = TryBrush("TextSecondary", "#475569"), Margin = new Thickness(0, 0, 0, 4) });
        body.Children.Add(platformList);

        var ipLabel = new TextBlock { Text = "本机局域网地址（有多个网卡时可切换）", FontSize = 12.5, Foreground = TryBrush("TextSecondary", "#475569"), Margin = new Thickness(0, 0, 0, 4) };
        var ipVisibility = ips.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        ipLabel.Visibility = ipVisibility;
        ipList.Visibility = ipVisibility;
        body.Children.Add(ipLabel);
        body.Children.Add(ipList);

        var qrCard = new Border
        {
            Background = Brushes.White,
            BorderBrush = TryBrush("CardBorder", "#E4EAF2"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 14),
            Child = qrImage
        };
        body.Children.Add(qrCard);

        var urlRow = new DockPanel();
        if (Application.Current?.TryFindResource("SecondaryButton") is Style sec) copyBtn.Style = sec;
        copyBtn.Padding = new Thickness(12, 6, 12, 6);
        copyBtn.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(copyBtn, Dock.Right);
        urlRow.Children.Add(copyBtn);
        urlRow.Children.Add(urlBox);
        body.Children.Add(urlRow);

        statusText.Foreground = TryBrush("AccentText", "#0F5E56");
        body.Children.Add(statusText);

        body.Children.Add(new TextBlock
        {
            Text = "手机扫完一直加载或超时？这通常是 Windows 入站防火墙拦截了临时端口，可直接点下方「导出当前平台文件」发到手机导入。",
            FontSize = 12,
            Foreground = TryBrush("TextMuted", "#64748B"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 14)
        });

        var footerRow = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        if (onFallbackExport != null)
        {
            var exportBtn = new Button { Content = "导出当前平台文件", Margin = new Thickness(0, 0, 8, 0) };
            if (Application.Current?.TryFindResource("SecondaryButton") is Style secExp) exportBtn.Style = secExp;
            exportBtn.Click += async (_, _) =>
            {
                bool isIos = platformList.SelectedIndex == 1 && iosBytes != null;
                Close();
                await onFallbackExport(isIos);
            };
            footerRow.Children.Add(exportBtn);
        }
        var closeBtn = new Button { Content = "关闭并停止分享" };
        if (Application.Current?.TryFindResource("SecondaryButton") is Style secClose) closeBtn.Style = secClose;
        closeBtn.Click += (_, _) => Close();
        footerRow.Children.Add(closeBtn);
        body.Children.Add(footerRow);

        Content = body;

        ipList.SelectionChanged += (_, _) => { if (hasLanIp) UpdateQr(); };
        platformList.SelectionChanged += (_, _) => { if (hasLanIp) UpdateQr(); };
        copyBtn.Click += (_, _) =>
        {
            if (!hasLanIp) return;
            Clipboard.SetText(urlBox.Text);
            statusText.Text = "已复制局域网链接（5 分钟内有效）。";
        };

        expiryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        expiryTimer.Tick += (_, _) =>
        {
            var left = expiresAt - DateTimeOffset.UtcNow;
            if (left <= TimeSpan.Zero)
            {
                expiryTimer.Stop();
                StopServer();
                statusText.Foreground = TryBrush("DangerText", "#B91C1C");
                statusText.Text = "分享已过期并停止服务，请关闭后重新打开。";
                return;
            }
            UpdateStatus(left);
        };

        if (hasLanIp)
        {
            expiryTimer.Start();
            UpdateQr();
            _ = ServeAsync();
        }
        else
        {
            qrCard.Visibility = Visibility.Collapsed;
            urlRow.Visibility = Visibility.Collapsed;
            ipLabel.Visibility = Visibility.Collapsed;
            ipList.Visibility = Visibility.Collapsed;
            statusText.Foreground = TryBrush("DangerText", "#B91C1C");
            statusText.Text = "未检测到可用局域网 IP（Wi-Fi 或有线网段），无法生成局域网扫码链接。请确认联网或直接点击下方「导出当前平台文件」发到手机导入。";
            StopServer();
        }
        Closed += (_, _) => { expiryTimer.Stop(); StopServer(); };
    }

    static Brush TryBrush(string key, string fallback)
        => Application.Current?.TryFindResource(key) as Brush ?? (Brush)new BrushConverter().ConvertFromString(fallback)!;

    string CurrentUrl()
    {
        string ip = ipList.SelectedItem as string ?? "127.0.0.1";
        bool isIos = platformList.SelectedIndex == 1 && iosBytes != null;
        string file = isIos ? GistLink.Ios : GistLink.Android;
        return $"http://{ip}:{port}/{token}/{file}";
    }

    void UpdateQr()
    {
        string url = CurrentUrl();
        urlBox.Text = url;
        qrImage.Source = RenderQrBitmap(url);
        UpdateStatus(expiresAt - DateTimeOffset.UtcNow);
    }

    void UpdateStatus(TimeSpan left)
    {
        if (left < TimeSpan.Zero) left = TimeSpan.Zero;
        string tail = servedCount > 0 ? $" · 已响应 {servedCount} 次下载" : " · 等待手机扫码…";
        statusText.Text = $"剩余 {Math.Max(0, (int)left.TotalMinutes):D2}:{Math.Max(0, left.Seconds):D2}{tail}";
    }

    static BitmapSource RenderQrBitmap(string url)
    {
        bool[,] modules = QrCode.Encode(url);
        int count = modules.GetLength(0);
        const int quiet = 4;
        const int scale = 6;
        int dim = (count + quiet * 2) * scale;
        int stride = dim * 4;
        var pixels = new byte[stride * dim];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 255;
            pixels[i + 1] = 255;
            pixels[i + 2] = 255;
            pixels[i + 3] = 255;
        }
        for (int y = 0; y < count; y++)
        {
            for (int x = 0; x < count; x++)
            {
                if (!modules[y, x]) continue;
                int py0 = (y + quiet) * scale;
                int px0 = (x + quiet) * scale;
                for (int dy = 0; dy < scale; dy++)
                {
                    int row = (py0 + dy) * stride;
                    for (int dx = 0; dx < scale; dx++)
                    {
                        int idx = row + (px0 + dx) * 4;
                        pixels[idx] = 0x0F;     // B
                        pixels[idx + 1] = 0x17; // G
                        pixels[idx + 2] = 0x2A; // R
                        pixels[idx + 3] = 255;
                    }
                }
            }
        }
        var bmp = BitmapSource.Create(dim, dim, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        bmp.Freeze();
        return bmp;
    }

    static string[] DetectLanIps()
    {
        var preferred = new List<string>();
        var fallback = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var props = nic.GetIPProperties();
                bool hasGateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(g.Address));
                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var b = ua.Address.GetAddressBytes();
                    bool privateIp = b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168);
                    if (!privateIp) continue;
                    if (hasGateway) preferred.Add(ua.Address.ToString());
                    else fallback.Add(ua.Address.ToString());
                }
            }
        }
        catch { }
        return preferred.Concat(fallback).Distinct().ToArray();
    }

    async Task ServeAsync()
    {
        string androidPath = $"/{token}/{GistLink.Android}";
        string iosPath = $"/{token}/{GistLink.Ios}";
        while (!stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(stop.Token); }
            catch { break; }
            _ = HandleClientAsync(client, androidPath, iosPath);
        }
    }

    async Task HandleClientAsync(TcpClient client, string androidPath, string iosPath)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 10000;
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
                string? requestLine = await reader.ReadLineAsync(stop.Token);
                if (string.IsNullOrEmpty(requestLine)) return;
                // Drain headers
                string? line;
                int headerLines = 0;
                while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync(stop.Token)) && headerLines++ < 64) { }

                var parts = requestLine.Split(' ');
                if (parts.Length < 2 || parts[0] != "GET")
                {
                    await WriteResponseAsync(stream, "405 Method Not Allowed", "text/plain", []);
                    return;
                }
                string path = parts[1].Split('?')[0];
                byte[]? payload = null;
                string contentType = "text/plain; charset=utf-8";
                if (path == androidPath) { payload = androidBytes; contentType = "text/yaml; charset=utf-8"; }
                else if (path == iosPath && iosBytes != null) { payload = iosBytes; contentType = "text/plain; charset=utf-8"; }

                if (payload == null)
                {
                    await WriteResponseAsync(stream, "404 Not Found", "text/plain", []);
                    return;
                }
                await WriteResponseAsync(stream, "200 OK", contentType, payload);
                Interlocked.Increment(ref servedCount);
                _ = Dispatcher.BeginInvoke(() => UpdateStatus(expiresAt - DateTimeOffset.UtcNow));
            }
            catch { }
        }
    }

    static async Task WriteResponseAsync(NetworkStream stream, string status, string contentType, byte[] body)
    {
        string header = $"HTTP/1.1 {status}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
        byte[] headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes);
        if (body.Length > 0) await stream.WriteAsync(body);
        await stream.FlushAsync();
    }

    void StopServer()
    {
        try { stop.Cancel(); } catch { }
        try { listener.Stop(); } catch { }
        stop.Dispose();
    }
}
