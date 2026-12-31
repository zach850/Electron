using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using ElectronNative.Models;
using Microsoft.Win32;

namespace ElectronNative.Services;

/// <summary>
/// Direct in-process NVIDIA NVML (nvml.dll) P/Invoke telemetry, power/clock tuning,
/// and custom fan curve controller. Zero external process spawns (<0.05 ms per poll!).
/// </summary>
public sealed class NvmlService : IDisposable
{
    private const int NVML_SUCCESS = 0;
    private const int NVML_TEMPERATURE_GPU = 0;
    private const int NVML_CLOCK_GRAPHICS = 0;
    private const int NVML_CLOCK_MEM = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization
    {
        public uint Gpu;
        public uint Memory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlMemory
    {
        public ulong Total;
        public ulong Free;
        public ulong Used;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint Low;
        public uint High;
        public ulong ToUInt64() => ((ulong)High << 32) | Low;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    private struct NvmlPciInfo
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 16)]
        public string busIdLegacy;
        public uint domain;
        public uint bus;
        public uint device;
        public uint pciDeviceId;
        public uint pciSubSystemId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string busId;
    }

    [DllImport("nvml.dll", EntryPoint = "nvmlInit_v2")]
    private static extern int nvmlInit_v2();

    [DllImport("nvml.dll", EntryPoint = "nvmlShutdown")]
    private static extern int nvmlShutdown();

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetCount_v2")]
    private static extern int nvmlDeviceGetCount_v2(out uint deviceCount);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetHandleByIndex_v2")]
    private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetName")]
    private static extern int nvmlDeviceGetName(IntPtr device, StringBuilder name, uint length);

    [DllImport("nvml.dll", EntryPoint = "nvmlSystemGetDriverVersion")]
    private static extern int nvmlSystemGetDriverVersion(StringBuilder version, uint length);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetTemperature")]
    private static extern int nvmlDeviceGetTemperature(IntPtr device, int sensorType, out uint temp);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetFanSpeed")]
    private static extern int nvmlDeviceGetFanSpeed(IntPtr device, out uint speed);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetNumFans")]
    private static extern int nvmlDeviceGetNumFans(IntPtr device, out uint numFans);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceSetFanSpeed_v2")]
    private static extern int nvmlDeviceSetFanSpeed_v2(IntPtr device, uint fan, uint speed);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceSetDefaultFanSpeed_v2")]
    private static extern int nvmlDeviceSetDefaultFanSpeed_v2(IntPtr device, uint fan);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetUtilizationRates")]
    private static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out NvmlUtilization util);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetMemoryInfo")]
    private static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out NvmlMemory mem);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetBAR1MemoryInfo")]
    private static extern int nvmlDeviceGetBAR1MemoryInfo(IntPtr device, out NvmlMemory bar1);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetPciInfo_v3")]
    private static extern int nvmlDeviceGetPciInfo_v3(IntPtr device, out NvmlPciInfo pci);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetPowerUsage")]
    private static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint powerMw);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetPowerManagementLimit")]
    private static extern int nvmlDeviceGetPowerManagementLimit(IntPtr device, out uint limitMw);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetPowerManagementDefaultLimit")]
    private static extern int nvmlDeviceGetPowerManagementDefaultLimit(IntPtr device, out uint defaultMw);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetPowerManagementLimitConstraints")]
    private static extern int nvmlDeviceGetPowerManagementLimitConstraints(IntPtr device, out uint minMw, out uint maxMw);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceSetPowerManagementLimit")]
    private static extern int nvmlDeviceSetPowerManagementLimit(IntPtr device, uint limitMw);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetClockInfo")]
    private static extern int nvmlDeviceGetClockInfo(IntPtr device, int clockType, out uint clockMhz);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetMaxClockInfo")]
    private static extern int nvmlDeviceGetMaxClockInfo(IntPtr device, int clockType, out uint clockMhz);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceSetGpuLockedClocks")]
    private static extern int nvmlDeviceSetGpuLockedClocks(IntPtr device, uint minMhz, uint maxMhz);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceResetGpuLockedClocks")]
    private static extern int nvmlDeviceResetGpuLockedClocks(IntPtr device);

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlClockOffset
    {
        public uint Version;
        public int Type;
        public int PState;
        public int ClockOffsetMhz;
        public int MinClockOffsetMhz;
        public int MaxClockOffsetMhz;
    }

    private static uint ClockOffsetStructVersion => (uint)((1 << 24) | Marshal.SizeOf<NvmlClockOffset>());

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetClockOffsets")]
    private static extern int nvmlDeviceGetClockOffsets(IntPtr device, ref NvmlClockOffset info);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceSetClockOffsets")]
    private static extern int nvmlDeviceSetClockOffsets(IntPtr device, ref NvmlClockOffset info);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetGpcClkVfOffset")]
    private static extern int nvmlDeviceGetGpcClkVfOffset(IntPtr device, out int offset);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceSetGpcClkVfOffset")]
    private static extern int nvmlDeviceSetGpcClkVfOffset(IntPtr device, int offset);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetGpcClkMinMaxVfOffset")]
    private static extern int nvmlDeviceGetGpcClkMinMaxVfOffset(IntPtr device, out int minOffset, out int maxOffset);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetMemClkVfOffset")]
    private static extern int nvmlDeviceGetMemClkVfOffset(IntPtr device, out int offset);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceSetMemClkVfOffset")]
    private static extern int nvmlDeviceSetMemClkVfOffset(IntPtr device, int offset);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetVbiosVersion")]
    private static extern int nvmlDeviceGetVbiosVersion(IntPtr device, StringBuilder version, uint length);

    [DllImport("nvml.dll", EntryPoint = "nvmlSystemGetCudaDriverVersion_v2")]
    private static extern int nvmlSystemGetCudaDriverVersion_v2(out int cudaDriverVersion);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetMaxPcieLinkGeneration")]
    private static extern int nvmlDeviceGetMaxPcieLinkGeneration(IntPtr device, out uint maxGen);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetMaxPcieLinkWidth")]
    private static extern int nvmlDeviceGetMaxPcieLinkWidth(IntPtr device, out uint maxWidth);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetCurrentClocksEventReasons")]
    private static extern int nvmlDeviceGetCurrentClocksEventReasons(IntPtr device, out ulong reasons);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetEncoderUtilization")]
    private static extern int nvmlDeviceGetEncoderUtilization(IntPtr device, out uint util, out uint samplingPeriodUs);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetDecoderUtilization")]
    private static extern int nvmlDeviceGetDecoderUtilization(IntPtr device, out uint util, out uint samplingPeriodUs);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetPcieThroughput")]
    private static extern int nvmlDeviceGetPcieThroughput(IntPtr device, uint counter, out uint valueKbPerSec);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetTemperatureThreshold")]
    private static extern int nvmlDeviceGetTemperatureThreshold(IntPtr device, int thresholdType, out uint temp);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetMemClkMinMaxVfOffset")]
    private static extern int nvmlDeviceGetMemClkMinMaxVfOffset(IntPtr device, out int minOffset, out int maxOffset);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetPerformanceState")]
    private static extern int nvmlDeviceGetPerformanceState(IntPtr device, out int pstate);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetCurrPcieLinkGeneration")]
    private static extern int nvmlDeviceGetCurrPcieLinkGeneration(IntPtr device, out uint gen);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetCurrPcieLinkWidth")]
    private static extern int nvmlDeviceGetCurrPcieLinkWidth(IntPtr device, out uint width);

    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetCurrentClocksThrottleReasons")]
    private static extern int nvmlDeviceGetCurrentClocksThrottleReasons(IntPtr device, out ulong reasons);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);

    private readonly NvApiService _nvapi = new();
    public CpuSensorService CpuSensors { get; } = new();
    private IGpuVendorBackend? _fallbackBackend;
    private bool _nvmlReady;
    private IntPtr _device = IntPtr.Zero;
    private string _gpuName = "System GPU";
    private string _driverVersion = "N/A";
    private string _cpuName = "Desktop CPU";
    private int _powerMinW = 100;
    private int _powerDefaultW = 220;
    private int _powerMaxW = 250;
    private int _coreClockMaxMhz = 2100;
    private int _coreVfMinMhz = -500;
    private int _coreVfMaxMhz = 1000;
    private bool _supportsVfOffset;
    private bool _useClockOffsetsV1;
    private uint _fanCount = 1;
    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasCpuSample;
    private int _lastAppliedFanPct = -1;
    private readonly FanSmoothingState _fanSmoother = new();
    private int _currentCoreVfMhz;
    private int _currentMemVfMhz;
    private int _currentClockCapMhz;
    private int _currentPowerLimitW;
    private string _cachedPcieLink = "";
    private DateTime _lastSlowNvmlPollUtc = DateTime.MinValue;
    private uint _cachedLimitMw;
    private int _cachedCoreVfOff;
    private int _cachedMemVfOff;
    private ulong _cachedThrottleBits;
    private readonly VramGuardService _vramGuard = new();

    public int GetBar1TotalMb()
    {
        if (!_nvmlReady || _device == IntPtr.Zero) return 0;
        try
        {
            if (nvmlDeviceGetBAR1MemoryInfo(_device, out var bar1) == 0 && bar1.Total > 0)
                return (int)(bar1.Total / (1024UL * 1024UL));
        }
        catch { }
        return 0;
    }

    public string? GetVbiosVersion()
    {
        if (!_nvmlReady || _device == IntPtr.Zero) return null;
        if (_cachedVbios == null)
        {
            try
            {
                var vb = new StringBuilder(64);
                _cachedVbios = nvmlDeviceGetVbiosVersion(_device, vb, (uint)vb.Capacity) == NVML_SUCCESS
                    ? vb.ToString().Trim()
                    : "—";
            }
            catch
            {
                _cachedVbios = "—";
            }
        }
        return (!string.IsNullOrWhiteSpace(_cachedVbios) && _cachedVbios != "—") ? _cachedVbios : null;
    }

    private GpuPciIdentity? _cachedPciIdentity;

    public GpuPciIdentity? GetGpuPciIdentity()
    {
        if (!_nvmlReady || _device == IntPtr.Zero) return null;
        if (_cachedPciIdentity != null) return _cachedPciIdentity;

        string vbios = GetVbiosVersion() ?? "";
        string devId = "";
        string subId = "";
        string partner = "";
        try
        {
            if (nvmlDeviceGetPciInfo_v3(_device, out var pci) == NVML_SUCCESS)
            {
                if (pci.pciDeviceId != 0)
                {
                    ushort vid = (ushort)(pci.pciDeviceId & 0xFFFF);
                    ushort did = (ushort)(pci.pciDeviceId >> 16);
                    devId = $"{vid:X4}:{did:X4}";
                }
                if (pci.pciSubSystemId != 0)
                {
                    ushort svid = (ushort)(pci.pciSubSystemId & 0xFFFF);
                    ushort sdid = (ushort)(pci.pciSubSystemId >> 16);
                    subId = $"{svid:X4}:{sdid:X4}";
                    partner = ResolveBoardPartner(svid);
                }
            }
        }
        catch { }

        _cachedPciIdentity = new GpuPciIdentity
        {
            DeviceId = devId,
            SubsystemId = subId,
            BoardPartner = partner,
            VbiosVersion = vbios,
        };
        return _cachedPciIdentity;
    }

    public static string ResolveBoardPartner(ushort subVendorId) => subVendorId switch
    {
        0x3842 => "EVGA",
        0x1043 => "ASUS",
        0x1462 => "MSI",
        0x1458 => "Gigabyte",
        0x19DA => "ZOTAC",
        0x196E => "PNY",
        0x10DE => "NVIDIA",
        0x1569 => "Palit",
        0x10B0 => "Gainward",
        0x1B4C => "GALAX",
        0x7377 => "Colorful",
        0x1028 => "Dell",
        0x103C => "HP",
        0x17AA => "Lenovo",
        0x1682 => "XFX",
        0x148C => "PowerColor",
        0x1DA2 => "Sapphire",
        _ => "",
    };

    public bool IsDirectNvmlReady => _nvmlReady || (_fallbackBackend?.IsReady ?? false);
    public bool IsNvidia => _nvmlReady;
    public string GpuVendor => _nvmlReady ? "nvidia" : (_fallbackBackend?.VendorKey ?? "unknown");
    public string GpuName => _gpuName;
    public (bool Ok, string Message) SetVendorDriverFpsCap(int fps)
        => _fallbackBackend is { IsReady: true }
            ? _fallbackBackend.SetDriverFpsCap(fps)
            : (false, "Vendor driver FPS cap unavailable.");
    public int PowerDefaultW => _nvmlReady ? _powerDefaultW : (_fallbackBackend?.PowerDefaultW ?? _powerDefaultW);
    public int PowerMaxW => _nvmlReady ? _powerMaxW : (_fallbackBackend?.PowerMaxW ?? _powerMaxW);
    public string ActiveBackendLabel => _nvmlReady ? "NVIDIA NVML + NVAPI" : (_fallbackBackend?.BackendLabel ?? "Win32");
    public FanCurveConfig FanCurve { get; } = new();
    /// <summary>When > 0, caps Smart Undervolt presets at this silicon's learned crash-free limit.</summary>
    public int LearnedSafeMaxVfOffsetMhz { get; set; }

    public event Action<int, int, int, int>? TuningApplied;
    public event Action? StockRestored;

    public NvmlService()
    {
        _cpuName = ReadCpuNameFromRegistry();
        TryInitNvml();
        if (!_nvmlReady)
        {
            var amd = new AmdRadeonBackend();
            if (amd.IsReady)
            {
                _fallbackBackend = amd;
                _gpuName = amd.GpuName;
                _driverVersion = amd.DriverVersion;
            }
            else
            {
                amd.Dispose();
                var intel = new IntelArcBackend();
                if (intel.IsReady)
                {
                    _fallbackBackend = intel;
                    _gpuName = intel.GpuName;
                    _driverVersion = intel.DriverVersion;
                }
                else
                {
                    intel.Dispose();
                }
            }
        }
        SampleCpuPercent();
    }

    public static bool IsAdministrator()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(id);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static string ReadCpuNameFromRegistry()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            var raw = key?.GetValue("ProcessorNameString")?.ToString() ?? "Desktop CPU";
            return raw.Replace("(R)", "").Replace("(TM)", "").Replace("CPU", "").Trim();
        }
        catch
        {
            return "Desktop CPU";
        }
    }

    private void TryInitNvml()
    {
        try
        {
            if (nvmlInit_v2() != NVML_SUCCESS) return;
            if (nvmlDeviceGetCount_v2(out uint count) != NVML_SUCCESS || count == 0) return;
            if (nvmlDeviceGetHandleByIndex_v2(0, out _device) != NVML_SUCCESS || _device == IntPtr.Zero) return;

            var nameBuf = new StringBuilder(128);
            if (nvmlDeviceGetName(_device, nameBuf, (uint)nameBuf.Capacity) == NVML_SUCCESS)
                _gpuName = nameBuf.ToString().Trim();

            var drvBuf = new StringBuilder(64);
            if (nvmlSystemGetDriverVersion(drvBuf, (uint)drvBuf.Capacity) == NVML_SUCCESS)
                _driverVersion = drvBuf.ToString().Trim();

            if (nvmlDeviceGetPowerManagementLimitConstraints(_device, out uint minMw, out uint maxMw) == NVML_SUCCESS)
            {
                _powerMinW = (int)Math.Round(minMw / 1000.0);
                _powerMaxW = (int)Math.Round(maxMw / 1000.0);
            }
            if (nvmlDeviceGetPowerManagementDefaultLimit(_device, out uint defMw) == NVML_SUCCESS)
                _powerDefaultW = (int)Math.Round(defMw / 1000.0);
            if (nvmlDeviceGetMaxClockInfo(_device, NVML_CLOCK_GRAPHICS, out uint maxClk) == NVML_SUCCESS && maxClk > 0)
                _coreClockMaxMhz = (int)maxClk;
            if (nvmlDeviceGetNumFans(_device, out uint fans) == NVML_SUCCESS && fans > 0)
                _fanCount = fans;

            try
            {
                var v1 = new NvmlClockOffset
                {
                    Version = ClockOffsetStructVersion,
                    Type = NVML_CLOCK_GRAPHICS,
                    PState = 0,
                };
                if (nvmlDeviceGetClockOffsets(_device, ref v1) == NVML_SUCCESS)
                {
                    _coreVfMinMhz = v1.MinClockOffsetMhz;
                    _coreVfMaxMhz = v1.MaxClockOffsetMhz;
                    _supportsVfOffset = true;
                    _useClockOffsetsV1 = true;
                }
                else if (nvmlDeviceGetGpcClkMinMaxVfOffset(_device, out int minOff, out int maxOff) == NVML_SUCCESS)
                {
                    _coreVfMinMhz = minOff;
                    _coreVfMaxMhz = maxOff;
                    _supportsVfOffset = true;
                }
                else if (nvmlDeviceGetGpcClkVfOffset(_device, out _) == NVML_SUCCESS)
                {
                    _supportsVfOffset = true;
                }
            }
            catch
            {
                _supportsVfOffset = false;
            }

            _nvmlReady = true;
        }
        catch
        {
            _nvmlReady = false;
        }
    }

    private int SampleCpuPercent()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) return 0;
        ulong i = idle.ToUInt64();
        ulong k = kernel.ToUInt64();
        ulong u = user.ToUInt64();

        if (!_hasCpuSample)
        {
            _prevIdle = i;
            _prevKernel = k;
            _prevUser = u;
            _hasCpuSample = true;
            return 0;
        }

        ulong idleDiff = i - _prevIdle;
        ulong totalDiff = (k - _prevKernel) + (u - _prevUser);
        _prevIdle = i;
        _prevKernel = k;
        _prevUser = u;

        if (totalDiff == 0) return 0;
        double busy = 1.0 - (double)idleDiff / totalDiff;
        return Math.Clamp((int)Math.Round(busy * 100.0), 0, 100);
    }

    private static (double usedGb, double totalGb) SampleSystemRam()
    {
        var mem = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref mem)) return (0, 0);
        double total = Math.Round(mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0), 1);
        double used = Math.Round((mem.ullTotalPhys - mem.ullAvailPhys) / (1024.0 * 1024.0 * 1024.0), 1);
        return (used, total);
    }

    private static string? DecodeThrottle(ulong bits)
    {
        var list = new List<string>();
        if ((bits & 0x04UL) != 0) list.Add("Power Cap");
        if ((bits & 0x08UL) != 0) list.Add("HW Slowdown");
        if ((bits & 0x20UL) != 0) list.Add("SW Thermal Cap");
        if ((bits & 0x40UL) != 0) list.Add("HW Thermal Throttle");
        if ((bits & 0x80UL) != 0) list.Add("HW Power Brake");
        return list.Count > 0 ? string.Join(", ", list) : null;
    }

    public TelemetrySnapshot Poll(FpsMonitorService? fpsMonitor = null, string? preferredExe = null, bool gameActive = false, bool lightMode = false)
    {
        int cpuPct = SampleCpuPercent();
        int cpuClockMhz = lightMode ? 0 : CpuSensors.SampleAverageCpuClockMhz();
        var (cpuTempAvail, cpuTempC) = lightMode ? (false, 0.0) : CpuSensors.SampleCpuTempC(gameActive);
        var (ramUsed, ramTotal) = SampleSystemRam();
        double selfRamMb = Math.Round(Process.GetCurrentProcess().WorkingSet64 / (1024.0 * 1024.0), 1);

        if (!_nvmlReady)
        {
            if (_fallbackBackend != null && _fallbackBackend.IsReady)
            {
                var r = _fallbackBackend.Sample();
                var fpsFallback = fpsMonitor?.GetLatest(preferredExe, r.GpuLoadPercent) ?? default;
                if (FanCurve.Enabled && _fallbackBackend.SupportsFanCurve && r.TempC > 0)
                {
                    int effTemp = _fanSmoother.ResolveEffectiveTemp(r.TempC, FanCurve.HysteresisC, FanCurve.RampDelaySeconds);
                    int targetFan = EvaluateFanCurve(effTemp);
                    if (Math.Abs(targetFan - _lastAppliedFanPct) >= 2 && _fallbackBackend.SetFanPercent(targetFan))
                        _lastAppliedFanPct = targetFan;
                }
                return new TelemetrySnapshot
                {
                    Vendor = _fallbackBackend.VendorKey,
                    GpuName = _fallbackBackend.GpuName,
                    DriverVersion = _fallbackBackend.DriverVersion,
                    TempC = r.TempC,
                    HotspotTempC = r.HotspotTempC,
                    VoltageMv = r.VoltageMv,
                    FanPercent = r.FanPercent,
                    GpuLoadPercent = r.GpuLoadPercent,
                    VramUsedMb = r.VramUsedMb,
                    VramTotalMb = r.VramTotalMb,
                    PowerDrawW = r.PowerDrawW,
                    PowerLimitW = r.PowerLimitW,
                    PowerMinW = _fallbackBackend.PowerMinW,
                    PowerDefaultW = _fallbackBackend.PowerDefaultW,
                    PowerMaxW = _fallbackBackend.PowerMaxW,
                    CoreClockMhz = r.CoreClockMhz,
                    CoreClockMaxMhz = _fallbackBackend.CoreClockMaxMhz,
                    MemClockMhz = r.MemClockMhz,
                    SupportsVfOffset = r.SupportsVfOffset,
                    CpuName = _cpuName,
                    CpuLoadPercent = cpuPct,
                    CpuClockMhz = cpuClockMhz,
                    CpuTempC = cpuTempC,
                    CpuTempAvailable = cpuTempAvail,
                    RamUsedGb = ramUsed,
                    RamTotalGb = ramTotal,
                    FpsCurrent = fpsFallback.Fps,
                    FpsBaseCurrent = fpsFallback.BaseFps,
                    IsLsfgActive = fpsFallback.IsLsfgActive,
                    FpsOnePercentLow = fpsFallback.OnePercentLow,
                    FpsZeroPointOnePercentLow = fpsFallback.ZeroPointOnePercentLow,
                    FrametimeMs = fpsFallback.FrametimeMs,
                    GpuBusyMs = fpsFallback.GpuBusyMs,
                    CpuBusyMs = fpsFallback.CpuBusyMs,
                    ActivePresentProcess = fpsFallback.ProcessName,
                    PresentMode = fpsFallback.PresentMode,
                    SelfRamMb = selfRamMb,
                    DirectNvml = false,
                };
            }

            var fpsNoGpu = fpsMonitor?.GetLatest(preferredExe) ?? default;
            return new TelemetrySnapshot
            {
                Vendor = "other",
                GpuName = _gpuName,
                DriverVersion = _driverVersion,
                CpuName = _cpuName,
                CpuLoadPercent = cpuPct,
                CpuClockMhz = cpuClockMhz,
                CpuTempC = cpuTempC,
                CpuTempAvailable = cpuTempAvail,
                RamUsedGb = ramUsed,
                RamTotalGb = ramTotal,
                FpsCurrent = fpsNoGpu.Fps,
                FpsBaseCurrent = fpsNoGpu.BaseFps,
                IsLsfgActive = fpsNoGpu.IsLsfgActive,
                FpsOnePercentLow = fpsNoGpu.OnePercentLow,
                FpsZeroPointOnePercentLow = fpsNoGpu.ZeroPointOnePercentLow,
                FrametimeMs = fpsNoGpu.FrametimeMs,
                GpuBusyMs = fpsNoGpu.GpuBusyMs,
                CpuBusyMs = fpsNoGpu.CpuBusyMs,
                ActivePresentProcess = fpsNoGpu.ProcessName,
                PresentMode = fpsNoGpu.PresentMode,
                SelfRamMb = selfRamMb,
                DirectNvml = false,
            };
        }

        nvmlDeviceGetTemperature(_device, NVML_TEMPERATURE_GPU, out uint temp);
        nvmlDeviceGetFanSpeed(_device, out uint fan);
        nvmlDeviceGetUtilizationRates(_device, out var util);
        nvmlDeviceGetMemoryInfo(_device, out var mem);
        nvmlDeviceGetPowerUsage(_device, out uint powerMw);
        nvmlDeviceGetClockInfo(_device, NVML_CLOCK_GRAPHICS, out uint coreClk);

        // Cache rarely-changing driver queries (PCIe link, power limit, V/F offsets) to avoid unnecessary
        // NVIDIA kernel RM lock contention every second during active 3D gaming!
        bool refreshSlow = _cachedLimitMw == 0 || (DateTime.UtcNow - _lastSlowNvmlPollUtc).TotalSeconds >= 10.0;
        uint memClk = 0;
        int pstate = 0;
        ulong throttleBits = 0;

        if (!lightMode)
        {
            nvmlDeviceGetClockInfo(_device, NVML_CLOCK_MEM, out memClk);
            nvmlDeviceGetPerformanceState(_device, out pstate);
            if (!gameActive || refreshSlow)
                nvmlDeviceGetCurrentClocksThrottleReasons(_device, out _cachedThrottleBits);
            throttleBits = _cachedThrottleBits;
        }

        if (refreshSlow)
        {
            _lastSlowNvmlPollUtc = DateTime.UtcNow;
            nvmlDeviceGetPowerManagementLimit(_device, out _cachedLimitMw);
            if (string.IsNullOrEmpty(_cachedPcieLink))
            {
                nvmlDeviceGetCurrPcieLinkGeneration(_device, out uint pcieGen);
                nvmlDeviceGetCurrPcieLinkWidth(_device, out uint pcieWidth);
                if (pcieGen > 0 && pcieWidth > 0)
                    _cachedPcieLink = $"PCIe Gen {pcieGen} x{pcieWidth}";
            }
            if (_supportsVfOffset)
            {
                if (_useClockOffsetsV1)
                {
                    try
                    {
                        var g = new NvmlClockOffset { Version = ClockOffsetStructVersion, Type = NVML_CLOCK_GRAPHICS, PState = 0 };
                        if (nvmlDeviceGetClockOffsets(_device, ref g) == NVML_SUCCESS) _cachedCoreVfOff = g.ClockOffsetMhz;
                        var m = new NvmlClockOffset { Version = ClockOffsetStructVersion, Type = NVML_CLOCK_MEM, PState = 0 };
                        if (nvmlDeviceGetClockOffsets(_device, ref m) == NVML_SUCCESS) _cachedMemVfOff = m.ClockOffsetMhz;
                    }
                    catch { }
                }
                else
                {
                    try { nvmlDeviceGetGpcClkVfOffset(_device, out _cachedCoreVfOff); } catch { }
                    try { nvmlDeviceGetMemClkVfOffset(_device, out _cachedMemVfOff); } catch { }
                }
            }
        }

        uint limitMw = _cachedLimitMw;
        int coreVfOff = _cachedCoreVfOff;
        int memVfOff = _cachedMemVfOff;

        // Apply active custom fan curve smoothly (with hysteresis & ramp delay) when enabled
        if (FanCurve.Enabled)
        {
            int effTemp = _fanSmoother.ResolveEffectiveTemp((int)temp, FanCurve.HysteresisC, FanCurve.RampDelaySeconds);
            int targetFan = EvaluateFanCurve(effTemp);
            if (Math.Abs(targetFan - _lastAppliedFanPct) >= 2)
            {
                if (SetFanSpeedInternal(targetFan))
                    _lastAppliedFanPct = targetFan;
            }
        }

        var (voltageMv, hotspotC) = lightMode ? (0.0, 0.0) : _nvapi.ReadSensors();
        var fps = fpsMonitor?.GetLatest(preferredExe, (int)util.Gpu) ?? default;
        int vramUsedMb = (int)(mem.Used / (1024UL * 1024UL));
        int vramTotalMb = (int)(mem.Total / (1024UL * 1024UL));
        VramGuardSnapshot? vramGuardSnap = null;
        if (!lightMode && (gameActive || (vramTotalMb > 0 && vramUsedMb * 100.0 / vramTotalMb >= 70.0)))
            vramGuardSnap = _vramGuard.SampleVramUsage();
        string topHogsStr = vramGuardSnap is { TopBackgroundHogs.Count: > 0 }
            ? string.Join(", ", vramGuardSnap.TopBackgroundHogs.Select(h => $"{h.Name} {h.DedicatedMb}M"))
            : "";

        return new TelemetrySnapshot
        {
            Vendor = "nvidia",
            GpuName = _gpuName,
            DriverVersion = _driverVersion,
            PcieLink = _cachedPcieLink,
            TempC = (int)temp,
            HotspotTempC = hotspotC,
            VoltageMv = voltageMv,
            FanPercent = (int)fan,
            GpuLoadPercent = (int)util.Gpu,
            MemLoadPercent = (int)util.Memory,
            VramUsedMb = vramUsedMb,
            VramTotalMb = vramTotalMb,
            PowerDrawW = Math.Round(powerMw / 1000.0, 1),
            PowerLimitW = (int)Math.Round(limitMw / 1000.0),
            PowerMinW = _powerMinW,
            PowerDefaultW = _powerDefaultW,
            PowerMaxW = _powerMaxW,
            CoreClockMhz = (int)coreClk,
            CoreClockMaxMhz = _coreClockMaxMhz,
            MemClockMhz = (int)memClk,
            CoreVfOffsetMhz = coreVfOff,
            MemVfOffsetMhz = memVfOff,
            CoreVfMinMhz = _coreVfMinMhz,
            CoreVfMaxMhz = _coreVfMaxMhz,
            SupportsVfOffset = _supportsVfOffset,
            PState = $"P{pstate}",
            ThrottleReason = DecodeThrottle(throttleBits),
            DirectNvml = true,
            CpuName = _cpuName,
            CpuLoadPercent = cpuPct,
            CpuClockMhz = cpuClockMhz,
            CpuTempC = cpuTempC,
            CpuTempAvailable = cpuTempAvail,
            RamUsedGb = ramUsed,
            RamTotalGb = ramTotal,
            FpsCurrent = fps.Fps,
            FpsBaseCurrent = fps.BaseFps,
            IsLsfgActive = fps.IsLsfgActive,
            FpsOnePercentLow = fps.OnePercentLow,
            FpsZeroPointOnePercentLow = fps.ZeroPointOnePercentLow,
            FrametimeMs = fps.FrametimeMs,
            GpuBusyMs = fps.GpuBusyMs,
            CpuBusyMs = fps.CpuBusyMs,
            ActivePresentProcess = fps.ProcessName,
            PresentMode = fps.PresentMode,
            SelfRamMb = selfRamMb,
            ActiveGameVramSpilloverMb = vramGuardSnap?.ActiveGameSharedSpilloverMb ?? 0,
            BackgroundVramMb = vramGuardSnap?.TotalBackgroundDedicatedMb ?? 0,
            TopBackgroundVramHogs = topHogsStr,
        };
    }

    public int EvaluateFanCurve(int tempC)
    {
        if (tempC <= FanCurve.TempLowC) return FanCurve.FanLowPct;
        if (tempC >= FanCurve.TempHighC) return FanCurve.FanHighPct;
        if (tempC <= FanCurve.TempMidC)
        {
            double f = (double)(tempC - FanCurve.TempLowC) / Math.Max(1, FanCurve.TempMidC - FanCurve.TempLowC);
            return (int)Math.Round(FanCurve.FanLowPct + f * (FanCurve.FanMidPct - FanCurve.FanLowPct));
        }
        else
        {
            double f = (double)(tempC - FanCurve.TempMidC) / Math.Max(1, FanCurve.TempHighC - FanCurve.TempMidC);
            return (int)Math.Round(FanCurve.FanMidPct + f * (FanCurve.FanHighPct - FanCurve.FanMidPct));
        }
    }

    private bool SetFanSpeedInternal(int pct)
    {
        if (!_nvmlReady) return false;
        uint clamped = (uint)Math.Clamp(pct, 30, 100);
        bool anyOk = false;
        for (uint i = 0; i < _fanCount; i++)
        {
            try
            {
                if (nvmlDeviceSetFanSpeed_v2(_device, i, clamped) == NVML_SUCCESS)
                    anyOk = true;
            }
            catch
            {
                // older driver without v2 symbol
            }
        }
        return anyOk;
    }

    public (bool Ok, string Message) SetFanCurveEnabled(bool enabled)
    {
        FanCurve.Enabled = enabled;
        _lastAppliedFanPct = -1;
        if (!enabled)
        {
            if (_nvmlReady)
            {
                for (uint i = 0; i < _fanCount; i++)
                {
                    try { nvmlDeviceSetDefaultFanSpeed_v2(_device, i); } catch { }
                }
            }
            else
            {
                _fallbackBackend?.RestoreAutoFan();
            }
            return (true, "Restored GPU fan control to automatic BIOS curve.");
        }
        if (enabled && !IsAdministrator())
        {
            FanCurve.Enabled = false;
            return (false, "Custom GPU fan control requires running Electron as Administrator.");
        }
        return (true, $"Custom GPU fan curve active ({ActiveBackendLabel}).");
    }

    public (bool Ok, string Message) ApplyTuning(int? powerWatts, int? maxClockMhz)
    {
        if (!_nvmlReady)
            return (false, "Direct NVML GPU tuning requires an NVIDIA GPU with NVML driver.");

        var applied = new List<string>();
        if (powerWatts.HasValue && powerWatts.Value > 0)
        {
            int clamped = Math.Clamp(powerWatts.Value, _powerMinW, _powerMaxW);
            int rc = nvmlDeviceSetPowerManagementLimit(_device, (uint)(clamped * 1000));
            if (rc != NVML_SUCCESS)
            {
                return (false, IsAdministrator()
                    ? $"NVML rejected power limit {clamped}W (error {rc})."
                    : "Changing GPU Power Limit requires running Electron as Administrator.");
            }
            applied.Add($"Power Limit → {clamped}W");
        }

        if (maxClockMhz.HasValue)
        {
            if (maxClockMhz.Value <= 0)
            {
                nvmlDeviceResetGpuLockedClocks(_device);
                applied.Add("Boost Clock → Stock Curve");
            }
            else
            {
                uint cap = (uint)Math.Clamp(maxClockMhz.Value, 600, Math.Max(2200, _coreClockMaxMhz));
                int rc = nvmlDeviceSetGpuLockedClocks(_device, 210, cap);
                if (rc != NVML_SUCCESS)
                {
                    return (false, IsAdministrator()
                        ? $"NVML rejected clock cap {cap} MHz (error {rc})."
                        : "Capping GPU Boost Clocks requires running Electron as Administrator.");
                }
                applied.Add($"Max Boost → {cap} MHz");
            }
        }

        return (true, applied.Count > 0 ? string.Join(" • ", applied) : "Applied.");
    }

    private string? _cachedVbios;
    private string? _cachedCuda;
    private string? _cachedPcieMax;
    private int _cachedSlowdownTemp;
    private int _cachedShutdownTemp;
    private int _cachedMemMaxMhz;

    /// <summary>
    /// On-demand deep GPU telemetry (GPU-Z style: PerfCap Reason, NVENC/NVDEC, Mem Controller, PCIe TX/RX, VBIOS, CUDA).
    /// ONLY polled while the Hardware tab is open — zero background overhead when hidden or in tray!
    /// </summary>
    public DeepGpuTelemetry PollDeepGpuTelemetry(TelemetrySnapshot latest)
    {
        var rec = GetSmartUndervoltRecommendation();
        if (!_nvmlReady)
        {
            return new DeepGpuTelemetry
            {
                GpuName = latest.GpuName,
                Architecture = rec.Architecture,
                DriverVersion = latest.DriverVersion,
                PcieCurrent = string.IsNullOrEmpty(latest.PcieLink) ? "—" : latest.PcieLink,
                PowerTdpPct = latest.PowerDefaultW > 0 ? Math.Round(latest.PowerDrawW * 100.0 / latest.PowerDefaultW, 1) : 0,
            };
        }

        if (_cachedVbios == null)
        {
            _ = GetVbiosVersion();
        }

        if (_cachedCuda == null)
        {
            _cachedCuda = nvmlSystemGetCudaDriverVersion_v2(out int cudaVer) == NVML_SUCCESS && cudaVer > 0
                ? $"CUDA {cudaVer / 1000}.{(cudaVer % 1000) / 10}"
                : "—";

            uint mg = 0, mw = 0;
            bool gotMax = nvmlDeviceGetMaxPcieLinkGeneration(_device, out mg) == NVML_SUCCESS &&
                          nvmlDeviceGetMaxPcieLinkWidth(_device, out mw) == NVML_SUCCESS && mg > 0 && mw > 0;
            _cachedPcieMax = gotMax ? $"PCIe Gen {mg} x{mw}" : "—";

            if (nvmlDeviceGetTemperatureThreshold(_device, 1, out uint slow) == NVML_SUCCESS) _cachedSlowdownTemp = (int)slow;
            if (nvmlDeviceGetTemperatureThreshold(_device, 0, out uint shut) == NVML_SUCCESS) _cachedShutdownTemp = (int)shut;
            if (nvmlDeviceGetMaxClockInfo(_device, NVML_CLOCK_MEM, out uint mm) == NVML_SUCCESS) _cachedMemMaxMhz = (int)mm;
        }

        int memCtrl = 0;
        if (nvmlDeviceGetUtilizationRates(_device, out var util) == NVML_SUCCESS)
            memCtrl = (int)util.Memory;

        int enc = 0, dec = 0;
        try { if (nvmlDeviceGetEncoderUtilization(_device, out uint e, out _) == NVML_SUCCESS) enc = (int)e; } catch { }
        try { if (nvmlDeviceGetDecoderUtilization(_device, out uint d, out _) == NVML_SUCCESS) dec = (int)d; } catch { }

        double txMb = 0, rxMb = 0;
        try
        {
            if (nvmlDeviceGetPcieThroughput(_device, 0, out uint txKb) == NVML_SUCCESS) txMb = Math.Round(txKb / 1024.0, 1);
            if (nvmlDeviceGetPcieThroughput(_device, 1, out uint rxKb) == NVML_SUCCESS) rxMb = Math.Round(rxKb / 1024.0, 1);
        }
        catch { }

        ulong reasons = 0;
        try
        {
            if (nvmlDeviceGetCurrentClocksEventReasons(_device, out reasons) != NVML_SUCCESS)
                nvmlDeviceGetCurrentClocksThrottleReasons(_device, out reasons);
        }
        catch
        {
            try { nvmlDeviceGetCurrentClocksThrottleReasons(_device, out reasons); } catch { }
        }

        var (perfCap, sev) = DecodePerfCap(reasons, latest.GpuLoadPercent);

        var pciId = GetGpuPciIdentity();
        string pciLabel = (pciId != null && !string.IsNullOrWhiteSpace(pciId.DeviceId))
            ? (!string.IsNullOrWhiteSpace(pciId.SubsystemId) ? $"{pciId.DeviceId}  •  Subsys {pciId.SubsystemId}" : pciId.DeviceId)
            : "—";
        string partnerLabel = (pciId != null && !string.IsNullOrWhiteSpace(pciId.BoardPartner))
            ? (pciId.BoardPartner == "NVIDIA" ? "NVIDIA (Founders Edition)" : pciId.BoardPartner)
            : "—";

        return new DeepGpuTelemetry
        {
            GpuName = latest.GpuName,
            Architecture = rec.Architecture,
            BoardPartner = partnerLabel,
            PciIds = pciLabel,
            VbiosVersion = _cachedVbios ?? "—",
            DriverVersion = latest.DriverVersion,
            CudaVersion = _cachedCuda ?? "—",
            PcieCurrent = string.IsNullOrEmpty(latest.PcieLink) ? "—" : latest.PcieLink,
            PcieMax = _cachedPcieMax ?? "—",
            PerfCapReason = perfCap,
            PerfCapSeverity = sev,
            MemControllerLoadPct = memCtrl,
            EncoderLoadPct = enc,
            DecoderLoadPct = dec,
            PcieTxMbPerSec = txMb,
            PcieRxMbPerSec = rxMb,
            SlowdownTempC = _cachedSlowdownTemp,
            ShutdownTempC = _cachedShutdownTemp,
            MemClockMaxMhz = _cachedMemMaxMhz,
            PowerTdpPct = latest.PowerDefaultW > 0 ? Math.Round(latest.PowerDrawW * 100.0 / latest.PowerDefaultW, 1) : 0,
        };
    }

    private static (string Label, string Severity) DecodePerfCap(ulong r, int gpuLoadPct)
    {
        const ulong Idle = 0x001;
        const ulong AppClocks = 0x002;
        const ulong SwPowerCap = 0x004;
        const ulong HwSlowdown = 0x008;
        const ulong SwThermal = 0x020;
        const ulong HwThermal = 0x040;
        const ulong HwPowerBrake = 0x080;

        if ((r & (HwThermal | SwThermal)) != 0) return ("Thermal Limit", "critical");
        if ((r & (HwPowerBrake | HwSlowdown)) != 0) return ("HW Power/Thermal", "critical");
        if ((r & SwPowerCap) != 0) return ("Power Limit (Pwr)", "warn");
        if ((r & AppClocks) != 0) return ("Clock Cap (UV)", "ok");
        if ((r & Idle) != 0 || gpuLoadPct < 10) return ("Idle", "idle");
        return ("Voltage / Optimal", "ok");
    }

    public SmartUndervoltRecommendation GetSmartUndervoltRecommendation()
    {
        if (!_nvmlReady && _fallbackBackend != null && _fallbackBackend.IsReady)
            return _fallbackBackend.GetUndervoltRecommendation();

        string name = _gpuName;
        string arch = "NVIDIA RTX";
        // Never artificially starve Power Limit on undervolt presets!
        // True undervolting saves watts naturally via V/F curve + clock cap; full BIOS power headroom
        // prevents power-limit clock sag in heavy DX12 games (like Battlefield 6).
        int maxBiosPct = _powerDefaultW > 0 ? Math.Clamp((int)Math.Round(_powerMaxW * 100.0 / _powerDefaultW), 100, 130) : 112;
        int coolOff = 90, coolCap = 1815, coolPow = 100;
        int sweetOff = 105, sweetCap = 1920, sweetPow = maxBiosPct;

        if (name.Contains("5090") || name.Contains("5080") || name.Contains("5070") || name.Contains("5060"))
        {
            arch = "NVIDIA Blackwell (RTX 50-Series)";
            coolOff = 120; coolCap = 2625; coolPow = 100;
            sweetOff = 150; sweetCap = 2775; sweetPow = maxBiosPct;
        }
        else if (name.Contains("4090") || name.Contains("4080") || name.Contains("4070") || name.Contains("4060"))
        {
            arch = "NVIDIA Ada Lovelace (RTX 40-Series)";
            coolOff = 105; coolCap = 2520; coolPow = 100;
            sweetOff = 135; sweetCap = 2670; sweetPow = maxBiosPct;
        }
        else if (name.Contains("3090") || name.Contains("3080") || name.Contains("3070") || name.Contains("3060"))
        {
            arch = "NVIDIA Ampere (RTX 30-Series)";
            if (name.Contains("3070"))
            {
                coolOff = 90; coolCap = 1830; coolPow = 100;
                sweetOff = 105; sweetCap = 1920; sweetPow = maxBiosPct;
            }
            else if (name.Contains("3080") || name.Contains("3090"))
            {
                coolOff = 90; coolCap = 1785; coolPow = 100;
                sweetOff = 105; sweetCap = 1875; sweetPow = maxBiosPct;
            }
            else
            {
                coolOff = 90; coolCap = 1800; coolPow = 100;
                sweetOff = 105; sweetCap = 1905; sweetPow = maxBiosPct;
            }
        }
        else if (name.Contains("2080") || name.Contains("2070") || name.Contains("2060") || name.Contains("1660"))
        {
            arch = "NVIDIA Turing (RTX 20 / GTX 16)";
            coolOff = 75; coolCap = 1770; coolPow = 100;
            sweetOff = 90; sweetCap = 1860; sweetPow = maxBiosPct;
        }
        else if (_coreClockMaxMhz >= 1500)
        {
            coolCap = (int)(Math.Round((_coreClockMaxMhz * 0.87) / 15.0) * 15);
            sweetCap = (int)(Math.Round((_coreClockMaxMhz * 0.92) / 15.0) * 15);
        }

        // Clamp offsets strictly inside driver-reported safe boundaries AND any learned silicon limit!
        int safeMaxOff = Math.Min(250, _coreVfMaxMhz > 0 ? _coreVfMaxMhz : 250);
        if (LearnedSafeMaxVfOffsetMhz > 0)
            safeMaxOff = Math.Min(safeMaxOff, LearnedSafeMaxVfOffsetMhz);
        coolOff = Math.Clamp(coolOff, 0, safeMaxOff);
        sweetOff = Math.Clamp(sweetOff, 0, safeMaxOff);
        int maxPowerOff = Math.Clamp(60, 0, safeMaxOff);

        return new SmartUndervoltRecommendation
        {
            Architecture = arch,
            GpuName = name,
            StockDefaultPowerW = _powerDefaultW,
            StockMaxBoostMhz = _coreClockMaxMhz,
            Explanation = "Unified hardware profiles: Quiet UV & Balanced UV shift the V/F curve upward and cap peak voltage without starving power; Max Power unlocks full BIOS wattage with uncapped boost.",
            Presets = new List<GpuProfilePreset>
            {
                new()
                {
                    Id = "quiet-uv",
                    Name = "Quiet",
                    Badge = $"+{coolOff} MHz • Cap {coolCap} MHz",
                    CoreVfOffsetMhz = coolOff,
                    MaxClockMhz = coolCap,
                    PowerLimitPct = coolPow,
                    EstimatedSavings = $"Undervolt • Stock Power ({_powerDefaultW}W)",
                    Description = "Undervolts & caps peak boost to keep heat and fan noise minimal.",
                },
                new()
                {
                    Id = "balanced-uv",
                    Name = "Balanced",
                    Badge = $"+{sweetOff} MHz • Cap {sweetCap} MHz",
                    CoreVfOffsetMhz = sweetOff,
                    MaxClockMhz = sweetCap,
                    PowerLimitPct = sweetPow,
                    EstimatedSavings = $"Undervolt • Full BIOS Power ({_powerMaxW}W)",
                    Description = "Undervolts for lower heat with full wattage headroom for steady clocks.",
                },
                new()
                {
                    Id = "max-power",
                    Name = "Max Power",
                    Badge = $"+{maxPowerOff} MHz • Uncapped Boost",
                    CoreVfOffsetMhz = maxPowerOff,
                    MaxClockMhz = 0,
                    PowerLimitPct = maxBiosPct,
                    EstimatedSavings = $"Full BIOS Power ({_powerMaxW}W) • Peak Boost",
                    Description = "Unlocks full BIOS wattage & natural peak boost — safe mid-game.",
                },
            }
        };
    }

    public static string NormalizeProfileId(string? id)
    {
        return (id ?? "").Trim().ToLowerInvariant() switch
        {
            "quiet-uv" or "uv-cool" or "silent-cool" => "quiet-uv",
            "balanced-uv" or "uv-sweet" or "balanced" => "balanced-uv",
            "max-power" or "uv-perf" or "max-perf" or "max-fps" or "best-graphics" => "max-power",
            _ => "stock",
        };
    }

    public static string GetProfileDisplayName(string? id) => NormalizeProfileId(id) switch
    {
        "quiet-uv" => "Quiet",
        "balanced-uv" => "Balanced",
        "max-power" => "Max Power",
        _ => "Stock",
    };

    /// <summary>
    /// Single unified hardware profile switcher used by Overview, Undervolt, Overlay (Alt+E), and Game Profiles.
    /// Crash-safe mid-game: steps V/F safely under load, never retrains VRAM mid-game, and unlocks full BIOS power.
    /// </summary>
    public (bool Ok, string Message) ApplyUnifiedProfile(string profileId)
    {
        string norm = NormalizeProfileId(profileId);
        if (norm == "stock")
            return ResetToStock();

        var rec = GetSmartUndervoltRecommendation();
        var preset = rec.Presets.FirstOrDefault(p => p.Id == norm) ?? rec.Presets[1];
        int targetW = preset.PowerLimitPct > 100
            ? PowerMaxW
            : (int)Math.Round(PowerDefaultW * (preset.PowerLimitPct / 100.0));

        var res = ApplyUndervolt(preset.CoreVfOffsetMhz, preset.MaxClockMhz, targetW, 0);
        if (!res.Ok) return res;

        if (norm == "max-power")
            HealthAuditService.SetPowerPlan("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");

        return (true, $"{preset.Name} Active → {res.Message.Replace("Applied → ", "")}");
    }

    public (bool Ok, string Message) ApplyUndervolt(int coreVfOffsetMhz, int maxClockMhz, int? powerWatts = null, int memVfOffsetMhz = 0)
    {
        if (!_nvmlReady)
        {
            if (_fallbackBackend != null && _fallbackBackend.IsReady)
            {
                var amdRes = _fallbackBackend.ApplyUndervolt(coreVfOffsetMhz, maxClockMhz, powerWatts, memVfOffsetMhz);
                if (amdRes.Ok) TuningApplied?.Invoke(coreVfOffsetMhz, maxClockMhz, powerWatts ?? 0, memVfOffsetMhz);
                return amdRes;
            }
            return (false, "Direct GPU undervolting requires an NVIDIA or AMD Radeon GPU.");
        }

        if (!IsAdministrator())
            return (false, "Undervolting requires Administrator privileges — click '🛡 Run as Admin' in the top bar.");

        var applied = new List<string>();

        // Read live GPU utilization & actual current power/V/F so mid-game transitions never spike voltage/clocks!
        bool gpuBusyNow = nvmlDeviceGetUtilizationRates(_device, out var curUtil) == NVML_SUCCESS && curUtil.Gpu >= 25;
        int prevPowerW = _currentPowerLimitW > 0 ? _currentPowerLimitW : _powerDefaultW;
        if (nvmlDeviceGetPowerManagementLimit(_device, out uint curPowMw) == NVML_SUCCESS && curPowMw > 0)
            prevPowerW = (int)Math.Round(curPowMw / 1000.0);

        int prevCoreVf = _currentCoreVfMhz;
        if (_supportsVfOffset)
        {
            try
            {
                if (_useClockOffsetsV1)
                {
                    var curG = new NvmlClockOffset { Version = ClockOffsetStructVersion, Type = NVML_CLOCK_GRAPHICS, PState = 0 };
                    if (nvmlDeviceGetClockOffsets(_device, ref curG) == NVML_SUCCESS)
                        prevCoreVf = curG.ClockOffsetMhz;
                }
                else if (nvmlDeviceGetGpcClkVfOffset(_device, out int curOff) == NVML_SUCCESS)
                {
                    prevCoreVf = curOff;
                }
            }
            catch { }
        }

        int targetPowerW = powerWatts.HasValue && powerWatts.Value > 0
            ? Math.Clamp(powerWatts.Value, _powerMinW, _powerMaxW)
            : prevPowerW;
        int clampedCore = _supportsVfOffset
            ? Math.Clamp(coreVfOffsetMhz, Math.Max(-300, _coreVfMinMhz), Math.Min(300, _coreVfMaxMhz))
            : 0;

        // 1. If raising Power Limit, raise it FIRST so the GPU never starves for wattage/voltage mid-frame!
        bool appliedPower = false;
        if (powerWatts.HasValue && powerWatts.Value > 0 && targetPowerW >= prevPowerW)
        {
            if (nvmlDeviceSetPowerManagementLimit(_device, (uint)(targetPowerW * 1000)) == NVML_SUCCESS)
            {
                _currentPowerLimitW = targetPowerW;
                applied.Add($"Power {targetPowerW}W");
                appliedPower = true;
            }
        }

        // Helper: smoothly step Core V/F offset in safe <=30 MHz increments when GPU is under 3D game load
        (bool Ok, string? Error) ApplyCoreVfSafely(int fromMhz, int toMhz)
        {
            if (!_supportsVfOffset) return (true, null);
            try
            {
                if (gpuBusyNow && Math.Abs(toMhz - fromMhz) > 30)
                {
                    int cur = fromMhz;
                    int dir = toMhz > fromMhz ? 1 : -1;
                    while (cur != toMhz)
                    {
                        cur = dir > 0 ? Math.Min(toMhz, cur + 30) : Math.Max(toMhz, cur - 30);
                        int stepRc = WriteCoreVfOffset(cur);
                        if (stepRc != NVML_SUCCESS)
                            return (false, $"NVML rejected Core V/F Offset {cur:+#;-#;0} MHz (error {stepRc}).");
                        _currentCoreVfMhz = cur;
                        if (cur != toMhz) System.Threading.Thread.Sleep(40);
                    }
                    return (true, null);
                }

                int rc = WriteCoreVfOffset(toMhz);
                if (rc != NVML_SUCCESS)
                    return (false, $"NVML rejected Core V/F Offset {toMhz:+#;-#;0} MHz (error {rc}).");
                _currentCoreVfMhz = toMhz;
                return (true, null);
            }
            catch (Exception ex)
            {
                return (false, $"Core V/F offset not supported by current driver: {ex.Message}");
            }
        }

        (bool Ok, string? Error) ApplyClockCap(int capMhz)
        {
            if (capMhz <= 0)
            {
                nvmlDeviceResetGpuLockedClocks(_device);
                _currentClockCapMhz = 0;
                applied.Add("Boost Uncapped");
                return (true, null);
            }
            uint cap = (uint)Math.Clamp(capMhz, 600, Math.Max(2600, _coreClockMaxMhz));
            int rc = nvmlDeviceSetGpuLockedClocks(_device, 210, cap);
            if (rc != NVML_SUCCESS)
                return (false, $"NVML rejected Boost Clock Cap {cap} MHz (error {rc}).");
            _currentClockCapMhz = (int)cap;
            applied.Add($"Boost Cap {cap} MHz");
            return (true, null);
        }

        // 2. CRITICAL CRASH-PREVENTION ORDER:
        //    - If UNCAPPING or RAISING clock cap: drop/adjust V/F offset FIRST, pause 50ms, THEN uncap/raise clock!
        //      (Otherwise an old +135 MHz UV briefly runs UNCAPPED at 2130+ MHz -> instant DXGI_ERROR_DEVICE_HUNG!)
        //    - If CAPPING or LOWERING clock cap: enforce Boost Cap FIRST, pause 50ms, THEN step V/F offset up!
        bool uncappingOrRaisingCap = maxClockMhz <= 0 || (_currentClockCapMhz > 0 && maxClockMhz > _currentClockCapMhz);

        if (uncappingOrRaisingCap)
        {
            if (_supportsVfOffset)
            {
                var vfRes = ApplyCoreVfSafely(prevCoreVf, clampedCore);
                if (!vfRes.Ok) return (false, vfRes.Error ?? "Core V/F offset failed.");
                applied.Add($"V/F {(clampedCore >= 0 ? "+" : "")}{clampedCore} MHz");
                if (gpuBusyNow && prevCoreVf != clampedCore) System.Threading.Thread.Sleep(50);
            }
            var capRes = ApplyClockCap(maxClockMhz);
            if (!capRes.Ok) return (false, capRes.Error ?? "Clock cap failed.");
        }
        else
        {
            var capRes = ApplyClockCap(maxClockMhz);
            if (!capRes.Ok) return (false, capRes.Error ?? "Clock cap failed.");
            if (gpuBusyNow) System.Threading.Thread.Sleep(50);
            if (_supportsVfOffset)
            {
                var vfRes = ApplyCoreVfSafely(prevCoreVf, clampedCore);
                if (!vfRes.Ok) return (false, vfRes.Error ?? "Core V/F offset failed.");
                applied.Add($"V/F {(clampedCore >= 0 ? "+" : "")}{clampedCore} MHz");
            }
        }

        // 3. If lowering Power Limit, lower it LAST (after clock cap is active) so voltage never drops under peak boost!
        if (!appliedPower && powerWatts.HasValue && powerWatts.Value > 0)
        {
            if (nvmlDeviceSetPowerManagementLimit(_device, (uint)(targetPowerW * 1000)) == NVML_SUCCESS)
            {
                _currentPowerLimitW = targetPowerW;
                applied.Add($"Power {targetPowerW}W");
            }
        }

        // 4. Never retrain GDDR6 VRAM clocks while a 3D game is running (triggers DXGI_ERROR_DEVICE_HUNG!)
        if (_supportsVfOffset)
        {
            int clampedMem = Math.Clamp(memVfOffsetMhz, -500, 1000);
            if (clampedMem != _currentMemVfMhz)
            {
                if (gpuBusyNow)
                {
                    if (clampedMem != 0)
                        applied.Add("VRAM OC skipped (GPU busy — apply while idle to prevent DX12 crash)");
                    clampedMem = _currentMemVfMhz;
                }
                else
                {
                    try
                    {
                        int mrc = WriteMemVfOffset(clampedMem);
                        if (mrc == NVML_SUCCESS)
                        {
                            _currentMemVfMhz = clampedMem;
                            if (clampedMem != 0)
                                applied.Add($"VRAM {(clampedMem >= 0 ? "+" : "")}{clampedMem} MHz");
                        }
                    }
                    catch { }
                }
            }

            _cachedLimitMw = 0; // Force fresh PowerLimit & V/F readback on next poll
            TuningApplied?.Invoke(clampedCore, maxClockMhz, targetPowerW, _currentMemVfMhz);
            return (true, $"Applied → {string.Join(" • ", applied)}");
        }
        else if (coreVfOffsetMhz != 0)
        {
            applied.Add("V/F Offset skipped (driver unsupported — using clock cap + power efficiency)");
        }

        TuningApplied?.Invoke(0, maxClockMhz, targetPowerW, 0);
        return (true, $"Applied → {string.Join(" • ", applied)}");
    }

    private int WriteCoreVfOffset(int mhz)
    {
        if (_useClockOffsetsV1)
        {
            var g = new NvmlClockOffset
            {
                Version = ClockOffsetStructVersion,
                Type = NVML_CLOCK_GRAPHICS,
                PState = 0,
                ClockOffsetMhz = mhz,
            };
            return nvmlDeviceSetClockOffsets(_device, ref g);
        }
        return nvmlDeviceSetGpcClkVfOffset(_device, mhz);
    }

    private int WriteMemVfOffset(int mhz)
    {
        if (_useClockOffsetsV1)
        {
            var m = new NvmlClockOffset
            {
                Version = ClockOffsetStructVersion,
                Type = NVML_CLOCK_MEM,
                PState = 0,
                ClockOffsetMhz = mhz,
            };
            return nvmlDeviceSetClockOffsets(_device, ref m);
        }
        return nvmlDeviceSetMemClkVfOffset(_device, mhz);
    }

    public (bool Ok, string Message) ResetToStock()
    {
        SetFanCurveEnabled(false);
        if (!_nvmlReady)
        {
            if (_fallbackBackend != null && _fallbackBackend.IsReady)
            {
                var r = _fallbackBackend.ResetToStock();
                if (r.Ok) StockRestored?.Invoke();
                return r;
            }
            return (false, "No supported GPU tuning backend active.");
        }
        if (_nvmlReady)
        {
            // Route through crash-safe stepped transition (drops V/F to 0 BEFORE uncapping boost, never retrains VRAM mid-game!)
            var stockRes = ApplyUndervolt(0, 0, _powerDefaultW, 0);
            if (stockRes.Ok) StockRestored?.Invoke();
            return stockRes.Ok
                ? (true, $"Factory Stock restored (V/F 0 MHz • Stock Boost • {_powerDefaultW}W • Auto Fan).")
                : stockRes;
        }
        var res = ApplyTuning(_powerDefaultW, 0);
        if (res.Ok) StockRestored?.Invoke();
        return res.Ok
            ? (true, $"Factory Stock restored (V/F 0 MHz • Stock Boost • {_powerDefaultW}W • Auto Fan).")
            : res;
    }

    public static List<BottleneckDiagnostic> Diagnose(TelemetrySnapshot t)
    {
        var list = new List<BottleneckDiagnostic>();
        double vramPct = t.VramTotalMb > 0 ? (t.VramUsedMb * 100.0 / t.VramTotalMb) : 0;
        double ramPct = t.RamTotalGb > 0 ? (t.RamUsedGb * 100.0 / t.RamTotalGb) : 0;

        if (t.ActiveGameVramSpilloverMb >= 300)
        {
            string hogSuffix = !string.IsNullOrEmpty(t.TopBackgroundVramHogs)
                ? $" Background apps using {t.BackgroundVramMb} MB ({t.TopBackgroundVramHogs})."
                : "";
            list.Add(new BottleneckDiagnostic
            {
                Severity = "critical",
                Title = $"PCIe VRAM Spillover ({t.ActiveGameVramSpilloverMb} MB in System RAM)",
                Detail = $"Your game is overflowing {t.ActiveGameVramSpilloverMb} MB across PCIe into slow system RAM, causing frame spikes.{hogSuffix}",
                Action = "Drop Textures 1 notch or run System Health → iGPU VRAM Offload to reclaim desktop VRAM.",
            });
        }

        if (t.IsLsfgActive && vramPct >= 92)
        {
            string lsfgFpsDesc = t.FpsBaseCurrent > 0 ? $"{t.FpsBaseCurrent:F0}→{t.FpsCurrent:F0} FPS" : $"{t.FpsCurrent:F0} FPS";
            list.Add(new BottleneckDiagnostic
            {
                Severity = "warn",
                Title = $"LSFG VRAM Spillover ({t.VramUsedMb / 1024.0:F1} / {t.VramTotalMb / 1024.0:F0} GB)",
                Detail = $"VRAM is saturated during Lossless Scaling ({lsfgFpsDesc}), spilling frame-gen buffers into system RAM.",
                Action = "Drop Textures 1 notch or switch to LSFG 3.1 Performance Mode (~300 MB less VRAM).",
            });
        }
        else if (t.IsLsfgActive && t.GpuLoadPercent >= 96)
        {
            string lsfgFpsDesc = t.FpsBaseCurrent > 0 ? $"{t.FpsBaseCurrent:F0}→{t.FpsCurrent:F0} FPS" : $"{t.FpsCurrent:F0} FPS";
            list.Add(new BottleneckDiagnostic
            {
                Severity = "warn",
                Title = $"LSFG GPU Starvation (GPU {t.GpuLoadPercent}%)",
                Detail = $"GPU is maxed out while Lossless Scaling is active ({lsfgFpsDesc}), starving frame pacing.",
                Action = "Cap base FPS (~45–60) so GPU sits at 75–85%, or switch to LSFG 3.1 Performance Mode.",
            });
        }

        if (vramPct >= 90)
        {
            list.Add(new BottleneckDiagnostic
            {
                Severity = "critical",
                Title = $"VRAM Saturated ({t.VramUsedMb / 1024.0:F1} / {t.VramTotalMb / 1024.0:F0} GB)",
                Detail = "Exceeding GPU VRAM spills textures into system RAM, causing harsh 1% low stutters.",
                Action = "Drop Texture Quality 1 notch or enable DLSS/FSR/XeSS Quality.",
            });
        }
        else if (vramPct >= 80)
        {
            list.Add(new BottleneckDiagnostic
            {
                Severity = "warn",
                Title = $"High VRAM Pressure ({Math.Round(vramPct)}%)",
                Detail = "Close to your VRAM ceiling; heavy DX12 scenes or Ray Tracing may hitch.",
                Action = "Watch Texture Pool / RT settings if 1% lows dip.",
            });
        }

        if (t.TempC >= 83)
        {
            list.Add(new BottleneckDiagnostic
            {
                Severity = "critical",
                Title = $"GPU Thermal Throttling ({t.TempC}°C)",
                Detail = "High temperature forces NVIDIA GPU Boost to drop core clocks.",
                Action = "Switch to Whisper Cool (75% Power) or enable the Custom Fan Curve.",
            });
        }
        else if (t.TempC >= 76)
        {
            list.Add(new BottleneckDiagnostic
            {
                Severity = "warn",
                Title = $"GPU Running Warm ({t.TempC}°C)",
                Detail = "Safe, but 80% Power Limit drops 8–10°C with ~2% FPS difference.",
                Action = "Try Whisper Cool or raise mid-temp fan curve.",
            });
        }

        if (t.CpuLoadPercent >= 88 && t.GpuLoadPercent > 5 && t.GpuLoadPercent < 75)
        {
            list.Add(new BottleneckDiagnostic
            {
                Severity = "warn",
                Title = $"CPU Bottleneck (CPU {t.CpuLoadPercent}% vs GPU {t.GpuLoadPercent}%)",
                Detail = "Your GPU is waiting on CPU draw calls or background tasks.",
                Action = "Enable Game Profiles Auto-Switch and lower CPU-heavy Shadows/Crowds.",
            });
        }

        if (ramPct >= 88)
        {
            list.Add(new BottleneckDiagnostic
            {
                Severity = "warn",
                Title = $"System RAM Pressure ({t.RamUsedGb:F1} / {t.RamTotalGb:F0} GB)",
                Detail = "Low free RAM triggers Windows pagefile swaps while gaming.",
                Action = "Close heavy browser tabs before launching AAA titles.",
            });
        }

        if (!string.IsNullOrEmpty(t.ThrottleReason))
        {
            list.Add(new BottleneckDiagnostic
            {
                Severity = t.ThrottleReason.Contains("Thermal") ? "critical" : "warn",
                Title = $"Hardware Limiter: {t.ThrottleReason}",
                Detail = "GPU boost clock is hitting this hardware constraint.",
                Action = t.ThrottleReason.Contains("Power")
                    ? "Raise Power Limit if thermals allow."
                    : "Lower Power Limit or increase fan curve.",
            });
        }

        if (list.Count == 0)
        {
            list.Add(new BottleneckDiagnostic
            {
                Severity = "ok",
                Title = "Thermals, VRAM & System Balance Optimal",
                Detail = $"{t.GpuName} at {t.TempC}°C • {t.VramUsedMb / 1024.0:F1}/{t.VramTotalMb / 1024.0:F0} GB VRAM • Electron using only {t.SelfRamMb:F1} MB RAM.",
                Action = "Zero bottlenecks detected — ready for high-refresh gaming.",
            });
        }

        return list;
    }

    public void Dispose()
    {
        CpuSensors.Dispose();
        _fallbackBackend?.Dispose();
        _fallbackBackend = null;
        if (_nvmlReady)
        {
            if (FanCurve.Enabled) SetFanCurveEnabled(false);
            try { nvmlShutdown(); } catch { }
            _nvmlReady = false;
        }
    }
}
