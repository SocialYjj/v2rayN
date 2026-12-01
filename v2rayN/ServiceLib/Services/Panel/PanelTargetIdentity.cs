using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace ServiceLib.Services.Panel;

public static class PanelTargetIdentity
{
    public const string ManagedProfileId = "panel-primary";
    private static readonly Regex OutboundName = new(@"\A(panel-[0-9A-F]{64})(?:\.([0-9a-f]{32}))?\.json\z",
        RegexOptions.CultureInvariant);

    public static string ForTarget(Uri subscriptionEndpoint, string targetId)
    {
        var fingerprint = SHA256.HashData(Encoding.UTF8.GetBytes($"{subscriptionEndpoint.AbsoluteUri}\n{targetId}"));
        return $"panel-{Convert.ToHexString(fingerprint)}";
    }

    public static (string Key, bool Versioned)? ParseOutboundName(string fileName)
    {
        var match = OutboundName.Match(fileName);
        return match.Success ? (match.Groups[1].Value, match.Groups[2].Success) : null;
    }

    public static string? FromManagedProfile(ProfileItem? profile) =>
        profile is { IndexId: ManagedProfileId, ConfigType: EConfigType.Outbound, Address: { Length: > 0 } fileName }
            ? ParseOutboundName(fileName)?.Key
            : null;
}
