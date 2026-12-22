using AvenClient.Core.Instances;
using AvenClient.Core.Configuration;
using AvenClient.Core.Directory;
using AvenClient.Core.Common;
using AvenClient.Infrastructure.Directory;

namespace AvenClient.Infrastructure.Instances;

public class Instance : IInstance, IInstanceWithExtendedPaths
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string MinecraftVersion { get; init; } = string.Empty;
    public string? FabricVersion { get; init; }
    public string BasePath { get; init; } = string.Empty;
    public string ModsPath { get; init; } = string.Empty;
    public string SavesPath { get; init; } = string.Empty;
    public string ConfigPath { get; init; } = string.Empty;
    public string LogsPath { get; init; } = string.Empty;
    public string ResourcepacksPath { get; init; } = string.Empty;
    public string ScreenshotsPath { get; init; } = string.Empty;
}

public class InstanceManager : IInstanceRegistry, IInstanceManager
{
    private readonly IConfigurationService _configService;
    private readonly IDirectoryService _directoryService;
    private readonly IPathProvider _pathProvider;

    public InstanceManager(IConfigurationService configService, IDirectoryService directoryService, IPathProvider pathProvider)
    {
        _configService = configService;
        _directoryService = directoryService;
        _pathProvider = pathProvider;
    }

    public Result<IInstance> GetInstance(string id)
    {
        var configResult = _configService.Load();
        if (!configResult.IsSuccess)
            return Result<IInstance>.Failure(configResult.Error!);

        var instance = configResult.Value!.Instances.FirstOrDefault(i => i.Id == id);
        if (instance == null)
            return Result<IInstance>.Failure(LauncherError.Error("instance_not_found", $"Instance '{id}' not found."));

        return Result<IInstance>.Success(Map(instance));
    }

    public IReadOnlyList<IInstance> GetAllInstances()
    {
        var configResult = _configService.Load();
        if (!configResult.IsSuccess) return Array.Empty<IInstance>();
        return configResult.Value!.Instances.Select(Map).ToList();
    }

    public Result AddInstance(IInstance instance)
    {
        var configResult = _configService.Load();
        if (!configResult.IsSuccess)
            return Result.Failure(configResult.Error!);

        var config = configResult.Value!;
        if (config.Instances.Any(i => i.Id == instance.Id))
            return Result.Failure(LauncherError.Error("instance_exists", $"Instance '{instance.Id}' already exists."));

        config.Instances.Add(new InstanceConfig
        {
            Id = instance.Id,
            Name = instance.Name,
            MinecraftVersion = instance.MinecraftVersion,
            FabricVersion = instance.FabricVersion,
            BasePath = instance.BasePath,
            ModsPath = instance.ModsPath,
            SavesPath = instance.SavesPath,
            ConfigPath = instance.ConfigPath,
            LogsPath = instance.LogsPath
        });

        return _configService.Save(config);
    }

    public Result RemoveInstance(string id)
    {
        var configResult = _configService.Load();
        if (!configResult.IsSuccess)
            return Result.Failure(configResult.Error!);

        var config = configResult.Value!;
        var removed = config.Instances.RemoveAll(i => i.Id == id) > 0;
        if (!removed)
            return Result.Failure(LauncherError.Error("instance_not_found", $"Instance '{id}' not found."));

        return _configService.Save(config);
    }

    public Result EnsureInstanceDirectories(IInstance instance)
    {
        return _directoryService.EnsureInstanceDirectories(instance);
    }

    public Result<IInstance> CreateOrGetMainInstance(string dataRoot)
    {
        var existing = GetMainInstance();
        if (existing.IsSuccess)
            return existing;

        // Ensure DataRoot is persisted in config before adding the instance
        var configResult = _configService.Load();
        if (configResult.IsSuccess)
        {
            var config = configResult.Value;
            if (string.IsNullOrWhiteSpace(config.DataRoot))
            {
                config.DataRoot = dataRoot;
                _configService.Save(config);
            }
        }

        var basePath = _pathProvider.InstanceDirectory(DirectoryPaths.InstanceMainId);
        var instance = new Instance
        {
            Id = DirectoryPaths.InstanceMainId,
            Name = DirectoryPaths.InstanceMainName,
            MinecraftVersion = "1.21.11",
            BasePath = basePath,
            ModsPath = _pathProvider.InstanceModsDirectory(DirectoryPaths.InstanceMainId),
            SavesPath = _pathProvider.InstanceSavesDirectory(DirectoryPaths.InstanceMainId),
            ConfigPath = _pathProvider.InstanceConfigDirectory(DirectoryPaths.InstanceMainId),
            LogsPath = _pathProvider.InstanceLogsDirectory(DirectoryPaths.InstanceMainId),
            ResourcepacksPath = _pathProvider.InstanceResourcepacksDirectory(DirectoryPaths.InstanceMainId),
            ScreenshotsPath = _pathProvider.InstanceScreenshotsDirectory(DirectoryPaths.InstanceMainId)
        };

        var addResult = AddInstance(instance);
        if (!addResult.IsSuccess)
            return Result<IInstance>.Failure(addResult.Error!);

        var ensureResult = EnsureInstanceDirectories(instance);
        if (!ensureResult.IsSuccess)
            return Result<IInstance>.Failure(ensureResult.Error!);

        return Result<IInstance>.Success(instance);
    }

    public Result<IInstance> GetMainInstance()
    {
        var configResult = _configService.Load();
        if (!configResult.IsSuccess)
            return Result<IInstance>.Failure(configResult.Error!);

        var instance = configResult.Value!.Instances.FirstOrDefault(i => i.Id == DirectoryPaths.InstanceMainId)
            ?? configResult.Value.Instances.FirstOrDefault();

        if (instance == null)
            return Result<IInstance>.Failure(LauncherError.Error("no_instances", "No instances configured."));

        return Result<IInstance>.Success(Map(instance));
    }

    private static Instance Map(InstanceConfig c) => new Instance
    {
        Id = c.Id,
        Name = c.Name,
        MinecraftVersion = c.MinecraftVersion,
        FabricVersion = c.FabricVersion,
        BasePath = c.BasePath,
        ModsPath = c.ModsPath,
        SavesPath = c.SavesPath,
        ConfigPath = c.ConfigPath,
        LogsPath = c.LogsPath,
        ResourcepacksPath = c.BasePath != null ? System.IO.Path.Combine(c.BasePath, "resourcepacks") : string.Empty,
        ScreenshotsPath = c.BasePath != null ? System.IO.Path.Combine(c.BasePath, "screenshots") : string.Empty,
    };
}
