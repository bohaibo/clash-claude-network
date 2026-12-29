namespace NetworkManager.Core.Diagnostics;

// The overview and the detail view share freshness, evidence and failure precedence.
public sealed record OverviewStatus(string[] Changes, string[] Unknown, string AuditLabel,
    bool FullPassed, bool Failed, bool Quick, bool Pending)
{
    static readonly (Topic Topic, string Problem)[] Checks =
    [
        (Topic.Node, "固定节点偏移"), (Topic.Service, "Clash 服务未运行"),
        (Topic.Tun, "TUN 严格路由异常"), (Topic.Routing, "分流/IPv6 偏移"),
        (Topic.Region, "系统时区偏移"), (Topic.WebRtc, "WebRTC 策略缺失"),
        (Topic.Geo, "本机规则库缺失"), (Topic.Baseline, "首次恢复点缺失")
    ];

    public static OverviewStatus Read(LocalState? state, DateTimeOffset now)
    {
        if (state == null) return new([], ["本机状态"], "验收状态待核实", false, false, false, false);
        var summary = Health.Summarize(state, now).ToDictionary(f => f.Topic);
        var changed = new List<string>();
        var unknown = new List<string>();
        foreach (var (topic, problem) in Checks)
        {
            if (!summary.TryGetValue(topic, out var finding) || finding.Priority == Priority.Unknown)
                unknown.Add(new Finding(topic, Priority.Unknown).Title);
            else if (finding.Priority != Priority.Good) changed.Add(problem);
        }

        var last = state.Last;
        bool pending = state.Pending.Length != 0;
        var history = summary.GetValueOrDefault(Topic.History)?.Priority;
        bool full = history == Priority.Historical && !pending;
        bool quick = last?.Coverage() == Coverage.Connectivity;
        bool failed = history == Priority.Bad;
        string label = pending ? (state.Pending.Contains(Topic.Drill) ? "TUN 演练待恢复" : "操作待恢复") :
            !state.Configured ? "未配置" :
            !Health.IsFresh(state, now) ? "验收状态待核实" :
            last == null ? "本次配置未验收" :
            last.At < state.AppliedAt ? "本次配置未验收，历史记录早于本次配置" :
            last.Revision != state.Revision ? "本次配置未验收，配置或规则已变化" :
            last.Version != Audit.Version ? "旧版记录，范围待核对" :
            last.At > now || last.Simulated != state.Simulated ? "验收记录待核实" :
            failed ? (quick ? "快速连通性检查未通过" : "验收未通过") :
            history == Priority.Warning ? "上次完整验收超过 24 小时" :
            full ? "完整网络验收通过" :
            quick && last.Passed(state.Revision, Audit.Version, state.Simulated) ?
                "连通性检查通过，不代表完整网络验收" : "网络未验收，证据不完整或待核实";
        return new(changed.ToArray(), unknown.ToArray(), label, full, failed, quick, pending);
    }

    public static string PreviousFull(LocalState state, DateTimeOffset now)
    {
        if (state.Last?.Coverage() != Coverage.Connectivity || state.LastFull is not { } full ||
            full.Coverage() != Coverage.Full || full.Simulated != state.Simulated || full.At > now) return "";
        string result = full.Version != Audit.Version || full.Revision != state.Revision || full.At < state.AppliedAt
            ? "早于当前版本或配置" : !full.Passed(state.Revision, Audit.Version, state.Simulated) ? "未通过" :
            now - full.At > TimeSpan.FromDays(1) ? "历史通过，已超过 24 小时" : "历史通过";
        return $"上次完整验收 {full.At.LocalDateTime:MM-dd HH:mm} · {full.Version} · {result}";
    }
}
