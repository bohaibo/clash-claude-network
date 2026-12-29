using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using NetworkManager.Core;
using NetworkManager.Core.Recovery;
using NetworkManager.Core.Integration;

namespace NetworkManager;

internal sealed record Check(int Indexed, bool Channel, bool Restricted, long ElapsedMs)
{
    public bool Live => HostProtocol.Live;
    public string? ReleaseKeyHash => Live ? Upgrade.KeyHash() : null;
    public bool Passed => Channel && Restricted && Indexed == 149;
}

internal static class Program
{
    [DllImport("kernel32.dll")] static extern bool AllocConsole();
    [DllImport("kernel32.dll")] static extern bool AttachConsole(int processId);
    [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int n);
    [DllImport("kernel32.dll")] static extern uint GetFileType(IntPtr handle);
    public static readonly string Version = ResolveVersion();
    static string ResolveVersion()
    {
        var raw = typeof(Program).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion;
        var trimmed = raw?.Split('+')[0].Trim();
        return string.IsNullOrEmpty(trimmed) ? "3.1.0" : trimmed;
    }

    internal static string FormatFailure(Exception error)
    {
        var frames = new StackTrace(error, false).GetFrames()
            .Where(f => f.GetMethod()?.DeclaringType?.Namespace?.StartsWith("NetworkManager", StringComparison.Ordinal) == true)
            .Select(f => f.GetMethod()!.DeclaringType!.Name + "." + f.GetMethod()!.Name + ":" + f.GetILOffset())
            .Take(12)
            .ToArray();
        return JsonSerializer.Serialize(new { Time = DateTimeOffset.UtcNow, Error = error.GetType().Name, error.HResult, Frames = frames });
    }

    internal static void RecordFailure(LocalStore store, string fileName, Exception error)
    {
        try { store.Save(fileName, Encoding.UTF8.GetBytes(FormatFailure(error))); }
        catch { /* Diagnostic failures must not interfere with recovery. */ }
    }
    static readonly SingleFlight<Check> Current = new();

    internal static Task<Check> Inspect(LocalStore data) => Current.Start(async () =>
    {
        using var lease = data.Acquire();
        data.Log(EventCode.CheckStarted);
        var time = Stopwatch.StartNew();
        try
        {
            var count = Catalog.Load().Count;
            bool restricted = !Session.Elevated && Enum.GetValues<Operation>().All(op =>
                Gate.Evaluate(op) == (HostProtocol.Live ? Decision.RequiresConfirmation : Decision.NotAvailableInPreview));
            bool pipe = await Worker.Probe() && (await Broker.Send(new(HostMode.Check,Identity.Current()),default)).Code==0;
            var result = new Check(count, pipe, restricted, time.ElapsedMilliseconds);
            data.Save("self-check.json", JsonSerializer.SerializeToUtf8Bytes(result));
            data.Log(result.Passed ? EventCode.CheckPassed : EventCode.CheckFailed);
            return result;
        }
        catch { data.Log(EventCode.CheckFailed); throw; }
    });

    static int ConsoleMenu()
    {
        if (GetFileType(GetStdHandle(-11)) == 0 && !AttachConsole(-1) && !AllocConsole()) return 5;
        Console.OutputEncoding = Encoding.UTF8;
        if (HostProtocol.Live) return LiveActions.Menu();
        Console.WriteLine("网络配置中心  ·  " + Version + "  ·  只读预览");
        for (int i = 0; i < Gate.Menu.Length; i++) Console.WriteLine($"{i+1}. {Gate.Menu[i].Label}（未开放）");
        Console.WriteLine("0. 退出");
        while (true)
        {
            Console.Write("请选择 > ");
            var value = Console.ReadLine()?.Trim();
            if (value is null or "0") return 0;
            Console.WriteLine(Gate.MenuResponse(value));
        }
    }

