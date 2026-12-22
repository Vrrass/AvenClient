using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;
using SD = System.IO.Directory;
using AvenClient.Core.Common;
using AvenClient.Core.Configuration;
using AvenClient.Core.Directory;
using AvenClient.Core.Downloads;
using AvenClient.Core.Fabric;
using AvenClient.Core.Logging;

namespace AvenClient.Infrastructure.Fabric;

public sealed class FabricService : IFabricService
{
    private readonly IDownloadService _downloadService;
    private readonly IFileIntegrityService _integrityService;
    private readonly IFileRepairService _repairService;
    private readonly IConfigurationService _configService;
    private readonly IPathProvider _pathProvider;
    private readonly ILogBroker _logBroker;
    private static readonly HttpClient s_httpClient = new()
    {
        Timeout = TimeSpan.FromMinutes(2)
    };

    static FabricService()
    {
        s_httpClient.DefaultRequestHeaders.UserAgent.Add(new System.Net.Http.Headers.ProductInfoHeaderValue("AvenClient", "1.0"));
    }

    public FabricService(IDownloadService downloadService, IFileIntegrityService integrityService,
        IFileRepairService repairService, IConfigurationService configService, IPathProvider pathProvider, ILogBroker logBroker)
    {
        _downloadService = downloadService;
        _integrityService = integrityService;
        _repairService = repairService;
        _configService = configService;
        _pathProvider = pathProvider;
        _logBroker = logBroker;
    }

