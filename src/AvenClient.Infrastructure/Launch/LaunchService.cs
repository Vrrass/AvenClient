using System.Diagnostics;
using System.IO;
using SD = System.IO.Directory;
using System.Text.Json;
using System.Text.RegularExpressions;
using AvenClient.Core.Common;
using AvenClient.Core.Configuration;
using AvenClient.Core.Directory;
using AvenClient.Core.Downloads;
using AvenClient.Core.Instances;
using AvenClient.Core.Launch;
using AvenClient.Core.Logging;
using AvenClient.Core.Minecraft;

namespace AvenClient.Infrastructure.Launch;

public sealed class LaunchService : ILaunchService
{
    private readonly IMinecraftVersionService _minecraftVersionService;
    private readonly IFileIntegrityService _integrityService;
    private readonly IFileRepairService _repairService;
    private readonly IDownloadService _downloadService;
    private readonly ILogBroker _logBroker;
    private readonly IPathProvider _pathProvider;
    private static readonly HttpClient s_httpClient = new()
    {
        Timeout = TimeSpan.FromMinutes(2)
    };

    static LaunchService()
    {
        s_httpClient.DefaultRequestHeaders.UserAgent.Add(new System.Net.Http.Headers.ProductInfoHeaderValue("AvenClient", "1.0"));
    }

    public LaunchService(IMinecraftVersionService minecraftVersionService,
        IFileIntegrityService integrityService,
        IFileRepairService repairService,
        IDownloadService downloadService,
        ILogBroker logBroker,
        IPathProvider pathProvider)
    {
        _minecraftVersionService = minecraftVersionService;
        _integrityService = integrityService;
        _repairService = repairService;
        _downloadService = downloadService;
        _logBroker = logBroker;
        _pathProvider = pathProvider;
    }

    public Result<bool> CanLaunch(IInstance instance, JavaInfo java, LaunchSettings settings, out string? error)
    {
        error = null;

        if (!java.IsValid)
        {
            error = "Java 21 is not available or not valid.";
            return Result<bool>.Failure(LauncherError.Error("launch_java_invalid", "Java 21 is not available or not valid."));
        }

        var launchValid = settings.IsValid(out var launchError);
        if (!launchValid)
        {
            error = launchError ?? "Launch settings are invalid.";
            return Result<bool>.Failure(LauncherError.Error("launch_settings_invalid", launchError ?? "Launch settings are invalid."));
        }

        if (!SD.Exists(instance.BasePath))
        {
            error = $"Instance directory does not exist: {instance.BasePath}";
            return Result<bool>.Failure(LauncherError.Error("launch_instance_missing", $"Instance directory does not exist: {instance.BasePath}"));
        }

        return Result<bool>.Success(true);
    }

