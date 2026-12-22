using AvenClient.Core.Configuration;
using AvenClient.Core.Directory;
using AvenClient.Core.Common;
using AvenClient.Core.Instances;
using AvenClient.Infrastructure.Directory;
using SD = System.IO.Directory;

namespace AvenClient.Infrastructure.Storage;

public sealed class DirectoryService : IDirectoryService
{
    private readonly IPathProvider _pathProvider;

    public DirectoryService(IPathProvider pathProvider)
    {
        _pathProvider = pathProvider;
    }

    public void EnsureDirectory(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        if (!SD.Exists(path)) SD.CreateDirectory(path);
    }

    public bool DirectoryExists(string path) => !string.IsNullOrEmpty(path) && SD.Exists(path);
    public bool FileExists(string path) => !string.IsNullOrEmpty(path) && File.Exists(path);

    public Result EnsureInstanceDirectories(IInstance instance)
    {
        try
        {
            EnsureDirectory(instance.BasePath);
            EnsureDirectory(instance.ModsPath);
            EnsureDirectory(instance.SavesPath);
            EnsureDirectory(instance.ConfigPath);
            EnsureDirectory(instance.LogsPath);

            if (instance is IInstanceWithExtendedPaths ext)
            {
                EnsureDirectory(ext.ResourcepacksPath);
                EnsureDirectory(ext.ScreenshotsPath);
            }

            EnsureDirectory(_pathProvider.ManagedModsAvenDirectory(instance.Id));
            EnsureDirectory(_pathProvider.ManagedModsUserDirectory(instance.Id));
            EnsureDirectory(_pathProvider.InstanceNativesDirectory(instance.Id));
            return Result.Success();
        }
        catch (Exception ex)
        {
            return Result.Failure(LauncherError.Error("directory_ensure_failed", $"Failed to ensure instance directories for {instance.Id}.", ex));
        }
    }
}