    public async Task<Result<string>> GetLatestLoaderVersionAsync(string minecraftVersion, CancellationToken cancellationToken = default)
    {
        try
        {
            // Fabric Meta API v2 - get loaders for specific game version
            var apiUrl = $"https://meta.fabricmc.net/v2/versions/loader/{Uri.EscapeDataString(minecraftVersion)}";
            _logBroker.Info($"Querying Fabric Meta API: {apiUrl}", "FabricService");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromMinutes(2));
            var json = await s_httpClient.GetStringAsync(apiUrl, cts.Token);

            var doc = JsonDocument.Parse(json);
            var loaders = doc.RootElement.EnumerateArray();

            JsonElement? bestStable = null;
            JsonElement? bestAny = null;

            foreach (var l in loaders)
            {
                if (!l.TryGetProperty("loader", out var loaderObj)) continue;

                var version = loaderObj.TryGetProperty("version", out var v) ? v.GetString() : null;
                if (string.IsNullOrEmpty(version)) continue;

                var isStable = loaderObj.TryGetProperty("stable", out var s) && s.GetBoolean();
                var maven = loaderObj.TryGetProperty("maven", out var m) ? m.GetString() : null;

                _logBroker.Debug($"Found Fabric loader: version={version} stable={isStable} maven={maven}", "FabricService");

                if (bestAny == null)
                    bestAny = l;

                if (isStable && bestStable == null)
                    bestStable = l;
            }

            var selected = bestStable ?? bestAny;
            if (selected == null)
            {
                var msg = $"No Fabric loader found for Minecraft {minecraftVersion}.";
                _logBroker.Error(msg, "FabricService");
                return Result<string>.Failure(LauncherError.Error("fabric_no_loader", msg));
            }

            var selectedLoader = selected.Value.TryGetProperty("loader", out var selLoader) ? selLoader : default;
            var selectedVersion = selectedLoader.TryGetProperty("version", out var sv) ? sv.GetString() : null;
            var selectedStable = selectedLoader.TryGetProperty("stable", out var ss) && ss.GetBoolean();

            if (string.IsNullOrEmpty(selectedVersion))
                return Result<string>.Failure(LauncherError.Error("fabric_no_version", "Fabric loader version is empty."));

            _logBroker.Info($"Selected Fabric loader: {selectedVersion} stable={selectedStable}", "FabricService");

            return Result<string>.Success(selectedVersion);
        }
        catch (Exception ex)
        {
            var msg = $"Failed to fetch Fabric loader version for {minecraftVersion}.";
            _logBroker.Error(msg, "FabricService", exception: ex);
            return Result<string>.Failure(LauncherError.Error("fabric_loader_fetch_failed", msg, ex, isRetryable: true));
        }
    }

    public async Task<Result<string>> GetInstallerUrlAsync(string loaderVersion, CancellationToken cancellationToken = default)
    {
        try
        {
            // The Fabric installer has its own versioning, independent of the loader version.
            // Fetch the latest installer version from Maven metadata.
            var metadataUrl = "https://maven.fabricmc.net/net/fabricmc/fabric-installer/maven-metadata.xml";
            _logBroker.Info($"Fetching Fabric installer metadata: {metadataUrl}", "FabricService");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromMinutes(2));
            var metadataXml = await s_httpClient.GetStringAsync(metadataUrl, cts.Token);

            var doc = XDocument.Parse(metadataXml);
            var latestVersion = doc.Root?.Element("versioning")?.Element("latest")?.Value;

            if (string.IsNullOrEmpty(latestVersion))
            {
                var msg = "Could not determine latest Fabric installer version from Maven metadata.";
                _logBroker.Error(msg, "FabricService");
                return Result<string>.Failure(LauncherError.Error("fabric_installer_version_unknown", msg));
            }

            var url = $"https://maven.fabricmc.net/net/fabricmc/fabric-installer/{latestVersion}/fabric-installer-{latestVersion}.jar";
            _logBroker.Info($"Checking Fabric installer URL: {url} (installer version: {latestVersion}, loader version: {loaderVersion})", "FabricService");

            var response = await s_httpClient.GetAsync(url, cts.Token);
            if (response.IsSuccessStatusCode)
            {
                _logBroker.Info($"Fabric installer found: {url} (HTTP {(int)response.StatusCode})", "FabricService");
                return Result<string>.Success(url);
            }

            var errorMsg = $"Fabric installer not found for installer version {latestVersion}. URL: {url} HTTP {(int)response.StatusCode} {response.ReasonPhrase}";
            _logBroker.Error(errorMsg, "FabricService");
            return Result<string>.Failure(LauncherError.Error("fabric_installer_not_found", errorMsg));
        }
        catch (Exception ex)
        {
            var msg = $"Failed to resolve Fabric installer URL for loader {loaderVersion}.";
            _logBroker.Error(msg, "FabricService", exception: ex);
            return Result<string>.Failure(LauncherError.Error("fabric_installer_url_failed", msg, ex, isRetryable: true));
        }
    }

    public async Task<Result<FabricInfo>> InstallFabricAsync(string minecraftVersion, string? loaderVersion = null, CancellationToken cancellationToken = default)
    {
        try
        {
            _logBroker.Info($"Starting Fabric installation for Minecraft {minecraftVersion}", "FabricService");

            if (string.IsNullOrEmpty(loaderVersion))
            {
                var versionResult = await GetLatestLoaderVersionAsync(minecraftVersion, cancellationToken);
                if (!versionResult.IsSuccess)
                    return Result<FabricInfo>.Failure(versionResult.Error!);
                loaderVersion = versionResult.Value;
            }

            _logBroker.Info($"Using Fabric loader version: {loaderVersion}", "FabricService");

            var configResult = _configService.Load();
            if (!configResult.IsSuccess)
                return Result<FabricInfo>.Failure(configResult.Error!);

            var fabricDir = _pathProvider.FabricDirectory;
            var librariesDir = Path.Combine(fabricDir, "libraries");
            var versionsDir = Path.Combine(fabricDir, "versions");
            SD.CreateDirectory(librariesDir);
            SD.CreateDirectory(versionsDir);
            SD.CreateDirectory(fabricDir);

            // Step 1: Download the Fabric profile JSON from the official Fabric Meta API
            var profileUrl = $"https://meta.fabricmc.net/v2/versions/loader/{Uri.EscapeDataString(minecraftVersion)}/{Uri.EscapeDataString(loaderVersion)}/profile/json";
            _logBroker.Info($"Downloading Fabric profile: {profileUrl}", "FabricService");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromMinutes(2));
            var profileResult = await _downloadService.DownloadBytesAsync(profileUrl, cts.Token);
            if (!profileResult.IsSuccess)
                return Result<FabricInfo>.Failure(profileResult.Error!);

            var profileJson = System.Text.Encoding.UTF8.GetString(profileResult.Value!);
            var profileDoc = JsonDocument.Parse(profileJson);
            var profileRoot = profileDoc.RootElement;

            var profileId = profileRoot.TryGetProperty("id", out var idProp) ? idProp.GetString() : $"fabric-loader-{loaderVersion}-{minecraftVersion}";
            var inheritsFrom = profileRoot.TryGetProperty("inheritsFrom", out var inhProp) ? inhProp.GetString() : minecraftVersion;

            _logBroker.Info($"Fabric profile: id={profileId} inheritsFrom={inheritsFrom}", "FabricService");

            // Step 2: Download all libraries from the profile
            var librariesDirPath = Path.Combine(fabricDir, "libraries");
            SD.CreateDirectory(librariesDirPath);

            int librariesDownloaded = 0;
            int librariesSkipped = 0;

            if (profileRoot.TryGetProperty("libraries", out var libs))
            {
                foreach (var lib in libs.EnumerateArray())
                {
                    var libName = lib.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
                    if (string.IsNullOrEmpty(libName)) continue;

                    var libUrl = lib.TryGetProperty("url", out var urlProp) ? urlProp.GetString() : "https://maven.fabricmc.net/";
                    if (!libUrl.EndsWith("/")) libUrl += "/";

                    var libSha1 = lib.TryGetProperty("sha1", out var sha1Prop) ? sha1Prop.GetString() : null;
                    var libSize = lib.TryGetProperty("size", out var sizeProp) ? (long?)sizeProp.GetInt64() : null;

                    // Parse Maven name: group:artifact:version[:classifier]
                    var parts = libName.Split(':');
                    if (parts.Length < 3) continue;

                    var group = parts[0];
                    var artifact = parts[1];
                    var version = parts[2];
                    var classifier = parts.Length > 3 ? parts[3] : null;

                    var groupPath = group.Replace('.', '/');
                    var fileName = classifier != null ? $"{artifact}-{version}-{classifier}.jar" : $"{artifact}-{version}.jar";
                    var destPath = Path.Combine(librariesDirPath, groupPath, artifact, version, fileName);

                    // Check if already exists and valid
                    var existingCheck = _integrityService.CheckFile(destPath, libSha1, libSize);
                    if (existingCheck.Exists && existingCheck.IsValid)
                    {
                        librariesSkipped++;
                        continue;
                    }

                    // Download the library
                    var downloadUrl = $"{libUrl}{groupPath}/{artifact}/{version}/{fileName}";
                    _logBroker.Info($"Downloading library: {libName} from {downloadUrl}", "FabricService");

                    var downloadLibResult = await _downloadService.DownloadToFileAsync(downloadUrl, destPath, cancellationToken, overwrite: true);
                    if (!downloadLibResult.IsSuccess)
                    {
                        _logBroker.Warning($"Failed to download library {libName}: {downloadLibResult.Error?.Message}", "FabricService");
                        continue;
                    }

                    // Verify checksum if available
                    if (!string.IsNullOrEmpty(libSha1))
                    {
                        if (!_integrityService.VerifySha1(destPath, libSha1))
                        {
                            _logBroker.Warning($"Library checksum mismatch: {libName}", "FabricService");
                            continue;
                        }
                    }

                    librariesDownloaded++;
                    var fi = new System.IO.FileInfo(destPath);
                    _logBroker.Info($"Downloaded library: {libName} ({fi.Length} bytes)", "FabricService");
                }
            }

            _logBroker.Info($"Libraries: {librariesDownloaded} downloaded, {librariesSkipped} skipped (already present)", "FabricService");

            // Step 3: Create the version directory and save the profile JSON
            var versionDirName = $"fabric-loader-{loaderVersion}-{minecraftVersion}";
            var versionDir = Path.Combine(versionsDir, versionDirName);
            SD.CreateDirectory(versionDir);

            var profileJsonPath = Path.Combine(versionDir, $"{versionDirName}.json");
            await File.WriteAllTextAsync(profileJsonPath, profileJson, cancellationToken);
            _logBroker.Info($"Saved Fabric profile: {profileJsonPath}", "FabricService");

            // Step 4: Verify the installation
            var fabricInfo = VerifyFabricInstallation(minecraftVersion, loaderVersion, fabricDir);
            if (!fabricInfo.IsSuccess)
                return fabricInfo;

            _logBroker.Info($"Fabric installation verified: loader {loaderVersion} at {fabricInfo.Value.InstallationPath}", "FabricService");

            // Save Fabric version to instance config
            var instanceResult = SaveFabricVersionToInstance(minecraftVersion, loaderVersion);
            if (!instanceResult.IsSuccess)
                _logBroker.Warning($"Fabric installed but failed to save version to config: {instanceResult.Error?.Message}", "FabricService");

            return Result<FabricInfo>.Success(fabricInfo.Value);
        }
        catch (OperationCanceledException)
        {
            return Result<FabricInfo>.Failure(LauncherError.Error("fabric_install_cancelled", "Fabric installation was cancelled."));
        }
        catch (Exception ex)
        {
            var msg = $"Fabric installation failed for Minecraft {minecraftVersion}.";
            _logBroker.Error(msg, "FabricService", exception: ex);
            return Result<FabricInfo>.Failure(LauncherError.Error("fabric_install_failed", msg, ex));
        }
    }

    public Result<bool> IsFabricInstalled(string minecraftVersion, string? loaderVersion = null)
    {
        try
        {
            var fabricDir = _pathProvider.FabricDirectory;
            var versionsDir = Path.Combine(fabricDir, "versions");

            if (!SD.Exists(versionsDir))
                return Result<bool>.Success(false);

            var versionDirs = SD.GetDirectories(versionsDir);
            foreach (var vd in versionDirs)
            {
                var dirName = Path.GetFileName(vd);
                if (dirName != null && dirName.Contains("fabric-loader", StringComparison.OrdinalIgnoreCase))
                {
                    var profileJsonPath = Path.Combine(vd, $"{dirName}.json");
                    if (File.Exists(profileJsonPath))
                    {
                        if (loaderVersion == null || dirName.Contains(loaderVersion, StringComparison.OrdinalIgnoreCase))
                            return Result<bool>.Success(true);
                    }
                }
            }

            return Result<bool>.Success(false);
        }
        catch (Exception ex)
        {
            return Result<bool>.Failure(LauncherError.Error("fabric_check_failed", "Failed to check Fabric installation status.", ex));
        }
    }

    public Result<FabricInfo> GetInstalledFabricInfo(string minecraftVersion)
    {
        try
        {
            var fabricDir = _pathProvider.FabricDirectory;
            var versionsDir = Path.Combine(fabricDir, "versions");

            if (!SD.Exists(versionsDir))
                return Result<FabricInfo>.Failure(LauncherError.Error("fabric_not_installed", "Fabric is not installed."));

            var versionDirs = SD.GetDirectories(versionsDir);
            foreach (var vd in versionDirs)
            {
                var dirName = Path.GetFileName(vd);
                if (dirName != null && dirName.Contains("fabric-loader", StringComparison.OrdinalIgnoreCase))
                {
                    var profileJsonPath = Path.Combine(vd, $"{dirName}.json");
                    if (File.Exists(profileJsonPath))
                    {
                        // Extract loader version from dir name: fabric-loader-{loaderVersion}-{mcVersion}
                        var prefix = "fabric-loader-";
                        var start = dirName.IndexOf(prefix) + prefix.Length;
                        var rest = dirName[start..];
                        // Find the last hyphen-separated segment which is the minecraft version
                        var lastDash = rest.LastIndexOf('-');
                        var loaderVersion = lastDash > 0 ? rest[..lastDash] : rest;

                        // Check for loader JAR in libraries directory
                        var loaderJarPath = Path.Combine(fabricDir, "libraries", "net", "fabricmc", "fabric-loader", loaderVersion, $"fabric-loader-{loaderVersion}.jar");

                        return Result<FabricInfo>.Success(new FabricInfo
                        {
                            Version = loaderVersion,
                            IsInstalled = true,
                            InstallationPath = vd,
                            InstallerPath = File.Exists(loaderJarPath) ? loaderJarPath : profileJsonPath
                        });
                    }
                }
            }

            return Result<FabricInfo>.Failure(LauncherError.Error("fabric_not_installed", "Fabric is not installed."));
        }
        catch (Exception ex)
        {
            return Result<FabricInfo>.Failure(LauncherError.Error("fabric_info_failed", "Failed to get Fabric installation info.", ex));
        }
    }

    private string? FindJavaExecutable()
    {
        // Try PATH first
        var pathJava = FindJavaOnPath();
        if (pathJava != null) return pathJava;

        // Try common locations
        var commonLocations = new[]
        {
            @"C:\Program Files\Java\jdk-21\bin\java.exe",
            @"C:\Program Files\Eclipse Adoptium\jdk-21\bin\java.exe",
        };

        foreach (var location in commonLocations)
        {
            if (File.Exists(location)) return location;
        }

        return null;
    }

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

    private Result SaveFabricVersionToInstance(string minecraftVersion, string loaderVersion)
    {
        try
        {
            var configResult = _configService.Load();
            if (!configResult.IsSuccess)
                return Result.Failure(configResult.Error!);

            var config = configResult.Value!;
            var mainInstance = config.Instances.FirstOrDefault(i => i.Id == "Main");
            if (mainInstance == null)
                return Result.Failure(LauncherError.Error("fabric_config_no_instance", "No Main instance found in config."));

            mainInstance.FabricVersion = loaderVersion;
            mainInstance.MinecraftVersion = minecraftVersion;

            return _configService.Save(config);
        }
        catch (Exception ex)
        {
            return Result.Failure(LauncherError.Error("fabric_config_save_failed", "Failed to save Fabric version to instance config.", ex));
        }
    }

    private Result<FabricInfo> VerifyFabricInstallation(string minecraftVersion, string loaderVersion, string fabricDir)
    {
        try
        {
            var versionsDir = Path.Combine(fabricDir, "versions");
            if (!SD.Exists(versionsDir))
                return Result<FabricInfo>.Failure(LauncherError.Error("fabric_verify_failed", "Fabric versions directory not found after installation."));

            var versionDirName = $"fabric-loader-{loaderVersion}-{minecraftVersion}";
            var versionDir = Path.Combine(versionsDir, versionDirName);
            if (!SD.Exists(versionDir))
                return Result<FabricInfo>.Failure(LauncherError.Error("fabric_verify_failed", $"Fabric loader {loaderVersion} not found after installation."));

            var profileJsonPath = Path.Combine(versionDir, $"{versionDirName}.json");
            if (!File.Exists(profileJsonPath))
                return Result<FabricInfo>.Failure(LauncherError.Error("fabric_verify_failed", $"Fabric profile JSON not found for loader {loaderVersion}."));

            // Check for loader JAR in libraries directory
            var loaderJarPath = Path.Combine(fabricDir, "libraries", "net", "fabricmc", "fabric-loader", loaderVersion, $"fabric-loader-{loaderVersion}.jar");
            var loaderJarExists = File.Exists(loaderJarPath);

            return Result<FabricInfo>.Success(new FabricInfo
            {
                Version = loaderVersion,
                IsInstalled = true,
                InstallationPath = versionDir,
                InstallerPath = loaderJarExists ? loaderJarPath : profileJsonPath
            });
        }
        catch (Exception ex)
        {
            return Result<FabricInfo>.Failure(LauncherError.Error("fabric_verify_exception", "Failed to verify Fabric installation.", ex));
        }
    }
}
