using System.IO;
using System.Security.Cryptography;
using SD = System.IO.Directory;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.IO.Compression;
using AvenClient.Core.Common;
using AvenClient.Core.Configuration;
using AvenClient.Core.Directory;
using AvenClient.Core.Downloads;
using AvenClient.Core.Logging;
using AvenClient.Core.Mods;
using AvenClient.Infrastructure.GitHub;

namespace AvenClient.Infrastructure.Mods;

public sealed class AvenModService : IAvenModService
{
    private readonly IDownloadService _downloadService;
    private readonly IFileIntegrityService _integrityService;
    private readonly IFileRepairService _repairService;
    private readonly ILogBroker _logBroker;
    private readonly IGitHubReleaseClient _githubReleaseClient;

    public AvenModService(IDownloadService downloadService, IFileIntegrityService integrityService, IFileRepairService repairService, ILogBroker logBroker, IGitHubReleaseClient githubReleaseClient)
    {
        _downloadService = downloadService;
        _integrityService = integrityService;
        _repairService = repairService;
        _logBroker = logBroker;
        _githubReleaseClient = githubReleaseClient;
    }

    public async Task<Result<ModInfo>> GetRequiredModInfoAsync(string projectId, string minecraftVersion, string modLoader, CancellationToken cancellationToken = default)
    {
        try
        {
            _logBroker.Info($"Resolving mod info from Modrinth: {projectId}", "AvenModService");

            // Get project metadata
            var projectUrl = $"https://api.modrinth.com/v2/project/{projectId}";
            var projectResult = await _downloadService.DownloadBytesAsync(projectUrl, cancellationToken);
            if (!projectResult.IsSuccess)
                return Result<ModInfo>.Failure(projectResult.Error!);

            var projectDoc = JsonDocument.Parse(projectResult.Value!);
            var projectRoot = projectDoc.RootElement;

            var modId = projectRoot.TryGetProperty("slug", out var slug) ? slug.GetString() : (projectRoot.TryGetProperty("id", out var id) ? id.GetString()! : projectId);
            var modTitle = projectRoot.TryGetProperty("title", out var title) ? title.GetString() : projectId;

            // Get versions
            var versionsUrl = $"https://api.modrinth.com/v2/project/{projectId}/version";
            var versionsResult = await _downloadService.DownloadBytesAsync(versionsUrl, cancellationToken);
            if (!versionsResult.IsSuccess)
                return Result<ModInfo>.Failure(versionsResult.Error!);

            var versionsDoc = JsonDocument.Parse(versionsResult.Value!);
            foreach (var version in versionsDoc.RootElement.EnumerateArray())
            {
                var versionNumber = version.TryGetProperty("version_number", out var vn) ? vn.GetString() : string.Empty;

                // Check game versions and loaders
                var gameVersions = version.TryGetProperty("game_versions", out var gv) ? gv.EnumerateArray().Select(x => x.GetString()!).ToList() : new List<string>();
                var loaders = version.TryGetProperty("loaders", out var ld) ? ld.EnumerateArray().Select(x => x.GetString()!).ToList() : new List<string>();

                if (!gameVersions.Contains(minecraftVersion)) continue;
                if (!loaders.Contains(modLoader)) continue;

                // Find the primary file
                string? fileUrl = null;
                string? fileName = null;
                string? fileSha1 = null;
                string? fileSha512 = null;
                long? fileSize = null;

                if (version.TryGetProperty("files", out var files))
                {
                    foreach (var file in files.EnumerateArray())
                    {
                        var primary = file.TryGetProperty("primary", out var p) && p.GetBoolean();
                        if (primary)
                        {
                            fileUrl = file.TryGetProperty("url", out var u) ? u.GetString() : null;
                            fileName = file.TryGetProperty("filename", out var fn) ? fn.GetString() : null;
                            fileSize = file.TryGetProperty("size", out var sz) ? sz.GetInt64() : null;

                            if (file.TryGetProperty("hashes", out var hashes))
                            {
                                fileSha1 = hashes.TryGetProperty("sha1", out var s) ? s.GetString() : null;
                                if (hashes.TryGetProperty("sha512", out var sha512))
                                    fileSha512 = sha512.GetString();
                            }

                            break;
                        }
                    }
                }

                if (string.IsNullOrEmpty(fileUrl)) continue;

                // Parse dependencies
                var dependencies = new List<string>();
                if (version.TryGetProperty("dependencies", out var deps))
                {
                    foreach (var dep in deps.EnumerateArray())
                    {
                        var depType = dep.TryGetProperty("dependency_type", out var dt) ? dt.GetString() : string.Empty;
                        if (!string.Equals(depType, "required", StringComparison.OrdinalIgnoreCase)) continue;

                        var depProjectId = dep.TryGetProperty("project_id", out var pid) ? pid.GetString() : null;
                        if (!string.IsNullOrEmpty(depProjectId))
                            dependencies.Add(depProjectId);
                    }
                }

                _logBroker.Info($"  Found compatible version: {versionNumber} ({fileName})", "AvenModService");
                _logBroker.Info($"  Dependencies: {string.Join(", ", dependencies)}", "AvenModService");

                return Result<ModInfo>.Success(new ModInfo
                {
                    Id = modId,
                    Version = versionNumber,
                    FileName = fileName ?? $"{modId}-{versionNumber}.jar",
                    DownloadUrl = fileUrl,
                    Source = "modrinth",
                    Sha1 = fileSha1,
                    Sha512 = fileSha512,
                    Size = fileSize,
                    IsAvenOwned = true,
                    Dependencies = dependencies
                });
            }

            return Result<ModInfo>.Failure(LauncherError.Error("mod_not_found", $"No compatible version of mod '{projectId}' found for Minecraft {minecraftVersion} + {modLoader}."));
        }
        catch (Exception ex)
        {
            return Result<ModInfo>.Failure(LauncherError.Error("mod_info_failed", $"Failed to resolve mod info for '{projectId}' from Modrinth.", ex, isRetryable: true));
        }
    }

