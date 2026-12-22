using AvenClient.Core.Common;
using AvenClient.Core.Configuration;
using AvenClient.Core.Instances;

namespace AvenClient.Core.Launch;

public interface ILaunchService
{
    Task<Result<int>> LaunchMinecraftAsync(IInstance instance, JavaInfo java, LaunchSettings settings, CancellationToken cancellationToken = default);
    Result<bool> CanLaunch(IInstance instance, JavaInfo java, LaunchSettings settings, out string? error);
}
