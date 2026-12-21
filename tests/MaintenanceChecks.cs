using NetworkManager.Core.Maintenance;
using NetworkManager.Core.Configuration;
using System.Text;
using System.Text.Json.Nodes;
using System.Security.Cryptography;

static partial class MaintenanceChecks
{
    static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception(label);
        Console.WriteLine("PASS " + label);
    }
    static void Reject(Action body, string label)
    {
        try { body(); } catch { Check(true, label); return; }
        throw new Exception("Accepted " + label);
    }
    static Task RunMobile()
    {
        var cases = new List<object>();
        for (int i = 0; i < 12; i++)
        {
            var input = Samples.Input(i);
            var text = Mobile.Export(input);
            var desktop = Compiler.Generate(input);
            var mobile = Mobile.Profile(input);
            var geo = new GeoData([(2, "example.invalid"), (1, "skip")], ["12.0.0.0/24"]);
            var ios = i % 6 is 2 or 4 ? null : Iphone.Build(mobile, geo, "123456789abc").Text;
            cases.Add(new { desktop = desktop.Document, node = desktop.Profile.Node, mobile, ios });
            var selection = Mobile.Import(Encoding.UTF8.GetBytes(text));
            var c = Compiler.Generate(input with { Choice = selection, Sources = [] });
            string layout = new[] { "single", "chain", "chain_auto", "static_chain", "static_chain_auto", "static_direct" }[i % 6];
            Check(c.Profile.Source["x-portable-chain"]!["topology"]!.ToString() == layout &&
                text.StartsWith("# ccn-region: " + selection.Region + "\n") &&
                c.Document["tun"]!["strict-route"]!.GetValue<bool>() && c.Document["dns"]!["enable"]!.GetValue<bool>(),
                "V1-0317 Android roundtrip " + layout);
            Check(!mobile.ContainsKey("tun") && !mobile.ContainsKey("external-controller") &&
                !mobile.ContainsKey("secret") && !text.Contains("test.invalid"), "V1-0547 no desktop fields " + layout);
            if (i == 1)
            {
                var normal = Compiler.Generate(Samples.Input(0)).Document;
                var chain = desktop.Document;
                foreach (string key in new[] { "tun", "rules", "ipv6" })
                    Check(JsonNode.DeepEquals(normal[key], chain[key]), "V1-0522 chain matches regular " + key);
                foreach (string key in new[] { "nameserver-policy", "nameserver" })
                    Check(JsonNode.DeepEquals(normal["dns"]![key], chain["dns"]![key]), "V1-0522 chain matches regular DNS " + key);
                Check(chain["proxies"]![0]!["dialer-proxy"] != null && chain["dns"]!["proxy-server-nameserver-policy"]!["first.invalid"] != null,
                    "V1-0522 front proxy and DNS");
            }
            Check(c.Profile.Node == Topology.Resolve(input).Node && !text.Contains("test.invalid") &&
                !text.Contains("PROCESS-NAME,") && !text.Contains("spare.invalid") == (i % 6 is not (2 or 4)), "M02/N02 " + i);
        }
        File.WriteAllBytes(".local/mobile-comparison.json", System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(cases));
        return Task.CompletedTask;
    }
    public static async Task Run()
    {
        var root = Directory.CreateDirectory(Path.Combine(".local", "tests", Guid.NewGuid().ToString("N"))).FullName;
        foreach (var section in new[] { "AQ", "MN", "KL" })
            for (int i = 0; i < 3; i++) Console.WriteLine(await Preview.Run(root, section, i, new()));
        Check((await Preview.Run(root, "KL", 3, new())).Contains("已发布"), "K07 manual approval");
        await RealFormat(root);
        await RunMobile();
        Recovery(root);
        Scheduling(root);
        await Rules(root);
        await Devices(root);
        await Updates(root);
        Console.WriteLine("Maintenance regression complete.");
    }
}
