namespace AvenClient.Core.Common;

public sealed class FileRepairReport
{
    public string InstanceId { get; set; } = string.Empty;
    public string MinecraftVersion { get; set; } = string.Empty;
    public DateTimeOffset CheckedAt { get; set; }
    public int FilesChecked { get; set; }
    public int MissingFiles { get; set; }
    public int CorruptedFiles { get; set; }
    public int ValidFiles { get; set; }
    public int DownloadedFiles { get; set; }
    public int RepairedFiles { get; set; }
    public bool Success { get; set; }
    public List<string> MissingFilePaths { get; set; } = new();
    public List<string> CorruptedFilePaths { get; set; } = new();
    public List<string> DownloadedFilePaths { get; set; } = new();
}
