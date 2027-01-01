using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using ElectronLinux.Models;

namespace ElectronLinux.Services;

/// <summary>
/// Proven Linux gaming system health audit — only verified kernel/gaming bottlenecks:
/// vm.max_map_count, CPU frequency governor, Feral GameMode, MangoHud, AMD overdrive flag, and Steam shader cache.
/// </summary>
public sealed class LinuxHealthAuditService
{
    private readonly LinuxGpuService _gpu;
    private readonly LinuxHandheldService? _handheld;
    private readonly LinuxVramGuardService _vramGuard;
    private DateTime _lastJournalCheckUtc = DateTime.MinValue;
    private bool _cachedJournalAvailable;
    private int _cachedKernelHwErrors;
    private int _cachedGpuResets;

    public LinuxHealthAuditService(LinuxGpuService gpu, LinuxHandheldService? handheld = null, LinuxVramGuardService? vramGuard = null)
    {
        _gpu = gpu;
        _handheld = handheld;
        _vramGuard = vramGuard ?? new LinuxVramGuardService();
    }

    public LinuxHealthReport RunAudit()
    {
        var items = new List<LinuxHealthItem>();
        int score = 100;
        var liveGpu = _gpu.Poll();

        // 0A. 14-Day Kernel & GPU Stability (journalctl -k hardware MCE & GPU reset check)
        var (logAvail, hwErrs, gpuResets) = ReadLinuxStability14d();
        string stabStatus = !logAvail ? "optimal" : ((hwErrs > 0 || gpuResets >= 2) ? "action" : (gpuResets > 0 ? "warn" : "optimal"));
        if (stabStatus == "action") score -= 14; else if (stabStatus == "warn") score -= 7;
        items.Add(new LinuxHealthItem
        {
            Id = "stability-14d",
            Title = "14-Day Kernel & GPU Stability",
            Status = stabStatus,
            CurrentValue = !logAvail
                ? "Unavailable (journalctl -k unreadable)"
                : ((hwErrs + gpuResets) == 0 ? "0 MCE Errors · 0 GPU Resets (14d)" : $"{hwErrs} Hardware MCE · {gpuResets} GPU Reset(s) (14d)"),
            RecommendedValue = "0 MCE · 0 GPU Resets",
            Impact = !logAvail
                ? "Could not query systemd kernel journal (add user to systemd-journal group or run with daemon)."
                : ((hwErrs + gpuResets) == 0
                    ? "Verified 14-day kernel journal: 0 machine-check hardware errors and 0 GPU reset / NVRM Xid events."
                    : "Kernel journal recorded hardware MCE or GPU reset events over the last 14 days."),
            CanAutoFix = false,
        });

        // 0B. NVMe / SSD Temp & Free-Space Headroom
        var (nvmeTempC, worstMount, freePct, freeGb) = ReadLinuxStorageHealth();
        string storStatus = freePct < 8.0 ? "action" : ((freePct < 15.0 || nvmeTempC >= 65) ? "warn" : "optimal");
        if (storStatus == "action") score -= 12; else if (storStatus == "warn") score -= 6;
        string tempPart = nvmeTempC > 0 ? $" · NVMe {nvmeTempC}°C" : "";
        items.Add(new LinuxHealthItem
        {
            Id = "storage-health",
            Title = "SSD / NVMe Temp & Free-Space Headroom",
            Status = storStatus,
            CurrentValue = $"{worstMount} {freePct:F0}% Free ({freeGb:F0} GB){tempPart}",
            RecommendedValue = "<65°C · ≥15% Free Space",
            Impact = freePct < 15.0
                ? $"Mount {worstMount} is at {freePct:F0}% free — below 15%, dynamic NVMe SLC write cache shrinks and GC latency rises."
                : (nvmeTempC >= 65
                    ? $"NVMe hwmon sensor reads {nvmeTempC}°C (near typical 70°C thermal throttle threshold)."
                    : "Fixed volume free space is ≥15% and NVMe hwmon temp is below 65°C."),
            CanAutoFix = false,
        });

        // 0C. Thermal Paste & Cooling Health (Load-Aware GPU Hotspot ΔT = P × R_th)
        if (liveGpu.TempC > 0)
        {
            double hsDelta = liveGpu.HotspotTempC > liveGpu.TempC ? Math.Round(liveGpu.HotspotTempC - liveGpu.TempC, 1) : 0;
            bool underLoad = liveGpu.GpuLoadPercent >= 50 || liveGpu.PowerDrawW >= 80;
            bool hotIdle = !underLoad && liveGpu.GpuLoadPercent < 12 && liveGpu.TempC >= 62;
            string thermStatus = (hsDelta >= 25.0 || hotIdle || liveGpu.TempC >= 85)
                ? "action"
                : ((underLoad && hsDelta >= 18.0) ? "warn" : "optimal");
            if (thermStatus == "action") score -= 12; else if (thermStatus == "warn") score -= 6;
            string loadTag = underLoad ? "Load" : "Idle";
            string hsStr = hsDelta > 0 ? $" · Hotspot Δ {hsDelta:F0}°C ({liveGpu.HotspotTempC:F0}°C, {loadTag})" : $" ({loadTag})";
            items.Add(new LinuxHealthItem
            {
                Id = "thermal-health",
                Title = "Thermal Paste & Cooling Health",
                Status = thermStatus,
                CurrentValue = $"GPU {liveGpu.TempC}°C{hsStr}",
                RecommendedValue = "Load Hotspot Δ ≤15°C · Idle <62°C",
                Impact = hsDelta >= 25.0
                    ? $"Measured {hsDelta:F0}°C core-to-hotspot delta — elevated thermal resistance indicates aging paste or cooler mount issue."
                    : (underLoad
                        ? $"Measured under load ({liveGpu.GpuLoadPercent}% GPU, {liveGpu.PowerDrawW:F0}W) — core-to-hotspot Δ is within normal range."
                        : "Idle GPU sensors nominal — hotspot thermal-paste delta is most diagnostic under ≥50% GPU load."),
                CanAutoFix = false,
            });
        }

        // 0D. Live RAM Pressure (/proc/meminfo)
        double ramUsedPct = liveGpu.RamTotalGb > 1 ? (liveGpu.RamUsedGb * 100.0 / liveGpu.RamTotalGb) : 0;
        if (ramUsedPct > 0)
        {
            bool highRam = ramUsedPct >= 88.0;
            if (highRam) score -= 6;
            items.Add(new LinuxHealthItem
            {
                Id = "ram-pressure",
                Title = "System Memory Pressure",
                Status = highRam ? "warn" : "optimal",
                CurrentValue = $"{liveGpu.RamUsedGb:F1} / {liveGpu.RamTotalGb:F0} GB ({ramUsedPct:F0}%)",
                RecommendedValue = "<85% Used",
                Impact = highRam ? "High RAM pressure can trigger swap thrashing & frametime hitches." : "Plenty of free RAM headroom.",
                CanAutoFix = false,
            });
        }

        // 1. vm.max_map_count (Critical for modern Steam/Proton DX12 games!)
        long mapCount = ReadLong("/proc/sys/vm/max_map_count");
        bool mapOk = mapCount >= 1048576 || !OperatingSystem.IsLinux();
        if (!mapOk) score -= 20;
        items.Add(new LinuxHealthItem
        {
            Id = "max-map-count",
            Title = "Kernel vm.max_map_count (Proton / DX12 Stability)",
            Status = mapOk ? "optimal" : "action",
            CurrentValue = mapCount > 0 ? mapCount.ToString("N0") : "Default",
            RecommendedValue = "1,048,576+",
            Impact = "Prevents out-of-memory crashes in heavy Proton/Wine games (Star Citizen, Hogwarts, DayZ, Battlefield).",
            CanAutoFix = !mapOk,
        });

        // 2. CPU Frequency Governor / AMD & Intel P-State EPP
        string drv = ReadTrim("/sys/devices/system/cpu/cpu0/cpufreq/scaling_driver");
        string gov = ReadTrim("/sys/devices/system/cpu/cpu0/cpufreq/scaling_governor");
        string epp = ReadTrim("/sys/devices/system/cpu/cpu0/cpufreq/energy_performance_preference");
        bool isEppDriver = drv.Equals("amd-pstate-epp", StringComparison.OrdinalIgnoreCase) ||
                           (drv.Equals("intel_pstate", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(epp));
        bool govOk = isEppDriver
            ? (string.IsNullOrEmpty(epp) || epp is "performance" or "balance_performance" or "balance_power" or "default")
            : (string.IsNullOrEmpty(gov) || gov is "performance" or "schedutil" or "ondemand");
        if (!govOk) score -= 15;
        items.Add(new LinuxHealthItem
        {
            Id = "cpu-governor",
            Title = isEppDriver ? $"{(drv.StartsWith("intel", StringComparison.OrdinalIgnoreCase) ? "Intel" : "AMD")} P-State EPP (CPU Energy Preference)" : "CPU Frequency Governor",
            Status = govOk ? "optimal" : "warn",
            CurrentValue = isEppDriver ? $"{drv} • {epp}" : (string.IsNullOrEmpty(gov) ? "Kernel Default" : gov),
            RecommendedValue = isEppDriver ? "balance_performance / performance" : "performance / schedutil",
            Impact = isEppDriver
                ? $"Under {drv}, powersave governor is normal — EPP controls boost responsiveness vs efficiency."
                : "Avoids powersave clock down-stepping that causes 1% low frametime stutters in CPU-bound games.",
            CanAutoFix = !govOk,
        });

        // 3. Feral GameMode (on handhelds with amd-pstate-epp / Gamescope, GameMode is optional)
        bool hasGameMode = LinuxMangoHudService.CommandExists("gamemoderun");
        bool isHandheld = _handheld != null && _handheld.IsHandheld;
        if (!hasGameMode && !isHandheld) score -= 10;
        items.Add(new LinuxHealthItem
        {
            Id = "gamemode",
            Title = "Feral GameMode (Auto CPU Boost on Game Launch)",
            Status = (hasGameMode || isHandheld) ? "optimal" : "warn",
            CurrentValue = hasGameMode ? "Installed" : (isHandheld ? "Managed by Handheld EPP / Gamescope" : "Not installed"),
            RecommendedValue = isHandheld ? "EPP / Gamescope (or gamemoderun)" : "Installed (gamemoderun)",
            Impact = isHandheld
                ? "SteamOS / Bazzite Gamescope and Electron's per-game AMD EPP profiles already manage CPU boost automatically."
                : "Automatically switches CPU governor & I/O priority while playing without modifying system defaults permanently.",
            CanAutoFix = false,
        });

        // 4. MangoHud Overlay
        bool hasMango = LinuxMangoHudService.CommandExists("mangohud");
        if (!hasMango) score -= 10;
        items.Add(new LinuxHealthItem
        {
            Id = "mangohud",
            Title = "MangoHud (Zero-Injection FPS & Frametime Layer)",
            Status = hasMango ? "optimal" : "warn",
            CurrentValue = hasMango ? "Installed" : "Not installed",
            RecommendedValue = "Installed",
            Impact = "Standard Wayland/X11/Gamescope Vulkan & OpenGL FPS overlay — configurable right in Electron's Overlay tab.",
            CanAutoFix = false,
        });

        // 5. AMD Overdrive ppfeaturemask (only shown on desktop AMD GPUs — handheld APUs lock OD in SMU firmware)
        if (_gpu.Vendor == "AMD" && !isHandheld)
        {
            bool odOk = _gpu.IsAmdOverdriveEnabled;
            if (!odOk) score -= 10;
            items.Add(new LinuxHealthItem
            {
                Id = "amd-overdrive",
                Title = "AMD Kernel OverDrive (amdgpu.ppfeaturemask)",
                Status = odOk ? "optimal" : "warn",
                CurrentValue = odOk ? "Enabled (pp_od_clk_voltage ready)" : "Locked by kernel default",
                RecommendedValue = "amdgpu.ppfeaturemask=0xfffd7fff",
                Impact = "Add amdgpu.ppfeaturemask=0xfffd7fff (or 0xffffffff) to your bootloader kernel parameters to unlock AMD voltage & clock curve tuning.",
                CanAutoFix = false,
            });
        }

        // 6. 10 GB Mesa / NVIDIA Shader Disk Cache + Live VRAM Spillover & Background Hogs (Windows parity)
        var vramSnap = _vramGuard.Sample();
        if (!vramSnap.LargeShaderCacheEnabled) score -= 4;
        items.Add(new LinuxHealthItem
        {
            Id = "shader-cache-10gb",
            Title = "GPU Shader Disk Cache Limit (10 GB)",
            Status = vramSnap.LargeShaderCacheEnabled ? "optimal" : "warn",
            CurrentValue = vramSnap.LargeShaderCacheEnabled ? "10 GB (Mesa + NVIDIA)" : "Driver Default",
            RecommendedValue = "10 GB (MESA_SHADER_CACHE_MAX_SIZE + __GL_SHADER_DISK_CACHE_SIZE)",
            Impact = "Prevents Mesa/NVIDIA from evicting compiled shaders across multiple UE5/DX12/Vulkan games.",
            CanAutoFix = !vramSnap.LargeShaderCacheEnabled,
        });

        if (vramSnap.Sampled)
        {
            bool is8GbTier = liveGpu.VramTotalMb is > 0 and <= 8500;
            bool spillWarn = vramSnap.ActiveGameGttSpilloverMb >= 300;
            bool bgWarn = vramSnap.TotalBackgroundVramMb >= (is8GbTier ? 450 : 800);
            string hogStr = vramSnap.TopBackgroundHogs.Count > 0
                ? string.Join(", ", vramSnap.TopBackgroundHogs.Select(h => $"{h.Name} {h.VramMb} MB"))
                : "None";

            string vramStatus = (spillWarn || bgWarn) ? "warn" : "optimal";
            if (vramStatus == "warn") score -= 5;
            items.Add(new LinuxHealthItem
            {
                Id = "vram-guard",
                Title = "Live VRAM Spillover & Background Hogs",
                Status = vramStatus,
                CurrentValue = spillWarn
                    ? $"{vramSnap.ActiveGameName}: {vramSnap.ActiveGameGttSpilloverMb} MB GTT spillover · Bg {vramSnap.TotalBackgroundVramMb} MB"
                    : $"0 MB spillover · Bg {vramSnap.TotalBackgroundVramMb} MB",
                RecommendedValue = "0 MB GTT spillover · <400 MB background VRAM",
                Impact = spillWarn
                    ? $"{vramSnap.ActiveGameName} is spilling {vramSnap.ActiveGameGttSpilloverMb} MB over PCIe into system RAM (GTT). Top desktop hogs: {hogStr}."
                    : (bgWarn
                        ? $"Background desktop apps ({hogStr}) are holding {vramSnap.TotalBackgroundVramMb} MB of VRAM."
                        : "Zero GTT PCIe spillover detected."),
                CanAutoFix = false,
            });
        }

        // 7. Handheld-specific checks (ROG Ally / Ally X / Steam Deck / Legion Go)
        if (_handheld != null && _handheld.IsHandheld)
        {
            var hh = _handheld.Poll();
            bool tdpOk = hh.SupportsTdpControl;
            items.Add(new LinuxHealthItem
            {
                Id = "handheld-kernel",
                Title = $"Handheld APU Engine ({hh.DeviceName})",
                Status = tdpOk ? "optimal" : "warn",
                CurrentValue = tdpOk
                    ? $"{hh.Backend} ({hh.SplMinW}–{hh.SplMaxW}W) • {(hh.SupportsHardwareFanCurve ? "8-Pt EC Fans" : "BIOS Fans")}"
                    : "TDP interface unavailable",
                RecommendedValue = "ASUS Armoury / Kernel TDP + EC Fan Curves",
                Impact = "Enables zero-overhead hardware TDP tuning & 0% CPU embedded-controller fan curves.",
                CanAutoFix = false,
            });

            if (hh.SupportsChargeLimit)
            {
                bool careOk = hh.ChargeLimitPct <= 90;
                if (!careOk) score -= 5;
                items.Add(new LinuxHealthItem
                {
                    Id = "battery-care",
                    Title = "Handheld Battery Care (Charge Threshold)",
                    Status = careOk ? "optimal" : "warn",
                    CurrentValue = $"{hh.ChargeLimitPct}% max • Health {hh.BatteryHealthPct:F1}% ({hh.EnergyFullWh:F1}/{hh.EnergyDesignWh:F1} Wh)",
                    RecommendedValue = "80–85% limit (prolongs lithium lifespan)",
                    Impact = "Capping max charge below 90% drastically slows battery wear when gaming plugged in.",
                    CanAutoFix = !careOk,
                });
            }

            string deckyPluginDir = Path.Combine(LinuxEnvironment.GetUserHome(), "homebrew", "plugins", "Electron");
            bool deckyInstalled = Directory.Exists(deckyPluginDir);
            items.Add(new LinuxHealthItem
            {
                Id = "decky-integration",
                Title = "Decky Loader Gaming Mode Plugin (Electron.Decky)",
                Status = deckyInstalled ? "optimal" : "warn",
                CurrentValue = deckyInstalled ? "Installed in ~/homebrew/plugins/Electron" : "Not deployed yet",
                RecommendedValue = "Installed for Quick Access Menu (...) control",
                Impact = "Gives instant in-game AutoTDP, 8-point EC fans, per-game profiles & FPS/W A/B diff inside Steam Gaming Mode.",
                CanAutoFix = false,
            });

            bool hasConflictDaemon = hh.DetectedPowerDaemons.Any(d => d.Contains("PowerStation", StringComparison.OrdinalIgnoreCase) || d.Contains("HHD", StringComparison.OrdinalIgnoreCase));
            items.Add(new LinuxHealthItem
            {
                Id = "tdp-daemon-coordination",
                Title = "Handheld TDP Daemon Coordination",
                Status = hh.TdpConflictDetected ? "warn" : "optimal",
                CurrentValue = hasConflictDaemon
                    ? $"{string.Join(", ", hh.DetectedPowerDaemons)} • Guard {( _handheld.Settings.TdpGuard ? "ON" : "Warn-Only" )}"
                    : "No competing TDP daemons detected",
                RecommendedValue = "Disable Steam Per-Game TDP Slider or enable TDP Guard",
                Impact = "Prevents Bazzite's PowerStation / Steam Performance slider from silently overwriting Electron's TDP or AutoTDP target.",
                CanAutoFix = false,
            });
        }

        static string Rollup(IEnumerable<LinuxHealthItem> grp)
        {
            var l = grp.ToList();
            if (l.Any(i => i.Status == "action")) return "action";
            if (l.Any(i => i.Status == "warn")) return "warn";
            return "optimal";
        }

        var hwGrp = items.Where(i => i.Id is "thermal-health" or "ram-pressure" or "amd-overdrive" or "vram-guard" or "handheld-kernel" or "battery-care");
        var storGrp = items.Where(i => i.Id == "storage-health");
        var stabGrp = items.Where(i => i.Id == "stability-14d");
        var osGrp = items.Where(i => i.Id is "max-map-count" or "cpu-governor" or "gamemode" or "mangohud" or "shader-cache-10gb" or "decky-integration" or "tdp-daemon-coordination");

        string hwVal = liveGpu.TempC > 0
            ? (liveGpu.HotspotTempC > liveGpu.TempC ? $"{liveGpu.TempC}°C · Δ{liveGpu.HotspotTempC - liveGpu.TempC:F0}°C" : $"{liveGpu.TempC}°C GPU")
            : "Sensors N/A";
        int osFixCnt = osGrp.Count(i => i.Status is "action" or "warn");

        var pillars = new List<LinuxHealthPillarSummary>
        {
            new() { Name = "Hardware", Status = Rollup(hwGrp), Value = hwVal, Subtext = liveGpu.RamTotalGb > 1 ? $"{liveGpu.RamTotalGb:F0} GB RAM · {_gpu.Vendor}" : _gpu.Vendor },
            new() { Name = "Storage", Status = Rollup(storGrp), Value = $"{freePct:F0}% Free", Subtext = $"{worstMount} ({freeGb:F0} GB){tempPart}" },
            new() { Name = "Stability (14d)", Status = Rollup(stabGrp), Value = !logAvail ? "Log N/A" : ((hwErrs + gpuResets) == 0 ? "0 Crashes" : $"{hwErrs + gpuResets} Event(s)"), Subtext = !logAvail ? "journalctl unreadable" : $"{hwErrs} MCE · {gpuResets} GPU Reset" },
            new() { Name = "Gaming OS", Status = Rollup(osGrp), Value = osFixCnt == 0 ? "All Tuned" : $"{osFixCnt} To Fix", Subtext = "Kernel & Proton Stack" },
        };

        return new LinuxHealthReport
        {
            Score = Math.Clamp(score, 0, 100),
            Pillars = pillars,
            Items = items,
        };
    }

    public static string FormatPlainTextReport(LinuxHealthReport report, LinuxHardwareSpecs? specs = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"=== Electron Linux PC Health Snapshot ({DateTime.Now:yyyy-MM-dd HH:mm}) ===");
        sb.AppendLine($"Overall Score: {report.Score}/100");
        if (specs != null)
            sb.AppendLine($"System: {specs.CpuModel} · {specs.RamTotalGb:F0} GB RAM · {specs.OsDistro} ({specs.KernelVersion})");
        foreach (var p in report.Pillars)
            sb.AppendLine($"  [{p.Status.ToUpperInvariant(),-7}] {p.Name,-15}: {p.Value} ({p.Subtext})");
        sb.AppendLine();
        foreach (var it in report.Items)
            sb.AppendLine($"  [{it.Status.ToUpperInvariant(),-7}] {it.Title}: {it.CurrentValue}");
        return sb.ToString().TrimEnd();
    }

