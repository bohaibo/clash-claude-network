using static NetworkManager.Core.CatalogViewModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NetworkManager.Core;
using NetworkManager.Core.Recovery;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Integration;
using NetworkManager.Core.Maintenance;

namespace NetworkManager;

public partial class MainWindow : Window
{
    private readonly LocalStore data;
    private readonly CatalogViewModel catalog = new();
    private bool busy;
    private bool runningCheck;
    int wakeCount;
    private readonly TaskCompletionSource activated = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly bool smoke;
    private LiveWorkspace? liveWorkspace;

    internal MainWindow(LocalStore data, bool smoke)
    {
        this.data = data;
        this.smoke = smoke;
        bypass=new BypassService(LiveGroups ? data.Root : new LocalStore(Path.Combine(data.Root,smoke?"editor-"+Guid.NewGuid().ToString("N"):"editor")).Root);
        diagnostics=new NetworkManager.Core.Diagnostics.Lab(smoke ? new LocalStore(Path.Combine(data.Root,"diagnostics-check-"+Guid.NewGuid().ToString("N"))) : data);
        InitializeComponent();
        AppBrand.ApplyWindowChrome(this);
        MinHeight = 520;
        if (HostProtocol.Live && !smoke)
        {
            Title="网络配置中心";
            Width=1120;
            Height=760;
            MinWidth=900;
            MinHeight=560;
            PreviewShell.Visibility=Visibility.Collapsed;
            liveWorkspace=new LiveWorkspace(this, data);
            LiveHost.Content=liveWorkspace;
            LiveHost.Visibility=Visibility.Visible;
            return;
        }
        SetupDiagnostics();
        Scheduled.Checked+=ResetTrial;
        Scheduled.Unchecked+=ResetTrial;
        Interval.TextChanged+=ResetTrial;
        AtTime.TextChanged+=ResetTrial;
        Scenarios.SelectedIndex = 0;
        Modes.ItemsSource = Samples.Labels;
        Modes.SelectedIndex = 0;
        VersionLabel.Text = "V " + Program.Version;
        Nav.ItemsSource = Pages;
        Nav.SelectedIndex = 0;
        ShowStatus(null);
        if (smoke)
        {
            ShowInTaskbar = false;
            ShowActivated = false;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -16000;
            Top = -16000;
            ContentRendered += VerifyWindow;
        }
    }

    public void Wake()
    {
        if(!Dispatcher.CheckAccess()){Dispatcher.BeginInvoke(Wake);return;}
        if (smoke) { wakeCount++; activated.TrySetResult(); return; }
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        Activate();
    }

    private void Navigate(object sender, SelectionChangedEventArgs args)
    {
        if (Nav.SelectedItem is not Section section) return;
        Heading.Text = section.Name;
        bool home = section.Groups.Length == 0;
        Home.Visibility = home ? Visibility.Visible : Visibility.Collapsed;
        Page.Visibility = home ? Visibility.Collapsed : Visibility.Visible;
        if (!smoke) UiMotion.Reveal(home ? (UIElement)Home : Page, offsetY: 6, durationMs: 150);
        Description.Text = section.Info;
        ConfigLab.Visibility = section.Groups == "CD" ? Visibility.Visible : Visibility.Collapsed;
        IntegrationLab.Visibility = section.Groups == "EFGHO" ? Visibility.Visible : Visibility.Collapsed;
        Lab.Visibility = section.Groups == "I" ? Visibility.Visible : Visibility.Collapsed;
        bool maintenance=section.Groups is "KL" or "MN" or "AQ";
        MaintenanceLab.Visibility=maintenance?Visibility.Visible:Visibility.Collapsed;
        ScheduleRow.Visibility=section.Groups=="KL"?Visibility.Visible:Visibility.Collapsed;
        if(maintenance)
        {
            TrialHeading.Text=section.Groups switch {
                "KL"=>"规则发布与定时设置","MN"=>"移动端导出与 Windows 重新导入",_=>"后台软件更新 · 临时测试签名"};
            TrialMode.ItemsSource=section.Groups switch {
                "KL"=>new[]{"正常发布","增删超过审核门槛","回读顺序不符","大幅变化后模拟人工确认"},
                "MN"=>Samples.Labels,_=>new[]{"签名与文件校验成功","签名被篡改","升级后自检失败"}};
            TrialMode.SelectedIndex=0;
        }
        DirectPanel.Visibility=section.Groups=="J"?Visibility.Visible:Visibility.Collapsed;
        if(section.Groups=="J" && saved==null)LoadGroups();
        if (section.Groups == "AQ" && HostProtocol.Live && !smoke) RefreshPackage(data.Root);
        ShowDiagnostics(section.Groups);
        Search.Clear();
        Refresh();
    }

