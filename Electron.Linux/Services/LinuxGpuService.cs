using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using ElectronLinux.Models;

namespace ElectronLinux.Services;

/// <summary>
/// Native Linux GPU telemetry, 4-profile + custom undervolting/power tuning, and GPU fan curve engine.
/// Supports NVIDIA (libnvidia-ml.so.1) AND AMD Radeon / Intel Arc (/sys/class/drm + hwmon sysfs)
/// with zero third-party daemons and guaranteed factory BIOS restore on Auto or exit.
/// </summary>
public sealed class LinuxGpuService : IDisposable
{
    private const string NvmlLib = "libnvidia-ml.so.1";
    private const uint NVML_TEMPERATURE_GPU = 0;
    private const uint NVML_CLOCK_GRAPHICS = 0;
    private const uint NVML_CLOCK_MEM = 2;
    private const uint NVML_PCIE_UTIL_TX_BYTES = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization { public uint Gpu; public uint Memory; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlMemory { public ulong Total; public ulong Free; public ulong Used; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlClockOffset
    {
        public uint Version;
        public uint Type;
        public uint PState;
        public int ClockOffsetMhz;
    }

    [DllImport(NvmlLib)] private static extern int nvmlInit_v2();
    [DllImport(NvmlLib)] private static extern int nvmlShutdown();
    [DllImport(NvmlLib)] private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
    [DllImport(NvmlLib)] private static extern int nvmlDeviceGetName(IntPtr device, byte[] name, uint length);
    [DllImport(NvmlLib)] private static extern int nvmlSystemGetDriverVersion(byte[] version, uint length);
    [DllImport(NvmlLib)] private static extern int nvmlDeviceGetTemperature(IntPtr device, uint sensorType, out uint temp);
    [DllImport(NvmlLib)] private static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out NvmlUtilization util);
    [DllImport(NvmlLib)] private static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out NvmlMemory mem);
    [DllImport(NvmlLib)] private static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint powerMw);
    [DllImport(NvmlLib)] private static extern int nvmlDeviceGetEnforcedPowerLimit(IntPtr device, out uint limitMw);
    [DllImport(NvmlLib)] private static extern int nvmlDeviceGetPowerManagementDefaultLimit(IntPtr device, out uint limitMw);
    [DllImport(NvmlLib)] private static extern int nvmlDeviceGetPowerManagementLimitConstraints(IntPtr device, out uint minMw, out uint maxMw);
    [DllImport(NvmlLib)] private static extern int nvmlDeviceSetPowerManagementLimit(IntPtr device, uint limitMw);
    [DllImport(NvmlLib)] private static extern int nvmlDeviceGetClockInfo(IntPtr device, uint clockType, out uint clockMhz);
    [DllImport(NvmlLib)] private static extern int nvmlDeviceGetMaxClockInfo(IntPtr device, uint clockType, out uint clockMhz);
    [DllImport(NvmlLib)] private static extern int nvmlDeviceGetFanSpeed(IntPtr device, out uint speedPct);
    [DllImport(NvmlLib)] private static extern int nvmlDeviceGetNumFans(IntPtr device, out uint numFans);
    [DllImport(NvmlLib)] private static extern int nvmlDeviceSetFanSpeed_v2(IntPtr device, uint fan, uint speedPct);
    [DllImport(NvmlLib)] private static extern int nvmlDeviceSetDefaultFanSpeed_v2(IntPtr device, uint fan);
    [DllImport(NvmlLib)] private static extern int nvmlDeviceGetPerformanceState(IntPtr device, out uint pstate);
    [DllImport(NvmlLib)] private static extern int nvmlDeviceGetCurrPcieLinkGeneration(IntPtr device, out uint gen);
    [DllImport(NvmlLib)] private static extern int nvmlDeviceGetCurrPcieLinkWidth(IntPtr device, out uint width);
    [DllImport(NvmlLib)] private static extern int nvmlDeviceSetGpuLockedClocks(IntPtr device, uint minClk, uint maxClk);
    [DllImport(NvmlLib)] private static extern int nvmlDeviceResetGpuLockedClocks(IntPtr device);
    [DllImport(NvmlLib)] private static extern int nvmlDeviceGetGpcClkVfOffset(IntPtr device, out int offsetMhz);
    [DllImport(NvmlLib)] private static extern int nvmlDeviceSetGpcClkVfOffset(IntPtr device, int offsetMhz);
    [DllImport(NvmlLib)] private static extern int nvmlDeviceSetMemClkVfOffset(IntPtr device, int offsetMhz);
    [DllImport(NvmlLib)] private static extern int nvmlDeviceSetClockOffsets(IntPtr device, ref NvmlClockOffset info);

    private readonly LinuxCpuSensorService _cpu;
    private readonly LinuxHandheldService? _handheld;
    private bool _nvmlReady;
    private IntPtr _nvDevice;
    private uint _nvNumFans = 1;
    private bool _nvSupportsVf;

    private string? _drmDeviceDir;
    private string? _drmHwmonDir;
    private string _drmVendor = "Unknown";
    private string _drmGpuName = "Linux GPU";
    private int _drmMaxClockMhz = 2400;

    public string Vendor { get; private set; } = "Unknown";
    public string GpuName { get; private set; } = "Detecting GPU...";
    public string DriverVersion { get; private set; } = "";
    public int PowerMinW { get; private set; } = 100;
    public int PowerDefaultW { get; private set; } = 220;
    public int PowerMaxW { get; private set; } = 250;
    public int MaxClockMhz { get; private set; } = 2100;
    public bool IsTuningSupported =>
        _nvmlReady ||
        (_drmVendor == "AMD" && !string.IsNullOrEmpty(_drmHwmonDir) &&
         (File.Exists(Path.Combine(_drmHwmonDir, "power1_cap")) || IsAmdOverdriveEnabled || File.Exists(Path.Combine(_drmHwmonDir, "pwm1"))));
    public bool IsAmdOverdriveEnabled { get; private set; }

    public FanCurveConfig FanCurve { get; } = new();
    private int _lastAppliedFanPct = -1;
    private readonly FanSmoothingState _fanSmoother = new();
    private int _activeVfOffsetMhz;
    private int _activeMemOffsetMhz;
    private int _activeClockCapMhz;
    private string _activeProfileId = "stock";

    public string ActiveProfileId => _activeProfileId;
    public int ActiveVfOffsetMhz => _activeVfOffsetMhz;
    public int ActiveClockCapMhz => _activeClockCapMhz;
    public int ActiveMemOffsetMhz => _activeMemOffsetMhz;

    public LinuxGpuService(LinuxCpuSensorService cpu, string? drmRootOverride = null, LinuxHandheldService? handheld = null, string? amdgpuIdsPathOverride = null)
    {
        _cpu = cpu;
        _handheld = handheld;
        if (drmRootOverride == null)
            TryInitNvidia();
        if (!_nvmlReady)
            TryInitDrmSysfs(drmRootOverride ?? "/sys/class/drm", amdgpuIdsPathOverride);
    }

    private void TryInitNvidia()
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            if (nvmlInit_v2() != 0) return;
            if (nvmlDeviceGetHandleByIndex_v2(0, out _nvDevice) != 0)
            {
                nvmlShutdown();
                return;
            }

            _nvmlReady = true;
            Vendor = "NVIDIA";
            GpuName = ReadNvString(nvmlDeviceGetName, _nvDevice, "NVIDIA GPU");
            DriverVersion = ReadNvDriverVersion();

            if (nvmlDeviceGetPowerManagementDefaultLimit(_nvDevice, out uint defMw) == 0 && defMw > 0)
                PowerDefaultW = (int)(defMw / 1000);
            if (nvmlDeviceGetPowerManagementLimitConstraints(_nvDevice, out uint minMw, out uint maxMw) == 0 && maxMw > 0)
            {
                PowerMinW = (int)(minMw / 1000);
                PowerMaxW = (int)(maxMw / 1000);
            }
            if (nvmlDeviceGetMaxClockInfo(_nvDevice, NVML_CLOCK_GRAPHICS, out uint maxClk) == 0 && maxClk > 0)
                MaxClockMhz = (int)maxClk;
            if (nvmlDeviceGetNumFans(_nvDevice, out uint nf) == 0 && nf > 0)
                _nvNumFans = nf;

            try { _nvSupportsVf = nvmlDeviceGetGpcClkVfOffset(_nvDevice, out _) == 0; }
            catch { _nvSupportsVf = false; }
        }
        catch
        {
            _nvmlReady = false;
        }
    }

    private void TryInitDrmSysfs(string drmRoot, string? amdgpuIdsPathOverride = null)
    {
        if (!Directory.Exists(drmRoot)) return;
        try
        {
            // Score every DRM card so multi-GPU PCs (e.g. Ryzen iGPU card0 + Radeon RX discrete card1)
            // ALWAYS select the discrete gaming GPU instead of the integrated GPU!
            string? bestDev = null, bestHwmon = null, bestVendor = null;
            long bestScore = -1;

            foreach (string card in Directory.GetDirectories(drmRoot, "card*").OrderBy(x => x))
            {
                try
                {
                    if (Path.GetFileName(card).Contains('-')) continue;
                    string dev = Path.Combine(card, "device");
                    string vendorFile = Path.Combine(dev, "vendor");
                    if (!File.Exists(vendorFile)) continue;
                    string venHex = File.ReadAllText(vendorFile).Trim().ToLowerInvariant();
                    if (venHex != "0x1002" && venHex != "0x8086") continue;

                    string vendor = venHex == "0x1002" ? "AMD" : "Intel";
                    string hwRoot = Path.Combine(dev, "hwmon");
                    string? hwDir = Directory.Exists(hwRoot) ? Directory.GetDirectories(hwRoot).FirstOrDefault() : null;

                    long vramMb = ReadLongFile(Path.Combine(dev, "mem_info_vram_total")) / (1024 * 1024);
                    if (vramMb <= 0)
                        vramMb = ReadLongFile(Path.Combine(dev, "lmem_total_bytes")) / (1024 * 1024);
                    double maxW = 0;
                    if (!string.IsNullOrEmpty(hwDir))
                        ReadMicroFile(Path.Combine(hwDir, "power1_cap_max"), out maxW);

                    // Detect discrete GPUs cleanly across AMD & Intel (Intel xe/i915 often lack mem_info_vram_total)
                    int linkWidth = ReadIntFile(Path.Combine(dev, "current_link_width"));
                    bool isKnownDiscreteIntel = false;
                    if (vendor == "Intel" && TryReadPciHex(Path.Combine(dev, "device"), out int devId))
                    {
                        var (exName, _) = LookupBuiltInPciGpuName("Intel", devId, -1);
                        isKnownDiscreteIntel = !string.IsNullOrWhiteSpace(exName);
                    }
                    bool likelyDiscrete = vramMb >= 2048 || maxW >= 75 || isKnownDiscreteIntel || (vendor == "Intel" && linkWidth >= 8);

                    long score = (likelyDiscrete ? 100_000 : 0) + vramMb + (long)(maxW * 100) +
                                 (linkWidth * 50) + (vendor == "AMD" && !isKnownDiscreteIntel ? 200 : 0);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestDev = dev;
                        bestHwmon = hwDir;
                        bestVendor = vendor;
                    }
                }
                catch { }
            }

            if (bestDev == null || bestVendor == null) return;

            _drmDeviceDir = bestDev;
            _drmHwmonDir = bestHwmon;
            _drmVendor = bestVendor;
            Vendor = _drmVendor;

            _drmGpuName = DetectDrmGpuName(bestDev, _drmVendor, amdgpuIdsPathOverride);
            GpuName = _drmGpuName;
            DriverVersion = ReadLinuxKernelRelease();

            bool hasDefaultW = false;
            bool hasMaxW = false;
            bool hasMinW = false;
            if (!string.IsNullOrEmpty(_drmHwmonDir))
            {
                if (ReadMicroFile(Path.Combine(_drmHwmonDir, "power1_cap_default"), out double defW) && defW > 0)
                {
                    PowerDefaultW = (int)Math.Round(defW);
                    hasDefaultW = true;
                }
                if (ReadMicroFile(Path.Combine(_drmHwmonDir, "power1_cap_min"), out double minW) && minW >= 0)
                {
                    PowerMinW = (int)Math.Round(minW);
                    hasMinW = true;
                }
                if (ReadMicroFile(Path.Combine(_drmHwmonDir, "power1_cap_max"), out double maxW) && maxW > 0)
                {
                    PowerMaxW = (int)Math.Round(maxW);
                    hasMaxW = true;
                }
                if (!hasDefaultW && ReadMicroFile(Path.Combine(_drmHwmonDir, "power1_cap"), out double curCapW) && curCapW > 0)
                {
                    PowerDefaultW = (int)Math.Round(curCapW);
                    hasDefaultW = true;
                }
                if (!hasDefaultW && hasMaxW)
                {
                    PowerDefaultW = PowerMaxW;
                    hasDefaultW = true;
                }
                if (hasDefaultW && !hasMaxW)
                    PowerMaxW = PowerDefaultW;
                if (!hasMinW && hasDefaultW)
                    PowerMinW = Math.Max(5, (int)Math.Round(PowerDefaultW * 0.5));
                if (hasMaxW && PowerMinW > PowerMaxW)
                    PowerMinW = Math.Min(PowerDefaultW, PowerMaxW);
            }
            bool hasHwmonPowerCap = hasDefaultW || hasMaxW;

            // On handheld AMD APUs (e.g. ROG Ally X), amdgpu hwmon has no discrete power1_cap —
            // sync real APU TDP bounds from LinuxHandheldService instead of desktop 220W defaults!
            if (!hasHwmonPowerCap && _handheld != null && _handheld.SupportsTdpControl)
            {
                PowerMinW = _handheld.SplMinW;
                PowerDefaultW = _handheld.SplMaxW;
                PowerMaxW = _handheld.SplMaxW;
            }

            string odPath = Path.Combine(bestDev, "pp_od_clk_voltage");
            IsAmdOverdriveEnabled = _drmVendor == "AMD" && File.Exists(odPath);
            int parsedMax = 0;
            if (IsAmdOverdriveEnabled)
                parsedMax = ReadAmdOdMaxSclkMhz(odPath);
            if (parsedMax <= 0 && _drmVendor == "AMD")
                parsedMax = ReadAmdDpmMaxSclkMhz(bestDev);
            if (parsedMax > 0) _drmMaxClockMhz = parsedMax;
            else if (_handheld != null && _handheld.GpuClockMaxRangeMhz > 0) _drmMaxClockMhz = _handheld.GpuClockMaxRangeMhz;
            MaxClockMhz = _drmMaxClockMhz;
        }
        catch { }
    }

    public List<GpuProfilePreset> GetBuiltInPresets()
    {
        int quietCap = Math.Max(1400, (int)Math.Round((MaxClockMhz > 0 ? MaxClockMhz : 2050) * 0.88 / 15.0) * 15);
        int balCap = Math.Max(1500, (int)Math.Round((MaxClockMhz > 0 ? MaxClockMhz : 2050) * 0.93 / 15.0) * 15);
        int maxPct = PowerDefaultW > 0 ? (int)Math.Round(PowerMaxW * 100.0 / PowerDefaultW) : 100;

        return new List<GpuProfilePreset>
        {
            new() { Id = "stock", Name = "Stock", Tagline = $"Factory default • {PowerDefaultW}W", CoreVfOffsetMhz = 0, MaxClockMhz = 0, PowerLimitPct = 100, AccentHex = "#E2E8F0" },
            new() { Id = "quiet-uv", Name = "Quiet", Tagline = $"Coolest • {quietCap} MHz • {PowerDefaultW}W", CoreVfOffsetMhz = _nvmlReady ? 90 : -40, MaxClockMhz = quietCap, PowerLimitPct = 100, AccentHex = "#38BDF8" },
            new() { Id = "balanced-uv", Name = "Balanced", Tagline = $"Daily driver • {balCap} MHz • {PowerMaxW}W", CoreVfOffsetMhz = _nvmlReady ? 105 : -30, MaxClockMhz = balCap, PowerLimitPct = Math.Max(100, maxPct), AccentHex = "#34D399" },
            new() { Id = "max-power", Name = "Max Power", Tagline = $"Full BIOS • Uncapped • {PowerMaxW}W", CoreVfOffsetMhz = _nvmlReady ? 60 : 0, MaxClockMhz = 0, PowerLimitPct = Math.Max(100, maxPct), AccentHex = "#A78BFA" },
        };
    }

    public LinuxTelemetrySnapshot Poll()
    {
        var cpu = _cpu.Poll();
        double selfRamMb = Math.Round(Process.GetCurrentProcess().WorkingSet64 / (1024.0 * 1024.0), 1);

        if (_nvmlReady)
        {
            nvmlDeviceGetUtilizationRates(_nvDevice, out var util);
            nvmlDeviceGetTemperature(_nvDevice, NVML_TEMPERATURE_GPU, out uint temp);
            nvmlDeviceGetFanSpeed(_nvDevice, out uint fan);
            nvmlDeviceGetPowerUsage(_nvDevice, out uint powMw);
            nvmlDeviceGetEnforcedPowerLimit(_nvDevice, out uint limMw);
            nvmlDeviceGetClockInfo(_nvDevice, NVML_CLOCK_GRAPHICS, out uint clk);
            nvmlDeviceGetClockInfo(_nvDevice, NVML_CLOCK_MEM, out uint memClk);
            nvmlDeviceGetMemoryInfo(_nvDevice, out var mem);
            nvmlDeviceGetPerformanceState(_nvDevice, out uint ps);
            nvmlDeviceGetCurrPcieLinkGeneration(_nvDevice, out uint gen);
            nvmlDeviceGetCurrPcieLinkWidth(_nvDevice, out uint width);

            int vf = _activeVfOffsetMhz;
            if (_nvSupportsVf)
            {
                try { if (nvmlDeviceGetGpcClkVfOffset(_nvDevice, out int liveVf) == 0) vf = liveVf; } catch { }
            }

            TickGpuFanCurve((int)temp);

            return new LinuxTelemetrySnapshot
            {
                GpuName = GpuName,
                GpuVendor = "NVIDIA",
                DriverVersion = DriverVersion,
                PcieLink = gen > 0 && width > 0 ? $"PCIe Gen {gen} x{width}" : "",
                GpuLoadPercent = (int)util.Gpu,
                TempC = (int)temp,
                FanPercent = (int)fan,
                PowerDrawW = Math.Round(powMw / 1000.0, 1),
                PowerLimitW = (int)(limMw / 1000),
                PowerMinW = PowerMinW,
                PowerDefaultW = PowerDefaultW,
                PowerMaxW = PowerMaxW,
                CoreClockMhz = (int)clk,
                CoreClockMaxMhz = MaxClockMhz,
                MemClockMhz = (int)memClk,
                VramUsedMb = (int)(mem.Used / (1024 * 1024)),
                VramTotalMb = (int)(mem.Total / (1024 * 1024)),
                PState = $"P{ps}",
                CoreVfOffsetMhz = vf,
                MemVfOffsetMhz = _activeMemOffsetMhz,
                SupportsVfOffset = _nvSupportsVf,
                SupportsPowerLimit = true,
                SupportsFanControl = true,
                CpuName = _cpu.CpuName,
                CpuLoadPercent = cpu.LoadPercent,
                CpuTempC = cpu.TempC,
                CpuTempAvailable = cpu.TempAvailable,
                CpuClockMhz = cpu.ClockMhz,
                RamUsedGb = cpu.RamUsedGb,
                RamTotalGb = cpu.RamTotalGb,
                SelfRamMb = selfRamMb,
            };
        }

        if (!string.IsNullOrEmpty(_drmDeviceDir))
        {
            int load = ReadIntFile(Path.Combine(_drmDeviceDir, "gpu_busy_percent"));
            int temp = 0;
            double hotspot = 0;
            int fanPct = 0;
            double powerW = 0;
            int limW = PowerDefaultW;
            double voltMv = 0;
            int clkMhz = ReadAmdActiveSclkMhz(_drmDeviceDir, _drmHwmonDir);
            int memClkMhz = ReadAmdActiveMclkMhz(_drmDeviceDir, _drmHwmonDir);
            string pcieLink = ReadDrmPcieLink(_drmDeviceDir);
            int vramUsedMb = (int)(ReadLongFile(Path.Combine(_drmDeviceDir, "mem_info_vram_used")) / (1024 * 1024));
            int vramTotalMb = (int)(ReadLongFile(Path.Combine(_drmDeviceDir, "mem_info_vram_total")) / (1024 * 1024));

            if (!string.IsNullOrEmpty(_drmHwmonDir))
            {
                (temp, hotspot) = ReadHwmonGpuTemps(_drmHwmonDir);

                if (ReadMicroFile(Path.Combine(_drmHwmonDir, "power1_average"), out double pAvg) && pAvg >= 0)
                    powerW = Math.Round(pAvg, 1);
                else if (ReadMicroFile(Path.Combine(_drmHwmonDir, "power1_input"), out double pInp) && pInp >= 0)
                    powerW = Math.Round(pInp, 1);

                if (ReadMicroFile(Path.Combine(_drmHwmonDir, "power1_cap"), out double pCap) && pCap > 0)
                    limW = (int)Math.Round(pCap);
                else if (_handheld != null && _handheld.SupportsTdpControl)
                    limW = _handheld.ReadCurrentSplW();

                fanPct = ReadHwmonGpuFanPct(_drmHwmonDir);

                long mv = ReadLongFile(Path.Combine(_drmHwmonDir, "in0_input"));
                if (mv > 0) voltMv = mv;
            }

            TickGpuFanCurve(temp);

            return new LinuxTelemetrySnapshot
            {
                GpuName = GpuName,
                GpuVendor = _drmVendor,
                DriverVersion = DriverVersion,
                PcieLink = pcieLink,
                GpuLoadPercent = load,
                TempC = temp,
                HotspotTempC = hotspot,
                FanPercent = fanPct,
                PowerDrawW = powerW,
                PowerLimitW = limW,
                PowerMinW = PowerMinW,
                PowerDefaultW = PowerDefaultW,
                PowerMaxW = PowerMaxW,
                CoreClockMhz = clkMhz,
                CoreClockMaxMhz = MaxClockMhz,
                MemClockMhz = memClkMhz,
                VramUsedMb = vramUsedMb,
                VramTotalMb = vramTotalMb,
                VoltageMv = voltMv,
                PState = load > 15 ? "P0" : "Idle",
                CoreVfOffsetMhz = _activeVfOffsetMhz,
                SupportsVfOffset = IsAmdOverdriveEnabled,
                SupportsPowerLimit = _drmVendor == "AMD" && !string.IsNullOrEmpty(_drmHwmonDir) && File.Exists(Path.Combine(_drmHwmonDir, "power1_cap")),
                SupportsFanControl = _drmVendor == "AMD" && !string.IsNullOrEmpty(_drmHwmonDir) && File.Exists(Path.Combine(_drmHwmonDir, "pwm1")),
                CpuName = _cpu.CpuName,
                CpuLoadPercent = cpu.LoadPercent,
                CpuTempC = cpu.TempC,
                CpuTempAvailable = cpu.TempAvailable,
                CpuClockMhz = cpu.ClockMhz,
                RamUsedGb = cpu.RamUsedGb,
                RamTotalGb = cpu.RamTotalGb,
                SelfRamMb = selfRamMb,
            };
        }

        return new LinuxTelemetrySnapshot
        {
            GpuName = OperatingSystem.IsLinux() ? "No Supported GPU Detected" : "Linux Preview Mode (No Linux GPU)",
            CpuName = _cpu.CpuName,
            CpuLoadPercent = cpu.LoadPercent,
            CpuTempC = cpu.TempC,
            CpuTempAvailable = cpu.TempAvailable,
            CpuClockMhz = cpu.ClockMhz,
            RamUsedGb = cpu.RamUsedGb,
            RamTotalGb = cpu.RamTotalGb,
            SelfRamMb = selfRamMb,
        };
    }

    public (bool Ok, string Message) ApplyProfile(string profileId, List<CustomGpuProfile> customProfiles)
    {
        if (!LinuxEnvironment.IsRoot() && LinuxDaemonClient.IsAvailable())
        {
            var r = LinuxDaemonClient.Call("gpu_apply_profile", new { profileId, customProfiles });
            if (r.Ok)
            {
                _activeProfileId = profileId;
                SyncLocalOffsetsForProfile(profileId, customProfiles);
            }
            return r;
        }
        if (profileId.Equals("stock", StringComparison.OrdinalIgnoreCase))
            return ResetToStock();

        var custom = customProfiles.FirstOrDefault(c => c.Id.Equals(profileId, StringComparison.OrdinalIgnoreCase));
        if (custom != null)
        {
            var r = ApplyCustomTuning(custom.CoreVfOffsetMhz, custom.MaxClockMhz, custom.PowerLimitW > 0 ? custom.PowerLimitW : PowerDefaultW, custom.MemVfOffsetMhz);
            if (r.Ok) _activeProfileId = custom.Id;
            return r;
        }

        var preset = GetBuiltInPresets().FirstOrDefault(p => p.Id.Equals(profileId, StringComparison.OrdinalIgnoreCase));
        if (preset == null) return (false, $"Unknown profile '{profileId}'.");

        int watts = preset.PowerLimitPct > 100
            ? PowerMaxW
            : (int)Math.Round(PowerDefaultW * (preset.PowerLimitPct / 100.0));
        var res = ApplyCustomTuning(preset.CoreVfOffsetMhz, preset.MaxClockMhz, watts, 0);
        if (res.Ok) _activeProfileId = preset.Id;
        return res.Ok ? (true, $"{preset.Name} active → {res.Message}") : res;
    }

    private void SyncLocalOffsetsForProfile(string profileId, List<CustomGpuProfile> customProfiles)
    {
        if (profileId.Equals("stock", StringComparison.OrdinalIgnoreCase))
        {
            _activeVfOffsetMhz = 0;
            _activeClockCapMhz = 0;
            _activeMemOffsetMhz = 0;
            return;
        }
        var custom = customProfiles.FirstOrDefault(c => c.Id.Equals(profileId, StringComparison.OrdinalIgnoreCase));
        if (custom != null)
        {
            _activeVfOffsetMhz = _drmVendor == "AMD" ? (IsAmdOverdriveEnabled ? Math.Min(0, custom.CoreVfOffsetMhz) : 0) : custom.CoreVfOffsetMhz;
            _activeClockCapMhz = (_drmVendor == "AMD" && !IsAmdOverdriveEnabled) ? 0 : custom.MaxClockMhz;
            _activeMemOffsetMhz = custom.MemVfOffsetMhz;
            return;
        }
        var preset = GetBuiltInPresets().FirstOrDefault(p => p.Id.Equals(profileId, StringComparison.OrdinalIgnoreCase));
        if (preset != null)
        {
            _activeVfOffsetMhz = _drmVendor == "AMD" ? (IsAmdOverdriveEnabled ? Math.Min(0, preset.CoreVfOffsetMhz) : 0) : preset.CoreVfOffsetMhz;
            _activeClockCapMhz = (_drmVendor == "AMD" && !IsAmdOverdriveEnabled) ? 0 : preset.MaxClockMhz;
            _activeMemOffsetMhz = 0;
        }
    }

    public (bool Ok, string Message) ApplyCustomTuning(int vfOffset, int maxClockMhz, int powerWatts, int memOffsetMhz)
    {
        if (!LinuxEnvironment.IsRoot() && LinuxDaemonClient.IsAvailable())
        {
            var r = LinuxDaemonClient.Call("gpu_apply_custom", new { vfOffset, maxClockMhz, powerWatts, memOffsetMhz });
            if (r.Ok)
            {
                _activeVfOffsetMhz = _drmVendor == "AMD" ? (IsAmdOverdriveEnabled ? Math.Min(0, vfOffset) : 0) : vfOffset;
                _activeClockCapMhz = (_drmVendor == "AMD" && !IsAmdOverdriveEnabled) ? 0 : maxClockMhz;
                _activeMemOffsetMhz = memOffsetMhz;
            }
            return r;
        }
        if (!LinuxEnvironment.IsRoot())
            return (false, "Click 'Enable Tuning' in the top bar to start the background tuning daemon.");

        int minClampW = Math.Max(5, PowerMinW);
        int maxClampW = Math.Max(minClampW, Math.Max(PowerDefaultW, PowerMaxW));
        int clampedW = Math.Clamp(powerWatts > 0 ? powerWatts : PowerDefaultW, minClampW, maxClampW);

        if (_nvmlReady)
        {
            try
            {
                int succeeded = 0;
                var notes = new List<string>();
                // Safe crash-proof order: raise power first, cap clock before raising V/F, drop V/F before uncapping
                int rcPow = nvmlDeviceSetPowerManagementLimit(_nvDevice, (uint)(clampedW * 1000));
                if (rcPow == 0) succeeded++; else notes.Add($"power limit code {rcPow}");

                if (maxClockMhz <= 0)
                {
                    if (_nvSupportsVf)
                    {
                        if (TrySetNvVfOffset(vfOffset)) succeeded++; else notes.Add("V/F unsupported");
                    }
                    int rcClk = nvmlDeviceResetGpuLockedClocks(_nvDevice);
                    if (rcClk == 0) succeeded++; else notes.Add($"clock reset code {rcClk}");
                }
                else
                {
                    int rcClk = nvmlDeviceSetGpuLockedClocks(_nvDevice, 210, (uint)maxClockMhz);
                    if (rcClk == 0) succeeded++; else notes.Add($"clock cap code {rcClk}");
                    if (_nvSupportsVf)
                    {
                        if (TrySetNvVfOffset(vfOffset)) succeeded++; else notes.Add("V/F unsupported");
                    }
                }

                if (memOffsetMhz != _activeMemOffsetMhz)
                {
                    try { if (nvmlDeviceSetMemClkVfOffset(_nvDevice, memOffsetMhz) == 0) succeeded++; } catch { }
                    _activeMemOffsetMhz = memOffsetMhz;
                }

                if (succeeded == 0)
                    return (false, $"NVML rejected all tuning calls ({string.Join(", ", notes)}).");

                _activeVfOffsetMhz = vfOffset;
                _activeClockCapMhz = maxClockMhz;
                string capStr = maxClockMhz > 0 ? $"{maxClockMhz} MHz cap" : "Uncapped";
                string warn = notes.Count > 0 ? $" (partial: {string.Join(", ", notes)})" : "";
                return (true, $"V/F {vfOffset:+#;-#;0} MHz • {capStr} • {clampedW}W{warn}");
            }
            catch (Exception ex)
            {
                return (false, $"NVML tuning failed: {ex.Message}");
            }
        }

        if (_drmVendor == "AMD" && !string.IsNullOrEmpty(_drmHwmonDir) && !string.IsNullOrEmpty(_drmDeviceDir))
        {
            try
            {
                var appliedParts = new List<string>();
                string capFile = Path.Combine(_drmHwmonDir, "power1_cap");
                if (File.Exists(capFile))
                {
                    File.WriteAllText(capFile, ((long)clampedW * 1_000_000L).ToString(CultureInfo.InvariantCulture));
                    appliedParts.Add($"{clampedW}W");
                }

                int appliedVf = 0;
                int appliedCap = 0;
                string odFile = Path.Combine(_drmDeviceDir, "pp_od_clk_voltage");
                if (IsAmdOverdriveEnabled && File.Exists(odFile))
                {
                    var (odAppliedVf, odAppliedCap, odNote) = ApplyAmdOverdrive(odFile, vfOffset, maxClockMhz, MaxClockMhz);
                    appliedVf = odAppliedVf;
                    appliedCap = odAppliedCap;
                    if (!string.IsNullOrWhiteSpace(odNote))
                        appliedParts.Add(odNote);
                }

                if (appliedParts.Count == 0)
                    return (false, "AMD tuning unavailable (no power1_cap or OverDrive pp_od_clk_voltage).");

                _activeVfOffsetMhz = appliedVf;
                _activeClockCapMhz = appliedCap;
                return (true, $"AMD sysfs applied • {string.Join(" • ", appliedParts)}");
            }
            catch (Exception ex)
            {
                return (false, $"AMD sysfs write failed: {ex.Message}");
            }
        }

        return (false, "No tunable NVIDIA or AMD GPU detected.");
    }

    internal static (int AppliedVfMv, int AppliedClockCapMhz, string Summary) ApplyAmdOverdrive(
        string odFile, int requestedVfMv, int requestedMaxClockMhz, int stockMaxClockMhz)
    {
        string existing = "";
        try { existing = File.ReadAllText(odFile); } catch { }

        bool usesSclkOffset = existing.Contains("OD_SCLK_OFFSET:", StringComparison.OrdinalIgnoreCase);
        bool usesDiscreteSclk = existing.Contains("OD_SCLK:", StringComparison.OrdinalIgnoreCase);
        var (sclkMin, sclkMax) = ParseOdRange(existing, usesSclkOffset ? "SCLK_OFFSET:" : "SCLK:");
        var (voMin, voMax) = ParseOdRange(existing, "VDDGFX_OFFSET:");

        // Reset first so switching back to 0 mV / uncapped never leaves stale hardware overrides stuck!
        File.WriteAllText(odFile, "r\n");

        var parts = new List<string>();
        int appliedCap = 0;
        if (requestedMaxClockMhz > 0)
        {
            if (usesSclkOffset)
            {
                // RDNA 4 (Navi 48/44): OD_SCLK_OFFSET takes a signed MHz delta ("s <delta>")
                int baseStock = stockMaxClockMhz > 0 ? stockMaxClockMhz : 2500;
                int delta = requestedMaxClockMhz - baseStock;
                int lo = sclkMin != 0 || sclkMax != 0 ? sclkMin : -500;
                int hi = sclkMin != 0 || sclkMax != 0 ? sclkMax : 500;
                int clampedDelta = Math.Clamp(delta, lo, hi);
                if (clampedDelta != 0)
                {
                    File.WriteAllText(odFile, $"s {clampedDelta}\n");
                    appliedCap = baseStock + clampedDelta;
                    parts.Add($"SCLK {clampedDelta:+#;-#;0} MHz");
                }
            }
            else if (usesDiscreteSclk || !string.IsNullOrEmpty(existing))
            {
                int lo = sclkMin > 0 ? sclkMin : 500;
                int hi = sclkMax > 0 ? sclkMax : 3500;
                int clampedClk = Math.Clamp(requestedMaxClockMhz, lo, hi);
                File.WriteAllText(odFile, $"s 1 {clampedClk}\n");
                appliedCap = clampedClk;
                parts.Add($"Cap {clampedClk} MHz");
            }
        }

        int appliedVf = 0;
        int clampedVf = Math.Min(0, requestedVfMv);
        if (clampedVf < 0)
        {
            int lo = voMin < 0 ? voMin : -150;
            int hi = voMax <= 0 ? voMax : 0;
            appliedVf = Math.Clamp(clampedVf, lo, hi);
            File.WriteAllText(odFile, $"vo {appliedVf}\n");
            parts.Add($"{appliedVf} mV");
        }

        File.WriteAllText(odFile, "c\n");
        return (appliedVf, appliedCap, parts.Count > 0 ? string.Join(" • ", parts) : "Stock V/F");
    }

    private static (int Min, int Max) ParseOdRange(string odText, string keyPrefix)
    {
        if (string.IsNullOrWhiteSpace(odText)) return (0, 0);
        bool inRange = false;
        foreach (string raw in odText.Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith("OD_RANGE:", StringComparison.OrdinalIgnoreCase))
            {
                inRange = true;
                continue;
            }
            if (line.StartsWith("OD_", StringComparison.OrdinalIgnoreCase))
            {
                inRange = false;
                continue;
            }
            if (!inRange || !line.StartsWith(keyPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            var nums = new List<int>();
            foreach (string tok in line[keyPrefix.Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                string clean = tok.Replace("Mhz", "", StringComparison.OrdinalIgnoreCase)
                                  .Replace("mV", "", StringComparison.OrdinalIgnoreCase)
                                  .Trim();
                if (int.TryParse(clean, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
                    nums.Add(v);
            }
            if (nums.Count >= 2) return (Math.Min(nums[0], nums[1]), Math.Max(nums[0], nums[1]));
        }
        return (0, 0);
    }

    public (bool Ok, string Message) ResetToStock()
    {
        if (!LinuxEnvironment.IsRoot() && LinuxDaemonClient.IsAvailable())
        {
            var r = LinuxDaemonClient.Call("gpu_reset_stock");
            if (r.Ok)
            {
                _activeVfOffsetMhz = 0;
                _activeMemOffsetMhz = 0;
                _activeClockCapMhz = 0;
                _activeProfileId = "stock";
                FanCurve.Enabled = false;
            }
            return r;
        }
        if (!LinuxEnvironment.IsRoot())
            return (false, "Click 'Enable Tuning' in the top bar to reset hardware clocks/power.");

        if (_nvmlReady)
        {
            try
            {
                if (_nvSupportsVf) TrySetNvVfOffset(0);
                try { nvmlDeviceSetMemClkVfOffset(_nvDevice, 0); } catch { }
                nvmlDeviceResetGpuLockedClocks(_nvDevice);
                if (PowerDefaultW > 0) nvmlDeviceSetPowerManagementLimit(_nvDevice, (uint)(PowerDefaultW * 1000));
                SetFanCurveEnabled(false);
                _activeVfOffsetMhz = 0;
                _activeMemOffsetMhz = 0;
                _activeClockCapMhz = 0;
                _activeProfileId = "stock";
                return (true, $"Restored Factory Stock ({PowerDefaultW}W, default boost & BIOS fan).");
            }
            catch (Exception ex) { return (false, ex.Message); }
        }

        if (_drmVendor == "AMD" && !string.IsNullOrEmpty(_drmHwmonDir) && !string.IsNullOrEmpty(_drmDeviceDir))
        {
            try
            {
                string capFile = Path.Combine(_drmHwmonDir, "power1_cap");
                if (File.Exists(capFile) && PowerDefaultW > 0)
                    File.WriteAllText(capFile, ((long)PowerDefaultW * 1_000_000L).ToString(CultureInfo.InvariantCulture));
                string odFile = Path.Combine(_drmDeviceDir, "pp_od_clk_voltage");
                if (IsAmdOverdriveEnabled && File.Exists(odFile))
                {
                    File.WriteAllText(odFile, "r\n");
                    File.WriteAllText(odFile, "c\n");
                }
                SetFanCurveEnabled(false);
                _activeVfOffsetMhz = 0;
                _activeClockCapMhz = 0;
                _activeProfileId = "stock";
                return (true, $"Restored AMD Factory Stock ({PowerDefaultW}W & BIOS fan).");
            }
            catch (Exception ex) { return (false, ex.Message); }
        }

        _activeProfileId = "stock";
        return (true, "Stock selected.");
    }

    public (bool Ok, string Message) SetFanCurveEnabled(bool enabled)
    {
        if (!LinuxEnvironment.IsRoot() && LinuxDaemonClient.IsAvailable())
        {
            var r = LinuxDaemonClient.Call("gpu_set_fan_curve", new
            {
                enabled,
                tempLowC = FanCurve.TempLowC,
                fanLowPct = FanCurve.FanLowPct,
                tempMidC = FanCurve.TempMidC,
                fanMidPct = FanCurve.FanMidPct,
                tempHighC = FanCurve.TempHighC,
                fanHighPct = FanCurve.FanHighPct,
                hysteresisC = FanCurve.HysteresisC,
                rampDelaySeconds = FanCurve.RampDelaySeconds,
            });
            if (r.Ok) FanCurve.Enabled = enabled;
            return r;
        }
        if (enabled && !LinuxEnvironment.IsRoot())
            return (false, "Click 'Enable Tuning' in the top bar to control GPU fan speed.");

        FanCurve.Enabled = enabled;
        _lastAppliedFanPct = -1;

        if (!enabled)
        {
            RestoreGpuBiosFan();
            return (true, "GPU fan restored to factory BIOS Auto.");
        }
        return (true, "Custom GPU fan curve active.");
    }

    public int EvaluateFanCurve(int tempC)
    {
        if (tempC <= FanCurve.TempLowC) return FanCurve.FanLowPct;
        if (tempC >= FanCurve.TempHighC) return FanCurve.FanHighPct;
        if (tempC <= FanCurve.TempMidC)
        {
            double t = (tempC - FanCurve.TempLowC) / (double)Math.Max(1, FanCurve.TempMidC - FanCurve.TempLowC);
            return (int)Math.Round(FanCurve.FanLowPct + t * (FanCurve.FanMidPct - FanCurve.FanLowPct));
        }
        double t2 = (tempC - FanCurve.TempMidC) / (double)Math.Max(1, FanCurve.TempHighC - FanCurve.TempMidC);
        return (int)Math.Round(FanCurve.FanMidPct + t2 * (FanCurve.FanHighPct - FanCurve.FanMidPct));
    }

    private void TickGpuFanCurve(int tempC)
    {
        if (!FanCurve.Enabled || !LinuxEnvironment.IsRoot() || tempC <= 0) return;
        int effTemp = _fanSmoother.ResolveEffectiveTemp(tempC, FanCurve.HysteresisC, FanCurve.RampDelaySeconds);
        int target = Math.Clamp(EvaluateFanCurve(effTemp), 25, 100);
        if (_lastAppliedFanPct >= 0 && Math.Abs(target - _lastAppliedFanPct) < 2) return;

        bool wrote = false;
        if (_nvmlReady)
        {
            for (uint i = 0; i < Math.Max(1u, _nvNumFans); i++)
            {
                try { if (nvmlDeviceSetFanSpeed_v2(_nvDevice, i, (uint)target) == 0) wrote = true; } catch { }
            }
        }
        else if (_drmVendor == "AMD" && !string.IsNullOrEmpty(_drmHwmonDir))
        {
            try
            {
                string en = Path.Combine(_drmHwmonDir, "pwm1_enable");
                string pwm = Path.Combine(_drmHwmonDir, "pwm1");
                int pwmMax = ReadIntFile(Path.Combine(_drmHwmonDir, "pwm1_max"));
                if (pwmMax <= 0) pwmMax = 255;
                if (File.Exists(en)) File.WriteAllText(en, "1");
                if (File.Exists(pwm))
                {
                    File.WriteAllText(pwm, ((int)Math.Round(target * pwmMax / 100.0)).ToString(CultureInfo.InvariantCulture));
                    wrote = true;
                }
            }
            catch { }
        }
        if (wrote) _lastAppliedFanPct = target;
    }

    public void RestoreGpuBiosFan()
    {
        if (!LinuxEnvironment.IsRoot()) return;
        if (_nvmlReady)
        {
            for (uint i = 0; i < Math.Max(1u, _nvNumFans); i++)
            {
                try { nvmlDeviceSetDefaultFanSpeed_v2(_nvDevice, i); } catch { }
            }
        }
        else if (_drmVendor == "AMD" && !string.IsNullOrEmpty(_drmHwmonDir))
        {
            try
            {
                string en = Path.Combine(_drmHwmonDir, "pwm1_enable");
                if (File.Exists(en)) File.WriteAllText(en, "2");
            }
            catch { }
        }
    }

    private bool TrySetNvVfOffset(int mhz)
    {
        try
        {
            var info = new NvmlClockOffset { Version = (1u << 24) | (uint)Marshal.SizeOf<NvmlClockOffset>(), Type = NVML_CLOCK_GRAPHICS, PState = 0, ClockOffsetMhz = mhz };
            if (nvmlDeviceSetClockOffsets(_nvDevice, ref info) == 0) return true;
        }
        catch { }
        try { return nvmlDeviceSetGpcClkVfOffset(_nvDevice, mhz) == 0; } catch { return false; }
    }

    private static string ReadNvString(Func<IntPtr, byte[], uint, int> fn, IntPtr dev, string fallback)
    {
        var buf = new byte[96];
        if (fn(dev, buf, (uint)buf.Length) == 0)
            return Encoding.ASCII.GetString(buf).TrimEnd('\0').Trim();
        return fallback;
    }

    private static string ReadNvDriverVersion()
    {
        var buf = new byte[64];
        if (nvmlSystemGetDriverVersion(buf, (uint)buf.Length) == 0)
            return Encoding.ASCII.GetString(buf).TrimEnd('\0').Trim();
        return "";
    }

    private static readonly string[] DefaultAmdGpuIdsPaths =
    [
        "/usr/share/libdrm/amdgpu.ids",
        "/usr/lib/libdrm/amdgpu.ids",
        "/opt/amdgpu/share/libdrm/amdgpu.ids",
        "/usr/local/share/libdrm/amdgpu.ids",
        "/app/share/libdrm/amdgpu.ids",
    ];

    internal static string DetectDrmGpuName(string devDir, string vendor, string? amdgpuIdsPathOverride = null)
    {
        TryReadPciHex(Path.Combine(devDir, "device"), out int deviceId);
        int revisionId = TryReadPciHex(Path.Combine(devDir, "revision"), out int rev) ? rev : -1;

        string? amdIdsName = null;
        if (vendor == "AMD" && deviceId > 0)
        {
            amdIdsName = LookupAmdGpuIds(deviceId, revisionId, amdgpuIdsPathOverride);
            if (!string.IsNullOrWhiteSpace(amdIdsName) && !IsGenericGpuName(amdIdsName))
                return amdIdsName;
        }

        string? exactBuiltIn = null;
        string? familyBuiltIn = null;
        if (deviceId > 0)
            (exactBuiltIn, familyBuiltIn) = LookupBuiltInPciGpuName(vendor, deviceId, revisionId);

        if (!string.IsNullOrWhiteSpace(exactBuiltIn))
            return exactBuiltIn;

        string? lspciName = TryReadLspciGpuName(devDir, vendor);
        if (!string.IsNullOrWhiteSpace(lspciName) && !IsGenericPciDeviceName(lspciName))
            return lspciName;

        if (!string.IsNullOrWhiteSpace(familyBuiltIn))
            return familyBuiltIn;

        string? productName = TryReadSysfsProductName(devDir, vendor);
        if (!string.IsNullOrWhiteSpace(productName) && !IsGenericGpuName(productName))
            return productName;

        if (!string.IsNullOrWhiteSpace(amdIdsName))
            return amdIdsName;

        if (!string.IsNullOrWhiteSpace(lspciName) && !IsGenericPciDeviceName(lspciName))
            return lspciName;

        return vendor == "AMD" ? "AMD Radeon GPU" : "Intel GPU";
    }

    private static string? TryReadLspciGpuName(string devDir, string vendor)
    {
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            string uevent = Path.Combine(devDir, "uevent");
            if (File.Exists(uevent))
            {
                foreach (string line in File.ReadLines(uevent))
                {
                    if (line.StartsWith("PCI_SLOT_NAME=", StringComparison.Ordinal))
                    {
                        string slot = line["PCI_SLOT_NAME=".Length..].Trim();
                        var psi = new ProcessStartInfo("lspci", $"-s {slot}") { RedirectStandardOutput = true, UseShellExecute = false };
                        using var p = Process.Start(psi);
                        string? outp = p?.StandardOutput.ReadToEnd();
                        p?.WaitForExit(800);
                        if (!string.IsNullOrWhiteSpace(outp))
                        {
                            int colon = outp.IndexOf(": ", StringComparison.Ordinal);
                            if (colon > 0) return CleanLspciGpuName(outp[(colon + 2)..].Trim(), vendor);
                        }
                    }
                }
            }
        }
        catch { }
        return null;
    }

    private static string? TryReadSysfsProductName(string devDir, string vendor)
    {
        try
        {
            string path = Path.Combine(devDir, "product_name");
            if (!File.Exists(path)) return null;
            string raw = File.ReadAllText(path).Trim();
            if (string.IsNullOrWhiteSpace(raw) || raw.Equals("N/A", StringComparison.OrdinalIgnoreCase)) return null;
            return NormalizeGpuMarketingName(raw, vendor);
        }
        catch { return null; }
    }

    internal static string? LookupAmdGpuIds(int deviceId, int revisionId, string? pathOverride = null)
    {
        IEnumerable<string> paths = !string.IsNullOrWhiteSpace(pathOverride)
            ? [pathOverride]
            : DefaultAmdGpuIdsPaths;

        foreach (string path in paths)
        {
            if (!File.Exists(path)) continue;
            try
            {
                foreach (string rawLine in File.ReadLines(path))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line[0] == '#') continue;
                    string[] parts = line.Split(',', 3);
                    if (parts.Length < 3) continue;
                    if (!TryParseHexInt(parts[0], out int lineDev) || lineDev != deviceId) continue;
                    if (!TryParseHexInt(parts[1], out int lineRev)) continue;
                    if (revisionId >= 0 && lineRev != revisionId) continue;
                    string name = parts[2].Trim();
                    if (name.Length > 0)
                        return NormalizeGpuMarketingName(name, "AMD");
                }
            }
            catch { }
        }
        return null;
    }

    internal static (string? Exact, string? Family) LookupBuiltInPciGpuName(string vendor, int deviceId, int revisionId)
    {
        if (vendor == "AMD")
        {
            string? exact = (deviceId, revisionId) switch
            {
                // RDNA 4 (Navi 48 / Navi 44)
                (0x7550, 0xC0) => "AMD Radeon RX 9070 XT",
                (0x7550, 0xC3) => "AMD Radeon RX 9070",
                (0x7590, 0xC0) => "AMD Radeon RX 9060 XT",
                // RDNA 3 (Navi 31 / Navi 32 / Navi 33)
                (0x744C, 0xC8) => "AMD Radeon RX 7900 XTX",
                (0x744C, 0xCC) => "AMD Radeon RX 7900 XT",
                (0x744C, 0xCE) => "AMD Radeon RX 7900 GRE",
                (0x744C, 0xCF) => "AMD Radeon RX 7900M",
                (0x747E, 0xC8) => "AMD Radeon RX 7800 XT",
                (0x7480, 0xC0) => "AMD Radeon RX 7600 XT",
                (0x7480, 0xC7) => "AMD Radeon RX 7600M XT",
                (0x7480, 0xCF) => "AMD Radeon RX 7600",
                // RDNA 2 (Navi 21 / Navi 22 / Navi 23)
                (0x73BF, 0xC0) => "AMD Radeon RX 6900 XT",
                (0x73BF, 0xC1) => "AMD Radeon RX 6800 XT",
                (0x73BF, 0xC3) => "AMD Radeon RX 6800",
                (0x73BF, 0xC7) => "AMD Radeon RX 6900 XT",
                (0x73AF, 0xC0) => "AMD Radeon RX 6950 XT",
                _ => null,
            };

            string? family = deviceId switch
            {
                0x7550 => "AMD Radeon RX 9070 Series",
                0x7590 => "AMD Radeon RX 9060 Series",
                0x744C => "AMD Radeon RX 7900 Series",
                0x747E => "AMD Radeon RX 7700 / 7800 XT",
                0x7480 => "AMD Radeon RX 7600 Series",
                0x73BF => "AMD Radeon RX 6800 / 6900 Series",
                0x73AF => "AMD Radeon RX 6900 / 6950 XT",
                0x73DF => "AMD Radeon RX 6700 / 6750 XT",
                0x73EF => "AMD Radeon RX 6650 XT",
                0x73FF => "AMD Radeon RX 6600 / 6600 XT",
                0x743F => "AMD Radeon RX 6400 / 6500 XT",
                0x731F => "AMD Radeon RX 5700 / 5700 XT",
                0x7340 => "AMD Radeon RX 5500 XT",
                _ => null,
            };

            return (exact, family);
        }

        if (vendor == "Intel")
        {
            string? exact = deviceId switch
            {
                0xE20B => "Intel Arc B580",
                0xE20C => "Intel Arc B570",
                0x56A0 => "Intel Arc A770",
                0x56A1 => "Intel Arc A750",
                0x56A2 => "Intel Arc A580",
                0x56A5 => "Intel Arc A380",
                0x56A6 => "Intel Arc A310",
                _ => null,
            };
            return (exact, null);
        }

        return (null, null);
    }

    internal static bool IsGenericPciDeviceName(string? name) =>
        string.IsNullOrWhiteSpace(name) ||
        Regex.IsMatch(name, @"\bDevice\s+[0-9a-fA-F]{4}\b", RegexOptions.IgnoreCase);

    internal static bool IsGenericGpuName(string? name)
    {
        if (IsGenericPciDeviceName(name)) return true;
        string s = name!.Trim();
        return s.Equals("AMD Radeon Graphics", StringComparison.OrdinalIgnoreCase) ||
               s.Equals("AMD Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase) ||
               s.Equals("AMD Radeon Vega Graphics", StringComparison.OrdinalIgnoreCase) ||
               s.Equals("AMD Radeon GPU", StringComparison.OrdinalIgnoreCase) ||
               s.Equals("Intel Graphics", StringComparison.OrdinalIgnoreCase) ||
               s.Equals("Intel GPU", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeGpuMarketingName(string raw, string vendor)
    {
        string s = raw.Trim();
        if (vendor == "AMD" && !s.StartsWith("AMD", StringComparison.OrdinalIgnoreCase))
            return "AMD " + s;
        if (vendor == "Intel" && !s.StartsWith("Intel", StringComparison.OrdinalIgnoreCase))
            return "Intel " + s;
        return s;
    }

    private static bool TryReadPciHex(string path, out int value)
    {
        value = 0;
        try
        {
            return File.Exists(path) && TryParseHexInt(File.ReadAllText(path), out value);
        }
        catch { return false; }
    }

    private static bool TryParseHexInt(string raw, out int value)
    {
        value = 0;
        string s = raw.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        return s.Length > 0 && int.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    internal static string CleanLspciGpuName(string raw, string vendor)
    {
        // Clean verbose lspci strings like:
        // "Advanced Micro Devices, Inc. [AMD/ATI] Strix [Radeon 880M / 890M] (rev c7)" -> "AMD Radeon 880M / 890M"
        string s = raw;
        int revIdx = s.IndexOf(" (rev ", StringComparison.OrdinalIgnoreCase);
        if (revIdx > 0) s = s[..revIdx].Trim();

        int lastOpen = s.LastIndexOf('[');
        int lastClose = s.LastIndexOf(']');
        if (lastOpen >= 0 && lastClose > lastOpen + 2)
        {
            string inner = s[(lastOpen + 1)..lastClose].Trim();
            if (!inner.Equals("AMD/ATI", StringComparison.OrdinalIgnoreCase))
                return NormalizeGpuMarketingName(inner, vendor);
        }
        return s.Replace("Advanced Micro Devices, Inc. [AMD/ATI] ", "AMD ", StringComparison.OrdinalIgnoreCase)
                .Replace("Intel Corporation ", "Intel ", StringComparison.OrdinalIgnoreCase)
                .Trim();
    }

    private static string ReadLinuxKernelRelease()
    {
        try { return File.Exists("/proc/sys/kernel/osrelease") ? "Kernel " + File.ReadAllText("/proc/sys/kernel/osrelease").Trim() : ""; }
        catch { return ""; }
    }

    private static int ReadAmdActiveSclkMhz(string devDir, string? hwmonDir)
    {
        int dpm = ReadAmdActiveDpmClockMhz(Path.Combine(devDir, "pp_dpm_sclk"));
        if (dpm > 0) return dpm;
        return ReadHwmonFreqMhz(hwmonDir, "freq1_input");
    }

    private static int ReadAmdActiveMclkMhz(string devDir, string? hwmonDir)
    {
        int dpm = ReadAmdActiveDpmClockMhz(Path.Combine(devDir, "pp_dpm_mclk"));
        if (dpm > 0) return dpm;
        return ReadHwmonFreqMhz(hwmonDir, "freq2_input");
    }

    private static int ReadAmdActiveDpmClockMhz(string path)
    {
        try
        {
            if (!File.Exists(path)) return 0;
            foreach (string line in File.ReadLines(path))
            {
                if (!line.Contains('*')) continue;
                int m = ParseMaxMhzInLine(line);
                if (m > 0) return m;
            }
        }
        catch { }
        return 0;
    }

    private static int ReadHwmonFreqMhz(string? hwmonDir, string fileName)
    {
        if (string.IsNullOrEmpty(hwmonDir)) return 0;
        try
        {
            long hz = ReadLongFile(Path.Combine(hwmonDir, fileName));
            return hz > 0 ? (int)Math.Round(hz / 1_000_000.0) : 0;
        }
        catch { return 0; }
    }

    private static int ReadAmdDpmMaxSclkMhz(string devDir)
    {
        try
        {
            string f = Path.Combine(devDir, "pp_dpm_sclk");
            if (!File.Exists(f)) return 0;
            int maxFound = 0;
            foreach (string line in File.ReadLines(f))
            {
                int m = ParseMaxMhzInLine(line);
                if (m > maxFound) maxFound = m;
            }
            return maxFound;
        }
        catch { return 0; }
    }

    internal static int ReadAmdOdMaxSclkMhz(string odPath)
    {
        try
        {
            bool inOdSclk = false;
            int odSclkMax = 0;
            int rangeSclkMax = 0;
            foreach (string rawLine in File.ReadLines(odPath))
            {
                string line = rawLine.Trim();
                if (line.Length == 0) continue;

                if (line.StartsWith("OD_SCLK:", StringComparison.OrdinalIgnoreCase))
                {
                    inOdSclk = true;
                    continue;
                }
                if (line.StartsWith("OD_", StringComparison.OrdinalIgnoreCase))
                {
                    inOdSclk = false;
                    continue;
                }

                if (inOdSclk)
                {
                    int m = ParseMaxMhzInLine(line);
                    if (m > odSclkMax) odSclkMax = m;
                }
                else if (line.StartsWith("SCLK:", StringComparison.OrdinalIgnoreCase))
                {
                    int m = ParseMaxMhzInLine(line);
                    if (m > rangeSclkMax) rangeSclkMax = m;
                }
            }
            return odSclkMax > 0 ? odSclkMax : rangeSclkMax;
        }
        catch { }
        return 0;
    }

    private static int ParseMaxMhzInLine(string line)
    {
        int maxFound = 0;
        foreach (string tok in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            string clean = tok.TrimEnd('*', ',');
            if (clean.EndsWith("Mhz", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(clean[..^3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m) &&
                m > maxFound)
            {
                maxFound = m;
            }
        }
        return maxFound;
    }

    internal static string ReadDrmPcieLink(string devDir)
    {
        try
        {
            string speedPath = Path.Combine(devDir, "current_link_speed");
            string widthPath = Path.Combine(devDir, "current_link_width");
            int width = ReadIntFile(widthPath);
            if (width <= 0) return "";

            int gen = 0;
            if (File.Exists(speedPath))
            {
                string raw = File.ReadAllText(speedPath).Trim();
                string firstTok = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                if (double.TryParse(firstTok, NumberStyles.Float, CultureInfo.InvariantCulture, out double gt))
                {
                    gen = gt switch
                    {
                        >= 60.0 => 6,
                        >= 30.0 => 5,
                        >= 15.0 => 4,
                        >= 7.5 => 3,
                        >= 4.5 => 2,
                        >= 2.0 => 1,
                        _ => 0,
                    };
                }
            }
            return gen > 0 ? $"PCIe Gen {gen} x{width}" : $"PCIe x{width}";
        }
        catch { return ""; }
    }

    internal static (int CoreC, double HotspotC) ReadHwmonGpuTemps(string hwmonDir)
    {
        int edgeC = 0;
        double junctionC = 0;
        bool hasLabels = false;
        try
        {
            foreach (string inp in Directory.GetFiles(hwmonDir, "temp*_input").OrderBy(f => f))
            {
                long milli = ReadLongFile(inp);
                if (milli <= 0) continue;
                string lblPath = inp.Replace("_input", "_label");
                string lbl = "";
                try { if (File.Exists(lblPath)) lbl = File.ReadAllText(lblPath).Trim().ToLowerInvariant(); } catch { }
                if (lbl.Length > 0)
                {
                    hasLabels = true;
                    if (lbl.Contains("edge") || lbl.Contains("pkg") || lbl.Contains("gpu"))
                    {
                        if (edgeC <= 0) edgeC = (int)Math.Round(milli / 1000.0);
                    }
                    else if (lbl.Contains("junction") || lbl.Contains("hotspot"))
                    {
                        if (junctionC <= 0) junctionC = Math.Round(milli / 1000.0, 1);
                    }
                }
            }
        }
        catch { }

        if (!hasLabels)
        {
            long t1 = ReadLongFile(Path.Combine(hwmonDir, "temp1_input"));
            if (t1 > 0) edgeC = (int)Math.Round(t1 / 1000.0);
            long t2 = ReadLongFile(Path.Combine(hwmonDir, "temp2_input"));
            if (t2 > 0) junctionC = Math.Round(t2 / 1000.0, 1);
        }
        else if (edgeC <= 0 && junctionC > 0)
        {
            edgeC = (int)Math.Round(junctionC);
        }
        return (edgeC, junctionC);
    }

    internal static int ReadHwmonGpuFanPct(string hwmonDir)
    {
        string pwmPath = Path.Combine(hwmonDir, "pwm1");
        if (File.Exists(pwmPath))
        {
            int pwm = ReadIntFile(pwmPath);
            int pwmMax = ReadIntFile(Path.Combine(hwmonDir, "pwm1_max"));
            if (pwmMax <= 0) pwmMax = 255;
            return (int)Math.Clamp(Math.Round(pwm * 100.0 / pwmMax), 0, 100);
        }
        int rpm = ReadIntFile(Path.Combine(hwmonDir, "fan1_input"));
        int maxRpm = ReadIntFile(Path.Combine(hwmonDir, "fan1_max"));
        if (rpm > 0 && maxRpm > 0)
            return (int)Math.Clamp(Math.Round(rpm * 100.0 / maxRpm), 0, 100);
        return 0;
    }

    private static int ReadIntFile(string path)
    {
        try { return File.Exists(path) && int.TryParse(File.ReadAllText(path).Trim(), out int v) ? v : 0; }
        catch { return 0; }
    }

    private static long ReadLongFile(string path)
    {
        try { return File.Exists(path) && long.TryParse(File.ReadAllText(path).Trim(), out long v) ? v : 0; }
        catch { return 0; }
    }

    private static bool ReadMicroFile(string path, out double value)
    {
        value = 0;
        try
        {
            if (!File.Exists(path)) return false;
            if (long.TryParse(File.ReadAllText(path).Trim(), out long u))
            {
                value = u / 1_000_000.0;
                return true;
            }
        }
        catch { }
        return false;
    }

    public void Dispose()
    {
        try { RestoreGpuBiosFan(); } catch { }
        if (_nvmlReady)
        {
            try { nvmlShutdown(); } catch { }
            _nvmlReady = false;
        }
    }
}
