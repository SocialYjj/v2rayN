using ServiceLib.Services.Panel;
using YamlDotNet.RepresentationModel;

namespace ServiceLib.Tests.CoreConfig;

public class MihomoPrimaryTests
{
    private static CoreConfigContext Context(params RulesItem[] rules)
    {
        var config = CoreConfigTestFactory.CreateConfig();
        config.TunModeItem = new TunModeItem
        {
            EnableTun = true, Stack = "mixed", Mtu = 9000, EnableIPv6Address = true,
            RouteExcludeAddress = ["100.64.0.0/10", "fd7a:115c:a1e0::/48"],
        };
        config.SimpleDNSItem = new SimpleDNSItem
        {
            BootstrapDNS = "119.29.29.29", RemoteDNS = "https://cloudflare-dns.com/dns-query", DirectDNS = "223.5.5.5",
            AddCommonHosts = true, UseSystemHosts = false,
        };
        var node = new ProfileItem
        {
            IndexId = PanelTargetIdentity.ManagedProfileId, ConfigType = EConfigType.Outbound,
            Remarks = "Tsubasa", CoreType = ECoreType.mihomo, Port = 15300,
        };
        var context = CoreConfigTestFactory.CreateContext(config, node, ECoreType.mihomo);
        var snapshot = new PanelMihomo
        {
            Proxies =
            [
                new JsonObject
                {
                    ["name"] = "US, Tsubasa", ["type"] = "tsubasa", ["server"] = "2001:db8::1", ["port"] = node.Port,
                    ["password"] = "test-only", ["paths"] = 4, ["udp"] = true, ["fec"] = true,
                    ["obfs"] = true, ["obfs-prefix"] = "tls",
                },
                new JsonObject { ["name"] = "unrelated", ["type"] = "socks5", ["port"] = 11102 },
            ],
            ProxyGroups = [],
        };
        var outbound = PanelPortConfiguration.BuildMihomoPrimary(snapshot, "US, Tsubasa");
        context.CustomOutboundContent[node.IndexId] = outbound.ToJsonString();
        context.RoutingItem!.RuleSet = JsonUtils.Serialize(rules.ToList());
        return context;
    }

    [Test]
    public async Task PrimaryUsesNativeTsubasaWithNoSocksRelayOrPanelListeners()
    {
        var context = Context();
        var config = CoreConfigMihomoService.Build(context, 10814);
        await ((int)config["mixed-port"]!).Should().BeEqualTo(10808);
        await ((bool)config["allow-lan"]!).Should().BeFalse();
        await ((string)config["external-controller"]!).Should().BeEqualTo("127.0.0.1:10814");
        await config.ContainsKey("listeners").Should().BeFalse();
        await config.ToJsonString().Contains("11102").Should().BeFalse();
        var proxy = config["proxies"]!.AsArray().Single()!;
        await ((string)proxy["type"]!).Should().BeEqualTo("tsubasa");
        await ((int)proxy["paths"]!).Should().BeEqualTo(4);
        await ((bool)proxy["fec"]!).Should().BeTrue();
        await ((string)proxy["obfs-prefix"]!).Should().BeEqualTo("tls");
        await ((string)proxy["server"]!).Should().BeEqualTo("2001:db8::1");
        var tun = config["tun"]!;
        await ((bool)tun["enable"]!).Should().BeTrue();
        await ((bool)tun["strict-route"]!).Should().BeTrue();
        await ((bool)tun["auto-route"]!).Should().BeTrue();
        await ((int)tun["mtu"]!).Should().BeEqualTo(9000);
        await ((string)tun["stack"]!).Should().BeEqualTo("mixed");
        await tun["dns-hijack"]!.AsArray().Select(i => (string)i!).Should().BeEquivalentTo(["any:53", "tcp://any:53"]);
        await tun["route-exclude-address"]!.AsArray().Select(i => (string)i!).Should().BeEquivalentTo(
            ["100.64.0.0/10", "fd7a:115c:a1e0::/48"]);
        var yaml = new YamlStream();
        yaml.Load(new StringReader(YamlUtils.ToYaml(config)));
        await yaml.Documents.Count.Should().BeEqualTo(1);
    }

    [Test]
    public async Task ProbeUsesTheSelectedOutboundWithoutTunControllerOrMainRouting()
    {
        var context = Context(new RulesItem { Port = "443", OutboundTag = "block" });
        var probe = CoreConfigMihomoService.BuildProbe(context, 33451);
        await ((int)probe["mixed-port"]!).Should().BeEqualTo(33451);
        await ((string)probe["proxies"]![0]!["type"]!).Should().BeEqualTo("tsubasa");
        await probe["rules"]!.AsArray().Select(x => (string)x!).Should().BeEquivalentTo(["MATCH,proxy"]);
        await probe.ContainsKey("tun").Should().BeFalse();
        await probe.ContainsKey("external-controller").Should().BeFalse();
        await ((bool)probe["allow-lan"]!).Should().BeFalse();
    }

    [Test]
    public async Task TogglingTunOffDoesNotMutateOutboundOrInheritUntrustedTopLevelSettings()
    {
        var context = Context() with { IsTunEnabled = false };
        var outbound = JsonNode.Parse(context.CustomOutboundContent[context.Node.IndexId])!.AsObject();
        outbound["external-controller"] = "0.0.0.0:9090";
        outbound["allow-lan"] = true;
        outbound["tun"] = new JsonObject { ["enable"] = true };
        outbound["rules"] = new JsonArray("MATCH,DIRECT");
        context.CustomOutboundContent[context.Node.IndexId] = outbound.ToJsonString();
        var config = CoreConfigMihomoService.Build(context, 10813);
        await config.ContainsKey("tun").Should().BeFalse();
        await ((bool)config["allow-lan"]!).Should().BeFalse();
        await ((string)config["external-controller"]!).Should().BeEqualTo("127.0.0.1:10813");
        await ((string)config["rules"]![0]!).Should().BeEqualTo("MATCH,proxy");
    }

