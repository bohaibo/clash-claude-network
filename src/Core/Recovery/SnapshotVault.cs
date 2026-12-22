using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static NetworkManager.Core.Recovery.Files;

namespace NetworkManager.Core.Recovery;

public sealed record Owner(string Computer, string Sid, string ClientRoot);
public sealed record Capture(Dictionary<string,byte[]> Client, Dictionary<string,byte[]> Records,
    bool Configured = false, string? Node = null);
public sealed record Verified(string Id, string Kind, string Time, string? Node,
    Dictionary<string,byte[]> Client, Dictionary<string,byte[]> Records, string Fingerprint)
{
    public bool SystemRecorded => Records.ContainsKey("system.json");
}
public sealed record SnapshotInfo(string Id, string Kind, string Time, bool SystemRecorded,
    bool Default, bool Protected, bool Valid);

// The caller supplies a detached file image. No live client or OS adapter exists here.
public sealed partial class SnapshotVault
{
    private readonly LocalStore store;
    private readonly Owner owner;
    private string Root => store.Root;
    private string Points => Child(Root,"snapshots");
    private string Pin => Child(Root,"baseline-selection.json");
    private string Plan => Child(Root,"plan.json");
    private string Anchor => Child(Root,"first-point.json");
    private string Point(string id) => Child(Points, Leaf(id));

    public SnapshotVault(LocalStore store, Owner owner)
    {
        this.store = store;
        this.owner = owner;
        Require(!string.IsNullOrWhiteSpace(owner.Computer) && !string.IsNullOrWhiteSpace(owner.Sid)
            && Path.IsPathFullyQualified(owner.ClientRoot));
        using var lease = store.Acquire();
        Directory.CreateDirectory(Points);
    }

