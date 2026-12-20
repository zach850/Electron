using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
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

    public LinuxHealthAuditService(LinuxGpuService gpu, LinuxHandheldService? handheld = null)
    {
        _gpu = gpu;
        _handheld = handheld;
    }

    public LinuxHealthReport RunAudit()
    {
        var items = new List<LinuxHealthItem>();
        int score = 100;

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

        // 2. CPU Frequency Governor / AMD P-State EPP
        string drv = ReadTrim("/sys/devices/system/cpu/cpu0/cpufreq/scaling_driver");
        string gov = ReadTrim("/sys/devices/system/cpu/cpu0/cpufreq/scaling_governor");
        string epp = ReadTrim("/sys/devices/system/cpu/cpu0/cpufreq/energy_performance_preference");
        bool isAmdEpp = drv.Equals("amd-pstate-epp", StringComparison.OrdinalIgnoreCase);
        bool govOk = isAmdEpp
            ? (string.IsNullOrEmpty(epp) || epp is "performance" or "balance_performance" or "balance_power" or "default")
            : (string.IsNullOrEmpty(gov) || gov is "performance" or "schedutil" or "ondemand");
        if (!govOk) score -= 15;
        items.Add(new LinuxHealthItem
        {
            Id = "cpu-governor",
            Title = isAmdEpp ? "AMD P-State EPP (CPU Energy Preference)" : "CPU Frequency Governor",
            Status = govOk ? "optimal" : "warn",
            CurrentValue = isAmdEpp ? $"{drv} • {epp}" : (string.IsNullOrEmpty(gov) ? "Kernel Default" : gov),
            RecommendedValue = isAmdEpp ? "balance_performance / performance" : "performance / schedutil",
            Impact = isAmdEpp
                ? "Under amd-pstate-epp, powersave governor is normal — EPP controls boost responsiveness vs handheld battery life."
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

        // 5. AMD Overdrive ppfeaturemask (only shown on AMD GPUs!)
        if (_gpu.Vendor == "AMD")
        {
            bool odOk = _gpu.IsAmdOverdriveEnabled;
            if (!odOk) score -= 10;
            items.Add(new LinuxHealthItem
            {
                Id = "amd-overdrive",
                Title = "AMD Kernel OverDrive (amdgpu.ppfeaturemask)",
                Status = odOk ? "optimal" : "warn",
                CurrentValue = odOk ? "Enabled (pp_od_clk_voltage ready)" : "Locked by kernel default",
                RecommendedValue = "amdgpu.ppfeaturemask=0xffffffff",
                Impact = "Add amdgpu.ppfeaturemask=0xffffffff to your bootloader kernel parameters to unlock AMD voltage & clock curve tuning.",
                CanAutoFix = false,
            });
        }

        // 6. Steam Shader Cache Size
        double cacheMb = MeasureSteamShaderCacheMb();
        bool cacheBig = cacheMb > 4096;
        if (cacheBig) score -= 5;
        items.Add(new LinuxHealthItem
        {
            Id = "shader-cache",
            Title = "Steam Fossilize Shader Cache",
            Status = cacheBig ? "warn" : "optimal",
            CurrentValue = $"{cacheMb:F0} MB",
            RecommendedValue = "< 4,096 MB",
            Impact = "Stale shader caches from uninstalled games or old Mesa/NVIDIA drivers can waste gigabytes of disk space.",
            CanAutoFix = cacheBig,
        });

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

        return new LinuxHealthReport
        {
            Score = Math.Clamp(score, 0, 100),
            Items = items,
        };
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
            if (drv.Equals("amd-pstate-epp", StringComparison.OrdinalIgnoreCase))
            {
                return RunRootShell(
                    "for f in /sys/devices/system/cpu/cpu*/cpufreq/energy_performance_preference; do echo balance_performance > \"$f\"; done",
                    "Switched AMD P-State EPP on all threads to 'balance_performance'.");
            }
            return RunRootShell(
                "for f in /sys/devices/system/cpu/cpu*/cpufreq/scaling_governor; do echo performance > \"$f\"; done",
                "Switched all CPU cores to the 'performance' governor.");
        }
        if (id == "battery-care")
        {
            if (_handheld != null && LinuxEnvironment.IsRoot())
                return _handheld.SetChargeLimit(80);
            return RunRootShell(
                "echo 80 > /sys/class/power_supply/BAT0/charge_control_end_threshold",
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
            p?.WaitForExit(15000);
            return p != null && p.ExitCode == 0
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