    private void Refresh()
    {
        if (Nav.SelectedItem is not Section page) return;
        var result = catalog.Filter(page, Search.Text);
        Count.Text = result.Count == 0 ? "无匹配项" : $"{result.Count} 项";
        Entries.ItemsSource = result;
        if (result.Count > 0) Entries.ScrollIntoView(result[0]);
    }
    private Schedule trialSaved = new();
    private int trialRevision;
    private void ResetTrial(object sender,RoutedEventArgs args)
    {
        trialRevision++;
        TrialResult.Text="输入已变化，请重新演练。";
        AtTime.IsEnabled=Interval.IsEnabled=Scheduled.IsChecked==true;
    }
    private async void TrialClick(object sender,RoutedEventArgs args)=>await RunTrialAsync();
    private async Task<bool> RunTrialAsync(Func<Schedule,Task<string>>? simulate=null)
    {
        if(busy || Nav.SelectedItem is not Section page) return false;
        busy=true;
        Nav.IsEnabled=RunTrial.IsEnabled=TrialMode.IsEnabled=false;
        int revision=trialRevision;
        int mode=TrialMode.SelectedIndex;
        TrialResult.Text="正在校验样例…";
        try
        {
            var schedule=new Schedule();
            if(page.Groups=="KL")
            {
                schedule=Scheduled.IsChecked==true ? Schedule.FromFields(AtTime.Text,Interval.Text)
                    : trialSaved with { Mode="manual" };
            }
            string result=simulate!=null ? await simulate(schedule) : await Task.Run(async ()=>{
                using var lease=data.Acquire();
                return await NetworkManager.Core.Maintenance.Preview.Run(data.Root,page.Groups,mode,schedule);
            });
            if(page.Groups=="KL") trialSaved=schedule;
            if(revision==trialRevision)
            {
                if(page.Groups=="KL" && schedule.Mode=="manual")
                {
                    AtTime.Text=schedule.Time;
                    Interval.Text=schedule.Days.ToString();
                }
                TrialResult.Text=result;
            }
            return true;
        }
        catch { TrialResult.Text=page.Groups=="KL"?"演练未完成，请检查 1–365 天及 HH:MM 时间格式。":"样例未通过，未执行真实操作。"; return false; }
        finally {busy=false; Nav.IsEnabled=RunTrial.IsEnabled=TrialMode.IsEnabled=true;}
    }
    private void Filter(object sender, TextChangedEventArgs args) => Refresh();
    private void Help(object sender, RoutedEventArgs args)
    {
        Nav.SelectedIndex = Pages.Length - 1;
        if(sender==ReleaseHint) TopicHelp.IsExpanded=true;
    }
    private void Browse(object sender, RoutedEventArgs args) => Nav.SelectedItem = Pages.Single(p => p.Groups == "EFGHO");
    private void ScenarioChanged(object sender, SelectionChangedEventArgs args)
    {
        SimulationResult.Text = "所有操作只在虚构样例中进行。";
        Trace.Text = "没有连接真实客户端，未修改 Windows。";
    }
    private async void SimulateClick(object sender, RoutedEventArgs args) => await SimulateAsync();
    private async Task<bool> SimulateAsync()
    {
        if (busy) return false;
        busy = true;
        Simulate.IsEnabled = Scenarios.IsEnabled = RunCheck.IsEnabled = Exercise.IsEnabled = Generate.IsEnabled = false;
        var scenario = Scenarios.SelectedIndex switch { 6=>Scenario.Reconfigure,7=>Scenario.AcceptanceFailed,var i=>(Scenario)i };
        SimulationResult.Text = "正在运行隔离样例…";
        Trace.Text = "";
        try
        {
            var trial = await Task.Run(async () =>
            {
                using var lease = data.Acquire();
                return await Rehearsal.Run(data, scenario);
            });
            var outcome = trial.Result;
            bool passed = trial.BaselineKept && trial.HasStamp == outcome.Committed && (scenario is Scenario.Normal or Scenario.Reconfigure or Scenario.AcceptanceFailed) == outcome.Committed &&
                (scenario!=Scenario.AcceptanceFailed || outcome.Accepted==false);
            string client = outcome.ClientRestored ? "客户端状态已恢复" : "客户端未恢复";
            string status = outcome.Accepted==false ? "模拟提交成功，网络验收未通过" : outcome.Committed ? "模拟提交成功" : outcome.FirewallOnly ? "未提交，仅撤销防火墙" : "已阻止提交";
            SimulationResult.Text = passed ? $"{status}  ·  {client}  ·  首次基线保留" : "演练结果与预期不符";
            Trace.Text = string.Join(" → ", trial.Steps) + (outcome.NeedsRecovery ? "\n样例中仍需复核系统状态。" : "");
            return passed;
        }
        catch (Exception) { SimulationResult.Text = "演练未完成，真实系统未修改。"; return false; }
        finally
        {
            Simulate.IsEnabled = Scenarios.IsEnabled = RunCheck.IsEnabled = Exercise.IsEnabled = Generate.IsEnabled = true;
            busy = false;
        }
    }
    readonly ConfigurationReview review=new();
    private void ChangeMode(object sender, SelectionChangedEventArgs args)
    {
        review.Invalidate();
        Outcome.Text = "选择样例后生成配置，仅在内存中运行。";
        Details.Visibility = Visibility.Collapsed;
        Changes.ItemsSource = null;
    }
    private async void GenerateClick(object sender, RoutedEventArgs args) => await RunSample();
    private async Task<bool> RunSample()
    {
        if (busy) return false;
        busy = true;
        int mode = Modes.SelectedIndex;
        Modes.IsEnabled = Generate.IsEnabled = Exercise.IsEnabled = RunCheck.IsEnabled = false;
        Outcome.Text = "正在生成并校验规则…";
        Details.Visibility = Visibility.Collapsed;
        try
        {
            var candidate = await review.Refresh(token=>Task.Run(() =>
            {
                using var lease = data.Acquire();
                return Samples.Input(mode) with { Bypass=bypass.Load().Rules };
            },token));
            Changes.ItemsSource = candidate.Preview;
            Details.Visibility = Visibility.Visible;
            int rules = candidate.Document["rules"]!.AsArray().Count;
            int changes = candidate.Preview.Count(item => item.Status == "预计变更");
            Outcome.Text = $"已生成 {rules} 条规则  ·  {changes} 项预计变更  ·  未调用真实内核，未应用";
            return candidate.Preview.Count == 20 && rules > 0;
        }
        catch (Exception)
        {
            Outcome.Text = "样例未通过校验。未应用配置。";
            return false;
        }
        finally
        {
            Modes.IsEnabled = Generate.IsEnabled = Exercise.IsEnabled = RunCheck.IsEnabled = true;
            busy = false;
        }
    }
    private async void ExerciseClick(object sender, RoutedEventArgs args) => await RunExercise();
    private async Task<bool> RunExercise()
    {
        if (busy) return false;
        busy = true;
        Exercise.IsEnabled = RunCheck.IsEnabled = false;
        Summary.Text = "正在创建独立样例并模拟中断…";
        try
        {
            var result = await Task.Run(() =>
            {
                using var lease = data.Acquire();
                return OfflineExample.Run(data);
            });
            Summary.Text = result.Passed
                ? $"演练通过 · {result.Stages} 个步骤\n首次恢复点保持不变，中断后成功继续，保留了新增订阅和更新后的节点。"
                : "样例未通过。未操作真实网络。";
            return result.Passed;
        }
        catch (Exception)
        {
            data.Log(EventCode.Failure);
            Summary.Text = "演练未完成，请检查本地目录权限。未操作真实网络。";
            return false;
        }
        finally
        {
            busy = false;
            Exercise.Content = "重新演练";
            Exercise.IsEnabled = RunCheck.IsEnabled = true;
        }
    }
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (liveWorkspace == null && e.Key == Key.Escape && Nav.SelectedIndex != 0)
        {
            if (Search.Text.Length > 0) Search.Clear();
            else Nav.SelectedIndex = 0;
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }

    private void ShowStatus(Check? check)
    {
        Results.ItemsSource = new[]
        {
            new { Label = "便携目录", Value = check is null ? "待检查" : "本地读写正常" },
            new { Label = "独立进程通信", Value = check is null ? "待检查" : check.Channel ? "握手通过" : "未通过" },
            new { Label = "系统操作限制", Value = HostProtocol.Live ? "逐项授权" : check is null ? "预览模式" : check.Restricted ? "11 项已锁定" : "未通过" }
        };
    }

    private async Task<bool> RunInspection()
    {
        if (busy) return false;
        busy = true;
        Exercise.IsEnabled = false;
        RunCheck.IsEnabled = false;
        ShowStatus(null);
        Result.Text = "正在检查…";
        try
        {
            var check = await Program.Inspect(data);
            ShowStatus(check);
            Result.Text = check.Passed ? $"自检通过  ·  {check.ElapsedMs} ms" : "自检未通过";
            return check.Passed;
        }
        catch
        {
            Result.Text = "自检失败，请检查目录权限或稍后重试";
            return false;
        }
        finally
        {
            RunCheck.Content = "重新自检";
            RunCheck.IsEnabled = true;
            Exercise.IsEnabled = true;
            busy = false;
        }
    }
    private async void CheckNow(object sender, RoutedEventArgs args) => await RunInspection();
    protected override void OnClosing(CancelEventArgs e)
    {
        if (liveWorkspace != null)
        {
            if (liveWorkspace.IsBusy)
            {
                e.Cancel = true;
                liveWorkspace.NotifyBusyCloseBlocked();
                return;
            }
            if (liveWorkspace.HasUnsavedBypassDrafts &&
                MessageBox.Show(this, "临时直连有未保存的修改，确定关闭窗口并放弃修改吗？", Title,
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
        }
        else if (busy)
        {
            e.Cancel = true;
            Result.Text = "正在运行，请稍后关闭";
        }
        base.OnClosing(e);
    }

    // Exercise the actual WPF visual tree off screen, without capturing desktop content.
    private async Task VerifyScheduleForm()
    {
        Nav.SelectedItem=Pages.Single(p=>p.Groups=="KL");
        var calls=new List<Schedule>();
        var pending=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string> Save(Schedule request)
        {
            calls.Add(request);
            return calls.Count==1 ? pending.Task : Task.FromResult("完成");
        }
        static void Require(bool ok,int id)
        {
            if(!ok) throw new InvalidDataException($"V1-{id:D4}");
        }
        Scheduled.IsChecked=false;
        var first=RunTrialAsync(Save);
        Require(!await RunTrialAsync(Save) && calls.Count==1 && !RunTrial.IsEnabled,332);
        Scheduled.IsChecked=true;
        Interval.Text="7";
        AtTime.Text="10:00";
        pending.SetResult("旧结果");
        await first;
        Require(TrialResult.Text.Contains("输入已变化"),333);
        Require(Scheduled.IsChecked==true && Interval.Text=="7" && AtTime.Text=="10:00",334);
        Require(await RunTrialAsync(Save) && TrialResult.Text=="完成",335);
        Require(calls.Last()==new Schedule("scheduled","10:00",7) && Scheduled.IsChecked==true &&
            AtTime.Text=="10:00" && Interval.Text=="7",336);
        Interval.Text="0";
        AtTime.Clear();
        Scheduled.IsChecked=false;
        Require(await RunTrialAsync(Save) && calls.Count==3 && !Interval.IsEnabled && !AtTime.IsEnabled,337);
        Require(calls.Last().Mode=="manual",338);
        Require(calls.Last().Time=="10:00" && AtTime.Text=="10:00",339);
        Require(calls.Last().Days==7 && Interval.Text=="7",340);
        Scheduled.IsChecked=true;
        Interval.Text="0";
        AtTime.Clear();
        Require(!await RunTrialAsync(Save) && calls.Count==3,341);
        Interval.Text="366";
        AtTime.Text="10:00";
        Require(!await RunTrialAsync(Save) && calls.Count==3,342);
        trialSaved=new();
        Interval.Text="1";
        AtTime.Text="13:00";
    }
    private async void VerifyWindow(object? sender, EventArgs args)
    {
        if (runningCheck) return;
        runningCheck = true;
        await SelectionForm.Verify(data,this);
        await DeviceWindow.Verify(this,data);
        await LiveWorkspace.Verify(this,data);
        await VerifyScheduleForm();
        SnapshotPicker.Verify(data);
        for (int i = 1; i < Pages.Length; i++)
        {
            Nav.SelectedIndex = i;
            UpdateLayout();
            if (Entries.Items.Count == 0 || Heading.Text != Pages[i].Name) throw new InvalidDataException();
        }
        Nav.SelectedItem=Pages.Single(p=>p.Groups=="J");
        GroupTitle.Text="演练";GroupHosts.Text="*.example.invalid";GroupOn.IsChecked=true;
        await VerifyGroups();
        if(bypass.Load().Groups.Single().Enabled)throw new InvalidDataException();
        await CommitGroups("delete");
        if(bypass.Load().Groups.Length!=0)throw new InvalidDataException();
        foreach(string section in new[]{"KL","MN","AQ"})
        {
            Nav.SelectedItem=Pages.Single(p=>p.Groups==section);
            if(!await RunTrialAsync()) throw new InvalidDataException();
        }
        Nav.SelectedIndex = Pages.Length - 2;
        if (Entries.Items.Count != 149) throw new InvalidDataException();
        Search.Text = "G05";
        if (Entries.Items.Count != 1) throw new InvalidDataException();
        Nav.SelectedIndex = 0;
        if (!await RunInspection()) { Application.Current.Shutdown(1); return; }
        UpdateLayout();
        using (var second = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!)
        {
            Arguments = "--activation-check",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
        })!)
        {
            await Task.WhenAll(second.WaitForExitAsync(), activated.Task).WaitAsync(TimeSpan.FromSeconds(10));
            if (second.ExitCode != 0) throw new InvalidDataException();
        }
        using (var aborted = new System.IO.Pipes.NamedPipeClientStream(".", Session.Id, System.IO.Pipes.PipeDirection.Out,
            System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly))
        {
            using var abortLimit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await aborted.ConnectAsync(abortLimit.Token);
        }
        for (int n = 2; n <= 3; n++)
        {
            await Session.Activate();
            for (int retry = 0; retry < 100 && wakeCount < n; retry++) await Task.Delay(10);
        }
        Nav.SelectedItem = Pages.Single(p => p.Groups == "I");
        if (!await RunExercise()) { Application.Current.Shutdown(1); return; }
        Nav.SelectedItem = Pages.Single(p => p.Groups == "CD");
        Modes.SelectedIndex = 2;
        if (!await RunSample()) { Application.Current.Shutdown(1); return; }
        Details.IsExpanded = true;
        Nav.SelectedItem = Pages.Single(p => p.Groups == "EFGHO");
        Scenarios.SelectedIndex = 2;
        if (!await SimulateAsync()) { Application.Current.Shutdown(1); return; }
        foreach(var index in new[]{6,7})
        {
            Scenarios.SelectedIndex=index;
            if(!await SimulateAsync())throw new InvalidDataException();
        }
        Scenarios.SelectedIndex = 0;
        if (!await SimulateAsync()) { Application.Current.Shutdown(1); return; }
        UpdateLayout();
        if(!await RunAuditAsync() || diagnostics.Last()?.Reports.Length!=6)throw new InvalidDataException();
        Nav.SelectedItem=Pages.Single(p=>p.Groups=="BOP");
        LogMode.SelectedIndex=1;
        if(!LogText.Text.Contains("6/6"))throw new InvalidDataException();
        await VerifyDiagnostics();
        await VerifySoftware();
        Nav.SelectedItem=Pages.Single(p=>p.Groups=="EFGHO");
        UpdateLayout();
        var view = (FrameworkElement)Content;
        var bitmap = new RenderTargetBitmap((int)view.ActualWidth, (int)view.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(view);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        data.Save("window.png", stream.ToArray());
        Close();
    }
}
