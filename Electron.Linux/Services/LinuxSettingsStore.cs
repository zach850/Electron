using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using ElectronLinux.Models;

namespace ElectronLinux.Services;

public sealed class LinuxSettingsStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    public string ConfigDirectory { get; }
    public string SettingsPath { get; }
    public LinuxAppSettings Settings { get; private set; }

    public LinuxSettingsStore(string? configDirOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(configDirOverride))
        {
            ConfigDirectory = configDirOverride;
        }
        else
        {
            string home = LinuxEnvironment.GetUserHome();
            string xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") ?? "";
            ConfigDirectory = !string.IsNullOrWhiteSpace(xdg) && Directory.Exists(xdg)
                ? Path.Combine(xdg, "electron")
                : Path.Combine(home, ".config", "electron");
        }

        Directory.CreateDirectory(ConfigDirectory);
        SettingsPath = Path.Combine(ConfigDirectory, "settings.json");
        Settings = Load();
    }

    private LinuxAppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                string json = File.ReadAllText(SettingsPath);
                var loaded = JsonSerializer.Deserialize<LinuxAppSettings>(json, JsonOpts);
                if (loaded != null)
                {
                    loaded.CustomProfiles ??= new List<CustomGpuProfile>();
                    loaded.PerGameProfiles = loaded.PerGameProfiles != null
                        ? new Dictionary<string, string>(loaded.PerGameProfiles, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    loaded.PerGameExtras = loaded.PerGameExtras != null
                        ? new Dictionary<string, LinuxPerGameExtraSettings>(loaded.PerGameExtras, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, LinuxPerGameExtraSettings>(StringComparer.OrdinalIgnoreCase);
                    loaded.SiliconCalibration ??= new LinuxSiliconCalibrationResult();
                    loaded.RecentSessions ??= new List<LinuxGameSessionRecord>();
                    return loaded;
                }
            }
        }
        catch { }
        return new LinuxAppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(ConfigDirectory);
            string json = JsonSerializer.Serialize(Settings, JsonOpts);
            string tmp = SettingsPath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, SettingsPath, overwrite: true);
        }
        catch { }
    }
}
