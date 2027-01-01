namespace ServiceLib.Services.Panel;

public sealed record PanelCoreConfiguration(ECoreType Core, IReadOnlyList<int> Ports, string Contents);

public sealed record PanelPortSyncResult(
    List<PanelPortBinding> Bindings,
    int AddedCount,
    int UpdatedCount,
    int SkippedConflictCount,
    int RemovedCount = 0);

public static class PanelPortConfiguration
{
    public static IReadOnlyList<ECoreType> Cores { get; } = Array.AsReadOnly(
        new[] { ECoreType.Xray, ECoreType.sing_box, ECoreType.mihomo });

    public static bool HasSuggestedPorts(PanelSnapshot snapshot) => snapshot.Targets.Any(target =>
        target.SuggestedPort is >= 1 and <= 65535 && Cores.Any(target.Supports));

    public static PanelPortSyncResult ApplySuggestedBindings(
        PanelSnapshot snapshot,
        IEnumerable<PanelPortBinding>? currentBindings = null,
        IReadOnlySet<int>? reservedPorts = null)
    {
        var preferredCores = new Dictionary<string, ECoreType>(StringComparer.Ordinal);
        if (currentBindings is not null)
        {
            foreach (var binding in MoveXrayOnlyRealityBindings(snapshot, currentBindings))
            {
                preferredCores.TryAdd(binding.TargetId, binding.Core);
            }
        }

        var usedPorts = new HashSet<int>();
        var bindings = new List<PanelPortBinding>();
        var skippedConflicts = 0;
        foreach (var target in snapshot.Targets)
        {
            if (target.SuggestedPort is not (>= 1 and <= 65535))
            {
                continue;
            }
            var port = target.SuggestedPort.Value;
            var core = preferredCores.TryGetValue(target.Id, out var savedCore) && target.Supports(savedCore)
                ? savedCore
                : Cores.FirstOrDefault(target.Supports);
            if (core == default)
            {
                continue;
            }
            if (reservedPorts?.Contains(port) == true || !usedPorts.Add(port))
            {
                skippedConflicts++;
                continue;
            }
            bindings.Add(new PanelPortBinding(port, target.Id, core));
        }
        return new PanelPortSyncResult(bindings, bindings.Count, 0, skippedConflicts);
    }

