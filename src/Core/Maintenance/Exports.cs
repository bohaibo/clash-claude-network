using static NetworkManager.Core.Maintenance.GistLink;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Maintenance;

public sealed partial class Sync
{
    public string Export(DeviceSource source, string[] files)
    {
        Validate(source, files);
        string revision = Digest(source);
        Need(Digest(current()) == revision);
        string id = Guid.NewGuid().ToString("N");
        var content = files.ToDictionary(f => f, f => Render(source, f, Get(source.Scope)?.Alias ?? id[..12]));
        Need(Digest(current()) == revision);
        string dir = Folder(id);
        Directory.CreateDirectory(dir);
        foreach (var pair in content) Files.Atomic(Files.Child(dir, pair.Key), Encoding.UTF8.GetBytes(pair.Value), false);
        Files.Save(Files.Child(dir, "index.json"), new { revision, files = content.ToDictionary(x => x.Key, x => Digest(x.Value)) });
        Prune(id);
        return id;
    }
    string Folder(string id)
    {
        Need(Regex.IsMatch(id, @"\A[0-9a-f]{32}\z"));
        return Files.Child(root, "mobile-exports/" + id);
    }
    public string Read(string id, string file)
    {
        Need(file is Android or Ios);
        var dir = Folder(id);
        var doc = Files.Read(Files.Child(dir, "index.json"));
        var source = current();
        Need(source.Active && doc.Str("revision") == Digest(source));
        var text = File.ReadAllText(Files.Child(dir, file));
        Need(Digest(text) == doc.Obj("files").Str(file));
        return text;
    }
    public void Prune(string keep, int count = 3)
    {
        Need(count >= 1 && Files.Exists(Folder(keep)));
        var folders = new DirectoryInfo(Files.Child(root, "mobile-exports")).GetDirectories()
            .Where(d => Regex.IsMatch(d.Name, @"\A[0-9a-f]{32}\z") && d.Name != keep && !d.Attributes.HasFlag(FileAttributes.ReparsePoint));
        foreach (var folder in folders.OrderByDescending(d => d.CreationTimeUtc).Skip(count - 1))
        {
            var entries = folder.GetFileSystemInfos();
            if (entries.Any(e => e.Name is not (Android or Ios or "index.json") ||
                (e.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)) continue;
            if (!entries.Any(e => e.Name == "index.json")) continue;
            var index = Files.Read(Files.Child(folder.FullName, "index.json")).Obj("files");
            if (index.Count != entries.Length - 1 || !entries.Where(e => e.Name != "index.json").All(e => Digest(File.ReadAllText(e.FullName)) == index.Str(e.Name))) continue;
            foreach (var entry in entries) File.Delete(Files.Child(folder.FullName, entry.Name));
            Directory.Delete(folder.FullName);
        }
    }
}
