using static NetworkManager.Core.Maintenance.GistLink;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Maintenance;

public sealed record DeviceSource(string Scope, Request Input, GeoData? Geo, bool Active = true)
{
    public static DeviceSource FromPlan(string directory, string uid, Request input, GeoData? geo, bool active)
    {
        Need(!string.IsNullOrWhiteSpace(directory) && Clean(uid));
        string scope = Digest(new[] { Path.GetFullPath(directory), uid, Topology.Resolve(input).Node });
        return new(scope, input, geo, active);
    }
    public string Version(string file) => Digest(new { Scope, Input, Geo = file == Ios ? Geo : null, format = 5 });
    public override string ToString() => "[device source]";
}
public sealed record Stamp(string Revision, DateTimeOffset At, bool Failed);
public sealed record Binding(string Page, string Alias, string[] Platforms, bool Auto, Dictionary<string, Stamp> Results)
{
    public override string ToString() => "[local binding]";
}
public sealed partial class Sync(string root, Remote remote, Func<DeviceSource> current)
{
    string FileFor(string scope) => Files.Child(root, "binding-" + Digest(scope) + ".json");
    public static bool IsEnabled(string root)
    {
        var path = Files.Child(root, "sync-global.json");
        return !Files.Exists(path) || Files.Read(path)["enabled"]!.GetValue<bool>();
    }
    public static void SetEnabled(string root, bool enabled)
    {
        var journal = new Journal(root);
        using var lease = journal.Enter();
        journal.Available();
        Files.Save(Files.Child(root, "sync-global.json"), new { enabled });
    }
    public bool Global
    {
        get => IsEnabled(root);
        set => SetEnabled(root, value);
    }
    public Binding? Get(string scope) => Files.Exists(FileFor(scope)) ? Files.Read(FileFor(scope)).Deserialize<Binding>() : null;
    public static string BindingRevision(Binding? value) => Digest(value);
    public DeviceSource Preview() => current();
    public Task<GistLink[]> Find(CancellationToken stop) => remote.Find(stop);
    public void Manage(DeviceSource preview, Binding expected, bool? enable)
    {
        var journal = new Journal(root);
        using var lease = journal.Enter();
        journal.Available();
        Need(preview.Active && Digest(current()) == Digest(preview) &&
            Digest(Get(preview.Scope)) == Digest(expected));
        if (enable == null) UnbindCore(preview.Scope);
        else AuthorizeCore(preview.Scope, enable.Value);
    }
    void AuthorizeCore(string scope, bool enabled)
    {
        var b = Get(scope) ?? throw new InvalidDataException();
        Files.Save(FileFor(scope), b with { Auto = enabled });
    }
    void UnbindCore(string scope) => File.Delete(FileFor(scope));
    public void Authorize(string scope, bool enabled)
    {
        using var lease = new Journal(root).Enter();
        AuthorizeCore(scope, enabled);
    }
    public void Unbind(string scope)
    {
        using var lease = new Journal(root).Enter();
        UnbindCore(scope);
    }
    static string Render(DeviceSource source, string file, string alias) => file switch
    {
        Android => Mobile.Export(source.Input),
        Ios => Iphone.Build(Mobile.Profile(source.Input), source.Geo ?? throw new InvalidDataException(), alias).Text,
        _ => throw new InvalidDataException()
    };
    static void Validate(DeviceSource source, string[] files)
    {
        Need(source.Active && Clean(source.Scope) && files.Length is 1 or 2 && files.Distinct().Count() == files.Length &&
            files.All(f => f is Android or Ios));
    }
    public async Task<Binding> Publish(DeviceSource preview, string[] platforms, GistLink? link, bool confirmed,
        PrivateUpload? upload = null, CancellationToken stop = default, bool? autoSync = null,
        string? expectedBindingRevision = null)
    {
        using var lease = new Journal(root).Enter();
        new Journal(root).Available();
        Validate(preview, platforms);
        string revision = Digest(preview);
        Need(confirmed && Digest(current()) == revision);
        var old = Get(preview.Scope);
        void CheckBinding(Binding? binding) =>
            Need(expectedBindingRevision == null || BindingRevision(binding) == expectedBindingRevision,
                "本机绑定已变化，请刷新后重新确认同步目标。");
        CheckBinding(old);
        bool same = old != null && old.Page == link?.Page;
        var alias = (link == null ? null : await remote.Inspect(link, platforms.Contains(Ios), stop)) ??
            (same ? old!.Alias : Guid.NewGuid().ToString("N")[..12]);
        var files = new JsonObject();
        foreach (var platform in platforms) files[platform] = new JsonObject { ["content"] = Render(preview, platform, alias) };
        if (upload != null) files[upload.FileName] = new JsonObject { ["content"] = upload.Checked() };
        Need(revision == Digest(current()));
        CheckBinding(Get(preview.Scope));
        var result = await remote.Send(link, files, stop);
        bool enableAuto = autoSync ?? (same && old!.Auto && platforms.All(old.Platforms.Contains));
        var binding = new Binding(result.Page, alias, platforms, enableAuto,
            platforms.ToDictionary(f => f, f => new Stamp(preview.Version(f), DateTimeOffset.UtcNow, false)));
        Files.Save(FileFor(preview.Scope), binding);
        return binding;
    }
    // Called under the rule job lease. Private configuration is always manual.
    public async Task AfterRules(CancellationToken stop)
    {
        if (!Global) return;
        var source = current();
        if (!source.Active || Get(source.Scope) is not { Auto: true } b) return;
        Validate(source, b.Platforms);
        var link = new GistLink(b.Page);
        bool failed = false;
        foreach (string file in b.Platforms)
        {
            var rev = source.Version(file);
            if (b.Results.TryGetValue(file, out var stamp) && stamp.Revision == rev && !stamp.Failed) continue;
            var expected = Digest(b);
            bool error = false;
            try
            {
                var alias = await remote.Inspect(link, file == Ios, stop);
                if (alias != null) b = b with { Alias = alias };
                var text = Render(source, file, b.Alias);
                var now = current();
                Need(now.Active && now.Scope == source.Scope && now.Version(file) == rev && Global && Digest(Get(source.Scope)) == expected);
                await remote.Send(link, new() { [file] = new JsonObject { ["content"] = text } }, stop);
            }
            catch { error = failed = true; }
            Need(Digest(Get(source.Scope)) == expected);
            b.Results[file] = new(rev, DateTimeOffset.UtcNow, error);
            Files.Save(FileFor(source.Scope), b);
        }
        Need(!failed, "部分设备同步失败，下次重试");
    }
}
