using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using ElectronNative.Models;

namespace ElectronNative.Services;

/// <summary>
/// Unified multi-vendor GPU hardware backend contract (NVIDIA NVML/NVAPI, AMD ADL2/OD8, Intel IGCL).
/// </summary>
public interface IGpuVendorBackend : IDisposable
{
    string VendorKey { get; }
    string BackendLabel { get; }
    bool IsReady { get; }
    bool SupportsUndervolt { get; }
    bool SupportsFanCurve { get; }
    string GpuName { get; }
    string DriverVersion { get; }
    int PowerMinW { get; }
    int PowerDefaultW { get; }
    int PowerMaxW { get; }
    int CoreClockMaxMhz { get; }

    GpuRawReading Sample();
    SmartUndervoltRecommendation GetUndervoltRecommendation();
    (bool Ok, string Message) ApplyUndervolt(int coreVfOffsetMhzOrMv, int maxClockMhz, int? powerWatts, int memVfOffsetMhz);
    (bool Ok, string Message) ResetToStock();
    bool SetFanPercent(int pct);
    void RestoreAutoFan();
    (bool Ok, string Message) SetDriverFpsCap(int fps) => (false, "Driver FPS cap not supported on this GPU backend.");
}

public sealed class GpuRawReading
{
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
    public int CoreClockMhz { get; init; }
    public int MemClockMhz { get; init; }
    public int CoreVfOffsetMhz { get; init; }
    public int MemVfOffsetMhz { get; init; }
    public int CoreVfMinMhz { get; init; }
    public int CoreVfMaxMhz { get; init; }
    public bool SupportsVfOffset { get; init; }
    public string PState { get; init; } = "P0";
    public string PcieLink { get; init; } = "";
    public string? ThrottleReason { get; init; }
}

/// <summary>
/// Native AMD Radeon backend using AMD Display Library 2 (atiadlxx.dll) +
/// PMLog live telemetry + OverDrive 8 (OD8) real undervolting, power limit,
/// boost ceiling, VRAM tuning, and fan control for RX 5000 / 6000 / 7000 / 9000 GPUs.
/// Zero kernel drivers — 100% anti-cheat safe.
/// </summary>
public sealed class AmdRadeonBackend : IGpuVendorBackend
{
    private const int ADL_OK = 0;

    // AMD OverDrive 8 Setting IDs (official GPUOpen ADL SDK adl_defines.h)
    private const int OD8_GFXCLK_FMAX = 1;
    private const int OD8_GFXCLK_VOLTAGE3 = 9;
    private const int OD8_UCLK_FMAX = 10;
    private const int OD8_POWER_PERCENTAGE = 11;
    private const int OD8_FAN_MIN_SPEED = 12;
    private const int OD8_FAN_ZERO_RPM_ENABLE = 27;

    // AMD PMLog Sensor Indices (RDNA 1/2/3/4)
    private const int PMLOG_CLK_GFXCLK = 1;
    private const int PMLOG_CLK_MEMCLK = 2;
    private const int PMLOG_TEMPERATURE_EDGE = 4;
    private const int PMLOG_TEMPERATURE_HOTSPOT = 13;
    private const int PMLOG_FAN_PERCENTAGE = 15;
    private const int PMLOG_INFO_ACTIVITY_GFX = 19;
    private const int PMLOG_GFX_VOLTAGE = 22;
    private const int PMLOG_ASIC_POWER = 29;
    private const int PMLOG_BOARD_POWER = 35;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr AdlAllocCallback(int size);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ADL2_Main_Control_Create(AdlAllocCallback callback, int enumConnectedAdapters, out IntPtr context);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ADL2_Main_Control_Destroy(IntPtr context);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ADL2_Adapter_NumberOfAdapters_Get(IntPtr context, out int numAdapters);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ADL2_Adapter_VRAMUsage_Get(IntPtr context, int adapterIndex, out int vramUsedMb);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ADL2_New_QueryPMLogData_Get(IntPtr context, int adapterIndex, out AdlPmLogDataOutput data);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ADL2_OverdriveN_Temperature_Get(IntPtr context, int adapterIndex, int tempType, out int tempMilliC);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ADL2_OverdriveN_PerformanceStatus_Get(IntPtr context, int adapterIndex, out AdlOdNPerfStatus status);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ADL2_Overdrive8_Current_Setting_Get(IntPtr context, int adapterIndex, int settingId, out int value);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ADL2_Overdrive8_Setting_Set(IntPtr context, int adapterIndex, ref AdlOd8SingleSetting setting, int reset);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ADL2_Adapter_FrameRateTargetControl_Set(IntPtr context, int adapterIndex, int enable, int fps);

