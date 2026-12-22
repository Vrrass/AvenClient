using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AvenClient.Core.Common;
using AvenClient.Core.Logging;

namespace AvenClient.Infrastructure.GitHub;

public sealed class GitHubReleaseClient : IGitHubReleaseClient
{
    private const string UserAgent = "AvenClient/1.0";
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly Regex ExpandedAssetsTagRegex = new(
        @"releases/expanded_assets/(?<value>[^""'?#\s]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ReleaseTagUrlRegex = new(
        @"/releases/tag/(?<value>[^""'?#\s]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DownloadHrefRegex = new(
        @"href=[""'](?<url>[^""'#]*?/releases/download/(?<tail>[^""'#?]+))[""']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Sha256Regex = new(
        @"sha256:(?<hash>[a-fA-F0-9]{64})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LiRegex = new(
        @"<li\b[^>]*>(.*?)</li>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private readonly HttpClient _http;
    private readonly ILogBroker _log;

    public GitHubReleaseClient(HttpClient httpClient, ILogBroker logBroker)
    {
        _http = httpClient;
        _log = logBroker;
    }

    public Task<Result<GitHubRelease>> GetLatestReleaseAsync(string repo, CancellationToken cancellationToken = default)
        => GetReleaseAsync(repo, null, cancellationToken);

    public async Task<Result<GitHubRelease>> GetReleaseAsync(string repo, string? tag, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(repo) || !repo.Contains('/'))
            return Failure("github_invalid_repo", $"GitHub repo '{repo}' must be in 'owner/repo' format.");

        var apiResult = await GetFromApiAsync(repo, tag, cancellationToken);
        if (apiResult.IsSuccess)
            return apiResult;

        _log.Warning($"GitHub API unavailable for {repo}{(string.IsNullOrWhiteSpace(tag) ? string.Empty : $" tag '{tag}'")}: {apiResult.Error?.Message}", "GitHubReleaseClient");

        var webResult = await GetFromWebAsync(repo, tag, cancellationToken);
        if (webResult.IsSuccess)
        {
            _log.Info($"GitHub web fallback succeeded for {repo}{(string.IsNullOrWhiteSpace(tag) ? string.Empty : $" tag '{tag}'")}.", "GitHubReleaseClient");
            return webResult;
        }

        return Failure(
            "github_release_unavailable",
            $"Unable to resolve GitHub release for {repo}{(string.IsNullOrWhiteSpace(tag) ? string.Empty : $" tag '{tag}'")}. API: {apiResult.Error?.Message} Web fallback: {webResult.Error?.Message}.");
    }

