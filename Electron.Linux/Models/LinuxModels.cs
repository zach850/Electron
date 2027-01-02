using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace ElectronLinux.Models;

public sealed class LinuxTelemetrySnapshot
{
    public DateTime Timestamp { get; init; } = DateTime.UtcNow;
    public string GpuName { get; init; } = "Detecting GPU...";
    public string GpuVendor { get; init; } = "Unknown"; // NVIDIA | AMD | Intel | Unknown
    public string DriverVersion { get; init; } = "";
    public string PcieLink { get; init; } = "";
    public int GpuLoadPercent { get; init; }
    public int TempC { get; init; }
    public double HotspotTempC { get; init; }
    public int FanPercent { get; init; }
    public double PowerDrawW { get; init; }
    public int PowerLimitW { get; init; }
    public int PowerMinW { get; init; }
    public int PowerDefaultW { get; init; }
    public int PowerMaxW { get; init; }
    public int CoreClockMhz { get; init; }
    public int CoreClockMaxMhz { get; init; }
    public int MemClockMhz { get; init; }
    public int VramUsedMb { get; init; }
    public int VramTotalMb { get; init; }
    public double VoltageMv { get; init; }
    public string PState { get; init; } = "P0";
    public int CoreVfOffsetMhz { get; init; }
    public int MemVfOffsetMhz { get; init; }
    public bool SupportsVfOffset { get; init; }
    public bool SupportsPowerLimit { get; init; }
    public bool SupportsFanControl { get; init; }

    public string CpuName { get; init; } = "Linux CPU";
    public int CpuLoadPercent { get; init; }
    public double CpuTempC { get; init; }
    public bool CpuTempAvailable { get; init; }
    public int CpuClockMhz { get; init; }
    public double RamUsedGb { get; init; }
    public double RamTotalGb { get; init; }
    public double SelfRamMb { get; init; }
}

public sealed class GpuProfilePreset
{
    public string Id { get; init; } = "stock";
    public string Name { get; init; } = "Stock";
    public string Tagline { get; init; } = "";
    public int CoreVfOffsetMhz { get; init; }
    public int MaxClockMhz { get; init; }
    public int PowerLimitPct { get; init; } = 100;
    public string AccentHex { get; init; } = "#E2E8F0";
}

