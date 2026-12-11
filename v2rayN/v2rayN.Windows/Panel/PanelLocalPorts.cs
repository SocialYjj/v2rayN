using System.Net;
using System.Net.Sockets;
using ServiceLib.Services.Panel;

namespace v2rayN.Panel;

internal static class PanelLocalPorts
{
    public static IReadOnlySet<int> ReservedMainPorts() => MainPorts();

    public static void EnsureSeparateFromMain(IEnumerable<PanelPortBinding> bindings)
    {
        var mainPorts = MainPorts();
        foreach (var binding in bindings)
        {
            if (mainPorts.Contains(binding.Port))
            {
                throw new InvalidDataException($"端口 {binding.Port} 供 v2rayN 主节点使用，请输入其他端口。");
            }
        }
    }

    public static IReadOnlyList<PanelPortBinding> CreateProbeBindings(
        IEnumerable<PanelTarget> targets, IReadOnlyList<PanelPortBinding> savedBindings,
        IReadOnlyList<PanelPortBinding> activeBindings, IReadOnlySet<ECoreType> unavailableCores)
    {
        var installedCores = PanelPortConfiguration.Cores.Where(core =>
        {
            var manager = CoreInfoManager.Instance;
            return !unavailableCores.Contains(core)
                && !string.IsNullOrEmpty(manager.GetCoreExecFile(manager.GetCoreInfo(core), out _));
        }).ToHashSet();
        var preferredBindings = savedBindings.OrderBy(binding => binding.Port).ToLookup(binding => binding.TargetId, StringComparer.Ordinal);
        var unavailable = MainPorts();
        unavailable.UnionWith(savedBindings.Concat(activeBindings).Select(binding => binding.Port));
        var bindings = new List<PanelPortBinding>();
        foreach (var target in targets)
        {
            if (PanelPortConfiguration.ProbeCoreFor(target, preferredBindings[target.Id].FirstOrDefault(), installedCores) is { } core)
            {
                bindings.Add(new PanelPortBinding(Allocate(unavailable), target.Id, core));
            }
        }
        return bindings;
    }

    public static int AllocateAuxiliaryPort(IEnumerable<PanelPortBinding> reservedBindings)
    {
        var unavailable = MainPorts();
        unavailable.UnionWith(reservedBindings.Select(binding => binding.Port));
        return Allocate(unavailable);
    }

    private static HashSet<int> MainPorts()
    {
        var app = AppManager.Instance;
        var ports = Enum.GetValues<EInboundProtocol>().Select(app.GetLocalPort).ToHashSet();
        ports.Add(10808);
        ports.Add(app.StatePort);
        ports.Add(app.StatePort2);
        return ports;
    }

    private static int Allocate(HashSet<int> unavailable)
    {
        for (var attempt = 0; attempt < 64; attempt++)
        {
            try
            {
                using var tcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
                {
                    ExclusiveAddressUse = true,
                };
                tcp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                var port = ((IPEndPoint)tcp.LocalEndPoint!).Port;
                if (!unavailable.Add(port))
                {
                    continue;
                }
                using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
                {
                    ExclusiveAddressUse = true,
                };
                udp.Bind(new IPEndPoint(IPAddress.Loopback, port));
                return port;
            }
            catch (SocketException)
            {
                // A TCP port chosen by Windows may already be occupied for UDP.
            }
        }
        throw new InvalidDataException("找不到空闲的本地代理端口。");
    }
}
