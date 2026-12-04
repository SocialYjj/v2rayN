using ServiceLib.Services.Panel;

namespace v2rayN.Panel;

internal sealed class PanelProbePorts(PanelPortWorkspace workspace, IReadOnlyList<PanelPortBinding> activeBindings)
{
    private readonly Dictionary<ECoreType, string> _unavailableCores = [];

    public string? CoreFailureNotice => _unavailableCores.Count == 0 ? null : string.Join(" ", _unavailableCores.Values);

    public async Task<Batch> OpenBatchAsync(PanelTarget[] targets, CancellationToken cancellationToken)
    {
        var batch = new Batch();
        try
        {
            var bindings = PanelLocalPorts.CreateProbeBindings(targets, workspace.Bindings, activeBindings,
                _unavailableCores.Keys.ToHashSet());
            foreach (var core in bindings.GroupBy(binding => binding.Core))
            {
                var started = await PanelBindingBatch.StartAsync(core.ToArray(),
                    (subset, token) => batch.OpenAsync(workspace, subset, token), cancellationToken).ConfigureAwait(false);
                if (started.CoreFailure is { } failure)
                {
                    _unavailableCores.Add(core.Key, failure);
                }
            }
            return batch;
        }
        catch
        {
            batch.Dispose();
            throw;
        }
    }

    internal sealed class Batch : IDisposable
    {
        private readonly List<PanelPortRuntime> _runtimes = [];
        private readonly Dictionary<string, PanelPortBinding> _ports = new(StringComparer.Ordinal);

        public PanelPortBinding? GetBinding(string targetId) => _ports.GetValueOrDefault(targetId);

        public async Task OpenAsync(PanelPortWorkspace workspace, PanelPortBinding[] bindings, CancellationToken cancellationToken)
        {
            var runtime = new PanelPortRuntime();
            try
            {
                await runtime.ApplyAsync(workspace, bindings, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                runtime.Dispose();
                throw;
            }
            _runtimes.Add(runtime);
            foreach (var binding in bindings)
            {
                _ports.Add(binding.TargetId, binding);
            }
        }

        public void Dispose()
        {
            foreach (var runtime in _runtimes)
            {
                runtime.Dispose();
            }
            _runtimes.Clear();
            _ports.Clear();
        }
    }
}
