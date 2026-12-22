using System.Net;
using System.Security.Cryptography;
using SD = System.IO.Directory;
using AvenClient.Core.Common;
using AvenClient.Core.Downloads;

namespace AvenClient.Infrastructure.Http;

public sealed class HttpDownloadService : IDownloadService
{
    private static readonly HttpClient s_httpClient = new()
    {
        Timeout = TimeSpan.FromMinutes(5)
    };

    static HttpDownloadService()
    {
        s_httpClient.DefaultRequestHeaders.UserAgent.Add(new System.Net.Http.Headers.ProductInfoHeaderValue("AvenClient", "1.0"));
    }

    public async Task<Result<byte[]>> DownloadBytesAsync(string url, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url))
            return Result<byte[]>.Failure(LauncherError.Error("download_invalid_url", "URL is null or empty."));

        int attempt = 0;
        const int maxAttempts = 3;
        var backoff = TimeSpan.FromSeconds(2);

        while (true)
        {
            attempt++;
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromMinutes(3));
                var bytes = await s_httpClient.GetByteArrayAsync(url, cts.Token);
                return Result<byte[]>.Success(bytes);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return Result<byte[]>.Failure(LauncherError.Error("download_cancelled", "Download was cancelled."));
            }
            catch (HttpRequestException) when (attempt < maxAttempts)
            {
                await Task.Delay(backoff, cancellationToken);
                backoff *= 2;
                continue;
            }
            catch (Exception ex)
            {
                return Result<byte[]>.Failure(LauncherError.Error("download_failed", $"Failed to download {url}.", ex, isRetryable: true));
            }
        }
    }

    public async Task<Result<bool>> DownloadToFileAsync(string url, string destinationPath, CancellationToken cancellationToken = default, bool overwrite = false)
    {
        if (string.IsNullOrWhiteSpace(url))
            return Result<bool>.Failure(LauncherError.Error("download_invalid_url", "URL is null or empty."));
        if (string.IsNullOrWhiteSpace(destinationPath))
            return Result<bool>.Failure(LauncherError.Error("download_invalid_path", "Destination path is null or empty."));

        if (!overwrite && File.Exists(destinationPath))
            return Result<bool>.Success(false);

        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir)) SD.CreateDirectory(dir);

        var tmpPath = destinationPath + ".tmp";
        try
        {
            var downloadResult = await DownloadBytesAsync(url, cancellationToken);
            if (!downloadResult.IsSuccess)
                return Result<bool>.Failure(downloadResult.Error!);

            await File.WriteAllBytesAsync(tmpPath, downloadResult.Value!, cancellationToken);
            File.Move(tmpPath, destinationPath, overwrite: true);
            return Result<bool>.Success(true);
        }
        catch (OperationCanceledException)
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            return Result<bool>.Failure(LauncherError.Error("download_cancelled", "Download was cancelled."));
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            return Result<bool>.Failure(LauncherError.Error("download_write_failed", $"Failed to write {destinationPath}.", ex));
        }
    }
}

public sealed class FileIntegrityService : IFileIntegrityService
{
    public FileIntegrityInfo CheckFile(string destinationPath, string? expectedSha1 = null, long? expectedSize = null)
    {
        var info = new FileIntegrityInfo
        {
            DestinationPath = destinationPath,
            ExpectedSha1 = expectedSha1,
            ExpectedSize = expectedSize,
            Exists = File.Exists(destinationPath)
        };

        if (!info.Exists)
            return info;

        try
        {
            var fi = new FileInfo(destinationPath);
            info.ActualSize = fi.Length;
            info.ActualSha1 = ComputeSha1(destinationPath);

            bool shaOk = string.IsNullOrEmpty(expectedSha1) || string.Equals(info.ActualSha1, expectedSha1, StringComparison.OrdinalIgnoreCase);
            bool sizeOk = !expectedSize.HasValue || info.ActualSize == expectedSize.Value;

            info.IsValid = shaOk && sizeOk;
        }
        catch
        {
            info.IsValid = false;
        }

        return info;
    }

    public bool VerifySha1(string filePath, string expectedSha1)
    {
        if (!File.Exists(filePath) || string.IsNullOrEmpty(expectedSha1)) return false;
        try
        {
            var actual = ComputeSha1(filePath);
            return string.Equals(actual, expectedSha1, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public string ComputeSha1(string filePath)
    {
        using var sha1 = SHA1.Create();
        using var stream = File.OpenRead(filePath);
        var hash = sha1.ComputeHash(stream);
        return Convert.ToHexString(hash);
    }
}
