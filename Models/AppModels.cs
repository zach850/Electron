using System;
using System.Collections.Generic;

namespace ElectronNative.Models;

public sealed class TelemetrySnapshot
{
    public DateTime Timestamp { get; init; } = DateTime.Now;
    public string Vendor { get; init; } = "unknown";
    public string GpuName { get; init; } = "Detecting GPU...";
    public string DriverVersion { get; init; } = "N/A";
    public string PcieLink { get; init; } = "";
    public int TempC { get; init; }
    public double HotspotTempC { get; init; }
    public double VoltageMv { get; init; }
    public int FanPercent { get; init; }
    public int GpuLoadPercent { get; init; }
    public int MemLoadPercent { get; init; }
    public int VramUsedMb { get; init; }
    public int VramTotalMb { get; init; }
    public double PowerDrawW { get; init; }
    public int PowerLimitW { get; init; }
    public int PowerMinW { get; init; }
    public int PowerDefaultW { get; init; }
    public int PowerMaxW { get; init; }
    public int CoreClockMhz { get; init; }
    public int CoreClockMaxMhz { get; init; }
    public int MemClockMhz { get; init; }
    public int CoreVfOffsetMhz { get; init; }
    public int MemVfOffsetMhz { get; init; }
    public int CoreVfMinMhz { get; init; }
    public int CoreVfMaxMhz { get; init; }
    public bool SupportsVfOffset { get; init; }
    public string PState { get; init; } = "P0";
    public string? ThrottleReason { get; init; }
    public bool DirectNvml { get; init; }

    // CPU & System RAM (native Win32 GetSystemTimes + GlobalMemoryStatusEx + CallNtPowerInformation)
    public string CpuName { get; init; } = "Desktop CPU";
    public int CpuLoadPercent { get; init; }
    public int CpuClockMhz { get; init; }
    public double CpuTempC { get; init; }
    public bool CpuTempAvailable { get; init; }
    public double RamUsedGb { get; init; }
    public double RamTotalGb { get; init; }

    // Built-in Native Kernel ETW real-time FPS / Frametime / GPU Busy / Presentation Mode metrics
    public double FpsCurrent { get; init; }
    public double FpsBaseCurrent { get; init; }
    public bool IsLsfgActive { get; init; }
    public double FpsOnePercentLow { get; init; }
    public double FpsZeroPointOnePercentLow { get; init; }
    public double FrametimeMs { get; init; }
    public double GpuBusyMs { get; init; }
    public double CpuBusyMs { get; init; }
    public string? ActivePresentProcess { get; init; }
    public string PresentMode { get; init; } = "";

    // Self-overhead transparency metric (real process Working Set in MB!)
    public double SelfRamMb { get; init; }

    // Live PCIe VRAM spillover & background VRAM hogs (sampled lazily via Windows GPU Process Memory)
    public int ActiveGameVramSpilloverMb { get; init; }
    public int BackgroundVramMb { get; init; }
    public string TopBackgroundVramHogs { get; init; } = "";
}

public sealed class BottleneckDiagnostic
{
    public string Severity { get; init; } = "ok"; // ok | warn | critical
    public string Title { get; init; } = "";
    public string Detail { get; init; } = "";
    public string Action { get; init; } = "";
}

public sealed class GpuProfilePreset
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Badge { get; init; } = "";
    public int PowerLimitPct { get; init; }
    public int CoreVfOffsetMhz { get; init; }
    public int MaxClockMhz { get; init; }
    public int MemVfOffsetMhz { get; init; }
    public string EstimatedSavings { get; init; } = "";
    public string Description { get; init; } = "";
}

public sealed class SmartUndervoltRecommendation
{
    public string Architecture { get; init; } = "NVIDIA GPU";
    public string GpuName { get; init; } = "";
    public int StockDefaultPowerW { get; init; }
    public int StockMaxBoostMhz { get; init; }
    public List<GpuProfilePreset> Presets { get; init; } = new();
    public string Explanation { get; init; } = "";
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
    /// <summary>Deadband (°C) temp must drop before stepping fan down (0..6°C) — eliminates rev-hunting.</summary>
    public int HysteresisC { get; set; } = 2;
    /// <summary>Seconds a temp spike must persist before ramping fan up (0..8s; bypassed at >=82°C emergency).</summary>
    public int RampDelaySeconds { get; set; } = 2;
}

