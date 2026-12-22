using System.IO;
using SD = System.IO.Directory;
using AvenClient.Core.Common;
using AvenClient.Core.Configuration;
using AvenClient.Core.Directory;
using AvenClient.Core.Instances;

namespace AvenClient.Infrastructure.Directory;

public sealed class PathProvider : IPathProvider
{
    private readonly string _dataRoot;

    public PathProvider(string? dataRoot = null)
    {
        // Use %APPDATA% (Roaming) as required by spec, not %LOCALAPPDATA%
        _dataRoot = dataRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "AvenClient");
    }

    public string DataRoot => _dataRoot;

    public string ConfigDirectory => Path.Combine(_dataRoot, "config");
    public string LauncherConfigPath => Path.Combine(ConfigDirectory, "launcher.json");
    public string LaunchOptionsPath => Path.Combine(ConfigDirectory, "launch-options.json");

    public string InstancesDirectory => Path.Combine(_dataRoot, "instances");
    public string InstanceDirectory(string instanceId) => Path.Combine(InstancesDirectory, instanceId);
    public string InstanceModsDirectory(string instanceId) => Path.Combine(InstanceDirectory(instanceId), "mods");
    public string InstanceSavesDirectory(string instanceId) => Path.Combine(InstanceDirectory(instanceId), "saves");
    public string InstanceConfigDirectory(string instanceId) => Path.Combine(InstanceDirectory(instanceId), "config");
    public string InstanceLogsDirectory(string instanceId) => Path.Combine(InstanceDirectory(instanceId), "logs");
    public string InstanceResourcepacksDirectory(string instanceId) => Path.Combine(InstanceDirectory(instanceId), "resourcepacks");
    public string InstanceScreenshotsDirectory(string instanceId) => Path.Combine(InstanceDirectory(instanceId), "screenshots");
    public string InstanceNativesDirectory(string instanceId) => Path.Combine(InstanceDirectory(instanceId), "natives");

    public string ManagedModsAvenDirectory(string instanceId) => Path.Combine(InstanceDirectory(instanceId), "managed-mods", "aven");
    public string ManagedModsUserDirectory(string instanceId) => Path.Combine(InstanceDirectory(instanceId), "managed-mods", "user");

    public string JavaDirectory => Path.Combine(_dataRoot, "java");
    public string TemurinDirectory => Path.Combine(JavaDirectory, "temurin-21");

    public string LibrariesDirectory => Path.Combine(_dataRoot, "libraries");
    public string AssetsDirectory => Path.Combine(_dataRoot, "assets");
    public string VersionsDirectory => Path.Combine(_dataRoot, "versions");
    public string DownloadsDirectory => Path.Combine(_dataRoot, "downloads");
    public string LogsDirectory => Path.Combine(_dataRoot, "logs");
    public string LauncherLogPath => Path.Combine(LogsDirectory, "launcher.log");

    public string FabricDirectory => Path.Combine(_dataRoot, "fabric");
    public string FabricInstallersDirectory => Path.Combine(_dataRoot, "fabric-installers");

    public Result EnsureAllDirectories()
    {
        try
        {
            EnsureDirectory(_dataRoot);
            EnsureDirectory(ConfigDirectory);
            EnsureDirectory(InstancesDirectory);
            EnsureDirectory(JavaDirectory);
            EnsureDirectory(TemurinDirectory);
            EnsureDirectory(LibrariesDirectory);
            EnsureDirectory(AssetsDirectory);
            EnsureDirectory(VersionsDirectory);
            EnsureDirectory(DownloadsDirectory);
            EnsureDirectory(LogsDirectory);
            EnsureDirectory(FabricDirectory);
            EnsureDirectory(FabricInstallersDirectory);
            return Result.Success();
        }
        catch (Exception ex)
        {
            return Result.Failure(LauncherError.Error("path_provider_dirs_failed", "Failed to create required directories.", ex));
        }
    }

    public Result EnsureInstanceDirectories(IInstance instance)
    {
        try
        {
            EnsureDirectory(instance.BasePath);
            EnsureDirectory(instance.ModsPath);
            EnsureDirectory(instance.SavesPath);
            EnsureDirectory(instance.ConfigPath);
            EnsureDirectory(instance.LogsPath);
            EnsureDirectory(instance is IInstanceWithExtendedPaths ext
                ? ext.ResourcepacksPath
                : InstanceResourcepacksDirectory(instance.Id));
            EnsureDirectory(instance is IInstanceWithExtendedPaths ext2
                ? ext2.ScreenshotsPath
                : InstanceScreenshotsDirectory(instance.Id));
            EnsureDirectory(ManagedModsAvenDirectory(instance.Id));
            EnsureDirectory(ManagedModsUserDirectory(instance.Id));
            EnsureDirectory(InstanceNativesDirectory(instance.Id));
            return Result.Success();
        }
        catch (Exception ex)
        {
            return Result.Failure(LauncherError.Error("path_provider_instance_dirs_failed", $"Failed to create instance directories for {instance.Id}.", ex));
        }
    }

    private static void EnsureDirectory(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        if (!SD.Exists(path)) SD.CreateDirectory(path);
    }
}

public interface IInstanceWithExtendedPaths : IInstance
{
    string ResourcepacksPath { get; }
    string ScreenshotsPath { get; }
}