    public async Task<Result<int>> LaunchMinecraftAsync(IInstance instance, JavaInfo java, LaunchSettings settings, CancellationToken cancellationToken = default)
    {
        var canLaunch = CanLaunch(instance, java, settings, out var error);
        if (!canLaunch.IsSuccess)
        {
            _logBroker.Error(error ?? "Cannot launch Minecraft", "LaunchService", instance.Id);
            return Result<int>.Failure(LauncherError.Error("launch_blocked", error ?? "Launch blocked."));
        }

        _logBroker.Info($"Preparing to launch Minecraft {instance.MinecraftVersion} on instance '{instance.Id}'", "LaunchService", instance.Id);

        // Step 1: Get version metadata
        var metadataResult = await _minecraftVersionService.GetVersionMetadataAsync(instance.MinecraftVersion, cancellationToken);
        if (!metadataResult.IsSuccess)
        {
            var msg = $"Failed to load Minecraft version metadata: {metadataResult.Error?.Message}";
            _logBroker.Error(msg, "LaunchService", instance.Id);
            return Result<int>.Failure(metadataResult.Error!);
        }
        var metadata = metadataResult.Value!;

        // Step 2: Save version JSON to versions directory
        var versionDir = Path.Combine(_pathProvider.VersionsDirectory, instance.MinecraftVersion);
        SD.CreateDirectory(versionDir);
        var versionJsonPath = Path.Combine(versionDir, $"{instance.MinecraftVersion}.json");
        try
        {
            var versionJson = await _minecraftVersionService.GetVersionJsonAsync(instance.MinecraftVersion, cancellationToken);
            if (versionJson.IsSuccess)
            {
                await File.WriteAllTextAsync(versionJsonPath, versionJson.Value!, cancellationToken);
                _logBroker.Info($"Saved version JSON: {versionJsonPath}", "LaunchService", instance.Id);
            }
        }
        catch (Exception ex)
        {
            _logBroker.Warning($"Failed to save version JSON: {ex.Message}", "LaunchService", instance.Id);
        }

        // Step 3: Download client jar if missing
        var clientJarPath = Path.Combine(instance.BasePath, "versions", instance.MinecraftVersion, $"{instance.MinecraftVersion}.jar");
        var clientJarDir = Path.GetDirectoryName(clientJarPath)!;
        SD.CreateDirectory(clientJarDir);

        if (!File.Exists(clientJarPath))
        {
            _logBroker.Info($"Downloading Minecraft client jar for {instance.MinecraftVersion}", "LaunchService", instance.Id);
            if (!string.IsNullOrEmpty(metadata.JarUrl))
            {
                var downloadResult = await _downloadService.DownloadToFileAsync(metadata.JarUrl, clientJarPath, cancellationToken);
                if (!downloadResult.IsSuccess)
                {
                    _logBroker.Error($"Failed to download Minecraft client jar: {downloadResult.Error?.Message}", "LaunchService", instance.Id);
                    return Result<int>.Failure(downloadResult.Error!);
                }
            }
            else
            {
                _logBroker.Error("Minecraft client jar URL is not available in version metadata.", "LaunchService", instance.Id);
                return Result<int>.Failure(LauncherError.Error("launch_no_client_jar", "Minecraft client jar URL is not available."));
            }
        }

        // Verify client jar hash
        if (!string.IsNullOrEmpty(metadata.JarSha1))
        {
            if (!_integrityService.VerifySha1(clientJarPath, metadata.JarSha1))
            {
                _logBroker.Error($"Minecraft client jar hash mismatch for {instance.MinecraftVersion}", "LaunchService", instance.Id);
                return Result<int>.Failure(LauncherError.Error("launch_jar_hash_mismatch", "Minecraft client jar hash verification failed."));
            }
        }

        // Step 4: Download ALL applicable Mojang libraries
        _logBroker.Info($"Downloading Minecraft libraries for {instance.MinecraftVersion}", "LaunchService", instance.Id);
        var librariesDir = _pathProvider.LibrariesDirectory;
        SD.CreateDirectory(librariesDir);

        int libsDownloaded = 0;
        int libsSkipped = 0;
        int libsFailed = 0;
        var classpathLibPaths = new List<string>();

        foreach (var lib in metadata.Libraries)
        {
            var libPath = await DownloadLibraryAsync(lib, librariesDir, cancellationToken);
            if (libPath != null)
            {
                classpathLibPaths.Add(libPath);
                if (File.Exists(libPath))
                {
                    var fi = new FileInfo(libPath);
                    _logBroker.Debug($"Library ready: {lib.Name} ({fi.Length} bytes)", "LaunchService", instance.Id);
                }
            }
            else
            {
                libsFailed++;
                _logBroker.Warning($"Library not available: {lib.Name}", "LaunchService", instance.Id);
            }
        }

        // Step 5: Download Fabric libraries
        var fabricLibPaths = new List<string>();
        if (!string.IsNullOrEmpty(instance.FabricVersion))
        {
            _logBroker.Info($"Downloading Fabric libraries for loader {instance.FabricVersion}", "LaunchService", instance.Id);
            var fabricDir = _pathProvider.FabricDirectory;
            var fabricLibsDir = Path.Combine(fabricDir, "libraries");
            SD.CreateDirectory(fabricLibsDir);

            var profileResult = _getFabricProfile(instance.MinecraftVersion, instance.FabricVersion, fabricDir);
            if (profileResult.IsSuccess)
            {
                var fabricProfile = profileResult.Value!;
                // Download libraries from Fabric profile
                if (fabricProfile.RootElement.TryGetProperty("libraries", out var fabricLibs))
                {
                    foreach (var flib in fabricLibs.EnumerateArray())
                    {
                        var libName = flib.TryGetProperty("name", out var ln) ? ln.GetString() : null;
                        if (string.IsNullOrEmpty(libName)) continue;

                        var libUrl = flib.TryGetProperty("url", out var lu) ? lu.GetString() : "https://maven.fabricmc.net/";
                        if (!libUrl.EndsWith("/")) libUrl += "/";

                        var libSha1 = flib.TryGetProperty("sha1", out var s) ? s.GetString() : null;
                        var libSize = flib.TryGetProperty("size", out var sz) ? (long?)sz.GetInt64() : null;

                        var parts = libName.Split(':');
                        if (parts.Length < 3) continue;

                        var group = parts[0];
                        var artifact = parts[1];
                        var version = parts[2];
                        var groupPath = group.Replace('.', '/');
                        var fileName = $"{artifact}-{version}.jar";
                        var destPath = Path.Combine(fabricLibsDir, groupPath, artifact, version, fileName);

                        var existingCheck = _integrityService.CheckFile(destPath, libSha1, libSize);
                        if (existingCheck.Exists && existingCheck.IsValid)
                        {
                            fabricLibPaths.Add(destPath);
                            continue;
                        }

                        var downloadUrl = $"{libUrl}{groupPath}/{artifact}/{version}/{fileName}";
                        _logBroker.Info($"Downloading Fabric library: {libName}", "LaunchService", instance.Id);
                        var downloadResult = await _downloadService.DownloadToFileAsync(downloadUrl, destPath, cancellationToken, overwrite: true);
                        if (downloadResult.IsSuccess && File.Exists(destPath))
                        {
                            // Verify checksum
                            if (!string.IsNullOrEmpty(libSha1) && !_integrityService.VerifySha1(destPath, libSha1))
                            {
                                _logBroker.Warning($"Fabric library checksum mismatch: {libName}", "LaunchService", instance.Id);
                                continue;
                            }
                            fabricLibPaths.Add(destPath);
                            var fi = new FileInfo(destPath);
                            _logBroker.Debug($"Fabric library ready: {libName} ({fi.Length} bytes)", "LaunchService", instance.Id);
                        }
                        else
                        {
                            _logBroker.Warning($"Failed to download Fabric library: {libName}", "LaunchService", instance.Id);
                        }
                    }
                }
            }
        }

        _logBroker.Info($"Libraries: {libsDownloaded} downloaded, {libsSkipped} skipped, {libsFailed} failed, {fabricLibPaths.Count} Fabric libraries", "LaunchService", instance.Id);

        // Step 6: Download asset index and asset objects
        string? assetIndexPath = null;
        if (!string.IsNullOrEmpty(metadata.AssetIndexUrl))
        {
            var assetsDir = _pathProvider.AssetsDirectory;
            SD.CreateDirectory(assetsDir);
            assetIndexPath = Path.Combine(assetsDir, "indexes", $"{metadata.AssetIndexId ?? instance.MinecraftVersion}.json");
            SD.CreateDirectory(Path.GetDirectoryName(assetIndexPath)!);

            if (!File.Exists(assetIndexPath))
            {
                _logBroker.Info($"Downloading asset index: {metadata.AssetIndexId}", "LaunchService", instance.Id);
                var assetIndexResult = await _downloadService.DownloadBytesAsync(metadata.AssetIndexUrl, cancellationToken);
                if (assetIndexResult.IsSuccess)
                {
                    await File.WriteAllBytesAsync(assetIndexPath, assetIndexResult.Value!, cancellationToken);
                    _logBroker.Info($"Asset index saved: {assetIndexPath}", "LaunchService", instance.Id);
                }
                else
                {
                    _logBroker.Warning($"Failed to download asset index: {assetIndexResult.Error?.Message}", "LaunchService", instance.Id);
                }
            }

            // Download asset objects from the index
            if (File.Exists(assetIndexPath))
            {
                var assetObjectsResult = await DownloadAssetObjectsAsync(assetIndexPath, assetsDir, cancellationToken);
                if (!assetObjectsResult.IsSuccess)
                {
                    _logBroker.Error($"Failed to download some asset objects: {assetObjectsResult.Error?.Message}", "LaunchService", instance.Id);
                    return Result<int>.Failure(assetObjectsResult.Error!);
                }
            }
        }

        // Step 7: Determine main class - use Fabric main class from profile if available
        string mainClass;
        if (!string.IsNullOrEmpty(instance.FabricVersion))
        {
            var fabricDir = _pathProvider.FabricDirectory;
            var profileResult = _getFabricProfile(instance.MinecraftVersion, instance.FabricVersion, fabricDir);
            if (profileResult.IsSuccess)
            {
                var profile = profileResult.Value!;
                var fabricMainClass = profile.RootElement.TryGetProperty("mainClass", out var mc) ? mc.GetString() : null;
                if (!string.IsNullOrEmpty(fabricMainClass))
                {
                    mainClass = fabricMainClass;
                    _logBroker.Info($"Using Fabric main class: {mainClass}", "LaunchService", instance.Id);
                }
                else
                {
                    mainClass = metadata.MainClass ?? "net.minecraft.client.main.Main";
                    _logBroker.Warning($"Fabric profile missing mainClass, using vanilla: {mainClass}", "LaunchService", instance.Id);
                }
            }
            else
            {
                mainClass = metadata.MainClass ?? "net.minecraft.client.main.Main";
                _logBroker.Warning($"Fabric profile not found, using vanilla main class: {mainClass}", "LaunchService", instance.Id);
            }
        }
        else
        {
            mainClass = metadata.MainClass ?? "net.minecraft.client.main.Main";
        }

        // Step 8: Build classpath
        var classpathParts = new List<string> { clientJarPath };
        foreach (var libPath in classpathLibPaths)
        {
            if (!classpathParts.Contains(libPath))
                classpathParts.Add(libPath);
        }
        foreach (var fabLibPath in fabricLibPaths)
        {
            if (!classpathParts.Contains(fabLibPath))
                classpathParts.Add(fabLibPath);
        }

        // Verify all classpath entries exist
        var missingClasspathEntries = new List<string>();
        foreach (var entry in classpathParts)
        {
            if (!File.Exists(entry))
                missingClasspathEntries.Add(entry);
        }

        if (missingClasspathEntries.Count > 0)
        {
            _logBroker.Error($"Missing classpath entries ({missingClasspathEntries.Count}):", "LaunchService", instance.Id);
            foreach (var missing in missingClasspathEntries.Take(10))
                _logBroker.Error($"  Missing: {missing}", "LaunchService", instance.Id);
            return Result<int>.Failure(LauncherError.Error("launch_incomplete_classpath", $"Missing {missingClasspathEntries.Count} classpath entries."));
        }

        var classpath = string.Join(Path.PathSeparator, classpathParts);
        _logBroker.Info($"Classpath built with {classpathParts.Count} entries", "LaunchService", instance.Id);

        // Step 9: Build JVM arguments
        var jvmArgs = new List<string>();
        jvmArgs.AddRange(metadata.JvmArguments);
        jvmArgs.Add($"-Xmx{settings.MaxMemoryMB}M");
        jvmArgs.Add($"-Xms{settings.MaxMemoryMB / 2}M");

        if (!string.IsNullOrWhiteSpace(settings.AdditionalJvmArguments))
            jvmArgs.Add(settings.AdditionalJvmArguments);

        var authName = settings.UseOfflineAccount ? settings.DefaultUsername : "AvenPlayer";
        var authUuid = "00000000-0000-000000000000";
        var authToken = "0";
        var nativesDir = _pathProvider.InstanceNativesDirectory(instance.Id);
        SD.CreateDirectory(nativesDir);

        // Replace placeholders in JVM arguments
        for (int i = 0; i < jvmArgs.Count; i++)
        {
            var arg = jvmArgs[i];
            arg = arg.Replace("${auth_player_name}", authName);
            arg = arg.Replace("${version_name}", instance.MinecraftVersion);
            arg = arg.Replace("${game_directory}", instance.BasePath);
            arg = arg.Replace("${assets_root}", _pathProvider.AssetsDirectory);
            arg = arg.Replace("${assets_index_name}", metadata.AssetIndexId ?? instance.MinecraftVersion);
            arg = arg.Replace("${auth_uuid}", authUuid);
            arg = arg.Replace("${auth_access_token}", authToken);
            arg = arg.Replace("${user_type}", "mojang");
            arg = arg.Replace("${version_type}", instance.FabricVersion != null ? "release" : "release");
            arg = arg.Replace("${demo}", "");
            arg = arg.Replace("${launcher_name}", "Aven Client");
            arg = arg.Replace("${launcher_version}", "1.0");
            arg = arg.Replace("${classpath}", classpath);
            arg = arg.Replace("${natives_directory}", nativesDir);
            arg = arg.Replace("${classpath_separator}", Path.PathSeparator.ToString());
            jvmArgs[i] = arg;
        }

// Step 10: Build game arguments
        var gameArgs = new List<string>(metadata.GameArguments);

        for (int i = 0; i < gameArgs.Count; i++)
        {
            var arg = gameArgs[i];
            arg = arg.Replace("${auth_player_name}", authName);
            arg = arg.Replace("${version_name}", instance.MinecraftVersion);
            arg = arg.Replace("${game_directory}", instance.BasePath);
            arg = arg.Replace("${assets_root}", _pathProvider.AssetsDirectory);
            arg = arg.Replace("${assets_index_name}", metadata.AssetIndexId ?? instance.MinecraftVersion);
            arg = arg.Replace("${auth_uuid}", authUuid);
            arg = arg.Replace("${auth_access_token}", authToken);
            arg = arg.Replace("${user_type}", "mojang");
            arg = arg.Replace("${version_type}", instance.FabricVersion != null ? "release" : "release");
            arg = arg.Replace("${demo}", "");
            arg = arg.Replace("${launcher_name}", "Aven Client");
            arg = arg.Replace("${launcher_version}", "1.0");
            arg = arg.Replace("${classpath}", classpath);
            arg = arg.Replace("${natives_directory}", nativesDir);
            arg = arg.Replace("${classpath_separator}", Path.PathSeparator.ToString());
            gameArgs[i] = arg;
        }

        _logBroker.Info($"Launching Minecraft with main class: {mainClass}", "LaunchService", instance.Id);
        _logBroker.Debug($"JVM args: {string.Join(" ", jvmArgs)}", "LaunchService", instance.Id);
        _logBroker.Debug($"Game args: {string.Join(" ", gameArgs)}", "LaunchService", instance.Id);

        var psi = new ProcessStartInfo
        {
            FileName = java.JavaExecutable!,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = instance.BasePath
        };

        var allArgs = new List<string>();
        allArgs.AddRange(jvmArgs);
        allArgs.Add(mainClass);
        allArgs.AddRange(gameArgs);
        foreach (var arg in allArgs)
            psi.ArgumentList.Add(arg);

        try
        {
            using var process = Process.Start(psi);
            if (process == null)
            {
                var msg = "Failed to start Minecraft process.";
                _logBroker.Error(msg, "LaunchService", instance.Id);
                return Result<int>.Failure(LauncherError.Error("launch_process_start_failed", msg));
            }

            _logBroker.Info($"Minecraft process started (PID: {process.Id})", "LaunchService", instance.Id);

            var stdoutTask = ForwardStreamAsync(process.StandardOutput, "Minecraft STDOUT", instance.Id, cancellationToken);
            var stderrTask = ForwardStreamAsync(process.StandardError, "Minecraft STDERR", instance.Id, cancellationToken);

            await process.WaitForExitAsync(cancellationToken);

            await stdoutTask;
            await stderrTask;

            _logBroker.Info($"Minecraft process exited with code {process.ExitCode}", "LaunchService", instance.Id);
            return Result<int>.Success(process.ExitCode);
        }
        catch (OperationCanceledException)
        {
            _logBroker.Warning("Minecraft launch was cancelled.", "LaunchService", instance.Id);
            return Result<int>.Failure(LauncherError.Error("launch_cancelled", "Minecraft launch was cancelled."));
        }
        catch (Exception ex)
        {
            _logBroker.Error($"Failed to launch Minecraft: {ex.Message}", "LaunchService", instance.Id, ex);
            return Result<int>.Failure(LauncherError.Error("launch_exception", "An exception occurred while launching Minecraft.", ex));
        }
    }

