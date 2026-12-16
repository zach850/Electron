using System;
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
            string home = Environment.GetEnvironmentVariable("SUDO_USER") is string sudoUser && !string.IsNullOrWhiteSpace(sudoUser)
                ? Path.Combine("/home", sudoUser)
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home) || !Directory.Exists(home))
                home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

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
                if (loaded != null) return loaded;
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
            File.WriteAllText(SettingsPath, json);
        }
        catch { }
    }
}
