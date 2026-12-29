using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using NetworkManager.Core.Integration;
using NetworkManager.Core.Maintenance;

namespace NetworkManager;

internal sealed partial class LiveWorkspace
{
    UIElement BuildDevicesPage()
    {
        var stack = new StackPanel();

        // Top 2-column row: Mobile QR/File Export & Share Bundle
        var topGrid = new Grid { Margin = new Thickness(0, 0, 0, 16) };
        topGrid.ColumnDefinitions.Add(new ColumnDefinition());
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        topGrid.ColumnDefinitions.Add(new ColumnDefinition());

        var mobileCard = new StackPanel();
        mobileCard.Children.Add(TitleText("手机扫码或文件导入"));
        syncNotice.Text = "正在准备多设备同步状态…";
        syncNotice.FontSize = 13;
        syncNotice.Foreground = BrushOf("TextMuted", "#73726B");
        syncNotice.TextWrapping = TextWrapping.Wrap;
        syncNotice.Margin = new Thickness(0, 5, 0, 12);
        mobileCard.Children.Add(syncNotice);

        var mBtns = new WrapPanel();
        qrShareBtn.Margin = new Thickness(0, 0, 8, 6);
        exportAndroidBtn.Margin = new Thickness(0, 0, 8, 6);
        exportIosBtn.Margin = new Thickness(0, 0, 0, 6);
        mBtns.Children.Add(qrShareBtn);
        mBtns.Children.Add(exportAndroidBtn);
        mBtns.Children.Add(exportIosBtn);
        mobileCard.Children.Add(mBtns);
        var mobileBorder = Card(mobileCard, "Card", 0);
        SetColumn(mobileBorder, 0);
        topGrid.Children.Add(mobileBorder);

        var bundleCard = new StackPanel();
        bundleCard.Children.Add(TitleText("打包分享给其他电脑（.nmcfg）"));
        bundleCard.Children.Add(MutedText("一键打包当前节点、出口地区和全部「临时直连」分组，不需要 GitHub 也不需要设密码。", new Thickness(0, 5, 0, 12)));
        var bBtns = new WrapPanel();
        exportBundleBtn.Margin = new Thickness(0, 0, 8, 6);
        var goImportBtn = new Button { Content = "去导入配置包", Margin = new Thickness(0, 0, 0, 6) };
        ApplyStyle(goImportBtn, "SecondaryButton");
        goImportBtn.Click += (_, _) =>
        {
            setupExpandedByUser = true;
            ApplySetupCardState(hasPlan);
            nav.SelectedIndex = 0;
            ImportLocalBundle();
        };
        bBtns.Children.Add(exportBundleBtn);
        bBtns.Children.Add(goImportBtn);
        bundleCard.Children.Add(bBtns);
        bundleNotice.Foreground = BrushOf("TextMuted", "#73726B");
        bundleCard.Children.Add(bundleNotice);
        var bundleBorder = Card(bundleCard, "Card", 0);
        SetColumn(bundleBorder, 2);
        topGrid.Children.Add(bundleBorder);
        stack.Children.Add(topGrid);

        // Card 3: One-Step Passwordless Gist Sync
        var gistCard = new StackPanel();
        gistCard.Children.Add(TitleText("云端自动同步（GitHub Gist）"));
        gistCard.Children.Add(MutedText("用于让手机远程订阅链接自动保持最新。留空将自动新建私有 Gist；粘贴已有链接则直接绑定更新。", new Thickness(0, 4, 0, 12)));

        var urlRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        findGistBtn.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(findGistBtn, Dock.Right);
        findGistBtn.Margin = new Thickness(8, 0, 0, 0);
        findGistBtn.Padding = new Thickness(12, 6, 12, 6);
        urlRow.Children.Add(findGistBtn);
        gistUrlBox.Tag = "粘贴已有 Gist 链接，或留空自动新建";
        AutomationProperties.SetName(gistUrlBox, "Gist 地址（留空新建）");
        urlRow.Children.Add(gistUrlBox);
        gistCard.Children.Add(urlRow);
        AutomationProperties.SetName(foundGists, "已找到的 Gist 列表");
        gistCard.Children.Add(foundGists);

        ApplyStyle(syncPlainDirect, "ToggleSwitch");
        ApplyStyle(syncAutoRules, "ToggleSwitch");
        syncPlainDirect.Margin = new Thickness(0, 10, 0, 8);
        syncAutoRules.Margin = new Thickness(0, 0, 0, 14);
        gistCard.Children.Add(syncPlainDirect);
        gistCard.Children.Add(syncAutoRules);

        syncPublishBtn.HorizontalAlignment = HorizontalAlignment.Left;
        gistCard.Children.Add(syncPublishBtn);
        gistNotice.Foreground = BrushOf("TextMuted", "#73726B");
        gistCard.Children.Add(gistNotice);
        gistCard.Children.Add(syncLinksRow);

        var authBox = new StackPanel();
        authHint.FontSize = 12.5;
        authHint.Foreground = BrushOf("TextMuted", "#73726B");
        authHint.TextWrapping = TextWrapping.Wrap;
        authHint.Margin = new Thickness(0, 0, 0, 8);
        authBox.Children.Add(authHint);
        var tokRow = new DockPanel();
        clearTokenBtn.VerticalAlignment = VerticalAlignment.Center;
        saveTokenBtn.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(clearTokenBtn, Dock.Right);
        DockPanel.SetDock(saveTokenBtn, Dock.Right);
        clearTokenBtn.Margin = new Thickness(8, 0, 0, 0);
        saveTokenBtn.Margin = new Thickness(8, 0, 0, 0);
        clearTokenBtn.Padding = new Thickness(12, 6, 12, 6);
        saveTokenBtn.Padding = new Thickness(12, 6, 12, 6);
        tokRow.Children.Add(clearTokenBtn);
        tokRow.Children.Add(saveTokenBtn);
        AutomationProperties.SetName(tokenBox, "GitHub Token");
        tokRow.Children.Add(tokenBox);
        authBox.Children.Add(tokRow);
        gistCard.Children.Add(new Expander
        {
            Header = "使用 GitHub Token 登录（可选，仅需 gist 权限）",
            Content = authBox,
            Margin = new Thickness(0, 14, 0, 0),
            IsExpanded = false
        });
        stack.Children.Add(Card(gistCard));

        qrShareBtn.Click += async (_, _) => await OpenQrShareAsync();
        exportAndroidBtn.Click += async (_, _) => await ExportMobileFileAsync(GistLink.Android);
        exportIosBtn.Click += async (_, _) => await ExportMobileFileAsync(GistLink.Ios);
        exportBundleBtn.Click += async (_, _) => await ExportShareBundleAsync();
        findGistBtn.Click += async (_, _) => await FindGistsAsync();
        foundGists.SelectionChanged += (_, _) => { if (foundGists.SelectedItem is string page) gistUrlBox.Text = page; };
        gistUrlBox.TextChanged += (_, _) =>
        {
            syncPublishBtn.Content = gistUrlBox.Text.Trim().Length == 0 ? "一键创建并同步" : "一键更新并绑定";
            syncPlainDirect.IsChecked = false;
        };
        syncPublishBtn.Click += async (_, _) => await PublishGistOneStepAsync();
        syncAutoRules.Click += async (_, _) => await ToggleAutoSyncAsync();
        saveTokenBtn.Click += (_, _) => SaveGithubToken();
        clearTokenBtn.Click += (_, _) => ClearGithubToken();
        return stack;
    }