    private async Task<string?> DownloadLibraryAsync(Library library, string librariesDir, CancellationToken cancellationToken)
    {
        // If library has a direct path, use it
        if (!string.IsNullOrEmpty(library.Path))
        {
            var fullPath = Path.Combine(librariesDir, library.Path);
            if (File.Exists(fullPath)) return fullPath;

            // Try downloading from the artifact URL
            if (!string.IsNullOrEmpty(library.Url))
            {
                var destPath = fullPath;
                SD.CreateDirectory(Path.GetDirectoryName(destPath)!);
                var downloadResult = await _downloadService.DownloadToFileAsync(library.Url, destPath, cancellationToken, overwrite: true);
                if (downloadResult.IsSuccess && File.Exists(destPath))
                {
                    // Verify checksum if available
                    if (!string.IsNullOrEmpty(library.Sha1) && !_integrityService.VerifySha1(destPath, library.Sha1))
                    {
                        _logBroker.Warning($"Library checksum mismatch: {library.Name}", "LaunchService");
                        return null;
                    }
                    return destPath;
                }
            }
            return null;
        }

        // Construct path from Maven coordinates
        var pathParts = library.Name.Split(':');
        if (pathParts.Length < 2) return null;

        var group = pathParts[0];
        var artifact = pathParts[1];
        var version = pathParts.Length > 2 ? pathParts[2] : "1.0";
        var groupPath = group.Replace('.', '/');

        var classifier = string.Empty;
        if (library.IsNative && !string.IsNullOrEmpty(library.Classifier))
            classifier = "-" + library.Classifier;

        var fileName = $"{artifact}-{version}{classifier}.jar";
        var libPath = Path.Combine(librariesDir, groupPath, artifact, version, fileName);

        if (File.Exists(libPath)) return libPath;

        // Download from artifact URL or construct from Maven repo
        if (!string.IsNullOrEmpty(library.Url))
        {
            var downloadUrl = library.Url;
            if (!downloadUrl.EndsWith("/")) downloadUrl += "/";
            downloadUrl += fileName;

            SD.CreateDirectory(Path.GetDirectoryName(libPath)!);
            var downloadResult = await _downloadService.DownloadToFileAsync(downloadUrl, libPath, cancellationToken, overwrite: true);
            if (downloadResult.IsSuccess && File.Exists(libPath))
            {
                if (!string.IsNullOrEmpty(library.Sha1) && !_integrityService.VerifySha1(libPath, library.Sha1))
                {
                    _logBroker.Warning($"Library checksum mismatch: {library.Name}", "LaunchService");
                    return null;
                }
                return libPath;
            }
        }

        return null;
    }

