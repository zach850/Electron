using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using ElectronNative.Models;

namespace ElectronNative.Services;

public sealed class PersistedSettings
{
    public OverlayConfig Overlay { get; set; } = new();
    public FocusModeConfig Focus { get; set; } = new();
    public FanCurveConfig FanCurve { get; set; } = new();
    public PcFanConfig PcFans { get; set; } = new();
    public StartupProfileConfig StartupProfile { get; set; } = new();
    public AdaptiveGuardConfig AdaptiveGuard { get; set; } = new();
    /// <summary>User-created named GPU profiles displayed directly on the Overview Undervolting card.</summary>
    public List<CustomGpuProfile> CustomProfiles { get; set; } = new();
    /// <summary>Maps game ExeName (lowercase) -> GPU profile ID.</summary>
    public Dictionary<string, string> PerGameProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Per-game optional Fan Preset &amp; FPS Cap overrides (auto-reverted on game exit).</summary>
    public Dictionary<string, PerGameExtraSettings> PerGameExtras { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Learned silicon quality &amp; safe V/F ceiling from 1-Click Silicon Auto-Calibrator.</summary>
    public SiliconCalibrationResult SiliconCalibration { get; set; } = new();
}

public sealed class SettingsBackupEnvelope
{
    public int FormatVersion { get; set; } = 1;
    public string Platform { get; set; } = "windows";
    public string SourceGpuName { get; set; } = "";
    public DateTime ExportedAtUtc { get; set; } = DateTime.UtcNow;
    public PersistedSettings Settings { get; set; } = new();
}

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly string _settingsPath;

    public string DataDirectory { get; }
    public PersistedSettings Settings { get; private set; }

    public SettingsStore(string? dataDirOverride = null)
    {
        DataDirectory = string.IsNullOrWhiteSpace(dataDirOverride)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ElectronNative")
            : dataDirOverride;
        Directory.CreateDirectory(DataDirectory);
        _settingsPath = Path.Combine(DataDirectory, "settings.json");
        Settings = Load();
    }

