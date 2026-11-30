using System.Text.Json.Nodes;
using ServiceLib.Services.Panel;

namespace v2rayN.Panel;

internal sealed record PanelRouteLayout(
    PanelTarget Target,
    string Category,
    IReadOnlyList<string> UpstreamNames,
    IReadOnlyList<PanelTarget> AttachedTransitTargets,
    string? LandingLabel,
    int? MemberCount)
{
    public static IReadOnlyList<PanelRouteLayout> Build(PanelSnapshot snapshot)
    {
        var proxies = snapshot.Mihomo.Proxies.ToDictionary(proxy => (string)proxy["name"]!, StringComparer.Ordinal);
        var groups = snapshot.Mihomo.ProxyGroups.ToDictionary(group => (string)group["name"]!, StringComparer.Ordinal);
        var chainTargets = snapshot.Targets.Where(target => target.Kind == "chain" && target.Mihomo is not null)
            .ToDictionary(target => target.Mihomo!, StringComparer.Ordinal);
        var upstreams = chainTargets.Keys.ToDictionary(name => name, TraceUpstreams, StringComparer.Ordinal);
        var transitNames = upstreams.Values.SelectMany(names => names).ToHashSet(StringComparer.Ordinal);
        var assignedTransitTargets = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<PanelRouteLayout>(snapshot.Targets.Count);
        foreach (var target in snapshot.Targets)
        {
            var routeName = target.Mihomo;
            if (target.Kind == "chain" && routeName is not null && transitNames.Contains(routeName))
            {
                continue;
            }
            var upstreamNames = routeName is not null ? upstreams.GetValueOrDefault(routeName) ?? [] : [];
            var attached = upstreamNames.Where(name => chainTargets.ContainsKey(name) && assignedTransitTargets.Add(name))
                .Select(name => chainTargets[name]).ToArray();
            var group = routeName is not null ? groups.GetValueOrDefault(routeName) : null;
            var category = target.Source == "vpngate" ? "vpngate" : target.Kind;
            if (category == "chain" && upstreamNames.Count == 0 && group is not null)
            {
                category = "pool";
            }
            var landing = category == "chain" && routeName is not null && proxies.TryGetValue(routeName, out var proxy)
                ? ProxyEndpoint(proxy)
                : null;
            rows.Add(new(target, category, upstreamNames, attached, landing, (group?["proxies"] as JsonArray)?.Count));
        }
        return rows;

        IReadOnlyList<string> TraceUpstreams(string routeName)
        {
            var names = new List<string>();
            var visitedRoutes = new HashSet<string>(StringComparer.Ordinal) { routeName };
            Visit(routeName);
            return names;

            void Visit(string route)
            {
                var pendingMembers = new Stack<string>();
                var visitedMembers = new HashSet<string>(StringComparer.Ordinal);
                pendingMembers.Push(route);
                while (pendingMembers.TryPop(out var member))
                {
                    if (!visitedMembers.Add(member))
                    {
                        continue;
                    }
                    if (groups.TryGetValue(member, out var pool) && pool["proxies"] is JsonArray children)
                    {
                        foreach (var child in children.Reverse())
                        {
                            pendingMembers.Push((string)child!);
                        }
                    }
                    else if (proxies.TryGetValue(member, out var proxy) && (string?)proxy["dialer-proxy"] is { Length: > 0 } upstream
                        && visitedRoutes.Add(upstream))
                    {
                        Visit(upstream);
                        names.Add(upstream);
                    }
                }
            }
        }
    }

    private static string? ProxyEndpoint(JsonObject proxy)
    {
        if ((string?)proxy["server"] is not { Length: > 0 } host)
        {
            return null;
        }
        if (proxy["port"] is not { } port)
        {
            return host;
        }
        return host.Contains(':') && !host.StartsWith('[') ? $"[{host}]:{port}" : $"{host}:{port}";
    }
}