    private (bool Available, int HwErrors, int GpuResets) ReadLinuxStability14d()
    {
        if (!OperatingSystem.IsLinux()) return (false, 0, 0);
        if ((DateTime.UtcNow - _lastJournalCheckUtc).TotalMinutes < (_cachedJournalAvailable ? 5.0 : 0.5))
            return (_cachedJournalAvailable, _cachedKernelHwErrors, _cachedGpuResets);
        _lastJournalCheckUtc = DateTime.UtcNow;
        int mce = 0, resets = 0;
        bool avail = false;
        try
        {
            var psi = new ProcessStartInfo("journalctl")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("-k");
            psi.ArgumentList.Add("--since=14 days ago");
            psi.ArgumentList.Add("-p");
            psi.ArgumentList.Add("err");
            psi.ArgumentList.Add("--no-pager");
            psi.ArgumentList.Add("-n");
            psi.ArgumentList.Add("200");

            using var p = Process.Start(psi);
            if (p != null)
            {
                var outTask = p.StandardOutput.ReadToEndAsync();
                var errTask = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(1500))
                {
                    try { p.Kill(entireProcessTree: true); } catch { }
                }
                else if (p.ExitCode == 0 && outTask.Wait(500))
                {
                    _ = errTask.Wait(200);
                    avail = true;
                    string lastResetStamp = "";
                    foreach (var line in outTask.Result.Split('\n'))
                    {
                        if (line.Contains("mce:", StringComparison.OrdinalIgnoreCase) || line.Contains("Hardware Error", StringComparison.OrdinalIgnoreCase)) mce++;
                        bool isGpuReset =
                            line.Contains("GPU reset begin", StringComparison.OrdinalIgnoreCase) ||
                            (line.Contains("GPU reset", StringComparison.OrdinalIgnoreCase) && !line.Contains("GPU reset succeeded", StringComparison.OrdinalIgnoreCase)) ||
                            line.Contains("NVRM: Xid", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("GPU HANG", StringComparison.OrdinalIgnoreCase) ||
                            (line.Contains("amdgpu", StringComparison.OrdinalIgnoreCase) && line.Contains("timeout", StringComparison.OrdinalIgnoreCase));
                        if (isGpuReset)
                        {
                            // Deduplicate multi-line reset bursts sharing the same second-level syslog timestamp prefix
                            string stamp = line.Length >= 15 ? line[..15] : line;
                            if (!stamp.Equals(lastResetStamp, StringComparison.Ordinal))
                            {
                                resets++;
                                lastResetStamp = stamp;
                            }
                        }
                    }
                }
            }
        }
        catch { }
        _cachedJournalAvailable = avail;
        _cachedKernelHwErrors = mce;
        _cachedGpuResets = resets;
        return (avail, mce, resets);
    }