public sealed class CustomGpuProfile
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public int CoreVfOffsetMhz { get; set; }
    public int MaxClockMhz { get; set; }
    public int PowerLimitW { get; set; }
    public int MemVfOffsetMhz { get; set; }
    /// <summary>When set (e.g. "Battlefield 6"), this custom profile only applies to that game.</summary>
    public string? ScopedGame { get; set; }

    public bool IsGameScoped => !string.IsNullOrWhiteSpace(ScopedGame);

    public bool MatchesGame(string? gameName, string? exeName = null)
    {
        if (!IsGameScoped) return true;
        string normScope = NormalizeGameToken(ScopedGame!);
        if (!string.IsNullOrWhiteSpace(gameName) &&
            NormalizeGameToken(gameName).Equals(normScope, StringComparison.OrdinalIgnoreCase))
            return true;
        if (!string.IsNullOrWhiteSpace(exeName) &&
            NormalizeGameToken(exeName).Equals(normScope, StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    public static string NormalizeGameToken(string s)
    {
        string clean = s.Replace("™", "").Replace("®", "").Replace("©", "").Trim();
        if (clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            clean = clean[..^4].Trim();
        return clean;
    }
}

public sealed class FanCurveConfig
{
    public bool Enabled { get; set; }
    public int TempLowC { get; set; } = 45;
    public int FanLowPct { get; set; } = 35;
    public int TempMidC { get; set; } = 65;
    public int FanMidPct { get; set; } = 60;
    public int TempHighC { get; set; } = 78;
    public int FanHighPct { get; set; } = 85;
    public int HysteresisC { get; set; } = 2;
    public int RampDelaySeconds { get; set; } = 2;
}

public sealed class FanSmoothingState
{
    private const int EmergencyBypassTempC = 82;
    private int _latchedTempC = int.MinValue;
    private DateTime _rampPendingSinceUtc = DateTime.MinValue;

    public void Reset()
    {
        _latchedTempC = int.MinValue;
        _rampPendingSinceUtc = DateTime.MinValue;
    }

    public int ResolveEffectiveTemp(int rawTempC, int hysteresisC, int rampDelaySeconds, DateTime? nowUtc = null)
    {
        int hyst = Math.Clamp(hysteresisC, 0, 6);
        int delaySec = Math.Clamp(rampDelaySeconds, 0, 8);
        DateTime now = nowUtc ?? DateTime.UtcNow;

        if (_latchedTempC == int.MinValue || rawTempC >= EmergencyBypassTempC)
        {
            _latchedTempC = rawTempC;
            _rampPendingSinceUtc = DateTime.MinValue;
            return rawTempC;
        }

        if (rawTempC > _latchedTempC)
        {
            if (delaySec <= 0)
            {
                _latchedTempC = rawTempC;
                _rampPendingSinceUtc = DateTime.MinValue;
            }
            else
            {
                if (_rampPendingSinceUtc == DateTime.MinValue)
                    _rampPendingSinceUtc = now;
                if ((now - _rampPendingSinceUtc).TotalSeconds >= delaySec)
                {
                    _latchedTempC = rawTempC;
                    _rampPendingSinceUtc = DateTime.MinValue;
                }
            }
        }
        else if (rawTempC < _latchedTempC)
        {
            _rampPendingSinceUtc = DateTime.MinValue;
            if ((_latchedTempC - rawTempC) >= hyst)
                _latchedTempC = rawTempC;
        }
        else
        {
            _rampPendingSinceUtc = DateTime.MinValue;
        }

        return _latchedTempC;
    }
}

public sealed class PcFanChannelOverride
{
    public string? CustomName { get; set; }
    public string Mode { get; set; } = "shared"; // shared | custom-curve | fixed
    public string TempSource { get; set; } = "max"; // max | gpu | cpu
    public int FixedPct { get; set; } = 75;
    public int FanLowPct { get; set; } = 35;
    public int FanMidPct { get; set; } = 60;
    public int FanHighPct { get; set; } = 90;
}

public sealed class PcFanConfig
{
    public bool Enabled { get; set; }
    public string TempSource { get; set; } = "max";
    public int TempLowC { get; set; } = 45;
    public int FanLowPct { get; set; } = 35;
    public int TempMidC { get; set; } = 65;
    public int FanMidPct { get; set; } = 60;
    public int TempHighC { get; set; } = 80;
    public int FanHighPct { get; set; } = 90;
    public int HysteresisC { get; set; } = 2;
    public int RampDelaySeconds { get; set; } = 3;
    public List<string> EnabledChannels { get; set; } = new();
    public Dictionary<string, PcFanChannelOverride> ChannelOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class PcFanChannelInfo
{
    public string Id { get; init; } = "";
    public string DefaultName { get; init; } = "";
    public string Name { get; init; } = "";
    public string ControllerName { get; init; } = "";
    public int Rpm { get; init; }
    public int ControlPercent { get; init; }
    public bool IsControlled { get; init; }
    public bool PossiblePump { get; init; }
    public string Mode { get; init; } = "shared";
    public int FixedPct { get; init; } = 75;
}

public sealed class MangoHudSettings
{
    public string Position { get; set; } = "top-right"; // top-left | top-right | bottom-left | bottom-right
    public bool ExpandedCard { get; set; }
    public string HudLayout { get; set; } = ""; // "" -> ExpandedCard ? "card" : "bar"; "bar" | "stack" | "card"
    public string HudFontScale { get; set; } = "md"; // "sm" | "md" | "lg"
    public bool ShowGpu { get; set; } = true;
    public bool ShowPower { get; set; } = true;
    public bool ShowCpu { get; set; } = true;
    public bool ShowVram { get; set; } = true;
    public bool ShowProfile { get; set; } = false;
    public bool ShowFrameGraph { get; set; }
    public bool ShowBattery { get; set; } = true;
    public bool ShowFans { get; set; } = true;
    public int OpacityPct { get; set; } = 85;
    public string ToggleKey { get; set; } = "F9";

    public string ResolvedLayout => string.IsNullOrWhiteSpace(HudLayout)
        ? (ExpandedCard ? "card" : "bar")
        : HudLayout.Trim().ToLowerInvariant();
}

public sealed class LinuxGameInfo
{
    public string Name { get; init; } = "";
    public string Launcher { get; init; } = "Steam";
    public string InstallDir { get; init; } = "";
    public string? AppId { get; init; }
    public bool ModSafe { get; init; } = true;
    public List<string> Upscalers { get; init; } = new();
}

public sealed class LinuxHealthItem
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Status { get; init; } = "optimal"; // optimal | warn | action
    public string CurrentValue { get; init; } = "";
    public string RecommendedValue { get; init; } = "";
    public string Impact { get; init; } = "";
    public bool CanAutoFix { get; init; }
}

public sealed class LinuxHealthPillarSummary
{
    public string Name { get; init; } = "";
    public string Status { get; init; } = "optimal"; // optimal | warn | action
    public string Value { get; init; } = "";
    public string Subtext { get; init; } = "";
}

public sealed class LinuxHealthReport
{
    public int Score { get; init; } = 100;
    public List<LinuxHealthPillarSummary> Pillars { get; init; } = new();
    public List<LinuxHealthItem> Items { get; init; } = new();
}

public sealed class LinuxHardwareSpecs
{
    public string CpuModel { get; init; } = "Linux CPU";
    public int PhysicalCores { get; init; }
    public int LogicalThreads { get; init; }
    public string CpuCache { get; init; } = "—";
    public string BoardVendor { get; init; } = "—";
    public string BoardModel { get; init; } = "—";
    public string BiosVersion { get; init; } = "—";
    public string BiosDate { get; init; } = "—";
    public string OsDistro { get; init; } = "Linux";
    public string KernelVersion { get; init; } = "—";
    public double RamTotalGb { get; init; }
}

public sealed class LinuxSiliconCalibrationResult
{
    public bool IsCalibrated { get; set; }
    public string GpuName { get; set; } = "";
    public string SiliconGrade { get; set; } = "Standard";
    public int SafeMaxVfOffsetMhz { get; set; } // +MHz NVIDIA, -mV AMD
    public int RecommendedCapMhz { get; set; }
    public int KneeVoltageMv { get; set; }
    public int StepsCompleted { get; set; }
    public DateTime CalibratedAtUtc { get; set; }
    public string Summary { get; set; } = "";
}

public sealed class LinuxPerGameExtraSettings
{
    public string FanPreset { get; set; } = ""; // "" | "auto" | "silent" | "balanced" | "cool"
    public int FpsCap { get; set; } // 0 = Default
    public string LsfgMode { get; set; } = ""; // "" | "off" | "2x" | "3x" | "4x"
    public bool HasAnyOverride =>
        !string.IsNullOrWhiteSpace(FanPreset) ||
        FpsCap > 0 ||
        !string.IsNullOrWhiteSpace(LsfgMode);
}

public sealed class LinuxGameSessionRecord
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..8];
    public string GameName { get; init; } = "";
    public string GpuProfile { get; init; } = "Stock";
    public DateTime StartedAt { get; init; } = DateTime.Now;
    public DateTime EndedAt { get; init; } = DateTime.Now;
    public int DurationSeconds { get; init; }
    public double AvgFps { get; init; }
    public double AvgPowerW { get; init; }
    public double AvgTempC { get; init; }
    public int MaxTempC { get; init; }
    public int AvgClockMhz { get; init; }
    public int HitchCount { get; init; }
    public string StutterSummary { get; init; } = "";
    public List<int> FpsSparkline { get; init; } = new();
    public List<int> HitchBuckets { get; init; } = new();
}

public sealed class LinuxAdaptiveGuardConfig
{
    public bool Enabled { get; set; } = true;
    public int LearnedSafeMaxVfOffsetMhz { get; set; }
    public Dictionary<string, int> PerGameSafeMaxVfOffsetMhz { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> PerGameProvenMinutes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int TotalAutoAdjustments { get; set; }
    public string? LastAdjustmentNote { get; set; }
}

public sealed class LinuxAppSettings
{
    public string ActiveProfileId { get; set; } = "stock";
    public List<CustomGpuProfile> CustomProfiles { get; set; } = new();
    public Dictionary<string, string> PerGameProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, LinuxPerGameExtraSettings> PerGameExtras { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public LinuxSiliconCalibrationResult SiliconCalibration { get; set; } = new();
    public LinuxAdaptiveGuardConfig AdaptiveGuard { get; set; } = new();
    public List<LinuxGameSessionRecord> RecentSessions { get; set; } = new();
    public FanCurveConfig GpuFanCurve { get; set; } = new();
    public PcFanConfig PcFans { get; set; } = new();
    public MangoHudSettings MangoHud { get; set; } = new();
    public bool LsfgCloudBrowserTuning { get; set; }
    public int LsfgPreferredMultiplier { get; set; } = 2;
}

// ==================== HANDHELD GAMING MODELS (SHARED WITH ELECTRON.DECKY) ====================

public sealed class HandheldFanPoint
{
    [JsonPropertyName("tempC")] public int TempC { get; set; }
    [JsonPropertyName("pct")] public int Pct { get; set; }
}

public sealed class HandheldFanCurveConfig
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("preset")] public string Preset { get; set; } = "auto"; // auto | whisper | balanced | cool | max | custom
    [JsonPropertyName("linked")] public bool Linked { get; set; } = true;
    [JsonPropertyName("fan1Points")] public List<HandheldFanPoint> Fan1Points { get; set; } = new();
    [JsonPropertyName("fan2Points")] public List<HandheldFanPoint> Fan2Points { get; set; } = new();
}

public sealed class HandheldRgbConfig
{
    [JsonPropertyName("mode")] public string Mode { get; set; } = "system"; // system | off | static | thermal | profile | battery
    [JsonPropertyName("colorHex")] public string ColorHex { get; set; } = "#22D3EE";
    [JsonPropertyName("brightnessPct")] public int BrightnessPct { get; set; } = 50;
    [JsonPropertyName("sleepAnimation")] public bool SleepAnimation { get; set; }
}

public sealed class HandheldPowerProfile
{
    [JsonPropertyName("presetId")] public string PresetId { get; set; } = "balanced";
    [JsonPropertyName("splW")] public int SplW { get; set; } = 17;
    [JsonPropertyName("spptW")] public int SpptW { get; set; } = 22;
    [JsonPropertyName("fpptW")] public int FpptW { get; set; } = 25;
    [JsonPropertyName("thermalProfile")] public string ThermalProfile { get; set; } = "balanced"; // quiet | balanced | performance
    [JsonPropertyName("cpuBoost")] public bool CpuBoost { get; set; } = true;
    [JsonPropertyName("cpuSmt")] public bool CpuSmt { get; set; } = true;
    [JsonPropertyName("cpuMaxClockMhz")] public int CpuMaxClockMhz { get; set; } // 0 = uncapped
    [JsonPropertyName("cpuGovernor")] public string CpuGovernor { get; set; } = "";
    [JsonPropertyName("cpuEpp")] public string CpuEpp { get; set; } = "balance_performance";
    [JsonPropertyName("gpuClockMinMhz")] public int GpuClockMinMhz { get; set; } // 0 = auto
    [JsonPropertyName("gpuClockMaxMhz")] public int GpuClockMaxMhz { get; set; } // 0 = auto
    [JsonPropertyName("fanPreset")] public string FanPreset { get; set; } = "auto";
}

public sealed class HandheldGameProfile
{
    [JsonPropertyName("appId")] public string AppId { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("batteryProfile")] public HandheldPowerProfile BatteryProfile { get; set; } = new();
    [JsonPropertyName("acProfile")] public HandheldPowerProfile AcProfile { get; set; } = new()
    {
        PresetId = "performance",
        SplW = 25,
        SpptW = 30,
        FpptW = 35,
        ThermalProfile = "performance",
        CpuBoost = true,
        CpuSmt = true,
        CpuEpp = "performance",
        FanPreset = "balanced"
    };
    [JsonPropertyName("dockedProfile")] public HandheldPowerProfile? DockedProfile { get; set; }
    [JsonPropertyName("autoTdp")] public HandheldAutoTdpConfig? AutoTdp { get; set; }
    [JsonPropertyName("fpsOverlayLevel")] public string FpsOverlayLevel { get; set; } = "";
    [JsonPropertyName("lsfgMultiplier")] public int LsfgMultiplier { get; set; }
    [JsonPropertyName("lsfgProfile")] public HandheldLsfgProfile? LsfgProfile { get; set; }
}

public sealed class HandheldLsfgProfile
{
    [JsonPropertyName("model")] public string Model { get; set; } = "auto";
    [JsonPropertyName("multiplier")] public int Multiplier { get; set; } = 2;
    [JsonPropertyName("flowScalePct")] public int FlowScalePct { get; set; } = 75;
    [JsonPropertyName("performanceMode")] public bool PerformanceMode { get; set; } = true;
    [JsonPropertyName("pacingMode")] public string PacingMode { get; set; } = "vsync";
    [JsonPropertyName("hdrMode")] public bool HdrMode { get; set; }
    [JsonPropertyName("overridePresentMode")] public bool OverridePresentMode { get; set; } = true;
    [JsonPropertyName("preserveSwapchain")] public bool PreserveSwapchain { get; set; }
}

public sealed class HandheldAutoTdpConfig
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("targetFps")] public int TargetFps { get; set; } = 60;
    [JsonPropertyName("minW")] public int MinW { get; set; } = 8;
    [JsonPropertyName("maxW")] public int MaxW { get; set; } = 25;
    [JsonPropertyName("lsfgAutoSync")] public bool LsfgAutoSync { get; set; } = true;
}

