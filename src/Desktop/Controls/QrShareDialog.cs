using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NetworkManager.Core.Maintenance;

namespace NetworkManager;

internal sealed class QrShareDialog : Window
{
    const int MaxHeaderBytes = 4096;
    const int MaxConcurrentClients = 4;
    static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);
    static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(10);

    static readonly string[] VirtualKeywords =
    [
        "vEthernet", "Hyper-V", "WSL", "VMware", "VirtualBox",
        "Docker", "Wintun", "Meta", "TAP", "WireGuard", "ZeroTier", "Tailscale"
    ];

    static readonly string[] LocalOnlyVirtualKeywords =
    [
        "WSL", "Wintun", "Meta", "TAP", "WireGuard", "ZeroTier", "Tailscale", "Docker"
    ];

    sealed class ListenerSession(TcpListener listener, CancellationTokenSource cts)
    {
        public TcpListener Listener { get; } = listener;
        public CancellationTokenSource Cts { get; } = cts;
        public CancellationToken Token => Cts.Token;
        int refs = 1; // Held by ServeAsync

        public bool TryAddRef()
        {
            while (true)
            {
                int current = Volatile.Read(ref refs);
                if (current == 0) return false;
                if (Interlocked.CompareExchange(ref refs, current + 1, current) == current) return true;
            }
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref refs) == 0)
            {
                try { Cts.Dispose(); } catch { }
            }
        }

        public void Cancel()
        {
            try { Cts.Cancel(); } catch { }
            try { Listener.Stop(); } catch { }
        }
    }

    readonly string token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    readonly byte[] androidPathBytes;
    readonly byte[] iosPathBytes;
    readonly byte[] androidBytes;
    readonly byte[]? iosBytes;
    readonly string? iosWarning;

    readonly object sessionLock = new();
    ListenerSession? activeSession;
    int port;
    readonly SemaphoreSlim clientSlots = new(MaxConcurrentClients, MaxConcurrentClients);
    readonly DispatcherTimer expiryTimer;

    readonly ComboBox ipList = new() { Margin = new Thickness(0, 0, 0, 10) };
    readonly ComboBox platformList = new() { Margin = new Thickness(0, 0, 0, 10) };
    readonly Border iosWarningBanner = new()
    {
        CornerRadius = new CornerRadius(8),
        BorderThickness = new Thickness(1),
        Padding = new Thickness(10, 8, 10, 8),
        Margin = new Thickness(0, 0, 0, 10),
        Visibility = Visibility.Collapsed
    };
    readonly CheckBox autoCloseBox = new()
    {
        Content = "扫码一次后自动关闭",
        IsChecked = true,
        Margin = new Thickness(0, 8, 0, 0)
    };
    readonly Image qrImage = new() { Width = 248, Height = 248, Stretch = Stretch.Uniform };
    readonly Border qrCard;
    readonly DockPanel urlRow;
    readonly TextBox urlBox = new() { IsReadOnly = true, FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"), FontSize = 12.5 };
    readonly TextBlock statusText = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
    readonly Button copyBtn = new() { Content = "复制链接", Margin = new Thickness(8, 0, 0, 0) };
    readonly DateTimeOffset expiresAt;

    int servedCount;
    int autoStopped;
    bool selectedIsIos;
    volatile bool autoCloseAfterFirst = true;
    volatile bool closed;
    bool expired;
    bool stopped;
    bool bindFailed;

    readonly bool hasLanIp;

    public QrShareDialog(
        Window owner,
        string androidYaml,
        string? iosConf,
        Func<bool, Task>? onFallbackExport = null,
        string? iosWarning = null)
    {
        this.iosWarning = string.IsNullOrWhiteSpace(iosWarning) ? null : iosWarning.Trim();
        Owner = owner;
        AppBrand.ApplyWindowChrome(this);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Title = "局域网扫码导入";
        Width = 448;
        SizeToContent = SizeToContent.Height;
        MaxHeight = Math.Max(460, SystemParameters.WorkArea.Height - 48);
        ResizeMode = ResizeMode.NoResize;
        Background = TryBrush("AppBg", "#F6F6F3");
        FontFamily = new FontFamily("Microsoft YaHei UI");
        FontSize = 13.5;

        androidBytes = Encoding.UTF8.GetBytes(androidYaml);
        iosBytes = iosConf == null ? null : Encoding.UTF8.GetBytes(iosConf);
        androidPathBytes = Encoding.UTF8.GetBytes($"/{token}/{GistLink.Android}");
        iosPathBytes = Encoding.UTF8.GetBytes($"/{token}/{GistLink.Ios}");
        expiresAt = DateTimeOffset.UtcNow.AddMinutes(5);

        RenderOptions.SetBitmapScalingMode(qrImage, BitmapScalingMode.NearestNeighbor);

        AutomationProperties.SetName(platformList, "目标设备平台");
        AutomationProperties.SetName(ipList, "本机局域网地址");
        AutomationProperties.SetName(copyBtn, "复制局域网链接");
        AutomationProperties.SetName(urlBox, "局域网订阅链接");
        AutomationProperties.SetName(autoCloseBox, "扫码一次后自动关闭");
        AutomationProperties.SetName(qrImage, "局域网导入二维码");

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
        Volatile.Write(ref selectedIsIos, IsIosSelected());

        var body = new StackPanel { Margin = new Thickness(24, 20, 24, 10) };
        body.Children.Add(new TextBlock
        {
            Text = "用手机扫码即可导入，无需 GitHub 和密码",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = TryBrush("TextPrimary", "#141413"),
            Margin = new Thickness(0, 0, 0, 6)
        });
        body.Children.Add(new TextBlock
        {
            Text = "请确认手机与电脑连接同一个 Wi-Fi。此链接关闭窗口或 5 分钟后自动失效。",
            FontSize = 12.5,
            Foreground = TryBrush("TextMuted", "#73726B"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        });

        body.Children.Add(new Border
        {
            Background = TryBrush("WarningBg", "#FCF2DE"),
            BorderBrush = TryBrush("WarningBorder", "#ECD9B3"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 12),
            Child = new TextBlock
            {
                Text = "安全提示：此链接通过局域网明文 HTTP 传输并包含节点凭据，请勿在公共或不受信任的 Wi-Fi 下使用。",
                FontSize = 12,
                Foreground = TryBrush("WarningText", "#8A5A00"),
                TextWrapping = TextWrapping.Wrap
            }
        });

        body.Children.Add(new TextBlock { Text = "目标设备", FontSize = 12.5, Foreground = TryBrush("TextSecondary", "#52524C"), Margin = new Thickness(0, 0, 0, 4) });
        body.Children.Add(platformList);

        if (this.iosWarning != null)
        {
            iosWarningBanner.Background = TryBrush("WarningBg", "#FCF2DE");
            iosWarningBanner.BorderBrush = TryBrush("WarningBorder", "#ECD9B3");
            iosWarningBanner.Child = new TextBlock
            {
                Text = this.iosWarning,
                FontSize = 12,
                Foreground = TryBrush("WarningText", "#8A5A00"),
                TextWrapping = TextWrapping.Wrap
            };
            body.Children.Add(iosWarningBanner);
            UpdateIosWarningVisibility();
        }

        var ipLabel = new TextBlock { Text = "本机局域网地址（有多个网卡时可切换）", FontSize = 12.5, Foreground = TryBrush("TextSecondary", "#52524C"), Margin = new Thickness(0, 0, 0, 4) };
        var ipVisibility = ips.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        ipLabel.Visibility = ipVisibility;
        ipList.Visibility = ipVisibility;
        body.Children.Add(ipLabel);
        body.Children.Add(ipList);

        qrCard = new Border
        {
            Background = Brushes.White,
            BorderBrush = TryBrush("CardBorder", "#E6E4DE"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 14),
            Child = qrImage
        };
        body.Children.Add(qrCard);

        urlRow = new DockPanel();
        if (Application.Current?.TryFindResource("SecondaryButton") is Style sec) copyBtn.Style = sec;
        copyBtn.Padding = new Thickness(12, 6, 12, 6);
        copyBtn.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(copyBtn, Dock.Right);
        urlRow.Children.Add(copyBtn);
        urlRow.Children.Add(urlBox);
        body.Children.Add(urlRow);

        if (Application.Current?.TryFindResource("ToggleSwitch") is Style sw) autoCloseBox.Style = sw;
        body.Children.Add(autoCloseBox);

        statusText.Foreground = TryBrush("AccentText", "#18181B");
        body.Children.Add(statusText);

        body.Children.Add(new TextBlock
        {
            Text = "手机扫完一直加载或超时？这通常是 Windows 入站防火墙拦截了临时端口，可直接点下方「导出当前平台文件」发到手机导入。",
            FontSize = 12,
            Foreground = TryBrush("TextMuted", "#73726B"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 4)
        });

        var footerRow = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        if (onFallbackExport != null)
        {
            var exportBtn = new Button { Content = "导出当前平台文件", Margin = new Thickness(0, 0, 8, 0) };
            AutomationProperties.SetName(exportBtn, "导出当前平台文件");
            if (Application.Current?.TryFindResource("SecondaryButton") is Style secExp) exportBtn.Style = secExp;
            exportBtn.Click += async (_, _) =>
            {
                bool isIos = IsIosSelected();
                Close();
                await onFallbackExport(isIos);
            };
            footerRow.Children.Add(exportBtn);
        }
        var closeBtn = new Button { Content = "关闭并停止分享" };
        AutomationProperties.SetName(closeBtn, "关闭并停止分享");
        if (Application.Current?.TryFindResource("SecondaryButton") is Style secClose) closeBtn.Style = secClose;
        closeBtn.Click += (_, _) => Close();
        footerRow.Children.Add(closeBtn);

        var footerBorder = new Border
        {
            BorderBrush = TryBrush("CardBorder", "#E6E4DE"),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(24, 12, 24, 16),
            Background = Background,
            Child = footerRow
        };
        DockPanel.SetDock(footerBorder, Dock.Bottom);

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = body
        };

        var root = new DockPanel { LastChildFill = true };
        root.Children.Add(footerBorder);
        root.Children.Add(scroll);
        Content = root;

        autoCloseBox.Checked += (_, _) => autoCloseAfterFirst = true;
        autoCloseBox.Unchecked += (_, _) => autoCloseAfterFirst = false;

        ipList.SelectionChanged += (_, _) =>
        {
            if (!hasLanIp || expired || stopped || closed) return;
            RebindAndUpdateQr();
        };
        platformList.SelectionChanged += (_, _) =>
        {
            Volatile.Write(ref selectedIsIos, IsIosSelected());
            UpdateIosWarningVisibility();
            if (!hasLanIp || expired || stopped || closed || bindFailed) return;
            UpdateQr();
        };
        copyBtn.Click += (_, _) =>
        {
            if (!hasLanIp || expired || stopped || closed || bindFailed) return;
            if (UiClipboard.TrySetText(urlBox.Text))
            {
                statusText.Foreground = TryBrush("AccentText", "#18181B");
                statusText.Text = "已复制局域网链接（5 分钟内有效）。";
            }
            else
            {
                statusText.Foreground = TryBrush("DangerText", "#B42318");
                statusText.Text = "复制失败：剪贴板正被其他程序占用，请手动选中链接复制。";
            }
        };

        expiryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        expiryTimer.Tick += (_, _) =>
        {
            if (expired || stopped || closed)
            {
                expiryTimer.Stop();
                return;
            }
            var left = expiresAt - DateTimeOffset.UtcNow;
            if (left <= TimeSpan.Zero)
            {
                expired = true;
                MarkStopped("分享已过期并停止服务，请关闭后重新打开。", isError: true);
                return;
            }
            UpdateStatus(left);
        };

        if (hasLanIp)
        {
            if (RebindAndUpdateQr()) expiryTimer.Start();
        }
        else
        {
            qrCard.Visibility = Visibility.Collapsed;
            urlRow.Visibility = Visibility.Collapsed;
            autoCloseBox.Visibility = Visibility.Collapsed;
            ipLabel.Visibility = Visibility.Collapsed;
            ipList.Visibility = Visibility.Collapsed;
            statusText.Foreground = TryBrush("DangerText", "#B42318");
            statusText.Text = "未检测到可用局域网 IP（Wi-Fi 或有线网段），无法生成局域网扫码链接。请确认联网或直接点击下方「导出当前平台文件」发到手机导入。";
        }

        Closed += (_, _) =>
        {
            closed = true;
            expiryTimer.Stop();
            StopCurrentSession();
        };
    }

    bool IsIosSelected() => platformList.SelectedIndex == 1 && iosBytes != null;

    void UpdateIosWarningVisibility()
    {
        if (iosWarning == null) return;
        iosWarningBanner.Visibility = (iosBytes == null || IsIosSelected()) ? Visibility.Visible : Visibility.Collapsed;
    }

    void MarkStopped(string message, bool isError)
    {
        stopped = true;
        expiryTimer.Stop();
        StopCurrentSession();
        copyBtn.IsEnabled = false;
        ipList.IsEnabled = false;
        platformList.IsEnabled = false;
        autoCloseBox.IsEnabled = false;
        urlBox.IsEnabled = false;
        urlBox.Text = "";
        qrImage.Source = null;
        qrImage.Opacity = 0.25;
        qrCard.Opacity = 0.45;
        statusText.Foreground = isError ? TryBrush("DangerText", "#B42318") : TryBrush("AccentText", "#18181B");
        statusText.Text = message;
    }

    bool RebindAndUpdateQr()
    {
        if (closed || expired || stopped) return false;
        if (ipList.SelectedItem is not string ipText || !IPAddress.TryParse(ipText, out var ip))
        {
            statusText.Foreground = TryBrush("DangerText", "#B42318");
            statusText.Text = "所选局域网地址无效，请重新选择网卡或导出文件。";
            return false;
        }

        StopCurrentSession();
        ListenerSession? next = null;
        try
        {
            var nextListener = new TcpListener(ip, 0);
            nextListener.Start(MaxConcurrentClients);
            var nextCts = new CancellationTokenSource();
            next = new ListenerSession(nextListener, nextCts);
            lock (sessionLock)
            {
                if (closed || expired || stopped)
                {
                    next.Cancel();
                    next.Release();
                    return false;
                }
                activeSession = next;
                port = ((IPEndPoint)nextListener.LocalEndpoint).Port;
            }
            bindFailed = false;
            if (!expired && !stopped && !closed && !expiryTimer.IsEnabled) expiryTimer.Start();
            UpdateQr();
            _ = ServeAsync(next);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or InvalidOperationException)
        {
            if (next != null)
            {
                next.Cancel();
                next.Release();
            }
            bindFailed = true;
            expiryTimer.Stop();
            qrImage.Source = null;
            urlBox.Text = "";
            copyBtn.IsEnabled = false;
            statusText.Foreground = TryBrush("DangerText", "#B42318");
            statusText.Text = $"无法在 {ipText} 启动临时分享服务，请切换其他网卡或导出文件。";
            return false;
        }
    }

    void StopCurrentSession()
    {
        ListenerSession? old;
        lock (sessionLock)
        {
            old = activeSession;
            activeSession = null;
        }
        old?.Cancel();
    }

    static Brush TryBrush(string key, string fallback)
        => Application.Current?.TryFindResource(key) as Brush ?? (Brush)new BrushConverter().ConvertFromString(fallback)!;

    string CurrentUrl()
    {
        string ip = ipList.SelectedItem as string ?? "127.0.0.1";
        string file = IsIosSelected() ? GistLink.Ios : GistLink.Android;
        return $"http://{ip}:{port}/{token}/{file}";
    }

    void UpdateQr()
    {
        if (expired || stopped || closed || bindFailed) return;
        copyBtn.IsEnabled = true;
        string url = CurrentUrl();
        urlBox.Text = url;
        qrImage.Source = RenderQrBitmap(url);
        qrImage.Opacity = 1;
        qrCard.Opacity = 1;
        UpdateStatus(expiresAt - DateTimeOffset.UtcNow);
    }

    void UpdateStatus(TimeSpan left)
    {
        if (expired || stopped || closed || bindFailed) return;
        if (left < TimeSpan.Zero) left = TimeSpan.Zero;
        statusText.Foreground = TryBrush("AccentText", "#18181B");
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

    static bool MatchesKeyword(NetworkInterface nic, string[] keywords)
    {
        foreach (string kw in keywords)
        {
            if (nic.Name.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                nic.Description.Contains(kw, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    static string[] DetectLanIps()
    {
        var physical = new List<(int Rank, string Ip)>();
        var virtualFallback = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                bool isVirtual = MatchesKeyword(nic, VirtualKeywords);
                bool isLocalOnlyVirtual = MatchesKeyword(nic, LocalOnlyVirtualKeywords);
                var props = nic.GetIPProperties();
                bool hasGateway = props.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.IsLoopback(g.Address) &&
                    !g.Address.Equals(IPAddress.Any));
                bool isWifi = nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
                bool isEthernet = nic.NetworkInterfaceType is NetworkInterfaceType.Ethernet
                    or NetworkInterfaceType.GigabitEthernet
                    or NetworkInterfaceType.FastEthernetT
                    or NetworkInterfaceType.FastEthernetFx
                    or NetworkInterfaceType.Ethernet3Megabit;

                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var b = ua.Address.GetAddressBytes();
                    bool privateIp = b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168);
                    if (!privateIp) continue;
                    string ip = ua.Address.ToString();
                    if (isVirtual)
                    {
                        if (!isLocalOnlyVirtual && hasGateway) virtualFallback.Add(ip);
                        continue;
                    }
                    int rank = (isWifi, isEthernet, hasGateway) switch
                    {
                        (true, _, true) => 0,
                        (_, true, true) => 1,
                        (false, false, true) => 2,
                        (true, _, false) or (_, true, false) => 3,
                        _ => 4
                    };
                    physical.Add((rank, ip));
                }
            }
        }
        catch { }

        if (physical.Count > 0)
            return physical.OrderBy(x => x.Rank).Select(x => x.Ip).Distinct().ToArray();
        return virtualFallback.Distinct().ToArray();
    }

    async Task ServeAsync(ListenerSession session)
    {
        try
        {
            while (!session.Token.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await session.Listener.AcceptTcpClientAsync(session.Token); }
                catch { break; }

                if (!clientSlots.Wait(0))
                {
                    try { client.Dispose(); } catch { }
                    continue;
                }

                if (!session.TryAddRef())
                {
                    clientSlots.Release();
                    try { client.Dispose(); } catch { }
                    break;
                }

                _ = HandleClientAsync(client, session);
            }
        }
        finally
        {
            session.Release();
        }
    }

    static async Task<(string? RequestLine, bool TooLarge)> ReadRequestLineAsync(NetworkStream stream, CancellationToken ct)
    {
        byte[] buffer = new byte[MaxHeaderBytes];
        int total = 0;
        while (total < MaxHeaderBytes)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total, MaxHeaderBytes - total), ct);
            if (read == 0) return (null, false);
            int searchStart = Math.Max(0, total - 3);
            total += read;
            var span = buffer.AsSpan(0, total);
            int endIdx = span[searchStart..].IndexOf("\r\n\r\n"u8);
            if (endIdx < 0) endIdx = span[searchStart..].IndexOf("\n\n"u8);
            if (endIdx >= 0)
            {
                int headerEnd = searchStart + endIdx;
                int lineEnd = span[..headerEnd].IndexOfAny((byte)'\r', (byte)'\n');
                if (lineEnd < 0) lineEnd = headerEnd;
                string line = Encoding.ASCII.GetString(span[..lineEnd]);
                return (line, false);
            }
        }
        return (null, true);
    }

    async Task HandleClientAsync(TcpClient client, ListenerSession session)
    {
        try
        {
            using (client)
            {
                client.ReceiveTimeout = (int)ReadTimeout.TotalMilliseconds;
                client.SendTimeout = (int)WriteTimeout.TotalMilliseconds;
                await using var stream = client.GetStream();

                string? requestLine;
                bool tooLarge;
                using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(session.Token))
                {
                    readCts.CancelAfter(ReadTimeout);
                    (requestLine, tooLarge) = await ReadRequestLineAsync(stream, readCts.Token);
                }

                if (tooLarge)
                {
                    await WriteResponseAsync(stream, "431 Request Header Fields Too Large", "text/plain", [], session.Token);
                    return;
                }
                if (string.IsNullOrEmpty(requestLine)) return;

                var parts = requestLine.Split(' ');
                if (parts.Length < 2 || parts[0] != "GET")
                {
                    await WriteResponseAsync(stream, "405 Method Not Allowed", "text/plain", [], session.Token);
                    return;
                }

                string path = parts[1].Split('?')[0];
                byte[] pathBytes = Encoding.UTF8.GetBytes(path);

                bool serveIos = Volatile.Read(ref selectedIsIos) && iosBytes != null;
                byte[] expectedPathBytes = serveIos ? iosPathBytes : androidPathBytes;
                bool matched = CryptographicOperations.FixedTimeEquals(pathBytes, expectedPathBytes);
                if (!matched)
                {
                    await WriteResponseAsync(stream, "404 Not Found", "text/plain", [], session.Token);
                    return;
                }

                byte[] payload = serveIos ? iosBytes! : androidBytes;
                string contentType = serveIos ? "text/plain; charset=utf-8" : "text/yaml; charset=utf-8";
                await WriteResponseAsync(stream, "200 OK", contentType, payload, session.Token);

                Interlocked.Increment(ref servedCount);
                if (autoCloseAfterFirst && Interlocked.Exchange(ref autoStopped, 1) == 0)
                {
                    StopCurrentSession();
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (!closed && !expired)
                            MarkStopped("已完成 1 次下载并自动停止分享，如需再次扫码请关闭后重新打开。", isError: false);
                    });
                }
                else
                {
                    _ = Dispatcher.BeginInvoke(() => UpdateStatus(expiresAt - DateTimeOffset.UtcNow));
                }
            }
        }
        catch { }
        finally
        {
            session.Release();
            clientSlots.Release();
        }
    }

    static async Task WriteResponseAsync(NetworkStream stream, string status, string contentType, byte[] body, CancellationToken sessionToken)
    {
        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
        writeCts.CancelAfter(WriteTimeout);
        string header = $"HTTP/1.1 {status}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
        byte[] headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, writeCts.Token);
        if (body.Length > 0) await stream.WriteAsync(body, writeCts.Token);
        await stream.FlushAsync(writeCts.Token);
    }
}