    public static PanelPortSyncResult SyncSuggestedBindings(
        PanelSnapshot snapshot,
        PanelSnapshot? previousSnapshot,
        IEnumerable<PanelPortBinding> currentBindings,
        IReadOnlySet<int>? reservedPorts = null)
    {
        var bindings = MoveXrayOnlyRealityBindings(snapshot, currentBindings);
        var previousSuggested = previousSnapshot?.Targets
            .Where(target => target.SuggestedPort is >= 1 and <= 65535)
            .ToDictionary(target => target.Id, target => target.SuggestedPort!.Value, StringComparer.Ordinal)
            ?? new Dictionary<string, int>(StringComparer.Ordinal);
        var targetsById = snapshot.Targets.ToDictionary(target => target.Id, StringComparer.Ordinal);
        var incomingSuggestedPorts = snapshot.Targets
            .Where(target => target.SuggestedPort is >= 1 and <= 65535 && Cores.Any(target.Supports))
            .Select(target => target.SuggestedPort!.Value)
            .ToHashSet();

        var removedCount = 0;
        for (var i = bindings.Count - 1; i >= 0; i--)
        {
            var binding = bindings[i];
            var targetExists = targetsById.TryGetValue(binding.TargetId, out var target);
            var incomingHasPort = targetExists && target!.SuggestedPort is >= 1 and <= 65535;
            var wasUnmodifiedPanelPort = previousSuggested.TryGetValue(binding.TargetId, out var oldPort)
                && binding.Port == oldPort;
            if ((wasUnmodifiedPanelPort && !incomingHasPort)
                || (!targetExists && incomingSuggestedPorts.Contains(binding.Port)))
            {
                bindings.RemoveAt(i);
                removedCount++;
            }
        }

        var candidateMoves = new Dictionary<int, (int NewPort, ECoreType Core)>();
        var portsByTarget = bindings.ToLookup(binding => binding.TargetId, binding => binding.Port, StringComparer.Ordinal);
        for (var i = 0; i < bindings.Count; i++)
        {
            var binding = bindings[i];
            if (!targetsById.TryGetValue(binding.TargetId, out var target)
                || target.SuggestedPort is not (>= 1 and <= 65535))
            {
                continue;
            }
            var newPort = target.SuggestedPort.Value;
            if (!previousSuggested.TryGetValue(binding.TargetId, out var oldPort)
                || oldPort == newPort
                || binding.Port != oldPort
                || portsByTarget[binding.TargetId].Contains(newPort))
            {
                continue;
            }
            var core = target.Supports(binding.Core) ? binding.Core : Cores.FirstOrDefault(target.Supports);
            if (core != default)
            {
                candidateMoves[i] = (newPort, core);
            }
        }

        var skippedConflicts = 0;
        bool pruned;
        do
        {
            pruned = false;
            var stationaryPorts = bindings
                .Select((binding, index) => (binding.Port, index))
                .Where(entry => !candidateMoves.ContainsKey(entry.index))
                .Select(entry => entry.Port)
                .ToHashSet();
            var claimedNewPorts = new HashSet<int>();
            var toDrop = new List<int>();
            foreach (var (index, move) in candidateMoves)
            {
                if (stationaryPorts.Contains(move.NewPort)
                    || reservedPorts?.Contains(move.NewPort) == true
                    || !claimedNewPorts.Add(move.NewPort))
                {
                    toDrop.Add(index);
                }
            }
            foreach (var index in toDrop)
            {
                candidateMoves.Remove(index);
                skippedConflicts++;
                pruned = true;
            }
        } while (pruned);

        var updatedCount = 0;
        foreach (var (index, move) in candidateMoves)
        {
            bindings[index] = bindings[index] with { Port = move.NewPort, Core = move.Core };
            updatedCount++;
        }

        var occupiedPorts = bindings.Select(binding => binding.Port).ToHashSet();
        var boundTargets = bindings.Select(binding => binding.TargetId).ToHashSet(StringComparer.Ordinal);
        var addedCount = 0;
        foreach (var target in snapshot.Targets)
        {
            if (target.SuggestedPort is not (>= 1 and <= 65535) || boundTargets.Contains(target.Id))
            {
                continue;
            }
            var port = target.SuggestedPort.Value;
            var core = Cores.FirstOrDefault(target.Supports);
            if (core == default)
            {
                continue;
            }
            if (reservedPorts?.Contains(port) == true || !occupiedPorts.Add(port))
            {
                skippedConflicts++;
                continue;
            }
            bindings.Add(new PanelPortBinding(port, target.Id, core));
            boundTargets.Add(target.Id);
            addedCount++;
        }

        return new PanelPortSyncResult(bindings, addedCount, updatedCount, skippedConflicts, removedCount);
    }

    public static string CoreLabel(ECoreType core) => core switch
    {
        ECoreType.sing_box => "sing-box",
        ECoreType.mihomo => "Mihomo",
        _ => core.ToString(),
    };

    public static ECoreType? ProbeCoreFor(PanelTarget target, PanelPortBinding? savedBinding, IReadOnlySet<ECoreType> installed)
    {
        if (savedBinding is not null)
        {
            return installed.Contains(savedBinding.Core) && target.Supports(savedBinding.Core) ? savedBinding.Core : null;
        }
        foreach (var core in Cores)
        {
            if (installed.Contains(core) && target.Supports(core))
            {
                return core;
            }
        }
        return null;
    }

    public static List<PanelPortBinding> MoveXrayOnlyRealityBindings(PanelSnapshot snapshot, IEnumerable<PanelPortBinding> bindings)
    {
        var xrayOnlyNodes = snapshot.Targets.Where(target => target is { Kind: "node", Protocol: "vless", Tls: "REALITY", Mihomo: null }
                && target.Native.Count == 1 && target.Supports(ECoreType.Xray))
            .Select(target => target.Id).ToHashSet(StringComparer.Ordinal);
        return bindings.Select(binding => binding.Core is ECoreType.mihomo or ECoreType.sing_box && xrayOnlyNodes.Contains(binding.TargetId)
            ? binding with { Core = ECoreType.Xray } : binding).ToList();
    }

