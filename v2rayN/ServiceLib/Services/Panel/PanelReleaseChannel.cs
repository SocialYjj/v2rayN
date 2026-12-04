using System.Reflection;

namespace ServiceLib.Services.Panel;

public static partial class PanelReleaseChannel
{
    public const string Repository = "SocialYjj/v2rayN";

    public static string? CurrentVersion { get; } = ReadPanelTag(
        Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            .Split('+', 2)[0])?.ToString();

    [GeneratedRegex(@"\A(?:v)?[0-9]+\.[0-9]+\.[0-9]+-panel\.[1-9][0-9]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex PanelTag();

    public static SemanticVersion? ReadPanelTag(string? tag) =>
        tag is not null && PanelTag().IsMatch(tag) && int.TryParse(tag[(tag.LastIndexOf('.') + 1)..], out _)
            ? new SemanticVersion(tag) : null;

    public static string? FindLatestTag(IEnumerable<GitHubRelease> releases, bool includePreRelease) =>
        releases.Where(release => !release.Draft && (includePreRelease || release.Prerelease == false))
            .Select(release => ReadPanelTag(release.TagName)).OfType<SemanticVersion>()
            .Max()?.ToString();
}