    static string NewRandomAlias() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));

    static string FormatIosManualWarning(string[] manual)
        => $"iPhone 配置有 {manual.Length} 项需要手动核对：{string.Join("、", manual.Take(3))}{(manual.Length > 3 ? " 等。" : "。")}";

    void SetSyncButtons(bool enabled)
    {
        enabled &= syncLoaded && !busy && !syncLoading && activeOps == 0;
        gistUrlBox.IsEnabled = foundGists.IsEnabled = syncPlainDirect.IsEnabled = syncAutoRules.IsEnabled = enabled;
        qrShareBtn.IsEnabled = enabled;
        exportAndroidBtn.IsEnabled = enabled;
        exportIosBtn.IsEnabled = enabled && syncSource?.Geo != null;
        exportBundleBtn.IsEnabled = enabled;
        findGistBtn.IsEnabled = enabled;
        syncPublishBtn.IsEnabled = enabled;
    }

    void ApplyAuthHint(bool hasToken, bool hasGh)
    {
        authHint.Text = hasToken
            ? "当前已保存 GitHub Token（已在本机加密存储），上传 Gist 时优先使用。"
            : hasGh
                ? "检测到本机已安装 GitHub CLI（gh），可直接同步；也可在此填入 Token 替代。"
                : "未检测到 GitHub CLI，可在此粘贴一个勾选了 gist 权限的 GitHub Token 来启用云端同步。";
    }

    async Task RefreshAuthHintAsync()
    {
        if (fixture) return;
        try
        {
            var (hasToken, hasGh) = await Task.Run(() => (new TokenVault(data.Root).Exists, WindowsHost.HasGhCli()));
            ApplyAuthHint(hasToken, hasGh);
        }
        catch { }
    }

    bool syncLoading;
    void ApplySyncDestination(DeviceSource? source, NetworkManager.Core.Maintenance.Binding? binding)
    {
        var next = SyncDestination.Load(syncSource, syncBinding, source, binding, gistUrlBox.Text,
            syncAutoRules.IsChecked == true, syncPlainDirect.IsChecked == true);
        syncSource = source;
        syncBinding = binding;
        syncLoaded = source != null;
        if (next.Reset)
        {
            foundGists.ItemsSource = null;
            foundGists.Visibility = Visibility.Collapsed;
            gistUrlBox.Text = next.Address;
        }
        syncAutoRules.IsChecked = next.Auto;
        syncPlainDirect.IsChecked = next.Plain;
        syncLinksRow.Children.Clear();
        if (binding != null) RenderSyncLinks(new GistLink(binding.Page), binding.Platforms);
    }

    async Task RefreshSyncAsync()
    {
        if (fixture && syncClient == null) return;
        int gen = ++syncGen;
        syncLoading = true;
        SetSyncButtons(false);
        syncLinksRow.Children.Clear();
        bundleNotice.Text = gistNotice.Text = "";
        foundGists.Visibility = Visibility.Collapsed;
        try
        {
            var value = await Task.Run(() =>
            {
                var client = syncClient ?? WindowsHost.Devices();
                var preview = client.Preview();
                var binding = preview.Active ? client.Get(preview.Scope) : null;
                if (binding != null) _ = new GistLink(binding.Page);
                return (client, preview, binding, global: Sync.IsEnabled(data.Root));
            });
            if (gen != syncGen) return;
            syncClient = value.client;
            ApplySyncDestination(value.preview.Active ? value.preview : null, value.binding);
            syncNotice.Foreground = BrushOf("TextMuted", "#73726B");
            if (!value.preview.Active)
            {
                syncNotice.Text = "完成「一键配置」后即可导出手机配置、配置包和同步 Gist。";
                return;
            }
            syncNotice.Foreground = BrushOf("AccentText", "#18181B");
            syncNotice.Text = value.preview.Geo != null
                ? "当前配置已就绪，可扫码导入手机、导出免密码配置包，或一步同步到 GitHub Gist。"
                : "当前配置已就绪（缺少地理数据，仅支持 Android 导出与扫码）。";
            if (value.binding?.Auto == true && !value.global)
            {
                gistNotice.Foreground = BrushOf("WarningText", "#8A5A00");
                gistNotice.Text = "全局自动同步已关闭，规则更新后暂不会自动同步手机订阅。";
            }
        }
        catch
        {
            if (gen != syncGen) return;
            ApplySyncDestination(null, null);
            syncNotice.Foreground = BrushOf("WarningText", "#8A5A00");
            syncNotice.Text = "无法确认当前配置或绑定，已清空同步目标。请检查配置和恢复记录后刷新。";
        }
        finally
        {
            if (gen == syncGen)
            {
                syncLoading = false;
                SetSyncButtons(syncSource != null);
                _ = RefreshAuthHintAsync();
            }
        }
    }

    void RenderSyncLinks(GistLink link, string[] platforms)
    {
        syncLinksRow.Children.Clear();
        void AddCopy(string label, string value)
        {
            var btn = new Button { Content = label, Margin = new Thickness(0, 0, 8, 6), Padding = new Thickness(12, 6, 12, 6) };
            ApplyStyle(btn, "SecondaryButton");
            btn.Click += (_, _) =>
            {
                if (UiClipboard.TrySetText(value))
                {
                    gistNotice.Foreground = BrushOf("AccentText", "#18181B");
                    gistNotice.Text = "已复制：" + label + "。";
                }
                else
                {
                    gistNotice.Foreground = BrushOf("WarningText", "#8A5A00");
                    gistNotice.Text = "剪贴板正被其他程序占用，请稍后重试。";
                }
            };
            syncLinksRow.Children.Add(btn);
        }
        foreach (var file in platforms)
            AddCopy(file == GistLink.Android ? "复制 Android 订阅链接" : "复制 iPhone 订阅链接", link.Raw(file).AbsoluteUri);
        AddCopy("复制 Windows 分享链接", link.Page);
        var unbind = new Button { Content = "解除绑定", Margin = new Thickness(0, 0, 0, 6), Padding = new Thickness(12, 6, 12, 6) };
        ApplyStyle(unbind, "DangerOutlineButton");
        unbind.Click += async (_, _) =>
        {
            if (busy || activeOps > 0 || syncClient == null || syncSource == null || syncBinding == null) return;
            if (!ConfirmDialog("解除本机与该 Gist 的绑定？远端文件不会删除。")) return;
            unbind.IsEnabled = false;
            BeginOp();
            try
            {
                await Task.Run(() => syncClient.Manage(syncSource, syncBinding, null));
                gistUrlBox.Clear();
                await RefreshSyncAsync();
            }
            catch { gistNotice.Foreground = BrushOf("DangerText", "#B42318"); gistNotice.Text = "解除绑定失败，请刷新后重试。"; }
            finally
            {
                unbind.IsEnabled = !busy;
                EndOp();
            }
        };
        syncLinksRow.Children.Add(unbind);
    }

    async Task OpenQrShareAsync()
    {
        if (fixture || busy || activeOps > 0 || syncSource == null) return;
        var preview = syncSource;
        string androidYaml;
        string? iosConf = null;
        string? iosWarning = null;
        SetSyncButtons(false);
        BeginOp();
        bool opEnded = false;
        try
        {
            androidYaml = await Task.Run(() => Mobile.Export(preview.Input));
            if (preview.Geo != null)
            {
                string iosAlias = syncBinding?.Alias ?? NewRandomAlias();
                try
                {
                    var built = await Task.Run(() => Iphone.Build(Mobile.Profile(preview.Input), preview.Geo, iosAlias));
                    iosConf = built.Text;
                    if (built.Manual.Length > 0)
                    {
                        iosWarning = FormatIosManualWarning(built.Manual);
                        syncNotice.Foreground = BrushOf("WarningText", "#8A5A00");
                        syncNotice.Text = iosWarning;
                    }
                }
                catch (InvalidDataException) { iosConf = null; }
            }
            EndOp();
            opEnded = true;
            SetSyncButtons(!busy && syncSource != null);
            new QrShareDialog(
                owner,
                androidYaml,
                iosConf,
                isIos => ExportMobileFileAsync(isIos ? GistLink.Ios : GistLink.Android),
                iosWarning: iosWarning).ShowDialog();
        }
        catch { syncNotice.Foreground = BrushOf("DangerText", "#B42318"); syncNotice.Text = "无法生成二维码，请刷新当前配置后重试。"; }
        finally
        {
            if (!opEnded)
            {
                EndOp();
                SetSyncButtons(!busy && syncSource != null);
            }
        }
    }

    async Task ExportMobileFileAsync(string file)
    {
        if (fixture || busy || activeOps > 0 || syncClient == null || syncSource == null) return;
        SetSyncButtons(false);
        BeginOp();
        try
        {
            var id = await Task.Run(() => syncClient.Export(syncSource, [file]));
            string text = await Task.Run(() => syncClient.Read(id, file));
            var dlg = new Microsoft.Win32.SaveFileDialog { FileName = file, OverwritePrompt = true };
            if (dlg.ShowDialog(owner) == true)
            {
                await File.WriteAllTextAsync(dlg.FileName, text);
                syncNotice.Foreground = BrushOf("AccentText", "#18181B");
                syncNotice.Text = file == GistLink.Android ? "已导出 Android YAML（用 Clash Meta 导入）。" : "已导出 iPhone CONF（用 Shadowrocket 导入）。";
            }
        }
        catch { syncNotice.Foreground = BrushOf("DangerText", "#B42318"); syncNotice.Text = file == GistLink.Ios ? "当前配置不支持导出到 iPhone（请检查地理数据与前置组兼容性）。" : "导出失败，请刷新后重试。"; }
        finally
        {
            EndOp();
            SetSyncButtons(!busy && syncSource != null);
        }
    }

    async Task ExportShareBundleAsync()
    {
        if (fixture || busy || activeOps > 0 || syncSource == null) return;
        if (!ConfirmDialog("导出的 .nmcfg 配置包未加密，包含明文代理节点凭据及全部临时直连分组。请妥善保管，勿上传至公开渠道。\n确认继续导出？"))
            return;
        SetSyncButtons(false);
        BeginOp();
        try
        {
            var groups = await Task.Run(() => bypass.Load().Groups);
            string json = await Task.Run(() => ShareBundle.Export(syncSource.Input, groups));
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                FileName = "network-share.nmcfg",
                Filter = "网络配置包|*.nmcfg|JSON 文件|*.json",
                OverwritePrompt = true
            };
            if (dlg.ShowDialog(owner) == true)
            {
                await File.WriteAllTextAsync(dlg.FileName, json);
                bundleNotice.Foreground = BrushOf("WarningText", "#8A5A00");
                bundleNotice.Text = $"已导出完整配置包（含 {groups.Length} 个临时直连分组；未加密且包含明文节点凭据，请勿公开分享）。";
            }
        }
        catch { bundleNotice.Foreground = BrushOf("DangerText", "#B42318"); bundleNotice.Text = "导出配置包失败，请检查当前配置和直连分组格式。"; }
        finally
        {
            EndOp();
            SetSyncButtons(!busy && syncSource != null);
        }
    }

    async Task FindGistsAsync()
    {
        if (fixture || busy || activeOps > 0 || syncClient == null) return;
        SetSyncButtons(false);
        BeginOp();
        gistNotice.Foreground = BrushOf("TextMuted", "#73726B");
        gistNotice.Text = "正在查找你账号下的 Secret Gist…";
        try
        {
            var found = await syncClient.Find(default);
            foundGists.ItemsSource = found.Select(x => x.Page).ToArray();
            foundGists.Visibility = found.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            gistNotice.Text = found.Length > 0 ? $"找到 {found.Length} 个 Gist，请选择后点「一键更新并绑定」。" : "未找到包含移动配置的 Gist，留空地址可直接新建。";
        }
        catch { gistNotice.Foreground = BrushOf("DangerText", "#B42318"); gistNotice.Text = "查找失败，请确认已登录 GitHub CLI 或已在下方填入有效的 GitHub Token。"; }
        finally
        {
            EndOp();
            SetSyncButtons(!busy && syncSource != null);
        }
    }

    async Task PublishGistOneStepAsync()
    {
        if (fixture || busy || activeOps > 0 || syncClient == null || syncSource == null) return;
        SetSyncButtons(false);
        BeginOp();
        gistNotice.Foreground = BrushOf("TextMuted", "#73726B");
        gistNotice.Text = "正在准备上传清单…";
        try
        {
            string rawUrl = gistUrlBox.Text.Trim();
            GistLink? link = rawUrl.Length == 0 ? null : GistLink.Manual(rawUrl);
            var preview = syncSource;
            int generation = syncGen;
            string bindingRevision = Sync.BindingRevision(syncBinding);
            bool auto = syncAutoRules.IsChecked == true;
            bool includePlainDirect = syncPlainDirect.IsChecked == true;
            bool Unchanged() => generation == syncGen && ReferenceEquals(syncSource, preview) &&
                gistUrlBox.Text.Trim() == rawUrl && syncAutoRules.IsChecked == auto &&
                syncPlainDirect.IsChecked == includePlainDirect && Sync.BindingRevision(syncBinding) == bindingRevision;
            var files = new List<string> { GistLink.Android };
            string? iosWarning = null;
            if (preview.Geo != null)
            {
                string iosAlias = syncBinding?.Alias ?? NewRandomAlias();
                try
                {
                    var built = await Task.Run(() => Iphone.Build(Mobile.Profile(preview.Input), preview.Geo, iosAlias));
                    files.Add(GistLink.Ios);
                    if (built.Manual.Length > 0)
                        iosWarning = FormatIosManualWarning(built.Manual);
                }
                catch (InvalidDataException) { }
            }

            var groups = includePlainDirect ? await Task.Run(() => bypass.Load().Groups) : null;
            bool hasEncryptedPrivate = false;
            if (link != null && includePlainDirect)
            {
                try
                {
                    var existing = await new Downloads(HostProtocol.Live ? WindowsHost.ReadMixedPort() : null)
                        .TryGist(link, GistLink.Private);
                    hasEncryptedPrivate = existing != null;
                }
                catch { hasEncryptedPrivate = false; }
            }

            var fileLines = files.Select(f => "• " + f).ToList();
            if (includePlainDirect) fileLines.Add($"• {GistLink.Direct}（明文临时直连分组）");
            if (!Unchanged()) throw new InvalidDataException("同步目标已变化，请重新确认。");
            string warnMsg = SyncDestination.Summary(preview, link, auto) +
                $"\n上传文件：\n{string.Join("\n", fileLines)}\n\n" +
                "安全提示：Secret Gist 链接本身无身份验证，任何拿到链接的人都可读取其中的明文代理凭据" +
                (includePlainDirect ? "以及明文临时直连分组" : "") + "。";
            if (hasEncryptedPrivate)
                warnMsg += $"\n\n警告：检测到该已有 Gist 含有加密文件 {GistLink.Private}。继续上传将额外加入明文文件 {GistLink.Direct}，可能暴露你的直连规则内容。";
            if (iosWarning != null)
                warnMsg += $"\n\n{iosWarning}";
            warnMsg += "\n\n确认继续同步？";

            if (!ConfirmDialog(warnMsg))
            {
                gistNotice.Foreground = BrushOf("TextMuted", "#73726B");
                gistNotice.Text = "已取消同步。";
                return;
            }

            gistNotice.Text = "正在同步到 GitHub Gist…";
            PrivateUpload? upload = groups == null ? null : await Task.Run(() => new PrivateUpload(groups, () => bypass.Load().Groups));
            if (!Unchanged()) throw new InvalidDataException("配置或绑定已变化，请刷新后重新确认。");
            var result = await Task.Run(() => syncClient.Publish(preview, files.ToArray(), link, true, upload,
                autoSync: auto, expectedBindingRevision: bindingRevision));
            syncBinding = result;
            syncPlainDirect.IsChecked = false;
            gistUrlBox.Text = result.Page;
            RenderSyncLinks(new GistLink(result.Page), result.Platforms);

            string globalNote = "";
            if (auto && !await Task.Run(() => Sync.IsEnabled(data.Root)))
            {
                try
                {
                    await Task.Run(() => Sync.SetEnabled(data.Root, true));
                    try { await RefreshManualAsync(); } catch { }
                    globalNote = "（已同步开启全局自动同步）";
                }
                catch { globalNote = "（注意：全局自动同步未能自动开启，请在「网络与规则」检查）"; }
            }

            string summary = (link == null ? "已创建并绑定新 Gist" : "已更新并绑定原 Gist") +
                (upload != null ? "（含明文直连分组）" : "") +
                (auto ? "，且已开启规则更新后自动同步" + globalNote : "") + "。";
            if (iosWarning != null)
            {
                gistNotice.Foreground = BrushOf("WarningText", "#8A5A00");
                gistNotice.Text = summary + "\n" + iosWarning;
                syncNotice.Foreground = BrushOf("WarningText", "#8A5A00");
                syncNotice.Text = iosWarning;
            }
            else
            {
                gistNotice.Foreground = BrushOf("AccentText", "#18181B");
                gistNotice.Text = summary;
            }
        }
        catch (InvalidDataException ex) { gistNotice.Foreground = BrushOf("DangerText", "#B42318"); gistNotice.Text = string.IsNullOrWhiteSpace(ex.Message) ? "同步失败：请检查 Gist 链接格式及 GitHub 认证。" : "同步失败：" + ex.Message; }
        catch { gistNotice.Foreground = BrushOf("DangerText", "#B42318"); gistNotice.Text = "同步失败，请确认网络可用且 GitHub CLI / Token 具有 gist 权限。"; }
        finally
        {
            EndOp();
            SetSyncButtons(!busy && syncSource != null);
        }
    }

    async Task ToggleAutoSyncAsync()
    {
        if (fixture || busy || activeOps > 0 || syncBinding == null || syncClient == null || syncSource == null) return;
        if (gistUrlBox.Text.Trim() != syncBinding.Page) return; // A new destination is confirmed at publish.
        bool nextAuto = syncAutoRules.IsChecked == true;
        syncAutoRules.IsEnabled = false;
        BeginOp();
        try
        {
            var preview = syncSource;
            var binding = syncBinding;
            await Task.Run(() => syncClient.Manage(preview, binding, nextAuto));
            syncBinding = await Task.Run(() => syncClient.Get(preview.Scope));

            string extra = "";
            if (nextAuto && !await Task.Run(() => Sync.IsEnabled(data.Root)))
            {
                try
                {
                    await Task.Run(() => Sync.SetEnabled(data.Root, true));
                    try { await RefreshManualAsync(); } catch { }
                    extra = "（已同步开启「网络与规则」中的全局自动同步）";
                }
                catch
                {
                    gistNotice.Foreground = BrushOf("WarningText", "#8A5A00");
                    gistNotice.Text = "已开启当前 Gist 自动同步，但无法自动开启全局自动同步，请在「网络与规则」中确认是否有未完成操作。";
                    return;
                }
            }

            gistNotice.Foreground = BrushOf("AccentText", "#18181B");
            gistNotice.Text = nextAuto
                ? "已开启：规则更新后自动同步手机订阅。" + extra
                : "已关闭：规则更新后不再自动同步手机订阅。";
        }
        catch
        {
            syncAutoRules.IsChecked = !nextAuto;
            gistNotice.Foreground = BrushOf("DangerText", "#B42318");
            gistNotice.Text = "无法更新自动同步开关，请刷新当前状态后重试。";
        }
        finally
        {
            EndOp();
            syncAutoRules.IsEnabled = !busy;
        }
    }

    void SaveGithubToken()
    {
        if (fixture) return;
        string tok = tokenBox.Password;
        tokenBox.Clear();
        try
        {
            new TokenVault(data.Root).Remember(tok);
            _ = RefreshAuthHintAsync();
            gistNotice.Foreground = BrushOf("AccentText", "#18181B");
            gistNotice.Text = "已加密保存 GitHub Token 到本机。";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            gistNotice.Foreground = BrushOf("DangerText", "#B42318");
            gistNotice.Text = CredentialError(ex);
        }
    }

    static string CredentialError(Exception error) => error switch
    {
        CryptographicException or PlatformNotSupportedException => "Windows 用户加密不可用，未保存凭据。请检查当前用户的加密环境。",
        InvalidDataException { Message: "Token 格式无效" } => "Token 格式无效，请粘贴完整的 GitHub Personal Access Token。",
        IOException or UnauthorizedAccessException => "无法写入本机凭据文件，请检查目录权限、空间和文件占用。",
        _ => "无法保存本机凭据，请检查本地存储和用户权限。"
    };

    void ClearGithubToken()
    {
        if (fixture) return;
        tokenBox.Clear();
        try { new TokenVault(data.Root).Forget(); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            gistNotice.Foreground = BrushOf("DangerText", "#B42318");
            gistNotice.Text = "无法清除本机凭据文件，请检查目录权限和文件占用。";
            return;
        }
        _ = RefreshAuthHintAsync();
        gistNotice.Foreground = BrushOf("TextMuted", "#73726B");
        gistNotice.Text = "已清除本机保存的 GitHub Token。";
    }
}
