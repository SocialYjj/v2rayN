using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using ServiceLib.Services.Panel;

namespace v2rayN.Panel;

public sealed record PanelPortWorkspace
{
    public required string Link { get; init; }
    public required PanelSnapshot Snapshot { get; init; }
    public required List<PanelPortBinding> Bindings { get; init; }

    // Preserve the opt-in saved by builds that only started ports at Windows logon.
    [JsonPropertyName("start_ports_at_logon")]
    public bool StartPortsWithApp { get; init; }
    public Dictionary<string, PanelPoolPreference> PoolPreferences { get; init; } = new(StringComparer.Ordinal);

    internal PanelPortWorkspace WithPoolPreference(string groupName, PanelPoolPreference preference)
    {
        var preferences = new Dictionary<string, PanelPoolPreference>(PoolPreferences, StringComparer.Ordinal);
        if (preference is { Strategy: null, Member: null })
        {
            preferences.Remove(groupName);
        }
        else
        {
            preferences[groupName] = preference;
        }
        return this with { PoolPreferences = preferences };
    }

    private static string StatePath => Utils.GetConfigPath("panel-ports.dpapi");

    internal static bool HasSavedState => File.Exists(StatePath);

    public static async Task<PanelPortWorkspace?> LoadAsync()
    {
        try
        {
            var encrypted = await File.ReadAllBytesAsync(StatePath).ConfigureAwait(false);
            var clear = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            try
            {
                return JsonSerializer.Deserialize<PanelPortWorkspace>(clear, PanelSubscription.JsonFormat)
                    ?? throw new InvalidDataException("本地面板配置为空。");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(clear);
            }
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    public Task SaveAsync() => WriteStateAsync(null);

    public Task SaveReplacementAsync() => WriteStateAsync(StatePath + ".previous-" + Guid.NewGuid().ToString("N"));

    private async Task WriteStateAsync(string? backupPath)
    {
        var clear = JsonSerializer.SerializeToUtf8Bytes(this, PanelSubscription.JsonFormat);
        var path = StatePath;
        var staged = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var encrypted = ProtectedData.Protect(clear, null, DataProtectionScope.CurrentUser);
            await File.WriteAllBytesAsync(staged, encrypted).ConfigureAwait(false);
            if (backupPath is not null)
            {
                File.Replace(staged, path, backupPath);
            }
            else
            {
                File.Move(staged, path, overwrite: true);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
            File.Delete(staged);
        }
    }
}
