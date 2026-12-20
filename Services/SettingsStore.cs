using System;
using System.Collections.Generic;
using System.IO;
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
}
