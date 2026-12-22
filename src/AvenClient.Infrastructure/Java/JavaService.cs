using System.Diagnostics;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Text.Json;
using SD = System.IO.Directory;
using AvenClient.Core.Common;
using AvenClient.Core.Configuration;
using AvenClient.Core.Directory;
using AvenClient.Core.Downloads;
using AvenClient.Core.Java;
using AvenClient.Core.Logging;

namespace AvenClient.Infrastructure.Java;

public sealed class JavaService : IJavaService
{
    private readonly IDownloadService _downloadService;
    private readonly IConfigurationService _configService;
    private readonly IPathProvider _pathProvider;
    private readonly ILogBroker _logBroker;
    private static readonly HttpClient s_httpClient = new()
    {
        Timeout = TimeSpan.FromMinutes(2)
    };

    static JavaService()
    {
        s_httpClient.DefaultRequestHeaders.UserAgent.Add(new System.Net.Http.Headers.ProductInfoHeaderValue("AvenClient", "1.0"));
    }

    public JavaService(IDownloadService downloadService, IConfigurationService configService, IPathProvider pathProvider, ILogBroker logBroker)
    {
        _downloadService = downloadService;
        _configService = configService;
        _pathProvider = pathProvider;
        _logBroker = logBroker;
    }

    public Result<JavaInfo> DetectJava()
    {
        // 1. Check saved Java first
        var savedResult = GetSavedJava();
        if (savedResult.IsSuccess && savedResult.Value.IsValid)
            return savedResult;

        // 2. Check JAVA_HOME
        var javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrEmpty(javaHome))
        {
            var javaExe = Path.Combine(javaHome, "bin", "java.exe");
            if (File.Exists(javaExe))
            {
                var version = GetJavaVersion(javaExe);
                if (version != null && version.Major == 21)
                {
                    _logBroker.Info($"Java 21 detected via JAVA_HOME: {javaExe}", "JavaService");
                    return Result<JavaInfo>.Success(new JavaInfo
                    {
                        InstallPath = javaHome,
                        JavaExecutable = javaExe,
                        Version = version
                    });
                }
            }
        }

        // 3. Check PATH
        var pathJava = FindJavaOnPath();
        if (pathJava != null)
        {
            var version = GetJavaVersion(pathJava);
            if (version != null && version.Major == 21)
            {
                var installPath = Path.GetDirectoryName(Path.GetDirectoryName(pathJava)) ?? string.Empty;
                _logBroker.Info($"Java 21 detected via PATH: {pathJava}", "JavaService");
                return Result<JavaInfo>.Success(new JavaInfo
                {
                    InstallPath = installPath,
                    JavaExecutable = pathJava,
                    Version = version
                });
            }
        }

        // 4. Check common Windows install locations
        var commonLocations = new[]
        {
            @"C:\Program Files\Java\jdk-21\bin\java.exe",
            @"C:\Program Files\Java\jre-21\bin\java.exe",
            @"C:\Program Files\Eclipse Adoptium\jdk-21\bin\java.exe",
            @"C:\Program Files\Eclipse Adoptium\jre-21\bin\java.exe",
            @"C:\Program Files\Amazon Corretto\jdk21\bin\java.exe",
            @"C:\Program Files\Microsoft\jdk-21\bin\java.exe",
        };

        foreach (var location in commonLocations)
        {
            if (File.Exists(location))
            {
                var version = GetJavaVersion(location);
                if (version != null && version.Major == 21)
                {
                    var installPath = Path.GetDirectoryName(Path.GetDirectoryName(location)) ?? string.Empty;
                    _logBroker.Info($"Java 21 detected at common location: {location}", "JavaService");
                    return Result<JavaInfo>.Success(new JavaInfo
                    {
                        InstallPath = installPath,
                        JavaExecutable = location,
                        Version = version
                    });
                }
            }
        }

