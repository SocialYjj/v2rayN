using ServiceLib.Services.Panel;

namespace ServiceLib.Services;

public partial class UpdateService(DownloadService downloadService, Config config, Func<bool, string, Task> updateFunc)
{
    private readonly Config? _config = config;
    private readonly Func<bool, string, Task>? _updateFunc = updateFunc;
    private static readonly string _tag = "UpdateService";

    private GitHubReleaseSource ReleaseSource => field ??= new(downloadService, progress => UpdateFunc(false, GetProgressMsg(progress)));

    public async Task CheckUpdateGuiN(bool preRelease, CancellationToken cancellationToken = default)
    {
        var url = string.Empty;
        var fileName = string.Empty;

        downloadService.UpdateCompleted += (sender2, args) =>
        {
            if (args.Success)
            {
                _ = UpdateFunc(false, ResUI.MsgDownloadV2rayCoreSuccessfully);
                _ = UpdateFunc(true, Utils.UrlEncode(fileName));
            }
            else
            {
                _ = UpdateFunc(false, args.Msg);
            }
        };
        downloadService.Error += (sender2, args) =>
        {
            var ex = args.GetException();
            var message = ex.Message;
            if (ex.InnerException != null)
            {
                message += " | " + ex.InnerException.Message;
            }
            _ = UpdateFunc(false, message);
        };

        await UpdateFunc(false, string.Format(ResUI.MsgStartUpdating, ECoreType.v2rayN));
        var result = await CheckUpdateAsync(ECoreType.v2rayN, preRelease, cancellationToken);
        if (result.Success)
        {
            await UpdateFunc(false, string.Format(ResUI.MsgParsingSuccessfully, ECoreType.v2rayN));
            await UpdateFunc(false, result.Msg);

            url = result.Url!;
            fileName = Utils.GetTempPath(Utils.GetGuid());
            await downloadService.DownloadFileAsync(new() { FileUrl = url, FilePath = fileName }, cancellationToken);
        }
        else
        {
            if (!result.Msg.IsNullOrEmpty())
            {
                await UpdateFunc(false, result.Msg);
            }
        }
    }

    public async Task CheckUpdateCore(ECoreType type, bool preRelease, CancellationToken cancellationToken = default)
    {
        await UpdateFunc(false, string.Format(ResUI.MsgStartUpdating, type));
        var update = await CheckUpdateAsync(type, preRelease, cancellationToken);
        if (!update.Success)
        {
            await UpdateFunc(false, update.Msg ?? ResUI.OperationFailed);
            return;
        }

        var url = update.Url!;
        var ext = url.EndsWith(".tar.gz", StringComparison.Ordinal) ? ".tar.gz" : Path.GetExtension(url);
        var fileName = Utils.GetTempPath(Utils.GetGuid() + ext);
        var completed = false;
        Exception? failure = null;
        downloadService.UpdateCompleted += (sender, progress) =>
        {
            if (progress.Success)
            {
                completed = true;
            }
            else
            {
                _ = UpdateFunc(false, progress.Msg);
            }
        };
        downloadService.Error += (_, error) => failure = error.GetException();
        try
        {
            await UpdateFunc(false, string.Format(ResUI.MsgParsingSuccessfully, type));
            await downloadService.DownloadFileAsync(new() { FileUrl = url, FilePath = fileName }, cancellationToken);
            if (failure != null || !completed || !File.Exists(fileName))
            {
                throw new IOException(failure?.Message ?? ResUI.OperationFailed, failure);
            }
            await update.VerifyArchiveAsync(fileName, cancellationToken);
            await UpdateFunc(false, ResUI.MsgDownloadV2rayCoreSuccessfully);
            await UpdateFunc(false, ResUI.MsgUnpacking);
            await UpdateFunc(true, fileName);
        }
        catch (Exception ex)
        {
            File.Delete(fileName);
            if (ex is OperationCanceledException)
            {
                throw;
            }
            Logging.SaveLog(_tag, ex);
            await UpdateFunc(false, ex.Message);
        }
    }

    public async Task<UpdateResult> CheckHasUpdateOnly(ECoreType type, bool preRelease, CancellationToken cancellationToken = default)
    {
        if (!CoreInfoManager.Instance.IsCheckUpdateSupported(type))
        {
            return new UpdateResult(false, ResUI.MsgNotSupport);
        }

        var checkPreRelease = CoreInfoManager.Instance.GetCheckPreRelease(type, preRelease);
        var result = await CheckUpdateAsync(type, checkPreRelease, cancellationToken);
        return !result.Success && result.Msg.IsNullOrEmpty()
            ? new UpdateResult(false, ResUI.OperationFailed)
            : result;
    }