public sealed class HandheldSettings
{
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; } = 3;
    [JsonPropertyName("acAutoSwitch")] public bool AcAutoSwitch { get; set; } = true;
    [JsonPropertyName("dockedAutoSwitch")] public bool DockedAutoSwitch { get; set; } = true;
    [JsonPropertyName("tdpGuard")] public bool TdpGuard { get; set; }
    [JsonPropertyName("resumeReapply")] public bool ResumeReapply { get; set; } = true;
    [JsonPropertyName("chargeLimitPct")] public int ChargeLimitPct { get; set; } = 80;
    [JsonPropertyName("bootSound")] public bool BootSound { get; set; } = true;
    [JsonPropertyName("mcuPowersave")] public bool McuPowersave { get; set; } = true;
    [JsonPropertyName("mangoPreset")] public string MangoPreset { get; set; } = "minimal";
    [JsonPropertyName("fpsOverlayLevel")] public string FpsOverlayLevel { get; set; } = "";
    [JsonPropertyName("lsfgMultiplier")] public int LsfgMultiplier { get; set; }
    [JsonPropertyName("lsfgProfile")] public HandheldLsfgProfile? LsfgProfile { get; set; }
    [JsonPropertyName("autoTdp")] public HandheldAutoTdpConfig AutoTdp { get; set; } = new();
    [JsonPropertyName("rgb")] public HandheldRgbConfig Rgb { get; set; } = new();
    [JsonPropertyName("batteryProfile")] public HandheldPowerProfile BatteryProfile { get; set; } = new()
    {
        PresetId = "balanced",
        SplW = 17,
        SpptW = 22,
        FpptW = 25,
        ThermalProfile = "balanced",
        CpuBoost = true,
        CpuSmt = true,
        CpuEpp = "balance_power",
        FanPreset = "auto"
    };
    [JsonPropertyName("acProfile")] public HandheldPowerProfile AcProfile { get; set; } = new()
    {
        PresetId = "performance",
        SplW = 25,
        SpptW = 35,
        FpptW = 45,
        ThermalProfile = "performance",
        CpuBoost = true,
        CpuSmt = true,
        CpuEpp = "balance_performance",
        FanPreset = "auto"
    };
    [JsonPropertyName("dockedProfile")] public HandheldPowerProfile DockedProfile { get; set; } = new()
    {
        PresetId = "turbo",
        SplW = 30,
        SpptW = 40,
        FpptW = 50,
        ThermalProfile = "performance",
        CpuBoost = true,
        CpuSmt = true,
        CpuEpp = "performance",
        FanPreset = "cool"
    };
    [JsonPropertyName("fanCurve")] public HandheldFanCurveConfig FanCurve { get; set; } = new();
    [JsonPropertyName("perGameProfiles")] public Dictionary<string, HandheldGameProfile> PerGameProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class HandheldPresetDefinition
{
    public string Id { get; init; } = "balanced";
    public string Name { get; init; } = "Balanced";
    public string Tagline { get; init; } = "";
    public int SplW { get; init; } = 17;
    public int SpptW { get; init; } = 22;
    public int FpptW { get; init; } = 25;
    public string ThermalProfile { get; init; } = "balanced";
    public bool CpuBoost { get; init; } = true;
    public string CpuEpp { get; init; } = "balance_performance";
    public string FanPreset { get; init; } = "auto";
    public string AccentHex { get; init; } = "#34D399";
}

