using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using NetworkManager.Core;
using NetworkManager.Core.Diagnostics;
using NetworkManager.Core.Recovery;

namespace NetworkManager;

internal static class JobDisplay
{
    internal static string Label(ApplyStage stage) => stage switch
    {
        ApplyStage.Preflight => "检查客户端与系统环境",
        ApplyStage.Compile => "生成并校验配置",
        ApplyStage.Baseline => "核对恢复基线与快照",
        ApplyStage.Guard => "准备客户端与恢复看护",
        ApplyStage.Client => "加载并写入客户端配置",
        ApplyStage.System => "应用系统设置",
        ApplyStage.Firewall => "配置防火墙与重启客户端",
        ApplyStage.Verify => "复核本机配置",
        ApplyStage.Publish => "提交配置记录",
        ApplyStage.Acceptance => "执行网络验收",
        _ => throw new InvalidDataException()
    };

    internal static string Label(Step step) => step switch
    {
        Step.RemoveSchedule => "移除定时规则更新任务",
        Step.Firewall => "恢复防火墙规则与出站策略",
        Step.WebRtc => "恢复浏览器 WebRTC 策略",
        Step.Location => "恢复系统定位策略",
        Step.RegionTime => "恢复国家、地区与自动校时",
        Step.ServiceStartup => "恢复 Clash 服务启动方式",
        Step.Ipv6 => "恢复系统与网卡 IPv6 设置",
        Step.LegacyRegion => "恢复系统时区与区域格式",
        Step.Languages => "恢复用户语言列表",
        Step.Environment => "恢复代理环境变量",
        Step.Proxy => "恢复 Windows 系统代理",
        Step.WinHttp => "恢复 WinHTTP 代理",
        Step.ApplicationProxies => "恢复 Git / npm / Docker 代理",
        Step.StopClient => "安全停止客户端以写回文件",
        Step.Write => "还原客户端配置文件",
        Step.Remove => "清理托管生成文件",
        Step.DisableBypass => "关闭全部临时直连分组",
        Step.StartClient => "重启 Clash 客户端",
        Step.ConfirmRuntime => "确认客户端与路由已恢复",
        _ => "执行恢复步骤"
    };

    internal static string Duration(TimeSpan span) => span.TotalSeconds < 60
        ? $"{Math.Max(0, (int)span.TotalSeconds)} 秒" : $"{(long)span.TotalMinutes} 分 {span.Seconds} 秒";

    internal static string Reason(JobFailure failure) => failure switch
    {
        JobFailure.Timeout => "阶段超时或被取消",
        JobFailure.Access => "访问被拒绝，请检查权限",
        JobFailure.Validation => "输入或状态校验未通过",
        JobFailure.File => "文件或本地通信读写失败",
        JobFailure.Network => "网络请求失败",
        JobFailure.Other => "执行异常，请稍后重试或检查恢复状态",
        _ => ""
    };

    internal static string Summary(Job job, out bool failed)
    {
        var name = job.Action switch
        {
            Operation.Apply => "一键配置", Operation.Restore => "还原配置", Operation.Snapshot => "手动快照",
            Operation.Supplement => "补充配置", Operation.Reconfigure => "重新配置", Operation.Audit => "完整验收",
            Operation.Verify => "快速验证", Operation.UpdateRules => "规则更新", Operation.RecoverRules => "规则恢复",
            Operation.RecoverSettings => "设置恢复", Operation.RecoverDrill => "演练恢复", _ => "任务"
        };
        var state = job.Resolve(DateTimeOffset.UtcNow, _ => job.Worker.Alive());
        failed = state is JobState.Failed or JobState.Interrupted ||
            job.Detail is JobDetail.AcceptanceFailed or JobDetail.SyncFailed or JobDetail.ClientRestart or JobDetail.RecoveryPending;
        if (job.Detail is JobDetail.NeedsReview or JobDetail.Skipped) failed = false;
        string result = job.Detail switch
        {
            JobDetail.AcceptanceFailed => "验收未通过", JobDetail.RecoveryPending => "恢复状态待核实",
            JobDetail.ClientRestart => "客户端重启待确认", JobDetail.SyncFailed => "同步失败",
            JobDetail.NeedsReview => "待审核", JobDetail.Skipped => "已跳过",
            _ => state switch
            {
                JobState.Success => "完成", JobState.Failed => "失败", JobState.Cancelled => "已取消",
                JobState.Running => "执行中", JobState.Interrupted => "中断", _ => "待核实"
            }
        };
        string duration = job.Finished is { } end && end >= job.Started && job.EndEvent
            ? "   ·   " + Duration(end - job.Started) : "";
        string reason = Reason(job.Failure);
        return $"{job.Started.LocalDateTime:yyyy-MM-dd HH:mm:ss}   ·   {name}{duration}   ·   {result}" +
            (reason.Length > 0 ? " · " + reason : "");
    }

