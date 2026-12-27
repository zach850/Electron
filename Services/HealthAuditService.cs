using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using ElectronNative.Models;
using Microsoft.Win32;

namespace ElectronNative.Services;

/// <summary>
/// Safe, transparent, 100% reversible Windows 11 Gaming &amp; Hardware Health Audit.
/// Checks real proven OS &amp; hardware bottlenecks only (Display Hz, Windowed Flip Model,
/// RAM XMP/EXPO, GPU PCIe Lanes, Mouse Accel, Game Mode, Game DVR, HVCI/VBS, Power Plan),
/// snapshots original values before changing anything, and offers 1-Click Revert All.
/// </summary>
public sealed class HealthAuditService
{
    private const int ENUM_CURRENT_SETTINGS = -1;
    private const uint SPI_SETMOUSE = 0x0004;
    private const uint SPIF_UPDATEINIFILE = 0x01;
    private const uint SPIF_SENDCHANGE = 0x02;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(string? lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, int[] pvParam, uint fWinIni);

    [DllImport("wevtapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr EvtQuery(IntPtr session, string path, string query, uint flags);

    [DllImport("wevtapi.dll", SetLastError = true)]
    private static extern bool EvtNext(IntPtr resultSet, int eventArraySize, IntPtr[] eventArray, uint timeout, uint flags, out int returned);

    [DllImport("wevtapi.dll", SetLastError = true)]
    private static extern bool EvtClose(IntPtr handle);

    private enum FIRMWARE_TYPE
    {
        Unknown = 0,
        Bios = 1,
        Uefi = 2,
        Max = 3,
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFirmwareType(out FIRMWARE_TYPE firmwareType);

    public static string DetectFirmwareMode()
    {
        try
        {
            if (GetFirmwareType(out var ft))
            {
                if (ft == FIRMWARE_TYPE.Uefi) return "UEFI";
                if (ft == FIRMWARE_TYPE.Bios) return "Legacy BIOS";
            }
        }
        catch { }

        string? envFw = Environment.GetEnvironmentVariable("firmware_type");
        if (!string.IsNullOrWhiteSpace(envFw))
        {
            if (envFw.Contains("UEFI", StringComparison.OrdinalIgnoreCase)) return "UEFI";
            if (envFw.Contains("Legacy", StringComparison.OrdinalIgnoreCase) || envFw.Equals("BIOS", StringComparison.OrdinalIgnoreCase)) return "Legacy BIOS";
        }
        return "Unknown";
    }

    private sealed class CachedStabilitySnapshot
    {
        public DateTime ReadUtc { get; init; }
        public bool QuerySucceeded { get; init; }
        public int Bsods { get; init; }
        public int UnexpectedPowerLoss { get; init; }
        public int GpuTdrResets { get; init; }
        public int WheaHardwareErrors { get; init; }
    }

    private sealed class CachedStorageSnapshot
    {
        public DateTime ReadUtc { get; init; }
        public bool SmartAvailable { get; init; }
        public int VolumeCount { get; init; }
        public int DiskCount { get; init; }
        public int UnhealthyDisks { get; init; }
        public int MaxWearPct { get; init; } = -1;
        public int MaxTempC { get; init; }
        public int UncorrectedErrors { get; init; }
        public string WorstDriveName { get; init; } = "";
        public double LowestFreePct { get; init; } = 100;
        public double LowestFreeGb { get; init; }
    }

    private CachedStabilitySnapshot? _stabilityCache;
    private CachedStorageSnapshot? _storageCache;

    private sealed class HealthSnapshot
    {
        public string SavedAt { get; set; } = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        public string? MouseSpeed { get; set; }
        public string? MouseThreshold1 { get; set; }
        public string? MouseThreshold2 { get; set; }
        public int? AutoGameModeEnabled { get; set; }
        public int? GameDvrEnabled { get; set; }
        public int? AppCaptureEnabled { get; set; }
        public int? HwSchMode { get; set; }
        public string? PowerPlanGuid { get; set; }
        public string? DirectXGlobalSettings { get; set; }
        public bool DirectXGlobalSettingsExisted { get; set; }
    }

    private readonly string _snapshotPath;
    private readonly VramGuardService _vramGuard;
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public VramGuardService VramGuard => _vramGuard;

    public HealthAuditService(string dataDir)
    {
        _snapshotPath = Path.Combine(dataDir, "health-snapshot.json");
        _vramGuard = new VramGuardService(dataDir);
    }

    public HealthAuditReport RunAudit(
        SystemHardwareSpecs? hwSpecs = null,
        string? pcieLink = null,
        TelemetrySnapshot? liveTelemetry = null,
        int bar1TotalMb = 0,
        string? gpuVbiosVersion = null,
        GpuPciIdentity? gpuIdentity = null,
        string? firmwareModeOverride = null)
    {
        var items = new List<HealthCheckItem>();

        // === PILLAR 1: 14-DAY OS & HARDWARE STABILITY (Native Win32 wevtapi.dll, <15 ms) ===
        var stab = ReadStability14Days();
        string stabStatus = !stab.QuerySucceeded
            ? "optimal"
            : ((stab.Bsods > 0 || stab.WheaHardwareErrors > 0 || stab.GpuTdrResets >= 3)
                ? "action"
                : ((stab.UnexpectedPowerLoss > 0 || stab.GpuTdrResets > 0) ? "warn" : "optimal"));
        string stabCur = !stab.QuerySucceeded
            ? "Unavailable (Windows System Event Log unreadable)"
            : ((stab.Bsods + stab.UnexpectedPowerLoss + stab.GpuTdrResets + stab.WheaHardwareErrors) == 0
                ? "0 BSODs · 0 GPU Resets · 0 WHEA Errors (14d)"
                : $"{stab.Bsods} BSOD · {stab.GpuTdrResets} GPU Reset · {stab.WheaHardwareErrors} WHEA · {stab.UnexpectedPowerLoss} Power Loss (14d)");
        string stabImpact = !stab.QuerySucceeded
            ? "Could not query Windows System Event Log (wevtapi.dll) — verify Event Log service & permissions."
            : (stab.WheaHardwareErrors > 0
                ? "WHEA-Logger Event IDs 18–20 record CPU/RAM/PCIe machine-check hardware errors."
                : (stab.GpuTdrResets > 0
                    ? "Display Event ID 4101 records GPU driver Timeout Detection & Recovery (TDR) resets."
                    : (stab.Bsods > 0 || stab.UnexpectedPowerLoss > 0
                        ? "BugCheck 1001 or Kernel-Power 41 events recorded in Windows System Event Log over the past 14 days."
                        : "Verified 14-day Windows System Event Log: 0 BugCheck 1001, 0 Display 4101 TDR, 0 WHEA 18–20, 0 Kernel-Power 41.")));
        string stabGuide = !stab.QuerySucceeded
            ? "1) Open Services (services.msc) and verify 'Windows Event Log' is Running. 2) Run Electron as Administrator if restricted by group policy."
            : (stab.WheaHardwareErrors > 0
                ? "1) Lower CPU/RAM overclock or disable aggressive CO/undervolt in BIOS. 2) Open Event Viewer → Windows Logs → System → filter 'WHEA-Logger' to see the exact failing core or bus."
                : (stab.GpuTdrResets > 0
                    ? "1) Lower your GPU Core V/F or VRAM offset by 15–30 MHz (or test Stock). 2) If TDR resets happen on Stock, clean-install the latest GPU driver."
                    : (stab.Bsods > 0 || stab.UnexpectedPowerLoss > 0
                        ? "1) Open Event Viewer → Windows Logs → System → check BugCheck 1001 stop code. 2) Verify PSU GPU/24-pin cables are seated firmly and test at Stock clocks."
                        : "14-day Windows System Event Log verified clean (BugCheck 1001, Display 4101, WHEA 18–20, Kernel-Power 41).")));
        items.Add(new HealthCheckItem
        {
            Id = "stability-14d",
            Title = "14-Day System & Hardware Stability",
            Category = "Stability",
            Status = stabStatus,
            CurrentValue = stabCur,
            RecommendedValue = "0 Crashes · 0 TDR Resets · 0 WHEA Errors",
            Impact = stabImpact,
            TransparencyNote = stabGuide,
            CanAutoFix = false,
            RequiresRestart = false,
        });

        // === PILLAR 2: SSD / NVMe SMART HEALTH, TEMP & FREE-SPACE HEADROOM ===
        var stor = ReadStorageHealth();
        int healthRemainingPct = (stor.SmartAvailable && stor.MaxWearPct >= 0) ? Math.Clamp(100 - stor.MaxWearPct, 0, 100) : -1;
        string storStatus = (stor.UnhealthyDisks > 0 || stor.UncorrectedErrors > 0 || (healthRemainingPct >= 0 && healthRemainingPct <= 15) || stor.LowestFreePct < 8.0)
            ? "action"
            : ((healthRemainingPct >= 0 && healthRemainingPct <= 35) || stor.MaxTempC >= 65 || stor.LowestFreePct < 15.0 ? "warn" : "optimal");
        var storParts = new List<string>();
        if (stor.SmartAvailable)
        {
            if (healthRemainingPct >= 0) storParts.Add($"{healthRemainingPct}% SSD Life");
            else storParts.Add(stor.UnhealthyDisks == 0 ? $"{stor.DiskCount} Disk(s) SMART OK" : $"{stor.UnhealthyDisks} Disk SMART Warning");
            if (stor.MaxTempC > 0) storParts.Add($"{stor.MaxTempC}°C");
            if (stor.UncorrectedErrors > 0) storParts.Add($"{stor.UncorrectedErrors} Media/IO Err");
        }
        if (!string.IsNullOrEmpty(stor.WorstDriveName))
            storParts.Add($"{stor.WorstDriveName} {stor.LowestFreePct:F0}% Free ({stor.LowestFreeGb:F0} GB)");
        if (!stor.SmartAvailable)
            storParts.Add("SMART N/A");
        string storGuide = (stor.UnhealthyDisks > 0 || stor.UncorrectedErrors > 0 || (healthRemainingPct >= 0 && healthRemainingPct <= 15))
            ? "1) Back up important files off the flagged drive immediately. 2) Check full SMART attributes in your SSD maker's utility (Samsung Magician, WD Dashboard, Crucial Storage Executive)."
            : (stor.LowestFreePct < 15.0
                ? $"1) Free up space on {stor.WorstDriveName} until ≥15% is free (uninstall unused games or move large media). 2) Open Windows Settings → System → Storage → Cleanup recommendations."
                : (stor.MaxTempC >= 65
                    ? "1) Check that your M.2 heatsink thermal pad is firmly seated (and protective peel removed). 2) Improve case airflow over the M.2 slot."
                    : "Verified via Windows Storage WMI (MSFT_PhysicalDisk & MSFT_StorageReliabilityCounter) + fixed drive free space."));
        items.Add(new HealthCheckItem
        {
            Id = "storage-smart",
            Title = "SSD / NVMe Health & Free-Space Headroom",
            Category = "Storage",
            Status = storStatus,
            CurrentValue = storParts.Count > 0 ? string.Join(" · ", storParts) : "No fixed drives detected",
            RecommendedValue = "SMART Healthy · <65°C · ≥15% Free Space",
            Impact = stor.UnhealthyDisks > 0 || stor.UncorrectedErrors > 0
                ? $"Windows Storage WMI flagged {stor.UnhealthyDisks} unhealthy disk(s) and {stor.UncorrectedErrors} uncorrected I/O error(s) — back up data immediately."
                : (stor.LowestFreePct < 15.0
                    ? $"Drive {stor.WorstDriveName} is at {stor.LowestFreePct:F0}% free — below 15%, dynamic NVMe SLC write cache shrinks and NAND garbage-collection latency rises."
                    : (stor.MaxTempC >= 65
                        ? $"Drive reliability counter reports {stor.MaxTempC}°C (near typical 70°C NVMe thermal throttle threshold)."
                        : (stor.SmartAvailable
                            ? $"MSFT_PhysicalDisk reports {stor.DiskCount} healthy disk(s) with 0 uncorrected read/write errors and ≥15% free space."
                            : "Volume free space is healthy (≥15%); WMI Storage SMART counters unavailable in current privilege context."))),
            TransparencyNote = storGuide,
            CanAutoFix = false,
            RequiresRestart = false,
        });

        // === PILLAR 3: THERMAL PASTE & COOLING HEALTH (Load-Aware Hotspot ΔT = P × R_th) ===
        if (liveTelemetry != null && liveTelemetry.TempC > 0)
        {
            double hsDelta = liveTelemetry.HotspotTempC > liveTelemetry.TempC ? Math.Round(liveTelemetry.HotspotTempC - liveTelemetry.TempC, 1) : 0;
            bool underLoad = liveTelemetry.GpuLoadPercent >= 50 || liveTelemetry.PowerDrawW >= 80;
            bool hotIdleGpu = !underLoad && liveTelemetry.GpuLoadPercent < 12 && liveTelemetry.TempC >= 62; // above standard 55-60°C VBIOS 0-RPM fan-stop threshold
            bool hotIdleCpu = liveTelemetry.CpuTempAvailable && liveTelemetry.CpuLoadPercent < 15 && liveTelemetry.CpuTempC >= 68;
            string thermStatus = (hsDelta >= 25.0 || hotIdleGpu || liveTelemetry.TempC >= 85)
                ? "action"
                : (((underLoad && hsDelta >= 18.0) || hotIdleCpu) ? "warn" : "optimal");
            string loadTag = underLoad ? "Load" : "Idle";
            string deltaStr = hsDelta > 0 ? $" · Hotspot Δ {hsDelta:F0}°C ({liveTelemetry.HotspotTempC:F0}°C, {loadTag})" : $" ({loadTag})";
            string cpuIdleStr = liveTelemetry.CpuTempAvailable ? $" · CPU {liveTelemetry.CpuTempC:F0}°C" : "";
            string thermGuide = hsDelta >= 18.0
                ? "1) Clean GPU heatsink & case dust filters with compressed air. 2) If Hotspot Δ stays ≥25°C under game load, repaste the GPU die (PTM7950 or viscous paste) and check cooler mounting screws."
                : (hotIdleGpu || hotIdleCpu
                    ? "1) Check Task Manager for background apps keeping GPU/CPU clocks high. 2) Verify GPU fans/AIO pump spin up cleanly and intake filters are clear."
                    : "Monitored from live GPU core + hotspot sensors and CPU package sensor.");
            items.Add(new HealthCheckItem
            {
                Id = "thermal-health",
                Title = "Thermal Paste & Cooling Health",
                Category = "Hardware",
                Status = thermStatus,
                CurrentValue = $"GPU {liveTelemetry.TempC}°C{deltaStr}{cpuIdleStr}",
                RecommendedValue = "Load Hotspot Δ ≤15°C · Idle GPU <62°C",
                Impact = hsDelta >= 25.0
                    ? $"Measured {hsDelta:F0}°C GPU core-to-hotspot delta — elevated thermal resistance typically caused by degraded paste or uneven cooler contact."
                    : (hotIdleGpu || hotIdleCpu
                        ? $"Measured {liveTelemetry.TempC}°C at {liveTelemetry.GpuLoadPercent}% load (above typical 55–60°C VBIOS fan-stop threshold) — check fan spin-up & dust filters."
                        : (underLoad
                            ? $"Measured under load ({liveTelemetry.GpuLoadPercent}% GPU, {liveTelemetry.PowerDrawW:F0}W) — core-to-hotspot Δ is within healthy thermal-interface range."
                            : "Idle sensors are within normal VBIOS range — hotspot thermal-paste delta is most diagnostic under ≥50% GPU load.")),
                TransparencyNote = thermGuide,
                CanAutoFix = false,
                RequiresRestart = false,
            });
        }

        // === PILLAR 4: RESIZABLE BAR (Hardware-Exact NVML BAR1 + UEFI/Driver/VBIOS 4-Point Check) ===
        if (bar1TotalMb > 0 && liveTelemetry != null && liveTelemetry.VramTotalMb >= 4096)
        {
            bool rebarOn = bar1TotalMb >= (liveTelemetry.VramTotalMb / 2);
            bool gpuSupportsRebar = IsGpuRebarSupported(liveTelemetry.GpuName);
            string? rawVbios = !string.IsNullOrWhiteSpace(gpuVbiosVersion) ? gpuVbiosVersion : gpuIdentity?.VbiosVersion;
            string? cleanVbios = (!string.IsNullOrWhiteSpace(rawVbios) && rawVbios.Trim() != "—")
                ? rawVbios.Trim()
                : null;
            bool isRtx30 = !string.IsNullOrEmpty(liveTelemetry.GpuName) &&
                           liveTelemetry.GpuName.Contains("RTX 30", StringComparison.OrdinalIgnoreCase);

            if (!rebarOn && !gpuSupportsRebar)
            {
                items.Add(new HealthCheckItem
                {
                    Id = "rebar",
                    Title = "Resizable BAR (PCIe BAR1 Memory Window)",
                    Category = "Hardware",
                    Status = "optimal",
                    CurrentValue = $"Not Supported ({bar1TotalMb} MB BAR1 · Pre-ReBAR GPU)",
                    RecommendedValue = "Requires RTX 30-series / RX 6000+ / Intel Arc",
                    Impact = $"{liveTelemetry.GpuName} does not support PCIe Resizable BAR in driver — a {bar1TotalMb} MB BAR1 window is normal for this GPU generation.",
                    TransparencyNote = "Hardware generation check: NVIDIA Resizable BAR requires GeForce RTX 30-series (Ampere) or newer.",
                    CanAutoFix = false,
                    RequiresRestart = false,
                });
            }
            else
            {
                string firmwareMode = !string.IsNullOrWhiteSpace(firmwareModeOverride)
                    ? firmwareModeOverride.Trim()
                    : DetectFirmwareMode();
                bool legacyBoot = !rebarOn && firmwareMode.Equals("Legacy BIOS", StringComparison.OrdinalIgnoreCase);
                bool driverTooOld = !rebarOn && IsNvidiaDriverTooOldForRebar(liveTelemetry.GpuName, liveTelemetry.DriverVersion);
                bool preRebarVbios = !rebarOn && IsPreRebarRtx30Vbios(liveTelemetry.GpuName, cleanVbios);

                string checklist = !rebarOn
                    ? BuildRebarChecklist(firmwareMode, liveTelemetry, bar1TotalMb, cleanVbios, preRebarVbios, driverTooOld, gpuIdentity)
                    : "";
                string currentVal = rebarOn
                    ? $"Enabled ({bar1TotalMb / 1024.0:F0} GB BAR1)"
                    : (legacyBoot
                        ? $"Disabled ({bar1TotalMb} MB BAR1 · Legacy/CSM Boot)"
                        : (driverTooOld
                            ? $"Disabled ({bar1TotalMb} MB BAR1 · Driver {liveTelemetry.DriverVersion} < 465.89)"
                            : (preRebarVbios
                                ? $"Disabled ({bar1TotalMb} MB BAR1 · Pre-ReBAR VBIOS {cleanVbios})"
                                : (isRtx30 && cleanVbios != null
                                    ? $"Disabled ({bar1TotalMb} MB BAR1 · VBIOS {cleanVbios})"
                                    : $"Disabled ({bar1TotalMb} MB BAR1 Window)"))));

                string recommendedVal = legacyBoot
                    ? "UEFI Boot (CSM Off) + BIOS ReBAR"
                    : (driverTooOld
                        ? "NVIDIA Driver ≥ 465.89 + BIOS ReBAR"
                        : (preRebarVbios
                            ? "ReBAR-Enabled GPU VBIOS + BIOS (Above 4G + ReBAR)"
                            : "Enabled in BIOS (Above 4G Decoding + ReBAR)"));

                string impactText = rebarOn
                    ? $"PCIe BAR1 aperture exposes {bar1TotalMb / 1024.0:F0} GB of GPU VRAM directly to the CPU."
                    : (legacyBoot
                        ? $"Windows is booting in Legacy BIOS/CSM mode — Resizable BAR requires pure UEFI boot (GPT disk + CSM Disabled). [{checklist}]"
                        : (driverTooOld
                            ? $"NVIDIA driver {liveTelemetry.DriverVersion} predates RTX 30-series Resizable BAR support (requires 465.89+). [{checklist}]"
                            : (preRebarVbios
                                ? $"PCIe BAR1 aperture is {bar1TotalMb} MB (legacy window) instead of full {liveTelemetry.VramTotalMb / 1024.0:F0} GB VRAM — detected pre-ReBAR GPU VBIOS ({cleanVbios}); even with motherboard BIOS ReBAR enabled, the GPU firmware caps BAR1 to 256 MB until updated. [{checklist}]"
                                : $"PCIe BAR1 aperture is {bar1TotalMb} MB (legacy window) instead of full {liveTelemetry.VramTotalMb / 1024.0:F0} GB VRAM — enable Above 4G Decoding + Re-Size BAR in BIOS. [{checklist}]")));

                bool showVbiosLookup = !rebarOn && (preRebarVbios || (isRtx30 && gpuIdentity != null && !string.IsNullOrWhiteSpace(gpuIdentity.SubsystemId)));
                string? lookupUrl = showVbiosLookup
                    ? BuildTechPowerUpVbiosLookupUrl(gpuIdentity?.BoardPartner, liveTelemetry.GpuName)
                    : null;
                string? copyText = showVbiosLookup
                    ? BuildGpuIdentityCopyText(liveTelemetry.GpuName, cleanVbios, gpuIdentity)
                    : null;

                items.Add(new HealthCheckItem
                {
                    Id = "rebar",
                    Title = "Resizable BAR (PCIe BAR1 Memory Window)",
                    Category = "Hardware",
                    Status = rebarOn ? "optimal" : "warn",
                    CurrentValue = currentVal,
                    RecommendedValue = recommendedVal,
                    Impact = impactText,
                    TransparencyNote = rebarOn
                        ? "Verified active via GPU PCIe BAR1 memory aperture."
                        : BuildRebarGuide(hwSpecs, liveTelemetry, cleanVbios, gpuIdentity, firmwareMode),
                    CanAutoFix = false,
                    RequiresRestart = false,
                    ActionLabel = lookupUrl != null ? "VBIOS Lookup" : null,
                    ActionUrl = lookupUrl,
                    CopyText = copyText,
                });
            }
        }

        // === PILLAR 5: RAM DIMM TOPOLOGY & LIVE MEMORY PRESSURE ===
        bool hasDimms = hwSpecs?.Dimms != null && hwSpecs.Dimms.Count > 0;
        bool hasLiveRam = liveTelemetry != null && liveTelemetry.RamTotalGb > 1;
        if (hasDimms || hasLiveRam)
        {
            int stickCount = hasDimms ? hwSpecs!.Dimms.Count : 0;
            bool singleChannel = hasDimms && stickCount == 1;
            bool symmetricDimms = hasDimms && (stickCount == 2 || stickCount == 4) &&
                                  hwSpecs!.Dimms.Select(d => d.SizeGb).Distinct().Count() == 1;
            double ramUsedPct = hasLiveRam
                ? (liveTelemetry!.RamUsedGb * 100.0 / liveTelemetry.RamTotalGb)
                : 0;
            bool highPressure = ramUsedPct >= 88.0;
            string memStatus = singleChannel || highPressure ? "warn" : "optimal";
            string chanLbl = hasDimms
                ? (singleChannel
                    ? "1 DIMM (Single-Channel)"
                    : (symmetricDimms ? $"{stickCount} DIMMs (Symmetric)" : $"{stickCount} DIMMs (Mixed/Asymmetric)"))
                : $"{liveTelemetry!.RamTotalGb:F0} GB System RAM";
            string pressLbl = ramUsedPct > 0 ? $" · {liveTelemetry!.RamUsedGb:F1}/{liveTelemetry.RamTotalGb:F0} GB ({ramUsedPct:F0}%)" : "";
            string memGuide = singleChannel
                ? "Install a matching 2nd RAM stick in the paired channel slot (typically slots A2 + B2 — check motherboard manual) to enable dual-channel bandwidth."
                : (highPressure
                    ? "Open Task Manager (Ctrl+Shift+Esc) → Processes → sort by Memory to close high-RAM background apps before gaming."
                    : "Verified via SMBIOS Type 17 DIMM table + Win32 physical memory counters.");
            items.Add(new HealthCheckItem
            {
                Id = "ram-channel",
                Title = "Memory Topology & Live RAM Pressure",
                Category = "Hardware",
                Status = memStatus,
                CurrentValue = $"{chanLbl}{pressLbl}",
                RecommendedValue = "2 or 4 Matched DIMMs · <85% Used",
                Impact = singleChannel
                    ? "1 populated DIMM operates in single-channel mode (half peak memory bus width vs dual-channel)."
                    : (highPressure
                        ? $"Physical RAM utilization is {ramUsedPct:F0}% — high commit pressure triggers Windows pagefile paging."
                        : (hasDimms
                            ? $"SMBIOS Type 17 reports {stickCount} populated DIMM(s); live physical RAM utilization is below 85%."
                            : "Live physical RAM utilization is below 85% (SMBIOS DIMM table unavailable in current context).")),
                TransparencyNote = memGuide,
                CanAutoFix = false,
                RequiresRestart = false,
            });
        }

        // 1. Display Refresh Rate vs Max Supported Hz
        var (curHz, maxHz, width, height) = ReadDisplayRefreshRate();
        bool hzOptimal = maxHz <= 0 || curHz >= maxHz - 1;
        items.Add(new HealthCheckItem
        {
            Id = "refresh-rate",
            Title = "Monitor Refresh Rate",
            Category = "Display",
            Status = hzOptimal ? "optimal" : "action",
            CurrentValue = curHz > 0 ? $"{width}×{height} @ {curHz} Hz" : "Unknown",
            RecommendedValue = maxHz > 0 ? $"{maxHz} Hz (Max Supported)" : "Max Supported Hz",
            Impact = "Windows defaults new monitors to 60 Hz — fixing this is the #1 missed smoothness upgrade.",
            TransparencyNote = "Open Windows Settings → System → Display → Advanced Display → Choose a refresh rate and select your monitor's max Hz.",
            CanAutoFix = false,
            RequiresRestart = false,
        });

        // 2. Windows 11 Optimizations for Windowed Games (DX10/11 Hardware Independent Flip!)
        string dxGlobal = ReadHkcuString(@"Software\Microsoft\DirectX\UserGpuPreferences", "DirectXUserGlobalSettings") ?? "";
        bool winOptOn = dxGlobal.Contains("SwapEffectUpgradeEnable=1", StringComparison.OrdinalIgnoreCase);
        items.Add(new HealthCheckItem
        {
            Id = "windowed-opt",
            Title = "Optimizations for Windowed Games (Win11 Flip Model)",
            Category = "Display",
            Status = winOptOn ? "optimal" : "action",
            CurrentValue = winOptOn ? "Enabled (HW Independent Flip)" : "Disabled",
            RecommendedValue = "Enabled (SwapEffectUpgradeEnable=1)",
            Impact = "Upgrades DX10/11 borderless games to Hardware Independent Flip — cuts ~1 frame of DWM input lag & enables VRR/G-Sync.",
            TransparencyNote = @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences → DirectXUserGlobalSettings (SwapEffectUpgradeEnable=1).",
            CanAutoFix = !winOptOn,
            RequiresRestart = false,
        });

        // 3. Hardware RAM XMP / EXPO Speed Check (Native <1ms SMBIOS)
        if (hwSpecs?.Dimms != null && hwSpecs.Dimms.Count > 0)
        {
            var validDimms = hwSpecs.Dimms.Where(d => d.SpeedMts > 0).ToList();
            if (validDimms.Count > 0)
            {
                int totalGb = hwSpecs.TotalRamGb > 0 ? hwSpecs.TotalRamGb : hwSpecs.Dimms.Sum(d => d.SizeGb);
                int activeSpeed = validDimms.Min(d => d.SpeedMts);
                string memType = validDimms[0].MemoryType;
                bool isDdr5 = memType.Contains("DDR5", StringComparison.OrdinalIgnoreCase);
                bool isDdr4 = memType.Contains("DDR4", StringComparison.OrdinalIgnoreCase);
                bool xmpLikelyOff = (isDdr4 && activeSpeed <= 2400) || (isDdr5 && activeSpeed <= 4800);

                items.Add(new HealthCheckItem
                {
                    Id = "ram-xmp",
                    Title = "Memory Speed (XMP / EXPO Profile)",
                    Category = "Hardware",
                    Status = xmpLikelyOff ? "warn" : "optimal",
                    CurrentValue = xmpLikelyOff
                        ? $"{totalGb} GB {memType} @ {activeSpeed} MT/s (Base JEDEC)"
                        : $"{totalGb} GB {memType} @ {activeSpeed} MT/s (XMP/EXPO Active)",
                    RecommendedValue = isDdr5 ? "5600–6400+ MT/s (EXPO/XMP)" : "3000–3600+ MT/s (XMP)",
                    Impact = "RAM is running at base JEDEC speed instead of its rated XMP/EXPO profile.",
                    TransparencyNote = BuildXmpGuide(hwSpecs),
                    CanAutoFix = false,
                    RequiresRestart = false,
                });
            }
        }

        // 4. GPU PCIe Link Bandwidth Check (NVML real hardware link width)
        if (!string.IsNullOrWhiteSpace(pcieLink))
        {
            bool fullX16 = pcieLink.Contains("x16", StringComparison.OrdinalIgnoreCase);
            items.Add(new HealthCheckItem
            {
                Id = "pcie-link",
                Title = "GPU PCIe Bus Link Width",
                Category = "Hardware",
                Status = fullX16 ? "optimal" : "warn",
                CurrentValue = fullX16 ? $"{pcieLink} (Full Bandwidth)" : $"{pcieLink} (Reduced Width)",
                RecommendedValue = "PCIe x16 Primary Slot",
                Impact = "Verifies your GPU isn't running in a slower x4/x8 slot or losing lanes to M.2 slot sharing.",
                TransparencyNote = "1) Power off & unplug PC. 2) Seat GPU in the top primary PCIe x16 slot closest to the CPU. 3) Check motherboard manual for M.2 slots that share lanes with PCIe x16.",
                CanAutoFix = false,
                RequiresRestart = false,
            });
        }

        // 5. Mouse Acceleration (Enhance Pointer Precision)
        string mouseSpeed = ReadHkcuString(@"Control Panel\Mouse", "MouseSpeed") ?? "1";
        bool accelOff = mouseSpeed == "0";
        items.Add(new HealthCheckItem
        {
            Id = "mouse-accel",
            Title = "Mouse Acceleration (Enhance Pointer Precision)",
            Category = "Input",
            Status = accelOff ? "optimal" : "action",
            CurrentValue = accelOff ? "Disabled (Raw 1:1 Aim)" : "Enabled (Variable Curve)",
            RecommendedValue = "Disabled (Raw 1:1 Aim)",
            Impact = "Removes non-linear Windows cursor speed scaling for consistent FPS muscle memory.",
            TransparencyNote = @"HKCU\Control Panel\Mouse → MouseSpeed=0, MouseThreshold1=0, MouseThreshold2=0 + Win32 SPI_SETMOUSE.",
            CanAutoFix = !accelOff,
            RequiresRestart = false,
        });

        // 3. Windows Game Mode
        int gameMode = ReadHkcuInt(@"Software\Microsoft\GameBar", "AutoGameModeEnabled", 1);
        bool gmOn = gameMode == 1;
        items.Add(new HealthCheckItem
        {
            Id = "game-mode",
            Title = "Windows Game Mode",
            Category = "OS",
            Status = gmOn ? "optimal" : "warn",
            CurrentValue = gmOn ? "Enabled" : "Disabled",
            RecommendedValue = "Enabled",
            Impact = "Prevents Windows Update restarts and reduces background notification/scheduler interruptions mid-game.",
            TransparencyNote = @"HKCU\Software\Microsoft\GameBar → AutoGameModeEnabled=1.",
            CanAutoFix = !gmOn,
            RequiresRestart = false,
        });

        // 4. Hardware-Accelerated GPU Scheduling (HAGS) — required for DLSS 3 Frame Gen, optional otherwise
        int hags = ReadHklmInt(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode", 1);
        bool hagsOn = hags == 2;
        items.Add(new HealthCheckItem
        {
            Id = "hags",
            Title = "Hardware-Accelerated GPU Scheduling (HAGS)",
            Category = "GPU",
            Status = "optimal",
            CurrentValue = hagsOn ? "Enabled (Mode 2)" : $"Disabled (Mode {hags} — Optional)",
            RecommendedValue = "Required for RTX 40/50 DLSS Frame Gen (optional on RTX 20/30)",
            Impact = "Unlocks DLSS 3/4 Frame Generation on supported GPUs; neutral on cards without Frame Gen.",
            TransparencyNote = @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers → HwSchMode=2 (Admin + Reboot).",
            CanAutoFix = !hagsOn,
            RequiresRestart = true,
        });

        // 5. Background Game DVR Recording
        int dvr = ReadHkcuInt(@"System\GameConfigStore", "GameDVR_Enabled", 0);
        int appCap = ReadHkcuInt(@"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0);
        bool dvrOff = dvr == 0 && appCap == 0;
        items.Add(new HealthCheckItem
        {
            Id = "game-dvr",
            Title = "Xbox Background Recording (Game DVR)",
            Category = "Performance",
            Status = dvrOff ? "optimal" : "action",
            CurrentValue = dvrOff ? "Disabled" : "Active in Background",
            RecommendedValue = "Disabled",
            Impact = "Stops Windows from continuously encoding video in the background, reclaiming 3–8% GPU & 1% lows.",
            TransparencyNote = @"HKCU\System\GameConfigStore → GameDVR_Enabled=0 & GameDVR\AppCaptureEnabled=0.",
            CanAutoFix = !dvrOff,
            RequiresRestart = false,
        });

        // 8. Active Power Plan (Modern Win11 + Ryzen X3D: BOTH Balanced and High Performance are optimal!)
        var (planGuid, planName) = GetActivePowerPlan();
        bool isPowerSaver = planName.Contains("Power saver", StringComparison.OrdinalIgnoreCase) ||
                            planGuid.Equals("a1841308-3541-4fab-bc81-f71556f20b4a", StringComparison.OrdinalIgnoreCase);
        items.Add(new HealthCheckItem
        {
            Id = "power-plan",
            Title = "Windows Power Plan",
            Category = "Power",
            Status = isPowerSaver ? "action" : "optimal",
            CurrentValue = planName,
            RecommendedValue = "Balanced (Win11 / Ryzen X3D) or High Performance",
            Impact = "Balanced & High Performance both give full gaming clocks on Windows 11 (only Power Saver throttles CPU boost).",
            TransparencyNote = "Balanced is officially recommended on modern Intel & AMD Ryzen X3D CPUs for proper core parking.",
            CanAutoFix = isPowerSaver,
            RequiresRestart = false,
        });

        // 9. Memory Integrity / Core Isolation (HVCI / VBS — Informational only, never auto-disables security!)
        int hvci = ReadHklmInt(@"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity", "Enabled", 0);
        bool hvciOn = hvci == 1;
        items.Add(new HealthCheckItem
        {
            Id = "hvci",
            Title = "Memory Integrity / Core Isolation (VBS)",
            Category = "Security",
            Status = "optimal",
            CurrentValue = hvciOn ? "Enabled (High Security • ~3–5% CPU cost)" : "Disabled (Max Gaming FPS)",
            RecommendedValue = "User Choice (Security vs ~3–5% CPU FPS)",
            Impact = "Microsoft notes VBS/HVCI adds kernel security at a ~3–5% CPU FPS cost in heavy titles. Never auto-modified by Electron.",
            TransparencyNote = @"Read-only check of HKLM\...\HypervisorEnforcedCodeIntegrity. Toggle only via Windows Security → Device Security.",
            CanAutoFix = false,
            RequiresRestart = false,
        });

        // 7. GPU Shader Cache Size (advisory only — does NOT turn SSD health pillar amber)
        int cacheMb = CalculateShaderCacheMb();
        items.Add(new HealthCheckItem
        {
            Id = "shader-cache",
            Title = "DirectX & GPU Shader Cache",
            Category = "Storage",
            Status = cacheMb > 6144 ? "warn" : "optimal",
            CurrentValue = $"{cacheMb} MB",
            RecommendedValue = "Clean only if stuttering after driver update",
            Impact = "Normal to grow to 2–5 GB across modern games; clearing stale caches only helps if stuttering starts after a driver update.",
            TransparencyNote = "Safely cleans %LocalAppData%\\D3DSCache, NVIDIA\\DXCache, NVIDIA\\GLCache, AMD\\DxCache (skips locked files).",
            CanAutoFix = cacheMb > 0,
            RequiresRestart = false,
        });

        // 7B. Live PCIe VRAM Spillover & Background Desktop GPU Hogs
        var vramSnap = _vramGuard.SampleVramUsage();
        if (vramSnap.Sampled)
        {
            bool is8GbTier = liveTelemetry is { VramTotalMb: > 0 and <= 8500 };
            bool spilloverAction = vramSnap.ActiveGameSharedSpilloverMb >= 300;
            bool bgWarn = vramSnap.TotalBackgroundDedicatedMb >= (is8GbTier ? 450 : 800);
            bool canOffloadMore = vramSnap.HasDualGpu && vramSnap.OffloadedAppCount < vramSnap.EligibleAppCount;
            string hogList = vramSnap.TopBackgroundHogs.Count > 0
                ? string.Join(", ", vramSnap.TopBackgroundHogs.Select(h => $"{h.Name} {h.DedicatedMb} MB"))
                : "None";

            string vramStatus = spilloverAction ? "warn" : (bgWarn ? "warn" : "optimal");
            string curVramVal = spilloverAction
                ? $"{vramSnap.ActiveGameName}: {vramSnap.ActiveGameSharedSpilloverMb} MB RAM spillover · Bg {vramSnap.TotalBackgroundDedicatedMb} MB"
                : (vramSnap.TotalBackgroundDedicatedMb > 0
                    ? $"0 MB spillover · Desktop apps {vramSnap.TotalBackgroundDedicatedMb} MB ({hogList})"
                    : "0 MB RAM spillover · Clean VRAM");
            string fixGuide = canOffloadMore
                ? $"Click Fix to route browsers, WebView2, Discord & Steam UI to {vramSnap.IgpuName} (then restart those apps once), or drop in-game Textures 1 notch."
                : (vramSnap.HasDualGpu
                    ? $"Desktop apps are configured for {vramSnap.IgpuName} — restart already-open apps ({hogList}) once or reboot so they release {vramSnap.DgpuName} VRAM, or drop in-game Textures 1 notch."
                    : $"Drop in-game Textures 1 notch or close heavy background apps ({hogList}) while gaming.");
            items.Add(new HealthCheckItem
            {
                Id = "vram-spillover",
                Title = "Live VRAM Spillover & Background GPU Hogs",
                Category = "Performance",
                Status = vramStatus,
                CurrentValue = curVramVal,
                RecommendedValue = "0 MB PCIe spillover · <400 MB background VRAM",
                Impact = spilloverAction
                    ? $"{vramSnap.ActiveGameName} is overflowing {vramSnap.ActiveGameSharedSpilloverMb} MB across PCIe into system RAM (causes frame-pacing spikes). Top desktop hogs: {hogList}."
                    : (bgWarn
                        ? $"Background desktop apps ({hogList}) are holding {vramSnap.TotalBackgroundDedicatedMb} MB of dedicated GPU VRAM."
                        : "Zero active game PCIe RAM spillover detected."),
                TransparencyNote = fixGuide,
                CanAutoFix = (spilloverAction || bgWarn) && canOffloadMore,
                RequiresRestart = false,
            });
        }

        // 7C. Dual-GPU iGPU Background App Offload (1-click reversible Windows Graphics Preferences)
        if (vramSnap.HasDualGpu && vramSnap.EligibleAppCount > 0)
        {
            bool allOffloaded = vramSnap.OffloadedAppCount >= vramSnap.EligibleAppCount;
            bool shouldRecommend = !allOffloaded &&
                ((liveTelemetry is { VramTotalMb: > 0 and <= 8500 }) || vramSnap.TotalBackgroundDedicatedMb >= 350);
            items.Add(new HealthCheckItem
            {
                Id = "igpu-offload",
                Title = "iGPU VRAM Offload (Desktop Apps)",
                Category = "GPU",
                Status = allOffloaded ? "optimal" : (shouldRecommend ? "warn" : "optimal"),
                CurrentValue = $"{vramSnap.OffloadedAppCount}/{vramSnap.EligibleAppCount} desktop apps set to {vramSnap.IgpuName}",
                RecommendedValue = $"Offload browsers, Discord & editors to {vramSnap.IgpuName}",
                Impact = allOffloaded
                    ? $"Desktop apps are routed to {vramSnap.IgpuName}, keeping {vramSnap.DgpuName} VRAM dedicated to games."
                    : $"Moves Brave/Chrome/Edge, Discord, VS Code, Spotify & Steam UI to {vramSnap.IgpuName} — frees ~500 MB–1.2 GB of {vramSnap.DgpuName} VRAM for games. Restart open apps once after applying.",
                TransparencyNote = @"Writes GpuPreference=1; under HKCU\Software\Microsoft\DirectX\UserGpuPreferences (1-click reversible via Revert All).",
                CanAutoFix = !allOffloaded,
                RequiresRestart = false,
            });
        }

        int score = 100;
        foreach (var item in items)
        {
            if (item.Id is "shader-cache" or "hags" or "hvci" or "igpu-offload") continue;
            if (item.Id == "vram-spillover" && liveTelemetry == null) continue;
            if (item.Status == "action") score -= 14;
            else if (item.Status == "warn") score -= 7;
        }
        score = Math.Clamp(score, 0, 100);

        // Build 4 glanceable top-level PC Health Pillars
        static string RollupStatus(IEnumerable<HealthCheckItem> group)
        {
            var list = group.ToList();
            if (list.Any(i => i.Status == "action")) return "action";
            if (list.Any(i => i.Status == "warn")) return "warn";
            return "optimal";
        }

        var hwItems = items.Where(i => i.Category is "Hardware" or "GPU").ToList();
        var storItems = items.Where(i => i.Category == "Storage" && i.Id != "shader-cache").ToList();
        var stabItems = items.Where(i => i.Category == "Stability").ToList();
        var osItems = items.Where(i => i.Category is "Display" or "Input" or "OS" or "Performance" or "Power").ToList();

        string hwVal = liveTelemetry is { TempC: > 0 }
            ? (liveTelemetry.HotspotTempC > liveTelemetry.TempC
                ? $"{liveTelemetry.TempC}°C · Δ{liveTelemetry.HotspotTempC - liveTelemetry.TempC:F0}°C"
                : $"{liveTelemetry.TempC}°C GPU")
            : "Sensors N/A";
        bool rebarWarn = hwItems.Any(i => i.Id == "rebar" && i.Status != "optimal");
        int displayRamGb = hwSpecs is { TotalRamGb: > 0 }
            ? hwSpecs.TotalRamGb
            : (liveTelemetry is { RamTotalGb: > 1 } ? (int)Math.Round(liveTelemetry.RamTotalGb) : 0);
        string hwSub = !string.IsNullOrWhiteSpace(pcieLink) ? pcieLink : (displayRamGb > 0 ? $"{displayRamGb} GB RAM" : "Sensors N/A");
        if (rebarWarn)
            hwSub = !string.IsNullOrWhiteSpace(pcieLink) ? $"ReBAR Off · {pcieLink}" : "ReBAR Off";
        else if (displayRamGb > 0 && !string.IsNullOrWhiteSpace(pcieLink))
            hwSub = $"{pcieLink} · {displayRamGb} GB";

        string storVal = healthRemainingPct >= 0
            ? $"{healthRemainingPct}% SSD Life"
            : (stor.SmartAvailable
                ? $"{stor.DiskCount} Disk(s) OK"
                : (!string.IsNullOrEmpty(stor.WorstDriveName) ? $"{stor.LowestFreePct:F0}% Free" : "No Drives"));
        string storSub = !string.IsNullOrEmpty(stor.WorstDriveName)
            ? $"{stor.WorstDriveName} {stor.LowestFreePct:F0}% free{(stor.MaxTempC > 0 ? $" · {stor.MaxTempC}°C" : (stor.SmartAvailable ? "" : " · SMART N/A"))}"
            : (stor.SmartAvailable ? $"{stor.DiskCount} Disk(s) SMART OK" : "SMART N/A");

        int totalIssues14d = stab.Bsods + stab.WheaHardwareErrors + stab.GpuTdrResets + stab.UnexpectedPowerLoss;
        string stabVal = !stab.QuerySucceeded ? "Log N/A" : (totalIssues14d == 0 ? "0 Crashes" : $"{totalIssues14d} Event(s)");
        string stabSub = !stab.QuerySucceeded
            ? "Event Log unreadable"
            : (totalIssues14d == 0 ? "0 BSOD · 0 TDR · 0 WHEA" : $"{stab.Bsods} BSOD · {stab.GpuTdrResets} TDR · {stab.WheaHardwareErrors} WHEA");

        int osFixCount = osItems.Count(i => i.Status is "action" or "warn");
        string osVal = osFixCount == 0 ? "All Tuned" : $"{osFixCount} To Fix";
        string osSub = curHz > 0 ? $"{curHz} Hz · {(winOptOn ? "Flip ON" : "Flip OFF")}" : "Win11 Gaming OS";

        var pillars = new List<HealthPillarSummary>
        {
            new() { Name = "Hardware", Status = RollupStatus(hwItems), Value = hwVal, Subtext = hwSub },
            new() { Name = "Storage", Status = RollupStatus(storItems), Value = storVal, Subtext = storSub },
            new() { Name = "Stability (14d)", Status = RollupStatus(stabItems), Value = stabVal, Subtext = stabSub },
            new() { Name = "Gaming OS", Status = RollupStatus(osItems), Value = osVal, Subtext = osSub },
        };

        string? snapDate = null;
        if (File.Exists(_snapshotPath))
        {
            try
            {
                var snap = JsonSerializer.Deserialize<HealthSnapshot>(File.ReadAllText(_snapshotPath));
                snapDate = snap?.SavedAt;
            }
            catch { }
        }

        return new HealthAuditReport
        {
            Score = score,
            HasSnapshot = File.Exists(_snapshotPath),
            SnapshotDate = snapDate,
            ShaderCacheMb = cacheMb,
            Pillars = pillars,
            Items = items,
        };
    }

    public static bool IsGpuRebarSupported(string? gpuName)
    {
        if (string.IsNullOrWhiteSpace(gpuName)) return true;
        string g = gpuName.Trim();

        // Pre-Ampere NVIDIA discrete GPUs never received official NVIDIA ReBAR driver support
        if (g.Contains("GTX ", StringComparison.OrdinalIgnoreCase) ||
            g.Contains("RTX 20", StringComparison.OrdinalIgnoreCase) ||
            g.Contains("GT ", StringComparison.OrdinalIgnoreCase) ||
            g.Contains("TITAN X", StringComparison.OrdinalIgnoreCase) ||
            g.Contains("TITAN V", StringComparison.OrdinalIgnoreCase) ||
            g.Contains("TITAN RTX", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Pre-RDNA AMD GPUs (Polaris / Vega / R9 / R7) do not support Smart Access Memory
        if (g.Contains("RX 460", StringComparison.OrdinalIgnoreCase) ||
            g.Contains("RX 470", StringComparison.OrdinalIgnoreCase) ||
            g.Contains("RX 480", StringComparison.OrdinalIgnoreCase) ||
            g.Contains("RX 550", StringComparison.OrdinalIgnoreCase) ||
            g.Contains("RX 560", StringComparison.OrdinalIgnoreCase) ||
            g.Contains("RX 570", StringComparison.OrdinalIgnoreCase) ||
            g.Contains("RX 580", StringComparison.OrdinalIgnoreCase) ||
            g.Contains("RX 590", StringComparison.OrdinalIgnoreCase) ||
            g.Contains("Radeon VII", StringComparison.OrdinalIgnoreCase) ||
            g.Contains("RX Vega", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    public static bool IsNvidiaDriverTooOldForRebar(string? gpuName, string? driverVersion)
    {
        if (string.IsNullOrWhiteSpace(driverVersion) || driverVersion == "N/A" || driverVersion == "—")
            return false;
        if (string.IsNullOrWhiteSpace(gpuName) ||
            !(gpuName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
              gpuName.Contains("GeForce", StringComparison.OrdinalIgnoreCase) ||
              gpuName.Contains("RTX ", StringComparison.OrdinalIgnoreCase)))
            return false;

        if (double.TryParse(driverVersion.Trim(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double ver))
        {
            return ver > 100.0 && ver < 465.89;
        }
        return false;
    }

    public static bool IsPreRebarRtx30Vbios(string? gpuName, string? vbiosVersion)
    {
        if (string.IsNullOrWhiteSpace(gpuName) || string.IsNullOrWhiteSpace(vbiosVersion))
            return false;

        string v = vbiosVersion.Trim();
        if (gpuName.Contains("RTX 3070", StringComparison.OrdinalIgnoreCase) &&
            !gpuName.Contains("3070 Ti", StringComparison.OrdinalIgnoreCase))
        {
            return v.StartsWith("94.04.25.", StringComparison.OrdinalIgnoreCase);
        }

        if (gpuName.Contains("RTX 3060 Ti", StringComparison.OrdinalIgnoreCase))
        {
            return v.StartsWith("94.04.27.", StringComparison.OrdinalIgnoreCase);
        }

        if ((gpuName.Contains("RTX 3080", StringComparison.OrdinalIgnoreCase) &&
             !gpuName.Contains("3080 Ti", StringComparison.OrdinalIgnoreCase)) ||
            (gpuName.Contains("RTX 3090", StringComparison.OrdinalIgnoreCase) &&
             !gpuName.Contains("3090 Ti", StringComparison.OrdinalIgnoreCase)))
        {
            return v.StartsWith("94.02.26.", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    public static string BuildRebarChecklist(
        string firmwareMode,
        TelemetrySnapshot liveTelemetry,
        int bar1TotalMb,
        string? cleanVbios,
        bool preRebarVbios,
        bool driverTooOld,
        GpuPciIdentity? gpuIdentity)
    {
        var parts = new List<string>();
        if (firmwareMode.Equals("UEFI", StringComparison.OrdinalIgnoreCase))
            parts.Add("Boot: UEFI ✓");
        else if (firmwareMode.Equals("Legacy BIOS", StringComparison.OrdinalIgnoreCase))
            parts.Add("Boot: Legacy/CSM ✗");

        if (!string.IsNullOrWhiteSpace(liveTelemetry.DriverVersion) &&
            liveTelemetry.DriverVersion != "N/A" &&
            liveTelemetry.DriverVersion != "—")
        {
            parts.Add(driverTooOld
                ? $"Driver: {liveTelemetry.DriverVersion} ✗ (<465.89)"
                : $"Driver: {liveTelemetry.DriverVersion} ✓");
        }

        if (cleanVbios != null)
        {
            parts.Add(preRebarVbios
                ? $"VBIOS: {cleanVbios} ✗ (Pre-ReBAR)"
                : $"VBIOS: {cleanVbios} ✓");
        }

        parts.Add($"BAR1: {bar1TotalMb} MB ✗");

        string idSummary = gpuIdentity?.FormatSummary() ?? "";
        if (!string.IsNullOrWhiteSpace(idSummary))
            parts.Add(idSummary);

        return string.Join(" · ", parts);
    }

    public static string BuildTechPowerUpVbiosLookupUrl(string? boardPartner, string? gpuName)
    {
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(boardPartner))
            query.Add($"manufacturer={Uri.EscapeDataString(boardPartner.Trim())}");

        string model = ExtractCleanGpuModel(gpuName);
        if (!string.IsNullOrWhiteSpace(model))
            query.Add($"model={Uri.EscapeDataString(model)}");

        return query.Count > 0
            ? $"https://www.techpowerup.com/vgabios/?{string.Join("&", query)}"
            : "https://www.techpowerup.com/vgabios/";
    }

    private static string ExtractCleanGpuModel(string? gpuName)
    {
        if (string.IsNullOrWhiteSpace(gpuName)) return "";
        string s = gpuName.Trim();
        foreach (string prefix in new[] { "NVIDIA GeForce ", "NVIDIA ", "GeForce ", "AMD Radeon ", "Radeon ", "Intel Arc " })
        {
            if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                s = s[prefix.Length..].Trim();
        }
        return s;
    }

    public static string BuildGpuIdentityCopyText(string? gpuName, string? vbiosVersion, GpuPciIdentity? gpuIdentity)
    {
        var parts = new List<string>();
        string title = !string.IsNullOrWhiteSpace(gpuIdentity?.BoardPartner)
            ? $"{gpuIdentity.BoardPartner} {gpuName}".Trim()
            : (gpuName ?? "GPU").Trim();
        if (!string.IsNullOrWhiteSpace(title)) parts.Add(title);
        if (!string.IsNullOrWhiteSpace(gpuIdentity?.DeviceId)) parts.Add($"Device {gpuIdentity.DeviceId}");
        if (!string.IsNullOrWhiteSpace(gpuIdentity?.SubsystemId)) parts.Add($"Subsystem {gpuIdentity.SubsystemId}");
        if (!string.IsNullOrWhiteSpace(vbiosVersion)) parts.Add($"VBIOS {vbiosVersion}");
        return string.Join(" | ", parts);
    }

    public static string BuildRebarGuide(
        SystemHardwareSpecs? hw,
        TelemetrySnapshot? liveTelemetry,
        string? gpuVbiosVersion = null,
        GpuPciIdentity? gpuIdentity = null,
        string? firmwareMode = null)
    {
        string board = $"{hw?.BoardManufacturer} {hw?.BoardProduct}";
        string steps;
        if (board.Contains("ASUS", StringComparison.OrdinalIgnoreCase))
            steps = "1) Reboot & tap Del/F2 → BIOS. 2) Press F7 (Advanced) → Boot → CSM → Launch CSM = Disabled. 3) Click 'ReSize BAR' (top-right) → On (or Advanced → PCI Subsystem Settings → Above 4G Decoding = Enabled, Re-Size BAR = Auto). 4) Press F10 to Save & Exit.";
        else if (board.Contains("MSI", StringComparison.OrdinalIgnoreCase) || board.Contains("Micro-Star", StringComparison.OrdinalIgnoreCase))
            steps = "1) Reboot & tap Del → BIOS. 2) Press F7 (Advanced) → Settings → Boot → UEFI mode (CSM Disabled). 3) Settings → Advanced → PCIe Subsystem Settings → Above 4G Memory = Enabled & Re-Size BAR Support = Enabled. 4) Press F10 to Save & Exit.";
        else if (board.Contains("GIGABYTE", StringComparison.OrdinalIgnoreCase) || board.Contains("AORUS", StringComparison.OrdinalIgnoreCase))
            steps = "1) Reboot & tap Del → BIOS. 2) Boot → CSM Support = Disabled. 3) Settings → IO Ports → Above 4G Decoding = Enabled & Re-Size BAR Support = Auto. 4) Press F10 to Save & Exit.";
        else if (board.Contains("ASRock", StringComparison.OrdinalIgnoreCase))
            steps = "1) Reboot & tap F2/Del → BIOS. 2) Boot → CSM = Disabled. 3) Advanced → PCI Configuration → Above 4G Decoding = Enabled & C.A.M. (Clever Access Memory) = Enabled. 4) Press F10 to Save & Exit.";
        else
            steps = "1) Reboot & tap Del/F2 → BIOS. 2) Boot → Disable CSM (UEFI mode). 3) Advanced → PCIe Settings → Enable Above 4G Decoding & Re-Size BAR Support. 4) Press F10 to Save & Exit.";

        if (!string.IsNullOrWhiteSpace(firmwareMode) &&
            firmwareMode.Equals("Legacy BIOS", StringComparison.OrdinalIgnoreCase))
        {
            return $"Legacy BIOS/CSM boot detected — Windows must boot in UEFI mode for ReBAR (convert OS disk from MBR to GPT using mbr2gpt /convert /allowFullOS, then disable CSM in BIOS): {steps}";
        }

        if (liveTelemetry != null && IsNvidiaDriverTooOldForRebar(liveTelemetry.GpuName, liveTelemetry.DriverVersion))
        {
            return $"Update NVIDIA Game Ready Driver to 465.89+ first (current: {liveTelemetry.DriverVersion}), then verify BIOS: {steps}";
        }

        string? rawVbios = !string.IsNullOrWhiteSpace(gpuVbiosVersion) ? gpuVbiosVersion : gpuIdentity?.VbiosVersion;
        string? cleanVbios = (!string.IsNullOrWhiteSpace(rawVbios) && rawVbios.Trim() != "—")
            ? rawVbios.Trim()
            : null;
        string partner = gpuIdentity?.BoardPartner ?? "";
        string idSuffix = (gpuIdentity != null && !string.IsNullOrWhiteSpace(gpuIdentity.DeviceId) && !string.IsNullOrWhiteSpace(gpuIdentity.SubsystemId))
            ? $" matching Device {gpuIdentity.DeviceId} & Subsystem {gpuIdentity.SubsystemId}"
            : "";

        string vendorUpdaterStep = partner switch
        {
            "EVGA" => $"EVGA Precision X1's ReBAR update servers are offline — click 'VBIOS Lookup' to download the verified TechPowerUp ReBAR ROM{idSuffix} and flash via NVFlash (back up first with nvflash64 --save)",
            "ASUS" => "run ASUS's official ReBAR GPU VBIOS updater from your card's ASUS Support page",
            "MSI" => "update GPU VBIOS via MSI Center → Live Update → Advanced Scan",
            "Gigabyte" => "install the official ReBAR VBIOS updater from your card's Gigabyte Support page",
            "NVIDIA" => "run NVIDIA's official Founders Edition Resizable BAR Firmware Update Tool",
            _ => $"update GPU firmware via your vendor's official ReBAR updater or TechPowerUp verified ROM{idSuffix} + NVFlash",
        };

        if (IsPreRebarRtx30Vbios(liveTelemetry?.GpuName, cleanVbios))
        {
            return $"GPU VBIOS update required ({cleanVbios} is a pre-ReBAR RTX 30-series VBIOS — motherboard BIOS alone won't enable ReBAR): {vendorUpdaterStep}, then verify motherboard BIOS: {steps}";
        }

        if (!string.IsNullOrEmpty(liveTelemetry?.GpuName) &&
            liveTelemetry.GpuName.Contains("RTX 30", StringComparison.OrdinalIgnoreCase))
        {
            string vbiosTag = cleanVbios != null ? $" · VBIOS {cleanVbios}" : "";
            steps += partner == "EVGA"
                ? $" (RTX 30-series{vbiosTag}: if still 256 MB after BIOS change, note EVGA Precision X1 ReBAR servers are offline — use TechPowerUp verified ROM{idSuffix} + NVFlash.)"
                : $" (RTX 30-series{vbiosTag}: if still 256 MB after BIOS change, run your GPU vendor's official ReBAR VBIOS updater.)";
        }
        return steps;
    }

    public static string BuildXmpGuide(SystemHardwareSpecs? hw)
    {
        string board = $"{hw?.BoardManufacturer} {hw?.BoardProduct}";
        if (board.Contains("ASUS", StringComparison.OrdinalIgnoreCase))
            return "1) Reboot & tap Del/F2 → BIOS EZ Mode. 2) Set X.M.P. / D.O.C.P. / EXPO to Profile 1 (or Advanced → Ai Tweaker → Ai Overclock Tuner). 3) Press F10 to Save & Exit.";
        if (board.Contains("MSI", StringComparison.OrdinalIgnoreCase) || board.Contains("Micro-Star", StringComparison.OrdinalIgnoreCase))
            return "1) Reboot & tap Del → BIOS. 2) Click A-XMP / EXPO Profile 1 at top-left. 3) Press F10 to Save & Exit.";
        if (board.Contains("GIGABYTE", StringComparison.OrdinalIgnoreCase) || board.Contains("AORUS", StringComparison.OrdinalIgnoreCase))
            return "1) Reboot & tap Del → BIOS. 2) Tweaker → Extreme Memory Profile (X.M.P. / EXPO) = Profile 1. 3) Press F10 to Save & Exit.";
        if (board.Contains("ASRock", StringComparison.OrdinalIgnoreCase))
            return "1) Reboot & tap F2/Del → BIOS. 2) OC Tweaker → DRAM Configuration → Load XMP / EXPO Setting = Profile 1. 3) Press F10 to Save & Exit.";
        return "1) Reboot & tap Del/F2 → BIOS. 2) Enable XMP (Intel) or EXPO / DOCP (AMD) Profile 1 under Memory/OC settings. 3) Press F10 to Save & Exit.";
    }

    public static string FormatPlainTextReport(HealthAuditReport report, SystemHardwareSpecs? hw = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"=== Electron PC Health Snapshot ({DateTime.Now:yyyy-MM-dd HH:mm}) ===");
        sb.AppendLine($"Overall Score: {report.Score}/100");
        if (hw != null)
        {
            string ramPart = hw.TotalRamGb > 0 ? $" · {hw.TotalRamGb} GB {hw.RamType}-{hw.RamSpeedMts}" : "";
            sb.AppendLine($"System: {hw.CpuName}{ramPart} · {hw.BoardManufacturer} {hw.BoardProduct}");
        }
        foreach (var p in report.Pillars)
            sb.AppendLine($"  [{p.Status.ToUpperInvariant(),-7}] {p.Name,-15}: {p.Value} ({p.Subtext})");
        sb.AppendLine();
        foreach (var it in report.Items)
            sb.AppendLine($"  [{it.Status.ToUpperInvariant(),-7}] {it.Title}: {it.CurrentValue}");
        return sb.ToString().TrimEnd();
    }

    public (bool Ok, string Message) ApplyFix(string id)
    {
        EnsureSnapshotTaken();

        try
        {
            switch (id)
            {
                case "windowed-opt":
                    using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences"))
                    {
                        string existing = key.GetValue("DirectXUserGlobalSettings")?.ToString() ?? "";
                        var parts = existing.Split(';', StringSplitOptions.RemoveEmptyEntries)
                            .Where(p => !p.StartsWith("SwapEffectUpgradeEnable=", StringComparison.OrdinalIgnoreCase))
                            .ToList();
                        parts.Add("SwapEffectUpgradeEnable=1");
                        key.SetValue("DirectXUserGlobalSettings", string.Join(";", parts) + ";", RegistryValueKind.String);
                    }
                    return (true, "Enabled Windows 11 Optimizations for Windowed Games (Hardware Independent Flip active).");

                case "mouse-accel":
                    using (var key = Registry.CurrentUser.CreateSubKey(@"Control Panel\Mouse"))
                    {
                        key.SetValue("MouseSpeed", "0", RegistryValueKind.String);
                        key.SetValue("MouseThreshold1", "0", RegistryValueKind.String);
                        key.SetValue("MouseThreshold2", "0", RegistryValueKind.String);
                    }
                    // Apply immediately without requiring sign-out!
                    SystemParametersInfo(SPI_SETMOUSE, 0, new[] { 0, 0, 0 }, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
                    return (true, "Disabled Mouse Acceleration immediately (1:1 raw input active).");

                case "game-mode":
                    using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\GameBar"))
                    {
                        key.SetValue("AutoGameModeEnabled", 1, RegistryValueKind.DWord);
                    }
                    return (true, "Enabled Windows Game Mode.");

                case "game-dvr":
                    using (var k1 = Registry.CurrentUser.CreateSubKey(@"System\GameConfigStore"))
                        k1.SetValue("GameDVR_Enabled", 0, RegistryValueKind.DWord);
                    using (var k2 = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\GameDVR"))
                        k2.SetValue("AppCaptureEnabled", 0, RegistryValueKind.DWord);
                    return (true, "Disabled Xbox Background Recording (Game DVR).");

                case "hags":
                    if (!NvmlService.IsAdministrator())
                        return (false, "Enabling HAGS modifies HKLM and requires running Electron as Administrator.");
                    using (var key = Registry.LocalMachine.CreateSubKey(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers"))
                    {
                        key.SetValue("HwSchMode", 2, RegistryValueKind.DWord);
                    }
                    return (true, "Enabled HAGS (HwSchMode=2). Restart Windows to take effect.");

                case "power-plan":
                    var ok = SetPowerPlan("381b4222-f694-41f0-9685-ff5bb260df2e");
                    return ok
                        ? (true, "Switched Windows Power Plan from Power Saver to Balanced.")
                        : (false, "Balanced power plan not available on this Windows image.");

                case "shader-cache":
                    var (deleted, freedMb) = CleanShaderCaches();
                    return (true, $"Cleaned {deleted} stale shader cache files ({freedMb} MB freed).");

                case "igpu-offload":
                case "vram-spillover":
                    var off = _vramGuard.ApplyIgpuOffload();
                    return (off.Ok, off.Message);

                default:
                    return (false, $"Unknown health item: {id}");
            }
        }
        catch (Exception ex)
        {
            return (false, $"Could not apply fix: {ex.Message}");
        }
    }

    public (bool Ok, string Message) RevertAllToSnapshot()
    {
        if (!File.Exists(_snapshotPath))
            return (false, "No snapshot saved yet — nothing has been modified by Electron.");

        try
        {
            var snap = JsonSerializer.Deserialize<HealthSnapshot>(File.ReadAllText(_snapshotPath));
            if (snap == null) return (false, "Snapshot file was empty.");

            if (snap.MouseSpeed != null)
            {
                using var key = Registry.CurrentUser.CreateSubKey(@"Control Panel\Mouse");
                key.SetValue("MouseSpeed", snap.MouseSpeed, RegistryValueKind.String);
                key.SetValue("MouseThreshold1", snap.MouseThreshold1 ?? "6", RegistryValueKind.String);
                key.SetValue("MouseThreshold2", snap.MouseThreshold2 ?? "10", RegistryValueKind.String);
                int.TryParse(snap.MouseThreshold1, out int t1);
                int.TryParse(snap.MouseThreshold2, out int t2);
                int.TryParse(snap.MouseSpeed, out int ms);
                SystemParametersInfo(SPI_SETMOUSE, 0, new[] { t1, t2, ms }, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
            }

            if (snap.AutoGameModeEnabled.HasValue)
            {
                using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\GameBar");
                key.SetValue("AutoGameModeEnabled", snap.AutoGameModeEnabled.Value, RegistryValueKind.DWord);
            }

            if (snap.GameDvrEnabled.HasValue)
            {
                using var k1 = Registry.CurrentUser.CreateSubKey(@"System\GameConfigStore");
                k1.SetValue("GameDVR_Enabled", snap.GameDvrEnabled.Value, RegistryValueKind.DWord);
            }
            if (snap.AppCaptureEnabled.HasValue)
            {
                using var k2 = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\GameDVR");
                k2.SetValue("AppCaptureEnabled", snap.AppCaptureEnabled.Value, RegistryValueKind.DWord);
            }

            if (snap.HwSchMode.HasValue && NvmlService.IsAdministrator())
            {
                using var key = Registry.LocalMachine.CreateSubKey(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers");
                key.SetValue("HwSchMode", snap.HwSchMode.Value, RegistryValueKind.DWord);
            }

            if (!string.IsNullOrWhiteSpace(snap.PowerPlanGuid))
            {
                SetPowerPlan(snap.PowerPlanGuid);
            }

            if (snap.DirectXGlobalSettingsExisted && snap.DirectXGlobalSettings != null)
            {
                using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences");
                key.SetValue("DirectXUserGlobalSettings", snap.DirectXGlobalSettings, RegistryValueKind.String);
            }
            else if (!snap.DirectXGlobalSettingsExisted)
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences", writable: true);
                key?.DeleteValue("DirectXUserGlobalSettings", throwOnMissingValue: false);
            }

            if (_vramGuard.HasOffloadBackup)
                _vramGuard.RevertIgpuOffload();

            return (true, $"Reverted all settings to original snapshot ({snap.SavedAt}).");
        }
        catch (Exception ex)
        {
            return (false, $"Revert failed: {ex.Message}");
        }
    }

    private void EnsureSnapshotTaken()
    {
        if (File.Exists(_snapshotPath)) return;
        try
        {
            var (planGuid, _) = GetActivePowerPlan();
            string? dxGlobalRaw = ReadHkcuString(@"Software\Microsoft\DirectX\UserGpuPreferences", "DirectXUserGlobalSettings");
            var snap = new HealthSnapshot
            {
                SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
                MouseSpeed = ReadHkcuString(@"Control Panel\Mouse", "MouseSpeed") ?? "1",
                MouseThreshold1 = ReadHkcuString(@"Control Panel\Mouse", "MouseThreshold1") ?? "6",
                MouseThreshold2 = ReadHkcuString(@"Control Panel\Mouse", "MouseThreshold2") ?? "10",
                AutoGameModeEnabled = ReadHkcuInt(@"Software\Microsoft\GameBar", "AutoGameModeEnabled", 1),
                GameDvrEnabled = ReadHkcuInt(@"System\GameConfigStore", "GameDVR_Enabled", 0),
                AppCaptureEnabled = ReadHkcuInt(@"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0),
                HwSchMode = ReadHklmInt(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode", 2),
                PowerPlanGuid = planGuid,
                DirectXGlobalSettings = dxGlobalRaw,
                DirectXGlobalSettingsExisted = dxGlobalRaw != null,
            };
            File.WriteAllText(_snapshotPath, JsonSerializer.Serialize(snap, JsonOpts));
        }
        catch { }
    }

    private static (int CurHz, int MaxHz, int Width, int Height) ReadDisplayRefreshRate()
    {
        try
        {
            var current = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            if (!EnumDisplaySettings(null, ENUM_CURRENT_SETTINGS, ref current))
                return (0, 0, 0, 0);

            int curHz = (int)current.dmDisplayFrequency;
            int width = (int)current.dmPelsWidth;
            int height = (int)current.dmPelsHeight;
            int maxHz = curHz;

            var mode = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            int i = 0;
            while (EnumDisplaySettings(null, i++, ref mode))
            {
                if (mode.dmPelsWidth == current.dmPelsWidth && mode.dmPelsHeight == current.dmPelsHeight)
                {
                    if ((int)mode.dmDisplayFrequency > maxHz)
                        maxHz = (int)mode.dmDisplayFrequency;
                }
            }
            return (curHz, maxHz, width, height);
        }
        catch
        {
            return (0, 0, 0, 0);
        }
    }

    public static (string Guid, string Name) GetActivePowerPlan()
    {
        try
        {
            string output = RunPowerCfg("/getactivescheme");
            // Power Scheme GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (Balanced)
            int idx = output.IndexOf(':');
            if (idx >= 0)
            {
                string rest = output[(idx + 1)..].Trim();
                var parts = rest.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                string guid = parts.Length > 0 ? parts[0].Trim() : "";
                string name = parts.Length > 1 ? parts[1].Trim().Trim('(', ')') : "Unknown";
                return (guid, name);
            }
        }
        catch { }
        return ("", "Balanced");
    }

    public static bool SetPowerPlan(string guid)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "powercfg.exe",
                Arguments = $"/setactive {guid}",
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            p?.WaitForExit(3000);
            return p != null && p.ExitCode == 0;
        }
        catch { return false; }
    }

    private static string RunPowerCfg(string args)
    {
        using var p = Process.Start(new ProcessStartInfo
        {
            FileName = "powercfg.exe",
            Arguments = args,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        });
        if (p == null) return "";
        string stdout = p.StandardOutput.ReadToEnd();
        p.WaitForExit(3000);
        return stdout;
    }

    private static string[] GetShaderCacheDirs()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new[]
        {
            Path.Combine(local, "D3DSCache"),
            Path.Combine(local, "NVIDIA", "DXCache"),
            Path.Combine(local, "NVIDIA", "GLCache"),
            Path.Combine(local, "AMD", "DxCache"),
            Path.Combine(local, "AMD", "GLCache"),
        };
    }

    private static int CalculateShaderCacheMb()
    {
        long total = 0;
        foreach (var dir in GetShaderCacheDirs())
        {
            if (!Directory.Exists(dir)) continue;
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try { total += new FileInfo(f).Length; } catch { }
                }
            }
            catch { }
        }
        return (int)Math.Round(total / (1024.0 * 1024.0));
    }

    private static (int FilesDeleted, int FreedMb) CleanShaderCaches()
    {
        int deleted = 0;
        long bytes = 0;
        foreach (var dir in GetShaderCacheDirs())
        {
            if (!Directory.Exists(dir)) continue;
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        long len = new FileInfo(f).Length;
                        File.Delete(f);
                        deleted++;
                        bytes += len;
                    }
                    catch { /* locked by active driver/game — safely skip */ }
                }
            }
            catch { }
        }
        return (deleted, (int)Math.Round(bytes / (1024.0 * 1024.0)));
    }

    private static string? ReadHkcuString(string subKey, string valueName)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(subKey);
            return k?.GetValue(valueName)?.ToString();
        }
        catch { return null; }
    }

    private static int ReadHkcuInt(string subKey, string valueName, int fallback)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(subKey);
            var val = k?.GetValue(valueName);
            return val != null ? Convert.ToInt32(val) : fallback;
        }
        catch { return fallback; }
    }

    private CachedStabilitySnapshot ReadStability14Days()
    {
        if (_stabilityCache != null && (DateTime.UtcNow - _stabilityCache.ReadUtc).TotalMinutes < 2.0)
            return _stabilityCache;

        // 14 days = 1,209,600,000 ms
        int bsods = CountSystemEvents("*[System[(Provider[@Name='Microsoft-Windows-WER-SystemErrorReporting'] or Provider[@Name='BugCheck']) and EventID=1001 and TimeCreated[timediff(@SystemTime) <= 1209600000]]]");
        int kp41 = CountSystemEvents("*[System[Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=41 and TimeCreated[timediff(@SystemTime) <= 1209600000]]]");
        int tdrs = CountSystemEvents("*[System[Provider[@Name='Display'] and EventID=4101 and TimeCreated[timediff(@SystemTime) <= 1209600000]]]");
        int whea = CountSystemEvents("*[System[Provider[@Name='Microsoft-Windows-WHEA-Logger'] and (EventID=18 or EventID=19 or EventID=20) and TimeCreated[timediff(@SystemTime) <= 1209600000]]]");
        bool ok = bsods >= 0 && kp41 >= 0 && tdrs >= 0 && whea >= 0;

        _stabilityCache = new CachedStabilitySnapshot
        {
            ReadUtc = DateTime.UtcNow,
            QuerySucceeded = ok,
            Bsods = Math.Max(0, bsods),
            UnexpectedPowerLoss = Math.Max(0, kp41),
            GpuTdrResets = Math.Max(0, tdrs),
            WheaHardwareErrors = Math.Max(0, whea),
        };
        return _stabilityCache;
    }

    private static int CountSystemEvents(string xpath)
    {
        IntPtr hQuery = IntPtr.Zero;
        try
        {
            hQuery = EvtQuery(IntPtr.Zero, "System", xpath, 0x1 | 0x200);
            if (hQuery == IntPtr.Zero) return -1;
            int total = 0;
            var batch = new IntPtr[32];
            while (total < 200 && EvtNext(hQuery, batch.Length, batch, 500, 0, out int returned) && returned > 0)
            {
                total += returned;
                for (int i = 0; i < returned; i++)
                {
                    if (batch[i] != IntPtr.Zero) EvtClose(batch[i]);
                }
            }
            return total;
        }
        catch { return -1; }
        finally
        {
            if (hQuery != IntPtr.Zero) EvtClose(hQuery);
        }
    }

    private CachedStorageSnapshot ReadStorageHealth()
    {
        if (_storageCache != null && (DateTime.UtcNow - _storageCache.ReadUtc).TotalMinutes < 5.0)
            return _storageCache;

        double lowestFreePct = 100.0;
        double lowestFreeGb = 0;
        string worstDrive = "";
        int volumes = 0;
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                if (d.DriveType != DriveType.Fixed || !d.IsReady || d.TotalSize <= 0) continue;
                volumes++;
                double pct = (d.AvailableFreeSpace * 100.0) / d.TotalSize;
                if (pct < lowestFreePct)
                {
                    lowestFreePct = pct;
                    lowestFreeGb = d.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                    worstDrive = d.Name.TrimEnd('\\');
                }
            }
        }
        catch { }

        int disks = 0, unhealthy = 0, maxWear = -1, maxTemp = 0, uncorrected = 0;
        bool smartOk = false;
        try
        {
            var scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Storage");
            scope.Connect();
            using (var s1 = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT HealthStatus FROM MSFT_PhysicalDisk")))
            {
                foreach (ManagementObject obj in s1.Get())
                {
                    disks++;
                    int hs = obj["HealthStatus"] != null ? Convert.ToInt32(obj["HealthStatus"]) : 0;
                    if (hs != 0) unhealthy++; // 0 = Healthy in MSFT_PhysicalDisk CIM schema
                }
            }
            smartOk = disks > 0;
            using (var s2 = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT Wear, Temperature, ReadErrorsUncorrected, WriteErrorsUncorrected FROM MSFT_StorageReliabilityCounter")))
            {
                foreach (ManagementObject obj in s2.Get())
                {
                    if (obj["Wear"] != null)
                    {
                        int w = Convert.ToInt32(obj["Wear"]);
                        if (w >= 0 && w <= 100 && w > maxWear) maxWear = w;
                    }
                    if (obj["Temperature"] != null)
                    {
                        int tc = Convert.ToInt32(obj["Temperature"]);
                        if (tc > 0 && tc < 120 && tc > maxTemp) maxTemp = tc;
                    }
                    if (obj["ReadErrorsUncorrected"] != null)
                        uncorrected += Math.Max(0, Convert.ToInt32(obj["ReadErrorsUncorrected"]));
                    if (obj["WriteErrorsUncorrected"] != null)
                        uncorrected += Math.Max(0, Convert.ToInt32(obj["WriteErrorsUncorrected"]));
                }
            }
        }
        catch { }

        _storageCache = new CachedStorageSnapshot
        {
            ReadUtc = DateTime.UtcNow,
            SmartAvailable = smartOk,
            VolumeCount = volumes,
            DiskCount = disks,
            UnhealthyDisks = unhealthy,
            MaxWearPct = maxWear,
            MaxTempC = maxTemp,
            UncorrectedErrors = uncorrected,
            WorstDriveName = worstDrive,
            LowestFreePct = Math.Round(lowestFreePct, 1),
            LowestFreeGb = Math.Round(lowestFreeGb, 0),
        };
        return _storageCache;
    }

    private static int ReadHklmInt(string subKey, string valueName, int fallback)
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(subKey);
            var val = k?.GetValue(valueName);
            return val != null ? Convert.ToInt32(val) : fallback;
        }
        catch { return fallback; }
    }
}