    [STAThread]
    static int Main(string[] args)
    {
        LocalStore? data = null;
        bool normal = args.Length == 0;
        try
        {
            if (args is ["--local-worker", var channel, var peer] && Guid.TryParseExact(channel,"N",out var ticket) && int.TryParse(peer,out int owner))
                return Broker.Receive(ticket,owner).GetAwaiter().GetResult();
            if (HostProtocol.Live && HostProtocol.Background(args) == "rules")
            {
                if (!Session.Elevated) return 3;
                return WindowsHost.Run(new(HostMode.Scheduled, Identity.Current()), () => Task.CompletedTask,
                    (_, _, _) => throw new InvalidOperationException(), () => throw new InvalidOperationException()).GetAwaiter().GetResult();
            }
            if (Session.Elevated)
            {
                if (normal) MessageBox.Show("请使用普通用户权限打开程序。", "网络配置中心");
                return 3;
            }
            if (args is ["--probe-worker", var value, var pid] &&
                Guid.TryParseExact(value, "N", out var id) && int.TryParse(pid, out int parent))
                return Worker.Answer(id, parent).GetAwaiter().GetResult();
            if (args is ["--activation-check"]) { Session.Activate().GetAwaiter().GetResult(); return 0; }
            if (args is ["--menu"]) return ConsoleMenu();
            if (HostProtocol.Live)
            {
                if (args is ["--installed-health"]) return Upgrade.InstalledHealthy() ? 0 : 1;
            if (args is ["--install-worker",var nonce,var process,var started,"--ui"] && int.TryParse(process,out int uiWorker) && long.TryParse(started,out long uiBirth))
                    return Upgrade.InstallWithUi(nonce,new(uiWorker,uiBirth));
            if (args is ["--install-worker",var nonce2,var process2,var started2] && int.TryParse(process2,out int worker2) && long.TryParse(started2,out long birth2))
                    return Upgrade.Install(nonce2,new(worker2,birth2)).GetAwaiter().GetResult();
                if (HostProtocol.Background(args) == "software") { Upgrade.Start(new LocalStore(AppContext.BaseDirectory)); return 0; }
            }
            bool smoke = args is ["--window-check"];
            if (!normal && !smoke && args is not ["--self-check"]) return 2;
            using var mutex = new Mutex(true, @"Local\" + Session.Id, out bool first);
            if (!first)
            {
                if (!normal) return 6;
                Session.Activate().GetAwaiter().GetResult();
                return 0;
            }
            data = new LocalStore(AppContext.BaseDirectory);
            if (!smoke) Upgrade.CleanStale(data.Root);
            if (args is ["--self-check"]) return Inspect(data).GetAwaiter().GetResult().Passed ? 0 : 1;
            var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("/NetworkManager;component/Theme.xaml", UriKind.Relative)
            });
            app.DispatcherUnhandledException += (_, e) =>
            {
                if (smoke) data.Save("window-failure.json", System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { Kind=e.Exception.GetType().Name, e.Exception.StackTrace }));
                data.Log(EventCode.Failure);
                e.Handled = true;
                if (normal) AppDialog.Info(null, "窗口运行异常，已停止。请查看 .local 中的事件记录。", "网络配置中心", DialogTone.Danger);
                app.Shutdown(1);
            };
            data.Log(EventCode.Open);
            var window = new MainWindow(data, smoke);
            using var stop = new CancellationTokenSource();
            var listener = Session.Listen(window.Wake, stop.Token);
            if (listener.IsFaulted) listener.GetAwaiter().GetResult();
            int code = app.Run(window);
            stop.Cancel();
            data.Log(EventCode.Exit);
            return code;
        }
        catch (Exception ex)
        {
            if (HostProtocol.Live && (args is ["--local-worker", _, _] || HostProtocol.Background(args) == "rules"))
            {
                try { RecordFailure(new LocalStore(AppContext.BaseDirectory), "worker-failure.json", ex); }
                catch { /* Diagnostic failures must not interfere with recovery. */ }
            }
            data?.Log(EventCode.Failure);
            if (normal) MessageBox.Show((HostProtocol.Live ? "无法打开网络配置中心。" : "无法打开预览版。") + "请解压到独立、可写的本地目录后重试。\n" +
                "备用入口为 NetworkManager.exe --menu。\n错误类型  " + ex.GetType().Name, "网络配置中心");
            return 1;
        }
    }
}
