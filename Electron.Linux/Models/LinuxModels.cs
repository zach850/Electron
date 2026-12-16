using System;
using System.Collections.Generic;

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
    public bool ShowFrameGraph { get; set; }
    public int OpacityPct { get; set; } = 85;
    public string ToggleKey { get; set; } = "F9";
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

public sealed class LinuxUeConfigInfo
{
    public string DisplayName { get; init; } = "";
    public string IniPath { get; init; } = "";
    public bool HasBackup { get; init; }
    public string Summary { get; init; } = "";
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

public sealed class LinuxHealthReport
{
    public int Score { get; init; } = 100;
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

public sealed class LinuxAppSettings
{
    public string ActiveProfileId { get; set; } = "stock";
    public List<CustomGpuProfile> CustomProfiles { get; set; } = new();
    public Dictionary<string, string> PerGameProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public FanCurveConfig GpuFanCurve { get; set; } = new();
    public PcFanConfig PcFans { get; set; } = new();
    public MangoHudSettings MangoHud { get; set; } = new();
}