    private Result<JsonDocument> _getFabricProfile(string minecraftVersion, string loaderVersion, string fabricDir)
    {
        try
        {
            var versionDirName = $"fabric-loader-{loaderVersion}-{minecraftVersion}";
            var profileJsonPath = Path.Combine(fabricDir, "versions", versionDirName, $"{versionDirName}.json");
            if (!File.Exists(profileJsonPath))
                return Result<JsonDocument>.Failure(LauncherError.Error("fabric_profile_not_found", $"Fabric profile not found: {profileJsonPath}"));

            var json = File.ReadAllText(profileJsonPath);
            var doc = JsonDocument.Parse(json);
            return Result<JsonDocument>.Success(doc);
        }
        catch (Exception ex)
        {
            return Result<JsonDocument>.Failure(LauncherError.Error("fabric_profile_read_failed", "Failed to read Fabric profile.", ex));
        }
    }

    private async Task ForwardStreamAsync(StreamReader reader, string source, string instanceId, CancellationToken cancellationToken)
    {
        try
        {
            string? line;
            while ((line = await reader.ReadLineAsync(cancellationToken)) != null && !cancellationToken.IsCancellationRequested)
                _logBroker.Info(line, source, instanceId);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logBroker.Error($"Log forwarding error for {source}: {ex.Message}", source, instanceId, ex);
        }
    }

