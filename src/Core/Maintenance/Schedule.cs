using System.Security.Principal;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Maintenance;

public sealed record Schedule(string Mode = "scheduled", string Time = "13:00", int Days = 1)
{
    public static Schedule FromFields(string time, string days)
    {
        Need(Regex.IsMatch(days, @"\A[0-9]{1,3}\z"));
        return new Schedule("scheduled", time, int.Parse(days, System.Globalization.CultureInfo.InvariantCulture)).Checked();
    }
    public Schedule Checked()
    {
        Need(Mode is "manual" or "scheduled" && Days is >= 1 and <= 365 &&
            Regex.IsMatch(Time, @"\A(?:[01][0-9]|2[0-3]):[0-5][0-9]\z"), "时间或间隔无效");
        return this;
    }
    public static Schedule Load(string root)
    {
        var path = Files.Child(root, "ui-settings.json");
        if (!Files.Exists(path)) return new();
        var doc = Files.Read(path);
        Need(doc["update"] is JsonObject && (doc["version"] == null || doc["version"]!.GetValue<int>() is 1 or 2));
        var update = doc.Obj("update");
        var days = update.ContainsKey("days") ? update["days"]?.ToString() : "1";
        Need(Regex.IsMatch(days ?? "", @"\A[0-9]{1,3}\z"));
        return new Schedule(update.Str("mode"), update.ContainsKey("time") ? update.Str("time") : "13:00", int.Parse(days!)).Checked();
    }
    public byte[] Encode() => JsonSerializer.SerializeToUtf8Bytes(new { version = 2, update = new { mode = Mode, time = Time, days = Days } });
}

public record Registration(string Sid, string Exe, string Arguments, string Start, int Days, bool Enabled = true,
    bool Interactive = true, bool Elevated = true, bool Daily = true, bool Single = true);
public sealed record TaskBackup(string Xml, string Access)
{
    public override string ToString() => "[task definition]";
}
public interface ITaskArchive
{
    TaskBackup Capture(Registration expected);
    void Restore(Registration? expected, Registration original, TaskBackup backup);
}
public interface ITasks
{
    Registration? Read();
    bool Busy { get; }
    void Write(Registration? expected, Registration? value);
}
public sealed class TaskSettings(string root, string sid, string exe, ITasks tasks) : ISlots
{
    const string Settings = "ui-settings.json", Args = "--scheduled-rules";
    readonly Journal journal = new(root);
    bool Owned(Registration r) => r.Sid == sid && r.Exe == exe && r.Arguments == Args && r.Interactive && r.Elevated && r.Daily && r.Single;
    public bool Matches(Schedule wanted)
    {
        var t = tasks.Read();
        return t == null ? wanted.Mode == "manual" : Owned(t) && wanted.Mode == "scheduled" && t.Enabled &&
            t.Start.EndsWith("T" + wanted.Time + ":00", StringComparison.Ordinal) && t.Days == wanted.Days;
    }
    // Restore already owns the operation lease and its own retry journal.
    public bool RemoveForRestore()
    {
        var old = tasks.Read();
        if (old == null) return true;
        Need(Owned(old) && !tasks.Busy);
        tasks.Write(old, null);
        return tasks.Read() == null;
    }
    public void Save(Schedule value) => Commit(value);
    public void Disable() => Commit(null);
    void Commit(Schedule? requested)
    {
        using var lease = journal.Enter();
        journal.Available();
        var before = Read(Settings);
        var saved = Schedule.Load(root);
        var value = requested?.Checked() ?? saved with { Mode = "manual" };
        var old = tasks.Read();
        void Check() => Need(!tasks.Busy && tasks.Read() == old && (old == null || Owned(old)) &&
            Digest(before) == Digest(Read(Settings)), "任务归属、状态或设置已变化");
        Check();
        Registration? next = value.Mode == "manual" ? null : new(sid, exe, Args,
            DateTime.Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) + "T" + value.Time + ":00", value.Days);
        journal.Commit("task", this, new() { ["registration"] = Matches(value) ? Read("registration") : Bytes(next), [Settings] = value.Encode() }, false, Check);
    }
    public void Recover(Guid id)
    {
        using var lease = journal.Enter();
        Need(!tasks.Busy);
        journal.Recover("task", id, this);
    }
    internal TaskBackup? CaptureRegistration(byte[]? expected)
    {
        if (tasks is not ITaskArchive archive || TaskOf(expected) is not { } original) return null;
        Need(Owned(original) && !tasks.Busy && tasks.Read() == original);
        var backup = archive.Capture(original);
        Need(backup.Xml.Length is > 0 and <= 1048576 && backup.Access.Length is > 0 and <= 65536);
        return backup;
    }
    internal void RestoreRegistration(byte[]? expected, byte[]? before, TaskBackup backup)
    {
        var current = TaskOf(expected);
        var original = TaskOf(before) ?? throw new InvalidDataException();
        Need(tasks is ITaskArchive && Owned(original) && (current == null || Owned(current)) && tasks.Read() == current && !tasks.Busy);
        var archive = (ITaskArchive)tasks;
        if (current != original) archive.Restore(current, original, backup);
        Need(archive.Capture(original) == backup, "任务定义或访问权限未完整恢复");
    }
    static byte[]? Bytes(Registration? t) => t == null ? null : JsonSerializer.SerializeToUtf8Bytes(t);
    static Registration? TaskOf(byte[]? bytes) => bytes == null ? null : JsonSerializer.Deserialize<Registration>(bytes);
    public byte[]? Read(string key)
    {
        if (key == "registration") return Bytes(tasks.Read());
        Need(key == Settings);
        var path = Files.Child(root, Settings);
        return Files.Exists(path) ? File.ReadAllBytes(path) : null;
    }
    public void Replace(string key, byte[]? expected, byte[]? value)
    {
        Need(Digest(expected) == Digest(Read(key)) && !tasks.Busy);
        if (key == "registration")
        {
            var next = TaskOf(value); var old = TaskOf(expected);
            Need((next == null || Owned(next)) && (old == null || Owned(old)));
            tasks.Write(old, next);
            return;
        }
        var path = Files.Child(root, Settings);
        if (value == null) File.Delete(path); else Files.Atomic(path, value);
    }
    public void Verify(bool reload) { Need(!tasks.Busy); }
}

