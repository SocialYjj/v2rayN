using System.Text.RegularExpressions;
using ServiceLib.Helper;
using ServiceLib.Services.Panel;

namespace v2rayN.Panel;

internal static class PanelPrimaryProfile
{
    private static readonly Regex _legacyIndex = new(@"\Apanel-[0-9A-F]{64}\z", RegexOptions.CultureInvariant);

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

    public static async Task<string?> ReadManagedTargetKeyAsync()
    {
        var profile = await ConfigDbQuery.GetProfileItem(PanelTargetIdentity.ManagedProfileId);
        return PanelTargetIdentity.FromManagedProfile(profile);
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
            var managed = profiles.FirstOrDefault(profile => profile.IndexId == PanelTargetIdentity.ManagedProfileId);
            if (managed is null || PanelTargetIdentity.FromManagedProfile(managed) is not null)
            {
                var legacyIndex = current.IndexId;
                current.IndexId = PanelTargetIdentity.ManagedProfileId;
                await ConfigDbHandler.AddServerCommon(current);
                current.IndexId = legacyIndex;
                config.IndexId = PanelTargetIdentity.ManagedProfileId;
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
        var targetKey = PanelTargetIdentity.ForTarget(source.Endpoint, target.Id);
        var profileId = PanelTargetIdentity.ManagedProfileId;
        var primary = await ConfigDbQuery.GetProfileItem(profileId);
        var previousTargetKey = PanelTargetIdentity.FromManagedProfile(primary);
        if (primary is not null && previousTargetKey is null)
        {
            throw new InvalidDataException("主节点记录已被其他配置占用。");
        }
        var targetChanged = previousTargetKey != targetKey;
        primary ??= new ProfileItem { IndexId = profileId };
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
            measurements.SetTestDelay(profileId, 0);
            measurements.SetTestSpeed(profileId, 0);
            measurements.SetTestIpInfo(profileId, string.Empty);
            measurements.SetTestMessage(profileId, string.Empty);
            await measurements.SaveTo();
        }
        return primary;
    }

    private static void RemoveAbandonedVersions(IEnumerable<ProfileItem> profiles)
    {
        var referenced = profiles.Select(profile => profile.Address).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A reload or test may still be reading an earlier outbound during the current session.
        foreach (var path in Directory.EnumerateFiles(Utils.GetConfigPath(), "panel-*.json"))
        {
            var name = Path.GetFileName(path);
            if (PanelTargetIdentity.ParseOutboundName(name) is { Versioned: true }
                && !referenced.Contains(name) && !referenced.Contains(path))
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
