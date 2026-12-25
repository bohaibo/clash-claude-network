using System.Text.Json.Nodes;
using NetworkManager.Core.Configuration;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Integration;

public sealed record ComparisonRow(string Field, string Before, string After, string Status, string? Hint = null);
public sealed record ComparisonGroup(string Title, ComparisonRow[] Rows, string? Description = null);
public sealed record StateComparisonReport(
    ComparisonGroup[] Groups,
    string Summary,
    DateTimeOffset ReadAt,
    string RecoveryNote,
    int ChangeCount,
    int MatchCount,
    int UnknownCount,
    int PendingCount,
    bool IsPostApply = false);

public sealed record BrowserPreview(string Browser, bool? Policy, bool? ExtensionConfigured, string? InstallationLabel);

public sealed record StatePreview(
    string? FixedNode,
    string? RoutingMode,
    bool? TunEnabled,
    bool? StrictRoute,
    bool? DnsEnabled,
    bool? DnsFilter6465,
    bool? DnsProtection,
    bool? Ipv6GlobalDisabled,
    int? Ipv6EnabledBindings,
    int? Ipv6TotalBindings,
    bool? FirewallDefaultBlock,
    string? CountryCode,
    string? Culture,
    string? TimeZone,
    bool? LocationDisabled,
    bool? AutoTimeZoneDisabled,
    bool? AutoTimeDisabled,
    bool? WindowsManualProxy,
    bool? WindowsProxyEntriesSet,
    bool? EnvProxySet,
    bool? GitProxy,
    bool? NpmProxy,
    bool? DockerProxy,
    BrowserPreview[] Browsers,
    string? Baseline,
    DateTimeOffset ReadAt)
{
    public override string ToString() => "[state preview]";

    static string? Flag(bool? value, string on = "开启", string off = "关闭")
        => value switch { true => on, false => off, null => null };

    static string? CountryLabel(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        string upper = code.Trim().ToUpperInvariant();
        if (upper.Length != 2 || !upper.All(char.IsAsciiLetter)) return null;
        if (upper == "CN") return "中国 (CN)";
        try
        {
            var profile = Regions.Resolve(upper);
            if (profile["known"]?.GetValue<bool>() != true) return upper;
            string label = profile["label"]?.GetValue<string>() ?? upper;
            return $"{label} ({upper})";
        }
        catch { return upper; }
    }

    static string? BindingsLabel(int? enabled, int? total)
        => enabled is { } e ? (total is { } t ? $"{e} / {t} 个启用" : $"{e} 个启用") : null;

    static string? RoutingLabel(string? mode) => mode switch
    {
        "rule" => "按规则分流",
        "global" => "全部通过代理",
        "direct" => "全部直接连接",
        null or "" => null,
        _ => mode
    };

    public StateComparisonReport Compare(Selection? choice, DateTimeOffset now, StatePreview? afterActual = null)
    {
        bool postApply = afterActual != null;
        bool freshBefore = postApply || (ReadAt <= now && now - ReadAt <= TimeSpan.FromMinutes(5));
        const string unknown = "未能确认";
        const string pending = "选择节点后确定";

        string? targetNode = choice == null ? null : (choice.Name == "" ? choice.Exit?.Node : choice.Name);
        string? targetRegion = choice?.Region is { Length: 2 } r ? r.ToUpperInvariant() : null;
        string? targetCulture = null;
        string? targetZone = null;
        if (targetRegion != null)
        {
            try
            {
                var profile = Regions.Resolve(targetRegion);
                targetCulture = profile["culture"]?.GetValue<string>();
                targetZone = profile["timezone_id"]?.GetValue<string>();
            }
            catch { }
        }

        string? PickBefore(string? raw) => freshBefore ? raw : null;

        ComparisonRow Row(string field, string? beforeRaw, string? afterRaw, string? hint = null)
        {
            string before = PickBefore(beforeRaw) ?? unknown;
            string after = afterRaw ?? unknown;
            string status;
            if (!postApply && after == pending) status = "待选择";
            else if (before == unknown || after == unknown) status = "待核实";
            else if (string.Equals(before, after, StringComparison.OrdinalIgnoreCase)) status = postApply ? "保持一致" : "一致";
            else status = postApply ? "已变更" : "预计变更";
            return new ComparisonRow(field, before, after, status, hint);
        }

        string? AfterFlag(bool? actual, string target, string on = "开启", string off = "关闭")
            => postApply ? Flag(actual, on, off) : target;

        var networkRows = new[]
        {
            Row("国外连接节点", FixedNode, postApply ? afterActual!.FixedNode : (targetNode ?? pending)),
            Row("网站连接方式", RoutingLabel(RoutingMode), postApply ? RoutingLabel(afterActual!.RoutingMode) : "按规则分流"),
            Row("TUN 接管", Flag(TunEnabled), AfterFlag(afterActual?.TunEnabled, "开启")),
            Row("严格路由", Flag(StrictRoute), AfterFlag(afterActual?.StrictRoute, "开启")),
            Row("DNS 解析", Flag(DnsEnabled), AfterFlag(afterActual?.DnsEnabled, "开启")),
            Row("DNS 64/65 过滤", Flag(DnsFilter6465), AfterFlag(afterActual?.DnsFilter6465, "开启")),
            Row("DNS 防泄漏配置", Flag(DnsProtection, "开启", "未完整开启"), AfterFlag(afterActual?.DnsProtection, "开启", "开启", "未完整开启"),
                "对照 DNS 与 TUN 配置；实际防泄漏效果以网络验收为准。"),
            Row("系统全局 IPv6", Flag(Ipv6GlobalDisabled, "关闭", "开启"), AfterFlag(afterActual?.Ipv6GlobalDisabled, "关闭", "关闭", "开启")),
            Row("网卡 IPv6 绑定", BindingsLabel(Ipv6EnabledBindings, Ipv6TotalBindings),
                postApply ? BindingsLabel(afterActual!.Ipv6EnabledBindings, afterActual.Ipv6TotalBindings) : "0 个启用"),
            Row("防火墙默认出站阻断", Flag(FirewallDefaultBlock), AfterFlag(afterActual?.FirewallDefaultBlock, "开启"),
                "对照 Domain / Private / Public 三个配置文件的默认出站策略。")
        };

        var systemRows = new[]
        {
            Row("国家或地区", CountryLabel(CountryCode),
                postApply ? CountryLabel(afterActual!.CountryCode) : (CountryLabel(targetRegion) ?? pending)),
            Row("区域格式（日期和数字）", Culture,
                postApply ? afterActual!.Culture : (targetCulture ?? pending)),
            Row("系统时区", TimeZone,
                postApply ? afterActual!.TimeZone : (targetZone ?? pending)),
            Row("系统定位策略", Flag(LocationDisabled, "关闭", "未禁用"), AfterFlag(afterActual?.LocationDisabled, "关闭", "关闭", "未禁用")),
            Row("自动设置时区", Flag(AutoTimeZoneDisabled, "关闭", "开启"), AfterFlag(afterActual?.AutoTimeZoneDisabled, "关闭", "关闭", "开启")),
            Row("自动校准时间", Flag(AutoTimeDisabled, "关闭", "开启"), AfterFlag(afterActual?.AutoTimeDisabled, "关闭", "关闭", "开启"))
        };

        var proxyRows = new[]
        {
            Row("Windows 手动代理", Flag(WindowsManualProxy), AfterFlag(afterActual?.WindowsManualProxy, "关闭")),
            Row("代理地址与自动脚本", Flag(WindowsProxyEntriesSet, "已设置", "未设置"), AfterFlag(afterActual?.WindowsProxyEntriesSet, "未设置", "已设置", "未设置")),
            Row("环境变量代理", Flag(EnvProxySet), AfterFlag(afterActual?.EnvProxySet, "关闭")),
            Row("Git 代理", Flag(GitProxy), AfterFlag(afterActual?.GitProxy, "关闭")),
            Row("npm 代理", Flag(NpmProxy), AfterFlag(afterActual?.NpmProxy, "关闭")),
            Row("Docker 代理", Flag(DockerProxy), AfterFlag(afterActual?.DockerProxy, "关闭"))
        };

        var browserRows = new List<ComparisonRow>();
        foreach (string name in new[] { "Chrome", "Edge", "Firefox" })
        {
            var beforeBrowser = Browsers.FirstOrDefault(b => string.Equals(b.Browser, name, StringComparison.OrdinalIgnoreCase));
            var afterBrowser = afterActual?.Browsers.FirstOrDefault(b => string.Equals(b.Browser, name, StringComparison.OrdinalIgnoreCase));
            browserRows.Add(Row(
                $"{name} WebRTC 策略",
                Flag(beforeBrowser?.Policy, "已配置", "未配置"),
                postApply ? Flag(afterBrowser?.Policy, "已配置", "未配置") : "已配置",
                name == "Firefox" ? "锁定关闭 WebRTC" : "限制非代理 UDP"));
            if (name != "Firefox")
            {
                string? hint = beforeBrowser?.InstallationLabel is { Length: > 0 } inst ? $"安装记录：{inst}" : null;
                browserRows.Add(Row(
                    $"{name} WebRTC 扩展",
                    Flag(beforeBrowser?.ExtensionConfigured, "已配置", "未配置"),
                    postApply ? Flag(afterBrowser?.ExtensionConfigured, "已配置", "未配置") : "已配置",
                    hint));
            }
        }

        var groups = new ComparisonGroup[]
        {
            new("网络与分流", networkRows),
            new("系统与地区", systemRows),
            new("代理设置", proxyRows),
            new("浏览器保护", browserRows.ToArray(), "Chrome 与 Edge 安排安装扩展，Firefox 使用原生禁用策略；实际浏览器行为需单独验证。")
        };

        var allRows = groups.SelectMany(g => g.Rows).ToArray();
        string changeLabel = postApply ? "已变更" : "预计变更";
        string matchLabel = postApply ? "保持一致" : "一致";
        int changeCount = allRows.Count(r => r.Status == changeLabel);
        int matchCount = allRows.Count(r => r.Status == matchLabel);
        int unknownCount = allRows.Count(r => r.Status == "待核实");
        int pendingCount = allRows.Count(r => r.Status == "待选择");

        var parts = new List<string>(4);
        if (changeCount > 0) parts.Add($"{changeLabel} {changeCount} 项");
        if (matchCount > 0) parts.Add($"{matchLabel} {matchCount} 项");
        if (unknownCount > 0) parts.Add($"待核实 {unknownCount} 项");
        if (pendingCount > 0) parts.Add($"待选择 {pendingCount} 项");

        string recoveryNote = Baseline == null
            ? "首次配置前将自动保存本机原始状态作为恢复点。"
            : $"沿用首次恢复点 {Baseline}，原始基线不会被覆盖。";

        return new StateComparisonReport(
            groups,
            string.Join(" · ", parts),
            postApply ? afterActual!.ReadAt : ReadAt,
            recoveryNote,
            changeCount,
            matchCount,
            unknownCount,
            pendingCount,
            postApply);
    }

    public static StatePreview Empty(DateTimeOffset? now = null) => new(
        null, null, null, null, null, null, null, null, null, null, null,
        null, null, null, null, null, null,
        null, null, null, null, null, null,
        [], null, now ?? DateTimeOffset.UtcNow);
}
