namespace ServiceLib.Services;

public static partial class CoreReleaseVersion
{
    [GeneratedRegex(@"\bMihomo(?: Meta)?\s+(?<version>alpha-[a-f0-9]{7,40}|v?\d+\.\d+\.\d+)\b", RegexOptions.IgnoreCase)]
    private static partial Regex MihomoVersion();

    [GeneratedRegex(@"v?(?<version>\d+\.\d+\.\d+(?:-[0-9a-zA-Z.-]+)?(?:\+[0-9a-zA-Z.-]+)?)", RegexOptions.IgnoreCase)]
    private static partial Regex SemVer();

    public static string? ReadInstalled(ECoreType core, string? output)
    {
        // Mihomo's Alpha banner also contains the Go compiler version, which is not the core version.
        var pattern = core == ECoreType.mihomo ? MihomoVersion() : SemVer();
        var match = pattern.Match(output ?? "");
        return match.Success ? match.Groups["version"].Value : null;
    }

    public static bool NeedsUpdate(ECoreType core, string? installed, string available)
    {
        if (core == ECoreType.mihomo && available.StartsWith("alpha-", StringComparison.Ordinal))
        {
            return !string.Equals(installed, available, StringComparison.OrdinalIgnoreCase);
        }
        var current = SemanticVersion.ParseOrZero(installed);
        var target = new SemanticVersion(available);
        // A channel change is intentional even when the latest stable version has a lower number.
        return (core == ECoreType.sing_box && current.IsPrerelease != target.IsPrerelease) || current < target;
    }
}
