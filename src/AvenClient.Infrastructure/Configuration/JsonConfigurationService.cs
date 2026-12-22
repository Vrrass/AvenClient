using System.Text.Json;
using SD = System.IO.Directory;
using AvenClient.Core.Configuration;
using AvenClient.Core.Common;

namespace AvenClient.Infrastructure.Configuration;

public sealed class JsonConfigurationService : IConfigurationService
{
    private readonly string _configFilePath;
    private readonly JsonSerializerOptions _options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public JsonConfigurationService(string configFilePath)
    {
        _configFilePath = configFilePath;
        var dir = Path.GetDirectoryName(configFilePath);
        if (!string.IsNullOrEmpty(dir)) SD.CreateDirectory(dir);
    }

    public Result<LauncherConfig> Load()
    {
        try
        {
            if (!File.Exists(_configFilePath))
                return Result<LauncherConfig>.Success(new LauncherConfig());

            var json = File.ReadAllText(_configFilePath);
            if (string.IsNullOrWhiteSpace(json))
                return Result<LauncherConfig>.Success(new LauncherConfig());

            var config = JsonSerializer.Deserialize<LauncherConfig>(json, _options);
            if (config == null)
                return Result<LauncherConfig>.Failure(LauncherError.Error("config_deserialize", "Failed to deserialize launcher configuration."));

            return Result<LauncherConfig>.Success(config);
        }
        catch (JsonException ex)
        {
            return Result<LauncherConfig>.Failure(LauncherError.Error("config_json_invalid", "Configuration file is corrupted or malformed JSON.", ex));
        }
        catch (Exception ex)
        {
            return Result<LauncherConfig>.Failure(LauncherError.Error("config_load_failed", "Failed to load configuration.", ex));
        }
    }