    private PersistedSettings Load()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var json = File.ReadAllText(_settingsPath);
                var parsed = JsonSerializer.Deserialize<PersistedSettings>(json);
                if (parsed != null)
                {
                    parsed.Overlay ??= new OverlayConfig();
                    // Upgrade old 3-key defaults automatically to the effortless F9 / Alt+E + subtle bar defaults
                    if (parsed.Overlay.HudHotkey == "Alt+Shift+O" && parsed.Overlay.PanelHotkey == "Alt+Shift+G")
                    {
                        parsed.Overlay.HudHotkey = "F9";
                        parsed.Overlay.PanelHotkey = "Alt+E";
                        parsed.Overlay.DetailedLayout = false;
                        parsed.Overlay.ShowSparkline = false;
                        parsed.Overlay.Opacity = 0.78;
                    }
                    parsed.Focus ??= new FocusModeConfig();
                    parsed.FanCurve ??= new FanCurveConfig();
                    parsed.PcFans ??= new PcFanConfig();
                    parsed.PcFans.EnabledChannels ??= new List<string>();
                    parsed.PcFans.ChannelOverrides = parsed.PcFans.ChannelOverrides != null
                        ? new Dictionary<string, PcFanChannelOverride>(parsed.PcFans.ChannelOverrides, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, PcFanChannelOverride>(StringComparer.OrdinalIgnoreCase);
                    parsed.StartupProfile ??= new StartupProfileConfig();
                    parsed.AdaptiveGuard ??= new AdaptiveGuardConfig();
                    parsed.AdaptiveGuard.PerGameSafeMaxVfOffsetMhz = parsed.AdaptiveGuard.PerGameSafeMaxVfOffsetMhz != null
                        ? new Dictionary<string, int>(parsed.AdaptiveGuard.PerGameSafeMaxVfOffsetMhz, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    parsed.AdaptiveGuard.PerGameProvenMinutes = parsed.AdaptiveGuard.PerGameProvenMinutes != null
                        ? new Dictionary<string, int>(parsed.AdaptiveGuard.PerGameProvenMinutes, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    parsed.FanCurve.HysteresisC = Math.Clamp(parsed.FanCurve.HysteresisC, 0, 6);
                    parsed.FanCurve.RampDelaySeconds = Math.Clamp(parsed.FanCurve.RampDelaySeconds, 0, 8);
                    parsed.PcFans.HysteresisC = Math.Clamp(parsed.PcFans.HysteresisC, 0, 6);
                    parsed.PcFans.RampDelaySeconds = Math.Clamp(parsed.PcFans.RampDelaySeconds, 0, 8);
                    parsed.CustomProfiles ??= new List<CustomGpuProfile>();
                    parsed.PerGameProfiles = parsed.PerGameProfiles != null
                        ? new Dictionary<string, string>(parsed.PerGameProfiles, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    parsed.PerGameExtras = parsed.PerGameExtras != null
                        ? new Dictionary<string, PerGameExtraSettings>(parsed.PerGameExtras, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, PerGameExtraSettings>(StringComparer.OrdinalIgnoreCase);
                    parsed.SiliconCalibration ??= new SiliconCalibrationResult();
                    return parsed;
                }
            }
        }
        catch { }

        return new PersistedSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(DataDirectory);
            File.WriteAllText(_settingsPath, JsonSerializer.Serialize(Settings, JsonOpts));
        }
        catch { }
    }

    public (bool Ok, string Message) ExportBackup(string filePath, string gpuName)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filePath))
                return (false, "Invalid export path.");
            var env = new SettingsBackupEnvelope
            {
                FormatVersion = 1,
                Platform = "windows",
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
            PersistedSettings? incoming = null;
            string sourceGpu = "";

            // Distinguish SettingsBackupEnvelope vs raw settings.json accurately via JSON root property inspection
            using (var doc = JsonDocument.Parse(json))
            {
                bool hasEnvelopeSettings = doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.EnumerateObject().Any(p => p.Name.Equals("Settings", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Object);
                if (hasEnvelopeSettings)
                {
                    var env = JsonSerializer.Deserialize<SettingsBackupEnvelope>(json, JsonOpts);
                    incoming = env?.Settings;
                    sourceGpu = env?.SourceGpuName ?? "";
                }
                else
                {
                    incoming = JsonSerializer.Deserialize<PersistedSettings>(json, JsonOpts);
                }
            }
            if (incoming == null)
                return (false, false, "Backup file is empty or unreadable.");

            bool gpuMismatch = !string.IsNullOrWhiteSpace(sourceGpu) &&
                               !string.IsNullOrWhiteSpace(currentGpuName) &&
                               !currentGpuName.Contains("Detecting", StringComparison.OrdinalIgnoreCase) &&
                               !sourceGpu.Equals(currentGpuName.Trim(), StringComparison.OrdinalIgnoreCase);

            // Always import GPU-safe preferences: Overlay, Focus, Fan Curves (with hysteresis), Per-Game Extras
            if (incoming.Overlay != null) Settings.Overlay = incoming.Overlay;
            if (incoming.Focus != null) Settings.Focus = incoming.Focus;
            if (incoming.FanCurve != null)
            {
                incoming.FanCurve.HysteresisC = Math.Clamp(incoming.FanCurve.HysteresisC, 0, 6);
                incoming.FanCurve.RampDelaySeconds = Math.Clamp(incoming.FanCurve.RampDelaySeconds, 0, 8);
                Settings.FanCurve = incoming.FanCurve;
            }
            if (incoming.PcFans != null)
            {
                incoming.PcFans.HysteresisC = Math.Clamp(incoming.PcFans.HysteresisC, 0, 6);
                incoming.PcFans.RampDelaySeconds = Math.Clamp(incoming.PcFans.RampDelaySeconds, 0, 8);
                Settings.PcFans = incoming.PcFans;
            }
            if (incoming.PerGameExtras != null)
                Settings.PerGameExtras = new Dictionary<string, PerGameExtraSettings>(incoming.PerGameExtras, StringComparer.OrdinalIgnoreCase);

            int importedCustoms = 0;
            int importedGames = 0;
            if (gpuMismatch)
            {
                // Safety guard: never copy raw V/F mV/MHz offsets from a different GPU model!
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
