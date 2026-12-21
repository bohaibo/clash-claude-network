using System.Text.Json.Nodes;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Configuration;

// Fictional offline fixtures only. No file picker, host process or controller is involved.
public static class Samples
{
    public static readonly string[] Labels = ["单一订阅节点","两个订阅节点串联","自动前置组 + 固定出口","订阅节点 + 静态代理",
        "自动前置组 + 静态代理","直接使用静态代理","导入 · 单节点","导入 · 两跳","导入 · 自动前置",
        "导入 · 静态两跳","导入 · 自动前置与静态出口","导入 · 独立静态出口"];
    public static Request Input(int mode)
    {
        var source = YamlCodec.Load("""
        proxies:
          - {name: entry, type: socks5, server: first.invalid, port: 8400}
          - {name: US-02, type: socks5, server: last.invalid, port: 8500}
          - {name: spare, type: http, server: spare.invalid, port: 8600}
        proxy-groups:
          - {name: automatic, type: url-test, url: 'https://www.gstatic.com/generate_204', interval: 300, proxies: [entry, US-02, spare]}
        proxy-providers:
          remote: {type: http, url: 'https://source.invalid/fixed', path: data/provider}
        rule-providers:
          sample-lan: {type: inline, behavior: classical, payload: ['DOMAIN,localhost', 'IP-CIDR,192.168.0.0/16,no-resolve', 'IP-CIDR,198.18.0.0/16']}
        rules: ['DOMAIN,router.lan,DIRECT','RULE-SET,sample-lan,DIRECT','MATCH,DIRECT']
        dns:
          proxy-server-nameserver: ['https://dns.invalid/query#group&h3=true&disable-qtype-65=false']
        """);
        var a = new Subscription("a", "Sample", source, new Quota(10, 30, 100, 1800000000));
        var end = new Pick("a", "US-02");
        var first = new Pick("a", "entry");
        var auto = new Pick("a", "automatic", true);
        var proxy = new Endpoint("socks5", "11.22.33.44", 8900);
        var choice = mode switch
        {
            0 => new Selection("", end),
            1 => new Selection("chain", end, first),
            2 => new Selection("auto-chain", end, auto),
            3 => new Selection("static-hop", null, first, proxy),
            4 => new Selection("static-auto", null, auto, proxy),
            5 => new Selection("static-only", Static: proxy),
            >= 6 and <= 11 => Imported(mode - 6),
            _ => throw new ArgumentException()
        };
        return new(choice, mode >= 5 ? [] : [a], new Lists(["example.cn", "+.fixture.cn"], ["1.2.3.0/24"],
            ["+.lan", "localhost"], ["10.0.0.0/8", "192.168.0.0/16", "203.0.113.0/24"]),
            new JsonObject { ["mode"] = "global", ["mixed-port"] = 7890, ["ipv6"] = true, ["tun"] = new JsonObject { ["enable"] = false } },
            Bypass: [new("demo", ["192.168.55.1/32"], ["+.test.invalid"], ["example.exe"])]);
    }

    static Selection Imported(int mode)
    {
        var source = Topology.Resolve(Input(mode)).Source;
        var exit = source.Rows("proxies").First().Copy();
        var nodes = new JsonArray();
        if (mode != 0) foreach (var p in source.Rows("proxies").Skip(1)) nodes.Add(p.Copy());
        var spec = new JsonObject
        {
            ["exit_node"] = exit,
            ["front_nodes"] = nodes,
            ["node_dns"] = source.Obj("dns").Obj("proxy-server-nameserver-policy").Copy(),
            ["front_group"] = source.Rows("proxy-groups").SingleOrDefault(g => g.Str("name") == Front)?.Copy(),
            ["static_exit"] = source.Obj("x-portable-chain")["static_exit"]?.DeepClone(),
            ["topology"] = new[] { "single", "chain", "chain_auto", "static_chain", "static_chain_auto", "static_direct" }[mode]
        };
        if (mode == 0) spec["node_dns"]![exit.Str("server")] = new JsonArray("https://dns.invalid/query#DIRECT&disable-qtype-64=true&disable-qtype-65=true");
        return new("imported", Imported: spec, Region: "SG");
    }
}
