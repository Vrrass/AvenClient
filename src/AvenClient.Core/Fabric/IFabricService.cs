using AvenClient.Core.Common;
using AvenClient.Core.Configuration;

namespace AvenClient.Core.Fabric;

public interface IFabricService
{
    Task<Result<string>> GetLatestLoaderVersionAsync(string minecraftVersion, CancellationToken cancellationToken = default);
    Task<Result<string>> GetInstallerUrlAsync(string loaderVersion, CancellationToken cancellationToken = default);
    Task<Result<FabricInfo>> InstallFabricAsync(string minecraftVersion, string? loaderVersion = null, CancellationToken cancellationToken = default);
    Result<bool> IsFabricInstalled(string minecraftVersion, string? loaderVersion = null);
    Result<FabricInfo> GetInstalledFabricInfo(string minecraftVersion);
}