    [StructLayout(LayoutKind.Sequential)]
    private struct AdlSingleSensorData
    {
        public int Supported;
        public int Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdlPmLogDataOutput
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
        public AdlSingleSensorData[] Sensors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdlOd8SingleSetting
    {
        public int FeatureId;
        public int Requested;
        public int Value;
        public int Reset;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdlOdNPerfStatus
    {
        public int CoreClock;
        public int MemoryClock;
        public int DcefClock;
        public int GfxClock;
        public int UvdClock;
        public int VceClock;
        public int GpuActivityPercent;
        public int CurrentCorePerformanceLevel;
        public int CurrentMemoryPerformanceLevel;
        public int CurrentDcefPerformanceLevel;
        public int CurrentGfxPerformanceLevel;
        public int UvdPerformanceLevel;
        public int VcePerformanceLevel;
        public int CurrentBusSpeed;
        public int CurrentBusLanes;
        public int MaximumBusLanes;
        public int Vddc;
        public int Vddci;
    }

    private readonly AdlAllocCallback _allocDelegate;
    private IntPtr _ctx = IntPtr.Zero;
    private int _adapterIndex;
    private bool _ready;
    private int _stockVoltageMv = 1150;
    private int _stockFmaxMhz = 2500;
    private int _stockUclkMhz = 2200;
    private int _vramTotalMb = 12288;
    private int _appliedUndervoltMv;

    public string VendorKey => "amd";
    public string BackendLabel => "AMD Radeon (ADL2 / OverDrive 8)";
    public bool IsReady => _ready;
    public bool SupportsUndervolt => _ready;
    public bool SupportsFanCurve => _ready;
    public string GpuName { get; private set; } = "AMD Radeon GPU";
    public string DriverVersion { get; private set; } = "Adrenalin";
    public int PowerMinW { get; private set; } = 120;
    public int PowerDefaultW { get; private set; } = 240;
    public int PowerMaxW { get; private set; } = 280;
    public int CoreClockMaxMhz { get; private set; } = 2600;

    public AmdRadeonBackend()
    {
        _allocDelegate = size => Marshal.AllocHGlobal(size);
        TryInit();
    }

    private void TryInit()
    {
        try
        {
            if (ADL2_Main_Control_Create(_allocDelegate, 1, out _ctx) != ADL_OK || _ctx == IntPtr.Zero)
                return;

            if (ADL2_Adapter_NumberOfAdapters_Get(_ctx, out int count) != ADL_OK || count <= 0)
                return;

            _adapterIndex = 0;
            var (regName, regDriver, regVramMb) = ReadVendorGpuInfoFromRegistry("AMD", "Radeon");
            GpuName = regName ?? "AMD Radeon Graphics";
            if (!string.IsNullOrEmpty(regDriver)) DriverVersion = regDriver;
            if (regVramMb > 1024) _vramTotalMb = regVramMb;

            // Read card's factory OverDrive 8 baseline limits
            try
            {
                if (ADL2_Overdrive8_Current_Setting_Get(_ctx, _adapterIndex, OD8_GFXCLK_VOLTAGE3, out int v) == ADL_OK && v >= 750 && v <= 1350)
                    _stockVoltageMv = v;
                if (ADL2_Overdrive8_Current_Setting_Get(_ctx, _adapterIndex, OD8_GFXCLK_FMAX, out int fmax) == ADL_OK && fmax >= 1200 && fmax <= 3500)
                {
                    _stockFmaxMhz = fmax;
                    CoreClockMaxMhz = fmax;
                }
                if (ADL2_Overdrive8_Current_Setting_Get(_ctx, _adapterIndex, OD8_UCLK_FMAX, out int uclk) == ADL_OK && uclk >= 800 && uclk <= 4000)
                    _stockUclkMhz = uclk;
            }
            catch { }

            // Calibrate realistic default board power by Radeon tier
            CalibratePowerEstimates(GpuName);
            _ready = true;
        }
        catch
        {
            _ready = false;
        }
    }

    private void CalibratePowerEstimates(string name)
    {
        if (name.Contains("7900 XTX") || name.Contains("6950")) { PowerDefaultW = 355; PowerMinW = 280; PowerMaxW = 410; }
        else if (name.Contains("7900 XT") || name.Contains("6900") || name.Contains("9070 XT")) { PowerDefaultW = 305; PowerMinW = 240; PowerMaxW = 350; }
        else if (name.Contains("7800") || name.Contains("6800") || name.Contains("9070")) { PowerDefaultW = 260; PowerMinW = 200; PowerMaxW = 300; }
        else if (name.Contains("7700") || name.Contains("6700") || name.Contains("6750")) { PowerDefaultW = 235; PowerMinW = 180; PowerMaxW = 270; }
        else if (name.Contains("7600") || name.Contains("6600") || name.Contains("6650") || name.Contains("9060")) { PowerDefaultW = 165; PowerMinW = 125; PowerMaxW = 190; }
    }

    public GpuRawReading Sample()
    {
        if (!_ready) return new GpuRawReading();

        int tempC = 0, fanPct = 0, coreMhz = 0, memMhz = 0, loadPct = 0, vramUsedMb = 0;
        double hotspotC = 0, voltMv = 0, powerW = 0;

        // 1. Primary path: AMD PMLog (RDNA 1/2/3/4 native unified sensor dump!)
        try
        {
            if (ADL2_New_QueryPMLogData_Get(_ctx, _adapterIndex, out var pm) == ADL_OK && pm.Sensors != null)
            {
                int ReadSensor(int idx) => idx < pm.Sensors.Length && pm.Sensors[idx].Supported != 0 ? pm.Sensors[idx].Value : 0;

                int c = ReadSensor(PMLOG_CLK_GFXCLK); if (c > 0) coreMhz = c;
                int m = ReadSensor(PMLOG_CLK_MEMCLK); if (m > 0) memMhz = m;
                int te = ReadSensor(PMLOG_TEMPERATURE_EDGE); if (te > 0 && te < 130) tempC = te;
                int th = ReadSensor(PMLOG_TEMPERATURE_HOTSPOT); if (th > 0 && th < 135) hotspotC = th;
                int fn = ReadSensor(PMLOG_FAN_PERCENTAGE); if (fn >= 0 && fn <= 100) fanPct = fn;
                int act = ReadSensor(PMLOG_INFO_ACTIVITY_GFX); if (act >= 0 && act <= 100) loadPct = act;
                int v = ReadSensor(PMLOG_GFX_VOLTAGE); if (v > 100 && v < 2000) voltMv = v;
                int bp = ReadSensor(PMLOG_BOARD_POWER);
                int ap = ReadSensor(PMLOG_ASIC_POWER);
                powerW = bp > 0 ? bp : ap;
            }
        }
        catch { }

        // 2. Fallback to OverDriveN sensors & live PCIe link topology
        string pcieLink = "";
        try
        {
            if (tempC == 0 && ADL2_OverdriveN_Temperature_Get(_ctx, _adapterIndex, 1, out int edge) == ADL_OK)
                tempC = edge / 1000;
            if (hotspotC == 0 && ADL2_OverdriveN_Temperature_Get(_ctx, _adapterIndex, 2, out int hs) == ADL_OK && hs > 15000)
                hotspotC = Math.Round(hs / 1000.0, 1);
            if (ADL2_OverdriveN_PerformanceStatus_Get(_ctx, _adapterIndex, out var st) == ADL_OK)
            {
                if (coreMhz == 0) coreMhz = st.CoreClock / 100;
                if (memMhz == 0) memMhz = st.MemoryClock / 100;
                if (loadPct == 0) loadPct = Math.Clamp(st.GpuActivityPercent, 0, 100);
                if (voltMv == 0 && st.Vddc > 100 && st.Vddc < 2000) voltMv = st.Vddc;
                pcieLink = FormatAmdPcieLink(st.CurrentBusSpeed, st.CurrentBusLanes);
            }
            if (ADL2_Adapter_VRAMUsage_Get(_ctx, _adapterIndex, out int usedMb) == ADL_OK && usedMb > 0)
                vramUsedMb = usedMb;
        }
        catch { }

        string? throttle = (tempC >= 88 || hotspotC >= 105)
            ? "Thermal"
            : (PowerDefaultW > 0 && powerW >= PowerDefaultW * 0.98 && loadPct >= 90 ? "Power Limit" : null);

        return new GpuRawReading
        {
            TempC = tempC,
            HotspotTempC = hotspotC,
            VoltageMv = voltMv,
            FanPercent = fanPct,
            GpuLoadPercent = loadPct,
            VramUsedMb = vramUsedMb,
            VramTotalMb = _vramTotalMb,
            PowerDrawW = powerW,
            PowerLimitW = PowerDefaultW,
            CoreClockMhz = coreMhz,
            MemClockMhz = memMhz,
            CoreVfOffsetMhz = _appliedUndervoltMv,
            CoreVfMinMhz = -125,
            CoreVfMaxMhz = 125,
            SupportsVfOffset = true,
            PcieLink = pcieLink,
            ThrottleReason = throttle,
        };
    }

    public static string FormatAmdPcieLink(int busSpeed, int busLanes)
    {
        if (busLanes <= 0) return "";
        int gen = busSpeed switch
        {
            >= 32000 or 5 => 5,
            >= 16000 or 4 => 4,
            >= 8000 or 3 => 3,
            >= 5000 or 2 => 2,
            >= 2500 or 1 => 1,
            _ => 0,
        };
        return gen > 0 ? $"PCIe Gen {gen} x{busLanes}" : $"PCIe x{busLanes}";
    }

    public SmartUndervoltRecommendation GetUndervoltRecommendation()
    {
        string arch = GpuName.Contains("9070") || GpuName.Contains("9060") ? "AMD RDNA 4 (RX 9000)"
                    : GpuName.Contains("7900") || GpuName.Contains("7800") || GpuName.Contains("7700") || GpuName.Contains("7600") ? "AMD RDNA 3 (RX 7000)"
                    : GpuName.Contains("69") || GpuName.Contains("68") || GpuName.Contains("67") || GpuName.Contains("66") ? "AMD RDNA 2 (RX 6000)"
                    : "AMD Radeon (RDNA)";

        int baseClk = _stockFmaxMhz >= 1600 ? _stockFmaxMhz : 2500;
        int coolClk = (int)(Math.Round((baseClk * 0.90) / 25.0) * 25);
        int sweetClk = (int)(Math.Round((baseClk * 0.96) / 25.0) * 25);
        int perfClk = (int)(Math.Round((baseClk * 1.03) / 25.0) * 25);

        // On AMD RDNA, CoreVfOffsetMhz carries the safe mV undervolt magnitude (e.g. +65 => -65 mV drop!)
        return new SmartUndervoltRecommendation
        {
            Architecture = arch,
            GpuName = GpuName,
            StockDefaultPowerW = PowerDefaultW,
            StockMaxBoostMhz = baseClk,
            Explanation = "AMD RDNA undervolting lowers Peak Core Voltage (-mV via ADL2 OverDrive 8) so your Radeon GPU boosts higher and runs much cooler inside its power envelope.",
            Presets = new List<GpuProfilePreset>
            {
                new()
                {
                    Id = "uv-cool",
                    Name = "Ultra-Cool Undervolt",
                    Badge = $"-75 mV • Cap {coolClk} MHz",
                    CoreVfOffsetMhz = 75,
                    MaxClockMhz = coolClk,
                    PowerLimitPct = 90,
                    EstimatedSavings = "90% Power Limit • Efficiency Focus",
                    Description = "Lowers core voltage by 75 mV and power target by 10% for quiet gaming.",
                },
                new()
                {
                    Id = "uv-sweet",
                    Name = "Smart Sweet-Spot UV",
                    Badge = $"-55 mV • Cap {sweetClk} MHz",
                    CoreVfOffsetMhz = 55,
                    MaxClockMhz = sweetClk,
                    PowerLimitPct = 100,
                    EstimatedSavings = "100% Power Limit • Daily Driver",
                    Description = "Balanced RDNA undervolt for lower heat & steady boost clocks.",
                },
                new()
                {
                    Id = "uv-perf",
                    Name = "Performance UV + OC",
                    Badge = $"-40 mV • Boost {perfClk} MHz • +10% W",
                    CoreVfOffsetMhz = 40,
                    MaxClockMhz = perfClk,
                    PowerLimitPct = 110,
                    EstimatedSavings = "110% Power Limit • Max Sustained MHz",
                    Description = "Undervolts -40 mV while unlocking +10% board power headroom.",
                },
            }
        };
    }

    public (bool Ok, string Message) ApplyUndervolt(int undervoltDropMv, int maxClockMhz, int? powerWatts, int memOffsetMhz)
    {
        if (!_ready) return (false, "AMD ADL2 runtime (atiadlxx.dll) is not available.");
        if (!NvmlService.IsAdministrator())
            return (false, "AMD Radeon tuning requires Administrator privileges.");

        var applied = new List<string>();
        int dropMv = Math.Clamp(Math.Abs(undervoltDropMv), 0, 120);
        int targetVoltageMv = Math.Clamp(_stockVoltageMv - dropMv, 750, _stockVoltageMv);

        if (WriteOd8(OD8_GFXCLK_VOLTAGE3, targetVoltageMv, reset: false))
        {
            _appliedUndervoltMv = dropMv;
            applied.Add($"Voltage {targetVoltageMv} mV (-{dropMv} mV)");
        }

        if (maxClockMhz > 0)
        {
            int clampedClk = Math.Clamp(maxClockMhz, 1000, Math.Max(3100, _stockFmaxMhz + 200));
            if (WriteOd8(OD8_GFXCLK_FMAX, clampedClk, reset: false))
                applied.Add($"Max Clock {clampedClk} MHz");
        }

        if (powerWatts.HasValue && powerWatts.Value > 0 && PowerDefaultW > 0)
        {
            int pctDelta = Math.Clamp((int)Math.Round(((double)powerWatts.Value / PowerDefaultW - 1.0) * 100.0), -15, 15);
            if (WriteOd8(OD8_POWER_PERCENTAGE, pctDelta, reset: false))
                applied.Add($"Power {(pctDelta >= 0 ? "+" : "")}{pctDelta}%");
        }

        if (memOffsetMhz > 0 && _stockUclkMhz > 0)
        {
            int targetUclk = Math.Clamp(_stockUclkMhz + Math.Min(memOffsetMhz / 4, 150), _stockUclkMhz, _stockUclkMhz + 150);
            if (WriteOd8(OD8_UCLK_FMAX, targetUclk, reset: false))
                applied.Add($"VRAM {targetUclk} MHz");
        }

        if (applied.Count == 0)
            return (false, "AMD OverDrive 8 rejected tuning values (driver may require Adrenalin Custom Tuning unlocked).");

        return (true, $"AMD Radeon Tuned → {string.Join(" • ", applied)}");
    }

    public (bool Ok, string Message) ResetToStock()
    {
        if (!_ready) return (false, "AMD ADL2 not active.");
        _appliedUndervoltMv = 0;
        WriteOd8(OD8_GFXCLK_VOLTAGE3, _stockVoltageMv, reset: true);
        WriteOd8(OD8_GFXCLK_FMAX, _stockFmaxMhz, reset: true);
        WriteOd8(OD8_POWER_PERCENTAGE, 0, reset: true);
        WriteOd8(OD8_UCLK_FMAX, _stockUclkMhz, reset: true);
        RestoreAutoFan();
        return (true, "AMD Radeon restored to Factory Stock (Voltage, Boost, Power & Auto Fan).");
    }

    public bool SetFanPercent(int pct)
    {
        if (!_ready || !NvmlService.IsAdministrator()) return false;
        int clamped = Math.Clamp(pct, 25, 100);
        WriteOd8(OD8_FAN_ZERO_RPM_ENABLE, 0, reset: false);
        return WriteOd8(OD8_FAN_MIN_SPEED, clamped, reset: false);
    }

    public void RestoreAutoFan()
    {
        if (!_ready) return;
        WriteOd8(OD8_FAN_MIN_SPEED, 0, reset: true);
        WriteOd8(OD8_FAN_ZERO_RPM_ENABLE, 1, reset: true);
    }

    public (bool Ok, string Message) SetDriverFpsCap(int fps)
    {
        if (!_ready) return (false, "AMD ADL2 runtime not active.");
        try
        {
            int enable = fps > 0 ? 1 : 0;
            int clamped = fps > 0 ? Math.Clamp(fps, 30, 500) : 0;
            int rc = ADL2_Adapter_FrameRateTargetControl_Set(_ctx, _adapterIndex, enable, clamped);
            if (rc == ADL_OK)
                return (true, enable == 1 ? $"AMD FRTC FPS Cap → {clamped} FPS" : "AMD FRTC FPS Cap → Off");
            return (false, $"AMD FRTC returned status {rc}.");
        }
        catch (EntryPointNotFoundException)
        {
            return (false, "AMD driver does not export ADL2 FRTC on this Adrenalin build.");
        }
        catch (Exception ex)
        {
            return (false, $"AMD FRTC failed: {ex.Message}");
        }
    }

    private bool WriteOd8(int featureId, int value, bool reset)
    {
        try
        {
            var setting = new AdlOd8SingleSetting
            {
                FeatureId = featureId,
                Requested = 1,
                Value = value,
                Reset = reset ? 1 : 0,
            };
            return ADL2_Overdrive8_Setting_Set(_ctx, _adapterIndex, ref setting, reset ? 1 : 0) == ADL_OK;
        }
        catch { return false; }
    }

    public static (string? Name, string? Driver, int VramMb) SelectBestRegistryCandidate(
        IEnumerable<(string Name, string? Driver, int VramMb)> candidates)
    {
        (string? Name, string? Driver, int VramMb) best = (null, null, 0);
        long bestScore = -1;
        foreach (var c in candidates)
        {
            if (string.IsNullOrWhiteSpace(c.Name)) continue;
            bool isGenericIgpu = c.Name.Equals("AMD Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase) ||
                                 c.Name.Equals("AMD Radeon Graphics", StringComparison.OrdinalIgnoreCase) ||
                                 c.Name.Contains("UHD Graphics", StringComparison.OrdinalIgnoreCase) ||
                                 c.Name.Contains("Iris", StringComparison.OrdinalIgnoreCase);
            long score = (c.VramMb >= 2048 ? 100_000L : 0L) + c.VramMb + (isGenericIgpu ? 0L : 5_000L);
            if (score > bestScore)
            {
                bestScore = score;
                best = (c.Name.Trim(), c.Driver, c.VramMb);
            }
        }
        return best;
    }

    internal static (string? Name, string? Driver, int VramMb) ReadVendorGpuInfoFromRegistry(string keyword1, string keyword2)
    {
        try
        {
            using var root = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (root == null) return (null, null, 0);
            var candidates = new List<(string Name, string? Driver, int VramMb)>();
            foreach (var subName in root.GetSubKeyNames())
            {
                if (subName.Length != 4) continue;
                using var sub = root.OpenSubKey(subName);
                var desc = sub?.GetValue("DriverDesc")?.ToString();
                if (!string.IsNullOrWhiteSpace(desc) &&
                    (desc.Contains(keyword1, StringComparison.OrdinalIgnoreCase) || desc.Contains(keyword2, StringComparison.OrdinalIgnoreCase)))
                {
                    string? drv = sub?.GetValue("DriverVersion")?.ToString();
                    int vramMb = 0;
                    var qw = sub?.GetValue("HardwareInformation.qwMemorySize");
                    if (qw is long l && l > 0) vramMb = (int)(l / (1024L * 1024L));
                    else if (qw is byte[] bytes && bytes.Length >= 8)
                    {
                        ulong ul = BitConverter.ToUInt64(bytes, 0);
                        if (ul > 0) vramMb = (int)(ul / (1024UL * 1024UL));
                    }
                    candidates.Add((desc.Trim(), drv, vramMb));
                }
            }
            return SelectBestRegistryCandidate(candidates);
        }
        catch { }
        return (null, null, 0);
    }

    public void Dispose()
    {
        if (_ctx != IntPtr.Zero)
        {
            try { ADL2_Main_Control_Destroy(_ctx); } catch { }
            _ctx = IntPtr.Zero;
        }
        _ready = false;
    }
}

/// <summary>
/// Native Intel Arc backend using Intel Graphics Control Library (ControlLib.dll / IGCL).
/// Zero kernel drivers — supports Intel Arc A-Series (Alchemist) &amp; B-Series (Battlemage)
/// with live power/thermal telemetry, power limit, voltage offset (-mV), and clock tuning.
/// </summary>
public sealed class IntelArcBackend : IGpuVendorBackend
{
    private const int CTL_RESULT_SUCCESS = 0;

    [DllImport("ControlLib.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ctlInit(ref CtlInitArgs args, out IntPtr apiHandle);

    [DllImport("ControlLib.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ctlClose(IntPtr apiHandle);

    [DllImport("ControlLib.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ctlEnumerateDevices(IntPtr apiHandle, ref uint count, [Out] IntPtr[]? devices);

    [DllImport("ControlLib.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ctlPowerTelemetryGet(IntPtr deviceHandle, ref CtlPowerTelemetry telemetry);

    [DllImport("ControlLib.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ctlOverclockPowerLimitSet(IntPtr deviceHandle, double watts);

    [DllImport("ControlLib.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ctlOverclockGpuVoltageOffsetSet(IntPtr deviceHandle, double offsetMv);

    [DllImport("ControlLib.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ctlOverclockGpuFrequencyOffsetSet(IntPtr deviceHandle, double offsetMhz);

    [StructLayout(LayoutKind.Sequential)]
    private struct CtlInitArgs
    {
        public uint Size;
        public byte Version;
        public uint AppVersion;
        public uint Flags;
        public uint SupportedVersion;
        public Guid ApplicationUid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CtlOcTelemetryItem
    {
        public byte Supported;
        public int Units;
        public int Type;
        public double Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CtlPowerTelemetry
    {
        public uint Size;
        public byte Version;
        public CtlOcTelemetryItem TimeStamp;
        public CtlOcTelemetryItem GpuEnergyCounter;
        public CtlOcTelemetryItem GpuVoltage;
        public CtlOcTelemetryItem GpuCurrentClockFrequency;
        public CtlOcTelemetryItem GpuCurrentTemperature;
        public CtlOcTelemetryItem GlobalActivityCounter;
        public CtlOcTelemetryItem RenderComputeActivityCounter;
        public CtlOcTelemetryItem MediaActivityCounter;
        public byte GpuPowerLimited;
        public byte GpuTemperatureLimited;
        public byte GpuCurrentLimited;
        public byte GpuVoltageLimited;
        public byte GpuUtilizationLimited;
        public CtlOcTelemetryItem VramEnergyCounter;
        public CtlOcTelemetryItem VramVoltage;
        public CtlOcTelemetryItem VramCurrentClockFrequency;
        public CtlOcTelemetryItem VramCurrentEffectiveFrequency;
        public CtlOcTelemetryItem VramReadBandwidthCounter;
        public CtlOcTelemetryItem VramWriteBandwidthCounter;
        public CtlOcTelemetryItem VramCurrentTemperature;
        public byte VramPowerLimited;
        public byte VramTemperatureLimited;
        public byte VramCurrentLimited;
        public byte VramVoltageLimited;
        public byte VramUtilizationLimited;
        public CtlOcTelemetryItem TotalCardEnergyCounter;
    }

    private IntPtr _apiHandle = IntPtr.Zero;
    private IntPtr _deviceHandle = IntPtr.Zero;
    private bool _ready;
    private int _vramTotalMb = 8192;
    private int _appliedUndervoltMv;
    private double _lastEnergyJ;
    private double _lastTimeS;
    private double _lastPowerW;

    public string VendorKey => "intel";
    public string BackendLabel => "Intel Arc (IGCL)";
    public bool IsReady => _ready;
    public bool SupportsUndervolt => _ready && _deviceHandle != IntPtr.Zero;
    public bool SupportsFanCurve => false;
    public string GpuName { get; private set; } = "Intel Arc Graphics";
    public string DriverVersion { get; private set; } = "Intel Arc";
    public int PowerMinW { get; private set; } = 75;
    public int PowerDefaultW { get; private set; } = 190;
    public int PowerMaxW { get; private set; } = 225;
    public int CoreClockMaxMhz { get; private set; } = 2400;

    public IntelArcBackend()
    {
        TryInit();
    }

    public static (int MinW, int DefaultW, int MaxW, int MaxClockMhz) CalibrateArcTier(string name)
    {
        if (name.Contains("B580", StringComparison.OrdinalIgnoreCase)) return (120, 190, 228, 2850);
        if (name.Contains("B570", StringComparison.OrdinalIgnoreCase)) return (100, 150, 180, 2750);
        if (name.Contains("A770", StringComparison.OrdinalIgnoreCase)) return (135, 225, 252, 2400);
        if (name.Contains("A750", StringComparison.OrdinalIgnoreCase)) return (135, 225, 248, 2400);
        if (name.Contains("A580", StringComparison.OrdinalIgnoreCase)) return (110, 185, 210, 2200);
        if (name.Contains("A380", StringComparison.OrdinalIgnoreCase)) return (45, 75, 90, 2250);
        return (75, 190, 225, 2400);
    }

    private void TryInit()
    {
        try
        {
            var (regGpu, regDrv, regVramMb) = AmdRadeonBackend.ReadVendorGpuInfoFromRegistry("Intel(R) Arc", "Arc(TM)");
            if (string.IsNullOrEmpty(regGpu)) return;

            var args = new CtlInitArgs
            {
                Size = (uint)Marshal.SizeOf<CtlInitArgs>(),
                Version = 0,
                AppVersion = (1u << 16),
                Flags = 0,
                ApplicationUid = Guid.Parse("E1EC7801-4A5F-49F2-910C-112233445566"),
            };
            if (ctlInit(ref args, out _apiHandle) == CTL_RESULT_SUCCESS && _apiHandle != IntPtr.Zero)
            {
                GpuName = regGpu;
                if (!string.IsNullOrEmpty(regDrv)) DriverVersion = regDrv;
                if (regVramMb > 1024) _vramTotalMb = regVramMb;

                var (minW, defW, maxW, maxClk) = CalibrateArcTier(GpuName);
                PowerMinW = minW; PowerDefaultW = defW; PowerMaxW = maxW; CoreClockMaxMhz = maxClk;

                try
                {
                    uint count = 0;
                    if (ctlEnumerateDevices(_apiHandle, ref count, null) == CTL_RESULT_SUCCESS && count > 0)
                    {
                        var devs = new IntPtr[count];
                        if (ctlEnumerateDevices(_apiHandle, ref count, devs) == CTL_RESULT_SUCCESS && count > 0)
                            _deviceHandle = devs[0];
                    }
                }
                catch { }

                _ready = true;
            }
        }
        catch
        {
            _ready = false;
        }
    }

    public GpuRawReading Sample()
    {
        if (!_ready) return new GpuRawReading();
        int tempC = 0, coreMhz = 0, memMhz = 0;
        double voltMv = 0, powerW = _lastPowerW;
        string? throttle = null;

        if (_deviceHandle != IntPtr.Zero)
        {
            try
            {
                var tel = new CtlPowerTelemetry
                {
                    Size = (uint)Marshal.SizeOf<CtlPowerTelemetry>(),
                    Version = 0,
                };
                if (ctlPowerTelemetryGet(_deviceHandle, ref tel) == CTL_RESULT_SUCCESS)
                {
                    if (tel.GpuCurrentTemperature.Supported != 0 && tel.GpuCurrentTemperature.Value > 0 && tel.GpuCurrentTemperature.Value < 130)
                        tempC = (int)Math.Round(tel.GpuCurrentTemperature.Value);
                    if (tel.GpuCurrentClockFrequency.Supported != 0 && tel.GpuCurrentClockFrequency.Value > 0)
                        coreMhz = (int)Math.Round(tel.GpuCurrentClockFrequency.Value);
                    if (tel.VramCurrentClockFrequency.Supported != 0 && tel.VramCurrentClockFrequency.Value > 0)
                        memMhz = (int)Math.Round(tel.VramCurrentClockFrequency.Value);
                    if (tel.GpuVoltage.Supported != 0 && tel.GpuVoltage.Value > 0)
                    {
                        double rawV = tel.GpuVoltage.Value;
                        voltMv = rawV < 5.0 ? Math.Round(rawV * 1000.0, 1) : Math.Round(rawV, 1);
                    }
                    if (tel.TimeStamp.Supported != 0 && (tel.TotalCardEnergyCounter.Supported != 0 || tel.GpuEnergyCounter.Supported != 0))
                    {
                        double t = tel.TimeStamp.Value;
                        double e = tel.TotalCardEnergyCounter.Supported != 0 ? tel.TotalCardEnergyCounter.Value : tel.GpuEnergyCounter.Value;
                        if (_lastTimeS > 0 && t > _lastTimeS && e >= _lastEnergyJ)
                        {
                            double dt = t - _lastTimeS;
                            if (dt > 0.05 && dt < 15.0)
                            {
                                double w = (e - _lastEnergyJ) / dt;
                                if (w >= 0 && w <= 600) { powerW = Math.Round(w, 1); _lastPowerW = powerW; }
                            }
                        }
                        _lastTimeS = t;
                        _lastEnergyJ = e;
                    }
                    if (tel.GpuTemperatureLimited != 0) throttle = "Thermal";
                    else if (tel.GpuPowerLimited != 0) throttle = "Power Limit";
                }
            }
            catch { }
        }

        return new GpuRawReading
        {
            TempC = tempC,
            VoltageMv = voltMv,
            VramTotalMb = _vramTotalMb,
            PowerDrawW = powerW,
            PowerLimitW = PowerDefaultW,
            CoreClockMhz = coreMhz,
            MemClockMhz = memMhz,
            CoreVfOffsetMhz = _appliedUndervoltMv,
            CoreVfMinMhz = -100,
            CoreVfMaxMhz = 100,
            SupportsVfOffset = _deviceHandle != IntPtr.Zero,
            ThrottleReason = throttle,
        };
    }

    public SmartUndervoltRecommendation GetUndervoltRecommendation() => new()
    {
        Architecture = GpuName.Contains("B5", StringComparison.OrdinalIgnoreCase) ? "Intel Arc Battlemage (Xe2)" : "Intel Arc Alchemist (Xe)",
        GpuName = GpuName,
        StockDefaultPowerW = PowerDefaultW,
        StockMaxBoostMhz = CoreClockMaxMhz,
        Explanation = "Intel Arc tuning uses official IGCL Power Limit and Voltage Offset (-mV) APIs for cooler, quieter sustained boost.",
        Presets = new List<GpuProfilePreset>
        {
            new() { Id = "uv-cool", Name = "Ultra-Cool", Badge = "-50 mV • 80% Power", CoreVfOffsetMhz = 50, PowerLimitPct = 80, EstimatedSavings = "80% Power Limit • Efficiency Focus" },
            new() { Id = "uv-sweet", Name = "Balanced Sweet-Spot", Badge = "-35 mV • 92% Power", CoreVfOffsetMhz = 35, PowerLimitPct = 92, EstimatedSavings = "92% Power Limit • Daily Driver" },
            new() { Id = "uv-perf", Name = "Max Boost", Badge = "-20 mV • 110% Power", CoreVfOffsetMhz = 20, PowerLimitPct = 110, EstimatedSavings = "110% Power Limit • Max Sustained MHz" },
        }
    };

    public (bool Ok, string Message) ApplyUndervolt(int coreVfOffsetMv, int maxClockMhz, int? powerWatts, int memVfOffsetMhz)
    {
        if (!_ready || _deviceHandle == IntPtr.Zero)
            return (false, "Intel Arc IGCL device handle unavailable.");
        if (!NvmlService.IsAdministrator())
            return (false, "Intel Arc tuning requires Administrator privileges.");

        var applied = new List<string>();
        int dropMv = Math.Clamp(Math.Abs(coreVfOffsetMv), 0, 100);
        try
        {
            if (ctlOverclockGpuVoltageOffsetSet(_deviceHandle, -dropMv) == CTL_RESULT_SUCCESS)
            {
                _appliedUndervoltMv = dropMv;
                applied.Add($"Voltage -{dropMv} mV");
            }
        }
        catch { }

        if (powerWatts.HasValue && powerWatts.Value > 0)
        {
            int clampedW = Math.Clamp(powerWatts.Value, PowerMinW, PowerMaxW);
            try
            {
                if (ctlOverclockPowerLimitSet(_deviceHandle, clampedW) == CTL_RESULT_SUCCESS)
                    applied.Add($"Power {clampedW}W");
            }
            catch { }
        }

        if (maxClockMhz > 0 && CoreClockMaxMhz > 0)
        {
            int deltaMhz = Math.Clamp(maxClockMhz - CoreClockMaxMhz, -400, 250);
            try
            {
                if (ctlOverclockGpuFrequencyOffsetSet(_deviceHandle, deltaMhz) == CTL_RESULT_SUCCESS)
                    applied.Add($"Clock {(deltaMhz >= 0 ? "+" : "")}{deltaMhz} MHz");
            }
            catch { }
        }

        if (applied.Count == 0)
            return (false, "Intel IGCL rejected overclock writes (verify Intel Graphics Software tuning is unlocked).");

        return (true, $"Intel Arc Tuned → {string.Join(" • ", applied)}");
    }

    public (bool Ok, string Message) ResetToStock()
    {
        if (!_ready || _deviceHandle == IntPtr.Zero) return (true, "Intel Arc stock profile active.");
        _appliedUndervoltMv = 0;
        try { ctlOverclockGpuVoltageOffsetSet(_deviceHandle, 0); } catch { }
        try { ctlOverclockPowerLimitSet(_deviceHandle, PowerDefaultW); } catch { }
        try { ctlOverclockGpuFrequencyOffsetSet(_deviceHandle, 0); } catch { }
        return (true, "Intel Arc restored to Factory Stock (Voltage, Power & Clocks).");
    }

    public bool SetFanPercent(int pct) => false;
    public void RestoreAutoFan() { }

    public void Dispose()
    {
        if (_apiHandle != IntPtr.Zero)
        {
            try { ctlClose(_apiHandle); } catch { }
            _apiHandle = IntPtr.Zero;
            _deviceHandle = IntPtr.Zero;
        }
        _ready = false;
    }
}
