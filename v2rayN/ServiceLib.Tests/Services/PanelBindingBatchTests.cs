using ServiceLib.Services.Panel;

namespace ServiceLib.Tests.Services;

public class PanelBindingBatchTests
{
    [Test]
    public async Task AppliesValidBindingsWithoutReusingRejectedSubsetsOrBlockingOtherCores()
    {
        var first = new PanelPortBinding(42000, "first", ECoreType.Xray);
        var missing = new PanelPortBinding(42001, "missing", ECoreType.Xray);
        var second = new PanelPortBinding(42002, "second", ECoreType.Xray);
        var unavailable = new PanelPortBinding(42003, "unavailable", ECoreType.sing_box);
        var pool = new PanelPortBinding(42004, "pool", ECoreType.mihomo);
        var applied = new Dictionary<ECoreType, PanelPortBinding[]>();

        var failures = await PanelBindingBatch.ApplyAsync([first, missing, second, unavailable, pool], (core, bindings, _) =>
        {
            if (bindings.Contains(missing))
            {
                throw new InvalidDataException("Target removed.");
            }
            if (core == ECoreType.sing_box)
            {
                throw new PanelCoreUnavailableException("Core unavailable.");
            }
            applied[core] = bindings;
            return Task.CompletedTask;
        }, CancellationToken.None);

        await applied[ECoreType.Xray].SequenceEqual([first, second]).Should().BeTrue();
        await applied[ECoreType.mihomo].Single().Should().BeEqualTo(pool);
        await failures.Select(failure => failure.Binding).SequenceEqual([missing, unavailable]).Should().BeTrue();
    }

    [Test]
    public async Task KeepsValidBindingsWhenAStoredTargetWasRemoved()
    {
        var node = new PanelTarget
        {
            Id = "available",
            Name = "Available",
            Kind = "node",
            Native = new() { ["xray"] = new JsonObject { ["protocol"] = "freedom" } },
        };
        var snapshot = new PanelSnapshot
        {
            SchemaVersion = 1,
            Name = "Fixture",
            Targets = [node],
            Mihomo = new PanelMihomo { Proxies = [], ProxyGroups = [] },
        };
        var first = new PanelPortBinding(42000, node.Id, ECoreType.Xray);
        var removed = new PanelPortBinding(42001, "removed", ECoreType.Xray);
        var second = new PanelPortBinding(42002, node.Id, ECoreType.Xray);
        var started = new List<PanelPortBinding>();

        var outcome = await PanelBindingBatch.StartAsync([first, removed, second], (bindings, _) =>
        {
            PanelPortConfiguration.Build(snapshot, bindings);
            started.AddRange(bindings);
            return Task.CompletedTask;
        }, CancellationToken.None);

        await started.Count.Should().BeEqualTo(2);
        await started[0].Should().BeEqualTo(first);
        await started[1].Should().BeEqualTo(second);
        await outcome.Failures.Single().Binding.Should().BeEqualTo(removed);
        await (outcome.CoreFailure is null).Should().BeTrue();
    }

    [Test]
    public async Task DoesNotSplitWhenCoreValidationTimesOut()
    {
        var bindings = Enumerable.Range(0, 32)
            .Select(index => new PanelPortBinding(42000 + index, $"node-{index}", ECoreType.Xray)).ToArray();
        var attempts = 0;
        const string reason = "Core validation timed out.";
        var outcome = await PanelBindingBatch.StartAsync(bindings, (_, _) =>
        {
            attempts++;
            throw new PanelCoreUnavailableException(reason);
        }, CancellationToken.None);

        await attempts.Should().BeEqualTo(1);
        await outcome.CoreFailure.Should().BeEqualTo(reason);
        await outcome.Failures.Count.Should().BeEqualTo(bindings.Length);
    }

    [Test]
    public async Task ACoreFailureStopsFurtherSplitsWithoutDiscardingBindingsThatStarted()
    {
        var bindings = Enumerable.Range(0, 4)
            .Select(index => new PanelPortBinding(42000 + index, $"node-{index}", ECoreType.Xray)).ToArray();
        var started = new List<PanelPortBinding>();
        var attempts = 0;
        var outcome = await PanelBindingBatch.StartAsync(bindings, (subset, _) =>
        {
            attempts++;
            if (subset.Length == 4)
            {
                throw new InvalidDataException("One configuration could not be opened.");
            }
            if (subset[0] == bindings[2])
            {
                throw new PanelCoreUnavailableException("Core failed to start the next subgroup.");
            }
            started.AddRange(subset);
            return Task.CompletedTask;
        }, CancellationToken.None);

        await attempts.Should().BeEqualTo(3);
        await started.Count.Should().BeEqualTo(2);
        await outcome.Failures.Count.Should().BeEqualTo(2);
        await outcome.Failures[0].Binding.Should().BeEqualTo(bindings[2]);
        await outcome.Failures[1].Binding.Should().BeEqualTo(bindings[3]);
    }

    [Test]
    public async Task CancellationIsNotReportedAsAnUnavailableNode()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        try
        {
            await PanelBindingBatch.StartAsync([new(42000, "node", ECoreType.Xray)], (_, _) =>
                throw new InvalidOperationException("The canceled batch must not start."), cancellation.Token);
            throw new InvalidOperationException("Canceled batch returned a failure list instead of propagating cancellation.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }
}