    private async Task<Result<int>> DownloadAssetObjectsAsync(string assetIndexPath, string assetsDir, CancellationToken cancellationToken)
    {
        try
        {
            var json = await File.ReadAllTextAsync(assetIndexPath, cancellationToken);
            var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (!root.TryGetProperty("objects", out var objects))
            {
                return Result<int>.Success(0);
            }

            var assetObjectsDir = Path.Combine(assetsDir, "objects");
            SD.CreateDirectory(assetObjectsDir);

            int downloaded = 0;
            int skipped = 0;
            int failed = 0;

            foreach (var obj in objects.EnumerateObject())
            {
                var assetKey = obj.Name;
                var hash = obj.Value.TryGetProperty("hash", out var hashProp) ? hashProp.GetString() : null;
                var size = obj.Value.TryGetProperty("size", out var sizeProp) ? (long?)sizeProp.GetInt64() : null;

                if (string.IsNullOrEmpty(hash)) continue;

                var firstTwo = hash[..2];
                var destPath = Path.Combine(assetObjectsDir, firstTwo, hash);

                // Skip if already valid
                if (File.Exists(destPath))
                {
                    var existingCheck = _integrityService.CheckFile(destPath, hash, size);
                    if (existingCheck.Exists && existingCheck.IsValid)
                    {
                        skipped++;
                        continue;
                    }
                }

                // Download from Mojang resources
                var downloadUrl = $"https://resources.download.minecraft.net/{firstTwo}/{hash}";
                SD.CreateDirectory(Path.GetDirectoryName(destPath)!);

                var downloadResult = await _downloadService.DownloadToFileAsync(downloadUrl, destPath, cancellationToken, overwrite: true);
                if (!downloadResult.IsSuccess)
                {
                    _logBroker.Warning($"Failed to download asset {assetKey ?? hash}: {downloadResult.Error?.Message}", "LaunchService");
                    failed++;
                    continue;
                }

                // Verify checksum
                if (!string.IsNullOrEmpty(hash) && !_integrityService.VerifySha1(destPath, hash))
                {
                    _logBroker.Warning($"Asset checksum mismatch: {assetKey ?? hash}", "LaunchService");
                    try { File.Delete(destPath); } catch { }
                    failed++;
                    continue;
                }

                downloaded++;
                _logBroker.Debug($"Asset downloaded: {assetKey ?? hash} ({new FileInfo(destPath).Length} bytes)", "LaunchService");
            }

            _logBroker.Info($"Asset objects: {downloaded} downloaded, {skipped} skipped, {failed} failed", "LaunchService");

            if (failed > 0 && downloaded == 0 && skipped == 0)
            {
                return Result<int>.Failure(LauncherError.Error("asset_download_failed", $"All {failed} asset objects failed to download."));
            }

            return Result<int>.Success(downloaded + skipped);
        }
        catch (Exception ex)
        {
            return Result<int>.Failure(LauncherError.Error("asset_objects_failed", "Failed to process asset objects.", ex));
        }
    }
}