    public static void ValidatePorts(IEnumerable<PanelPortBinding> bindings)
    {
        var occupiedPorts = new HashSet<int>();
        foreach (var binding in bindings)
        {
            if (binding.Port is < 1 or > 65535)
            {
                throw new InvalidDataException("端口号须在 1 到 65535 之间。");
            }
            if (!occupiedPorts.Add(binding.Port))
            {
                throw new InvalidDataException($"端口 {binding.Port} 已绑定。");
            }
        }
    }

    public static IReadOnlyList<PanelCoreConfiguration> Build(PanelSnapshot snapshot, IReadOnlyList<PanelPortBinding> bindings)
    {
        ValidatePorts(bindings);
        var targets = snapshot.Targets.ToDictionary(target => target.Id, StringComparer.Ordinal);
        var routes = new List<PortRoute>();
        foreach (var binding in bindings)
        {
            if (!targets.TryGetValue(binding.TargetId, out var target))
            {
                throw new InvalidDataException($"端口 {binding.Port} 的目标已下线，请调整绑定。");
            }
            if (!target.Supports(binding.Core))
            {
                throw new InvalidDataException($"端口 {binding.Port} 的目标不支持 {CoreLabel(binding.Core)}。");
            }
            routes.Add(new PortRoute(binding, target));
        }

        return routes.GroupBy(route => route.Binding.Core).Select(group =>
        {
            var ports = group.OrderBy(route => route.Binding.Port).ToList();
            var contents = group.Key switch
            {
                ECoreType.Xray => Xray(ports).ToJsonString(),
                ECoreType.sing_box => SingBox(ports).ToJsonString(),
                ECoreType.mihomo => YamlUtils.ToYaml(Mihomo(ports, snapshot.Mihomo)),
                _ => throw new InvalidDataException("不支持所选内核。"),
            };
            return new PanelCoreConfiguration(group.Key, ports.Select(route => route.Binding.Port).ToArray(), contents);
        }).ToArray();
    }

    private static JsonObject Xray(List<PortRoute> ports)
    {
        var inbounds = new JsonArray();
        var outbounds = new JsonArray(new JsonObject { ["tag"] = "blocked", ["protocol"] = "blackhole" });
        var rules = new JsonArray();
        foreach (var route in ports)
        {
            inbounds.Add(new JsonObject
            {
                ["tag"] = route.Inbound, ["listen"] = Global.Loopback, ["port"] = route.Binding.Port,
                ["protocol"] = "socks", ["settings"] = new JsonObject { ["auth"] = "noauth", ["udp"] = true },
            });
            outbounds.Add(NativeOutbound(route, "xray"));
            rules.Add(new JsonObject
            {
                ["type"] = "field", ["inboundTag"] = new JsonArray(route.Inbound), ["outboundTag"] = route.Outbound,
            });
        }
        return new JsonObject
        {
            ["log"] = new JsonObject { ["loglevel"] = "warning" },
            ["inbounds"] = inbounds, ["outbounds"] = outbounds, ["routing"] = new JsonObject { ["rules"] = rules },
        };
    }

    private static JsonObject SingBox(List<PortRoute> ports)
    {
        var inbounds = new JsonArray();
        var outbounds = new JsonArray();
        var rules = new JsonArray();
        foreach (var route in ports)
        {
            inbounds.Add(new JsonObject
            {
                ["type"] = "socks", ["tag"] = route.Inbound, ["listen"] = Global.Loopback,
                ["listen_port"] = route.Binding.Port,
            });
            outbounds.Add(NativeOutbound(route, "sing-box"));
            rules.Add(new JsonObject
            {
                ["inbound"] = new JsonArray(route.Inbound), ["action"] = "route", ["outbound"] = route.Outbound,
            });
        }
        rules.Add(new JsonObject { ["action"] = "reject" });
        return new JsonObject
        {
            ["log"] = new JsonObject { ["level"] = "warn" },
            ["inbounds"] = inbounds, ["outbounds"] = outbounds, ["route"] = new JsonObject { ["rules"] = rules },
        };
    }