// Not instantiated by the preview. Dedicated name, no V1 task discovery.
internal sealed class WindowsTasks : ITasks, ITaskArchive
{
    const string Name = "NetworkManager.V2.RuleRefresh";
    readonly dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
    readonly dynamic folder;
    internal WindowsTasks()
    {
        service.Connect();
        folder = service.GetFolder(@"\");
    }
    dynamic? Find()
    {
        try { return folder.GetTask(Name); }
        catch (COMException e) when (e.HResult == unchecked((int)0x80070002)) { return null; }
        catch (FileNotFoundException) { return null; }
    }
    internal DateTime? NextRun()
    {
        try { return Find()?.NextRunTime is DateTime time && time > DateTime.Now ? time : null; }
        catch (COMException) { return null; }
    }
    public bool Busy => Find()?.State is 2 or 4;
    public Registration? Read()
    {
        dynamic? task = Find();
        if (task == null) return null;
        return Describe(task.Definition, task.Enabled);
    }
    static Registration Describe(dynamic d, bool enabled)
    {
        Need(d.Actions.Count == 1 && d.Triggers.Count == 1 && d.Actions[1].Type == 0 && d.Triggers[1].Type == 2);
        var t = d.Triggers[1]; var a = d.Actions[1];
        string rawPath = (string)a.Path;
        string path = rawPath.Length >= 2 && rawPath[0] == '"' && rawPath[^1] == '"' ? rawPath[1..^1] : rawPath;
        Need(t.Enabled && string.IsNullOrEmpty((string?)t.EndBoundary) &&
            string.IsNullOrEmpty((string?)t.Repetition.Interval) && a.WorkingDirectory == Path.GetDirectoryName(path) &&
            d.Settings.MultipleInstances == 2 && d.Settings.StartWhenAvailable && d.Settings.ExecutionTimeLimit == "PT4M" &&
            !d.Settings.DisallowStartIfOnBatteries && !d.Settings.StopIfGoingOnBatteries);
        string user = d.Principal.UserId;
        string sid = user.StartsWith("S-1-") ? user : new NTAccount(user).Translate(typeof(SecurityIdentifier)).Value;
        return new(sid, path, a.Arguments, t.StartBoundary, (int)t.DaysInterval, enabled,
            d.Principal.LogonType == 3, d.Principal.RunLevel == 1);
    }
    public TaskBackup Capture(Registration expected)
    {
        dynamic task = Find() ?? throw new InvalidDataException();
        Need(Describe(task.Definition, task.Enabled) == expected);
        var backup = new TaskBackup(task.Xml, task.GetSecurityDescriptor(4));
        Need(!Busy && Read() == expected);
        return backup;
    }
    public void Restore(Registration? expected, Registration original, TaskBackup backup)
    {
        Need(original.Sid == WindowsIdentity.GetCurrent().User!.Value && original.Elevated && original.Interactive);
        var definition = service.NewTask(0);
        definition.XmlText = backup.Xml;
        Need(Describe(definition, definition.Settings.Enabled) == original && Read() == expected && !Busy);
        // Restore the DACL with the definition so there is no window with default permissions.
        folder.RegisterTaskDefinition(Name, definition, expected == null ? 2 : 4, original.Sid, null, 3, backup.Access);
        Need(Capture(original) == backup);
    }
    public void Write(Registration? expected, Registration? value)
    {
        Need(!Busy && Read() == expected);
        if (value == null) { if (expected != null) folder.DeleteTask(Name, 0); return; }
        Need(value.Sid == WindowsIdentity.GetCurrent().User!.Value);
        var d = service.NewTask(0);
        d.Principal.UserId = value.Sid; d.Principal.LogonType = 3; d.Principal.RunLevel = 1;
        d.Settings.Enabled = value.Enabled; d.Settings.MultipleInstances = 2;
        d.Settings.StartWhenAvailable = true; d.Settings.ExecutionTimeLimit = "PT4M";
        d.Settings.DisallowStartIfOnBatteries = false; d.Settings.StopIfGoingOnBatteries = false;
        var t = d.Triggers.Create(2);
        t.StartBoundary = value.Start; t.DaysInterval = (short)value.Days;
        var a = d.Actions.Create(0);
        a.Path = value.Exe.Any(char.IsWhiteSpace) ? "\"" + value.Exe + "\"" : value.Exe;
        a.Arguments = value.Arguments;
        a.WorkingDirectory = Path.GetDirectoryName(value.Exe);
        Need(Read() == expected && !Busy);
        folder.RegisterTaskDefinition(Name, d, expected == null ? 2 : 4, value.Sid, null, 3, $"D:(A;;FA;;;SY)(A;;FA;;;BA)(A;;GRGX;;;{value.Sid})");
    }
}
