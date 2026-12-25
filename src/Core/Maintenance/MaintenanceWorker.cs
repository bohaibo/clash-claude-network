using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Maintenance;

// Host wiring is explicit: no environment discovery or remote calls at construction.
public sealed class MaintenanceWorker(string root, TaskSettings settings, IRuleFiles files, Downloads http, Sync devices)
{
    readonly RuleJob rules = new(root, new RuleFiles(root, files), http.Rules, devices.AfterRules);
    public Task<UpdateResult> Manual(string? approval, CancellationToken stop) => rules.Run(false, approval, stop);
    public void RecoverRules(Guid id) => rules.Recover(id);
    public async Task<int> Scheduled(CancellationToken stop)
    {
        Schedule requested;
        try
        {
            requested = Schedule.Load(root);
            if (requested.Mode != "scheduled") return 2;
            if (!settings.Matches(requested))
            {
                RecordScheduledFailure(root, "定时规则更新 · 计划任务与设置不一致，请重新保存定时设置", 2, Diagnostics.JobFailure.Validation);
                return 2;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            int failure = ex switch { OperationCanceledException => 7, IOException => 8, _ => 1 };
            var failureReason = ex switch
            {
                OperationCanceledException => Diagnostics.JobFailure.Timeout,
                IOException => Diagnostics.JobFailure.File,
                InvalidDataException or JsonException => Diagnostics.JobFailure.Validation,
                _ => Diagnostics.JobFailure.Other
            };
            RecordScheduledFailure(root, "定时规则更新 · 无法核对本地配置或计划任务，请检查文件与任务注册状态", failure, failureReason);
            return failure;
        }

        var history = new Diagnostics.JobHistory(root);
        var jobId = Guid.NewGuid();
        bool logged = false;
        try
        {
            history.Begin(jobId, Operation.UpdateRules, DateTimeOffset.UtcNow, true);
            logged = true;
        }
        catch { /* Diagnostic failures must not block scheduled updates. */ }

        int code = 1;
        string summary = "定时规则更新 · 执行失败";
        var failureKind = Diagnostics.JobFailure.None;
        try
        {
            using var heartbeat = logged ? history.KeepAlive(jobId) : null;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(stop);
            budget.CancelAfter(TimeSpan.FromMinutes(3.5));
            requested = Schedule.Load(root);
            if (requested.Mode != "scheduled" || !settings.Matches(requested))
            {
                code = 2;
                failureKind = Diagnostics.JobFailure.Validation;
                summary = "定时规则更新 · 定时设置已变更，已跳过";
                return code;
            }
            var result = await rules.Run(true, null, budget.Token);
            (code, summary) = result switch
            {
                { Ticket: not null } => (4, "定时规则更新 · 规则变化幅度较大，已暂停等待人工确认"),
                { State: "关联已变化" } => (5, "定时规则更新 · 当前订阅关联已变化，已跳过"),
                { SyncFailed: true } => (6, "定时规则更新 · 规则已更新，但多设备 Gist 同步失败"),
                _ => (0, $"定时规则更新 · {result.State}")
            };
            return code;
        }
        catch (OperationCanceledException)
        {
            code = 7;
            failureKind = Diagnostics.JobFailure.Timeout;
            summary = "定时规则更新 · 执行超时或已取消";
            return code;
        }
        catch (InvalidDataException ex) when (RuleDownload.IsError(ex))
        {
            code = 1;
            failureKind = Diagnostics.JobFailure.Network;
            summary = "定时规则更新 · 规则下载失败或超时";
            return code;
        }
        catch (IOException)
        {
            code = 8;
            failureKind = Diagnostics.JobFailure.File;
            summary = "定时规则更新 · 本地文件或锁被占用";
            return code;
        }
        catch (InvalidDataException ex)
        {
            code = 1;
            failureKind = Diagnostics.JobFailure.Validation;
            summary = ex.Message switch
            {
                "首次迁移需手动更新" => "定时规则更新 · 首次来源迁移需手动更新",
                "私有域或 LAN 发生变化" => "定时规则更新 · 私有域或 LAN 规则发生变化，已阻止发布",
                "新增过宽覆盖，禁止发布" => "定时规则更新 · 新增过宽网段覆盖，已阻止发布",
                "来源记录不足，停止发布" => "定时规则更新 · 规则来源记录不足，已停止发布",
                "保护策略变化，需重新配置" => "定时规则更新 · 保护策略变化，需重新配置",
                "订阅、脚本或缓存已变化，请重新检查" => "定时规则更新 · 订阅、脚本或缓存已变化，请重新检查",
                _ => "定时规则更新 · 校验未通过"
            };
            return code;
        }
        catch
        {
            code = 1;
            failureKind = Diagnostics.JobFailure.Other;
            summary = "定时规则更新 · 执行失败";
            return code;
        }
        finally
        {
            if (logged) FinalizeScheduledLog(root, history, jobId, code, summary, failureKind);
        }
    }

    internal static void RecordScheduledFailure(string root, string summary, int code, Diagnostics.JobFailure failure = Diagnostics.JobFailure.None)
    {
        try
        {
            var history = new Diagnostics.JobHistory(root);
            var jobId = Guid.NewGuid();
            history.Begin(jobId, Operation.UpdateRules, DateTimeOffset.UtcNow, true);
            FinalizeScheduledLog(root, history, jobId, code, summary, failure);
        }
        catch { /* Diagnostic failures must not mask the original error. */ }
    }

    static void FinalizeScheduledLog(string root, Diagnostics.JobHistory history, Guid jobId, int code, string summary, Diagnostics.JobFailure failure = Diagnostics.JobFailure.None)
    {
        try
        {
            string line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}  {summary}";
            string jobDir = Directory.CreateDirectory(Files.Child(root, "gui/jobs/" + jobId.ToString("N"))).FullName;
            Files.Atomic(Files.Child(jobDir, "console.log"), Encoding.UTF8.GetBytes(line));
            history.Write(jobId, new { type = "scheduled-result", code, summary });
            if (code is not (0 or 6))
            {
                string errorDir = Directory.CreateDirectory(Files.Child(root, "errors/" + jobId.ToString("N"))).FullName;
                Files.Atomic(Files.Child(errorDir, "error.log"), Encoding.UTF8.GetBytes(line));
            }
        }
        catch { /* Diagnostic failures must not change the scheduled exit code. */ }
        try { history.End(jobId, success: code is 0 or 6, cancelled: code == 7,
            detail: code switch { 4 => Diagnostics.JobDetail.NeedsReview, 5 => Diagnostics.JobDetail.Skipped,
                6 => Diagnostics.JobDetail.SyncFailed, _ => Diagnostics.JobDetail.None },
            failure: failure); }
        catch { /* A failed log write must not retry the update. */ }
    }
}

public sealed class ImportSources(string root)
{
    string FileName => Files.Child(root, "gist-import-sources.json");
    JsonObject Rows() => Files.Exists(FileName) ? Files.Read(FileName) : new();
    public GistLink Saved(string uid)
    {
        var row = Rows().Obj(Files.Leaf(uid));
        return new GistLink(row.Str("url"));
    }
    public void Record(string uid, GistLink link, IReadOnlySet<string> live)
    {
        Need(live.Contains(Files.Leaf(uid)));
        var rows = Rows();
        foreach (string old in rows.Select(x => x.Key).Where(k => !live.Contains(k)).ToArray()) rows.Remove(old);
        rows[uid] = new JsonObject { ["url"] = link.Page, ["updated_at"] = DateTimeOffset.UtcNow.ToString("O") };
        Files.Save(FileName, rows);
    }
}
