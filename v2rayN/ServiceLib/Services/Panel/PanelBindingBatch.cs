namespace ServiceLib.Services.Panel;

public sealed class PanelCoreUnavailableException(string message, Exception? innerException = null)
    : IOException(message, innerException);

public sealed record PanelBindingFailure(PanelPortBinding Binding, string Reason);

public sealed record PanelBindingBatchOutcome(IReadOnlyList<PanelBindingFailure> Failures, string? CoreFailure);

public static class PanelBindingBatch
{
    public static async Task<IReadOnlyList<PanelBindingFailure>> ApplyAsync(
        IReadOnlyList<PanelPortBinding> bindings,
        Func<ECoreType, PanelPortBinding[], CancellationToken, Task> applyCore,
        CancellationToken cancellationToken)
    {
        var failures = new List<PanelBindingFailure>();
        foreach (var group in bindings.GroupBy(binding => binding.Core))
        {
            PanelPortBinding[] applied = [];
            var outcome = await StartAsync(group.ToArray(), async (subset, token) =>
            {
                var desired = applied.Concat(subset).ToArray();
                await applyCore(group.Key, desired, token).ConfigureAwait(false);
                applied = desired;
            }, cancellationToken).ConfigureAwait(false);
            failures.AddRange(outcome.Failures);
        }
        return failures;
    }

    public static async Task<PanelBindingBatchOutcome> StartAsync(
        PanelPortBinding[] bindings,
        Func<PanelPortBinding[], CancellationToken, Task> startBindings,
        CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        var failures = new List<PanelBindingFailure>();
        string? coreFailure = null;
        if (bindings.Length > 0)
        {
            await StartSubsetAsync(bindings).ConfigureAwait(false);
        }
        return new PanelBindingBatchOutcome(failures, coreFailure);

        async Task StartSubsetAsync(PanelPortBinding[] subset)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (elapsed.Elapsed >= TimeSpan.FromSeconds(30))
            {
                coreFailure ??= $"{PanelPortConfiguration.CoreLabel(subset[0].Core)} 批量启动超时。";
            }
            if (coreFailure is not null)
            {
                Reject(subset, coreFailure);
                return;
            }
            try
            {
                await startBindings(subset, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidDataException error)
            {
                if (subset.Length == 1)
                {
                    Reject(subset, error.Message);
                    return;
                }
                // Only binding/configuration errors can be narrowed down by splitting.
                var midpoint = subset.Length / 2;
                await StartSubsetAsync(subset[..midpoint]).ConfigureAwait(false);
                await StartSubsetAsync(subset[midpoint..]).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException
                or JsonException or InvalidOperationException or ArgumentException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Logging.SaveLog(nameof(PanelBindingBatch), error);
                coreFailure = error is PanelCoreUnavailableException ? error.Message
                    : $"{PanelPortConfiguration.CoreLabel(subset[0].Core)} 无法启动（{error.GetType().Name}）。";
                Reject(subset, coreFailure);
            }
        }

        void Reject(PanelPortBinding[] subset, string reason)
        {
            failures.AddRange(subset.Select(binding => new PanelBindingFailure(binding, reason)));
        }
    }
}