    internal record Entry(string Name, DateTimeOffset? At, DateTimeOffset? End, string Status);
    internal static List<Entry> Timeline(Job job, JsonObject[] events)
    {
        var rows = new List<Entry>();
        foreach (var row in events)
        {
            var at = DateTimeOffset.TryParse(row["at"]?.ToString(), out var time) && time >= job.Started ? time : (DateTimeOffset?)null;
            string? type = row["type"]?.ToString();
            if (type == "apply-step" && Enum.TryParse<ApplyStage>(row["stage"]?.ToString(), out var stage) && Enum.IsDefined(stage))
            {
                if (rows.Count > 0 && rows[^1].Status == "running") rows[^1] = rows[^1] with { End = at, Status = "passed" };
                rows.Add(new(Label(stage), at, null, "running"));
            }
            else if (type == "restore-step" && Enum.TryParse<Step>(row["step"]?.ToString(), out var restoreStep) && Enum.IsDefined(restoreStep))
            {
                string name = Label(restoreStep);
                // Collapse consecutive file Write/Remove events into one clean row.
                if (rows.Count > 0 && rows[^1].Name == name && restoreStep is Step.Write or Step.Remove) continue;
                if (rows.Count > 0 && rows[^1].Status == "running") rows[^1] = rows[^1] with { End = at, Status = "passed" };
                rows.Add(new(name, at, null, "running"));
            }
            else if (type == "job-step")
            {
                string? label = row["label"]?.ToString();
                if (string.IsNullOrWhiteSpace(label)) continue;
                if (rows.Count > 0 && rows[^1].Status == "running") rows[^1] = rows[^1] with { End = at, Status = "passed" };
                rows.Add(new(label, at, null, "running"));
            }
            else if (type == "audit-step")
            {
                Progress? step;
                try { step = row.Deserialize<Progress>(); } catch (JsonException) { continue; }
                if (step == null || step.Id != job.Id || !Enum.IsDefined(step.Stage) || step.Status is not ("running" or "failed" or "passed")) continue;
                string name = Lab.Label(step.Stage);
                if (step.Status == "running")
                {
                    if (rows.Count > 0 && rows[^1].Status == "running" && rows[^1].Name != name)
                        rows[^1] = rows[^1] with { End = at, Status = "passed" };
                    rows.Add(new(name, at, null, "running"));
                }
                else if (rows.Count > 0 && rows[^1].Name == name)
                    rows[^1] = rows[^1] with { End = at, Status = step.Status };
                else rows.Add(new(name, null, at, step.Status));
            }
        }
        if (rows.Count > 0 && job.EndEvent && rows[^1].Status == "running")
            rows[^1] = rows[^1] with { End = job.Finished, Status = job.Cancelled ? "cancelled" :
                job.Exit == 0 && job.Detail == JobDetail.None ? "passed" : "stopped" };
        return rows;
    }
    internal static string Line(Entry row, DateTimeOffset? now)
    {
        var mark = row.Status switch { "passed" => "✓", "failed" => "× 未通过", "stopped" => "停在",
            "cancelled" => "已取消", _ => now == null ? "最后记录" : "●" };
        var end = row.End ?? (row.Status == "running" ? now : null);
        var elapsed = row.At is { } start && end is { } finish && finish >= start ? "   ·   " + Duration(finish - start) : "";
        return $"{mark}  {row.Name}{elapsed}";
    }

    // Only fixed labels, states and times may go to the clipboard.
    internal static string SafeLog(Job job, JsonObject[] events) =>
        string.Join("\n", new[] { Summary(job, out _) }.Concat(Timeline(job, events).Select(r => Line(r, null))));
}
