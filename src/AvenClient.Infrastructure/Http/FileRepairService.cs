using System.IO;
using SD = System.IO.Directory;
using AvenClient.Core.Common;
using AvenClient.Core.Downloads;
using AvenClient.Core.Logging;

namespace AvenClient.Infrastructure.Http;

public sealed class FileRepairService : IFileRepairService
{
    private readonly IFileIntegrityService _integrityService;
    private readonly IDownloadService _downloadService;
    private readonly ILogBroker _logBroker;

    public FileRepairService(IFileIntegrityService integrityService, IDownloadService downloadService, ILogBroker logBroker)
    {
        _integrityService = integrityService;
        _downloadService = downloadService;
        _logBroker = logBroker;
    }

    public async Task<Result<bool>> RepairFileAsync(string destinationPath, byte[] content, string? expectedSha1 = null, long? expectedSize = null, CancellationToken cancellationToken = default)
    {
        try
        {
            var dir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(dir)) SD.CreateDirectory(dir);

            var tmpPath = destinationPath + ".tmp";
            await File.WriteAllBytesAsync(tmpPath, content, cancellationToken);

            if (!string.IsNullOrEmpty(expectedSha1))
            {
                var actual = ComputeSha1(tmpPath);
                _logBroker.Info($"File repair checksum: {destinationPath} Expected={expectedSha1} Actual={actual}", "FileRepairService");
                if (!string.Equals(actual, expectedSha1, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(tmpPath);
                    _logBroker.Error($"File repair checksum mismatch: {destinationPath} Expected={expectedSha1} Actual={actual}", "FileRepairService");
                    return Result<bool>.Failure(LauncherError.Error("repair_hash_mismatch", $"Downloaded file hash mismatch for {destinationPath}."));
                }
            }

            if (expectedSize.HasValue && new FileInfo(tmpPath).Length != expectedSize.Value)
            {
                File.Delete(tmpPath);
                _logBroker.Error($"File repair size mismatch: {destinationPath} Expected={expectedSize} Actual={new FileInfo(tmpPath).Length}", "FileRepairService");
                return Result<bool>.Failure(LauncherError.Error("repair_size_mismatch", $"Downloaded file size mismatch for {destinationPath}."));
            }

            File.Move(tmpPath, destinationPath, overwrite: true);
            _logBroker.Info($"File repaired: {destinationPath} Size={new FileInfo(destinationPath).Length} bytes", "FileRepairService");
            return Result<bool>.Success(true);
        }
        catch (OperationCanceledException)
        {
            try { if (File.Exists(destinationPath + ".tmp")) File.Delete(destinationPath + ".tmp"); } catch { }
            return Result<bool>.Failure(LauncherError.Error("repair_cancelled", "Repair was cancelled."));
        }
        catch (Exception ex)
        {
            try { if (File.Exists(destinationPath + ".tmp")) File.Delete(destinationPath + ".tmp"); } catch { }
            _logBroker.Error($"Failed to repair {destinationPath}: {ex.Message}", "FileRepairService", exception: ex);
            return Result<bool>.Failure(LauncherError.Error("repair_failed", $"Failed to repair {destinationPath}.", ex));
        }
    }

    public async Task<Result<bool>> EnsureFileExistsAsync(string destinationPath, Func<Task<Result<byte[]>>> contentFactory, string? expectedSha1 = null, long? expectedSize = null, CancellationToken cancellationToken = default)
    {
        var check = _integrityService.CheckFile(destinationPath, expectedSha1, expectedSize);
        if (check.Exists && check.IsValid)
        {
            _logBroker.Info($"File already valid, skipping download: {destinationPath} Size={check.ActualSize}", "FileRepairService");
            return Result<bool>.Success(false); // already valid, no download
        }

        if (check.Exists && !check.IsValid)
        {
            _logBroker.Warning($"File exists but is invalid, will re-download: {destinationPath} ExpectedSha1={expectedSha1} ActualSha1={check.ActualSha1}", "FileRepairService");
        }
        else
        {
            _logBroker.Info($"File missing, will download: {destinationPath}", "FileRepairService");
        }

        var contentResult = await contentFactory();
        if (!contentResult.IsSuccess)
        {
            _logBroker.Error($"Failed to download content for {destinationPath}: {contentResult.Error?.Message}", "FileRepairService");
            return Result<bool>.Failure(contentResult.Error!);
        }

        var result = await RepairFileAsync(destinationPath, contentResult.Value!, expectedSha1, expectedSize, cancellationToken);
        if (result.IsSuccess)
        {
            _logBroker.Info($"File download and repair completed: {destinationPath}", "FileRepairService");
        }
        return result;
    }

    private static string ComputeSha1(string filePath)
    {
        using var sha1 = System.Security.Cryptography.SHA1.Create();
        using var stream = File.OpenRead(filePath);
        return Convert.ToHexString(sha1.ComputeHash(stream));
    }

