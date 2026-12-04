using System.Text.Json.Nodes;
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

    public static async Task<string> RefreshActiveAsync(PanelPortWorkspace workspace, Func<string, PanelTarget, Task> activate)
    {
        if (ConfigTextHandler.Config.IndexId != PanelTargetIdentity.ManagedProfileId)
        {
            return string.Empty;
        }

        var primary = await ConfigDbQuery.GetProfileItem(PanelTargetIdentity.ManagedProfileId);
        if (PanelTargetIdentity.FromManagedProfile(primary) is not { } key)
        {
            return string.Empty;
        }

        var endpoint = PanelSubscription.FromLink(workspace.Link).Endpoint;
        var target = workspace.Snapshot.Targets.FirstOrDefault(item => PanelTargetIdentity.ForTarget(endpoint, item.Id) == key);
        if (target is null || CoreFor(target) is not { } core)
        {
            return "当前主节点不在新订阅中或不再支持主节点内核，原配置未改。";
        }

        var path = Utils.GetConfigPath(primary!.Address);
        if (primary.CoreType == core && primary.Remarks == target.Name && primary.Port == (target.RemotePort ?? 0)
            && File.Exists(path)
            && JsonNode.DeepEquals(JsonNode.Parse(await File.ReadAllTextAsync(path)), GetOutbound(target, core)))
        {
            return string.Empty;
        }

        await activate(workspace.Link, target);
        return $"主节点「{target.Name}」已应用新配置。";
    }

    public static async Task ActivateAsync(string link, PanelTarget target, Func<Task<bool>> reload)
    {
        var core = CoreFor(target) ?? throw new InvalidDataException("请选择支持 Xray 或 sing-box 的单节点作为主节点。");
        var info = CoreInfoManager.Instance.GetCoreInfo(core);
        if (string.IsNullOrEmpty(CoreInfoManager.Instance.GetCoreExecFile(info, out _)))
        {
            throw new InvalidDataException($"请安装 {PanelPortConfiguration.CoreLabel(core)} 内核。");
        }

        var endpoint = PanelSubscription.FromLink(link).Endpoint;
        var targetKey = PanelTargetIdentity.ForTarget(endpoint, target.Id);
        var profileId = PanelTargetIdentity.ManagedProfileId;
        var previous = await ConfigDbQuery.GetProfileItem(profileId);
        if (previous is not null && PanelTargetIdentity.FromManagedProfile(previous) is null)
        {
            throw new InvalidDataException("主节点记录已被其他配置占用。");
        }

        var candidate = new ProfileItem
        {
            IndexId = profileId,
            ConfigType = EConfigType.Outbound,
            CoreType = core,
            Remarks = target.Name,
            Port = target.RemotePort ?? 0,
            Address = $"{targetKey}.{Guid.NewGuid():N}.json",
        };
        var outbound = GetOutbound(target, core);
        var endpointOutbound = core == ECoreType.sing_box && (string?)outbound["type"] is "wireguard" or "masque";
        candidate.SetProtocolExtra(new ProtocolExtraItem { IsSingboxEndpoint = endpointOutbound ? true : null });

        var config = ConfigTextHandler.Config;
        var previousIndex = config.IndexId;
        var previousPreIndex = config.PreIndexId;
        var measurements = ProfileExManager.Instance;
        var oldMeasurement = measurements.ReadMeasurements(profileId);
        var path = Utils.GetConfigPath(candidate.Address);
        var staged = false;
        try
        {
            await File.WriteAllTextAsync(path, outbound.ToJsonString());
            await ConfigDbHandler.AddServerCommon(candidate);
            staged = true;
            measurements.SetTestDelay(profileId, 0);
            measurements.SetTestSpeed(profileId, 0);
            measurements.SetTestIpInfo(profileId, string.Empty);
            measurements.SetTestMessage(profileId, string.Empty);
            if (previousIndex != profileId)
            {
                config.PreIndexId = previousIndex;
                config.IndexId = profileId;
                await SaveSelectionAsync();
            }

            if (!await reload() || config.IndexId != profileId)
            {
                throw new InvalidDataException("新主节点未能启动。");
            }
        }
        catch (Exception activationError)
        {
            try
            {
                if (staged)
                {
                    measurements.SetTestDelay(profileId, oldMeasurement.Delay);
                    measurements.SetTestSpeed(profileId, oldMeasurement.Speed);
                    measurements.SetTestIpInfo(profileId, oldMeasurement.IpInfo ?? string.Empty);
                    measurements.SetTestMessage(profileId, oldMeasurement.Message ?? string.Empty);
                    if (previous is null)
                    {
                        await SQLiteHelper.Instance.DeleteAsync(candidate);
                    }
                    else
                    {
                        await ConfigDbHandler.AddServerCommon(previous);
                    }
                    if (config.IndexId == profileId)
                    {
                        config.IndexId = previousIndex;
                        config.PreIndexId = previousPreIndex;
                        await SaveSelectionAsync();
                        if (!string.IsNullOrEmpty(previousIndex) && !await reload())
                        {
                            throw new IOException("原主节点配置已恢复，但内核未能重新启动。");
                        }
                    }
                }
                File.Delete(path);
            }
            catch (Exception rollbackError)
            {
                Logging.SaveLog(nameof(PanelPrimaryProfile), activationError);
                Logging.SaveLog(nameof(PanelPrimaryProfile), rollbackError);
                throw new InvalidDataException("新主节点未能应用，原配置未能完整恢复，请检查运行日志。", rollbackError);
            }
            throw new InvalidDataException(staged ? "新主节点未能应用，已恢复原配置。" : "无法保存新主节点，原配置未改。", activationError);
        }
        await measurements.SaveTo();
    }

    private static JsonObject GetOutbound(PanelTarget target, ECoreType core) =>
        target.Native[core == ECoreType.Xray ? "xray" : "sing-box"];

    private static async Task SaveSelectionAsync()
    {
        if (await ConfigTextHandler.SaveConfig() != 0)
        {
            throw new IOException("保存主节点选择失败。");
        }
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