/// <summary>
/// O(1) Fan Curve Hysteresis &amp; Ramp-Up Delay smoother shared by GPU and PC Case fan loops.
/// - Emergency bypass: temps >= 82°C always ramp immediately for hardware thermal safety.
/// - Step-down hysteresis: temp must fall at least HysteresisC below last latched temp before slowing down.
/// - Step-up ramp delay: temp rise must persist for RampDelaySeconds before ramping up.
/// </summary>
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
    public string TempSource { get; set; } = "max"; // max | gpu | cpu
    public int TempLowC { get; set; } = 45;
    public int FanLowPct { get; set; } = 35;
    public int TempMidC { get; set; } = 65;
    public int FanMidPct { get; set; } = 60;
    public int TempHighC { get; set; } = 80;
    public int FanHighPct { get; set; } = 90;
    /// <summary>Deadband (°C) temp must drop before stepping case fans down (0..6°C).</summary>
    public int HysteresisC { get; set; } = 2;
    /// <summary>Seconds a temp spike must persist before ramping case fans up (0..8s; bypassed >=82°C).</summary>
    public int RampDelaySeconds { get; set; } = 3;
    /// <summary>Sensor identifiers explicitly enabled for custom control (unchecked channels stay on BIOS Auto).</summary>
    public List<string> EnabledChannels { get; set; } = new();
    /// <summary>Optional per-fan overrides (custom name, independent curve, or fixed % for AIO pumps).</summary>
    public Dictionary<string, PcFanChannelOverride> ChannelOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class PcFanChannelInfo
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string DefaultName { get; init; } = "";
    public string Mode { get; init; } = "shared"; // shared | custom-curve | fixed
    public int FixedPct { get; init; } = 75;
    public int Rpm { get; init; }
    public int ControlPercent { get; init; }
    public bool IsControlled { get; init; }
    public bool PossiblePump { get; init; }
}

public sealed class UpscalerDllInfo
{
    public string Kind { get; init; } = "";
    public string Label { get; init; } = "";
    public string FileName { get; init; } = "";
    public string FilePath { get; init; } = "";
    public string Version { get; init; } = "Unknown";
    public double SizeMb { get; init; }
    public bool HasBackup { get; init; }
    public bool IsOutdated { get; init; }
}

public sealed class DiscoveredGame
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Launcher { get; init; } = "steam";
    public string InstallDir { get; init; } = "";
    public string? ExeName { get; init; }
    public double? SizeGb { get; init; }
    public List<string> AntiCheatDetected { get; init; } = new();
    public bool ModSafe => AntiCheatDetected.Count == 0;
    public List<UpscalerDllInfo> Upscalers { get; init; } = new();
}

public sealed class HealthCheckItem
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Category { get; init; } = "";
    public string Status { get; init; } = "optimal"; // optimal | warn | action
    public string CurrentValue { get; init; } = "";
    public string RecommendedValue { get; init; } = "";
    public string Impact { get; init; } = "";
    public string TransparencyNote { get; init; } = "";
    public bool CanAutoFix { get; init; }
    public bool RequiresRestart { get; init; }
    public string? ActionLabel { get; init; }
    public string? ActionUrl { get; init; }
    public string? CopyText { get; init; }
}

public sealed class HealthPillarSummary
{
    public string Name { get; init; } = "";
    public string Status { get; init; } = "optimal"; // optimal | warn | action
    public string Value { get; init; } = "";
    public string Subtext { get; init; } = "";
}

public sealed class HealthAuditReport
{
    public int Score { get; init; }
    public bool HasSnapshot { get; init; }
    public string? SnapshotDate { get; init; }
    public int ShaderCacheMb { get; init; }
    public List<HealthPillarSummary> Pillars { get; init; } = new();
    public List<HealthCheckItem> Items { get; init; } = new();
}

