namespace AvenClient.Core.Configuration;

public sealed class LaunchSettings
{
    public int MaxMemoryMB { get; set; } = 4096;
    public string AdditionalJvmArguments { get; set; } = string.Empty;
    public string DefaultUsername { get; set; } = "AvenPlayer";
    public bool UseOfflineAccount { get; set; } = true;

    public bool IsValid(out string? error)
    {
        if (MaxMemoryMB < 512 || MaxMemoryMB > 32768)
        {
            error = $"MaxMemoryMB must be between 512 and 32768, got {MaxMemoryMB}.";
            return false;
        }
        error = null;
        return true;
    }
}

public sealed class JavaInfo
{
    public string? InstallPath { get; init; }
    public string? JavaExecutable { get; init; }
    public Version? Version { get; init; }
    public bool IsJava21 => Version?.Major == 21;
    public bool IsValid => !string.IsNullOrEmpty(JavaExecutable) && IsJava21 && System.IO.File.Exists(JavaExecutable);
}

public sealed class FabricInfo
{
    public string? Version { get; init; }
    public string? InstallerPath { get; init; }
    public bool IsInstalled { get; init; }
    public string? InstallationPath { get; init; }
}

public sealed class ModInfo
{
    public string Id { get; init; } = string.Empty;
    public string? Version { get; init; }
    public string? FileName { get; init; }
    public string? LocalPath { get; set; }
    public string? DownloadUrl { get; init; }
    public string? Source { get; init; }
    public long? Size { get; init; }
    public string? Sha1 { get; init; }
    public string? Sha512 { get; init; }
    public string? Sha256 { get; init; }
    public string? Repo { get; init; }
    public string? Tag { get; init; }
    public string? AssetName { get; init; }
    public string? InstallName { get; init; }
    public bool IsAvenOwned { get; init; }
    public List<string> Dependencies { get; init; } = new();
    public bool IsInstalled => !string.IsNullOrEmpty(LocalPath) && System.IO.File.Exists(LocalPath);
}

public sealed class RequiredModConfig
{
    public string ProjectId { get; set; } = string.Empty;
    public string? Version { get; set; }
    public bool IsEnabled { get; set; } = true;
    public string Source { get; set; } = "modrinth";
    public string? Repo { get; set; }
    public string? Tag { get; set; }
    public string? AssetName { get; set; }
    public string? InstallName { get; set; }
    public string? ModId { get; set; }
}

public sealed class InstanceConfig
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string MinecraftVersion { get; set; } = string.Empty;
    public string? FabricVersion { get; set; }
    public string BasePath { get; set; } = string.Empty;
    public string ModsPath { get; set; } = string.Empty;
    public string SavesPath { get; set; } = string.Empty;
    public string ConfigPath { get; set; } = string.Empty;
    public string LogsPath { get; set; } = string.Empty;
}

public sealed class LauncherConfig
{
    public string DataRoot { get; set; } = string.Empty;
    public JavaInfo? Java { get; set; }
    public LaunchSettings LaunchSettings { get; set; } = new();
    public List<InstanceConfig> Instances { get; set; } = new();
    public List<RequiredModConfig> RequiredMods { get; set; } = new();
}
