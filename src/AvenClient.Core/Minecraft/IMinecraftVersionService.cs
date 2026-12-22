using AvenClient.Core.Common;

namespace AvenClient.Core.Minecraft;

public interface IMinecraftVersionService
{
    Task<Result<string>> GetVersionManifestAsync(CancellationToken cancellationToken = default);
    Task<Result<string>> GetVersionJsonAsync(string versionId, CancellationToken cancellationToken = default);
    Task<Result<MinecraftVersionMetadata>> GetVersionMetadataAsync(string versionId, CancellationToken cancellationToken = default);
}

public sealed class MinecraftVersionMetadata
{
    public string Id { get; set; } = string.Empty;
    public string? MainClass { get; set; }
    public string? Assets { get; set; }
    public string? AssetIndexId { get; set; }
    public string? AssetIndexUrl { get; set; }
    public string? JarUrl { get; set; }
    public string? JarSha1 { get; set; }
    public long? JarSize { get; set; }
    public List<Library> Libraries { get; set; } = new();
    public List<string> GameArguments { get; set; } = new();
    public List<string> JvmArguments { get; set; } = new();
    public int? MinimumLauncherVersion { get; set; }
}

public sealed class Library
{
    public string Name { get; set; } = string.Empty;
    public string? Url { get; set; }
    public string? Path { get; set; }
    public string? Sha1 { get; set; }
    public long? Size { get; set; }
    public bool IsNative { get; set; }
    public string? Classifier { get; set; }
    public List<OsRule> Rules { get; set; } = new();
    public bool AppliesToCurrentPlatform => Rules.Count == 0 || Rules.All(r => r.Action == true || r.Action == null);
}

public sealed class OsRule
{
    public string? Os { get; set; }
    public bool? Action { get; set; }
}