public sealed class OverlayConfig
{
    public string HudHotkey { get; set; } = "F9";
    public string PanelHotkey { get; set; } = "Alt+E";
    public string Position { get; set; } = "top-right"; // top-left | top-right | bottom-left | bottom-right
    public bool DetailedLayout { get; set; } = false; // legacy compat: synced with HudLayout == "card"
    public string HudLayout { get; set; } = ""; // "" -> derives from DetailedLayout; "bar" | "stack" | "card"
    public string HudFontScale { get; set; } = "md"; // "sm" | "md" | "lg"
    public bool ShowFps { get; set; } = true;
    public bool ShowLows { get; set; } = true;
    public bool ShowGpu { get; set; } = true;
    public bool ShowPower { get; set; } = true;
    public bool ShowCpu { get; set; } = true;
    public bool ShowVram { get; set; } = true;
    public bool ShowProfile { get; set; } = false;
    public bool ShowSparkline { get; set; } = false;
    public double Opacity { get; set; } = 1.0; // 1.0 = pure Hardware MPO (zero WS_EX_LAYERED DirectFlip penalty!)

    public string ResolvedLayout => string.IsNullOrWhiteSpace(HudLayout)
        ? (DetailedLayout ? "card" : "bar")
        : HudLayout.Trim().ToLowerInvariant();
}

public sealed class FocusModeConfig
{
    public bool Enabled { get; set; }
    public bool AutoSwitchPowerPlan { get; set; } = true;
    public bool BoostGamePriority { get; set; } = false; // Optional: blocked by EAC/Vanguard on multiplayer titles
    public bool AutoShowCornerHud { get; set; }
    public bool AutoLaunchLosslessScaling { get; set; } = true;
    public bool LsfgCloudBrowserTuning { get; set; }
    public string AutoGpuProfileId { get; set; } = "stock";
    public List<string> CustomExes { get; set; } = new();
}

public sealed class StartupProfileConfig
{
    public bool ApplyOnStartup { get; set; }
    public bool LaunchWithWindows { get; set; }
    public bool StartMinimized { get; set; }
    public string SavedLabel { get; set; } = "Factory Stock";
    public int CoreVfOffsetMhz { get; set; }
    public int MaxClockMhz { get; set; }
    public int PowerLimitW { get; set; }
    public int MemVfOffsetMhz { get; set; }
}

