using System.Text.Json.Nodes;
using ServiceLib.Services.Panel;

namespace v2rayN.Panel;

public sealed record PanelPoolPreference(string? Strategy, string? Member);

internal sealed record PanelPoolSettings(string Name, string Strategy, IReadOnlyList<string> Members, string? PreferredMember)
{
    public static IReadOnlyDictionary<string, string> StrategyNames { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["select"] = "手动选择",
        ["url-test"] = "自动测速",
        ["fallback"] = "故障转移",
        ["load-balance"] = "负载均衡",
    };

    public bool CanChooseMember => Strategy is ("select" or "url-test" or "fallback") && Members.Count > 0;
    public string? DefaultMember => CanChooseMember ? PreferredMember ?? Members[0] : null;
    public string StrategyLabel => StrategyNames.GetValueOrDefault(Strategy, Strategy);

    public static Dictionary<string, PanelPoolSettings> Read(PanelPortWorkspace workspace)
    {
        var groups = new Dictionary<string, PanelPoolSettings>(StringComparer.Ordinal);
        foreach (var group in workspace.Snapshot.Mihomo.ProxyGroups)
        {
            if ((string?)group["name"] is not { Length: > 0 } name
                || (string?)group["type"] is not { Length: > 0 } importedStrategy
                || group["proxies"] is not JsonArray proxies)
            {
                continue;
            }
            var preference = workspace.PoolPreferences.GetValueOrDefault(name);
            var strategy = preference?.Strategy is { } requested && StrategyNames.ContainsKey(requested) ? requested : importedStrategy;
            var members = proxies.Select(member => (string?)member).OfType<string>().ToArray();
            var preferred = strategy != "load-balance" && members.Contains(preference?.Member, StringComparer.Ordinal)
                ? preference!.Member : null;
            groups.Add(name, new PanelPoolSettings(name, strategy, members, preferred));
        }
        return groups;
    }

    public static PanelSnapshot ConfigureSnapshot(PanelSnapshot snapshot, IReadOnlyDictionary<string, PanelPoolSettings> pools)
    {
        var groups = snapshot.Mihomo.ProxyGroups.Select(group =>
        {
            if ((string?)group["name"] is not { } name || !pools.TryGetValue(name, out var pool)
                || pool.Strategy == (string?)group["type"])
            {
                return group;
            }

            var configured = (JsonObject)group.DeepClone();
            configured["type"] = pool.Strategy;
            if (pool.Strategy is "url-test" or "fallback")
            {
                configured["url"] ??= "https://cp.cloudflare.com/generate_204";
                configured["interval"] ??= 300;
            }
            if (pool.Strategy == "url-test")
            {
                configured["tolerance"] ??= 50;
            }
            if (pool.Strategy == "load-balance")
            {
                configured["strategy"] ??= "round-robin";
            }
            return configured;
        }).ToList();
        return new PanelSnapshot
        {
            SchemaVersion = snapshot.SchemaVersion,
            Name = snapshot.Name,
            SubjectId = snapshot.SubjectId,
            Targets = snapshot.Targets,
            Mihomo = new PanelMihomo { Proxies = snapshot.Mihomo.Proxies, ProxyGroups = groups },
        };
    }
}
