using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

using NetworkManager.Core.Maintenance;
namespace NetworkManager.Core.Diagnostics;

public sealed class Lab
{
    readonly string root;
    public Records Logs { get; }
    public Storage Storage { get; }
    public Lab(LocalStore parent)
    {
        string install = Files.Child(parent.Root, "audit-samples");
        root = new LocalStore(install).Root;
        Logs = new(root);
        Storage = new(root, () =>
        {
            var keep = Pending().ToHashSet();
            if (Last() is { } last) keep.Add(last.Id);
            return keep;
        });
    }
    public static readonly (Example Scenario, string Label)[] Cases = [
        (Example.Normal,"完整验收 · 两跳链路"),(Example.ConnectivityOnly,"仅检查连通性"),(Example.Static,"静态出口 · UDP 阻断"),
        (Example.FirewallDenied,"前置防火墙缺少证据"),(Example.DnsTruncated,"DNS 响应截断"),(Example.AmbiguousUdp,"UDP 连接存在歧义"),
        (Example.FrontLeak,"首跳故障后海外仍可达"),(Example.TunDnsLeak,"关闭 TUN 后 DNS 仍可达"),(Example.CoreAlive,"停核未生效"),
        (Example.RecoveryFailed,"节点恢复中断 · 可重试"),(Example.Ipv6Failed,"恢复后 IPv6 复查失败"),
        (Example.RevisionChanged,"验收期间配置变化"),(Example.FinalFirewall,"最终防火墙复核失败"),
        (Example.MissingTools,"未安装 Git 与 npm"),(Example.SameCountry,"TCP 与 UDP 不同地址同地区")];
    public static string Label(Stage step) => step switch
    {
        Stage.FirewallBefore => "前置防火墙",
        Stage.NodeOutage => "连通性及节点故障",
        Stage.TunOff => "关闭 TUN",
        Stage.CoreExit => "内核退出",
        Stage.Ipv6 => "复查 IPv6",
        Stage.PostRecovery => "恢复后复测",
        Stage.FirewallAfter => "最终防火墙",
        Stage.Connectivity => "连通性",
        _ => "未知阶段"
    };
    public Guid[] Pending() => Logs.Recent(FolderKind.Drills).Where(id =>
    {
        var folder = Files.Child(root, "tun-drills/" + id.ToString("N"));
        return Files.Exists(Files.Child(folder, "armed")) && !Files.Exists(Files.Child(folder, "done"));
    }).ToArray();
    public AuditRun? Last()
    {
        if (!Files.Exists(Files.Child(root, "verification.json"))) return null;
        var result = new Evidence(root).Latest();
        Need(result.Simulated);
        return result;
    }
    public AuditRun Run(Example scenario, Action<Progress>? notify = null)
    {
        Need(Cases.Any(c => c.Scenario == scenario));
        var host = new Fixture(scenario);
        var result = new Audit(root, host, host.Plan, true, notify).Run(scenario != Example.ConnectivityOnly, true);
        return result;
    }
    public void Retry(Guid id)
    {
        Need(Pending().Contains(id));
        string file = Files.Child(root, "tun-drills/" + id.ToString("N") + "/recovery.json");
        Need(Files.Read(file)["success"]?.GetValue<bool>() == false);
        var host = new Fixture { LastGuard = id, WatchStatus = WatchState.Failed };
        new DrillStore(root, host).Retry(id);
    }
    public bool CanRetry(Guid id)
    {
        string file=Files.Child(root,"tun-drills/"+id.ToString("N")+"/recovery.json");
        return Files.Exists(file) && Files.Read(file)["success"]?.GetValue<bool>()==false;
    }
    public LocalState State()
    {
        var run = Last();
        var risks = Pending().Length > 0 ? new[] { Topic.Drill } : [];
        if (run == null) return new(false, false, DateTimeOffset.UtcNow, null, "", true, risks, new(), null);
        var input = Samples.Input(run.Static ? 3 : 1);
        var candidate = Compiler.Generate(input);
        var facts = Health.Configuration(input, candidate, candidate.Document, 1, 1, true);
        facts[Topic.Bypass] = !input.Bypass!.Any(g => g.Enabled);
        return new(true, true, DateTimeOffset.UtcNow, null, Files.Hash(Encoding.UTF8.GetBytes(candidate.Yaml)), true, risks, facts, run);
    }
    public string Export()
    {
        var zip = Health.Package(State(), DateTimeOffset.UtcNow);
        var folder = Directory.CreateDirectory(Logs.Folder(FolderKind.Diagnostics)).FullName;
        string file = Files.Child(folder, "network-diagnostics.zip");
        Files.Atomic(file, zip);
        return file;
    }
    public string Summary(AuditRun run)
    {
        Need(run.Simulated);
        var lines = new List<string>{run.At.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")+"  ·  离线历史样例",
            string.Join("   ",run.Reports.Select(r=>Label(r.Stage)+(r.Passed?" ✓":" ×")))};
        if (run.Failed is { } failure) lines.Add("未通过 · " + Label(failure));
        else if (run.Coverage() == Coverage.Connectivity) lines.Add("只检查了连通性，不代表完整网络验收。故障演练未测试。");
        if (run.Reports.LastOrDefault(r => r.Network != null)?.Network is { } net)
        {
            static string Tool(ToolState? status) => status switch { ToolState.Missing => "未安装，未测", ToolState.Passed => "通过", null => "未测", _ => "失败" };
            string dns = net.Check is "runtime" or "domestic" or "egress" ? "未测" : $"{net.DnsPassed}/6";
            lines.Add($"DNS {dns}    UDP 尝试 {net.Attempts.Length} 次    Git {Tool(net.Git)}    npm {Tool(net.Npm)}");
            if (net.GitAttempts?.Length > 1 || net.NpmAttempts?.Length > 1)
                lines.Add($"Git 尝试 {net.GitAttempts?.Length} 次    npm 尝试 {net.NpmAttempts?.Length} 次");
            if (!net.Passed) lines.Add("检查中止 · " + (net.Check switch
            {
                "runtime" => "运行配置",
                "domestic" => "国内访问",
                "egress" => "出口",
                "dns" => "DNS 报文",
                "fake_ip" => "Fake-IP",
                "ipv6" => "IPv6",
                "tools" => "工具",
                "udp_egress" => "UDP 路由或地区",
                _ => "未核实"
            }));
        }
        return string.Join("\n", lines);
    }
}
