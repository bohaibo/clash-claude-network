using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Integration;

public enum HostMode { Operation, Firewall, Reconfigure, Drill, Scheduled, Update, Check, Bypass, BypassCleanup, Schedule }
public sealed record HostMessage(HostMode Mode, Identity Parent, ActionRequest? Action = null,
    Selection? Choice = null, string? Uid = null, string? Approval = null, Guid? Token = null, string? SourceRevision = null,
    Maintenance.PrivateGroup[]? Groups = null, Maintenance.Schedule? Schedule = null)
{
    public override string ToString() => Mode.ToString();
    public void CheckRevision(string actual) =>
        Need(SourceRevision != null && SourceRevision == actual, "订阅或配置已变化，请重新选择并核对。");
    public bool NeedsAdmin()
    {
        Need(Parent is { Pid: > 0, Birth: > 0 } && Enum.IsDefined(Mode));
        if (Mode == HostMode.Bypass)
        {
            Need(Action == null && Choice == null && Uid == null && Approval == null && !Token.HasValue &&
                Groups != null && Schedule == null && SourceRevision is { Length: 64 } && SourceRevision.All(char.IsAsciiHexDigitLower));
            return true;
        }
        if (Mode == HostMode.BypassCleanup)
        {
            Need(Action == null && Choice == null && Uid == null && Approval == null && !Token.HasValue &&
                Groups == null && Schedule == null && SourceRevision is { Length: 64 } && SourceRevision.All(char.IsAsciiHexDigitLower));
            return true;
        }
        if (Mode == HostMode.Schedule)
        {
            Need(Action == null && Choice == null && Uid == null && Approval == null && !Token.HasValue &&
                Groups == null && SourceRevision == null && Schedule != null);
            _ = Schedule!.Checked();
            return true;
        }
        if (Mode == HostMode.Scheduled)
        {
            Need(Action == null && Choice == null && Uid == null && Approval == null && !Token.HasValue &&
                Groups == null && SourceRevision == null && Schedule == null);
            return true;
        }
        Need(Groups == null && Schedule == null);
        bool watch = Mode is HostMode.Firewall or HostMode.Reconfigure or HostMode.Drill;
        Need(watch == Token.HasValue && Token != Guid.Empty);
        Need((Mode == HostMode.Operation) == (Action != null));
        Need((Action?.Action == Operation.Apply) == (Choice != null));
        Need((Choice != null) == (Uid != null));
        if (Uid != null) Files.Leaf(Uid);
        Need((Choice != null) == (SourceRevision != null));
        if (SourceRevision != null) Need(SourceRevision.Length == 64 && SourceRevision.All(char.IsAsciiHexDigitLower));
        Need((Action?.Action == Operation.Restore) == (Approval != null));
        if (Approval != null) Need(Approval.Length == 64 && Approval.All(char.IsAsciiHexDigitLower));
        return watch || Action?.Validate() == WorkerRole.Administrator;
    }
}

public static class HostProtocol
{
    static readonly System.Text.Json.JsonSerializerOptions Incoming = new()
    {
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };
    public static HostMessage Decode(ReadOnlySpan<byte> payload)
    {
        Need(payload.Length is > 0 and <= 1024 * 1024);
        try
        {
            var message = System.Text.Json.JsonSerializer.Deserialize<HostMessage>(payload, Incoming) ?? throw new InvalidDataException();
            _ = message.NeedsAdmin();
            return message;
        }
        catch (System.Text.Json.JsonException) { throw new InvalidDataException("工作进程消息无效"); }
    }
    // The offline package never accepts live work, even with hand-crafted command lines.
    public static bool Live =>
#if NETWORK_MANAGER_LIVE
        true;
#else
        false;
#endif
    public static string? Background(string[] args) => args switch
    {
        ["--scheduled-rules"] => "rules",
        ["--silent-update"] => "software",
        _ => null
    };

    public static bool Authorize(HostMessage message, Identity peer, bool parentElevated, bool elevated)
        => RolesMatch(message, peer, parentElevated, elevated) && (Live || message.Mode == HostMode.Check);

    public static bool RolesMatch(HostMessage message, Identity peer, bool parentElevated, bool elevated)
    {
        bool needs = message.NeedsAdmin();
        bool supervisor = message.Mode is HostMode.Firewall or HostMode.Reconfigure or HostMode.Drill;
        return message.Parent == peer &&
            needs == elevated && supervisor == parentElevated && message.Mode is not (HostMode.Scheduled or HostMode.Update);
    }
}
