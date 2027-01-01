namespace ServiceLib.Models.Dto;

public class UpdateResult
{
    public bool Success { get; set; }
    public string? Msg { get; set; }
    public string? Version { get; init; }
    public string? ArchiveSha256 { get; init; }
    public string? Url { get; set; }

    public UpdateResult(bool success, string? msg)
    {
        Success = success;
        Msg = msg;
    }

    public UpdateResult(string version, string url)
    {
        Success = true;
        Version = version;
        Url = url;
    }

    public async Task VerifyArchiveAsync(string path, CancellationToken cancellationToken)
    {
        if (ArchiveSha256 is null)
        {
            return;
        }
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        if (!Convert.ToHexString(hash).Equals(ArchiveSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("内核安装包 SHA-256 校验失败，未安装。请重新检查更新。");
        }
    }
}