public sealed class HandheldEfficiencySlot
{
    public string Label { get; set; } = "";
    public int TargetSplW { get; set; }
    public double AvgApuW { get; set; }
    public double AvgSystemW { get; set; }
    public double AvgCpuTempC { get; set; }
    public double AvgGpuTempC { get; set; }
    public double AvgFps { get; set; }
    public double Low1Fps { get; set; }
    public double FpsPerWatt { get; set; }
    public int FpsSamples { get; set; }
    public int EstBatteryMinutes { get; set; }
    public int Samples { get; set; }
}

public sealed class HandheldTelemetrySnapshot
{
    public bool IsHandheld { get; init; }
    public string DeviceName { get; init; } = "";
    public string Backend { get; init; } = "None"; // ASUS Armoury | ASUS WMI | Steam Deck | RyzenAdj | None
    public bool SupportsTdpControl { get; init; }

    public int SplW { get; init; }
    public int SpptW { get; init; }
    public int FpptW { get; init; }
    public int SplMinW { get; init; } = 7;
    public int SplMaxW { get; init; } = 35;
    public int SpptMinW { get; init; } = 14;
    public int SpptMaxW { get; init; } = 45;
    public int FpptMinW { get; init; } = 19;
    public int FpptMaxW { get; init; } = 55;