    private async Task<Result<GitHubRelease>> GetFromApiAsync(string repo, string? tag, CancellationToken cancellationToken)
    {
        var url = string.IsNullOrWhiteSpace(tag)
            ? $"https://api.github.com/repos/{repo}/releases/latest"
            : $"https://api.github.com/repos/{repo}/releases/tags/{Uri.EscapeDataString(tag)}";

        try
        {
            var (response, body) = await GetAsync(url, "application/vnd.github+json", cancellationToken);
            using (response)
            {
                if (!response.IsSuccessStatusCode)
                {
                    LogApiFailure(response, body, url);
                    return Failure("github_api_error", BuildApiFailureMessage(url, response, body));
                }

                GitHubRelease? release;
                try
                {
                    release = JsonSerializer.Deserialize<GitHubRelease>(body, JsonOptions);
                }
                catch (JsonException ex)
                {
                    _log.Error($"GitHub API returned invalid JSON for {url}: {Truncate(body, 2000)}", "GitHubReleaseClient", exception: ex);
                    return Failure("github_api_invalid_json", $"GitHub API returned invalid JSON for {url}: {ex.Message}");
                }

                if (release == null || string.IsNullOrWhiteSpace(release.Tag))
                {
                    _log.Error($"GitHub API response for {url} did not contain a valid release tag: {Truncate(body, 2000)}", "GitHubReleaseClient");
                    return Failure("github_api_invalid_response", $"GitHub API returned an invalid release for {url}.");
                }

                if (release.Assets.Count == 0)
                {
                    _log.Warning($"GitHub API release {release.Tag} for {repo} has no assets. Body: {Truncate(body, 2000)}", "GitHubReleaseClient");
                    return Failure("github_api_no_assets", $"GitHub API release {release.Tag} for {repo} has no assets.", isRetryable: true);
                }

                return Result<GitHubRelease>.Success(release);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Failure("github_api_cancelled", "GitHub API request was cancelled.");
        }
        catch (OperationCanceledException ex)
        {
            _log.Error($"GitHub API request timed out for {url}.", "GitHubReleaseClient", exception: ex);
            return Failure("github_api_timeout", $"GitHub API request timed out for {url}.", ex, isRetryable: true);
        }
        catch (Exception ex)
        {
            _log.Error($"GitHub API request failed for {url}: {ex.Message}", "GitHubReleaseClient", exception: ex);
            return Failure("github_api_network", $"Failed to query GitHub API for {url}: {ex.Message}", ex, isRetryable: true);
        }
    }

    private async Task<Result<GitHubRelease>> GetFromWebAsync(string repo, string? tag, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(tag))
            return await GetFromHtmlAsync(repo, tag, cancellationToken);

        var htmlResult = await GetFromHtmlAsync(repo, null, cancellationToken);
        if (htmlResult.IsSuccess)
            return htmlResult;

        _log.Warning($"GitHub HTML fallback failed: {htmlResult.Error?.Message} Trying Atom feed.", "GitHubReleaseClient");

        var atomResult = await GetFromAtomAsync(repo, cancellationToken);
        if (!atomResult.IsSuccess)
        {
            return Failure(
                "github_web_fallback_failed",
                $"GitHub HTML and Atom fallbacks failed for {repo}. HTML: {htmlResult.Error?.Message} Atom: {atomResult.Error?.Message}.");
        }

        var assetsResult = await GetExpandedAssetsAsync(repo, atomResult.Value!, cancellationToken);
        if (assetsResult.IsSuccess)
            return assetsResult;

        return Failure(
            "github_web_fallback_failed",
            $"Atom feed identified release '{atomResult.Value}' for {repo}, but expanded assets could not be read: {assetsResult.Error?.Message}.");
    }

    private async Task<Result<GitHubRelease>> GetFromHtmlAsync(string repo, string? tag, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(tag))
        {
            var pageUrl = BuildReleasePageUrl(repo, tag);
            var (pageResponse, pageHtml) = await GetAsync(pageUrl, "text/html,application/xhtml+xml", cancellationToken);
            using (pageResponse)
            {
                if (!pageResponse.IsSuccessStatusCode)
                {
                LogHttpFailure(pageResponse, pageHtml, pageUrl, "HTML release page");
                return Failure("github_html_failed", $"GitHub HTML release page returned HTTP {(int)pageResponse.StatusCode} for {pageUrl}: {Truncate(pageHtml, 300)}");
                }

                var expandedUrl = BuildExpandedAssetsUrl(repo, tag);
                var assetsResult = await GetExpandedAssetsFromUrlAsync(expandedUrl, repo, tag, cancellationToken);
                if (assetsResult.IsSuccess)
                    return assetsResult;

                _log.Warning($"Expanded assets endpoint failed for {repo} tag '{tag}': {assetsResult.Error?.Message}", "GitHubReleaseClient");

                var direct = ParseExpandedAssets(pageHtml, repo, tag);
                if (direct.Count > 0)
                    return Result<GitHubRelease>.Success(new GitHubRelease { Tag = tag, Assets = direct });

                return Failure("github_html_assets_missing", $"Could not find JAR assets for {repo} tag '{tag}' in the HTML page or expanded assets endpoint.");
            }
        }

