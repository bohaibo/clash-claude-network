using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

using NetworkManager.Core.Maintenance;
namespace NetworkManager.Core.Diagnostics;

public enum Priority { Blocked, Bad, Idle, Warning, Unknown, Historical, Good }
public enum Topic
{
    Drill, FirewallRecovery, RulesRecovery, SettingsRecovery, Restore, Upgrade, Configuration, Baseline, Bypass,
    Geo, Node, Service, Core, Tun, Dns, Routing, Ipv6, Region, WebRtc, Firewall, Updates, History, Recent
}
public record Finding(Topic Topic, Priority Priority)
{
    public string Title => Topic switch
    {
        Topic.Drill => "演练恢复",
        Topic.FirewallRecovery => "防火墙恢复",
        Topic.RulesRecovery => "规则发布恢复",
        Topic.SettingsRecovery => "定时设置恢复",
        Topic.Restore => "配置恢复",
        Topic.Upgrade => "升级恢复",
        Topic.Configuration => "配置关联",
        Topic.Baseline => "首次基线",
        Topic.Bypass => "临时直连",
        Topic.Geo => "本机规则库",
        Topic.Node => "原订阅与精确节点",
        Topic.Service => "Clash 服务",
        Topic.Core => "内核身份",
        Topic.Tun => "TUN 与严格路由",
        Topic.Dns => "DNS 接管与过滤",
        Topic.Routing => "分流与生成版本",
        Topic.Ipv6 => "IPv6 绑定",
        Topic.Region => "地区、格式与时区",
        Topic.WebRtc => "WebRTC 受管设置",
        Topic.Firewall => "防火墙默认出站",
        Topic.Updates => "规则更新",
        Topic.History => "历史验收",
        _ => "最近任务"
    };
    public string Label => Priority switch
    {
        Priority.Blocked => "待恢复",
        Priority.Bad => "异常",
        Priority.Idle => "未配置",
        Priority.Warning => "需关注",
        Priority.Unknown => "待核实",
        Priority.Historical => "历史通过",
        _ => "符合"
    };
    public string Destination => Topic switch
    {
        Topic.Bypass => "J",
        Topic.RulesRecovery or Topic.Updates => "KL",
        Topic.Baseline or Topic.Restore or Topic.SettingsRecovery => "I",
        Topic.Configuration or Topic.Node or Topic.Routing or Topic.Dns or Topic.Tun => "CD",
        Topic.Upgrade => "AQ",
        Topic.Drill or Topic.History or Topic.Recent or Topic.FirewallRecovery => "BOP",
        _ => "EFGHO"
    };
}
public record LocalState(bool Configured, bool HasPlan, DateTimeOffset ReadAt, DateTimeOffset? AppliedAt,
    string Revision, bool Simulated, Topic[] Pending, Dictionary<Topic, bool?> Facts, AuditRun? Last,
    bool Loading = false, bool Stale = false, bool? LastJob = null, bool UpdateWarning = false, AuditRun? LastFull = null)
{
    public override string ToString() => "[local observations]";
}
public record SystemEvidence(bool? ServiceRunning, bool? KernelIdentity, bool? RuntimeMatches,
    bool? BindingInventoryComplete, int? EnabledBindings, int? GlobalAddresses,
    bool? HomeRegion, bool? Format, bool? TimeZone,
    bool? Chrome, bool? Edge, bool? Firefox, bool? FirefoxInstallPolicy,
    bool? DomainBlocked, bool? PrivateBlocked, bool? PublicBlocked, bool? RulesVerified)
{
    public Dictionary<Topic, bool?> Evaluate() => new()
    {
        [Topic.Service] = ServiceRunning,
        [Topic.Core] = Health.All(KernelIdentity, RuntimeMatches),
        [Topic.Ipv6] = Health.All(BindingInventoryComplete, EnabledBindings.HasValue ? EnabledBindings == 0 : null,
            GlobalAddresses.HasValue ? GlobalAddresses == 0 : null),
        [Topic.Region] = Health.All(HomeRegion, Format, TimeZone),
        [Topic.WebRtc] = Health.All(Chrome, Edge, Firefox, FirefoxInstallPolicy),
        [Topic.Firewall] = Health.All(DomainBlocked, PrivateBlocked, PublicBlocked, RulesVerified)
    };
}
public static class Health
{
    public const string Limit = "只汇总本机设置与历史证据。当前网络、浏览器行为、虚拟网络、Claude 服务及账号均未验证。";
    public static bool? All(params bool?[] values) => values.Contains(false) ? false : values.Length > 0 && values.All(v => v == true) ? true : null;
    public static Dictionary<Topic, bool?> Configuration(Request input, Candidate expected, JsonObject current, long geoSite, long geoIp, bool generator)
    {
        var facts = new Dictionary<Topic, bool?> { [Topic.Geo] = geoSite > 0 && geoIp > 0 };
        try { var actual = Topology.Resolve(input); facts[Topic.Node] = actual.Node == expected.Profile.Node && JsonNode.DeepEquals(actual.Source, expected.Profile.Source); }
        catch { facts[Topic.Node] = false; }
        bool Equal(string key) => expected.Document[key] != null && JsonNode.DeepEquals(expected.Document[key], current[key]);
        facts[Topic.Tun] = Equal("tun") && current.Obj("tun")["enable"]?.GetValue<bool>() == true &&
            current.Obj("tun")["strict-route"]?.GetValue<bool>() == true;
        facts[Topic.Dns] = Equal("dns") && current.Obj("dns").Obj("nameserver-policy").ToJsonString() ==
            expected.Document.Obj("dns").Obj("nameserver-policy").ToJsonString() && Equal("tun");
        facts[Topic.Routing] = generator && new[] { "mode", "find-process-mode", "rules", "rule-providers", "proxy-groups", "proxies", "ipv6" }.All(Equal);
        return facts;
    }
    public static bool IsFresh(LocalState state, DateTimeOffset now) =>
        !state.Loading && !state.Stale && state.ReadAt <= now && (now - state.ReadAt).TotalSeconds < 30;
    static AuditRun? CurrentRun(LocalState state, DateTimeOffset now) =>
        IsFresh(state, now) && state.Pending.Length == 0 && state.Last is { } run &&
        run.Simulated == state.Simulated && run.Revision == state.Revision && run.Version == Audit.Version &&
        run.At <= now && (state.AppliedAt == null || run.At >= state.AppliedAt) ? run : null;
    public static Finding[] Summarize(LocalState state, DateTimeOffset now)
    {
        var list = new List<Finding>();
        foreach (var topic in state.Pending.Distinct().Where(t => Enum.IsDefined(t) && t <= Topic.Upgrade)) list.Add(new(topic, Priority.Blocked));
        bool fresh = IsFresh(state, now);
        if (!state.Configured) list.Add(new(Topic.Configuration, state.HasPlan ? Priority.Bad : state.Loading ? Priority.Unknown : Priority.Idle));
        else
        {
            foreach (var topic in Enum.GetValues<Topic>().Where(t => t >= Topic.Baseline && t <= Topic.Updates))
            {
                var value = fresh ? state.Facts.GetValueOrDefault(topic) : null;
                list.Add(new(topic, topic == Topic.Updates && fresh && state.UpdateWarning ? Priority.Warning :
                    value == true ? Priority.Good : value == false ? topic is Topic.Bypass or Topic.Baseline or Topic.Updates ? Priority.Warning : Priority.Bad : Priority.Unknown));
            }
            var history = Priority.Unknown;
            if (CurrentRun(state, now) is { } run)
            {
                if (run.Failed != null || run.Reports.Any(r => !r.Passed)) history = Priority.Bad;
                else if (run.Coverage() == Coverage.Full && run.Passed(state.Revision, Audit.Version, state.Simulated))
                    history = now - run.At > TimeSpan.FromDays(1) ? Priority.Warning : Priority.Historical;
            }
            list.Add(new(Topic.History, history));
        }
        if (state.LastJob == false) list.Add(new(Topic.Recent, Priority.Warning));
        return list.OrderBy(row => row.Priority).ToArray();
    }
    public static byte[] Package(LocalState state, DateTimeOffset now)
    {
        var rows = Summarize(state, now);
        var lines = new List<string> { state.Simulated ? "网络诊断 · 离线样例" : "网络诊断 · 本机记录", Limit, "" };
        lines.AddRange(rows.Select(row => $"【{row.Label}】{row.Title}"));
        var run = CurrentRun(state, now);
        var stages = Audit.Required.Select(stage =>
        {
            var entries = run?.Reports.Where(r => r.Stage == stage).ToArray() ?? [];
            string status = entries.Length != 1 || entries[0].Run != run!.Id || entries[0].Revision != run.Revision ||
                entries[0].Version != run.Version ? "未核实" : !entries[0].Passed ? "未通过" :
                stage is Stage.FirewallBefore or Stage.FirewallAfter && entries[0].Firewall?.Complete != true ? "未核实" : "通过";
            return new { name = Evidence.Name(stage), status };
        })
        .Append(new
        {
            name = "ipv6-recheck",
            status = run == null ? "未核实" : run.Ipv6Restored ? "通过" :
                run.Reports.Any(r => r.Stage is Stage.NodeOutage or Stage.TunOff or Stage.CoreExit) ? "未通过" : "未核实"
        })
        .ToArray();
        lines.Add(""); lines.AddRange(stages.Select(s => s.name + "  " + s.status));
        var network = run?.Reports.LastOrDefault(r => r.Network != null)?.Network;
        static string Tool(ToolState? s) => s switch { ToolState.Missing => "未测试", ToolState.Passed => "通过", null => "未核实", _ => "未通过" };
        var checks = new
        {
            git = Tool(network?.Git),
            npm = Tool(network?.Npm),
            dns = network?.DnsPassed == 6,
            udp = network?.Attempts.LastOrDefault() is { Routed: true, Region: true } ? "路由已核对" :
                network?.Attempts.Length > 0 && network.Attempts.All(a => a.Status == Wire.Timeout) && run?.Static == true ? "静态阻断" : "未核实"
        };
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
        {
            void Write(string name, byte[] bytes) { using var stream = zip.CreateEntry(name).Open(); stream.Write(bytes); }
            Write("summary.txt", Encoding.UTF8.GetBytes("\ufeff" + string.Join("\r\n", lines)));
            Write("diagnostics.json", JsonSerializer.SerializeToUtf8Bytes(new
            {
                schema = 2,
                version = typeof(Health).Assembly.GetName().Version!.ToString(),
                state.Simulated,
                limit = Limit,
                rows = rows.Select(r => new { r.Title, r.Label }),
                stages,
                checks
            }));
        }
        return output.ToArray();
    }
}
