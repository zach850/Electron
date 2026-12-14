using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using ElectronLinux.Models;

namespace ElectronLinux.Services;

/// <summary>
/// Proven Linux gaming system health audit — zero snake oil, only verified kernel/gaming bottlenecks:
/// vm.max_map_count, CPU frequency governor, Feral GameMode, MangoHud, AMD overdrive flag, and Steam shader cache.
/// </summary>
public sealed class LinuxHealthAuditService
{
    private readonly LinuxGpuService _gpu;

    public LinuxHealthAuditService(LinuxGpuService gpu)
    {
        _gpu = gpu;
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

        // 2. CPU Frequency Governor
        string gov = ReadTrim("/sys/devices/system/cpu/cpu0/cpufreq/scaling_governor");
        bool govOk = string.IsNullOrEmpty(gov) || gov is "performance" or "schedutil" or "ondemand";
        if (!govOk) score -= 15;
        items.Add(new LinuxHealthItem
        {
            Id = "cpu-governor",
            Title = "CPU Frequency Governor",
            Status = govOk ? "optimal" : "warn",
            CurrentValue = string.IsNullOrEmpty(gov) ? "Kernel Default" : gov,
            RecommendedValue = "performance / schedutil",
            Impact = "Avoids powersave clock down-stepping that causes 1% low frametime stutters in CPU-bound games.",
            CanAutoFix = !govOk,
        });

        // 3. Feral GameMode
        bool hasGameMode = LinuxMangoHudService.CommandExists("gamemoderun");
        if (!hasGameMode) score -= 10;
        items.Add(new LinuxHealthItem
        {
            Id = "gamemode",
            Title = "Feral GameMode (Auto CPU Boost on Game Launch)",
            Status = hasGameMode ? "optimal" : "warn",
            CurrentValue = hasGameMode ? "Installed" : "Not installed",
            RecommendedValue = "Installed (gamemoderun)",
            Impact = "Automatically switches CPU governor & I/O priority while playing without modifying system defaults permanently.",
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

        return new LinuxHealthReport
        {
            Score = Math.Clamp(score, 0, 100),
            Items = items,
        };
    }

    public (bool Ok, string Message) ApplyFix(string id)
    {
        if (id == "max-map-count")
        {
            return RunRootShell(
                "sysctl -w vm.max_map_count=1048576 && printf 'vm.max_map_count=1048576\\n' > /etc/sysctl.d/99-electron-gaming.conf",
                "Set vm.max_map_count=1048576 persistently in /etc/sysctl.d/99-electron-gaming.conf.");
        }
        if (id == "cpu-governor")
        {
            return RunRootShell(
                "for f in /sys/devices/system/cpu/cpu*/cpufreq/scaling_governor; do echo performance > \"$f\"; done",
                "Switched all CPU cores to the 'performance' governor.");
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
