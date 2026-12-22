namespace AvenClient.Core.Directory;

public static class DirectoryPaths
{
    public const string InstanceMainId = "Main";
    public const string InstanceMainName = "Main";

    public static string InstanceBasePath(string dataRoot, string instanceId) =>
        System.IO.Path.Combine(dataRoot, "instances", instanceId);

    public static string InstanceModsPath(string basePath) => System.IO.Path.Combine(basePath, "mods");
    public static string InstanceSavesPath(string basePath) => System.IO.Path.Combine(basePath, "saves");
    public static string InstanceConfigPath(string basePath) => System.IO.Path.Combine(basePath, "config");
    public static string InstanceLogsPath(string basePath) => System.IO.Path.Combine(basePath, "logs");
    public static string InstanceNativesPath(string basePath) => System.IO.Path.Combine(basePath, "natives");
    public static string ManagedModsAvenPath(string basePath) => System.IO.Path.Combine(basePath, "managed-mods", "aven");
    public static string ManagedModsUserPath(string basePath) => System.IO.Path.Combine(basePath, "managed-mods", "user");
    public static string LibrariesPath(string dataRoot) => System.IO.Path.Combine(dataRoot, "libraries");
    public static string AssetsPath(string dataRoot) => System.IO.Path.Combine(dataRoot, "assets");
    public static string JavaPath(string dataRoot) => System.IO.Path.Combine(dataRoot, "java");
    public static string DownloadsPath(string dataRoot) => System.IO.Path.Combine(dataRoot, "downloads");
    public static string LogsPath(string dataRoot) => System.IO.Path.Combine(dataRoot, "logs");
}
