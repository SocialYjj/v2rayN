using System.Security.Cryptography;
using System.Text.RegularExpressions;
using ServiceLib.Helper;
using ServiceLib.Services.Panel;

namespace v2rayN.Panel;

internal static class PanelPrimaryProfile
{
    public const string ManagedIndexId = "panel-primary";
    private static readonly Regex _legacyIndex = new(@"\Apanel-[0-9A-F]{64}\z", RegexOptions.CultureInvariant);
    private static readonly Regex _outboundFile = new(@"\A(panel-[0-9A-F]{64})(?:\.([0-9a-f]{32}))?\.json\z", RegexOptions.CultureInvariant);

    public static ECoreType? CoreFor(PanelTarget? target)
    {
        if (target?.Kind != "node")
        {
            return null;
        }
        if (target.Supports(ECoreType.Xray))
        {
            return ECoreType.Xray;
        }
        return target.Supports(ECoreType.sing_box) ? ECoreType.sing_box : null;
    }

    public static string TargetKey(Uri subscriptionEndpoint, string targetId)
    {
        var fingerprint = SHA256.HashData(Encoding.UTF8.GetBytes($"{subscriptionEndpoint.AbsoluteUri}\n{targetId}"));
        return $"panel-{Convert.ToHexString(fingerprint)}";
    }

    public static async Task<string?> ReadManagedTargetKeyAsync()
    {
        var profile = await ConfigDbQuery.GetProfileItem(ManagedIndexId);
        return ReadTargetKey(profile);
    }

    public static async Task PrepareStoredPrimaryAsync()
    {
        var config = ConfigTextHandler.Config;
        var profiles = await ConfigDbQuery.ProfileItems(string.Empty) ?? [];
        RemoveAbandonedVersions(profiles);
        var legacyProfiles = profiles.Where(profile => profile.ConfigType == EConfigType.Outbound
            && string.IsNullOrEmpty(profile.Subid)
            && _legacyIndex.IsMatch(profile.IndexId)
            && profile.Address == profile.IndexId + ".json").ToArray();
        if (legacyProfiles.Length == 0)
        {
            return;
        }

        var current = legacyProfiles.FirstOrDefault(profile => profile.IndexId == config.IndexId);
        if (current is not null && File.Exists(Utils.GetConfigPath(current.Address)))
        {
            var managed = profiles.FirstOrDefault(profile => profile.IndexId == ManagedIndexId);
            if (managed is null || ReadTargetKey(managed) is not null)
            {
                var legacyIndex = current.IndexId;
                current.IndexId = ManagedIndexId;
                await ConfigDbHandler.AddServerCommon(current);
                current.IndexId = legacyIndex;
                config.IndexId = ManagedIndexId;
                if (await ConfigTextHandler.SaveConfig() != 0)
                {
                    config.IndexId = legacyIndex;
                    throw new IOException("保存聚合面板主节点失败。");
                }
            }
        }

        var referencedIndexes = profiles.Where(profile => profile.ConfigType.IsGroupType())
            .SelectMany(profile => (profile.GetProtocolExtra().ChildItems ?? "").Split(',',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToHashSet(StringComparer.Ordinal);
        var redundant = legacyProfiles.Where(profile => profile.IndexId != config.IndexId
            && !referencedIndexes.Contains(profile.IndexId)).ToArray();
        foreach (var profile in redundant)
        {
            await SQLiteHelper.Instance.DeleteAsync(profile);
        }
    }

    public static async Task<ProfileItem> SaveAsync(string link, PanelTarget target)
    {
        var core = CoreFor(target) ?? throw new InvalidDataException("请选择支持 Xray 或 sing-box 的单节点作为主节点。");
        var info = CoreInfoManager.Instance.GetCoreInfo(core);
        if (string.IsNullOrEmpty(CoreInfoManager.Instance.GetCoreExecFile(info, out _)))
        {
            throw new InvalidDataException($"请安装 {PanelPortConfiguration.CoreLabel(core)} 内核。");
        }

        var source = PanelSubscription.FromLink(link);
        var targetKey = TargetKey(source.Endpoint, target.Id);
        var primary = await ConfigDbQuery.GetProfileItem(ManagedIndexId);
        if (primary is not null && ReadTargetKey(primary) is null)
        {
            throw new InvalidDataException("主节点记录已被其他配置占用。");
        }
        var targetChanged = ReadTargetKey(primary) != targetKey;
        primary ??= new ProfileItem { IndexId = ManagedIndexId };
        primary.ConfigType = EConfigType.Outbound;
        primary.CoreType = core;
        primary.Remarks = target.Name;
        primary.Port = target.RemotePort ?? 0;
        primary.Address = $"{targetKey}.{Guid.NewGuid():N}.json";

        var outbound = target.Native[core == ECoreType.Xray ? "xray" : "sing-box"];
        var endpoint = core == ECoreType.sing_box && (string?)outbound["type"] is "wireguard" or "masque";
        primary.SetProtocolExtra(new ProtocolExtraItem { IsSingboxEndpoint = endpoint ? true : null });

        var path = Utils.GetConfigPath(primary.Address);
        try
        {
            await File.WriteAllTextAsync(path, outbound.ToJsonString());
            await ConfigDbHandler.AddServerCommon(primary);
        }
        catch
        {
            File.Delete(path);
            throw;
        }

        if (targetChanged)
        {
            var measurements = ProfileExManager.Instance;
            measurements.SetTestDelay(ManagedIndexId, 0);
            measurements.SetTestSpeed(ManagedIndexId, 0);
            measurements.SetTestIpInfo(ManagedIndexId, string.Empty);
            measurements.SetTestMessage(ManagedIndexId, string.Empty);
            await measurements.SaveTo();
        }
        return primary;
    }

    private static string? ReadTargetKey(ProfileItem? profile)
    {
        if (profile is not { ConfigType: EConfigType.Outbound, Address: { Length: > 0 } address })
        {
            return null;
        }
        var match = _outboundFile.Match(address);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static void RemoveAbandonedVersions(IEnumerable<ProfileItem> profiles)
    {
        var referenced = profiles.Select(profile => profile.Address).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A reload or test may still be reading an earlier outbound during the current session.
        foreach (var path in Directory.EnumerateFiles(Utils.GetConfigPath(), "panel-*.json"))
        {
            var name = Path.GetFileName(path);
            if (_outboundFile.Match(name).Groups[2].Success && !referenced.Contains(name) && !referenced.Contains(path))
            {
                try
                {
                    File.Delete(path);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    Logging.SaveLog(nameof(PanelPrimaryProfile), error);
                }
            }
        }
    }
}