public sealed class AdaptiveGuardConfig
{
    public bool Enabled { get; set; } = true;
    /// <summary>0 = no learned cap yet; >0 = learned rock-solid max Core V/F offset for this GPU silicon.</summary>
    public int LearnedSafeMaxVfOffsetMhz { get; set; }
    public int LearnedSafeMaxMemOffsetMhz { get; set; } = 1000;
    /// <summary>Per-game learned safe Core V/F ceilings (canonical game name -> MHz) for sensitive DX12 engines.</summary>
    public Dictionary<string, int> PerGameSafeMaxVfOffsetMhz { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Cumulative crash-free active minutes per "Game|ProfileId" (>=30m unlocks Proven badge).</summary>
    public Dictionary<string, int> PerGameProvenMinutes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int TotalAutoAdjustments { get; set; }
    public string? LastAdjustmentNote { get; set; }
}

public sealed class ActiveGameInfo
{
    public string Name { get; init; } = "";
    public string ExeName { get; init; } = "";
    public int ProcessId { get; init; }
    public string Launcher { get; init; } = "pc";
    public string Genre { get; init; } = "PC Game";
    public bool ModSafe { get; init; } = true;
    public string? DlssVersion { get; init; }
    public bool HasFsr { get; init; }
    public bool HasXess { get; init; }
    public DateTime DetectedAt { get; init; } = DateTime.Now;
}

public sealed class OptimizationTip
{
    public string Setting { get; init; } = "";
    public string Recommendation { get; init; } = "";
    public string Reason { get; init; } = "";
}

public sealed class GameOptimizationPlan
{
    public string Goal { get; init; } = "balanced"; // max-fps | balanced | best-graphics
    public string GoalLabel { get; init; } = "Balanced";
    public string BottleneckBadge { get; init; } = "READY";
    public string BottleneckSeverity { get; init; } = "ok"; // ok | warn | critical
    public string LiveDiagnosis { get; init; } = "";
    public string RecommendedGpuProfileId { get; init; } = "uv-sweet";
    public string RecommendedGpuProfileName { get; init; } = "Smart Sweet-Spot UV";
    public List<OptimizationTip> Tips { get; init; } = new();
}

public sealed class UeGameConfigInfo
{
    public string FolderKey { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string IniPath { get; init; } = "";
    public bool HasBackup { get; init; }
    public string CurrentSummary { get; init; } = "";
    public int ShadowQuality { get; init; } = -1;
    public int GiQuality { get; init; } = -1;
    public int EffectsQuality { get; init; } = -1;
    public int TextureQuality { get; init; } = -1;
}

public sealed class NvidiaDrsStatus
{
    public bool Available { get; init; }
    public bool DlssTransformerEnabled { get; init; }
    public uint FrameRateLimitFps { get; init; }
    public bool LowLatencyEnabled { get; init; }
    public bool MaxPerfPowerEnabled { get; init; }
    public bool LargeShaderCacheEnabled { get; init; }
    public uint ShaderCacheMaxSizeRaw { get; init; }
    public string ShaderCacheLabel { get; init; } = "Default";
    public int RecommendedVrrCapFps { get; init; }
    public int MonitorMaxHz { get; init; }
}

public sealed class VaultDllEntry
{
    public string Kind { get; init; } = ""; // dlss | dlssg | dlssd | fsr | xess
    public string FileName { get; init; } = "";
    public string Version { get; init; } = "";
    public string VaultPath { get; init; } = "";
    public string SignerName { get; init; } = "";
    public bool IsVerifiedSigned { get; init; }
}

public sealed class GameSessionRecord
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..8];
    public string GameName { get; init; } = "";
    public string GpuProfile { get; init; } = "Stock";
    public DateTime StartedAt { get; init; } = DateTime.Now;
    public DateTime EndedAt { get; init; } = DateTime.Now;
    public int DurationSeconds { get; init; }
    public double AvgFps { get; init; }
    public double OnePercentLowFps { get; init; }
    public double ZeroPointOnePctLowFps { get; init; }
    public double AvgFrametimeMs { get; init; }
    public double AvgGpuTempC { get; init; }
    public int MaxGpuTempC { get; init; }
    public double MaxHotspotC { get; init; }
    public double AvgPowerW { get; init; }
    public double AvgVoltageMv { get; init; }
    public int AvgClockMhz { get; init; }
    public int StutterCount { get; init; }
    public int CpuStutters { get; init; }
    public int GpuStutters { get; init; }
    public int VramStutters { get; init; }
    public double WorstSpikeMs { get; init; }
    public string StutterDiagnosis { get; init; } = "Smooth — no stutters detected";
    /// <summary>24-bucket downsampled FPS timeline across the match (~96 bytes).</summary>
    public List<int> FpsSparkline { get; init; } = new();
    /// <summary>Bucket indices (0..23) where frametime hitches occurred.</summary>
    public List<int> HitchBuckets { get; init; } = new();
    public double EnergyWh => Math.Round(AvgPowerW * (DurationSeconds / 3600.0), 2);
}

public sealed class SiliconCalibrationResult
{
    public bool IsCalibrated { get; set; }
    public string GpuName { get; set; } = "";
    public string SiliconGrade { get; set; } = "Standard"; // Platinum | Gold | Silver | Standard
    public int SafeMaxVfOffsetMhz { get; set; }
    public int RecommendedCapMhz { get; set; }
    public int KneeVoltageMv { get; set; }
    public int StepsCompleted { get; set; }
    public DateTime CalibratedAtUtc { get; set; }
    public string Summary { get; set; } = "";
}

