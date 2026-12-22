using AvenClient.Core.Common;

namespace AvenClient.Core.Downloads;

public sealed class FileIntegrityInfo
{
    public string DestinationPath { get; set; } = string.Empty;
    public string? ExpectedSha1 { get; set; }
    public long? ExpectedSize { get; set; }
    public bool Exists { get; set; }
    public bool IsValid { get; set; }
    public string? ActualSha1 { get; set; }
    public long? ActualSize { get; set; }
}

public interface IFileIntegrityService
{
    FileIntegrityInfo CheckFile(string destinationPath, string? expectedSha1 = null, long? expectedSize = null);
    bool VerifySha1(string filePath, string expectedSha1);
    string ComputeSha1(string filePath);
}

public interface IFileRepairService
{
    Task<Result<bool>> RepairFileAsync(string destinationPath, byte[] content, string? expectedSha1 = null, long? expectedSize = null, CancellationToken cancellationToken = default);
    Task<Result<bool>> EnsureFileExistsAsync(string destinationPath, Func<Task<Result<byte[]>>> contentFactory, string? expectedSha1 = null, long? expectedSize = null, CancellationToken cancellationToken = default);
    Task<Result<FileRepairReport>> RepairInstanceAsync(string instanceId, string minecraftVersion, string instanceBasePath, string instanceModsPath, string instanceSavesPath, CancellationToken cancellationToken = default);
}

public interface IDownloadService
{
    Task<Result<byte[]>> DownloadBytesAsync(string url, CancellationToken cancellationToken = default);
    Task<Result<bool>> DownloadToFileAsync(string url, string destinationPath, CancellationToken cancellationToken = default, bool overwrite = false);
}
