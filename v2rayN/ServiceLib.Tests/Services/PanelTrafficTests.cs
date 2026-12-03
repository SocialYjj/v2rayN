using ServiceLib.Services.Panel;

namespace ServiceLib.Tests.Services;

public class PanelTrafficTests
{
    [Test]
    public async Task MainAndIndependentPortsShareNodeHistoryWhilePoolsKeepTheirOwn()
    {
        var clock = new TestClock();
        List<PanelTrafficItem> saved = [];
        PanelTrafficLedger OpenLedger() => new(clock, () => Task.FromResult(saved), entries =>
        {
            saved = entries.ToList();
            return Task.CompletedTask;
        });
        var ledger = OpenLedger();
        await ledger.InitializeAsync();
        var endpoint = new Uri("https://example.test/api/client");
        var node = PanelTargetIdentity.ForTarget(endpoint, "node-a");
        var other = PanelTargetIdentity.ForTarget(endpoint, "node-b");
        var pool = PanelTargetIdentity.ForTarget(endpoint, "pool");
        var primary = new ProfileItem
        {
            IndexId = PanelTargetIdentity.ManagedProfileId,
            ConfigType = EConfigType.Outbound,
            Address = node + "." + Guid.NewGuid().ToString("N") + ".json",
        };
        var oldPrimaryKey = PanelTargetIdentity.FromManagedProfile(primary)!;
        ledger.Record(oldPrimaryKey, 17, 63);
        primary.Address = other + "." + Guid.NewGuid().ToString("N") + ".json";
        ledger.Record(PanelTargetIdentity.FromManagedProfile(primary)!, 9, 11);
        ledger.Record(node, 21, 70);
        ledger.Record(pool, 300, 400);
        await ledger.SaveAsync();

        var reopened = OpenLedger();
        await reopened.InitializeAsync();
        var totals = reopened.ReadCurrentFor([node, other, pool]);
        await totals[node].Should().BeEqualTo(new PanelTrafficTotals(38, 133, 38, 133));
        await totals[other].Should().BeEqualTo(new PanelTrafficTotals(9, 11, 9, 11));
        await totals[pool].Should().BeEqualTo(new PanelTrafficTotals(300, 400, 300, 400));
        var visibleTotals = reopened.ReadCurrentFor([pool, "unknown"]);
        await visibleTotals.Count.Should().BeEqualTo(1);
        await visibleTotals[pool].Should().BeEqualTo(totals[pool]);
    }

    [Test]
    public async Task LocalMidnightResetsDailyCountsOnly()
    {
        var clock = new TestClock();
        var ledger = new PanelTrafficLedger(clock, () => Task.FromResult(new List<PanelTrafficItem>()), _ => Task.CompletedTask);
        await ledger.InitializeAsync();
        ledger.Record("node", 500, 900);
        clock.UtcNow = clock.UtcNow.AddDays(1);
        await ledger.ReadCurrentFor(["node"])["node"].Should().BeEqualTo(new PanelTrafficTotals(0, 0, 500, 900));
        ledger.Record("node", 9, 23);
        await ledger.ReadCurrentFor(["node"])["node"].Should().BeEqualTo(new PanelTrafficTotals(9, 23, 509, 923));
    }

    [Test]
    public async Task IncrementalReadOnlyReturnsChangedKeysInTheSameScope()
    {
        var ledger = new PanelTrafficLedger(new TestClock(), () => Task.FromResult(new List<PanelTrafficItem>()), _ => Task.CompletedTask);
        await ledger.InitializeAsync();
        ledger.Record("node", 100, 200);
        ledger.Record("pool", 300, 400);
        var (initialVersion, initialTotals) = ledger.ReadChangesFor(["node", "pool"], null);
        await initialTotals!.Count.Should().BeEqualTo(2);

        ledger.Record("unlisted", 500, 600);
        var (unlistedVersion, unlistedChanges) = ledger.ReadChangesFor(["node", "pool"], initialVersion);
        await unlistedChanges.Should().BeNull();

        ledger.Record("node", 4, 9);
        var (updatedVersion, changes) = ledger.ReadChangesFor(["node", "pool"], unlistedVersion);
        await changes!.Count.Should().BeEqualTo(1);
        await changes["node"].Should().BeEqualTo(new PanelTrafficTotals(104, 209, 104, 209));
        await ledger.ReadChangesFor(["node", "pool"], updatedVersion).Changes.Should().BeNull();
        await ledger.ReadChangesFor(["node", "pool"], initialVersion).Changes!["node"].Should().BeEqualTo(changes["node"]);
        await ledger.ReadChangesFor(["pool"], null).Changes!["pool"].Should().BeEqualTo(initialTotals["pool"]);
    }

    [Test]
    public async Task IncrementalReadClearsDailyCountsAtMidnightWithoutAdditionalTraffic()
    {
        var clock = new TestClock();
        var ledger = new PanelTrafficLedger(clock, () => Task.FromResult(new List<PanelTrafficItem>()), _ => Task.CompletedTask);
        await ledger.InitializeAsync();
        ledger.Record("node", 100, 200);
        var (version, _) = ledger.ReadChangesFor(["node"], null);

        clock.UtcNow = clock.UtcNow.AddDays(1);
        var (nextVersion, changes) = ledger.ReadChangesFor(["node"], version);
        await changes!["node"].Should().BeEqualTo(new PanelTrafficTotals(0, 0, 100, 200));
        await ledger.ReadChangesFor(["node"], nextVersion).Changes.Should().BeNull();
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 12, 1, 17, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => UtcNow;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }
}
