using AvenClient.Core.Common;
using AvenClient.Core.Instances;

namespace AvenClient.Core.Directory;

public interface IPathProvider
{
    string DataRoot { get; }
    string ConfigDirectory { get; }
    string LauncherConfigPath { get; }
    string LaunchOptionsPath { get; }
    string InstancesDirectory { get; }
    string InstanceDirectory(string instanceId);
    string InstanceModsDirectory(string instanceId);
    string InstanceSavesDirectory(string instanceId);
    string InstanceConfigDirectory(string instanceId);
    string InstanceLogsDirectory(string instanceId);
    string InstanceResourcepacksDirectory(string instanceId);
    string InstanceScreenshotsDirectory(string instanceId);
    string InstanceNativesDirectory(string instanceId);
    string ManagedModsAvenDirectory(string instanceId);
    string ManagedModsUserDirectory(string instanceId);
    string JavaDirectory { get; }
    string TemurinDirectory { get; }
    string LibrariesDirectory { get; }
    string AssetsDirectory { get; }
    string VersionsDirectory { get; }
    string DownloadsDirectory { get; }
    string LogsDirectory { get; }
    string LauncherLogPath { get; }
    string FabricDirectory { get; }
    string FabricInstallersDirectory { get; }

    Result EnsureAllDirectories();
    Result EnsureInstanceDirectories(IInstance instance);
}
