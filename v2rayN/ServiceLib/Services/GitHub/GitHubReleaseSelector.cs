namespace ServiceLib.Services.GitHub;

/// <summary>
///     Picks the release tag from the GitHub releases list, honouring the pre-release flag and the locked max version.
/// </summary>
public static class GitHubReleaseSelector
{
    public const string MihomoAlphaTag = "Prerelease-Alpha";

    // The release tag is permanent; the commit in the platform-specific asset name changes.
    public static UpdateResult? SelectMihomoAlpha(GitHubRelease? release, string urlTemplate)
    {
        if (release is not { Draft: false, Prerelease: true, TagName: MihomoAlphaTag, Assets: not null })
        {
            return null;
        }
        var separator = urlTemplate.LastIndexOf('/');
        var directory = string.Format(urlTemplate[..(separator + 1)], MihomoAlphaTag);
        var filePattern = Regex.Escape(urlTemplate[(separator + 1)..])
            .Replace(Regex.Escape("{0}"), "(alpha-[a-f0-9]{7,40})");
        foreach (var asset in release.Assets)
        {
            if (asset is not { State: "uploaded", Name: not null, Digest: not null }
                || !Regex.IsMatch(asset.Digest, @"\Asha256:[a-fA-F0-9]{64}\z")
                || asset.BrowserDownloadUrl != directory + asset.Name)
            {
                continue;
            }
            var match = Regex.Match(asset.Name, $@"\A{filePattern}\z");
            if (match.Success)
            {
                return new UpdateResult(match.Groups[1].Value, asset.BrowserDownloadUrl)
                {
                    ArchiveSha256 = asset.Digest["sha256:".Length..],
                };
            }
        }
        return null;
    }

    public static bool IsSingBoxPreview(string? tag) => tag != null
        && Regex.IsMatch(tag, @"\Av\d+\.\d+\.\d+-(?:alpha|beta|rc)\.\d+\z", RegexOptions.CultureInvariant);

    public static string? SelectTag(List<GitHubRelease>? releases, bool preRelease, SemanticVersion? lockedMaxVersion)
    {
        if (releases is null || releases.Count == 0)
        {
            return null;
        }

        var release = preRelease
            ? releases.FirstOrDefault()
            : releases.FirstOrDefault(r => r.Prerelease == false);
        var tagName = release?.TagName;
        if (lockedMaxVersion == null)
        {
            return tagName;
        }

        var remoteVersion = SemanticVersion.ParseOrZero(tagName);
        if (remoteVersion <= lockedMaxVersion)
        {
            return tagName;
        }

        var fallbackRelease = releases
            .Where(r => preRelease || !r.Prerelease)
            .Select(r => new { Release = r, IsValid = SemanticVersion.TryParse(r.TagName, out var v), Version = v })
            .Where(x => x.IsValid && x.Version <= lockedMaxVersion)
            .MaxBy(x => x.Version)?
            .Release;

        return fallbackRelease?.TagName;
    }
}
