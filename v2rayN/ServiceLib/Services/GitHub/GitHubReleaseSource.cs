using ServiceLib.Services.Panel;

namespace ServiceLib.Services.GitHub;

/// <summary>
///     Discovers the latest release tag of a core on GitHub: releases/latest redirect, releases API or the git references.
/// </summary>
public class GitHubReleaseSource(DownloadService downloadService, Func<GitHubReleaseProgress, Task>? progressFunc = null)
{
    public async Task<UpdateResult?> GetMihomoAlpha(CoreInfo coreInfo, string urlTemplate, CancellationToken cancellationToken)
    {
        await Report(coreInfo, EGitHubReleaseStage.ReleasesApi);
        var url = $"{coreInfo.ReleaseApiUrl}/tags/{GitHubReleaseSelector.MihomoAlphaTag}";
        var json = await downloadService.TryDownloadString(url, cancellationToken);
        return json.IsNullOrEmpty() ? null
            : GitHubReleaseSelector.SelectMihomoAlpha(JsonUtils.Deserialize<GitHubRelease>(json), urlTemplate);
    }

    public async Task<string?> GetLatestPanelTag(CoreInfo coreInfo, bool preRelease, CancellationToken cancellationToken = default)
    {
        if (!preRelease)
        {
            await Report(coreInfo, EGitHubReleaseStage.LatestRedirect);
            try
            {
                var latestTag = await GetTagViaLatestRedirect(coreInfo, cancellationToken);
                if (PanelReleaseChannel.ReadPanelTag(latestTag) is not null)
                {
                    return latestTag;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logging.SaveLog(nameof(GitHubReleaseSource), ex);
            }

            await Report(coreInfo, EGitHubReleaseStage.ReleasesApi);
            var apiTag = await GetPanelTagViaReleasesApi(coreInfo, preRelease: false, cancellationToken);
            if (!string.IsNullOrEmpty(apiTag))
            {
                return apiTag;
            }

            await Report(coreInfo, EGitHubReleaseStage.ReleasesApiFailed);
            await Report(coreInfo, EGitHubReleaseStage.GitRefs);
            var refsTag = await GetPanelTagViaGitRefs(coreInfo, cancellationToken);
            if (!string.IsNullOrEmpty(refsTag))
            {
                return refsTag;
            }

            await Report(coreInfo, EGitHubReleaseStage.GitRefsFailed);
            return null;
        }

        await Report(coreInfo, EGitHubReleaseStage.GitRefs);
        var preRefsTag = await GetPanelTagViaGitRefs(coreInfo, cancellationToken);
        if (!string.IsNullOrEmpty(preRefsTag))
        {
            return preRefsTag;
        }

        await Report(coreInfo, EGitHubReleaseStage.GitRefsFailed);
        await Report(coreInfo, EGitHubReleaseStage.ReleasesApi);
        var preApiTag = await GetPanelTagViaReleasesApi(coreInfo, preRelease: true, cancellationToken);
        if (!string.IsNullOrEmpty(preApiTag))
        {
            return preApiTag;
        }

        await Report(coreInfo, EGitHubReleaseStage.ReleasesApiFailed);
        return null;
    }

    public async Task<string?> GetLatestTag(CoreInfo coreInfo, bool preRelease, CancellationToken cancellationToken = default)
    {
        if (preRelease || coreInfo.LockedMaxVersion != null)
        {
            await Report(coreInfo, EGitHubReleaseStage.GitRefs);

            var tagName = await GetTagViaGitRefs(coreInfo, preRelease, cancellationToken);
            if (!string.IsNullOrEmpty(tagName))
            {
                return tagName;
            }

            await Report(coreInfo, EGitHubReleaseStage.GitRefsFailed);
            await Report(coreInfo, EGitHubReleaseStage.ReleasesApi);

            tagName = await GetTagViaReleasesApi(coreInfo, preRelease, cancellationToken);
            if (!string.IsNullOrEmpty(tagName))
            {
                return tagName;
            }

            await Report(coreInfo, EGitHubReleaseStage.ReleasesApiFailed);
            return null;
        }

        await Report(coreInfo, EGitHubReleaseStage.LatestRedirect);
        return await GetTagViaLatestRedirect(coreInfo, cancellationToken);
    }

    private async Task Report(CoreInfo coreInfo, EGitHubReleaseStage stage)
    {
        if (progressFunc == null)
        {
            return;
        }
        await progressFunc(new GitHubReleaseProgress { CoreType = coreInfo.CoreType, Stage = stage });
    }

    private async Task<string?> GetTagViaLatestRedirect(CoreInfo coreInfo, CancellationToken cancellationToken)
    {
        var url = $"{coreInfo.Url}/latest";
        var lastUrl = await downloadService.GetFinalUrlAsync(url, cancellationToken);
        if (string.IsNullOrEmpty(lastUrl))
        {
            return null;
        }
        var path = Uri.TryCreate(lastUrl, UriKind.Absolute, out var uri) ? uri.AbsolutePath : lastUrl;
        var markerIndex = path.LastIndexOf("/tag/", StringComparison.Ordinal);
        if (markerIndex < 0)
        {
            return null;
        }
        var tag = path[(markerIndex + "/tag/".Length)..].TrimEnd('/');
        return string.IsNullOrEmpty(tag) ? null : Uri.UnescapeDataString(tag);
    }

    private async Task<string?> GetPanelTagViaReleasesApi(CoreInfo coreInfo, bool preRelease, CancellationToken cancellationToken)
    {
        var releaseJson = await downloadService.TryDownloadString(coreInfo.ReleaseApiUrl, cancellationToken);
        return releaseJson.IsNullOrEmpty() ? null
            : PanelReleaseChannel.FindLatestTag(JsonUtils.Deserialize<List<GitHubRelease>>(releaseJson) ?? [], preRelease);
    }

    private async Task<string?> GetPanelTagViaGitRefs(CoreInfo coreInfo, CancellationToken cancellationToken)
    {
        var result = await downloadService.TryDownloadString(coreInfo.GitInfoRefsUrl, cancellationToken);
        if (result.IsNullOrEmpty())
        {
            return null;
        }

        var sortedTags = GitHubRefsParser.ParseTags(result)
            .Select(tag => new { Tag = tag, Version = PanelReleaseChannel.ReadPanelTag(tag) })
            .Where(x => x.Version is not null)
            .OrderByDescending(x => x.Version)
            .Select(x => x.Tag)
            .ToList();

        return await FindFirstPublishedTag(coreInfo, sortedTags, cancellationToken);
    }

    private async Task<string?> GetTagViaReleasesApi(CoreInfo coreInfo, bool preRelease, CancellationToken cancellationToken)
    {
        var result = await downloadService.TryDownloadString(coreInfo.ReleaseApiUrl, cancellationToken);
        if (result.IsNullOrEmpty())
        {
            return null;
        }

        var releases = JsonUtils.Deserialize<List<GitHubRelease>>(result);
        if (coreInfo.CoreType == ECoreType.sing_box && preRelease)
        {
            releases = releases?.Where(r => !r.Draft && r.Prerelease && GitHubReleaseSelector.IsSingBoxPreview(r.TagName))
                .OrderByDescending(r => SemanticVersion.ParseOrZero(r.TagName)).ToList();
        }
        return GitHubReleaseSelector.SelectTag(releases, preRelease, coreInfo.LockedMaxVersion);
    }

    private async Task<string?> GetTagViaGitRefs(CoreInfo coreInfo, bool preRelease, CancellationToken cancellationToken)
    {
        var result = await downloadService.TryDownloadString(coreInfo.GitInfoRefsUrl, cancellationToken);
        if (result.IsNullOrEmpty())
        {
            return null;
        }

        var tags = GitHubRefsParser.ParseTags(result);
        var lockedMaxVersion = coreInfo.LockedMaxVersion ?? new SemanticVersion(int.MaxValue, int.MaxValue, int.MaxValue);
        var sortedTags = tags
            .Where(tag => coreInfo.CoreType != ECoreType.sing_box || !preRelease || GitHubReleaseSelector.IsSingBoxPreview(tag))
            .Select(tag => new { Tag = tag, IsValid = SemanticVersion.TryParse(tag, out var v), Version = v })
            .Where(x => x.IsValid && x.Version <= lockedMaxVersion)
            .OrderByDescending(x => x.Version)
            .Select(x => x.Tag)
            .ToList();

        return await FindFirstPublishedTag(coreInfo, sortedTags, cancellationToken);
    }

    private async Task<string?> FindFirstPublishedTag(CoreInfo coreInfo, IEnumerable<string> sortedTags, CancellationToken cancellationToken)
    {
        using var httpClient = new HttpClient(downloadService.Handler, false);
        httpClient.DefaultRequestHeaders.UserAgent.TryParseAdd(Utils.GetVersion(false));
        foreach (var tag in sortedTags)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Head, $"{coreInfo.Url}/tag/{tag}");
                using var response = await httpClient.SendAsync(request, cancellationToken);
                if (response.IsSuccessStatusCode)
                {
                    return tag;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Ignore
            }
        }
        return null;
    }
}
