using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using ElectronLinux.Models;

namespace ElectronLinux.Services;

public sealed class LinuxSettingsBackupEnvelope
{
    public int FormatVersion { get; set; } = 1;
    public string Platform { get; set; } = "linux";
    public string SourceGpuName { get; set; } = "";
    public DateTime ExportedAtUtc { get; set; } = DateTime.UtcNow;
    public LinuxAppSettings Settings { get; set; } = new();
}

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
                    loaded.AdaptiveGuard ??= new LinuxAdaptiveGuardConfig();
                    loaded.AdaptiveGuard.PerGameSafeMaxVfOffsetMhz = loaded.AdaptiveGuard.PerGameSafeMaxVfOffsetMhz != null
                        ? new Dictionary<string, int>(loaded.AdaptiveGuard.PerGameSafeMaxVfOffsetMhz, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    loaded.AdaptiveGuard.PerGameProvenMinutes = loaded.AdaptiveGuard.PerGameProvenMinutes != null
                        ? new Dictionary<string, int>(loaded.AdaptiveGuard.PerGameProvenMinutes, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    loaded.GpuFanCurve ??= new FanCurveConfig();
                    loaded.GpuFanCurve.HysteresisC = Math.Clamp(loaded.GpuFanCurve.HysteresisC, 0, 6);
                    loaded.GpuFanCurve.RampDelaySeconds = Math.Clamp(loaded.GpuFanCurve.RampDelaySeconds, 0, 8);
                    loaded.PcFans ??= new PcFanConfig();
                    loaded.PcFans.HysteresisC = Math.Clamp(loaded.PcFans.HysteresisC, 0, 6);
                    loaded.PcFans.RampDelaySeconds = Math.Clamp(loaded.PcFans.RampDelaySeconds, 0, 8);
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

    public (bool Ok, string Message) ExportBackup(string filePath, string gpuName)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filePath))
                return (false, "Invalid export path.");
            var env = new LinuxSettingsBackupEnvelope
            {
                FormatVersion = 1,
                Platform = "linux",
                SourceGpuName = (gpuName ?? "").Trim(),
                ExportedAtUtc = DateTime.UtcNow,
                Settings = Settings,
            };
            File.WriteAllText(filePath, JsonSerializer.Serialize(env, JsonOpts));
            return (true, $"Backup exported ({Settings.CustomProfiles.Count} custom profile(s), {Settings.PerGameProfiles.Count} game assignment(s)).");
        }
        catch (Exception ex)
        {
            return (false, $"Export failed: {ex.Message}");
        }
    }

    public (bool Ok, bool GpuMismatch, string Message) ImportBackup(string filePath, string currentGpuName)
    {
        try
        {
            if (!File.Exists(filePath))
                return (false, false, "Backup file not found.");
            string json = File.ReadAllText(filePath);
            var env = JsonSerializer.Deserialize<LinuxSettingsBackupEnvelope>(json, JsonOpts);
            LinuxAppSettings? incoming = env?.Settings;
            string sourceGpu = env?.SourceGpuName ?? "";

            if (incoming == null || (env?.FormatVersion == 0 && !json.Contains("\"Settings\"", StringComparison.OrdinalIgnoreCase)))
                incoming = JsonSerializer.Deserialize<LinuxAppSettings>(json, JsonOpts);
            if (incoming == null)
                return (false, false, "Backup file is empty or unreadable.");

            bool gpuMismatch = !string.IsNullOrWhiteSpace(sourceGpu) &&
                               !string.IsNullOrWhiteSpace(currentGpuName) &&
                               !currentGpuName.Contains("Detecting", StringComparison.OrdinalIgnoreCase) &&
                               !sourceGpu.Equals(currentGpuName.Trim(), StringComparison.OrdinalIgnoreCase);

            if (incoming.MangoHud != null) Settings.MangoHud = incoming.MangoHud;
            if (incoming.GpuFanCurve != null)
            {
                incoming.GpuFanCurve.HysteresisC = Math.Clamp(incoming.GpuFanCurve.HysteresisC, 0, 6);
                incoming.GpuFanCurve.RampDelaySeconds = Math.Clamp(incoming.GpuFanCurve.RampDelaySeconds, 0, 8);
                Settings.GpuFanCurve = incoming.GpuFanCurve;
            }
            if (incoming.PcFans != null)
            {
                incoming.PcFans.HysteresisC = Math.Clamp(incoming.PcFans.HysteresisC, 0, 6);
                incoming.PcFans.RampDelaySeconds = Math.Clamp(incoming.PcFans.RampDelaySeconds, 0, 8);
                Settings.PcFans = incoming.PcFans;
            }
            if (incoming.PerGameExtras != null)
                Settings.PerGameExtras = new Dictionary<string, LinuxPerGameExtraSettings>(incoming.PerGameExtras, StringComparer.OrdinalIgnoreCase);

            int importedCustoms = 0;
            int importedGames = 0;
            if (gpuMismatch)
            {
                if (incoming.PerGameProfiles != null)
                {
                    Settings.PerGameProfiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var kv in incoming.PerGameProfiles)
                    {
                        if (!kv.Value.StartsWith("custom-", StringComparison.OrdinalIgnoreCase))
                        {
                            Settings.PerGameProfiles[kv.Key] = kv.Value;
                            importedGames++;
                        }
                    }
                }
                Save();
                return (true, true, $"Imported safe settings & {importedGames} preset game assignments (skipped hardware V/F offsets because backup GPU '{sourceGpu}' differs from '{currentGpuName}').");
            }

            if (incoming.CustomProfiles != null)
            {
                Settings.CustomProfiles = incoming.CustomProfiles;
                importedCustoms = incoming.CustomProfiles.Count;
            }
            if (incoming.PerGameProfiles != null)
            {
                Settings.PerGameProfiles = new Dictionary<string, string>(incoming.PerGameProfiles, StringComparer.OrdinalIgnoreCase);
                importedGames = Settings.PerGameProfiles.Count;
            }
            if (incoming.AdaptiveGuard != null)
            {
                incoming.AdaptiveGuard.PerGameSafeMaxVfOffsetMhz ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                incoming.AdaptiveGuard.PerGameProvenMinutes ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                Settings.AdaptiveGuard = incoming.AdaptiveGuard;
            }
            if (incoming.SiliconCalibration != null)
                Settings.SiliconCalibration = incoming.SiliconCalibration;

            Save();
            return (true, false, $"Restored backup ({importedCustoms} custom profile(s), {importedGames} game assignment(s), fan curves & overlay).");
        }
        catch (Exception ex)
        {
            return (false, false, $"Import failed: {ex.Message}");
        }
    }
}
