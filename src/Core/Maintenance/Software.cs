using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Maintenance;

public record Notice(string State, string Tag = "", string Url = "", string Notes = "");
public sealed class Software(Downloads http, string current)
{
    public const string Repository = "bohaibo/clash-claude-network";
    const string Web = "https://github.com/" + Repository + "/releases/";
    const string Api = "https://api.github.com/repos/" + Repository;
    static Version Stable(string tag)
    {
        Need(Regex.IsMatch(tag, @"\Av?(0|[1-9][0-9]*)(\.(0|[1-9][0-9]*)){2}\z"));
        return Version.Parse(tag.TrimStart('v'));
    }
    public Notice Inspect(byte[] raw)
    {
        Need(raw.Length is > 0 and <= 262144);
        var doc = Files.Json(raw);
        string tag = doc.Str("tag_name"), url = doc.Str("html_url");
        Need(doc["draft"]?.GetValue<bool>() == false && doc["prerelease"]?.GetValue<bool>() == false && url == Web + "tag/" + tag);
        string notes = doc.Str("body");
        return new(Stable(tag) > Stable(current) ? "available" : "current", tag, url, notes[..Math.Min(notes.Length, 4000)]);
    }
    public async Task<Notice> Check(CancellationToken stop)
    {
        Task<byte[]> Get(string url) => http.Read(new(url), u => u.OriginalString == url, 262144, 16, stop);
        try
        {
            var raw = await Get(Api + "/releases/latest");
            if (raw.Length != 0) return Inspect(raw);
            var repo = Files.Json(await Get(Api));
            Need(repo.Str("full_name") == Repository && repo["private"]?.GetValue<bool>() == false);
            return new("unpublished");
        }
        catch when (!stop.IsCancellationRequested) { return new("unavailable"); }
    }
    public async Task<Notice> Background(string root, bool enabled, byte[] trustedKey, ISlots install, CancellationToken stop)
    {
        var notice = await Check(stop);
        if (!enabled || notice.State != "available") return notice;
        string asset = Web + "download/" + notice.Tag + "/NetworkManager-" + Stable(notice.Tag) + "-win-x64.zip";
        Task<byte[]> Fetch(string url, int max) => http.Read(new(url), u => u.OriginalString == url ||
            u.Scheme == "https" && u.IsDefaultPort && u.UserInfo == "" &&
            u.Host is "release-assets.githubusercontent.com" or "objects.githubusercontent.com",
            max, 120, stop);
        var signature = await Fetch(asset + ".sig", 128);
        var zip = await Fetch(asset, 128_000_000);
        stop.ThrowIfCancellationRequested();
        Install(root, notice.Tag, zip, signature, trustedKey, install);
        return notice with { State = "installed" };
    }
    public static byte[] Message(string tag, byte[] archive) => Encoding.UTF8.GetBytes(
        Repository + "\nstable\nwin-x64\n" + tag + "\n" + Files.Hash(archive));
    internal static readonly string[] Required = ["NetworkManager.exe","使用说明.txt","LICENSE.txt",
        "Runtime/YamlDotNet-LICENSE.txt","Runtime/Script-LICENSE.txt","Runtime/BouncyCastle-LICENSE.md",
        "Runtime/LICENSE.txt","Runtime/THIRD-PARTY-NOTICES.txt","Runtime/Desktop-LICENSE.txt"];
    // The trust anchor is supplied by the installed build, never by the feed.
    public void Install(string root, string tag, byte[] archive, byte[] signature, byte[] trustedKey, ISlots install)
    {
        Need(Stable(tag) > Stable(current) && archive.Length is > 0 and <= 128_000_000);
        archive = archive.ToArray();
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(trustedKey, out int consumed);
        Need(consumed == trustedKey.Length && key.KeySize == 256 &&
            key.VerifyData(Message(tag, archive), signature, HashAlgorithmName.SHA256), "发行签名无效");
        using var zip = new ZipArchive(new MemoryStream(archive), ZipArchiveMode.Read);
        var entries = zip.Entries.ToDictionary(e => e.FullName, StringComparer.Ordinal);
        Need(entries.Keys.ToHashSet().SetEquals(Required.Append("SHA256SUMS.txt")) && entries.Values.Sum(e => e.Length) <= 180_000_000);
        var changes = new Dictionary<string, byte[]?>();
        foreach (var (name, entry) in entries.OrderBy(pair => pair.Key == "NetworkManager.exe"))
        {
            Need(entry.Length is > 0 and <= 128_000_000 && (entry.ExternalAttributes & 0x400) == 0 && (entry.ExternalAttributes >> 16 & 0xf000) != 0xa000);
            using var input = entry.Open();
            var bytes = new byte[entry.Length];
            input.ReadExactly(bytes);
            Need(input.ReadByte() == -1);
            changes.Add(name, bytes);
        }
        var lines = Files.Text(changes["SHA256SUMS.txt"]!).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(s => s.TrimEnd('\r')).ToArray();
        Need(lines.Length == Required.Length && Required.All(n => lines.Contains(Files.Hash(changes[n]!).ToUpperInvariant() + "  " + n)));
        var journal = new Journal(root);
        using var lease = journal.Enter();
        journal.Commit("app", install, changes, true, () => journal.Available());
    }
}