    [Test]
    public async Task RoutingRetainsPriorityNetworkConstraintsAndDnsPolicy()
    {
        var context = Context(
            new RulesItem { Process = ["yamabiko.exe", @"D:\Example\mihomo.exe"], OutboundTag = "direct" },
            new RulesItem { Network = "udp", Port = "443", OutboundTag = "block" },
            new RulesItem { Domain = ["domain:example.org"], OutboundTag = "direct" },
            new RulesItem { Domain = ["geosite:category-ads-all"], OutboundTag = "block" },
            new RulesItem { Domain = ["geosite:google", "geosite:google-cn"], OutboundTag = "proxy" },
            new RulesItem { Ip = ["geoip:private", "100.64.0.0/10", "223.5.5.5", "2400:3200::1"], OutboundTag = "direct" },
            new RulesItem { Domain = ["geosite:apple-cn", "geosite:category-games@cn", "geosite:tld-cn"], OutboundTag = "direct" },
            new RulesItem { Domain = ["geosite:geolocation-!cn"], OutboundTag = "proxy" },
            new RulesItem { Domain = ["geosite:cn"], OutboundTag = "direct" },
            new RulesItem { Ip = ["geoip:cn"], OutboundTag = "direct" });
        var config = CoreConfigMihomoService.Build(context, 10814);
        var routes = config["rules"]!.AsArray().Select(x => (string)x!).ToArray();
        await string.Join('\n', routes).Should().BeEqualTo(string.Join('\n', new[]
        {
            "PROCESS-NAME,yamabiko.exe,DIRECT", @"PROCESS-PATH,D:\Example\mihomo.exe,DIRECT",
            "AND,((NETWORK,UDP),(DST-PORT,443)),REJECT", "DOMAIN-SUFFIX,example.org,DIRECT",
            "GEOSITE,category-ads-all,REJECT", "GEOSITE,google,proxy", "GEOSITE,google-cn,proxy",
            "GEOIP,private,DIRECT,no-resolve", "IP-CIDR,100.64.0.0/10,DIRECT,no-resolve",
            "IP-CIDR,223.5.5.5/32,DIRECT,no-resolve", "IP-CIDR6,2400:3200::1/128,DIRECT,no-resolve",
            "GEOSITE,apple-cn,DIRECT", "GEOSITE,category-games@cn,DIRECT", "GEOSITE,tld-cn,DIRECT",
            "GEOSITE,geolocation-!cn,proxy", "GEOSITE,cn,DIRECT", "GEOIP,cn,DIRECT", "MATCH,proxy",
        }));
        var dns = config["dns"]!;
        await ((string)dns["default-nameserver"]![0]!).Should().BeEqualTo("119.29.29.29");
        await ((string)dns["proxy-server-nameserver"]![0]!).Should().BeEqualTo("223.5.5.5");
        await ((string)dns["nameserver"]![0]!).Should().BeEqualTo("https://cloudflare-dns.com/dns-query#proxy");
        var policy = dns["nameserver-policy"]!;
        await ((string)policy["+.example.org"]![0]!).Should().BeEqualTo("223.5.5.5");
        await ((string)policy["geosite:google"]![0]!).Should().BeEqualTo("https://cloudflare-dns.com/dns-query#proxy");
        await ((string)policy["geosite:category-ads-all"]![0]!).Should().BeEqualTo("rcode://name_error");
    }

    [Test]
    public async Task DnsOnlyAndRoutingOnlyRulesAreSeparateAndDisabledRulesAreIgnored()
    {
        var context = Context(
            new RulesItem { Domain = ["domain:one.test"], OutboundTag = "direct", RuleType = ERuleType.DNS },
            new RulesItem { Domain = ["full:two.test"], OutboundTag = "proxy", RuleType = ERuleType.Routing },
            new RulesItem { Domain = ["full:disabled.test"], OutboundTag = "block", Enabled = false });
        context.RoutingItem!.FinalOutboundTag = "direct";
        context.AppConfig.TunModeItem.DnsMode = "disabled";
        var config = CoreConfigMihomoService.Build(context, 10814);
        await config["rules"]!.AsArray().Select(i => (string)i!).Should().BeEquivalentTo(["DOMAIN,two.test,proxy", "MATCH,DIRECT"]);
        await config["dns"]!["nameserver-policy"]!.AsObject().Select(i => i.Key).Should().BeEquivalentTo(["+.one.test"]);
        await config["tun"]!["dns-hijack"]!.AsArray().Count.Should().BeEqualTo(0);
        await config.ToJsonString().Contains("disabled.test").Should().BeFalse();
    }

    [Test]
    public async Task UnsupportedConditionsDoNotTurnIntoBroadMatches()
    {
        foreach (var rule in new[]
        {
            new RulesItem { Protocol = ["bittorrent"], OutboundTag = "block" },
            new RulesItem { Domain = ["domain:some.test,DIRECT"], OutboundTag = "proxy" },
            new RulesItem { Ip = ["!geoip:cn"], OutboundTag = "direct" },
            new RulesItem { Port = "443", OutboundTag = "unrelated-node" },
        })
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => Task.Run(() => CoreConfigMihomoService.Build(Context(rule), 10814)));
        }
    }
}
