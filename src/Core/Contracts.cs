using System.Text.Json;

namespace NetworkManager.Core;

public enum Operation { Apply, Restore, Snapshot, Supplement, Reconfigure, Audit, RecoverDrill, UpdateRules, RecoverRules, Verify, RecoverSettings }
public enum Decision { Unknown, NotAvailableInPreview, RequiresConfirmation }

public static class Gate
{
    public static Decision Evaluate(Operation operation) => !Enum.IsDefined(operation) ? Decision.Unknown :
        Integration.HostProtocol.Live ? Decision.RequiresConfirmation : Decision.NotAvailableInPreview;

    public static readonly (Operation Action, string Label)[] Menu =
    [
        (Operation.Apply, "完整配置"), (Operation.Restore, "指定快照恢复"),
        (Operation.Snapshot, "保存快照"), (Operation.Supplement, "补充配置"),
        (Operation.Reconfigure, "恢复并重新配置")
    ];

    public static string MenuResponse(string choice)
    {
        if (choice.Length != 1 || choice[0] < '1' || choice[0] > '5') return "无效选择，请输入 0 至 5。";
        var entry = Menu[choice[0] - '1'];
        return $"{entry.Label} · {Evaluate(entry.Action) switch
        {
            Decision.NotAvailableInPreview => "此预览版未开放系统操作，未执行。",
            Decision.RequiresConfirmation => "需要确认本机操作。",
            _ => "已拒绝。"
        }}";
    }
}

public sealed record Entry(string Id, string Title);
public static class Catalog
{
    public static IReadOnlyList<Entry> Load()
    {
        using var input = typeof(Catalog).Assembly.GetManifestResourceStream("Features")!;
        var rows = JsonSerializer.Deserialize<Entry[]>(input)!;
        if (rows.Length != 149 || rows.Select(x => x.Id).Distinct().Count() != rows.Length ||
            !rows.Select(x => x.Id[0]).Distinct().SequenceEqual("ABCDEFGHIJKLMNOPQ"))
            throw new InvalidDataException("功能索引无效");
        return Array.AsReadOnly(rows);
    }
}

public sealed class LocalStore
{
    public string Root { get; }
    private readonly object sync = new();

    public LocalStore(string install)
    {
        Root = Path.Combine(Path.GetFullPath(install), ".local");
        Directory.CreateDirectory(Root);
        Check(Root);
        // Never reuse another tool's .local directory.
        string marker = Path.Combine(Root, "network-manager-v2");
        if (!File.Exists(marker))
        {
            if (Directory.EnumerateFileSystemEntries(Root).Any())
                throw new InvalidDataException("本目录已有其他本机数据，请解压至独立的新目录。");
            using var owner = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            owner.Write("v2"u8);
        }
        Check(marker);
        if (new FileInfo(marker).Length != 2 || File.ReadAllText(marker) != "v2")
            throw new InvalidDataException("本机目录标识无效。");
    }

    private static void Check(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("本机数据目录不允许重定向。");
    }

    public FileStream Acquire()
    {
        Check(Root);
        var file = Path.Combine(Root, "operation.lock");
        if (File.Exists(file)) Check(file);
        var handle = new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try { new Maintenance.Journal(Root).Ready(); return handle; }
        catch { handle.Dispose(); throw; }
    }

    public void Save(string name, ReadOnlySpan<byte> bytes)
    {
        if (name is not ("events.log" or "self-check.json" or "window.png" or "selection-checks.json" or "diagnostics-checks.json" or "device-checks.json" or "group-checks.json" or "software-checks.json" or "window-failure.json" or "worker-failure.json" or "broker-failure.json" or "deployment-failure.json"))
            throw new ArgumentException("不支持的资料类型。");
        Check(Root);
        string target = Path.Combine(Root, name);
        try { Check(target); }
        catch (FileNotFoundException) { }
        string temp = Path.Combine(Root, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            AtomicReplacement.Retry(() => File.Move(temp, target, true));
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    public void Log(EventCode code)
    {
        // No arbitrary text, arguments, identity, addresses, or exception messages.
        try
        {
            lock (sync)
            {
                string file = Path.Combine(Root, "events.log");
                var lines = new List<string>();
                if (File.Exists(file))
                {
                    Check(file);
                    if (new FileInfo(file).Length <= 65536) lines.AddRange(File.ReadLines(file).TakeLast(199));
                }
                lines.Add($"{DateTimeOffset.UtcNow:O} {code}");
                Save("events.log", System.Text.Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n"));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
public enum EventCode { Open, Exit, CheckStarted, CheckPassed, CheckFailed, Failure }

// All callers see one in-flight result; an exception or cancellation releases the slot.
public sealed class SingleFlight<T>
{
    private readonly object sync = new();
    private Task<T>? current;
    public Task<T> Start(Func<Task<T>> run)
    {
        lock (sync)
        {
            if (current is { IsCompleted: false }) return current;
            return current = Task.Run(run);
        }
    }
}