    internal static bool VolatileClient(string name) =>
        Names.Equals(Path.GetFileName(name),"singleton-instance.json") || Names.Equals(Path.GetFileName(name),"cache.db") || name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("logs/",StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("clash-verge-rev-backup/",StringComparison.OrdinalIgnoreCase);
    private static bool Runtime(string key) =>
        key is "disabled-by-apply.json" or "firewall-disabled-by-apply.json" or "client-changes.json" or "winhttp.exec.txt"
        || key.EndsWith(".tmp") || key.EndsWith(".new") || key.EndsWith(".language-new");
    private static readonly string[] Optional =
    [
        "location.json","region-time.json","webrtc-policies.json","webrtc-extensions.json","webrtc-auto-extensions.json"
    ];
    private static readonly string[] Journals = ["disabled-by-apply.json","firewall-disabled-by-apply.json","client-changes.json"];

    private string[] Ids() => Directory.EnumerateDirectories(Points).Select(p => Path.GetFileName(p)!)
        .Where(id => !id.StartsWith(".staging-",StringComparison.Ordinal) && !id.StartsWith(".removed-",StringComparison.Ordinal))
        .Select(Leaf).Order(StringComparer.Ordinal).ToArray();

    // Read a legacy single baseline only from this store. Do not relocate or touch V1.
    public string MigrateLegacy()
    {
        using var lease = store.Acquire();
        var legacy = Child(Root,"baseline");
        Require(Ids().Length == 0 && !Exists(Pin) && !Exists(Plan) && !Exists(Anchor));
        CheckTree(legacy);
        var m = Read(Child(legacy,"manifest.json"));
        var digits = new string(m.String("time").Where(char.IsAsciiDigit).Take(14).ToArray());
        Require(digits.Length == 14);
        var id = digits.Insert(8,"-");
        VerifyAt(legacy,id);
        Directory.Move(legacy,Point(id));
        return id;
    }

    private string Reference(string path)
    {
        Require(Path.IsPathFullyQualified(path));
        var id = Leaf(Path.GetFileName(path));
        Require(Names.Equals(Path.GetFullPath(path),Point(id)) && Directory.Exists(Point(id)));
        return id;
    }

    private string? Resolve()
    {
        if (Exists(Pin))
        {
            string id = Leaf(Read(Pin).String("snapshot"));
            if (Exists(Anchor)) Require(Read(Anchor).String("snapshot") == id, "First point mismatch");
            Require(Exists(Child(Point(id),"manifest.json")), "Pinned point missing");
            return id;
        }
        Require(!Exists(Anchor),"Lost baseline pointer");
        if (Exists(Plan)) return Reference(Read(Plan).String("snapshot"));
        var all = Ids();
        if (all.Length == 0) Require(!Exists(Child(Root,"baseline")), "Legacy baseline requires migration");
        return all.FirstOrDefault(id => (Read(Child(Point(id),"manifest.json"))["kind"]?.GetValue<string>() ?? "auto") == "auto")
            ?? all.FirstOrDefault(id => !WasConfigured(id));
    }

    internal static bool ContainsEnhancement(Dictionary<string,byte[]> client)
    {
        // Keep switch snapshots in the sealed backup. Only detached archive scripts
        // outside the profile index and runtime can be ignored for ownership detection.
        const string archive = "_dst_switch_snapshots";
        bool referenced = false, archivedMarker = false;
        foreach (var (key, data) in client)
        {
            if (Path.GetExtension(key).ToLowerInvariant() is not (".js" or ".yaml" or ".yml" or ".json" or ".toml")) continue;
            var path = Relative(key);
            var parts = path.Split('/');
            bool archived = parts.Length >= 3 && Names.Equals(parts[0], "profiles") && Names.Equals(parts[1], archive);
            var content = Text(data);
            if (!archived && content.Contains(archive, StringComparison.OrdinalIgnoreCase)) referenced = true;
            if (!content.Contains("PORTABLE-CLAUDE-NETWORK-V1", StringComparison.Ordinal)) continue;
            if (!archived || parts.Length != 4 || !Names.Equals(Path.GetExtension(path), ".js")) return true;
            archivedMarker = true;
        }
        return archivedMarker && (referenced || !client.ContainsKey("profiles.yaml") || !client.ContainsKey("clash-verge.yaml"));
    }

    private bool WasConfigured(string id)
    {
        var manifest=Read(Child(Point(id),"manifest.json"));
        return manifest["captured_configured"]?.GetValue<bool>()==true ||
            manifest["node"]?.GetValue<string>() is { Length: >0 } || ContainsEnhancement(VerifyCore(id).Client);
    }

    public string? Default()
    {
        using var lease = store.Acquire();
        var id = Resolve();
        if (id != null) VerifyCore(id);
        return id;
    }

    public string First(Func<Capture> capture)
    {
        using var lease = store.Acquire();
        ClearForRestore();
        Require(!Exists(Pending));
        var id = Resolve();
        if (id == null)
        {
            var image = capture();
            Require(!image.Configured && !ContainsEnhancement(image.Client), "Already managed");
            id = Create(image,"auto");
        }
        var first = VerifyCore(id);
        Require(first.SystemRecorded,"Cannot pin incomplete system snapshot");
        if (!Exists(Pin)) Save(Pin,new { version=1,snapshot=id },false);
        if (!Exists(Anchor)) Save(Anchor,new {snapshot=id, original=OriginalHash(Point(id))},false);
        return id;
    }

    public string Manual(Capture image)
    {
        using var lease = store.Acquire();
        ClearForRestore();
        Require(!Exists(Pending));
        if (Resolve() is {} established) VerifyCore(established);
        return Create(image,"manual");
    }

    private static string OriginalHash(string folder)
    {
        var m = Read(Child(folder,"manifest.json"));
        foreach (var name in new[]{"extra_sha256","incremental_sha256"})
        {
            if (m[name] is JsonObject extras)
                foreach (var key in extras.Select(p=>p.Key).Where(k=>Optional.Contains(k) || Runtime(k)).ToArray())
                    extras.Remove(key);
        }
        return Hash(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(m));
    }

    private string Create(Capture image,string kind)
    {
        Require(image.Records.ContainsKey("system.json") && image.Client.ContainsKey("profiles.yaml"));
        var stamp = DateTimeOffset.Now;
        var id = stamp.ToString("yyyyMMdd-HHmmss",System.Globalization.CultureInfo.InvariantCulture);
        if (Exists(Point(id))) id += "-" + Guid.NewGuid().ToString("N")[..8];
        var stage = Child(Points, ".staging-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            var hashes = new Dictionary<string,string>(Names);
            var extras = new Dictionary<string,string>(Names);
            foreach (var (raw,bytes) in image.Client)
            {
                var name = Relative(raw);
                if (VolatileClient(name)) continue;
                var path = Child(stage,"client/"+name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                Atomic(path,bytes,false);
                hashes.Add(name,Hash(bytes));
            }
            foreach (var (raw,bytes) in image.Records)
            {
                var name = Leaf(raw);
                Require(!Runtime(name) && !Names.Equals(name,"manifest.json"));
                Atomic(Child(stage,name),bytes,false);
                extras.Add(name,Hash(bytes));
            }
            Save(Child(stage,"manifest.json"),new {computer=owner.Computer,user_sid=owner.Sid,client_root=owner.ClientRoot,
                time=stamp.ToString("O"),kind,coverage=new {},node=image.Node,captured_configured=image.Configured,
                sha256=hashes,extra_sha256=extras},false);
            VerifyAt(stage,id);
            AtomicReplacement.Retry(() => Directory.Move(stage,Point(id)));
            return id;
        }
        catch
        {
            try
            {
                if (Exists(stage))
                {
                    CheckTree(stage);
                    AtomicReplacement.Retry(() => Directory.Delete(stage,true));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { }
            throw;
        }
    }

    // Append only newly managed items. An interrupted append cannot replace existing bytes.
    public void Supplement(string id,IReadOnlyDictionary<string,byte[]> additions)
    {
        using var lease = store.Acquire();
        ClearForRestore();
        Require(!Exists(Pending));
        var folder = Point(id);
        var path = Child(folder,"manifest.json");
        var m = Read(path);
        var extras = m["extra_sha256"]!.AsObject();
        foreach (var (name,data) in additions)
        {
            Require(Optional.Contains(name) && !extras.ContainsKey(name) && !m["sha256"]!.AsObject().ContainsKey(name));
            Json(data);
            var dest = Child(folder,name);
            if (Exists(dest)) Require(Hash(File.ReadAllBytes(dest)) == Hash(data));
        }
        VerifyCore(id, additions.Keys.ToHashSet(StringComparer.Ordinal));
        var written = new List<string>();
        try
        {
            foreach (var (name,data) in additions)
            {
                var dest = Child(folder,name);
                if (!Exists(dest))
                {
                    Atomic(dest,data,false);
                    written.Add(dest);
                }
                extras[name]=Hash(data);
            }
            VerifyAt(folder,id,null,m);
            Save(path,m);
        }
        catch
        {
            foreach (var dest in written)
                try { if (File.Exists(dest)) AtomicReplacement.Retry(() => File.Delete(dest)); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
        VerifyCore(id);
    }

    public Verified Verify(string id)
    {
        using var lease = store.Acquire();
        return VerifyCore(id);
    }

    private Verified VerifyCore(string id, HashSet<string>? pending=null)
    {
        var folder = Point(id);
        if (Exists(Anchor))
        {
            var anchor = Read(Anchor);
            if (Names.Equals(anchor.String("snapshot"),id))
                Require(anchor.String("original")==OriginalHash(folder),"First snapshot changed");
        }
        if (Exists(Plan))
        {
            var plan = Read(Plan);
            Require(Names.Equals(Path.GetFullPath(plan.String("root")),Path.GetFullPath(owner.ClientRoot)));
        }
        return VerifyAt(folder,id,pending);
    }

    private Verified VerifyAt(string folder,string id,HashSet<string>? pending=null,JsonObject? candidate=null)
    {
        CheckTree(folder);
        var m = candidate ?? Read(Child(folder,"manifest.json"));
        Require(m.String("computer")==owner.Computer && m.String("user_sid")==owner.Sid &&
                Names.Equals(Path.GetFullPath(m.String("client_root")),Path.GetFullPath(owner.ClientRoot)), "Snapshot owner mismatch");
        var kind = m["kind"]?.GetValue<string>() ?? "auto";
        Require(kind is "auto" or "manual");
        var client = new Dictionary<string,byte[]>(Names);
        var records = new Dictionary<string,byte[]>(Names);
        foreach (var key in new[]{"sha256","extra_sha256","incremental_sha256"})
        {
            if (key!="sha256" && !m.ContainsKey(key)) continue;
            foreach (var (raw,digest) in m[key]!.AsObject())
            {
                var name = Relative(raw);
                if (key=="extra_sha256" && Runtime(name)) continue;
                if (key=="incremental_sha256")
                    Require(name.StartsWith("browser-language-increments/",StringComparison.Ordinal)
                        && name.Count(c=>c=='/')==1 && name.EndsWith(".json",StringComparison.Ordinal));
                else if (key=="extra_sha256") Require(!name.Contains('/'));
                bool inClient = key=="sha256" && Exists(Child(folder,"client/"+name));
                var bytes = File.ReadAllBytes(Child(folder,inClient ? "client/"+name : name));
                Require(Hash(bytes)==digest?.GetValue<string>(),"Snapshot checksum mismatch");
                Require((inClient ? client : records).TryAdd(name,bytes));
            }
        }
        Require(client.ContainsKey("profiles.yaml"),"Missing sealed profile index");
        foreach (var key in Optional.Concat(["system.json","browser-policies-before.json","browser-languages-before.json","winhttp.txt","firewall.wfw"]))
        {
            if (Exists(Child(folder,key)) && !(pending?.Contains(key) ?? false)) Require(records.ContainsKey(key),"Unsealed system state");
        }
        foreach (var name in Journals)
        {
            var path = Child(folder,name);
            if (Exists(path)) records[name]=File.ReadAllBytes(path);
        }
        foreach (var (key,data) in records.Where(r=>r.Key.EndsWith(".json",StringComparison.OrdinalIgnoreCase)))
        {
            if (key is "disabled-by-apply.json" or "firewall-disabled-by-apply.json" || key.Contains("browser-"))
                Require(JsonNode.Parse(Text(data)) is not null);
            else Json(data);
        }
        if (records.ContainsKey("webrtc-extensions.json") || records.ContainsKey("webrtc-auto-extensions.json"))
            Require(records.ContainsKey("webrtc-policies.json"));
        try { RecoveryRecords.Validate(records); }
        catch (Exception ex) when (ex is InvalidOperationException or NullReferenceException or FormatException or ArgumentException or TimeZoneNotFoundException)
        { throw new InvalidDataException("Invalid recovery fields"); }
        var evidence = Hash(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new {m, hashes=records.ToDictionary(p=>p.Key,p=>Hash(p.Value))}));
        return new(id,kind,m.String("time"),m["node"]?.GetValue<string>(),client,records,evidence);
    }

    private HashSet<string> Protected()
    {
        var set = new HashSet<string>(Names);
        if (Resolve() is {} pinned) set.Add(pinned);
        foreach (string name in new[]{"plan.json","pending-firewall.json","reconfigure-active.json","restore-pending.json","guard-active.json","nested-firewall.json"})
        {
            var path = Child(Root,name);
            if (!Exists(path)) continue;
            var reference = Read(path);
            if (name=="reconfigure-active.json" && reference["snapshot"] is null)
            {
                var job = reference.String("id");
                Require(Regex.IsMatch(job,@"\A[a-f0-9]{32}\z"));
                reference = Read(Child(Root,"reconfigure-runs/"+job+"/job.json"));
            }
            set.Add(Reference(reference.String("snapshot")));
        }
        return set;
    }

    public IReadOnlyList<SnapshotInfo> List()
    {
        using var lease = store.Acquire();
        var first = Resolve();
        var held = Protected();
        return Ids().Reverse().Select(id => {
            try
            {
                var p = VerifyCore(id);
                return new SnapshotInfo(id,p.Kind,p.Time,p.SystemRecorded,Names.Equals(first,id),held.Contains(id),true);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                or System.Text.Json.JsonException or InvalidOperationException)
            { return new SnapshotInfo(id,"unknown","",false,false,true,false); }
        }).ToArray();
    }

    public void Delete(string id,string confirmation)
    {
        using var lease = store.Acquire();
        Require(Leaf(id)==confirmation && !Protected().Contains(id));
        ClearForRestore();
        Require(!Exists(Pending));
        VerifyCore(id);
        var folder=Point(id);
        CheckTree(folder);
        var quarantine=Child(Points,".removed-"+Guid.NewGuid().ToString("N"));
        AtomicReplacement.Retry(() => Directory.Move(folder,quarantine));
        CheckTree(quarantine);
        AtomicReplacement.Retry(() => Directory.Delete(quarantine,true));
    }
}
