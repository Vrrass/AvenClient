using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AvenClient.Core.Configuration;
using AvenClient.Core.Directory;
using AvenClient.Core.Downloads;
using AvenClient.Core.Fabric;
using AvenClient.Core.Instances;
using AvenClient.Core.Java;
using AvenClient.Core.Launch;
using AvenClient.Core.Logging;
using AvenClient.Core.Minecraft;
using AvenClient.Core.Mods;
using AvenClient.Infrastructure.Configuration;
using AvenClient.Infrastructure.Directory;
using AvenClient.Infrastructure.Fabric;
using AvenClient.Infrastructure.GitHub;
using AvenClient.Infrastructure.Http;
using AvenClient.Infrastructure.Instances;
using AvenClient.Infrastructure.Java;
using AvenClient.Infrastructure.Launch;
using AvenClient.Infrastructure.Logging;
using AvenClient.Infrastructure.Minecraft;
using AvenClient.Infrastructure.Mods;
using AvenClient.Infrastructure.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace AvenClient.Console;

internal static class Program
{
    private const string LogViewerArgument = "--log-viewer";
    private static IServiceProvider? _services;
    private static ILogBroker? _logBroker;
    private static IConfigurationService? _configService;
    private static IInstanceManager? _instanceManager;
    private static IJavaService? _javaService;
    private static IFabricService? _fabricService;
    private static IMinecraftVersionService? _minecraftService;
    private static ILaunchService? _launchService;
    private static IAvenModService? _avenModService;
    private static IFileRepairService? _repairService;
    private static IDirectoryService? _directoryService;
    private static IPathProvider? _pathProvider;

    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == LogViewerArgument)
            return RunLogViewer();

        return RunLauncher(args);
    }

    private static int RunLauncher(string[] args)
    {
        ApplyWindowBranding("icon.ico");

        // Use %APPDATA% (Roaming) as required by spec
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var dataRoot = Path.Combine(appData, "AvenClient");

        _pathProvider = new PathProvider(dataRoot);
        var pathResult = _pathProvider.EnsureAllDirectories();
        if (!pathResult.IsSuccess)
        {
            System.Console.WriteLine($"Critical error: {pathResult.Error?.Message}");
            return 1;
        }

        var configPath = _pathProvider.LauncherConfigPath;
        var logFilePath = _pathProvider.LauncherLogPath;

        // Build DI container
        var services = new ServiceCollection();
        services.AddSingleton<IPathProvider>(_pathProvider);
        services.AddSingleton<ILogBroker>(sp => new FileLogger(10000, logFilePath));
        services.AddSingleton<IConfigurationService>(sp => new JsonConfigurationService(configPath));
        services.AddSingleton<IDirectoryService>(sp => new DirectoryService(_pathProvider));
        services.AddSingleton<IDownloadService, HttpDownloadService>();
        services.AddSingleton<IFileIntegrityService, FileIntegrityService>();
services.AddSingleton<IFileRepairService>(sp =>
{
    var integrity = sp.GetRequiredService<IFileIntegrityService>();
    var download = sp.GetRequiredService<IDownloadService>();
    var log = sp.GetRequiredService<ILogBroker>();
    return new FileRepairService(integrity, download, log);
});
        services.AddSingleton<IMinecraftVersionService, MinecraftVersionService>();
services.AddSingleton<IJavaService, JavaService>(sp =>
{
    var download = sp.GetRequiredService<IDownloadService>();
    var config = sp.GetRequiredService<IConfigurationService>();
    var paths = sp.GetRequiredService<IPathProvider>();
    var log = sp.GetRequiredService<ILogBroker>();
    return new JavaService(download, config, paths, log);
});
services.AddSingleton<IFabricService, FabricService>(sp =>
{
    var download = sp.GetRequiredService<IDownloadService>();
    var integrity = sp.GetRequiredService<IFileIntegrityService>();
    var repair = sp.GetRequiredService<IFileRepairService>();
    var config = sp.GetRequiredService<IConfigurationService>();
    var paths = sp.GetRequiredService<IPathProvider>();
    var log = sp.GetRequiredService<ILogBroker>();
    return new FabricService(download, integrity, repair, config, paths, log);
});
services.AddSingleton<IGitHubReleaseClient>(sp =>
        {
            var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("AvenClient/1.0");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            return new GitHubReleaseClient(http, sp.GetRequiredService<ILogBroker>());
        });

        services.AddSingleton<IAvenModService, AvenModService>(sp =>
        {
            var download = sp.GetRequiredService<IDownloadService>();
            var integrity = sp.GetRequiredService<IFileIntegrityService>();
            var repair = sp.GetRequiredService<IFileRepairService>();
            var log = sp.GetRequiredService<ILogBroker>();
            var github = sp.GetRequiredService<IGitHubReleaseClient>();
            return new AvenModService(download, integrity, repair, log, github);
        });
        services.AddSingleton<IUserModService, UserModService>();
        services.AddSingleton<IModSyncService, ModSyncService>();
        services.AddSingleton<ILaunchService, LaunchService>(sp =>
        {
            var mc = sp.GetRequiredService<IMinecraftVersionService>();
            var integrity = sp.GetRequiredService<IFileIntegrityService>();
            var repair = sp.GetRequiredService<IFileRepairService>();
            var download = sp.GetRequiredService<IDownloadService>();
            var log = sp.GetRequiredService<ILogBroker>();
            var paths = sp.GetRequiredService<IPathProvider>();
            return new LaunchService(mc, integrity, repair, download, log, paths);
        });
        services.AddSingleton<IInstanceManager, InstanceManager>(sp =>
        {
            var config = sp.GetRequiredService<IConfigurationService>();
            var directory = sp.GetRequiredService<IDirectoryService>();
            var paths = sp.GetRequiredService<IPathProvider>();
            return new InstanceManager(config, directory, paths);
        });

        _services = services.BuildServiceProvider();
        _logBroker = _services.GetRequiredService<ILogBroker>();
        _configService = _services.GetRequiredService<IConfigurationService>();
        _instanceManager = _services.GetRequiredService<IInstanceManager>();
        _javaService = _services.GetRequiredService<IJavaService>();
        _fabricService = _services.GetRequiredService<IFabricService>();
        _minecraftService = _services.GetRequiredService<IMinecraftVersionService>();
        _launchService = _services.GetRequiredService<ILaunchService>();
        _avenModService = _services.GetRequiredService<IAvenModService>();
        _repairService = _services.GetRequiredService<IFileRepairService>();
        _directoryService = _services.GetRequiredService<IDirectoryService>();

        // Check for migration from old %LOCALAPPDATA% location (after logger is available)
        MigrateFromLocalAppData(dataRoot);

        // Fix config paths if they still point to the old data root
        var configExisted = File.Exists(configPath);
        var configLoadResult = _configService?.Load();
        if (!configExisted && configLoadResult?.IsSuccess == true)
        {
            configLoadResult.Value.DataRoot = dataRoot;
            configLoadResult.Value.RequiredMods.Add(DefaultMods.AvenRpc());
            _configService?.Save(configLoadResult.Value);
            _logBroker.Info("Added default required mod AvenRPC", "Program");
        }

        if (configLoadResult?.IsSuccess == true && !string.Equals(configLoadResult.Value.DataRoot, dataRoot, StringComparison.OrdinalIgnoreCase))
        {
            var config = configLoadResult.Value;
            var oldDataRoot = config.DataRoot;
            config.DataRoot = dataRoot;
            foreach (var inst in config.Instances)
            {
                inst.BasePath = inst.BasePath.Replace(oldDataRoot, dataRoot);
                inst.ModsPath = inst.ModsPath.Replace(oldDataRoot, dataRoot);
                inst.SavesPath = inst.SavesPath.Replace(oldDataRoot, dataRoot);
                inst.ConfigPath = inst.ConfigPath.Replace(oldDataRoot, dataRoot);
                inst.LogsPath = inst.LogsPath.Replace(oldDataRoot, dataRoot);
            }
            _configService.Save(config);
            _logBroker.Info("Fixed config data root and instance paths", "Program");
        }

        _logBroker.Info("Aven Client launcher starting", "Program");
        _logBroker.Info($"Data root: {dataRoot}", "Program");

        try
        {
            // Ensure the Main instance exists
            var ensureResult = _instanceManager.CreateOrGetMainInstance(dataRoot);
            if (!ensureResult.IsSuccess)
            {
                _logBroker.Critical($"Failed to ensure Main instance: {ensureResult.Error?.Message}", "Program");
                System.Console.WriteLine($"Critical error: {ensureResult.Error?.Message}");
                return 1;
            }

            RunMenuLoop();
            return 0;
        }
        catch (Exception ex)
        {
            _logBroker.Critical($"Unhandled exception: {ex.Message}", "Program", exception: ex);
            System.Console.WriteLine($"Critical error: {ex.Message}");
            return 1;
        }
    }

    private static void MigrateFromLocalAppData(string newDataRoot)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var oldDataRoot = Path.Combine(localAppData, "AvenClient");
        var oldConfig = Path.Combine(oldDataRoot, "config.json");
        var configPath = _pathProvider?.LauncherConfigPath;

        if (!Directory.Exists(oldDataRoot)) return;

        _logBroker.Info($"Found existing data at {oldDataRoot}, checking for migration", "Program");

        // If config exists at old location, migrate it
        if (File.Exists(oldConfig))
        {
            try
            {
                var oldJson = File.ReadAllText(oldConfig);
                if (!string.IsNullOrWhiteSpace(oldJson))
                {
                    // Don't overwrite if new config already exists
                    if (!File.Exists(configPath))
                    {
                        // Update paths in the migrated config to use the new data root
                        var migratedJson = FixConfigPaths(oldJson, oldDataRoot, newDataRoot);
                        File.WriteAllText(configPath, migratedJson);
                        _logBroker.Info($"Migrated config from {oldConfig} to {configPath} with updated paths", "Program");
                    }
                    else
                    {
                        // New config exists but might have old paths - fix them
                        var configResult = _configService?.Load();
                        if (configResult?.IsSuccess == true && !string.Equals(configResult.Value.DataRoot, newDataRoot, StringComparison.OrdinalIgnoreCase))
                        {
                            var currentJson = File.ReadAllText(configPath);
                            var fixedJson = FixConfigPaths(currentJson, configResult.Value.DataRoot, newDataRoot);
                            File.WriteAllText(configPath, fixedJson);
                            _logBroker.Info($"Fixed config paths at {configPath} to use new data root", "Program");
                        }
                        else
                        {
                            _logBroker.Info($"New config already exists at {configPath}, not overwriting old config", "Program");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logBroker.Warning($"Failed to migrate config from {oldConfig}: {ex.Message}", "Program");
            }
        }

        // Migrate instance data if it exists
        var oldInstanceDir = Path.Combine(oldDataRoot, "instances", "Main");
        var newInstanceDir = Path.Combine(newDataRoot, "instances", "Main");
        if (Directory.Exists(oldInstanceDir) && !Directory.Exists(newInstanceDir))
        {
            try
            {
                Directory.CreateDirectory(newInstanceDir);
                foreach (var dir in Directory.GetDirectories(oldInstanceDir))
                {
                    var dirName = Path.GetFileName(dir);
                    var targetDir = Path.Combine(newInstanceDir, dirName);
                    if (!Directory.Exists(targetDir))
                    {
                        // Move directory contents
                        Directory.Move(dir, targetDir);
                        _logBroker.Info($"Migrated {dirName} from old location", "Program");
                    }
                }
            }
            catch (Exception ex)
            {
                _logBroker.Warning($"Failed to migrate instance data: {ex.Message}", "Program");
            }
        }
    }

    private static string FixConfigPaths(string json, string oldDataRoot, string newDataRoot)
    {
        try
        {
            var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            // Replace DataRoot
            var result = json.Replace($"\"{oldDataRoot}\"", $"\"{newDataRoot}\"");

            // Replace instance paths that start with old data root
            result = result.Replace(oldDataRoot, newDataRoot);

            return result;
        }
        catch
        {
            return json;
        }
    }

    private static void RunMenuLoop()
    {
        while (true)
        {
            RenderMenu();

            System.Console.Write("Select option: ");
            var input = System.Console.ReadLine()?.Trim();

            if (string.IsNullOrEmpty(input))
                continue;

            switch (input)
            {
                case "1":
                    LaunchMinecraftOption();
                    break;
                case "2":
                    DownloadRepairOption();
                    break;
                case "3":
                    InstallFabricOption();
                    break;
                case "4":
                    CheckJavaOption();
                    break;
                case "5":
                    LaunchOptionsMenu();
                    break;
                case "6":
                    OpenLogViewer();
                    break;
                case "0":
                    _logBroker.Info("User selected Exit", "Program");
                    return;
                default:
                    System.Console.WriteLine("Invalid option. Please try again.");
                    break;
            }

            System.Console.WriteLine();
            System.Console.Write("Press any key to return to menu...");
            System.Console.ReadKey(true);
        }
    }

    private static void RenderMenu()
    {
        try { System.Console.Clear(); } catch { }
        System.Console.WriteLine("========================================");
        System.Console.WriteLine("             AVEN CLIENT");
        System.Console.WriteLine("========================================");
        System.Console.WriteLine();
        System.Console.WriteLine(" [1] Launch Minecraft");
        System.Console.WriteLine(" [2] Download / Repair Files");
        System.Console.WriteLine(" [3] Install / Update Fabric");
        System.Console.WriteLine(" [4] Check Java");
        System.Console.WriteLine(" [5] Launch Options");
        System.Console.WriteLine(" [6] View Logs");
        System.Console.WriteLine();
        System.Console.WriteLine(" [0] Exit");
        System.Console.WriteLine();
        System.Console.WriteLine("========================================");

        var status = GetLauncherStatus();
        System.Console.WriteLine($" Status: {status.Status}");
        System.Console.WriteLine($" Instance: {status.Instance}");
        System.Console.WriteLine($" Minecraft: {status.MinecraftVersion}");
        System.Console.WriteLine($" Fabric: {status.FabricVersion}");
        System.Console.WriteLine($" Java: {status.JavaVersion}");
        System.Console.WriteLine("========================================");
    }

    private static LauncherStatus GetLauncherStatus()
    {
        var result = new LauncherStatus
        {
            Status = "Ready",
            Instance = "Main",
            MinecraftVersion = "1.21.11",
            FabricVersion = "Not installed",
            JavaVersion = "Not detected"
        };

        try
        {
            var javaResult = _javaService?.DetectJava();
            if (javaResult?.IsSuccess == true && javaResult.Value.IsValid)
                result.JavaVersion = $"Java {javaResult.Value.Version?.Major}.{javaResult.Value.Version?.Minor} ({Path.GetFileName(javaResult.Value.JavaExecutable)})";
            else
            {
                var savedResult = _javaService?.GetSavedJava();
                if (savedResult?.IsSuccess == true && savedResult.Value.IsValid)
                    result.JavaVersion = $"Java {savedResult.Value.Version?.Major}.{savedResult.Value.Version?.Minor} (saved)";
            }

            var configResult = _configService?.Load();
            if (configResult?.IsSuccess == true)
            {
                var mainInstance = configResult.Value.Instances.FirstOrDefault(i => i.Id == "Main");
                if (mainInstance != null && !string.IsNullOrEmpty(mainInstance.FabricVersion))
                    result.FabricVersion = mainInstance.FabricVersion;

                var fabricInfoResult = _fabricService?.GetInstalledFabricInfo("1.21.11");
                if (fabricInfoResult?.IsSuccess == true)
                    result.FabricVersion = fabricInfoResult.Value.Version ?? "Installed";
            }
        }
        catch
        {
            // Status is best-effort
        }

        return result;
    }

    private sealed class LauncherStatus
    {
        public string Status { get; set; } = "Ready";
        public string Instance { get; set; } = "Main";
        public string MinecraftVersion { get; set; } = "1.21.11";
        public string FabricVersion { get; set; } = "Not installed";
        public string JavaVersion { get; set; } = "Not detected";
    }

    private static void LaunchMinecraftOption()
    {
        _logBroker.Info("User selected: Launch Minecraft", "Menu");

        var instanceResult = _instanceManager?.GetMainInstance();
        if (instanceResult == null || !instanceResult.IsSuccess)
        {
            System.Console.WriteLine("ERROR: Could not get Main instance.");
            _logBroker.Error("Could not get Main instance", "Menu");
            return;
        }
        var instance = instanceResult.Value;

        var minecraftVersion = instance.MinecraftVersion;
        System.Console.WriteLine($"=== Minecraft Launch Workflow: {minecraftVersion} ===");

        // Step 1-3: Check Java 21, install if necessary, verify execution
        System.Console.WriteLine("[1/12] Checking Java 21...");
        var javaResult = _javaService?.DetectJava();
        if (javaResult == null || !javaResult.IsSuccess || !javaResult.Value.IsValid)
        {
            System.Console.WriteLine("Java 21 not found. Installing Eclipse Temurin 21 from Adoptium...");
            _logBroker.Info("Java 21 not found, starting installation", "Menu");

            var installResult = _javaService?.InstallJava21();
            if (installResult?.IsSuccess != true)
            {
                System.Console.WriteLine($"ERROR: Failed to install Java 21: {installResult?.Error?.Message}");
                _logBroker.Error($"Java 21 installation failed: {installResult?.Error?.Message}", "Menu");
                return;
            }

            // Re-detect after installation
            javaResult = _javaService?.DetectJava();
            if (javaResult == null || !javaResult.IsSuccess || !javaResult.Value.IsValid)
            {
                System.Console.WriteLine("ERROR: Java 21 installation completed but could not be verified.");
                _logBroker.Error("Java 21 not available for launch after installation", "Menu");
                return;
            }
        }

        var java = javaResult.Value;
        System.Console.WriteLine($"Java 21 verified: {java.JavaExecutable} (v{java.Version})");
        _logBroker.Info($"Java 21 verified: {java.JavaExecutable} v{java.Version}", "Menu");

        // Step 4-6: Check Minecraft files (LaunchMinecraftAsync handles client jar download)
        System.Console.WriteLine("[2/12] Checking Minecraft files...");

        // Step 7-9: Check and install Fabric
        System.Console.WriteLine("[3/12] Checking Fabric installation...");
        var fabricInfoResult = _fabricService?.GetInstalledFabricInfo(minecraftVersion);
        if (fabricInfoResult == null || !fabricInfoResult.IsSuccess)
        {
            System.Console.WriteLine("Fabric not installed. Installing Fabric...");
            _logBroker.Info("Fabric not installed, starting installation", "Menu");

            var installFabricResult = _fabricService?.InstallFabricAsync(minecraftVersion).Result;
            if (installFabricResult == null || !installFabricResult.IsSuccess)
            {
                System.Console.WriteLine($"ERROR: Fabric installation failed: {installFabricResult?.Error?.Message}");
                _logBroker.Error($"Fabric installation failed: {installFabricResult?.Error?.Message}", "Menu");
                return;
            }

            System.Console.WriteLine($"Fabric installed: loader {installFabricResult.Value.Version}");
            _logBroker.Info($"Fabric installed: loader {installFabricResult.Value.Version}", "Menu");
        }
        else
        {
            System.Console.WriteLine($"Fabric already installed: loader {fabricInfoResult.Value.Version}");
            _logBroker.Info($"Fabric already installed: loader {fabricInfoResult.Value.Version}", "Menu");
        }

        // Step 10: Check required mods (from configuration)
        System.Console.WriteLine("[4/12] Checking required mods...");
        var configForMods = _configService?.Load();
        var requiredMods = configForMods?.IsSuccess == true ? configForMods.Value.RequiredMods : new List<RequiredModConfig>();

        if (requiredMods.Count == 0)
        {
            System.Console.WriteLine("  No required mods configured.");
            _logBroker.Info("No required mods configured", "Menu");
        }
        else
        {
            System.Console.WriteLine($"  {requiredMods.Count} required mod(s) configured.");
            _logBroker.Info($"{requiredMods.Count} required mod(s) configured", "Menu");

            var modResult = _avenModService?.EnsureAllRequiredModsAsync(
                requiredMods,
                instance.MinecraftVersion,
                "fabric",
                instance.ModsPath).Result;

            if (modResult == null || !modResult.IsSuccess)
            {
                System.Console.WriteLine($"ERROR: Required mod installation failed: {modResult?.Error?.Message}");
                _logBroker.Error($"Required mod installation failed: {modResult?.Error?.Message}", "Menu");
                System.Console.WriteLine("Launch blocked: required mods could not be installed.");
                return;
            }

            foreach (var mod in modResult.Value)
            {
                System.Console.WriteLine($"  Required mod ready: {mod.FileName} (v{mod.Version})");
                _logBroker.Info($"Required mod ready: {mod.FileName} v{mod.Version}", "Menu");
            }
        }

        // Step 11: Prepare launch configuration
        System.Console.WriteLine("[5/12] Preparing launch configuration...");
        var configResult = _configService?.Load();
        var settings = configResult?.IsSuccess == true ? configResult.Value.LaunchSettings : new LaunchSettings();

        string? launchError = null;
        var canLaunch = _launchService?.CanLaunch(instance, java, settings, out launchError);
        if (canLaunch == null || !canLaunch.IsSuccess)
        {
            System.Console.WriteLine($"ERROR: Cannot launch Minecraft: {launchError}");
            _logBroker.Error(launchError ?? "Launch blocked", "Menu");
            return;
        }

        // Step 12: Launch Minecraft
        System.Console.WriteLine("[6/12] Launching Minecraft...");
        System.Console.WriteLine("Launching Minecraft... (logs will appear in the log viewer if open)");
        _logBroker.Info("Launching Minecraft", "Menu");

        var launchTask = _launchService!.LaunchMinecraftAsync(instance, java, settings);
        var exitCodeResult = launchTask.Result;

        if (exitCodeResult.IsSuccess)
        {
            System.Console.WriteLine($"Minecraft exited with code {exitCodeResult.Value}.");
            _logBroker.Info($"Minecraft exited with code {exitCodeResult.Value}.", "Menu");
        }
        else
        {
            System.Console.WriteLine($"Launch failed: {exitCodeResult.Error?.Message}");
            _logBroker.Error($"Launch failed: {exitCodeResult.Error?.Message}", "Menu");
        }
    }

    private static void DownloadRepairOption()
    {
        _logBroker.Info("User selected: Download / Repair Files", "Menu");

        System.Console.WriteLine("Checking and repairing required files...");
        System.Console.WriteLine("This will verify Minecraft libraries, assets, and configuration files.");
        System.Console.WriteLine("Files that are missing or corrupted will be downloaded and verified.");
        System.Console.WriteLine("User mods and data will not be touched.");

        var configResult = _configService?.Load();
        if (configResult == null || !configResult.IsSuccess)
        {
            System.Console.WriteLine("WARNING: Configuration could not be loaded. It may be corrupted.");
            _logBroker.Warning("Configuration load failed during repair check", "Menu");
        }

        var instanceResult = _instanceManager?.GetMainInstance();
        if (instanceResult?.IsSuccess == true)
        {
            var instance = instanceResult.Value;

            // Ensure instance directories exist
            var ensureResult = _directoryService?.EnsureInstanceDirectories(instance);
            if (ensureResult?.IsSuccess == false)
                System.Console.WriteLine($"WARNING: Failed to ensure instance directories: {ensureResult.Error?.Message}");

            // Perform actual file repair verification
            var repairResult = _repairService?.RepairInstanceAsync(
                instance.Id,
                instance.MinecraftVersion,
                instance.BasePath,
                instance.ModsPath,
                instance.SavesPath).Result;

            if (repairResult?.IsSuccess == true)
            {
                var report = repairResult.Value;
                System.Console.WriteLine();
                System.Console.WriteLine("=== File Repair Report ===");
                System.Console.WriteLine($"Instance: {report.InstanceId}");
                System.Console.WriteLine($"Minecraft Version: {report.MinecraftVersion}");
                System.Console.WriteLine($"Files checked: {report.FilesChecked}");
                System.Console.WriteLine($"Missing files: {report.MissingFiles}");
                System.Console.WriteLine($"Corrupted files: {report.CorruptedFiles}");
                System.Console.WriteLine($"Valid files: {report.ValidFiles}");
                System.Console.WriteLine($"Downloaded files: {report.DownloadedFiles}");
                System.Console.WriteLine($"Repaired files: {report.RepairedFiles}");
                System.Console.WriteLine($"Success: {report.Success}");
                System.Console.WriteLine("==========================");

                if (report.MissingFiles > 0)
                {
                    System.Console.WriteLine();
                    System.Console.WriteLine("Missing files:");
                    foreach (var path in report.MissingFilePaths)
                        System.Console.WriteLine($"  - {path}");
                }

                if (report.Success)
                    System.Console.WriteLine("File repair completed successfully.");
                else
                    System.Console.WriteLine("File repair completed with issues. Some files are missing or corrupted.");
            }
            else
            {
                System.Console.WriteLine($"ERROR: File repair failed: {repairResult?.Error?.Message}");
                _logBroker.Error($"File repair failed: {repairResult?.Error?.Message}", "Menu");
            }
        }

        _logBroker.Info("File repair check completed", "Menu");
    }

    private static void InstallFabricOption()
    {
        _logBroker.Info("User selected: Install / Update Fabric", "Menu");

        System.Console.WriteLine("Installing Fabric for Minecraft 1.21.11...");
        System.Console.WriteLine("This will download and run the official Fabric installer.");

        var installTask = _fabricService?.InstallFabricAsync("1.21.11");
        var result = installTask?.Result;

        if (result == null)
        {
            System.Console.WriteLine("ERROR: Fabric service is not available.");
            _logBroker.Error("Fabric service not available", "Menu");
            return;
        }

        if (result.IsSuccess)
        {
            // Verify the installation
            var verifyResult = _fabricService?.GetInstalledFabricInfo("1.21.11");
            if (verifyResult?.IsSuccess == true)
            {
                System.Console.WriteLine($"Fabric installed successfully (loader {verifyResult.Value.Version}).");
                System.Console.WriteLine($"Installation path: {verifyResult.Value.InstallationPath}");
                _logBroker.Info($"Fabric installed and verified: {verifyResult.Value.Version}", "Menu");
            }
            else
            {
                System.Console.WriteLine($"Fabric installed successfully (loader {result.Value.Version}).");
                System.Console.WriteLine($"WARNING: Post-install verification failed: {verifyResult?.Error?.Message}");
                _logBroker.Info($"Fabric installed: {result.Value.Version}", "Menu");
                _logBroker.Warning($"Post-install verification failed: {verifyResult?.Error?.Message}", "Menu");
            }
        }
        else
        {
            System.Console.WriteLine($"ERROR: Fabric installation failed: {result.Error?.Message}");
            _logBroker.Error($"Fabric installation failed: {result.Error?.Message}", "Menu");
        }
    }

    private static void CheckJavaOption()
    {
        _logBroker.Info("User selected: Check Java", "Menu");

        System.Console.WriteLine("Checking for Java 21...");

        var javaResult = _javaService?.DetectJava();
        if (javaResult == null || !javaResult.IsSuccess)
        {
            System.Console.WriteLine("No compatible Java 21 installation found.");
            System.Console.WriteLine("Installing Eclipse Temurin 21 from Adoptium...");

            var installResult = _javaService?.InstallJava21();
            if (installResult?.IsSuccess == true)
            {
                // Verify the installed Java actually executes
                var verifyResult = _javaService?.DetectJava();
                if (verifyResult?.IsSuccess == true && verifyResult.Value.IsValid)
                {
                    System.Console.WriteLine("Java 21 installed and verified successfully.");
                    System.Console.WriteLine($"Executable: {verifyResult.Value.JavaExecutable}");
                    System.Console.WriteLine($"Version: {verifyResult.Value.Version}");
                    _logBroker.Info($"Java 21 installed and verified: {verifyResult.Value.JavaExecutable} v{verifyResult.Value.Version}", "Java");
                }
                else
                {
                    System.Console.WriteLine("ERROR: Java 21 installed but could not be verified.");
                    _logBroker.Error("Java 21 installed but verification failed", "Java");
                }
            }
            else
            {
                System.Console.WriteLine($"ERROR: Failed to install Java 21: {installResult?.Error?.Message}");
                _logBroker.Error($"Java 21 installation failed: {installResult?.Error?.Message}", "Java");
            }
            return;
        }

        var java = javaResult.Value;
        System.Console.WriteLine($"Java 21 found: {java.JavaExecutable}");
        System.Console.WriteLine($"Version: {java.Version}");
        System.Console.WriteLine($"Install path: {java.InstallPath}");

        var saveResult = _javaService?.SaveJava(java);
        if (saveResult?.IsSuccess == false)
            System.Console.WriteLine($"WARNING: Could not save Java location: {saveResult?.Error?.Message}");

        _logBroker.Info($"Java 21 detected: {java.JavaExecutable}", "Java");
    }

    private static void LaunchOptionsMenu()
    {
        _logBroker.Info("User selected: Launch Options", "Menu");

        var configResult = _configService?.Load();
        var settings = configResult?.IsSuccess == true ? configResult.Value.LaunchSettings : new LaunchSettings();

        while (true)
        {
            System.Console.Clear();
            System.Console.WriteLine("========================================");
            System.Console.WriteLine("          LAUNCH OPTIONS");
            System.Console.WriteLine("========================================");
            System.Console.WriteLine();
            System.Console.WriteLine($" [1] Set allocated RAM: {settings.MaxMemoryMB} MB");
            System.Console.WriteLine($" [2] Additional JVM arguments: {(string.IsNullOrWhiteSpace(settings.AdditionalJvmArguments) ? "(none)" : settings.AdditionalJvmArguments)}");
            System.Console.WriteLine($" [3] Default username: {settings.DefaultUsername}");
            System.Console.WriteLine($" [4] Use offline account: {settings.UseOfflineAccount}");
            System.Console.WriteLine();
            System.Console.WriteLine(" [S] Save settings");
            System.Console.WriteLine(" [B] Back to main menu");
            System.Console.WriteLine();
            System.Console.Write("Select option: ");

            var input = System.Console.ReadLine()?.Trim();

            if (string.IsNullOrEmpty(input)) continue;

            switch (input.ToUpperInvariant())
            {
                case "1":
                    System.Console.Write("Enter RAM in MB (512-32768): ");
                    var ramInput = System.Console.ReadLine()?.Trim();
                    if (int.TryParse(ramInput, out var ram))
                    {
                        var testSettings = new LaunchSettings { MaxMemoryMB = ram };
                        if (testSettings.IsValid(out _))
                            settings.MaxMemoryMB = ram;
                        else
                            System.Console.WriteLine("Invalid RAM value. Must be between 512 and 32768.");
                    }
                    else
                    {
                        System.Console.WriteLine("Invalid number.");
                    }
                    break;
                case "2":
                    System.Console.Write("Enter additional JVM arguments: ");
                    settings.AdditionalJvmArguments = System.Console.ReadLine() ?? string.Empty;
                    break;
                case "3":
                    System.Console.Write("Enter default username: ");
                    var username = System.Console.ReadLine()?.Trim();
                    if (!string.IsNullOrEmpty(username))
                        settings.DefaultUsername = username;
                    break;
                case "4":
                    settings.UseOfflineAccount = !settings.UseOfflineAccount;
                    System.Console.WriteLine($"Use offline account: {settings.UseOfflineAccount}");
                    break;
                case "S":
                    var saveConfigResult = _configService?.Load();
                    if (saveConfigResult?.IsSuccess == true)
                    {
                        saveConfigResult.Value.LaunchSettings = settings;
                        var saveResult = _configService?.Save(saveConfigResult.Value);
                        if (saveResult?.IsSuccess == true)
                            System.Console.WriteLine("Settings saved.");
                        else
                            System.Console.WriteLine($"Failed to save: {saveResult?.Error?.Message}");
                    }
                    break;
                case "B":
                    return;
                default:
                    System.Console.WriteLine("Invalid option.");
                    break;
            }

            if (input.ToUpperInvariant() != "S" && input.ToUpperInvariant() != "B")
            {
                System.Console.Write("Press any key to continue...");
                System.Console.ReadKey(true);
            }
        }
    }

    private static void OpenLogViewer()
    {
        _logBroker.Info("User selected: View Logs", "Menu");

        try
        {
            // Use dotnet to run the same assembly with --log-viewer argument
            // Assembly.GetExecutingAssembly().Location returns the .dll which can't be started directly
            var exePath = Assembly.GetExecutingAssembly().Location;
            var dotnetPath = "dotnet";
            var psi = new ProcessStartInfo
            {
                FileName = dotnetPath,
                Arguments = $"\"{exePath}\" {LogViewerArgument}",
                UseShellExecute = true,
                CreateNoWindow = false
            };
            Process.Start(psi);
            _logBroker.Info("Log viewer process started", "Menu");
        }
        catch (Exception ex)
        {
            System.Console.WriteLine($"ERROR: Could not open log viewer: {ex.Message}");
            _logBroker.Error($"Could not open log viewer: {ex.Message}", "Menu", exception: ex);
        }
    }

    private static int RunLogViewer()
    {
        ApplyWindowBranding("logviewer.ico");

        System.Console.Title = "Aven Client - Log Viewer";
        try { System.Console.Clear(); } catch { }
        System.Console.WriteLine("========================================");
        WriteTrueColor("       AVEN CLIENT - LOG VIEWER", 255, 255, 255);
        System.Console.WriteLine("========================================");
        System.Console.ResetColor();
        System.Console.WriteLine("Connected to launcher log stream.");        System.Console.WriteLine("Close this window to stop viewing logs.");
        System.Console.WriteLine("The launcher and Minecraft will keep running.");
        System.Console.WriteLine("========================================");
        System.Console.WriteLine();

        var client = new LogViewerClient("AvenClientLogPipe");
        if (!client.IsConnected)
        {
            System.Console.WriteLine("Could not connect to the launcher log pipe.");
            System.Console.WriteLine("Make sure the launcher is running.");
            System.Console.WriteLine();
            System.Console.Write("Press any key to exit...");
            System.Console.ReadKey(true);
            return 1;
        }

        System.Console.WriteLine("Log stream connected. Waiting for entries...");
        System.Console.WriteLine("----------------------------------------");

        var cts = new CancellationTokenSource();
        System.Console.CancelKeyPress += (_, _) => cts.Cancel();

        try
        {
            while (!cts.Token.IsCancellationRequested)
            {
                var line = client.ReadLineAsync(cts.Token).Result;
                if (line == null) break;
                System.Console.WriteLine(line);
            }
        }
        catch (OperationCanceledException) { }

        System.Console.WriteLine("----------------------------------------");
        System.Console.WriteLine("Log viewer closed.");
        return 0;
    }

    private static IntPtr? _launcherIconBig;
    private static IntPtr? _launcherIconSmall;
    private static IntPtr? _logViewerIconBig;
    private static IntPtr? _logViewerIconSmall;

    private const uint WM_SETICON = 0x0080;
    private const int ICON_BIG = 1;
    private const int ICON_SMALL = 0;
    private const int GCLP_HICON = -14;
    private const int GCLP_HICONSM = -34;
    private const int LR_LOADFROMFILE = 0x00000010;
    private const int LR_DEFAULTSIZE = 0x00000040;

    private static void ApplyWindowBranding(string iconFileName)
    {
        try
        {
            System.Console.OutputEncoding = Encoding.UTF8;
            System.Console.Title = "Aven Client";
            System.Console.ForegroundColor = System.ConsoleColor.White;
            EnableVirtualTerminalProcessing();

            var exeDir = Path.GetDirectoryName(Assembly.GetEntryAssembly()?.Location) ?? string.Empty;
            var iconPath = Path.Combine(exeDir, iconFileName);

            if (!File.Exists(iconPath))
                return;

            var hWnd = GetConsoleWindow();
            if (hWnd == IntPtr.Zero)
                return;

            // Determine DPI-appropriate icon sizes
            var dpiX = GetDpiForWindow(hWnd);
            var scale = dpiX / 96.0f;
            var smallSize = Math.Max(16, (int)Math.Round(16 * scale));
            var bigSize = Math.Max(32, (int)Math.Round(32 * scale));

            // Load separate handles for small and large icons
            var hIconSmall = LoadImageW(
                IntPtr.Zero, iconPath, 1, smallSize, smallSize, LR_LOADFROMFILE);
            var hIconBig = LoadImageW(
                IntPtr.Zero, iconPath, 1, bigSize, bigSize, LR_LOADFROMFILE);

            if (hIconSmall == IntPtr.Zero && hIconBig == IntPtr.Zero)
                return;

            // If only one size loaded, derive the other from it
            if (hIconSmall == IntPtr.Zero) hIconSmall = hIconBig;
            if (hIconBig == IntPtr.Zero) hIconBig = hIconSmall;

            // Keep handles alive for the window lifetime
            if (string.Equals(iconFileName, "logviewer.ico", StringComparison.OrdinalIgnoreCase))
            {
                _logViewerIconSmall = hIconSmall;
                _logViewerIconBig = hIconBig;
            }
            else
            {
                _launcherIconSmall = hIconSmall;
                _launcherIconBig = hIconBig;
            }

            // Per-window icons with correct resolutions
            SendMessageW(hWnd, WM_SETICON, (IntPtr)ICON_SMALL, hIconSmall);
            SendMessageW(hWnd, WM_SETICON, (IntPtr)ICON_BIG, hIconBig);

            // Window class icons (taskbar / Alt+Tab fallback)
            if (IntPtr.Size == 8)
            {
                SetClassLongPtr(hWnd, GCLP_HICONSM, hIconSmall);
                SetClassLongPtr(hWnd, GCLP_HICON, hIconBig);
            }
            else
            {
                SetClassLongPtr32(hWnd, GCLP_HICONSM, hIconSmall);
                SetClassLongPtr32(hWnd, GCLP_HICON, hIconBig);
            }
        }
        catch
        {
            // Branding is best-effort; never block startup.
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetConsoleWindow();

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr SendMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr SetClassLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetClassLongPtr", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr SetClassLongPtr32(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int GetDeviceCaps(IntPtr hdc, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    private const int LOGPIXELSX = 88;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    private const uint ENABLE_VIRTUAL_TERMINAL_PROCESSING = 0x0004;
    private const int STD_OUTPUT_HANDLE = -11;

    private static void EnableVirtualTerminalProcessing()
    {
        try
        {
            var hOut = GetStdHandle(STD_OUTPUT_HANDLE);
            if (hOut == IntPtr.Zero || hOut == new IntPtr(-1)) return;
            if (!GetConsoleMode(hOut, out var mode)) return;
            mode |= ENABLE_VIRTUAL_TERMINAL_PROCESSING;
            SetConsoleMode(hOut, mode);
        }
        catch
        {
            // Best-effort; ANSI colors degrade gracefully.
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImageW(
        IntPtr hinst,
        string lpszName,
        uint uType,
        int cxDesired,
        int cyDesired,
        uint fuLoad);

    private static void WriteTrueColor(string text, int r, int g, int b)
    {
        System.Console.Write($"\x1b[38;2;{r};{g};{b}m{text}\x1b[0m");
        System.Console.WriteLine();
    }
}