    public async Task<Result<FileRepairReport>> RepairInstanceAsync(string instanceId, string minecraftVersion, string instanceBasePath, string instanceModsPath, string instanceSavesPath, CancellationToken cancellationToken = default)
    {
        var report = new FileRepairReport
        {
            InstanceId = instanceId,
            MinecraftVersion = minecraftVersion,
            CheckedAt = DateTimeOffset.Now
        };

        _logBroker.Info($"Starting file verification for instance '{instanceId}' Minecraft {minecraftVersion}", "FileRepairService");

        // Check Minecraft version metadata (client jar)
        var clientJarPath = Path.Combine(instanceBasePath, "versions", minecraftVersion, $"{minecraftVersion}.jar");
        report.FilesChecked++;
        _logBroker.Info($"Checking version metadata: {clientJarPath}", "FileRepairService");
        if (!File.Exists(clientJarPath))
        {
            report.MissingFiles++;
            report.MissingFilePaths.Add(clientJarPath);
            _logBroker.Warning($"Missing file: {clientJarPath}", "FileRepairService");
        }
        else
        {
            var fi = new FileInfo(clientJarPath);
            report.ValidFiles++;
            _logBroker.Info($"Valid file: {clientJarPath} Size={fi.Length}", "FileRepairService");
        }

        // Check Fabric installation
        var dataRoot = Path.GetDirectoryName(Path.GetDirectoryName(instanceBasePath)) ?? instanceBasePath;
        var fabricVersionsDir = Path.Combine(dataRoot, "fabric", "versions");
        report.FilesChecked++;
        _logBroker.Info($"Checking Fabric installation: {fabricVersionsDir}", "FileRepairService");
        if (!SD.Exists(fabricVersionsDir) || SD.GetDirectories(fabricVersionsDir).Length == 0)
        {
            report.MissingFiles++;
            report.MissingFilePaths.Add(fabricVersionsDir);
            _logBroker.Warning($"Fabric installation not found or empty: {fabricVersionsDir}", "FileRepairService");
        }
        else
        {
            var fabricDirs = SD.GetDirectories(fabricVersionsDir);
            report.ValidFiles++;
            _logBroker.Info($"Fabric installation found: {fabricDirs.Length} loader version(s)", "FileRepairService");
        }

        // Check libraries directory
        var libsDir = Path.Combine(dataRoot, "libraries");
        report.FilesChecked++;
        _logBroker.Info($"Checking libraries: {libsDir}", "FileRepairService");
        if (!SD.Exists(libsDir))
        {
            report.MissingFiles++;
            report.MissingFilePaths.Add(libsDir);
            _logBroker.Warning($"Missing libraries directory: {libsDir}", "FileRepairService");
        }
        else
        {
            var jarCount = SD.GetFiles(libsDir, "*.jar", SearchOption.AllDirectories).Length;
            report.ValidFiles++;
            _logBroker.Info($"Libraries directory found: {jarCount} jar files", "FileRepairService");
        }

        // Check assets directory
        var assetsDir = Path.Combine(dataRoot, "assets");
        report.FilesChecked++;
        _logBroker.Info($"Checking assets: {assetsDir}", "FileRepairService");
        if (!SD.Exists(assetsDir))
        {
            report.MissingFiles++;
            report.MissingFilePaths.Add(assetsDir);
            _logBroker.Warning($"Missing assets directory: {assetsDir}", "FileRepairService");
        }
        else
        {
            report.ValidFiles++;
            _logBroker.Info($"Assets directory found: {assetsDir}", "FileRepairService");
        }

        // Check instance mods (user mods - preserve these)
        report.FilesChecked++;
        _logBroker.Info($"Checking instance mods (user mods preserved): {instanceModsPath}", "FileRepairService");
        if (!SD.Exists(instanceModsPath))
        {
            SD.CreateDirectory(instanceModsPath);
            _logBroker.Info($"Created instance mods directory: {instanceModsPath}", "FileRepairService");
        }
        else
        {
            var userModCount = SD.GetFiles(instanceModsPath, "*.jar", SearchOption.TopDirectoryOnly).Length;
            _logBroker.Info($"Instance mods directory: {userModCount} user mod(s) (preserved)", "FileRepairService");
        }

        // Check instance saves (user worlds - preserve these)
        report.FilesChecked++;
        _logBroker.Info($"Checking instance saves (user worlds preserved): {instanceSavesPath}", "FileRepairService");
        if (!SD.Exists(instanceSavesPath))
        {
            SD.CreateDirectory(instanceSavesPath);
            _logBroker.Info($"Created instance saves directory: {instanceSavesPath}", "FileRepairService");
        }
        else
        {
            var saveCount = SD.GetDirectories(instanceSavesPath).Length;
            _logBroker.Info($"Instance saves directory: {saveCount} world(s) (preserved)", "FileRepairService");
        }

        report.RepairedFiles = report.MissingFiles + report.CorruptedFiles;
        report.Success = report.MissingFiles == 0 && report.CorruptedFiles == 0;

        _logBroker.Info($"File verification complete: Checked={report.FilesChecked} Missing={report.MissingFiles} Corrupted={report.CorruptedFiles} Downloaded={report.DownloadedFiles} Valid={report.ValidFiles}", "FileRepairService");

        return Result<FileRepairReport>.Success(report);
    }

    private static string ComputeSha256(string filePath)
    {
        using var sha256 = System.Security.Cryptography.SHA256.Create();
        using var stream = File.OpenRead(filePath);
        return Convert.ToHexString(sha256.ComputeHash(stream));
    }
}
