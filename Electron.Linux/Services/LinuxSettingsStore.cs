using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

    private readonly object _saveLock = new();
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
            bool xdgBelongsToUser = !string.IsNullOrWhiteSpace(xdg) &&
                                    xdg.StartsWith(home, StringComparison.Ordinal) &&
                                    Directory.Exists(xdg);
            ConfigDirectory = xdgBelongsToUser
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
                    loaded.MangoHud ??= new MangoHudSettings();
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
        lock (_saveLock)
        {
            try
            {
                Directory.CreateDirectory(ConfigDirectory);
                string json = JsonSerializer.Serialize(Settings, JsonOpts);
                string tmp = SettingsPath + $".{Guid.NewGuid():N}.tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, SettingsPath, overwrite: true);
            }
            catch { }
        }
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
            LinuxAppSettings? incoming = null;
            string sourceGpu = "";

            using (var doc = JsonDocument.Parse(json))
            {
                bool hasEnvelopeSettings = doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.EnumerateObject().Any(p => p.Name.Equals("Settings", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Object);
                if (hasEnvelopeSettings)
                {
                    var env = JsonSerializer.Deserialize<LinuxSettingsBackupEnvelope>(json, JsonOpts);
                    incoming = env?.Settings;
                    sourceGpu = env?.SourceGpuName ?? "";
                }
                else
                {
                    incoming = JsonSerializer.Deserialize<LinuxAppSettings>(json, JsonOpts);
                }
            }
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
                incoming.AdaptiveGuard.PerGameSafeMaxVfOffsetMhz = incoming.AdaptiveGuard.PerGameSafeMaxVfOffsetMhz != null
                    ? new Dictionary<string, int>(incoming.AdaptiveGuard.PerGameSafeMaxVfOffsetMhz, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                incoming.AdaptiveGuard.PerGameProvenMinutes = incoming.AdaptiveGuard.PerGameProvenMinutes != null
                    ? new Dictionary<string, int>(incoming.AdaptiveGuard.PerGameProvenMinutes, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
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

/// <summary>
/// Manages standard XDG autostart (~/.config/autostart/electron.desktop) so Electron opens automatically on Linux login.
/// </summary>
public static class LinuxAutoStartService
{
    public static string GetDesktopFilePath(string? autostartDirOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(autostartDirOverride))
            return Path.Combine(autostartDirOverride, "electron.desktop");

        string home = LinuxEnvironment.GetUserHome();
        string? xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        string cfgRoot = !string.IsNullOrWhiteSpace(xdg) && xdg.StartsWith(home, StringComparison.Ordinal) && Directory.Exists(xdg)
            ? xdg
            : Path.Combine(home, ".config");
        return Path.Combine(cfgRoot, "autostart", "electron.desktop");
    }

    public static bool IsEnabled(string? autostartDirOverride = null) =>
        File.Exists(GetDesktopFilePath(autostartDirOverride));

    public static (bool Ok, string Message) SetEnabled(bool enable, string? exePathOverride = null, string? autostartDirOverride = null)
    {
        try
        {
            string desktopPath = GetDesktopFilePath(autostartDirOverride);
            if (!enable)
            {
                if (File.Exists(desktopPath)) File.Delete(desktopPath);
                return (true, "Disabled Electron Linux autostart.");
            }

            string? exe = exePathOverride ?? Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe))
                return (false, "Could not locate Electron binary path.");

            string dir = Path.GetDirectoryName(desktopPath)!;
            Directory.CreateDirectory(dir);
            string iconPath = Path.Combine(Path.GetDirectoryName(exe) ?? "", "electron.png");
            string iconLine = File.Exists(iconPath) ? iconPath : "electron";

            string content =
                "[Desktop Entry]\n" +
                "Name=Electron\n" +
                "Comment=Ultra-Lightweight Native PC Gaming & GPU Control Center\n" +
                $"Exec=\"{exe}\"\n" +
                $"Icon={iconLine}\n" +
                "Terminal=false\n" +
                "Type=Application\n" +
                "Categories=Utility;System;Game;\n" +
                "StartupWMClass=Electron\n" +
                "X-GNOME-Autostart-enabled=true\n";
            File.WriteAllText(desktopPath, content);
            return (true, "Enabled Linux autostart — Electron will open automatically on login.");
        }
        catch (Exception ex)
        {
            return (false, $"Autostart update failed: {ex.Message}");
        }
    }
}
