using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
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
    public bool IsTuningSupported => _nvmlReady || (_drmVendor == "AMD" && !string.IsNullOrEmpty(_drmHwmonDir));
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

    public LinuxGpuService(LinuxCpuSensorService cpu, string? drmRootOverride = null, LinuxHandheldService? handheld = null)
    {
        _cpu = cpu;
        _handheld = handheld;
        if (drmRootOverride == null)
            TryInitNvidia();
        if (!_nvmlReady)
            TryInitDrmSysfs(drmRootOverride ?? "/sys/class/drm");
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

    private void TryInitDrmSysfs(string drmRoot)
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
                double maxW = 0;
                if (!string.IsNullOrEmpty(hwDir))
                    ReadMicroFile(Path.Combine(hwDir, "power1_cap_max"), out maxW);

                long score = (vramMb >= 2048 ? 100_000 : 0) + vramMb + (long)(maxW * 100) + (vendor == "AMD" ? 500 : 0);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestDev = dev;
                    bestHwmon = hwDir;
                    bestVendor = vendor;
                }
            }

            if (bestDev == null || bestVendor == null) return;

            _drmDeviceDir = bestDev;
            _drmHwmonDir = bestHwmon;
            _drmVendor = bestVendor;
            Vendor = _drmVendor;

            _drmGpuName = DetectDrmGpuName(bestDev, _drmVendor);
            GpuName = _drmGpuName;
            DriverVersion = ReadLinuxKernelRelease();

            bool hasHwmonPowerCap = false;
            if (!string.IsNullOrEmpty(_drmHwmonDir))
            {
                if (ReadMicroFile(Path.Combine(_drmHwmonDir, "power1_cap_default"), out double defW) && defW > 0)
                {
                    PowerDefaultW = (int)Math.Round(defW);
                    hasHwmonPowerCap = true;
                }
                if (ReadMicroFile(Path.Combine(_drmHwmonDir, "power1_cap_min"), out double minW) && minW > 0)
                    PowerMinW = (int)Math.Round(minW);
                if (ReadMicroFile(Path.Combine(_drmHwmonDir, "power1_cap_max"), out double maxW) && maxW > 0)
                {
                    PowerMaxW = (int)Math.Round(maxW);
                    hasHwmonPowerCap = true;
                }
                if (PowerDefaultW <= 0 && PowerMaxW > 0) PowerDefaultW = PowerMaxW;
            }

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
            if (IsAmdOverdriveEnabled)
            {
                int parsedMax = ReadAmdOdMaxSclkMhz(odPath);
                if (parsedMax > 0) _drmMaxClockMhz = parsedMax;
                else if (_handheld != null && _handheld.GpuClockMaxRangeMhz > 0) _drmMaxClockMhz = _handheld.GpuClockMaxRangeMhz;
            }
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
            int clkMhz = ReadAmdActiveSclkMhz(_drmDeviceDir);
            int vramUsedMb = (int)(ReadLongFile(Path.Combine(_drmDeviceDir, "mem_info_vram_used")) / (1024 * 1024));
            int vramTotalMb = (int)(ReadLongFile(Path.Combine(_drmDeviceDir, "mem_info_vram_total")) / (1024 * 1024));

            if (!string.IsNullOrEmpty(_drmHwmonDir))
            {
                temp = (int)Math.Round(ReadLongFile(Path.Combine(_drmHwmonDir, "temp1_input")) / 1000.0);
                long hsMilli = ReadLongFile(Path.Combine(_drmHwmonDir, "temp2_input"));
                if (hsMilli > 0) hotspot = Math.Round(hsMilli / 1000.0, 1);

                if (ReadMicroFile(Path.Combine(_drmHwmonDir, "power1_average"), out double pAvg))
                    powerW = Math.Round(pAvg, 1);
                else if (ReadMicroFile(Path.Combine(_drmHwmonDir, "power1_input"), out double pInp))
                    powerW = Math.Round(pInp, 1);

                if (ReadMicroFile(Path.Combine(_drmHwmonDir, "power1_cap"), out double pCap) && pCap > 0)
                    limW = (int)Math.Round(pCap);
                else if (_handheld != null && _handheld.SupportsTdpControl)
                    limW = _handheld.ReadCurrentSplW();

                int pwm = ReadIntFile(Path.Combine(_drmHwmonDir, "pwm1"));
                fanPct = (int)Math.Clamp(Math.Round(pwm * 100.0 / 255.0), 0, 100);

                long mv = ReadLongFile(Path.Combine(_drmHwmonDir, "in0_input"));
                if (mv > 0) voltMv = mv;
            }

            TickGpuFanCurve(temp);

            return new LinuxTelemetrySnapshot
            {
                GpuName = GpuName,
                GpuVendor = _drmVendor,
                DriverVersion = DriverVersion,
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
                VramUsedMb = vramUsedMb,
                VramTotalMb = vramTotalMb,
                VoltageMv = voltMv,
                PState = load > 15 ? "P0" : "Idle",
                CoreVfOffsetMhz = _activeVfOffsetMhz,
                SupportsVfOffset = IsAmdOverdriveEnabled,
                SupportsPowerLimit = _drmVendor == "AMD" && !string.IsNullOrEmpty(_drmHwmonDir),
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
            if (r.Ok) _activeProfileId = profileId;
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

    public (bool Ok, string Message) ApplyCustomTuning(int vfOffset, int maxClockMhz, int powerWatts, int memOffsetMhz)
    {
        if (!LinuxEnvironment.IsRoot() && LinuxDaemonClient.IsAvailable())
        {
            var r = LinuxDaemonClient.Call("gpu_apply_custom", new { vfOffset, maxClockMhz, powerWatts, memOffsetMhz });
            if (r.Ok)
            {
                _activeVfOffsetMhz = vfOffset;
                _activeClockCapMhz = maxClockMhz;
                _activeMemOffsetMhz = memOffsetMhz;
            }
            return r;
        }
        if (!LinuxEnvironment.IsRoot())
            return (false, "Click 'Enable Tuning' in the top bar to start the background tuning daemon.");

        int clampedW = Math.Clamp(powerWatts > 0 ? powerWatts : PowerDefaultW, Math.Max(50, PowerMinW), Math.Max(PowerDefaultW, PowerMaxW));

        if (_nvmlReady)
        {
            try
            {
                var notes = new List<string>();
                // Safe crash-proof order: raise power first, cap clock before raising V/F, drop V/F before uncapping
                int rcPow = nvmlDeviceSetPowerManagementLimit(_nvDevice, (uint)(clampedW * 1000));
                if (rcPow != 0) notes.Add($"power limit code {rcPow}");

                if (maxClockMhz <= 0)
                {
                    if (_nvSupportsVf && !TrySetNvVfOffset(vfOffset)) notes.Add("V/F unsupported");
                    int rcClk = nvmlDeviceResetGpuLockedClocks(_nvDevice);
                    if (rcClk != 0) notes.Add($"clock reset code {rcClk}");
                }
                else
                {
                    int rcClk = nvmlDeviceSetGpuLockedClocks(_nvDevice, 210, (uint)maxClockMhz);
                    if (rcClk != 0) notes.Add($"clock cap code {rcClk}");
                    if (_nvSupportsVf && !TrySetNvVfOffset(vfOffset)) notes.Add("V/F unsupported");
                }

                if (memOffsetMhz != _activeMemOffsetMhz)
                {
                    try { nvmlDeviceSetMemClkVfOffset(_nvDevice, memOffsetMhz); } catch { }
                    _activeMemOffsetMhz = memOffsetMhz;
                }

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
                string capFile = Path.Combine(_drmHwmonDir, "power1_cap");
                if (File.Exists(capFile))
                    File.WriteAllText(capFile, ((long)clampedW * 1_000_000L).ToString(CultureInfo.InvariantCulture));

                string odFile = Path.Combine(_drmDeviceDir, "pp_od_clk_voltage");
                if (IsAmdOverdriveEnabled && File.Exists(odFile))
                {
                    if (maxClockMhz > 0) File.WriteAllText(odFile, $"s 1 {maxClockMhz}\n");
                    if (vfOffset < 0) File.WriteAllText(odFile, $"vo {vfOffset}\n");
                    File.WriteAllText(odFile, "c\n");
                }

                _activeVfOffsetMhz = vfOffset;
                _activeClockCapMhz = maxClockMhz;
                return (true, $"AMD sysfs applied • {clampedW}W" + (IsAmdOverdriveEnabled ? $" • {vfOffset} mV" : ""));
            }
            catch (Exception ex)
            {
                return (false, $"AMD sysfs write failed: {ex.Message}");
            }
        }

        return (false, "No tunable NVIDIA or AMD GPU detected.");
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
        _lastAppliedFanPct = target;

        if (_nvmlReady)
        {
            for (uint i = 0; i < Math.Max(1u, _nvNumFans); i++)
            {
                try { nvmlDeviceSetFanSpeed_v2(_nvDevice, i, (uint)target); } catch { }
            }
        }
        else if (_drmVendor == "AMD" && !string.IsNullOrEmpty(_drmHwmonDir))
        {
            try
            {
                string en = Path.Combine(_drmHwmonDir, "pwm1_enable");
                string pwm = Path.Combine(_drmHwmonDir, "pwm1");
                if (File.Exists(en)) File.WriteAllText(en, "1");
                if (File.Exists(pwm)) File.WriteAllText(pwm, ((int)Math.Round(target * 255.0 / 100.0)).ToString(CultureInfo.InvariantCulture));
            }
            catch { }
        }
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

    private static string DetectDrmGpuName(string devDir, string vendor)
    {
        try
        {
            string uevent = Path.Combine(devDir, "uevent");
            if (File.Exists(uevent))
            {
                foreach (string line in File.ReadLines(uevent))
                {
                    if (line.StartsWith("PCI_SLOT_NAME="))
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
        return vendor == "AMD" ? "AMD Radeon GPU" : "Intel GPU";
    }

    private static string CleanLspciGpuName(string raw, string vendor)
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
            {
                if (vendor == "AMD" && !inner.StartsWith("AMD", StringComparison.OrdinalIgnoreCase))
                    return "AMD " + inner;
                if (vendor == "Intel" && !inner.StartsWith("Intel", StringComparison.OrdinalIgnoreCase))
                    return "Intel " + inner;
                return inner;
            }
        }
        return s.Replace("Advanced Micro Devices, Inc. [AMD/ATI] ", "AMD ", StringComparison.OrdinalIgnoreCase).Trim();
    }

    private static string ReadLinuxKernelRelease()
    {
        try { return File.Exists("/proc/sys/kernel/osrelease") ? "Kernel " + File.ReadAllText("/proc/sys/kernel/osrelease").Trim() : ""; }
        catch { return ""; }
    }

    private static int ReadAmdActiveSclkMhz(string devDir)
    {
        try
        {
            string f = Path.Combine(devDir, "pp_dpm_sclk");
            if (!File.Exists(f)) return 0;
            foreach (string line in File.ReadLines(f))
            {
                if (!line.Contains('*')) continue;
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                foreach (string tok in parts)
                {
                    if (tok.EndsWith("Mhz", StringComparison.OrdinalIgnoreCase) && int.TryParse(tok[..^3], out int m))
                        return m;
                }
            }
        }
        catch { }
        return 0;
    }

    private static int ReadAmdOdMaxSclkMhz(string odPath)
    {
        try
        {
            foreach (string line in File.ReadLines(odPath))
            {
                if (!line.TrimStart().StartsWith("SCLK:", StringComparison.OrdinalIgnoreCase)) continue;
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                int maxFound = 0;
                foreach (string tok in parts)
                {
                    if (tok.EndsWith("Mhz", StringComparison.OrdinalIgnoreCase) && int.TryParse(tok[..^3], out int m) && m > maxFound)
                        maxFound = m;
                }
                if (maxFound > 0) return maxFound;
            }
        }
        catch { }
        return 0;
    }

    private static int ReadIntFile(string path) =>
        File.Exists(path) && int.TryParse(File.ReadAllText(path).Trim(), out int v) ? v : 0;

    private static long ReadLongFile(string path) =>
        File.Exists(path) && long.TryParse(File.ReadAllText(path).Trim(), out long v) ? v : 0;

    private static bool ReadMicroFile(string path, out double value)
    {
        value = 0;
        if (!File.Exists(path)) return false;
        if (long.TryParse(File.ReadAllText(path).Trim(), out long u))
        {
            value = u / 1_000_000.0;
            return true;
        }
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
