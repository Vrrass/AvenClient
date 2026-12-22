using System.Text.Json;
using System.IO;
using SD = System.IO.Directory;
using AvenClient.Core.Common;
using AvenClient.Core.Directory;
using AvenClient.Core.Minecraft;

namespace AvenClient.Infrastructure.Minecraft;

public sealed class MinecraftVersionService : IMinecraftVersionService
{
    private static readonly HttpClient s_httpClient = new()
    {
        Timeout = TimeSpan.FromMinutes(2)
    };

    static MinecraftVersionService()
    {
        s_httpClient.DefaultRequestHeaders.UserAgent.Add(new System.Net.Http.Headers.ProductInfoHeaderValue("AvenClient", "1.0"));
    }

    private const string VersionManifestUrl = "https://launchermeta.mojang.com/mc/game/version_manifest.json";

    public async Task<Result<string>> GetVersionManifestAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromMinutes(2));
            var json = await s_httpClient.GetStringAsync(VersionManifestUrl, cts.Token);
            return Result<string>.Success(json);
        }
        catch (Exception ex)
        {
            return Result<string>.Failure(LauncherError.Error("minecraft_manifest_failed", "Failed to fetch Minecraft version manifest from Mojang.", ex, isRetryable: true));
        }
    }

    public async Task<Result<string>> GetVersionJsonAsync(string versionId, CancellationToken cancellationToken = default)
    {
        try
        {
            // First get the manifest to find the version JSON URL
            var manifestResult = await GetVersionManifestAsync(cancellationToken);
            if (!manifestResult.IsSuccess)
                return Result<string>.Failure(manifestResult.Error!);

            var manifestDoc = JsonDocument.Parse(manifestResult.Value!);
            foreach (var version in manifestDoc.RootElement.GetProperty("versions").EnumerateArray())
            {
                var id = version.GetProperty("id").GetString();
                if (string.Equals(id, versionId, StringComparison.OrdinalIgnoreCase))
                {
                    var url = version.GetProperty("url").GetString()!;
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    cts.CancelAfter(TimeSpan.FromMinutes(2));
                    var versionJson = await s_httpClient.GetStringAsync(url, cts.Token);
                    return Result<string>.Success(versionJson);
                }
            }

            return Result<string>.Failure(LauncherError.Error("minecraft_version_not_found", $"Minecraft version '{versionId}' not found in manifest."));
        }
        catch (Exception ex)
        {
            return Result<string>.Failure(LauncherError.Error("minecraft_version_json_failed", $"Failed to fetch version JSON for {versionId}.", ex, isRetryable: true));
        }
    }

    public async Task<Result<MinecraftVersionMetadata>> GetVersionMetadataAsync(string versionId, CancellationToken cancellationToken = default)
    {
        var jsonResult = await GetVersionJsonAsync(versionId, cancellationToken);
        if (!jsonResult.IsSuccess)
            return Result<MinecraftVersionMetadata>.Failure(jsonResult.Error!);

        try
        {
            var doc = JsonDocument.Parse(jsonResult.Value!);
            var root = doc.RootElement;

            var metadata = new MinecraftVersionMetadata
            {
                Id = root.GetProperty("id").GetString()!,
                MainClass = root.TryGetProperty("mainClass", out var mc) ? mc.GetString() : null,
                Assets = root.TryGetProperty("assets", out var a) ? a.GetString() : null
            };

            // Asset index
            if (root.TryGetProperty("assetIndex", out var assetIndex))
            {
                metadata.AssetIndexId = assetIndex.TryGetProperty("id", out var ai) ? ai.GetString() : null;
                metadata.AssetIndexUrl = assetIndex.TryGetProperty("url", out var au) ? au.GetString() : null;
            }

            // Downloads - client jar
            if (root.TryGetProperty("downloads", out var downloads) &&
                downloads.TryGetProperty("client", out var client))
            {
                metadata.JarUrl = client.TryGetProperty("url", out var cu) ? cu.GetString() : null;
                metadata.JarSha1 = client.TryGetProperty("sha1", out var cs) ? cs.GetString() : null;
                metadata.JarSize = client.TryGetProperty("size", out var sz) ? sz.GetInt64() : null;
            }

            // Libraries
            if (root.TryGetProperty("libraries", out var libraries))
            {
                foreach (var lib in libraries.EnumerateArray())
                {
                    var library = ParseLibrary(lib);
                    if (library != null && library.AppliesToCurrentPlatform)
                        metadata.Libraries.Add(library);
                }
            }

            // Arguments
            if (root.TryGetProperty("arguments", out var arguments))
            {
                // Game arguments
                if (arguments.TryGetProperty("game", out var gameArgs))
                {
                    foreach (var arg in gameArgs.EnumerateArray())
                    {
                        if (arg.ValueKind == JsonValueKind.String)
                            metadata.GameArguments.Add(arg.GetString()!);
                    }
                }

                // JVM arguments
                if (arguments.TryGetProperty("jvm", out var jvmArgs))
                {
                    foreach (var arg in jvmArgs.EnumerateArray())
                    {
                        if (arg.ValueKind == JsonValueKind.String)
                            metadata.JvmArguments.Add(arg.GetString()!);
                    }
                }
            }

            return Result<MinecraftVersionMetadata>.Success(metadata);
        }
        catch (Exception ex)
        {
            return Result<MinecraftVersionMetadata>.Failure(LauncherError.Error("minecraft_metadata_parse_failed", $"Failed to parse version metadata for {versionId}.", ex));
        }
    }

    private static Library? ParseLibrary(JsonElement lib)
    {
        try
        {
            var name = lib.GetProperty("name").GetString()!;
            var library = new Library { Name = name };

            // Downloads info
            if (lib.TryGetProperty("downloads", out var downloads))
            {
                // Artifact
                if (downloads.TryGetProperty("artifact", out var artifact))
                {
                    library.Path = artifact.TryGetProperty("path", out var p) ? p.GetString() : null;
                    library.Sha1 = artifact.TryGetProperty("sha1", out var s) ? s.GetString() : null;
                    library.Size = artifact.TryGetProperty("size", out var sz) ? sz.GetInt64() : null;
                    var url = artifact.TryGetProperty("url", out var u) ? u.GetString() : null;
                    if (!string.IsNullOrEmpty(url)) library.Url = url;
                }

                // Classifiers (natives)
                if (downloads.TryGetProperty("classifiers", out var classifiers))
                {
                    foreach (var classifier in classifiers.EnumerateObject())
                    {
                        var classifierName = classifier.Name;
                        var classifierObj = classifier.Value;
                        if (classifierObj.TryGetProperty("path", out var p) &&
                            classifierObj.TryGetProperty("sha1", out var s) &&
                            classifierObj.TryGetProperty("size", out var sz))
                        {
                            // We store classifier info; the download URL would need construction
                            library.IsNative = true;
                            library.Classifier = classifierName;
                        }
                    }
                }
            }

            // Rules
            if (lib.TryGetProperty("rules", out var rules))
            {
                foreach (var rule in rules.EnumerateArray())
                {
                    var osRule = new OsRule();
                    if (rule.TryGetProperty("action", out var action))
                        osRule.Action = action.GetString() == "allow";
                    if (rule.TryGetProperty("os", out var os))
                    {
                        if (os.TryGetProperty("name", out var osName))
                            osRule.Os = osName.GetString();
                    }
                    library.Rules.Add(osRule);
                }
            }

            return library;
        }
        catch
        {
            return null;
        }
    }
}