    public async Task<List<string>> CheckHasUpdateOnlyAll(CancellationToken cancellationToken = default)
    {
        var msgs = new List<string>();
        foreach (var type in CoreInfoManager.Instance.GetCheckUpdateCoreTypes())
        {
            if (!(_config.CheckUpdateItem.SelectedCoreTypes?.Contains(type.ToString()) ?? true))
            {
                continue;
            }

            var preRelease = _config.CheckUpdateItem.CheckPreReleaseCoreTypes?.Contains(type.ToString()) ?? false;
            var result = await CheckHasUpdateOnly(type, preRelease, cancellationToken);
            if (result.Success && result.Version != null)
            {
                var msg = string.Format(ResUI.MsgCheckUpdateHasNewVersion, type, result.Version);
                msgs.Add(msg);
                AppManager.Instance.SetLastCheckUpdateResult(type, msg);
            }
            else
            {
                AppManager.Instance.SetLastCheckUpdateResult(type, result.Msg);
            }
        }
        return msgs;
    }

    public async Task UpdateGeoFileAll(CancellationToken cancellationToken = default)
    {
        var requests = new List<FileDownloadRequest>();
        requests.AddRange(GetGeoFilesRequest());
        requests.AddRange(GetOtherFilesRequest());
        requests.AddRange(await GetSrsFileAllRequest());
        // NOTE: srs files are more small, so we reverse the order to ensure a good download experience for the user.
        requests.Reverse();
        await DownloadGeoFiles(requests, cancellationToken);
        await UpdateFunc(true, string.Format(ResUI.MsgDownloadGeoFileSuccessfully, "geo"));
    }

    #region CheckUpdate private

    private async Task<UpdateResult> CheckUpdateAsync(ECoreType type, bool preRelease, CancellationToken cancellationToken = default)
    {
        try
        {
            var coreInfo = CoreInfoManager.Instance.GetCoreInfo(type);
            var template = await GetUrlFromCore(coreInfo);
            if (coreInfo == null || string.IsNullOrEmpty(template))
            {
                return new UpdateResult(false, ResUI.MsgNotSupport);
            }

            UpdateResult? release;
            if (type == ECoreType.mihomo && preRelease)
            {
                release = await ReleaseSource.GetMihomoAlpha(coreInfo, template, cancellationToken);
            }
            else
            {
                var tag = type == ECoreType.v2rayN && PanelReleaseChannel.CurrentVersion is not null
                    ? await ReleaseSource.GetLatestPanelTag(coreInfo, preRelease, cancellationToken)
                    : await ReleaseSource.GetLatestTag(coreInfo, preRelease, cancellationToken);
                release = SemanticVersion.TryParse(tag, out _)
                    ? new UpdateResult(tag!, string.Format(template, tag, tag!.RemovePrefix("v")))
                    : null;
            }
            if (release == null)
            {
                return new UpdateResult(false, ResUI.OperationFailed);
            }

            var installed = type == ECoreType.v2rayN
                ? Utils.GetVersionInfo()
                : await GetCoreVersion(coreInfo, cancellationToken);
            if (CoreReleaseVersion.NeedsUpdate(type, installed, release.Version!))
            {
                return release;
            }
            var message = type == ECoreType.v2rayN ? ResUI.IsLatestN : ResUI.IsLatestCore;
            return new UpdateResult(false, string.Format(message, type, installed));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            return new UpdateResult(false, ex.Message);
        }
    }

    private static string GetProgressMsg(GitHubReleaseProgress progress)
    {
        switch (progress.Stage)
        {
            case EGitHubReleaseStage.LatestRedirect:
                return string.Format(ResUI.MsgCheckUpdateViaLatest, progress.CoreType);
            case EGitHubReleaseStage.ReleasesApi:
                return string.Format(ResUI.MsgCheckUpdateViaApi, progress.CoreType);
            case EGitHubReleaseStage.ReleasesApiFailed:
                return string.Format(ResUI.MsgCheckUpdateViaApiFailed, progress.CoreType);
            case EGitHubReleaseStage.GitRefs:
                return string.Format(ResUI.MsgCheckUpdateViaGitRefs, progress.CoreType);
            case EGitHubReleaseStage.GitRefsFailed:
                return string.Format(ResUI.MsgCheckUpdateViaGitRefsFailed, progress.CoreType);
            default:
                return string.Empty;
        }
    }

