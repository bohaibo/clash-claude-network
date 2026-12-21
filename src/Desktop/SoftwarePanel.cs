using System.IO;
using System.Windows;
using System.Windows.Automation;
using NetworkManager.Core.Integration;
using NetworkManager.Core.Maintenance;

namespace NetworkManager;

public partial class MainWindow
{
    bool checking, checkedOnce;
    async Task CheckSoftware(bool manual, Func<Task<Notice>>? read = null)
    {
        if (checking || (!manual && checkedOnce) || (read == null && (!HostProtocol.Live || smoke))) return;
        checking = true;
        RetryVersion.IsEnabled = false;
        ReleaseHint.Visibility = Visibility.Collapsed;
        ReleaseStatus.Text = "正在检查软件版本…";
        AutomationProperties.SetName(ReleaseHint, "正在检查软件版本");
        try
        {
            var value = await (read?.Invoke() ?? new Software(new Downloads(), Program.Version.Split('-')[0]).Check(default));
            bool available = value.State == "available" &&
                System.Text.RegularExpressions.Regex.IsMatch(value.Tag, @"\Av?[0-9]+\.[0-9]+\.[0-9]+\z") &&
                value.Url == "https://github.com/" + Software.Repository + "/releases/tag/" + value.Tag;
            checkedOnce = available || value.State is "current" or "unpublished";
            ReleaseStatus.Text = available ? $"发现软件新版本 {value.Tag}。可在本机操作中核对签名更新。\n{value.Notes}" :
                value.State switch { "current" => "当前没有更新的稳定版。", "unpublished" => "尚未发布稳定版。", _ => "发布源不可访问或返回无效，无法检查版本。" };
            if (available) ReleaseHint.Visibility = Visibility.Visible;
        }
        catch { checkedOnce = false; ReleaseStatus.Text = "无法检查版本，请稍后重试。"; }
        finally
        {
            AutomationProperties.SetName(ReleaseHint, ReleaseStatus.Text.Split('\n')[0]);
            RetryVersion.IsEnabled = true;
            checking = false;
        }
    }
    async void RetryRelease(object sender, RoutedEventArgs e) => await CheckSoftware(true);
    void RefreshPackage(string root)
    {
        try
        {
            new Journal(root).Available();
            SavePackage.IsEnabled = !busy;
        }
        catch { SavePackage.IsEnabled = false; PackageState.Text = "请先恢复未完成的操作。"; }
    }
    async void ExportPackage(object sender, RoutedEventArgs e)
    {
        if (smoke || !HostProtocol.Live || busy) return;
        var target = new Microsoft.Win32.SaveFileDialog { FileName = $"NetworkManager-{Program.Version}-win-x64.zip", Filter = "ZIP 文件|*.zip" };
        if (target.ShowDialog(this) != true) return;
        await SaveArchive(() => new PortableFiles(AppContext.BaseDirectory, () => true, () => true).Package(), target.FileName);
    }
    async Task SaveArchive(Func<byte[]> package, string path)
    {
        if (busy) return;
        busy = true; SavePackage.IsEnabled = false;
        try
        {
            PackageState.Text = "正在核对程序文件…";
            await Task.Run(() =>
            {
                var bytes = package();
                using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                file.Write(bytes);
            });
            PackageState.Text = "已生成 ZIP 安装包，未包含本机配置。";
        }
        catch { PackageState.Text = "未能生成安装包，请检查文件完整性、未完成事务并选择新的文件名。"; }
        finally { busy = false; RefreshPackage(data.Root); }
    }
    async Task VerifySoftware()
    {
        var ids = new SortedSet<int>();
        void Check(int id, bool ok) { if (!ok) throw new InvalidDataException($"V1-{id:D4}"); ids.Add(id); }
        var version = new Notice("available", "3.1.0", "https://github.com/" + Software.Repository + "/releases/tag/3.1.0", "Offline B");
        SoftwarePanel.Visibility = Visibility.Visible;
        TopicHelp.IsExpanded = true;
        var button = RetryVersion;
        int calls = 0;
        var pending = new TaskCompletionSource<Notice>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<Notice> Query() { calls++; return pending.Task; }
        Check(412, Application.Current.Windows.OfType<MainWindow>().Count() == 1);
        Check(413, wakeCount == 3);
        Check(472, wakeCount == 3);
        Check(264, Nav.Items.Count == NetworkManager.Core.CatalogViewModel.Pages.Length &&
            NetworkManager.Core.CatalogViewModel.Pages.All(p => !string.IsNullOrWhiteSpace(p.Name) && (p.Groups.Length == 0 || !string.IsNullOrWhiteSpace(p.Info))) &&
            Application.Current.Windows.OfType<MainWindow>().Count() == 1);
        int statusReads = guideReads;
        RefreshGuide(diagnostics.State);
        var before = GuideStatus.Text;
        var first = CheckSoftware(false, Query);
        Check(414, guideReads == statusReads + 1);
        Check(415, calls == 1);
        Check(416, !first.IsCompleted);
        Check(417, checking);
        Check(779, ReleaseHint.Visibility == Visibility.Collapsed);
        Check(954, !RetryVersion.IsEnabled);
        await CheckSoftware(true, Query);
        Check(99, calls == 1);
        pending.SetResult(version); await first;
        Check(418, ReleaseStatus.Text.Contains(version.Tag));
        Check(780, ReleaseHint.Visibility == Visibility.Visible);
        Check(953, ReleaseStatus.Text.Contains("Offline B"));
        Check(776, AutomationProperties.GetName(ReleaseHint).Contains("发现软件新版本 3.1.0"));
        await CheckSoftware(false, Query);
        Check(93, calls == 1);
        pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var retry = CheckSoftware(true, Query);
        Check(419, calls == 2);
        Check(448, checking && !RetryVersion.IsEnabled && calls == 2 && !retry.IsCompleted);
        Check(778, ReleaseHint.Visibility == Visibility.Collapsed);
        pending.SetResult(version with { Url = "https://example.invalid/release" }); await retry;
        Check(770, ReleaseHint.Visibility == Visibility.Collapsed);
        Check(771, ReleaseStatus.Text.Contains("发布源不可访问"));
        Check(777, AutomationProperties.GetName(ReleaseHint).Contains("无法检查"));
        await CheckSoftware(false, Query);
        Check(97, calls == 3);
        int retryCalls = 0;
        await CheckSoftware(true, () => { retryCalls++; return Task.FromException<Notice>(new IOException("offline-fault-0098")); });
        bool failedCleanly = !checkedOnce && ReleaseHint.Visibility == Visibility.Collapsed &&
            ReleaseStatus.Text.Contains("无法检查版本") && !ReleaseStatus.Text.Contains("offline-fault-0098") && RetryVersion.IsEnabled;
        await CheckSoftware(false, () => { retryCalls++; return Task.FromResult(version with { State = "current" }); });
        Check(98, failedCleanly && retryCalls == 2 && checkedOnce && ReleaseStatus.Text.Contains("没有更新"));
        foreach (string status in new[] { "current", "unpublished", "unavailable", "available" })
        {
            pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            pending.SetResult(version with { State = status });
            await CheckSoftware(true, Query);
            Check(774, AutomationProperties.GetName(ReleaseHint).Contains("发现软件新版本") == (status == "available"));
            Check(773, (ReleaseHint.Visibility == Visibility.Visible) == (status == "available"));
            Check(775, (ReleaseHint.Visibility == Visibility.Collapsed) == (status != "available"));
        }
        Check(420, guideReads == statusReads + 1 && GuideStatus.Text == before);
        Check(784, GuideStatus.Text == before && ReferenceEquals(RetryVersion, button));
        Check(785, calls == 7);
        Check(781, TopicHelp.IsExpanded && button == RetryVersion);
        Check(782, button.IsEnabled); Check(783, ReleaseHint.Name != button.Name);
        Check(956, button.IsEnabled); Check(957, ReferenceEquals(button, RetryVersion)); Check(958, TopicHelp.IsExpanded);
        var temp = Directory.CreateDirectory(Path.Combine(data.Root, "package-guard-" + Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllText(Path.Combine(temp, "rule-update-pending.json"), System.Text.Json.JsonSerializer.Serialize(new { Id = Guid.NewGuid() }));
        RefreshPackage(temp);
        Check(981, !SavePackage.IsEnabled);
        RefreshPackage(data.Root);
        var path = Path.Combine(data.Root, "package-" + Guid.NewGuid().ToString("N") + ".zip");
        int created = 0;
        byte[] Make() { Interlocked.Increment(ref created); return Preview.Package(); }
        var package = SaveArchive(Make, path);
        Check(974, !SavePackage.IsEnabled); await SaveArchive(Make, path); await package;
        Check(975, SavePackage.IsEnabled && created == 1);
        using (var archive = System.IO.Compression.ZipFile.OpenRead(path)) Check(772, archive.Entries.Count == 10);
        var badPath = Path.Combine(data.Root, "package-bad-" + Guid.NewGuid().ToString("N") + ".zip");
        await SaveArchive(() => throw new InvalidDataException("tampered-secret-0451"), badPath);
        bool badRejected = !File.Exists(badPath) && PackageState.Text.Contains("未能生成安装包") &&
            !PackageState.Text.Contains("tampered-secret-0451") && SavePackage.IsEnabled;
        await SaveArchive(Make, path);
        bool existingProtected = PackageState.Text.Contains("未能生成安装包") && SavePackage.IsEnabled;
        Check(451, badRejected && existingProtected && created == 2);
        File.Delete(path);
        SoftwarePanel.Visibility = ReleaseHint.Visibility = Visibility.Collapsed;
        TopicHelp.IsExpanded = false;
        data.Save("software-checks.json", System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(ids));
    }
}
