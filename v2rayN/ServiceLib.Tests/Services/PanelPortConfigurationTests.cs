using System.Text.Json.Nodes;
using ServiceLib.Services.Panel;
using YamlDotNet.RepresentationModel;

namespace ServiceLib.Tests.Services;

public class PanelPortConfigurationTests
{
    [Test]
    public async Task PrimaryMaintainsNativePriorityAndPermitsMihomoOnlyNodes()
    {
        var snapshot = Snapshot();
        var node = snapshot.Targets[0];
        await (node.PrimaryCore() == ECoreType.Xray).Should().BeTrue();
        node.Native.Remove("xray");
        await (node.PrimaryCore() == ECoreType.sing_box).Should().BeTrue();
        node.Native.Clear();
        await (node.PrimaryCore() == ECoreType.mihomo).Should().BeTrue();
        await snapshot.Targets[1].PrimaryCore().Should().BeNull();
        var unsupported = new PanelTarget { Id = "missing", Name = "Missing", Kind = "node" };
        await unsupported.PrimaryCore().Should().BeNull();
    }

    [Test]
    public async Task PrimaryKeepsOnlyItsMihomoDependenciesWithoutChangingFixedPorts()
    {
        var snapshot = Snapshot();
        var primary = PanelPortConfiguration.BuildMihomoPrimary(snapshot.Mihomo, "VPN");
        var proxies = primary["proxies"]!.AsArray();
        await proxies.Select(node => (string)node!["name"]!).Should().BeEquivalentTo(["Origin", "proxy"]);
        await ((string)proxies[1]!["dialer-proxy"]!).Should().BeEqualTo("前置池");
        await primary["proxy-groups"]!.AsArray().Count.Should().BeEqualTo(1);
        await primary.ContainsKey("listeners").Should().BeFalse();
        await ((string)snapshot.Mihomo.Proxies[1]["name"]!).Should().BeEqualTo("VPN");
        var fixedPorts = PanelPortConfiguration.Build(snapshot,
            Enumerable.Range(42000, 8).Select(port => new PanelPortBinding(port, "pool", ECoreType.mihomo)).ToList());
        await fixedPorts.Single().Ports.Should().BeEquivalentTo(Enumerable.Range(42000, 8));
        await fixedPorts.Single().Contents.Contains("VPN").Should().BeTrue();
    }

