using AvenClient.Core.Common;
using AvenClient.Core.Configuration;

namespace AvenClient.Core.Mods;

public enum ModSource
{
    Modrinth,
    GitHub,
    Local
}

public interface IAvenModService
{
    Task<Result<ModInfo>> GetRequiredModInfoAsync(string projectId, string minecraftVersion, string modLoader, CancellationToken cancellationToken = default);
    Task<Result<bool>> IsModInstalledAsync(string instanceModsPath, string fileName, CancellationToken cancellationToken = default);
    Task<Result<ModInfo>> EnsureModInstalledAsync(RequiredModConfig modConfig, string minecraftVersion, string modLoader, string instanceModsPath, CancellationToken cancellationToken = default);
    Task<Result<List<ModInfo>>> EnsureAllRequiredModsAsync(List<RequiredModConfig> requiredMods, string minecraftVersion, string modLoader, string instanceModsPath, CancellationToken cancellationToken = default);
}

public interface IUserModService
{
    Result<List<ModInfo>> ListUserMods(string modsPath);
    Result CopyUserModToInstance(string sourcePath, string instanceModsPath);
}

public interface IModSyncService
{
    Result SynchronizeAvenMods(List<ModInfo> avenMods, string instanceModsPath);
}