    public async Task<Result<ModInfo>> GetRequiredModInfoAsync(RequiredModConfig modConfig, string minecraftVersion, string modLoader, CancellationToken cancellationToken = default)
    {
        if (string.Equals(modConfig.Source, "github", StringComparison.OrdinalIgnoreCase))
            return await GetGitHubModInfoAsync(modConfig, minecraftVersion, modLoader, cancellationToken);

        return await GetRequiredModInfoAsync(modConfig.ProjectId, minecraftVersion, modLoader, cancellationToken);
    }

    private async Task<Result<ModInfo>> GetGitHubModInfoAsync(RequiredModConfig modConfig, string minecraftVersion, string modLoader, CancellationToken cancellationToken)
    {
        var repo = string.IsNullOrWhiteSpace(modConfig.Repo) ? modConfig.ProjectId : modConfig.Repo;
        if (string.IsNullOrWhiteSpace(repo) || !repo.Contains('/'))
            return Result<ModInfo>.Failure(LauncherError.Error("github_invalid_repo", $"GitHub repo for '{modConfig.ProjectId}' must be in 'owner/repo' format."));

        var tag = string.IsNullOrWhiteSpace(modConfig.Tag) ? null : modConfig.Tag;
        var releaseResult = await _githubReleaseClient.GetReleaseAsync(repo, tag, cancellationToken);
        if (!releaseResult.IsSuccess)
            return Result<ModInfo>.Failure(releaseResult.Error!);

        var release = releaseResult.Value!;
        var assetResult = SelectGitHubAsset(release, modConfig, minecraftVersion, modLoader);
        if (!assetResult.IsSuccess)
            return Result<ModInfo>.Failure(assetResult.Error!);

        var asset = assetResult.Value!;
        var assetName = asset.Name;
        var installName = string.IsNullOrWhiteSpace(modConfig.InstallName) ? assetName : modConfig.InstallName;
        var version = ResolveGitHubVersion(release.Tag, assetName);

        return Result<ModInfo>.Success(new ModInfo
        {
            Id = string.IsNullOrWhiteSpace(modConfig.ModId) ? repo : modConfig.ModId,
            Version = version,
            FileName = installName,
            DownloadUrl = asset.BrowserDownloadUrl,
            Source = "github",
            Size = asset.Size,
            Sha256 = asset.GetSha256(),
            Repo = repo,
            Tag = release.Tag,
            AssetName = asset.Name,
            InstallName = installName,
            IsAvenOwned = true,
            Dependencies = new List<string>()
        });
    }

