using AvenClient.Core.Common;

namespace AvenClient.Core.Instances;

public interface IInstance
{
    string Id { get; }
    string Name { get; }
    string MinecraftVersion { get; }
    string? FabricVersion { get; }
    string BasePath { get; }
    string ModsPath { get; }
    string SavesPath { get; }
    string ConfigPath { get; }
    string LogsPath { get; }
}

public interface IInstanceRegistry
{
    IReadOnlyList<IInstance> GetAllInstances();
    Result<IInstance> GetInstance(string id);
    Result<IInstance> GetMainInstance();
    Result AddInstance(IInstance instance);
    Result RemoveInstance(string id);
}

public interface IInstanceManager
{
    Result EnsureInstanceDirectories(IInstance instance);
    Result<IInstance> CreateOrGetMainInstance(string dataRoot);
    Result<IInstance> GetMainInstance();
}
