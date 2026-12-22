using AvenClient.Core.Common;

namespace AvenClient.Core.Configuration;

public interface IConfigurationService
{
    Result<LauncherConfig> Load();
    Result Save(LauncherConfig config);
    Result<bool> Validate(LauncherConfig config, out string? error);
    Result<LauncherConfig> RepairCorrupted(string rawJson, out List<string> issues);
}