    private static Result<GitHubReleaseAsset> SelectGitHubAsset(GitHubRelease release, RequiredModConfig modConfig, string minecraftVersion, string modLoader)
    {
        if (release.Assets == null || release.Assets.Count == 0)
            return Result<GitHubReleaseAsset>.Failure(LauncherError.Error("github_api_no_assets", $"GitHub release {release.Tag} has no assets."));

        GitHubReleaseAsset? selected = null;

        if (!string.IsNullOrWhiteSpace(modConfig.AssetName))
        {
            selected = release.Assets.FirstOrDefault(asset => string.Equals(asset.Name, modConfig.AssetName, StringComparison.OrdinalIgnoreCase));
            if (selected == null)
                return Result<GitHubReleaseAsset>.Failure(LauncherError.Error("github_asset_not_found", $"Asset '{modConfig.AssetName}' was not found in GitHub release {release.Tag}."));
        }
        else
        {
            var jars = release.Assets
                .Where(asset => asset.IsJar)
                .Where(asset => IsCompatibleMinecraft(asset.Name, minecraftVersion))
                .ToList();

            if (jars.Count == 0)
                return Result<GitHubReleaseAsset>.Failure(LauncherError.Error("github_incompatible", $"GitHub release {release.Tag} has no JAR compatible with Minecraft {minecraftVersion}."));

            if (jars.Count == 1)
            {
                selected = jars[0];
            }
            else
            {
                var loaderMatches = jars.Where(asset => asset.Name.Contains(modLoader, StringComparison.OrdinalIgnoreCase)).ToList();
                var candidates = loaderMatches.Count > 0 ? loaderMatches : jars;
                if (candidates.Count == 1)
                    selected = candidates[0];
                else
                {
                    var names = string.Join(", ", candidates.Select(asset => asset.Name));
                    return Result<GitHubReleaseAsset>.Failure(LauncherError.Error("github_multiple_assets", $"GitHub release {release.Tag} has multiple compatible JAR assets ({names}). Set AssetName to choose one."));
                }
            }
        }

        if (selected == null)
            return Result<GitHubReleaseAsset>.Failure(LauncherError.Error("github_asset_not_found", $"Could not select a JAR asset for {release.Tag}."));

        if (string.IsNullOrWhiteSpace(selected.BrowserDownloadUrl))
            return Result<GitHubReleaseAsset>.Failure(LauncherError.Error("github_asset_invalid", $"Selected GitHub asset for {release.Tag} is missing a download URL."));

        return Result<GitHubReleaseAsset>.Success(selected);
    }

    private static string ResolveGitHubVersion(string? tag, string? assetName)
    {
        if (!string.IsNullOrWhiteSpace(tag))
        {
            var trimmedTag = tag.Trim().TrimStart('v', 'V');
            if (LooksLikeVersion(trimmedTag))
                return trimmedTag;
        }

        if (!string.IsNullOrWhiteSpace(assetName))
        {
            var matches = s_versionRegex.Matches(Path.GetFileNameWithoutExtension(assetName));
            if (matches.Count > 0)
                return matches[matches.Count - 1].Value;
        }

        return string.IsNullOrWhiteSpace(tag) ? string.Empty : tag.Trim();
    }

    private static bool LooksLikeVersion(string value)
    {
        var match = s_versionRegex.Match(value);
        return match.Success && match.Length == value.Length;
    }

    private static bool IsCompatibleMinecraft(string fileName, string minecraftVersion)
    {
        var name = fileName.ToLowerInvariant();
        var version = minecraftVersion.ToLowerInvariant();

        if (name.Contains(version))
            return true;

        var parts = version.Split('.');
        if (parts.Length >= 2)
        {
            var majorMinor = parts[0] + "." + parts[1];
            if (name.Contains(majorMinor + ".x") || name.Contains(majorMinor + "-") || name.Contains(majorMinor + "_"))
                return true;
        }

        return false;
    }

