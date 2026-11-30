using System.Text.Json.Nodes;
using ServiceLib.Services.Panel;
using YamlDotNet.RepresentationModel;

namespace ServiceLib.Tests.Services;

public class PanelPortConfigurationTests
{
    [Test]
    public async Task MultiplePortsOnTheSameTargetUseTheAssignedCores()
    {
        var snapshot = Snapshot();
        var compiled = PanelPortConfiguration.Build(snapshot,
        [
            new(42000, "node", ECoreType.Xray), new(42001, "node", ECoreType.Xray),
            new(42010, "node", ECoreType.sing_box), new(42020, "node", ECoreType.mihomo),
            new(42021, "pool", ECoreType.mihomo), new(42022, "pool", ECoreType.mihomo),
        ]).ToDictionary(plan => plan.Core);

        await compiled.Count.Should().BeEqualTo(3);
        var xray = JsonNode.Parse(compiled[ECoreType.Xray].Contents)!;
        await xray["inbounds"]!.AsArray().Select(inbound => (int)inbound!["port"]!)
            .Should().BeEquivalentTo([42000, 42001]);
        await ((string)xray["routing"]!["rules"]![1]!["outboundTag"]!).Should().BeEqualTo("exit-42001");
        var singBox = JsonNode.Parse(compiled[ECoreType.sing_box].Contents)!;
        await ((int)singBox["inbounds"]![0]!["listen_port"]!).Should().BeEqualTo(42010);

        var mihomo = new YamlStream();
        mihomo.Load(new StringReader(compiled[ECoreType.mihomo].Contents));
        var configuration = (YamlMappingNode)mihomo.Documents[0].RootNode;
        var listeners = (YamlSequenceNode)configuration.Children[new YamlScalarNode("listeners")];
        await listeners.Children.Count.Should().BeEqualTo(3);
        var paths = listeners.Children.Cast<YamlMappingNode>()
            .Select(listener => ((YamlScalarNode)listener.Children[new YamlScalarNode("proxy")]).Value);
        await paths.Should().BeEquivalentTo(["Origin", "🔀 日本落地池", "🔀 日本落地池"]);
        var proxies = (YamlSequenceNode)configuration.Children[new YamlScalarNode("proxies")];
        await proxies.Children.Count.Should().BeEqualTo(2);
        var groups = (YamlSequenceNode)configuration.Children[new YamlScalarNode("proxy-groups")];
        await groups.Children.Count.Should().BeEqualTo(2);
        await snapshot.Targets[0].Native["xray"].ContainsKey("tag").Should().BeFalse();
    }

    [Test]
    public async Task SubscriptionLinkUsesTheClientEndpointWithoutTheTokenInTheUrl()
    {
        foreach (var link in new[]
        {
            "https://example.test/panel/sub/clash?token=sample&format=clash",
            "https://example.test/panel/sub?token=sample&format=desktop",
        })
        {
            var source = PanelSubscription.FromLink(link);
            await source.Endpoint.AbsoluteUri.Should().BeEqualTo("https://example.test/panel/api/client/subscription");
        }
    }

    private static PanelSnapshot Snapshot() => new()
    {
        SchemaVersion = 1,
        Name = "Fixture",
        Targets =
        [
            new()
            {
                Id = "node", Name = "Origin", Kind = "node", Mihomo = "Origin",
                Native = new()
                {
                    ["xray"] = new JsonObject { ["protocol"] = "socks" },
                    ["sing-box"] = new JsonObject { ["type"] = "socks" },
                },
            },
            new() { Id = "pool", Name = "🔀 日本落地池", Kind = "chain", Mihomo = "🔀 日本落地池" },
        ],
        Mihomo = new()
        {
            Proxies =
            [
                new JsonObject { ["name"] = "Origin", ["type"] = "socks5" },
                new JsonObject { ["name"] = "VPN", ["type"] = "openvpn", ["dialer-proxy"] = "前置池" },
            ],
            ProxyGroups =
            [
                new JsonObject { ["name"] = "前置池", ["type"] = "select", ["proxies"] = new JsonArray("Origin") },
                new JsonObject { ["name"] = "🔀 日本落地池", ["type"] = "select", ["proxies"] = new JsonArray("VPN") },
            ],
        },
    };
}