    public string ThermalProfile { get; init; } = "balanced";
    public List<string> AvailableThermalProfiles { get; init; } = new();

    public bool HasBattery { get; init; }
    public bool OnAcPower { get; init; }
    public int BatteryPct { get; init; }
    public string BatteryStatus { get; init; } = "Unknown";
    public double BatteryDrawW { get; init; }
    public double ApuPowerW { get; init; }
    public double BatteryHealthPct { get; init; }
    public double EnergyNowWh { get; init; }
    public double EnergyFullWh { get; init; }
    public double EnergyDesignWh { get; init; }
    public int EstimatedMinutesRemaining { get; init; }

    public bool SupportsChargeLimit { get; init; }
    public int ChargeLimitPct { get; init; } = 100;
    public bool SupportsBootSound { get; init; }
    public bool BootSound { get; init; } = true;
    public bool SupportsMcuPowersave { get; init; }
    public bool McuPowersave { get; init; } = true;

    public string CpuDriver { get; init; } = "";
    public bool CpuBoostEnabled { get; init; } = true;
    public bool SmtSupported { get; init; }
    public bool SmtEnabled { get; init; } = true;
    public int CpuMaxClockMhz { get; init; }
    public string CpuEpp { get; init; } = "";
    public List<string> AvailableCpuEpps { get; init; } = new();

    public int GpuClockMinRangeMhz { get; init; } = 600;
    public int GpuClockMaxRangeMhz { get; init; } = 2900;
    public int GpuClockLockedMinMhz { get; init; }
    public int GpuClockLockedMaxMhz { get; init; }
    public string GpuClockMode { get; init; } = "auto"; // auto | manual

    public int Fan1Rpm { get; init; }
    public int Fan2Rpm { get; init; }
    public string Fan1Label { get; init; } = "CPU Fan";
    public string Fan2Label { get; init; } = "GPU Fan";
    public bool SupportsHardwareFanCurve { get; init; }
    public bool HardwareFanCurveEnabled { get; init; }
    public List<HandheldFanPoint> ActiveFan1Curve { get; init; } = new();
    public List<HandheldFanPoint> ActiveFan2Curve { get; init; } = new();

    public List<string> DetectedPowerDaemons { get; init; } = new();
    public bool TdpConflictDetected { get; init; }
    public string TdpConflictDetail { get; init; } = "";
    public string AutoTdpStatus { get; init; } = "Off";
}
