namespace ServiceLib.Models.Entities;

public sealed class PanelTrafficItem
{
    [PrimaryKey]
    public string TargetKey { get; set; } = string.Empty;

    public long Day { get; set; }
    public long TodayUpload { get; set; }
    public long TodayDownload { get; set; }
    public long TotalUpload { get; set; }
    public long TotalDownload { get; set; }
}