    [Test]
    public async Task InvalidMihomoPrimaryCannotBecomeAnotherProxyOrDefaultToDirect()
    {
        var snapshot = Snapshot();
        foreach (var invalid in new[] { "DIRECT", "missing", "前置池" })
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => Task.Run(() =>
                PanelPortConfiguration.BuildMihomoPrimary(snapshot.Mihomo, invalid)));
        }
        snapshot.Mihomo.Proxies[0]["dialer-proxy"] = "VPN";
        await Assert.ThrowsAsync<InvalidDataException>(() => Task.Run(() =>
            PanelPortConfiguration.BuildMihomoPrimary(snapshot.Mihomo, "VPN")));
    }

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

    [Test]
    public async Task ColdProbeUsesTheSavedCoreAndDoesNotFallBackToAnotherCore()
    {
        var target = Snapshot().Targets[0];
        var mihomo = new PanelPortBinding(42000, target.Id, ECoreType.mihomo);
        var installed = new HashSet<ECoreType>([ECoreType.Xray, ECoreType.mihomo]);
        await PanelPortConfiguration.ProbeCoreFor(target, mihomo, installed).Should().BeEqualTo(ECoreType.mihomo);
        installed.Remove(ECoreType.mihomo);
        await PanelPortConfiguration.ProbeCoreFor(target, mihomo, installed).Should().BeNull();
        await PanelPortConfiguration.ProbeCoreFor(target, null, installed).Should().BeEqualTo(ECoreType.Xray);
    }

    [Test]
    public async Task RefreshMovesOnlyXrayOnlyRealityNodesWithoutChangingTheirPorts()
    {
        var snapshot = Snapshot();
        snapshot.Targets.Add(new PanelTarget
        {
            Id = "reality", Name = "Reality", Kind = "node", Protocol = "vless", Tls = "REALITY",
            Native = new() { ["xray"] = new JsonObject { ["protocol"] = "vless" } },
        });
        var mihomo = new PanelPortBinding(42000, "reality", ECoreType.mihomo);
        var singBox = new PanelPortBinding(42001, "reality", ECoreType.sing_box);
        var pool = new PanelPortBinding(42002, "pool", ECoreType.mihomo);
        var regular = new PanelPortBinding(42003, "node", ECoreType.sing_box);
        var missing = new PanelPortBinding(42004, "missing", ECoreType.mihomo);

        var refreshed = PanelPortConfiguration.MoveXrayOnlyRealityBindings(snapshot, [mihomo, singBox, pool, regular, missing]);
        await refreshed.SequenceEqual([mihomo with { Core = ECoreType.Xray }, singBox with { Core = ECoreType.Xray },
            pool, regular, missing]).Should().BeTrue();
    }

    [Test]
    public async Task TokenRotationReusesSettingsOnlyForTheSameSubjectAndEndpoint()
    {
        var previous = PanelSubscription.FromLink("https://example.test/sub?token=previous");
        var rotated = PanelSubscription.FromLink("https://example.test/sub?token=rotated");
        var other = PanelSubscription.FromLink("https://another.example.test/sub?token=rotated");
        var current = Snapshot("user:one");
        await previous.SharesWorkspace(rotated, current, Snapshot("user:one")).Should().BeTrue();
        await previous.SharesWorkspace(rotated, current, Snapshot("user:other")).Should().BeFalse();
        await previous.SharesWorkspace(other, current, Snapshot("user:one")).Should().BeFalse();
        await previous.SharesWorkspace(rotated, Snapshot(), current).Should().BeFalse();
        await previous.SharesWorkspace(previous, Snapshot(), current).Should().BeTrue();
        await previous.SharesWorkspace(previous, current, Snapshot("user:other")).Should().BeFalse();
    }

    [Test]
    public async Task SyncSuggestedBindingsAddsNewPanelPortsWithoutOverwritingManualBindings()
    {
        var previous = Snapshot();
        var incoming = Snapshot();
        incoming.Targets[0] = new()
        {
            Id = "node", Name = "Origin", Kind = "node", Mihomo = "Origin", SuggestedPort = 42001,
            Native = new()
            {
                ["xray"] = new JsonObject { ["protocol"] = "socks" },
                ["sing-box"] = new JsonObject { ["type"] = "socks" },
            },
        };
        incoming.Targets[1] = new() { Id = "pool", Name = "🔀 日本落地池", Kind = "chain", Mihomo = "🔀 日本落地池", SuggestedPort = 42002 };
        incoming.Targets.Add(new()
        {
            Id = "conflict", Name = "Conflict", Kind = "node", Mihomo = "Conflict", SuggestedPort = 42099,
        });
        incoming.Targets.Add(new()
        {
            Id = "main-port", Name = "MainPort", Kind = "node", Mihomo = "MainPort", SuggestedPort = 10808,
        });

        var currentBindings = new List<PanelPortBinding> { new(42099, "node", ECoreType.sing_box) };
        var result = PanelPortConfiguration.SyncSuggestedBindings(incoming, previous, currentBindings, new HashSet<int> { 10808 });

        await result.AddedCount.Should().BeEqualTo(1);
        await result.UpdatedCount.Should().BeEqualTo(0);
        await result.SkippedConflictCount.Should().BeEqualTo(2);
        await result.Bindings.SequenceEqual(
        [
            new PanelPortBinding(42099, "node", ECoreType.sing_box),
            new PanelPortBinding(42002, "pool", ECoreType.mihomo),
        ]).Should().BeTrue();
    }

    [Test]
    public async Task SyncSuggestedBindingsUpdatesUnmodifiedPanelPortsIncludingSwaps()
    {
        var previous = Snapshot();
        previous.Targets[0] = new()
        {
            Id = "node", Name = "Origin", Kind = "node", Mihomo = "Origin", SuggestedPort = 42001,
            Native = new()
            {
                ["xray"] = new JsonObject { ["protocol"] = "socks" },
                ["sing-box"] = new JsonObject { ["type"] = "socks" },
            },
        };
        previous.Targets[1] = new() { Id = "pool", Name = "🔀 日本落地池", Kind = "chain", Mihomo = "🔀 日本落地池", SuggestedPort = 42002 };

        var incoming = Snapshot();
        incoming.Targets[0] = new()
        {
            Id = "node", Name = "Origin", Kind = "node", Mihomo = "Origin", SuggestedPort = 42002,
            Native = new()
            {
                ["xray"] = new JsonObject { ["protocol"] = "socks" },
                ["sing-box"] = new JsonObject { ["type"] = "socks" },
            },
        };
        incoming.Targets[1] = new() { Id = "pool", Name = "🔀 日本落地池", Kind = "chain", Mihomo = "🔀 日本落地池", SuggestedPort = 42001 };

        var currentBindings = new List<PanelPortBinding>
        {
            new(42001, "node", ECoreType.sing_box),
            new(42002, "pool", ECoreType.mihomo),
        };
        var result = PanelPortConfiguration.SyncSuggestedBindings(incoming, previous, currentBindings);

        await result.AddedCount.Should().BeEqualTo(0);
        await result.UpdatedCount.Should().BeEqualTo(2);
        await result.SkippedConflictCount.Should().BeEqualTo(0);
        await result.Bindings.SequenceEqual(
        [
            new PanelPortBinding(42002, "node", ECoreType.sing_box),
            new PanelPortBinding(42001, "pool", ECoreType.mihomo),
        ]).Should().BeTrue();
    }

    [Test]
    public async Task SyncSuggestedBindingsRemovesUnboundPanelPortsAndOfflinePortOwners()
    {
        var previous = Snapshot();
        previous.Targets[0] = new()
        {
            Id = "node", Name = "Origin", Kind = "node", Mihomo = "Origin", SuggestedPort = 42001,
            Native = new()
            {
                ["xray"] = new JsonObject { ["protocol"] = "socks" },
                ["sing-box"] = new JsonObject { ["type"] = "socks" },
            },
        };
        previous.Targets[1] = new() { Id = "pool", Name = "🔀 日本落地池", Kind = "chain", Mihomo = "🔀 日本落地池" };
        previous.Targets.Add(new() { Id = "manual", Name = "Manual", Kind = "node", Mihomo = "Manual" });
        previous.Targets.Add(new() { Id = "gone", Name = "Gone", Kind = "node", Mihomo = "Gone" });

        var incoming = Snapshot();
        incoming.Targets[0] = new()
        {
            Id = "node", Name = "Origin", Kind = "node", Mihomo = "Origin", SuggestedPort = null,
            Native = new()
            {
                ["xray"] = new JsonObject { ["protocol"] = "socks" },
                ["sing-box"] = new JsonObject { ["type"] = "socks" },
            },
        };
        incoming.Targets[1] = new() { Id = "pool", Name = "🔀 日本落地池", Kind = "chain", Mihomo = "🔀 日本落地池", SuggestedPort = 42001 };
        incoming.Targets.Add(new() { Id = "manual", Name = "Manual", Kind = "node", Mihomo = "Manual" });
        incoming.Targets.Add(new() { Id = "replacement", Name = "Replacement", Kind = "node", Mihomo = "Replacement", SuggestedPort = 42002 });

        var currentBindings = new List<PanelPortBinding>
        {
            new(42001, "node", ECoreType.Xray),
            new(42002, "gone", ECoreType.mihomo),
            new(42099, "manual", ECoreType.mihomo),
        };
        var result = PanelPortConfiguration.SyncSuggestedBindings(incoming, previous, currentBindings);

        await result.RemovedCount.Should().BeEqualTo(2);
        await result.AddedCount.Should().BeEqualTo(2);
        await result.UpdatedCount.Should().BeEqualTo(0);
        await result.SkippedConflictCount.Should().BeEqualTo(0);
        await result.Bindings.SequenceEqual(
        [
            new PanelPortBinding(42099, "manual", ECoreType.mihomo),
            new PanelPortBinding(42001, "pool", ECoreType.mihomo),
            new PanelPortBinding(42002, "replacement", ECoreType.mihomo),
        ]).Should().BeTrue();
    }

    [Test]
    public async Task ApplySuggestedBindingsReplacesBindingsWhilePreservingSupportedCores()
    {
        var snapshot = Snapshot();
        snapshot.Targets[0] = new()
        {
            Id = "node", Name = "Origin", Kind = "node", Mihomo = "Origin", SuggestedPort = 42001,
            Native = new()
            {
                ["xray"] = new JsonObject { ["protocol"] = "socks" },
                ["sing-box"] = new JsonObject { ["type"] = "socks" },
            },
        };
        snapshot.Targets[1] = new() { Id = "pool", Name = "🔀 日本落地池", Kind = "chain", Mihomo = "🔀 日本落地池", SuggestedPort = 42002 };
        snapshot.Targets.Add(new()
        {
            Id = "reality", Name = "Reality", Kind = "node", Protocol = "vless", Tls = "REALITY", SuggestedPort = 42003,
            Native = new() { ["xray"] = new JsonObject { ["protocol"] = "vless" } },
        });
        snapshot.Targets.Add(new()
        {
            Id = "reserved", Name = "Reserved", Kind = "node", Mihomo = "Reserved", SuggestedPort = 10808,
        });

        var existing = new List<PanelPortBinding>
        {
            new(49999, "node", ECoreType.sing_box),
            new(48888, "reality", ECoreType.mihomo),
        };
        var result = PanelPortConfiguration.ApplySuggestedBindings(snapshot, existing, new HashSet<int> { 10808 });

        await PanelPortConfiguration.HasSuggestedPorts(snapshot).Should().BeTrue();
        await result.SkippedConflictCount.Should().BeEqualTo(1);
        await result.Bindings.SequenceEqual(
        [
            new PanelPortBinding(42001, "node", ECoreType.sing_box),
            new PanelPortBinding(42002, "pool", ECoreType.mihomo),
            new PanelPortBinding(42003, "reality", ECoreType.Xray),
        ]).Should().BeTrue();
    }

    private static PanelSnapshot Snapshot(string? subjectId = null) => new()
    {
        SchemaVersion = 1,
        Name = "Fixture",
        SubjectId = subjectId,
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
