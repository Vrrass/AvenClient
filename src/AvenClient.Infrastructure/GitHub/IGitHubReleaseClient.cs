using AvenClient.Core.Common;

namespace AvenClient.Infrastructure.GitHub;

public interface IGitHubReleaseClient
{
    Task<Result<GitHubRelease>> GetLatestReleaseAsync(string repo, CancellationToken cancellationToken = default);

    Task<Result<GitHubRelease>> GetReleaseAsync(string repo, string? tag, CancellationToken cancellationToken = default);
}