using System.IO.Compression;
using System.Security.Cryptography;
using NetworkManager.Core.Integration;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Maintenance;

// Only synthetic inputs, in-memory task registration and isolated journal files.
public static class Preview
{
    public sealed class Tasks : ITasks
    {
        public Registration? Item;
        public bool Running;
        public bool Busy => Running;
        public Registration? Read() => Item;
        public void Write(Registration? expected, Registration? value) { Need(expected == Item); Item = value; }
    }
    public class Memory : ISlots
    {
        public Dictionary<string, byte[]> State = new();
        public bool Reject;
        public int Reloads;
        public byte[]? Read(string key) => State.GetValueOrDefault(key);
        public virtual void Replace(string key, byte[]? expected, byte[]? value)
        {
            Need(Digest(Read(key)) == Digest(expected));
            if (value == null) State.Remove(key); else State[key] = value;
        }
        public virtual void Verify(bool reload)
        {
            if (reload) Reloads++;
            if (Reject) { Reject = false; throw new InvalidDataException("模拟回读失败"); }
        }
    }
    public sealed class Client(Inventory input) : Memory, IRuleTarget
    {
        public Inventory Input = input;
        public bool WrongOrder;
        Candidate? active;
        public Inventory Capture() => Input;
        public void Validate(string id, Candidate c)
        {
            if (id == Input.Active) active = c;
            Need(c.Document.Strings("rules").Last() == "MATCH," + Group);
        }
        public override void Verify(bool reload)
        {
            base.Verify(reload);
            if (!reload || active == null || Read(Input.Active + ".yaml") is not { } bytes || Files.Text(bytes) != active.Yaml) return;
            var config = YamlCodec.Load(Files.Text(bytes));
            var map = new JsonObject();
            foreach (var n in config.Rows("proxies")) map[n.Str("name")] = n.Copy();
            map[Group] = new JsonObject { ["now"] = active.Profile.Node, ["all"] = new JsonArray(active.Profile.Node) };
            var rows = new JsonArray();
            foreach (string rule in config.Strings("rules"))
            {
                var p = rule.Split(',');
                rows.Add(new JsonObject
                {
                    ["type"] = p[0],
                    ["payload"] = p[0] switch { "MATCH" => "", "AND" => rule[4..^7], _ => p[1] },
                    ["proxy"] = p[0] switch { "MATCH" => p[1], "AND" => p[^1], _ => p[2] }
                });
            }
            if (WrongOrder) rows[0]!["proxy"] = "wrong";
            Confirmation.Verify(active, config, new JsonObject { ["proxies"] = map }, new JsonObject { ["rules"] = rows });
        }
    }
    public static Task<byte[]> Source(Uri url, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        IEnumerable<string> entries = url.Segments.Last() switch
        {
            "direct.txt" => Enumerable.Range(0, 10001).Select(i => "d" + i + ".example.cn"),
            "cncidr.txt" => Enumerable.Range(0, 3001).Select(i => $"12.{i / 256}.{i % 256}.0/24"),
            "private.txt" => Enumerable.Range(0, 31).Select(i => "p" + i + ".lan"),
            "lancidr.txt" => ["10.0.0.0/8"],
            _ => throw new InvalidDataException()
        };
        return Task.FromResult(Encoding.UTF8.GetBytes("payload:\n" + string.Join('\n', entries.Select(s => "  - '" + s + "'")) + "\n"));
    }
    public static byte[] Package(bool extra = false)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            var data = "synthetic fixture"u8.ToArray();
            foreach (string name in Software.Required)
            {
                using var entry = zip.CreateEntry(name).Open();
                entry.Write(data);
            }
            if (extra) zip.CreateEntry("../outside");
            using var sums = zip.CreateEntry("SHA256SUMS.txt").Open();
            sums.Write(Encoding.UTF8.GetBytes(string.Join('\n', Software.Required.Select(n => Files.Hash(data).ToUpperInvariant() + "  " + n))));
        }
        return stream.ToArray();
    }
    public static async Task<string> Run(string root, string section, int scenario, Schedule schedule)
    {
        var dir = Files.Child(root, "preview-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            if (section == "MN")
            {
                var input = Samples.Input(scenario);
                string yaml = Mobile.Export(input);
                var choice = Mobile.Import(Encoding.UTF8.GetBytes(yaml));
                var result = Compiler.Generate(input with { Choice = choice, Sources = [] });
                var phone = scenario % 6 is 2 or 4 ? "自动前置仅支持 Android" :
                    "iPhone 已转换，跳过正则 " + Iphone.Build(Mobile.Profile(input), new([(2, "example.invalid"), (1, "regex")], ["12.0.0.0/24"]), "123456abcdef").Skipped + " 条";
                return $"Android 已在本机重建 · {result.Profile.RegionHint} · {phone}。未上传。";
            }
            if (section == "KL")
            {
                var task = new TaskSettings(dir, "fixture", "fixture.exe", new Tasks());
                task.Save(schedule);
                Need(task.Matches(schedule));
                var next = await Bundle.Fetch(Source, default);
                var old = next with { Lists = next.Lists with { Domains = next.Lists.Domains[..(scenario is 1 or 3 ? 8000 : 10000)] } };
                var client = new Client(new("demo", "1", [new("demo", Samples.Input(0), old, "old")])) { WrongOrder = scenario == 2 };
                var job = new RuleJob(dir, client, Source);
                string mode = schedule.Mode == "manual" ? "手动" : $"每 {schedule.Days} 天 {schedule.Time}";
                try
                {
                    var update = await job.Run(schedule.Mode == "scheduled");
                    if (scenario == 3)
                    {
                        Need(update.Ticket != null);
                        update = await job.Run(false, update.Ticket);
                        Need(update.State == "已发布");
                        mode += " · 已模拟手动批准同一候选";
                    }
                    return $"{mode} · 四份样例已校验 · 域名增加 {update.Reviews[0].Domains.Added} 条 · {update.State}";
                }
                catch (InvalidDataException) when (scenario == 2 && client.Reloads == 2 && client.State.Count == 0 && new Journal(dir).Pending("rules") == null)
                { return mode + " · 检出错误规则顺序，已撤销样例发布。"; }
            }
            Need(section == "AQ");
            var app = new Software(new Downloads(), "3.0.0");
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var zip = Package();
            var signature = key.SignData(Software.Message("v3.1.0", zip), HashAlgorithmName.SHA256);
            if (scenario == 1) signature[0] ^= 1;
            var slots = new Memory { Reject = scenario == 2 };
            try { app.Install(dir, "v3.1.0", zip, signature, key.ExportSubjectPublicKeyInfo(), slots); }
            catch (InvalidDataException) when (slots.State.Count == 0 && scenario == 1 && slots.Reloads == 0) { return "签名异常，已阻止写入。"; }
            catch (InvalidDataException) when (slots.State.Count == 0 && scenario == 2 && slots.Reloads == 2) { return "模拟自检失败，已恢复升级前的样例。"; }
            Need(scenario == 0 && slots.State.Count == Software.Required.Length + 1);
            return "测试签名与逐文件摘要通过，模拟升级成功。未替换本机程序。";
        }
        finally { Files.CheckTree(dir); Directory.Delete(dir, true); }
    }
}