    private static JsonObject NativeOutbound(PortRoute route, string core)
    {
        var outbound = (JsonObject)route.Target.Native[core].DeepClone();
        outbound["tag"] = route.Outbound;
        return outbound;
    }

    public static JsonObject BuildMihomoPrimary(PanelMihomo snapshot, string name)
    {
        var (proxies, groups) = MihomoDependencies(snapshot, [name]);
        var primary = proxies.OfType<JsonObject>().SingleOrDefault(proxy => (string?)proxy["name"] == name)
            ?? throw new InvalidDataException("主节点缺少对应的 Mihomo 出站。");
        // Rule text uses a fixed target, never a subscription-supplied display name (which may contain commas).
        if (proxies.Concat(groups).Any(node => node != primary && (string?)node?["name"] == Global.ProxyTag))
        {
            throw new InvalidDataException("Mihomo 上游名称与主节点出站名称冲突。");
        }
        primary["name"] = Global.ProxyTag;
        return new JsonObject { ["proxies"] = proxies, ["proxy-groups"] = groups };
    }

    private static (JsonArray Proxies, JsonArray Groups) MihomoDependencies(PanelMihomo snapshot, IEnumerable<string> targets)
    {
        var availableProxies = snapshot.Proxies.ToDictionary(proxy => (string)proxy["name"]!, StringComparer.Ordinal);
        var availableGroups = snapshot.ProxyGroups.ToDictionary(group => (string)group["name"]!, StringComparer.Ordinal);
        var proxies = new JsonArray();
        var groups = new JsonArray();
        var included = new HashSet<string>(["DIRECT", "REJECT", "REJECT-DROP", "PASS", "COMPATIBLE"], StringComparer.Ordinal);
        var stack = new HashSet<string>(StringComparer.Ordinal);

        void Include(string name)
        {
            if (included.Contains(name))
            {
                return;
            }
            if (!stack.Add(name))
            {
                throw new InvalidDataException("节点池或链式代理存在循环引用。");
            }
            if (availableProxies.TryGetValue(name, out var proxy))
            {
                if ((string?)proxy["dialer-proxy"] is { Length: > 0 } upstream)
                {
                    Include(upstream);
                }
                proxies.Add(proxy.DeepClone());
            }
            else if (availableGroups.TryGetValue(name, out var group) && group["proxies"] is JsonArray members)
            {
                foreach (var member in members)
                {
                    Include((string)member!);
                }
                groups.Add(group.DeepClone());
            }
            else
            {
                throw new InvalidDataException("节点池或链式代理缺少依赖。");
            }
            stack.Remove(name);
            included.Add(name);
        }

        foreach (var name in targets)
        {
            Include(name);
        }
        return (proxies, groups);
    }

    private static JsonObject Mihomo(List<PortRoute> ports, PanelMihomo snapshot)
    {
        var (proxies, groups) = MihomoDependencies(snapshot, ports.Select(route => route.Target.Mihomo!));
        var listeners = new JsonArray();
        foreach (var route in ports)
        {
            listeners.Add(new JsonObject
            {
                ["name"] = route.Inbound, ["type"] = "socks", ["listen"] = Global.Loopback,
                ["port"] = route.Binding.Port, ["udp"] = true, ["proxy"] = route.Target.Mihomo,
            });
        }
        return new JsonObject
        {
            ["mode"] = "global", ["allow-lan"] = false, ["ipv6"] = true, ["log-level"] = "warning",
            ["proxies"] = proxies, ["proxy-groups"] = groups, ["listeners"] = listeners,
        };
    }

    private sealed record PortRoute(PanelPortBinding Binding, PanelTarget Target)
    {
        public string Inbound => $"port-{Binding.Port}";
        public string Outbound => $"exit-{Binding.Port}";
    }
}