    private static (int NvmeTempC, string WorstMount, double LowestFreePct, double LowestFreeGb) ReadLinuxStorageHealth()
    {
        int maxTemp = 0;
        try
        {
            // Strictly non-recursive scan of /sys/class/hwmon (never AllDirectories on /sys due to sysfs symlink cycles!)
            if (OperatingSystem.IsLinux() && Directory.Exists("/sys/class/hwmon"))
            {
                foreach (var hw in Directory.GetDirectories("/sys/class/hwmon"))
                {
                    string namePath = Path.Combine(hw, "name");
                    if (!File.Exists(namePath)) continue;
                    if (!File.ReadAllText(namePath).Trim().StartsWith("nvme", StringComparison.OrdinalIgnoreCase)) continue;
                    string tf = Path.Combine(hw, "temp1_input");
                    if (File.Exists(tf) && int.TryParse(File.ReadAllText(tf).Trim(), out int mc))
                    {
                        int c = mc / 1000;
                        if (c > maxTemp && c < 120) maxTemp = c;
                    }
                }
            }
        }
        catch { }

        double lowPct = 100.0, lowGb = 0;
        string worst = "/";
        try
        {
            var readOnlyOrVirtualMounts = new HashSet<string>(StringComparer.Ordinal);
            if (OperatingSystem.IsLinux() && File.Exists("/proc/mounts"))
            {
                try
                {
                    foreach (string line in File.ReadLines("/proc/mounts"))
                    {
                        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length < 4) continue;
                        string mp = parts[1].Replace("\\040", " ");
                        string fsType = parts[2].ToLowerInvariant();
                        string opts = parts[3];
                        bool isRo = opts.Split(',').Any(o => o == "ro");
                        if (isRo || fsType is "squashfs" or "composefs" or "overlay" or "tmpfs" or "devtmpfs" or "iso9660" or "erofs" or "ramfs")
                            readOnlyOrVirtualMounts.Add(mp);
                    }
                }
                catch { }
            }

            foreach (var d in DriveInfo.GetDrives())
            {
                if (!d.IsReady || d.TotalSize < 10L * 1024 * 1024 * 1024) continue;
                if (d.DriveType != DriveType.Fixed) continue;
                if (ShouldIgnoreLinuxMount(d.Name, d.DriveFormat, readOnlyOrVirtualMounts)) continue;
                double pct = (d.AvailableFreeSpace * 100.0) / d.TotalSize;
                if (pct < lowPct)
                {
                    lowPct = pct;
                    lowGb = d.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                    worst = d.Name;
                }
            }
        }
        catch { }
        return (maxTemp, worst, Math.Round(lowPct, 1), Math.Round(lowGb, 0));
    }

    internal static bool ShouldIgnoreLinuxMount(string mountPath, string? driveFormat, IReadOnlySet<string>? roOrVirtualMounts = null)
    {
        string mp = (mountPath ?? "").Trim();
        if (roOrVirtualMounts != null && roOrVirtualMounts.Contains(mp)) return true;
        string fmt = (driveFormat ?? "").Trim().ToLowerInvariant();
        if (fmt is "squashfs" or "composefs" or "overlay" or "tmpfs" or "iso9660" or "erofs") return true;
        if (mp.StartsWith("/snap/", StringComparison.Ordinal) ||
            mp.StartsWith("/run/", StringComparison.Ordinal) ||
            mp.StartsWith("/sysroot", StringComparison.Ordinal) ||
            mp.Equals("/usr", StringComparison.Ordinal) ||
            mp.StartsWith("/usr/", StringComparison.Ordinal) ||
            mp.StartsWith("/boot", StringComparison.Ordinal))
            return true;
        return false;
    }

    public (bool Ok, string Message) ApplyFix(string id)
    {
        if (!LinuxEnvironment.IsRoot() && LinuxDaemonClient.IsAvailable() &&
            id is ("max-map-count" or "cpu-governor" or "battery-care"))
        {
            return LinuxDaemonClient.Call("health_apply_fix", new { id });
        }

        if (id == "max-map-count")
        {
            return RunRootShell(
                "sysctl -w vm.max_map_count=1048576 && printf 'vm.max_map_count=1048576\\n' > /etc/sysctl.d/99-electron-gaming.conf",
                "Set vm.max_map_count=1048576 persistently in /etc/sysctl.d/99-electron-gaming.conf.");
        }
        if (id == "cpu-governor")
        {
            string drv = ReadTrim("/sys/devices/system/cpu/cpu0/cpufreq/scaling_driver");
            string epp = ReadTrim("/sys/devices/system/cpu/cpu0/cpufreq/energy_performance_preference");
            if (drv.Equals("amd-pstate-epp", StringComparison.OrdinalIgnoreCase) ||
                (drv.Equals("intel_pstate", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(epp)))
            {
                return RunRootShell(
                    "for f in /sys/devices/system/cpu/cpu*/cpufreq/scaling_governor; do [ -w \"$f\" ] && echo powersave > \"$f\" 2>/dev/null || true; done; " +
                    "for f in /sys/devices/system/cpu/cpu*/cpufreq/energy_performance_preference; do [ -w \"$f\" ] && echo balance_performance > \"$f\" 2>/dev/null || true; done",
                    $"Switched {drv} EPP on all threads to 'balance_performance'.");
            }
            return RunRootShell(
                "for f in /sys/devices/system/cpu/cpu*/cpufreq/scaling_governor; do [ -w \"$f\" ] && echo performance > \"$f\" 2>/dev/null || true; done",
                "Switched all CPU cores to the 'performance' governor.");
        }
        if (id == "shader-cache-10gb")
        {
            return _vramGuard.EnableLargeShaderCache();
        }
        if (id == "battery-care")
        {
            if (_handheld != null && LinuxEnvironment.IsRoot())
                return _handheld.SetChargeLimit(80);
            return RunRootShell(
                "applied=0; for f in /sys/class/power_supply/BAT*/charge_control_end_threshold; do if [ -e \"$f\" ]; then echo 80 > \"$f\" && applied=1; fi; done; [ \"$applied\" -eq 1 ]",
                "Enabled 80% Battery Care charge threshold.");
        }
        if (id == "shader-cache")
        {
            try
            {
                string sc = Path.Combine(LinuxEnvironment.GetUserHome(), ".local", "share", "Steam", "steamapps", "shadercache");
                if (Directory.Exists(sc))
                {
                    foreach (string d in Directory.GetDirectories(sc))
                        try { Directory.Delete(d, true); } catch { }
                }
                return (true, "Cleaned Steam shader cache — Steam will rebuild fresh caches on next launch.");
            }
            catch (Exception ex) { return (false, ex.Message); }
        }
        return (false, "Manual action required for this item.");
    }

    private static (bool Ok, string Message) RunRootShell(string shCmd, string successMsg)
    {
        try
        {
            ProcessStartInfo psi;
            if (LinuxEnvironment.IsRoot())
            {
                psi = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(shCmd);
            }
            else
            {
                psi = new ProcessStartInfo("pkexec") { UseShellExecute = false };
                psi.ArgumentList.Add("/bin/sh");
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(shCmd);
            }
            using var p = Process.Start(psi);
            if (p == null)
                return (false, "Could not launch elevated helper.");
            if (!p.WaitForExit(60000))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return (false, "Timed out waiting for elevation authorization.");
            }
            return p.ExitCode == 0
                ? (true, successMsg)
                : (false, "Action cancelled or elevated permissions required.");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    private static double MeasureSteamShaderCacheMb()
    {
        try
        {
            string sc = Path.Combine(LinuxEnvironment.GetUserHome(), ".local", "share", "Steam", "steamapps", "shadercache");
            if (!Directory.Exists(sc)) return 0;
            long bytes = Directory.EnumerateFiles(sc, "*", SearchOption.AllDirectories)
                .Take(8000)
                .Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } });
            return bytes / (1024.0 * 1024.0);
        }
        catch { return 0; }
    }

    private static long ReadLong(string path) =>
        File.Exists(path) && long.TryParse(File.ReadAllText(path).Trim(), out long v) ? v : 0;

    private static string ReadTrim(string path) =>
        File.Exists(path) ? File.ReadAllText(path).Trim() : "";
}