        return Result<JavaInfo>.Failure(LauncherError.Error("java_not_found", "No compatible Java 21 installation was found."));
    }

    public Result<JavaInfo> GetSavedJava()
    {
        try
        {
            var configResult = _configService.Load();
            if (!configResult.IsSuccess)
                return Result<JavaInfo>.Failure(configResult.Error!);

            var java = configResult.Value.Java;
            if (java == null || string.IsNullOrEmpty(java.JavaExecutable))
                return Result<JavaInfo>.Failure(LauncherError.Error("java_not_saved", "No Java installation has been saved."));

            if (IsJavaValid(java).IsSuccess)
                return Result<JavaInfo>.Success(java);

            return Result<JavaInfo>.Failure(LauncherError.Error("java_saved_invalid", "The saved Java installation is no longer valid."));
        }
        catch (Exception ex)
        {
            return Result<JavaInfo>.Failure(LauncherError.Error("java_saved_load_failed", "Failed to load saved Java info.", ex));
        }
    }

    public Result SaveJava(JavaInfo javaInfo)
    {
        try
        {
            var configResult = _configService.Load();
            if (!configResult.IsSuccess)
                return Result.Failure(configResult.Error!);

            var config = configResult.Value!;
            config.Java = javaInfo;
            return _configService.Save(config);
        }
        catch (Exception ex)
        {
            return Result.Failure(LauncherError.Error("java_save_failed", "Failed to save Java installation location.", ex));
        }
    }

    public Result<bool> IsJavaValid(JavaInfo javaInfo)
    {
        if (javaInfo == null || string.IsNullOrEmpty(javaInfo.JavaExecutable) || !File.Exists(javaInfo.JavaExecutable))
            return Result<bool>.Failure(LauncherError.Error("java_invalid", "Java executable is missing or not found."));

        var version = GetJavaVersion(javaInfo.JavaExecutable);
        if (version == null || version.Major != 21)
            return Result<bool>.Failure(LauncherError.Error("java_invalid_version", "Java is not version 21."));

        return Result<bool>.Success(true);
    }

    public Result InstallJava21()
    {
        try
        {
            _logBroker.Info("Starting Java 21 installation check", "JavaService");

            // Check if valid Java already exists - don't reinstall
            var existingJava = DetectJava();
            if (existingJava.IsSuccess && existingJava.Value.IsValid)
            {
                _logBroker.Info($"Valid Java 21 already installed: {existingJava.Value.JavaExecutable}", "JavaService");
                var existingSaveResult = SaveJava(existingJava.Value!);
                if (!existingSaveResult.IsSuccess)
                    _logBroker.Warning($"Failed to save existing Java location: {existingSaveResult.Error?.Message}", "JavaService");
                return Result.Success();
            }

            var savedJava = GetSavedJava();
            if (savedJava.IsSuccess && savedJava.Value.IsValid)
            {
                _logBroker.Info($"Saved valid Java 21 found: {savedJava.Value.JavaExecutable}", "JavaService");
                return Result.Success();
            }

            var configResult = _configService.Load();
            if (!configResult.IsSuccess)
                return Result.Failure(configResult.Error!);

            // Use Temurin directory from PathProvider
            var javaDir = _pathProvider.TemurinDirectory;
            SD.CreateDirectory(javaDir);

            // Adoptium API v3 assets endpoint for latest Temurin 21 Windows x64 JDK HotSpot
            var apiUrl = "https://api.adoptium.net/v3/assets/latest/21/hotspot?architecture=x64&image_type=jdk&os=windows&vendor=eclipse";
            _logBroker.Info($"Querying Adoptium API: {apiUrl}", "JavaService");

            var downloadResult = _downloadService.DownloadBytesAsync(apiUrl).Result;
            if (!downloadResult.IsSuccess)
            {
                var ex = downloadResult.Error?.Exception;
                var statusCode = ex is System.Net.Http.HttpRequestException hre ? hre.StatusCode?.ToString() : "unknown";
                var msg = $"Failed to query Adoptium API for Temurin 21. URL: {apiUrl} HTTP status: {statusCode} Error: {downloadResult.Error?.Message}" +
                    (ex != null ? $" Exception: {ex.GetType().Name}: {ex.Message}" : "") +
                    (ex?.InnerException != null ? $" Inner: {ex.InnerException.Message}" : "");
                _logBroker.Error(msg, "JavaService", exception: ex);
                return Result.Failure(LauncherError.Error("java_api_failed", msg, ex, isRetryable: true));
            }

            // Parse the manifest to find the ZIP download URL and SHA-256 checksum
            JsonDocument manifestDoc;
            try
            {
                manifestDoc = JsonDocument.Parse(downloadResult.Value!);
            }
            catch (JsonException ex)
            {
                _logBroker.Error($"Failed to parse Adoptium API response from {apiUrl}: {ex.Message}", "JavaService", exception: ex);
                return Result.Failure(LauncherError.Error("java_api_parse_failed", "Failed to parse Adoptium API response.", ex));
            }

            var root = manifestDoc.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0)
                return Result.Failure(LauncherError.Error("java_no_binaries", "Adoptium API response contains no binaries."));

            string? zipUrl = null;
            string? zipChecksum = null;
            string? packageName = null;

            foreach (var entry in root.EnumerateArray())
            {
                if (!entry.TryGetProperty("binary", out var binary)) continue;
                var os = binary.TryGetProperty("os", out var o) ? o.GetString() : "";
                var arch = binary.TryGetProperty("architecture", out var a) ? a.GetString() : "";
                var imageType = binary.TryGetProperty("image_type", out var t) ? t.GetString() : "";
                var jvmImpl = binary.TryGetProperty("jvm_impl", out var j) ? j.GetString() : "";

                if (!string.Equals(os, "windows", StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(arch, "x64", StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(imageType, "jdk", StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(jvmImpl, "hotspot", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (binary.TryGetProperty("package", out var package))
                {
                    zipUrl = package.TryGetProperty("link", out var link) ? link.GetString() : null;
                    zipChecksum = package.TryGetProperty("checksum", out var cs) ? cs.GetString() : null;
                    packageName = package.TryGetProperty("name", out var pn) ? pn.GetString() : null;
                }

                if (!string.IsNullOrEmpty(zipUrl))
                    break;
            }

            if (string.IsNullOrEmpty(zipUrl))
                return Result.Failure(LauncherError.Error("java_no_zip", "No Temurin 21 ZIP archive found for Windows x64 HotSpot."));

            if (string.IsNullOrEmpty(packageName))
                packageName = "temurin-21.zip";

            _logBroker.Info($"Found Temurin 21 ZIP: {packageName} URL: {zipUrl} SHA-256: {zipChecksum}", "JavaService");

            var zipPath = Path.Combine(javaDir, packageName);

            // Check if already downloaded and valid
            if (File.Exists(zipPath) && !string.IsNullOrEmpty(zipChecksum))
            {
                var existingHash = FileIntegrityServiceStatic.ComputeSha1(zipPath);
                // Note: SHA-256 vs SHA-1 - we can't easily compare different algorithms.
                // If file exists, skip re-download but still verify after extraction.
                _logBroker.Info($"ZIP archive already exists at {zipPath}, skipping download", "JavaService");
            }
            else
            {
                var downloadZipResult = _downloadService.DownloadToFileAsync(zipUrl, zipPath).Result;
                if (!downloadZipResult.IsSuccess)
                {
                    var ex = downloadZipResult.Error?.Exception;
                    var msg = $"Failed to download Temurin 21 ZIP from {zipUrl}. {downloadZipResult.Error?.Message}" +
                        (ex != null ? $" Exception: {ex.GetType().Name}: {ex.Message}" : "");
                    _logBroker.Error(msg, "JavaService", exception: ex);
                    return Result.Failure(LauncherError.Error("java_download_failed", msg, ex, isRetryable: true));
                }

                var fi = new System.IO.FileInfo(zipPath);
                _logBroker.Info($"Downloaded ZIP: {zipPath} Size: {fi.Length} bytes", "JavaService");
            }

            // Verify SHA-256 checksum if available
            if (!string.IsNullOrEmpty(zipChecksum))
            {
                var actualSha256 = ComputeSha256(zipPath);
                _logBroker.Info($"ZIP checksum verification: Expected={zipChecksum} Actual={actualSha256}", "JavaService");
                if (!string.Equals(actualSha256, zipChecksum, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(zipPath);
                    return Result.Failure(LauncherError.Error("java_checksum_mismatch",
                        $"Temurin 21 ZIP checksum mismatch for {zipPath}. Expected: {zipChecksum} Actual: {actualSha256}"));
                }
                _logBroker.Info($"ZIP checksum verified successfully", "JavaService");
            }

            // Extract ZIP to Temurin directory
            var extractDir = Path.Combine(javaDir, "extracted");
            SD.CreateDirectory(extractDir);

            try
            {
                ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);
                _logBroker.Info($"Extracted ZIP to {extractDir}", "JavaService");
            }
            catch (Exception ex)
            {
                _logBroker.Error($"Failed to extract ZIP to {extractDir}: {ex.Message}", "JavaService", exception: ex);
                return Result.Failure(LauncherError.Error("java_extract_failed", "Failed to extract Temurin 21 archive.", ex));
            }

            // Find java.exe in extracted directory
            string? javaExePath = FindJavaExecutableInDirectory(extractDir);
            if (string.IsNullOrEmpty(javaExePath))
                return Result.Failure(LauncherError.Error("java_exe_not_found", "java.exe not found in extracted Temurin 21 archive."));

            _logBroker.Info($"Found java.exe at: {javaExePath}", "JavaService");

            // Verify Java version
            var version = GetJavaVersion(javaExePath);
            if (version == null || version.Major != 21)
            {
                var msg = $"Java executable at {javaExePath} does not report version 21. Detected: {version?.ToString() ?? "unknown"}";
                _logBroker.Error(msg, "JavaService");
                return Result.Failure(LauncherError.Error("java_invalid_version", msg));
            }

            var installPath = Path.GetDirectoryName(Path.GetDirectoryName(javaExePath)) ?? extractDir;

            var javaInfo = new JavaInfo
            {
                InstallPath = installPath,
                JavaExecutable = javaExePath,
                Version = version
            };

            _logBroker.Info($"Java 21 installed and verified: {javaExePath} Version: {version}", "JavaService");

            var saveResult = SaveJava(javaInfo);
            if (!saveResult.IsSuccess)
            {
                _logBroker.Warning($"Failed to save Java location: {saveResult.Error?.Message}", "JavaService");
                return saveResult;
            }

            return Result.Success();
        }
        catch (Exception ex)
        {
            _logBroker.Error($"Failed to install Temurin 21: {ex.Message}", "JavaService", exception: ex);
            return Result.Failure(LauncherError.Error("java_install_failed", "Failed to install Temurin 21.", ex));
        }
    }

    public string JavaExecutableOrDefault(JavaInfo javaInfo) =>
        javaInfo.JavaExecutable ?? "java";

    private static string? FindJavaOnPath()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "where",
                Arguments = "java.exe",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            using var process = Process.Start(psi);
            if (process == null) return null;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode == 0)
            {
                var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length > 0)
                    return lines[0].Trim();
            }
        }
        catch { }
        return null;
    }

    private static string? FindJavaExecutableInDirectory(string rootDir)
    {
        // Search for bin/java.exe or jdk-*/bin/java.exe
        var candidates = new[]
        {
            Path.Combine(rootDir, "bin", "java.exe"),
        };

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate)) return candidate;
        }

        // Recursive search for any bin/java.exe
        try
        {
            foreach (var dir in SD.GetDirectories(rootDir, "*", SearchOption.AllDirectories))
            {
                var javaExe = Path.Combine(dir, "java.exe");
                var dirName = Path.GetFileName(dir);
                if (File.Exists(javaExe) && string.Equals(dirName, "bin", StringComparison.OrdinalIgnoreCase))
                    return javaExe;
            }
        }
        catch { }

        return null;
    }

    private static string ComputeSha256(string filePath)
    {
        using var sha256 = System.Security.Cryptography.SHA256.Create();
        using var stream = File.OpenRead(filePath);
        var hash = sha256.ComputeHash(stream);
        return Convert.ToHexString(hash);
    }

    private static Version? GetJavaVersion(string javaExe)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = javaExe,
                Arguments = "-version",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var process = Process.Start(psi);
            if (process == null) return null;
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit();

            var match = Regex.Match(stderr, @"version\s+""(\d+)\.(\d+)\.(\d+)(?:\.\d+)?""");
            if (match.Success)
            {
                var major = int.Parse(match.Groups[1].Value);
                var minor = int.Parse(match.Groups[2].Value);
                var build = int.Parse(match.Groups[3].Value);
                return new Version(major, minor, build);
            }

            match = Regex.Match(stderr, @"version\s+""1\.(\d+)\.(\d+)(?:\.\d+)?""");
            if (match.Success)
            {
                var major = int.Parse(match.Groups[1].Value);
                var minor = int.Parse(match.Groups[2].Value);
                return new Version(major, minor, 0);
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private static class FileIntegrityServiceStatic
    {
        public static string ComputeSha1(string filePath)
        {
            using var sha1 = System.Security.Cryptography.SHA1.Create();
            using var stream = File.OpenRead(filePath);
            var hash = sha1.ComputeHash(stream);
            return Convert.ToHexString(hash);
        }
    }

    private Result InstallMsiSilently(string msiPath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "msiexec.exe",
                Arguments = $"/i \"{msiPath}\" /quiet /norestart",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var process = Process.Start(psi);
            if (process == null)
                return Result.Failure(LauncherError.Error("java_msi_start_failed", "Failed to start MSI installer."));

            process.WaitForExit(600000); // 10 minutes max

            if (process.ExitCode != 0 && process.ExitCode != 3010)
            {
                var stderr = process.StandardError.ReadToEnd();
                return Result.Failure(LauncherError.Error("java_msi_failed", $"MSI installer exited with code {process.ExitCode}. {stderr}"));
            }

            return Result.Success();
        }
        catch (Exception ex)
        {
            return Result.Failure(LauncherError.Error("java_msi_exception", "MSI installation failed.", ex));
        }
    }
}