        var latestPageUrl = BuildLatestReleasePageUrl(repo);
        var (latestResponse, latestHtml) = await GetAsync(latestPageUrl, "text/html,application/xhtml+xml", cancellationToken);
        using (latestResponse)
        {
            if (!latestResponse.IsSuccessStatusCode)
            {
                LogHttpFailure(latestResponse, latestHtml, latestPageUrl, "HTML latest release page");
                return Failure("github_html_failed", $"GitHub HTML latest release page returned HTTP {(int)latestResponse.StatusCode} for {latestPageUrl}: {Truncate(latestHtml, 300)}");
            }

            var expanded = ExtractExpandedAssets(latestHtml, repo);
            if (expanded != null)
            {
                var assetsResult = await GetExpandedAssetsFromUrlAsync(expanded.Value.Url, repo, expanded.Value.Tag, cancellationToken);
                if (assetsResult.IsSuccess)
                    return assetsResult;

                _log.Warning($"Expanded assets endpoint failed for {repo} tag '{expanded.Value.Tag}': {assetsResult.Error?.Message}", "GitHubReleaseClient");
            }

            var tagFromHtml = ExtractTagFromHtml(latestHtml);
            if (!string.IsNullOrWhiteSpace(tagFromHtml))
            {
                var tagAssetsResult = await GetExpandedAssetsAsync(repo, tagFromHtml, cancellationToken);
                if (tagAssetsResult.IsSuccess)
                    return tagAssetsResult;
            }

            var directAssets = ParseExpandedAssets(latestHtml, repo, tagFromHtml ?? string.Empty);
            if (directAssets.Count > 0)
                return Result<GitHubRelease>.Success(new GitHubRelease { Tag = tagFromHtml ?? string.Empty, Assets = directAssets });

            return Failure("github_html_assets_missing", $"Could not find a release tag or JAR assets for {repo} on the HTML latest release page.");
        }
    }

    private async Task<Result<string>> GetFromAtomAsync(string repo, CancellationToken cancellationToken)
    {
        var url = $"https://github.com/{repo}/releases.atom";
        try
        {
            var (response, body) = await GetAsync(url, "application/atom+xml", cancellationToken);
            using (response)
            {
                if (!response.IsSuccessStatusCode)
                {
                    LogHttpFailure(response, body, url, "Atom feed");
                    return FailureString("github_atom_failed", $"Atom feed returned HTTP {(int)response.StatusCode} for {url}: {Truncate(body, 1000)}");
                }

                XDocument document;
                try
                {
                    document = XDocument.Parse(body);
                }
                catch (Exception ex)
                {
                    _log.Error($"Atom feed for {url} is not valid XML: {Truncate(body, 1000)}", "GitHubReleaseClient", exception: ex);
                    return FailureString("github_atom_invalid_xml", $"Atom feed for {url} is not valid XML.", ex);
                }

                var entry = document.Descendants().FirstOrDefault(e => e.Name.LocalName == "entry");
                if (entry == null)
                    return FailureString("github_atom_empty", $"Atom feed for {url} does not contain any releases.");

                var link = entry.Elements().FirstOrDefault(e =>
                    e.Name.LocalName == "link" &&
                    (string.IsNullOrEmpty(e.Attribute("rel")?.Value) ||
                     string.Equals(e.Attribute("rel")?.Value, "alternate", StringComparison.OrdinalIgnoreCase)))
                    ?? entry.Elements().FirstOrDefault(e => e.Name.LocalName == "link");

                var tag = ExtractTagFromUrl(link?.Attribute("href")?.Value);
                if (string.IsNullOrWhiteSpace(tag))
                {
                    _log.Error($"Atom entry for {url} does not contain a release tag link: {Truncate(body, 1000)}", "GitHubReleaseClient");
                    return FailureString("github_atom_no_tag", $"Atom entry for {url} does not contain a release tag link.");
                }

                return Result<string>.Success(tag);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return FailureString("github_atom_cancelled", "Atom feed request was cancelled.");
        }
        catch (OperationCanceledException ex)
        {
            _log.Error($"Atom feed request timed out for {url}.", "GitHubReleaseClient", exception: ex);
            return FailureString("github_atom_timeout", $"Atom feed request timed out for {url}.", ex, isRetryable: true);
        }
        catch (Exception ex)
        {
            _log.Error($"Atom feed request failed for {url}: {ex.Message}", "GitHubReleaseClient", exception: ex);
            return FailureString("github_atom_network", $"Failed to read Atom feed for {url}: {ex.Message}", ex, isRetryable: true);
        }
    }

    private async Task<Result<GitHubRelease>> GetExpandedAssetsAsync(string repo, string tag, CancellationToken cancellationToken)
        => await GetExpandedAssetsFromUrlAsync(BuildExpandedAssetsUrl(repo, tag), repo, tag, cancellationToken);

    private async Task<Result<GitHubRelease>> GetExpandedAssetsFromUrlAsync(string url, string repo, string tag, CancellationToken cancellationToken)
    {
        try
        {
            var (response, html) = await GetAsync(url, "text/html,application/xhtml+xml", cancellationToken);
            using (response)
            {
                if (!response.IsSuccessStatusCode)
                {
                LogHttpFailure(response, html, url, "expanded assets");
                return Failure("github_expanded_assets_failed", $"Expanded assets request returned HTTP {(int)response.StatusCode} for {url}: {Truncate(html, 300)}");
                }

                var assets = ParseExpandedAssets(html, repo, tag);
                if (assets.Count == 0)
                    return Failure("github_expanded_assets_empty", $"No JAR assets found at {url} for {repo} tag '{tag}'.");

                _log.Info($"GitHub web fallback found {assets.Count} JAR asset(s) for {repo} tag '{tag}'.", "GitHubReleaseClient");
                return Result<GitHubRelease>.Success(new GitHubRelease { Tag = tag, Assets = assets });
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Failure("github_expanded_assets_cancelled", "Expanded assets request was cancelled.");
        }
        catch (OperationCanceledException ex)
        {
            _log.Error($"Expanded assets request timed out for {url}.", "GitHubReleaseClient", exception: ex);
            return Failure("github_expanded_assets_timeout", $"Expanded assets request timed out for {url}.", ex, isRetryable: true);
        }
        catch (Exception ex)
        {
            _log.Error($"Expanded assets request failed for {url}: {ex.Message}", "GitHubReleaseClient", exception: ex);
            return Failure("github_expanded_assets_network", $"Failed to read expanded assets from {url}: {ex.Message}", ex, isRetryable: true);
        }
    }

    private async Task<(HttpResponseMessage Response, string Body)> GetAsync(string url, string accept, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(UserAgent);
        request.Headers.Accept.ParseAdd(accept);
        var response = await _http.SendAsync(request, cancellationToken);
        try
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            return (response, body);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private void LogApiFailure(HttpResponseMessage response, string body, string url)
    {
        var status = (int)response.StatusCode;
        var remaining = GetHeader(response, "X-RateLimit-Remaining");
        var reset = GetHeader(response, "X-RateLimit-Reset");
        var retryAfter = GetHeader(response, "Retry-After");
        var rateLimit = IsRateLimit(response, body);
        var resetText = TryFormatReset(reset);

        var message = rateLimit
            ? $"GitHub API rate limit (HTTP {status}) for {url}. Remaining={remaining ?? "unknown"}, Reset={resetText ?? reset ?? "unknown"}, Retry-After={retryAfter ?? "none"}. Body: {Truncate(body, 2000)}"
            : status == 403
                ? $"GitHub API HTTP 403 for {url} WITHOUT rate-limit indicators (Remaining={remaining ?? "unknown"}, Reset={resetText ?? reset ?? "unknown"}, Retry-After={retryAfter ?? "none"}). This is not proven to be a rate limit; possible causes include private repository access, permissions, or sender restrictions. Body: {Truncate(body, 2000)}"
                : $"GitHub API HTTP {status} for {url}. Remaining={remaining ?? "unknown"}, Reset={resetText ?? reset ?? "unknown"}, Retry-After={retryAfter ?? "none"}. Body: {Truncate(body, 2000)}";

        if (status is 403 or 429 or 404)
            _log.Error(message, "GitHubReleaseClient");
        else
            _log.Warning(message, "GitHubReleaseClient");
    }

    private void LogHttpFailure(HttpResponseMessage response, string body, string url, string source)
    {
        _log.Error(
            $"{source} request failed with HTTP {(int)response.StatusCode} for {url}. Remaining={GetHeader(response, "X-RateLimit-Remaining") ?? "unknown"}, Retry-After={GetHeader(response, "Retry-After") ?? "none"}. Body: {Truncate(body, 2000)}",
            "GitHubReleaseClient");
    }

    private string BuildApiFailureMessage(string url, HttpResponseMessage response, string body)
    {
        var status = (int)response.StatusCode;
        var rateLimit = IsRateLimit(response, body);
        var reason = rateLimit
            ? "rate limit"
            : status == 403
                ? "HTTP 403 without rate-limit indicators"
                : $"HTTP {status}";
        return $"GitHub API {reason} for {url}: {Truncate(body, 1000)}";
    }

    private static bool IsRateLimit(HttpResponseMessage response, string body)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            return true;

        if (response.StatusCode != HttpStatusCode.Forbidden)
            return false;

        var remaining = GetHeader(response, "X-RateLimit-Remaining");
        if (remaining == "0")
            return true;

        return body.Contains("rate limit exceeded", StringComparison.OrdinalIgnoreCase)
            || body.Contains("secondary rate limit", StringComparison.OrdinalIgnoreCase)
            || body.Contains("abuse rate limit", StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetHeader(HttpResponseMessage response, string name)
    {
        return response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
    }

    private static string? TryFormatReset(string? reset)
    {
        if (!long.TryParse(reset, out var unixSeconds))
            return reset;

        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(unixSeconds).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
        }
        catch
        {
            return reset;
        }
    }

    private static List<GitHubReleaseAsset> ParseExpandedAssets(string html, string repo, string expectedTag)
    {
        var result = new Dictionary<string, GitHubReleaseAsset>(StringComparer.OrdinalIgnoreCase);

        foreach (Match liMatch in LiRegex.Matches(html))
        {
            var chunk = liMatch.Groups[1].Value;
            var hrefMatch = DownloadHrefRegex.Match(chunk);
            if (!hrefMatch.Success)
                continue;

            var tail = hrefMatch.Groups["tail"].Value;
            var parsed = ParseDownloadTail(tail, repo, expectedTag);
            if (parsed == null)
                continue;

            var digestMatch = Sha256Regex.Match(chunk);
            var sha256 = digestMatch.Success ? digestMatch.Groups["hash"].Value.ToLowerInvariant() : null;
            result[parsed.Value.Name] = new GitHubReleaseAsset
            {
                Name = parsed.Value.Name,
                BrowserDownloadUrl = parsed.Value.DownloadUrl,
                Sha256 = sha256
            };
        }

        if (result.Count > 0)
            return result.Values.ToList();

        return ParseExpandedAssetsFallback(html, repo, expectedTag);
    }

    private static List<GitHubReleaseAsset> ParseExpandedAssetsFallback(string html, string repo, string expectedTag)
    {
        var result = new List<GitHubReleaseAsset>();
        var matches = DownloadHrefRegex.Matches(html);
        for (var i = 0; i < matches.Count; i++)
        {
            var parsed = ParseDownloadTail(matches[i].Groups["tail"].Value, repo, expectedTag);
            if (parsed == null)
                continue;

            var start = matches[i].Index;
            var end = i + 1 < matches.Count ? matches[i + 1].Index : html.Length;
            var window = html.Substring(start, Math.Min(html.Length - start, Math.Max(0, end - start)));
            var digestMatch = Sha256Regex.Match(window);
            result.Add(new GitHubReleaseAsset
            {
                Name = parsed.Value.Name,
                BrowserDownloadUrl = parsed.Value.DownloadUrl,
                Sha256 = digestMatch.Success ? digestMatch.Groups["hash"].Value.ToLowerInvariant() : null
            });
        }

        return result;
    }

    private static (string Name, string DownloadUrl)? ParseDownloadTail(string tail, string repo, string expectedTag)
    {
        var trimmed = tail.Split('?', '#')[0];
        var slash = trimmed.LastIndexOf('/');
        if (slash < 0)
            return null;

        var tag = Uri.UnescapeDataString(trimmed[..slash]);
        var file = Uri.UnescapeDataString(trimmed[(slash + 1)..]);
        if (!string.Equals(tag, expectedTag, StringComparison.OrdinalIgnoreCase))
            return null;

        if (!file.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
            return null;

        if (file.Contains("sources", StringComparison.OrdinalIgnoreCase) ||
            file.Contains("javadoc", StringComparison.OrdinalIgnoreCase) ||
            file.Contains('/') ||
            file.Contains(".."))
            return null;

        var name = Path.GetFileName(file);
        return (name, BuildReleaseDownloadUrl(repo, expectedTag, name));
    }

    private static string BuildReleaseDownloadUrl(string repo, string tag, string assetName)
        => $"https://github.com/{repo}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(assetName)}";

    private static string BuildExpandedAssetsUrl(string repo, string tag)
        => $"https://github.com/{repo}/releases/expanded_assets/{Uri.EscapeDataString(tag)}";

    private static string BuildReleasePageUrl(string repo, string tag)
        => $"https://github.com/{repo}/releases/tag/{Uri.EscapeDataString(tag)}";

    private static string BuildLatestReleasePageUrl(string repo)
        => $"https://github.com/{repo}/releases/latest";

    private static (string Url, string Tag)? ExtractExpandedAssets(string html, string repo)
    {
        var match = ExpandedAssetsTagRegex.Match(html);
        if (!match.Success)
            return null;

        var tag = Uri.UnescapeDataString(match.Groups["value"].Value);
        if (string.IsNullOrWhiteSpace(tag))
            return null;

        return (BuildExpandedAssetsUrl(repo, tag), tag);
    }

    private static string? ExtractTagFromHtml(string html)
    {
        var match = ReleaseTagUrlRegex.Match(html);
        return match.Success ? Uri.UnescapeDataString(match.Groups["value"].Value) : null;
    }

    private static string? ExtractTagFromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        string absolute;
        if (Uri.TryCreate(url, UriKind.Absolute, out var absoluteUri))
        {
            absolute = absoluteUri.ToString();
        }
        else if (url.StartsWith("/", StringComparison.Ordinal))
        {
            absolute = "https://github.com" + url;
        }
        else
        {
            return null;
        }

        var segments = new Uri(absolute).AbsolutePath.TrimEnd('/').Split('/');
        for (var i = 0; i < segments.Length - 2; i++)
        {
            if (segments[i].Equals("releases", StringComparison.OrdinalIgnoreCase) &&
                segments[i + 1].Equals("tag", StringComparison.OrdinalIgnoreCase))
            {
                return Uri.UnescapeDataString(string.Join("/", segments.Skip(i + 2)));
            }
        }

        return null;
    }

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength] + "...";

    private static Result<GitHubRelease> Failure(string code, string message, Exception? exception = null, bool isRetryable = false)
        => Result<GitHubRelease>.Failure(LauncherError.Error(code, message, exception, isRetryable));

    private static Result<string> FailureString(string code, string message, Exception? exception = null, bool isRetryable = false)
        => Result<string>.Failure(LauncherError.Error(code, message, exception, isRetryable));
}