    private static async Task<string?> GetCoreVersion(CoreInfo coreInfo, CancellationToken cancellationToken)
    {
        var path = CoreInfoManager.Instance.GetCoreExecFile(coreInfo, out _);
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }
        var output = await Utils.GetCliWrapOutput(path, coreInfo.VersionArg, cancellationToken);
        return CoreReleaseVersion.ReadInstalled(coreInfo.CoreType, output);
    }

    private async Task<string?> GetUrlFromCore(CoreInfo? coreInfo)
    {
        if (Utils.IsWindows())
        {
            var url = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => coreInfo?.DownloadUrlWinArm64,
                Architecture.X64 => coreInfo?.DownloadUrlWin64,
                _ => null,
            };

            if (coreInfo?.CoreType != ECoreType.v2rayN || PanelReleaseChannel.CurrentVersion is not null)
            {
                return url;
            }

            //Check for avalonia desktop windows version
            if (File.Exists(Path.Combine(Utils.GetBaseDirectory(), "libHarfBuzzSharp.dll")))
            {
                url = url?.Replace(".zip", "-desktop.zip");
            }

#if V2RAYN_IS_AOT
            url = url?.Replace(".zip", "-aot.zip");
#endif

            return url;
        }
        else if (Utils.IsLinux())
        {
            return RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => coreInfo?.DownloadUrlLinuxArm64,
                Architecture.RiscV64 => coreInfo?.DownloadUrlLinuxRiscV64,
                Architecture.LoongArch64 => coreInfo?.DownloadUrlLinuxLoong64,
                Architecture.X64 => coreInfo?.DownloadUrlLinux64,
                _ => null,
            };
        }
        else if (Utils.IsMacOS())
        {
            return RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => coreInfo?.DownloadUrlOSXArm64,
                Architecture.X64 => coreInfo?.DownloadUrlOSX64,
                _ => null,
            };
        }
        return await Task.FromResult("");
    }

    #endregion CheckUpdate private

    #region Geo private

    private List<FileDownloadRequest> GetGeoFilesRequest()
    {
        var geoUrl = string.IsNullOrEmpty(_config?.RoutingBasicItem.GeoSourceUrl)
            ? Global.GeoUrl
            : _config.RoutingBasicItem.GeoSourceUrl;

        List<string> files = ["geosite", "geoip"];
        return
        [
            .. from geoName in files
            let fileName = $"{geoName}.dat"
            let targetPath = Utils.GetBinPath($"{fileName}")
            let url = string.Format(geoUrl, geoName)
            select new FileDownloadRequest()
            {
                FileUrl = url,
                FilePath = targetPath,
                DisplayFileName = fileName,
            },
        ];
    }

    private List<FileDownloadRequest> GetOtherFilesRequest()
    {
        //If it is not in China area, no update is required
        if (_config.RoutingBasicItem.GeoSourceUrl.IsNotEmpty())
        {
            return [];
        }

        return
        [
            .. Global.OtherGeoUrls.Select(url =>
            {
                var fileName = Path.GetFileName(url);
                var targetPath = Utils.GetBinPath($"{fileName}");
                return new FileDownloadRequest()
                {
                    FileUrl = url,
                    FilePath = targetPath,
                    DisplayFileName = fileName,
                };
            }),
        ];
    }

    private async Task<List<FileDownloadRequest>> GetSrsFileAllRequest()
    {
        var geoipFiles = new List<string>();
        var geoSiteFiles = new List<string>();

        // Collect from routing rules
        var routingItems = await ConfigDbQuery.RoutingItems();
        foreach (var routing in routingItems)
        {
            var rules = JsonUtils.Deserialize<List<RulesItem>>(routing.RuleSet);
            foreach (var item in rules ?? [])
            {
                AddPrefixedItems(item.Ip, Global.GeoIPPrefix, geoipFiles);
                AddPrefixedItems(item.Domain, Global.GeoSitePrefix, geoSiteFiles);
            }
        }

        // Collect from DNS configuration
        var dnsItem = await ConfigDbQuery.GetDNSItem(ECoreType.sing_box);
        if (dnsItem != null)
        {
            ExtractDnsRuleSets(dnsItem.NormalDNS, geoipFiles, geoSiteFiles);
            ExtractDnsRuleSets(dnsItem.TunDNS, geoipFiles, geoSiteFiles);
        }

        // Append default items
        geoSiteFiles.AddRange(["google", "cn", "geolocation-cn", "category-ads-all"]);

        // Download files
        var path = Utils.GetBinPath("srss");
        if (!Directory.Exists(path))
        {
            Directory.CreateDirectory(path);
        }

        return
        [
            .. geoipFiles.Distinct().Select(f => (type: "geoip", file: f))
                .Concat(geoSiteFiles.Distinct().Select(f => (type: "geosite", file: f)))
                .Select(item => GetSrsFileRequest(item.type, item.file)),
        ];
    }

    private void AddPrefixedItems(List<string>? items, string prefix, List<string> output)
    {
        if (items == null)
        {
            return;
        }

        foreach (var item in items)
        {
            if (item.StartsWith(prefix))
            {
                output.Add(item.Substring(prefix.Length));
            }
        }
    }

    private void ExtractDnsRuleSets(string? dnsJson, List<string> geoipFiles, List<string> geoSiteFiles)
    {
        if (string.IsNullOrEmpty(dnsJson))
        {
            return;
        }

        try
        {
            var dns = JsonUtils.Deserialize<Dns4Sbox>(dnsJson);
            if (dns?.rules != null)
            {
                foreach (var rule in dns.rules)
                {
                    ExtractSrsRuleSets(rule, geoipFiles, geoSiteFiles);
                }
            }
        }
        catch { }
    }

    private void ExtractSrsRuleSets(Rule4Sbox? rule, List<string> geoipFiles, List<string> geoSiteFiles)
    {
        if (rule == null)
        {
            return;
        }

        AddPrefixedItems(rule.rule_set, "geosite-", geoSiteFiles);
        AddPrefixedItems(rule.rule_set, "geoip-", geoipFiles);

        // Handle nested rules recursively
        if (rule.rules != null)
        {
            foreach (var nestedRule in rule.rules)
            {
                ExtractSrsRuleSets(nestedRule, geoipFiles, geoSiteFiles);
            }
        }
    }

    private FileDownloadRequest GetSrsFileRequest(string type, string srsName)
    {
        var srsUrl = string.IsNullOrEmpty(_config.RoutingBasicItem.SrsSourceUrl)
                        ? Global.SingboxRulesetUrl
                        : _config.RoutingBasicItem.SrsSourceUrl;

        var fileName = $"{type}-{srsName}.srs";
        var targetPath = Path.Combine(Utils.GetBinPath("srss"), fileName);
        var url = string.Format(srsUrl, type, $"{type}-{srsName}", srsName);

        return new FileDownloadRequest()
        {
            FileUrl = url,
            FilePath = targetPath,
            DisplayFileName = fileName,
        };
    }

    private async Task DownloadGeoFiles(List<FileDownloadRequest> requests, CancellationToken cancellationToken = default)
    {
        var tmpFilePathDict = new Dictionary<string, string>();
        var tmpFileRequests = new List<FileDownloadRequest>();
        foreach (var request in requests)
        {
            var tmpFilePath = Utils.GetTempPath(Utils.GetGuid());
            tmpFilePathDict[request.FilePath] = tmpFilePath;
            tmpFileRequests.Add(request with
            {
                FilePath = tmpFilePath,
            });
        }

        downloadService.UpdateCompleted += (sender2, args) =>
        {
            if (args.Success)
            {
                //_ = UpdateFunc(false, string.Format(ResUI.MsgDownloadGeoFileSuccessfully, fileName));

                foreach (var request in requests)
                {
                    try
                    {
                        //if (File.Exists(tmpFileName))
                        //{
                        //    File.Copy(tmpFileName, targetPath, true);

                        //    File.Delete(tmpFileName);
                        //    //await    UpdateFunc(true, "");
                        //}
                        var tmpFileName = tmpFilePathDict[request.FilePath];
                        if (File.Exists(tmpFileName))
                        {
                            File.Copy(tmpFileName, request.FilePath, true);
                            File.Delete(tmpFileName);
                        }
                    }
                    catch (Exception ex)
                    {
                        _ = UpdateFunc(false, ex.Message);
                    }
                }
            }
            else
            {
                _ = UpdateFunc(false, args.Msg);
            }
        };
        downloadService.Error += (sender2, args) =>
        {
            var ex = args.GetException();
            var message = ex.Message;
            if (ex.InnerException != null)
            {
                message += " | " + ex.InnerException.Message;
            }
            _ = UpdateFunc(false, message);
        };

        await downloadService.DownloadSmallFilesAsync(tmpFileRequests, cancellationToken);
    }

    #endregion Geo private

    private async Task UpdateFunc(bool notify, string msg)
    {
        await _updateFunc?.Invoke(notify, msg);
    }
}
