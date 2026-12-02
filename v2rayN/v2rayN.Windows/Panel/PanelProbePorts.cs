using System.Text.Json;
using ServiceLib.Services.Panel;

namespace v2rayN.Panel;

internal sealed class PanelProbePorts : IDisposable
{
    private readonly List<PanelPortRuntime> _runtimes = [];
    private readonly Dictionary<string, int> _ports = new(StringComparer.Ordinal);

    public int GetPort(string targetId) => _ports.GetValueOrDefault(targetId);

    public static async Task<PanelProbePorts> StartAsync(
        PanelPortWorkspace workspace, PanelTarget[] targets, IReadOnlyList<PanelPortBinding> activeBindings,
        CancellationToken cancellationToken)
    {
        var probes = new PanelProbePorts();
        if (targets.Length == 0)
        {
            return probes;
        }

        try
        {
            var bindings = PanelLocalPorts.CreateProbeBindings(targets, workspace.Bindings.Concat(activeBindings));
            foreach (var core in bindings.GroupBy(binding => binding.Core))
            {
                await probes.StartCoreAsync(workspace, core.ToArray(), cancellationToken).ConfigureAwait(false);
            }
            return probes;
        }
        catch
        {
            probes.Dispose();
            throw;
        }
    }

    private async Task StartCoreAsync(
        PanelPortWorkspace workspace, PanelPortBinding[] bindings, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var runtime = new PanelPortRuntime();
        try
        {
            await runtime.ApplyAsync(workspace, bindings, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException error)
        {
            runtime.Dispose();
            if (bindings.Length > 1)
            {
                // A bad outbound must not hide the other nodes handled by this core.
                var midpoint = bindings.Length / 2;
                await StartCoreAsync(workspace, bindings[..midpoint], cancellationToken).ConfigureAwait(false);
                await StartCoreAsync(workspace, bindings[midpoint..], cancellationToken).ConfigureAwait(false);
            }
            else
            {
                Logging.SaveLog(nameof(PanelProbePorts), error);
            }
            return;
        }
        catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException
            or JsonException or InvalidOperationException or ArgumentException)
        {
            runtime.Dispose();
            Logging.SaveLog(nameof(PanelProbePorts), error);
            return;
        }
        catch
        {
            runtime.Dispose();
            throw;
        }

        _runtimes.Add(runtime);
        foreach (var binding in bindings)
        {
            _ports.Add(binding.TargetId, binding.Port);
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