public sealed class PerGameExtraSettings
{
    /// <summary>"" = Keep Current | "auto" | "silent" | "balanced" | "cool"</summary>
    public string FanPreset { get; set; } = "";
    /// <summary>0 = Keep Current / Uncapped, else target FPS cap (e.g. 60, 72, 120, 144, 240).</summary>
    public int FpsCap { get; set; }
    /// <summary>"" = Keep | "off" | "2x" | "3x" | "4x" | "adaptive"</summary>
    public string LsfgMode { get; set; } = "";
    public bool HasAnyOverride =>
        !string.IsNullOrWhiteSpace(FanPreset) ||
        FpsCap > 0 ||
        !string.IsNullOrWhiteSpace(LsfgMode);
}

public sealed class CustomGpuProfile
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "Custom Profile";
    public int CoreVfOffsetMhz { get; set; }
    public int MaxClockMhz { get; set; } // 0 = Uncapped
    public int PowerLimitW { get; set; } // 0 = Default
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

public sealed class GpuPciIdentity
{
    public string DeviceId { get; init; } = "";      // e.g. "10DE:2484"
    public string SubsystemId { get; init; } = "";   // e.g. "3842:3751"
    public string BoardPartner { get; init; } = "";  // e.g. "EVGA", "ASUS", "MSI", "Gigabyte", "NVIDIA"
    public string VbiosVersion { get; init; } = "";  // e.g. "94.04.3A.40.5D"

    public string FormatSummary()
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(BoardPartner)) parts.Add(BoardPartner);
        if (!string.IsNullOrWhiteSpace(DeviceId)) parts.Add($"Device {DeviceId}");
        if (!string.IsNullOrWhiteSpace(SubsystemId)) parts.Add($"Subsys {SubsystemId}");
        if (!string.IsNullOrWhiteSpace(VbiosVersion) && VbiosVersion != "—") parts.Add($"VBIOS {VbiosVersion}");
        return string.Join(" · ", parts);
    }
}

public sealed class DeepGpuTelemetry
{
    public string GpuName { get; init; } = "Unknown GPU";
    public string Architecture { get; init; } = "";
    public string BoardPartner { get; init; } = "—";
    public string PciIds { get; init; } = "—";
    public string VbiosVersion { get; init; } = "—";
    public string DriverVersion { get; init; } = "—";
    public string CudaVersion { get; init; } = "—";
    public string PcieCurrent { get; init; } = "—";
    public string PcieMax { get; init; } = "—";
    public string PerfCapReason { get; init; } = "Idle";
    public string PerfCapSeverity { get; init; } = "idle"; // idle | ok | warn | critical
    public int MemControllerLoadPct { get; init; }
    public int EncoderLoadPct { get; init; }
    public int DecoderLoadPct { get; init; }
    public double PcieTxMbPerSec { get; init; }
    public double PcieRxMbPerSec { get; init; }
    public int SlowdownTempC { get; init; }
    public int ShutdownTempC { get; init; }
    public int MemClockMaxMhz { get; init; }
    public double PowerTdpPct { get; init; }
}

public sealed class RamDimmSpec
{
    public string Slot { get; init; } = "";
    public int SizeGb { get; init; }
    public int SpeedMts { get; init; }
    public string MemoryType { get; init; } = "DDR";
    public string Manufacturer { get; init; } = "";
    public string PartNumber { get; init; } = "";
}

public sealed class SystemHardwareSpecs
{
    public string CpuName { get; init; } = "Unknown CPU";
    public string CpuSocket { get; init; } = "—";
    public int PhysicalCores { get; init; }
    public int LogicalThreads { get; init; }
    public int CpuBaseMhz { get; init; }
    public string CacheSummary { get; init; } = "—";

    public string BoardManufacturer { get; init; } = "—";
    public string BoardProduct { get; init; } = "—";
    public string BiosVendor { get; init; } = "—";
    public string BiosVersion { get; init; } = "—";
    public string BiosDate { get; init; } = "—";

    public int TotalRamGb { get; init; }
    public int RamSpeedMts { get; init; }
    public string RamType { get; init; } = "DDR";
    public List<RamDimmSpec> Dimms { get; init; } = new();
}