    public Result Save(LauncherConfig config)
    {
        try
        {
            var validation = Validate(config, out var error);
            if (!validation.IsSuccess)
                return Result.Failure(LauncherError.Error("config_validation", error ?? "Configuration is invalid."));

            var json = JsonSerializer.Serialize(config, _options);
            var tmp = _configFilePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _configFilePath, overwrite: true);
            return Result.Success();
        }
        catch (Exception ex)
        {
            return Result.Failure(LauncherError.Error("config_save_failed", "Failed to save configuration.", ex));
        }
    }

    public Result<bool> Validate(LauncherConfig config, out string? error)
    {
        error = null;
        if (config == null)
        {
            error = "Configuration is null.";
            return Result<bool>.Failure(LauncherError.Error("config_null", "Configuration is null."));
        }
        if (string.IsNullOrWhiteSpace(config.DataRoot))
        {
            error = "DataRoot is not configured.";
            return Result<bool>.Failure(LauncherError.Error("config_data_root_missing", "DataRoot is not configured."));
        }
        var launchValid = config.LaunchSettings.IsValid(out var launchError);
        if (!launchValid)
        {
            error = launchError;
            return Result<bool>.Failure(LauncherError.Error("config_launch_invalid", launchError ?? "Launch settings invalid."));
        }
        return Result<bool>.Success(true);
    }

    public Result<LauncherConfig> RepairCorrupted(string rawJson, out List<string> issues)
    {
        issues = new List<string>();
        var config = new LauncherConfig();
        try
        {
            var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;

            if (root.TryGetProperty("DataRoot", out var dr) && dr.ValueKind == JsonValueKind.String)
                config.DataRoot = dr.GetString() ?? string.Empty;
            else
                issues.Add("DataRoot missing; using default.");

            if (root.TryGetProperty("LaunchSettings", out var ls))
            {
                if (ls.TryGetProperty("MaxMemoryMB", out var mm) && mm.ValueKind == JsonValueKind.Number)
                    config.LaunchSettings.MaxMemoryMB = mm.GetInt32();
                else
                    issues.Add("LaunchSettings.MaxMemoryMB missing; using default.");

                if (ls.TryGetProperty("AdditionalJvmArguments", out var aj) && aj.ValueKind == JsonValueKind.String)
                    config.LaunchSettings.AdditionalJvmArguments = aj.GetString() ?? string.Empty;
                if (ls.TryGetProperty("DefaultUsername", out var du) && du.ValueKind == JsonValueKind.String)
                    config.LaunchSettings.DefaultUsername = du.GetString() ?? "AvenPlayer";
                if (ls.TryGetProperty("UseOfflineAccount", out var ua) && (ua.ValueKind == JsonValueKind.True || ua.ValueKind == JsonValueKind.False))
                    config.LaunchSettings.UseOfflineAccount = ua.GetBoolean();
            }
            else
            {
                issues.Add("LaunchSettings missing; using defaults.");
            }

            if (root.TryGetProperty("Instances", out var inst) && inst.ValueKind == JsonValueKind.Array)
            {
                foreach (var i in inst.EnumerateArray())
                {
                    var ic = new InstanceConfig
                    {
                        Id = i.TryGetProperty("Id", out var id) ? id.GetString() ?? string.Empty : string.Empty,
                        Name = i.TryGetProperty("Name", out var n) ? n.GetString() ?? string.Empty : string.Empty,
                        MinecraftVersion = i.TryGetProperty("MinecraftVersion", out var mv) ? mv.GetString() ?? string.Empty : "1.21.11",
                        FabricVersion = i.TryGetProperty("FabricVersion", out var fv) ? fv.GetString() : null,
                        BasePath = i.TryGetProperty("BasePath", out var bp) ? bp.GetString() ?? string.Empty : string.Empty,
                        ModsPath = i.TryGetProperty("ModsPath", out var mp) ? mp.GetString() ?? string.Empty : string.Empty,
                        SavesPath = i.TryGetProperty("SavesPath", out var sp) ? sp.GetString() ?? string.Empty : string.Empty,
                        ConfigPath = i.TryGetProperty("ConfigPath", out var cp) ? cp.GetString() ?? string.Empty : string.Empty,
                        LogsPath = i.TryGetProperty("LogsPath", out var lp) ? lp.GetString() ?? string.Empty : string.Empty
                    };
                    if (!string.IsNullOrEmpty(ic.Id))
                        config.Instances.Add(ic);
                }
            }

            if (root.TryGetProperty("RequiredMods", out var rmArr) && rmArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var rm in rmArr.EnumerateArray())
                {
                    var projectId = rm.TryGetProperty("ProjectId", out var pid) ? pid.GetString() ?? string.Empty : string.Empty;
                    var version = rm.TryGetProperty("Version", out var v) ? v.GetString() : null;
                    var isEnabled = rm.TryGetProperty("IsEnabled", out var ie) ? ie.GetBoolean() : true;
                    var source = rm.TryGetProperty("Source", out var s) ? s.GetString() : null;
                    var repo = rm.TryGetProperty("Repo", out var r) ? r.GetString() : null;
                    var tag = rm.TryGetProperty("Tag", out var t) ? t.GetString() : null;
                    var assetName = rm.TryGetProperty("AssetName", out var an) ? an.GetString() : null;
                    var installName = rm.TryGetProperty("InstallName", out var inn) ? inn.GetString() : null;
                    var modId = rm.TryGetProperty("ModId", out var mid) ? mid.GetString() : null;

                    if (!string.IsNullOrEmpty(projectId))
                    {
                        config.RequiredMods.Add(new RequiredModConfig
                        {
                            ProjectId = projectId,
                            Version = version,
                            IsEnabled = isEnabled,
                            Source = source ?? "modrinth",
                            Repo = repo,
                            Tag = tag,
                            AssetName = assetName,
                            InstallName = installName,
                            ModId = modId
                        });
                    }
                }
            }
        }
        catch (JsonException ex)
        {
            issues.Add($"JSON parse error: {ex.Message}");
        }
        return Result<LauncherConfig>.Success(config);
    }
}