    private static string ComputeSha256(string filePath)
    {
        using var sha256 = SHA256.Create();
        using var stream = File.OpenRead(filePath);
        return Convert.ToHexString(sha256.ComputeHash(stream));
    }

    private static readonly Regex s_versionRegex = new(@"\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?", RegexOptions.Compiled);

    public async Task<Result<bool>> IsModInstalledAsync(string instanceModsPath, string fileName, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!SD.Exists(instanceModsPath))
                return Result<bool>.Success(false);

            var jarPath = Path.Combine(instanceModsPath, fileName);
            return Result<bool>.Success(File.Exists(jarPath));
        }
        catch (Exception ex)
        {
            return Result<bool>.Failure(LauncherError.Error("mod_check_failed", $"Failed to check if mod '{fileName}' is installed.", ex));
        }
    }

    public async Task<Result<ModInfo>> EnsureModInstalledAsync(RequiredModConfig modConfig, string minecraftVersion, string modLoader, string instanceModsPath, CancellationToken cancellationToken = default)
    {
        if (!modConfig.IsEnabled)
            return Result<ModInfo>.Success(new ModInfo { Id = modConfig.ProjectId, IsAvenOwned = true });

        var projectId = modConfig.ProjectId;
        var isGitHub = string.Equals(modConfig.Source, "github", StringComparison.OrdinalIgnoreCase);

        // Step 1: Resolve latest compatible version from the mod source
        var modInfoResult = await GetRequiredModInfoAsync(modConfig, minecraftVersion, modLoader, cancellationToken);
        if (!modInfoResult.IsSuccess)
            return Result<ModInfo>.Failure(modInfoResult.Error!);

        var latestModInfo = modInfoResult.Value!;
        if (string.IsNullOrEmpty(latestModInfo.FileName) || string.IsNullOrEmpty(latestModInfo.DownloadUrl))
            return Result<ModInfo>.Failure(LauncherError.Error("mod_invalid_info", $"Resolved mod info for '{projectId}' is missing filename or download URL."));

        // Step 2: Check if already installed, and compare versions
        string? installedJarPath = null;
        string? installedVersion = null;

        if (isGitHub)
        {
            var installed = FindInstalledGitHubMod(instanceModsPath, modConfig, latestModInfo.FileName);
            installedJarPath = installed?.Path;
            installedVersion = installed?.Version;
        }
        else
        {
            var installedMods = SD.Exists(instanceModsPath)
                ? SD.GetFiles(instanceModsPath, "*.jar", SearchOption.TopDirectoryOnly)
                : Enumerable.Empty<string>();

            foreach (var jar in installedMods)
            {
                var name = Path.GetFileName(jar);
                if (name != null && name.StartsWith(projectId, StringComparison.OrdinalIgnoreCase))
                {
                    installedJarPath = jar;
                    // Inspect fabric.mod.json to get the actual installed version
                    var jarInfo = InspectModJar(jar);
                    installedVersion = jarInfo.Item2 ?? Path.GetFileNameWithoutExtension(name);
                    break;
                }
            }
        }

        if (installedJarPath != null)
        {
            // Compare installed version with latest version
            var versionsEqual = string.Equals(installedVersion, latestModInfo.Version, StringComparison.OrdinalIgnoreCase);
            if (isGitHub)
                versionsEqual = !string.IsNullOrEmpty(installedVersion) &&
                    string.Equals(NormalizeVersion(installedVersion), NormalizeVersion(latestModInfo.Version), StringComparison.OrdinalIgnoreCase);

            if (isGitHub && !string.IsNullOrEmpty(latestModInfo.Sha256) && !string.IsNullOrEmpty(installedJarPath))
            {
                var installedSha256 = ComputeSha256(installedJarPath);
                if (!string.Equals(installedSha256, latestModInfo.Sha256, StringComparison.OrdinalIgnoreCase))
                    versionsEqual = false;
            }

            _logBroker.Info($"  Mod '{projectId}' found on disk: installed={installedVersion} latest={latestModInfo.Version} match={versionsEqual}", "AvenModService");

            if (versionsEqual)
            {
                _logBroker.Info($"  Mod '{projectId}' is already up to date, skipping download.", "AvenModService");
                return Result<ModInfo>.Success(new ModInfo
                {
                    Id = latestModInfo.Id,
                    Version = latestModInfo.Version,
                    FileName = Path.GetFileName(installedJarPath),
                    LocalPath = installedJarPath,
                    Source = latestModInfo.Source,
                    IsAvenOwned = true,
                    Sha1 = latestModInfo.Sha1,
                    Sha512 = latestModInfo.Sha512,
                    Sha256 = latestModInfo.Sha256,
                    Size = latestModInfo.Size,
                    DownloadUrl = latestModInfo.DownloadUrl,
                    Dependencies = latestModInfo.Dependencies
                });
            }

            _logBroker.Info($"  Mod '{projectId}' is outdated: installed={installedVersion} latest={latestModInfo.Version}, updating...", "AvenModService");
        }
        else
        {
            _logBroker.Info($"  Mod '{projectId}' not found on disk, installing latest version {latestModInfo.Version}.", "AvenModService");
        }

        // Step 3: Download to temp file first, then install
        var destPath = Path.Combine(instanceModsPath, SafeFileName(latestModInfo.FileName, $"{modConfig.ModId ?? modConfig.ProjectId}.jar"));
        var tmpPath = destPath + ".tmp";
        try
        {
            var downloadResult = await _downloadService.DownloadBytesAsync(latestModInfo.DownloadUrl, cancellationToken);
            if (!downloadResult.IsSuccess)
            {
                _logBroker.Error($"    Download failed: {downloadResult.Error?.Message}", "AvenModService");
                return Result<ModInfo>.Failure(downloadResult.Error!);
            }

            await File.WriteAllBytesAsync(tmpPath, downloadResult.Value!, cancellationToken);

            // Verify checksum if available
            if (!string.IsNullOrEmpty(latestModInfo.Sha256))
            {
                var actualSha256 = ComputeSha256(tmpPath);
                _logBroker.Info($"    Checksum SHA256: Expected={latestModInfo.Sha256} Actual={actualSha256}", "AvenModService");
                if (!string.Equals(actualSha256, latestModInfo.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(tmpPath);
                    _logBroker.Error($"    SHA256 mismatch for {projectId}", "AvenModService");
                    return Result<ModInfo>.Failure(LauncherError.Error("mod_checksum_mismatch", $"SHA256 mismatch for mod '{projectId}'."));
                }
            }
            else if (!string.IsNullOrEmpty(latestModInfo.Sha1))
            {
                var actualSha1 = _integrityService.ComputeSha1(tmpPath);
                _logBroker.Info($"    Checksum: Expected={latestModInfo.Sha1} Actual={actualSha1}", "AvenModService");
                if (!string.Equals(actualSha1, latestModInfo.Sha1, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(tmpPath);
                    _logBroker.Error($"    Checksum mismatch for {projectId}", "AvenModService");
                    return Result<ModInfo>.Failure(LauncherError.Error("mod_checksum_mismatch", $"Checksum mismatch for mod '{projectId}'."));
                }
            }

            // Verify it's a valid Fabric mod JAR and that its mod ID matches the config
            if (!TryInspectModJar(tmpPath, out var downloadedModId, out _))
            {
                File.Delete(tmpPath);
                _logBroker.Error($"    Invalid Fabric mod JAR for {projectId}", "AvenModService");
                return Result<ModInfo>.Failure(LauncherError.Error("mod_invalid_jar", $"Downloaded file for '{projectId}' is not a valid Fabric mod JAR."));
            }

            if (!string.IsNullOrWhiteSpace(modConfig.ModId) && !string.Equals(downloadedModId, modConfig.ModId, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(tmpPath);
                _logBroker.Error($"    Mod ID mismatch for {projectId}: expected '{modConfig.ModId}', got '{downloadedModId}'", "AvenModService");
                return Result<ModInfo>.Failure(LauncherError.Error("mod_mod_id_mismatch", $"Downloaded JAR for '{projectId}' has mod ID '{downloadedModId}', expected '{modConfig.ModId}'."));
            }

            // Replace atomically: back up the existing JAR, move the new one into place, then restore on failure.
            var backupPath = destPath + ".bak-" + Guid.NewGuid().ToString("N");
            var hadExisting = File.Exists(destPath);

            if (hadExisting)
            {
                try
                {
                    File.Move(destPath, backupPath);
                }
                catch (Exception ex)
                {
                    File.Delete(tmpPath);
                    _logBroker.Error($"    Failed to back up existing mod JAR: {ex.Message}", "AvenModService");
                    return Result<ModInfo>.Failure(LauncherError.Error("mod_install_failed", $"Failed to back up the existing mod JAR for '{projectId}'.", ex));
                }
            }

            try
            {
                File.Move(tmpPath, destPath);
            }
            catch
            {
                if (hadExisting && File.Exists(backupPath))
                {
                    try { File.Move(backupPath, destPath, overwrite: true); } catch { }
                }
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                throw;
            }

            try { if (File.Exists(backupPath)) File.Delete(backupPath); } catch { }

            // Remove stale JARs with the same Mod ID but a different filename.
            if (!string.IsNullOrWhiteSpace(modConfig.ModId))
            {
                foreach (var oldJar in SD.GetFiles(instanceModsPath, "*.jar", SearchOption.TopDirectoryOnly))
                {
                    if (string.Equals(oldJar, destPath, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var (oldId, _) = InspectModJar(oldJar);
                    if (!string.IsNullOrEmpty(oldId) && string.Equals(oldId, modConfig.ModId, StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(oldJar); } catch { }
                    }
                }
            }

            _logBroker.Info($"    Installed JAR: {destPath} ({new FileInfo(destPath).Length} bytes)", "AvenModService");

            // Inspect fabric.mod.json
            var modJarInfo = InspectModJar(destPath);
            if (!string.IsNullOrEmpty(modJarInfo.Item1))
                _logBroker.Info($"    Mod ID from fabric.mod.json: {modJarInfo.Item1}", "AvenModService");

            latestModInfo.LocalPath = destPath;
            return Result<ModInfo>.Success(latestModInfo);
        }
        catch (OperationCanceledException)
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            return Result<ModInfo>.Failure(LauncherError.Error("mod_download_cancelled", $"Download of mod '{projectId}' was cancelled."));
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            _logBroker.Error($"    Failed to install mod '{projectId}': {ex.Message}", "AvenModService", exception: ex);
            return Result<ModInfo>.Failure(LauncherError.Error("mod_install_failed", $"Failed to install mod '{projectId}'.", ex));
        }
    }

    private static (string Path, string? Version)? FindInstalledGitHubMod(string modsPath, RequiredModConfig modConfig, string? fallbackFileName)
    {
        if (!SD.Exists(modsPath))
            return null;

        foreach (var jar in SD.GetFiles(modsPath, "*.jar", SearchOption.TopDirectoryOnly))
        {
            var (modId, modVersion) = InspectModJar(jar);
            var matches = false;

            if (!string.IsNullOrWhiteSpace(modConfig.ModId) && !string.IsNullOrWhiteSpace(modId) &&
                string.Equals(modId, modConfig.ModId, StringComparison.OrdinalIgnoreCase))
                matches = true;

            if (!matches && !string.IsNullOrWhiteSpace(modConfig.InstallName) &&
                string.Equals(Path.GetFileName(jar), modConfig.InstallName, StringComparison.OrdinalIgnoreCase))
                matches = true;

            if (!matches && !string.IsNullOrWhiteSpace(fallbackFileName) &&
                string.Equals(Path.GetFileName(jar), fallbackFileName, StringComparison.OrdinalIgnoreCase))
                matches = true;

            if (matches)
                return (jar, modVersion);
        }

        return null;
    }

    private static string NormalizeVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return string.Empty;

        var trimmed = version.Trim();
        return trimmed.Length > 1 && (trimmed[0] == 'v' || trimmed[0] == 'V') && char.IsDigit(trimmed[1])
            ? trimmed[1..]
            : trimmed;
    }

    private static string SafeFileName(string? fileName, string fallback)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return fallback;

        var name = Path.GetFileName(fileName.Trim());

        if (string.IsNullOrWhiteSpace(name) || name == "." || name == "..")
            return fallback;

        return name;
    }

    public async Task<Result<List<ModInfo>>> EnsureAllRequiredModsAsync(List<RequiredModConfig> requiredMods, string minecraftVersion, string modLoader, string instanceModsPath, CancellationToken cancellationToken = default)
    {
        var results = new Dictionary<string, ModInfo>(StringComparer.OrdinalIgnoreCase);
        var resolving = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var errors = new List<string>();

        if (!SD.Exists(instanceModsPath))
            SD.CreateDirectory(instanceModsPath);

        async Task<Result<ModInfo>> InstallWithDependenciesAsync(RequiredModConfig modConfig)
        {
            var projectId = modConfig.ProjectId;

            // Cycle detection
            if (resolving.Contains(projectId))
                return Result<ModInfo>.Failure(LauncherError.Error("dependency_cycle", $"Circular dependency detected while installing '{projectId}'."));

            // Already processed (fast path - exact project ID match)
            if (results.ContainsKey(projectId))
                return Result<ModInfo>.Success(results[projectId]);

            resolving.Add(projectId);

            try
            {
                // First, resolve mod info to get canonical ID and dependencies
                var modInfoResult = await GetRequiredModInfoAsync(modConfig, minecraftVersion, modLoader, cancellationToken);
                if (!modInfoResult.IsSuccess)
                    return Result<ModInfo>.Failure(modInfoResult.Error!);

                var modInfo = modInfoResult.Value!;
                var canonicalId = modInfo.Id;

                // Check again using canonical ID (handles slug/internal ID mismatches)
                if (results.ContainsKey(canonicalId))
                    return Result<ModInfo>.Success(results[canonicalId]);

                // Install dependencies first
                foreach (var depProjectId in modInfo.Dependencies)
                {
                    // Skip if already have this canonical ID
                    if (results.ContainsKey(depProjectId)) continue;

                    _logBroker.Info($"  Installing dependency: {depProjectId} (required by {projectId})", "AvenModService");

                    RequiredModConfig depConfig;
                    if (modInfo.Source == "github" && depProjectId.Contains('/'))
                    {
                        depConfig = new RequiredModConfig
                        {
                            ProjectId = depProjectId,
                            Repo = depProjectId,
                            ModId = depProjectId,
                            IsEnabled = true
                        };
                    }
                    else
                    {
                        depConfig = new RequiredModConfig { ProjectId = depProjectId, IsEnabled = true };
                    }

                    var depResult = await InstallWithDependenciesAsync(depConfig);
                    if (!depResult.IsSuccess)
                    {
                        _logBroker.Error($"    Dependency {depProjectId} failed: {depResult.Error?.Message}", "AvenModService");
                        return Result<ModInfo>.Failure(depResult.Error!);
                    }

                    // Use the dep's canonical ID as the key
                    var depCanonicalId = depResult.Value.Id ?? depProjectId;
                    results[depCanonicalId] = depResult.Value!;
                }

                // Now install the mod itself
                var installResult = await EnsureModInstalledAsync(modConfig, minecraftVersion, modLoader, instanceModsPath, cancellationToken);
                if (!installResult.IsSuccess)
                    return installResult;

                // Use canonical ID as the Dictionary key
                results[canonicalId] = installResult.Value!;
                return installResult;
            }
            finally
            {
                resolving.Remove(projectId);
            }
        }

        foreach (var modConfig in requiredMods)
        {
            if (!modConfig.IsEnabled) continue;

            var result = await InstallWithDependenciesAsync(modConfig);
            if (!result.IsSuccess)
            {
                errors.Add($"'{modConfig.ProjectId}': {result.Error?.Message}");
                _logBroker.Error($"Required mod installation failed: {modConfig.ProjectId} - {result.Error?.Message}", "AvenModService");
            }
        }

        if (errors.Count > 0)
        {
            var errorMsg = $"Failed to install required mods: {string.Join("; ", errors)}";
            return Result<List<ModInfo>>.Failure(LauncherError.Error("required_mods_install_failed", errorMsg));
        }

        var installedList = results.Values.ToList();
        _logBroker.Info($"Required mods installation complete: {installedList.Count} unique mod(s) installed/verified", "AvenModService");
        return Result<List<ModInfo>>.Success(installedList);
    }

    private static (string? modId, string? modVersion) InspectModJar(string jarPath)
    {
        return TryInspectModJar(jarPath, out var modId, out var modVersion)
            ? (modId, modVersion)
            : (null, null);
    }

    private static bool TryInspectModJar(string jarPath, out string? modId, out string? modVersion)
    {
        modId = null;
        modVersion = null;

        try
        {
            using var archive = ZipFile.OpenRead(jarPath);
            var entry = archive.GetEntry("fabric.mod.json");
            if (entry == null)
                return false;

            using var reader = new StreamReader(entry.Open());
            using var document = JsonDocument.Parse(reader.ReadToEnd());
            var root = document.RootElement;

            if (root.TryGetProperty("id", out var idProperty) && idProperty.ValueKind == JsonValueKind.String)
                modId = idProperty.GetString();

            if (root.TryGetProperty("version", out var versionProperty) && versionProperty.ValueKind == JsonValueKind.String)
                modVersion = versionProperty.GetString();

            return !string.IsNullOrWhiteSpace(modId);
        }
        catch
        {
            return false;
        }
    }
}

public sealed class UserModService : IUserModService
{
    public Result<List<ModInfo>> ListUserMods(string modsPath)
    {
        try
        {
            var userModsDir = Path.Combine(modsPath, "..", "managed-mods", "user");
            userModsDir = Path.GetFullPath(userModsDir);

            var result = new List<ModInfo>();
            if (!SD.Exists(userModsDir))
                return Result<List<ModInfo>>.Success(result);

            foreach (var jar in SD.GetFiles(userModsDir, "*.jar", SearchOption.TopDirectoryOnly))
            {
                result.Add(new ModInfo
                {
                    Id = Path.GetFileNameWithoutExtension(jar)!,
                    FileName = Path.GetFileName(jar)!,
                    LocalPath = jar,
                    Source = "local",
                    IsAvenOwned = false
                });
            }

            return Result<List<ModInfo>>.Success(result);
        }
        catch (Exception ex)
        {
            return Result<List<ModInfo>>.Failure(LauncherError.Error("user_mods_list_failed", "Failed to list user mods.", ex));
        }
    }

    public Result CopyUserModToInstance(string sourcePath, string instanceModsPath)
    {
        try
        {
            if (!File.Exists(sourcePath))
                return Result.Failure(LauncherError.Error("user_mod_not_found", $"User mod not found: {sourcePath}"));

            var destPath = Path.Combine(instanceModsPath, Path.GetFileName(sourcePath)!);
            File.Copy(sourcePath, destPath, overwrite: true);
            return Result.Success();
        }
        catch (Exception ex)
        {
            return Result.Failure(LauncherError.Error("user_mod_copy_failed", $"Failed to copy user mod to instance mods directory.", ex));
        }
    }
}

public sealed class ModSyncService : IModSyncService
{
    public Result SynchronizeAvenMods(List<ModInfo> avenMods, string instanceModsPath)
    {
        try
        {
            if (!SD.Exists(instanceModsPath))
                SD.CreateDirectory(instanceModsPath);

            foreach (var mod in avenMods)
            {
                if (!mod.IsAvenOwned) continue;
                if (string.IsNullOrEmpty(mod.LocalPath) || !File.Exists(mod.LocalPath)) continue;

                var destPath = Path.Combine(instanceModsPath, mod.FileName ?? mod.Id + ".jar");
                if (!File.Exists(destPath))
                {
                    File.Copy(mod.LocalPath, destPath, overwrite: true);
                }
            }

            return Result.Success();
        }
        catch (Exception ex)
        {
            return Result.Failure(LauncherError.Error("mod_sync_failed", "Failed to synchronize Aven mods to instance mods directory.", ex));
        }
    }
}
