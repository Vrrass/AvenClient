using System.Text.Json.Serialization;

namespace AvenClient.Infrastructure.GitHub;

public sealed class GitHubReleaseAsset
{
    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("browser_download_url")]
    public string BrowserDownloadUrl { get; init; } = string.Empty;

    [JsonPropertyName("size")]
    public long? Size { get; init; }

    [JsonPropertyName("digest")]
    public string? Digest { get; init; }

    [JsonPropertyName("sha256")]
    public string? Sha256 { get; init; }

    public string? GetSha256()
    {
        if (!string.IsNullOrWhiteSpace(Sha256))
            return NormalizeSha256(Sha256);

        if (!string.IsNullOrWhiteSpace(Digest))
        {
            if (Digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                return NormalizeSha256(Digest["sha256:".Length..]);

            if (IsSha256(Digest))
                return NormalizeSha256(Digest);
        }

        return null;
    }

    public bool IsJar => Name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
        && !Name.Contains("sources", StringComparison.OrdinalIgnoreCase)
        && !Name.Contains("javadoc", StringComparison.OrdinalIgnoreCase);

    private static string? NormalizeSha256(string value)
    {
        var normalized = value.Trim();
        return IsSha256(normalized) ? normalized.ToLowerInvariant() : null;
    }

    private static bool IsSha256(string value)
    {
        return value.Length == 64 && value.All(Uri.IsHexDigit);
    }
}

public sealed class GitHubRelease
{
    [JsonPropertyName("tag_name")]
    public string Tag { get; init; } = string.Empty;

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("html_url")]
    public string? HtmlUrl { get; init; }

    [JsonPropertyName("assets")]
    public List<GitHubReleaseAsset> Assets { get; init; } = new();
}