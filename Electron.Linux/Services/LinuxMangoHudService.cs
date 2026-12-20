using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using ElectronLinux.Models;

namespace ElectronLinux.Services;

/// <summary>
/// Native MangoHud integration for Linux (Wayland, X11, Gamescope / SteamOS).
/// Writes clean ~/.config/MangoHud/MangoHud.conf presets with automatic .electron-backup restore.
/// </summary>
public sealed class LinuxMangoHudService
{
    public string ConfigPath { get; }
    public string BackupPath => ConfigPath + ".electron-backup";
    public bool IsInstalled { get; private set; }
    public bool IsGameModeInstalled { get; private set; }
    public string StatusSummary { get; private set; } = "Checking MangoHud...";

    public LinuxMangoHudService(string? configPathOverride = null)
    {
        string home = LinuxEnvironment.GetUserHome();
        ConfigPath = configPathOverride ?? Path.Combine(home, ".config", "MangoHud", "MangoHud.conf");
        RefreshStatus();
    }

    public void RefreshStatus()
    {
        IsInstalled = CommandExists("mangohud");
        IsGameModeInstalled = CommandExists("gamemoderun");
        StatusSummary = IsInstalled
            ? $"MangoHud detected • Config: {ConfigPath}"
            : "MangoHud not installed — install via your distro (sudo apt/pacman/dnf install mangohud).";
    }

    public string GetRecommendedLaunchOption() =>
        IsGameModeInstalled ? "gamemoderun mangohud %command%" : "mangohud %command%";

    public bool HasBackup => File.Exists(BackupPath);

    public (bool Ok, string Message) ApplyConfig(MangoHudSettings cfg)
    {
        try
        {
            string? dir = Path.GetDirectoryName(ConfigPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            if (File.Exists(ConfigPath) && !File.Exists(BackupPath))
                File.Copy(ConfigPath, BackupPath, overwrite: false);

            double alpha = Math.Clamp(cfg.OpacityPct / 100.0, 0.2, 1.0);
            var sb = new StringBuilder();
            sb.AppendLine("# Managed by Electron (Linux) — 1-click backup saved as MangoHud.conf.electron-backup");
            sb.AppendLine($"position={cfg.Position}");
            sb.AppendLine($"background_alpha={alpha.ToString("0.00", CultureInfo.InvariantCulture)}");
            sb.AppendLine("round_corners=8");
            sb.AppendLine("font_size=20");
            sb.AppendLine($"toggle_hud={cfg.ToggleKey}");
            sb.AppendLine("fps");
            sb.AppendLine("fps_metrics=avg,0.01,0.001");
            sb.AppendLine("frametime=1");
            sb.AppendLine("gpu_stats");
            sb.AppendLine("gpu_temp");
            sb.AppendLine("gpu_power");
            sb.AppendLine("vram");
            sb.AppendLine("cpu_stats");
            sb.AppendLine("cpu_temp");
            if (cfg.ShowBattery)
            {
                sb.AppendLine("battery");
                sb.AppendLine("battery_watt");
                sb.AppendLine("battery_time");
            }
            if (cfg.ShowFans)
                sb.AppendLine("fan");

            if (!cfg.ExpandedCard)
            {
                sb.AppendLine("horizontal");
                sb.AppendLine("hud_no_margin");
                sb.AppendLine("hud_compact");
                sb.AppendLine("no_display=0");
            }
            else
            {
                sb.AppendLine("present_mode");
                if (cfg.ShowFrameGraph)
                    sb.AppendLine("frame_timing=1");
            }

            string tmp = ConfigPath + ".tmp";
            File.WriteAllText(tmp, sb.ToString());
            File.Move(tmp, ConfigPath, overwrite: true);
            RefreshStatus();
            return (true, $"Saved MangoHud config ({(cfg.ExpandedCard ? "Expanded Card" : "Subtle 1-Line Bar")}, {cfg.Position}, {cfg.ToggleKey}).");
        }
        catch (Exception ex)
        {
            return (false, $"Could not write MangoHud.conf: {ex.Message}");
        }
    }

    public (bool Ok, string Message) RestoreBackup()
    {
        try
        {
            if (!File.Exists(BackupPath))
                return (false, "No MangoHud backup found.");
            string tmp = ConfigPath + ".tmp";
            File.Copy(BackupPath, tmp, overwrite: true);
            File.Move(tmp, ConfigPath, overwrite: true);
            return (true, "Restored your original MangoHud.conf backup.");
        }
        catch (Exception ex)
        {
            return (false, $"Restore failed: {ex.Message}");
        }
    }

    public static bool CommandExists(string cmd)
    {
        if (LinuxEnvironment.CommandInPath(cmd)) return true;
        // Also detect Flatpak MangoHud Vulkan layer on SteamOS / Bazzite!
        if (cmd.Equals("mangohud", StringComparison.OrdinalIgnoreCase))
        {
            if (Directory.Exists("/var/lib/flatpak/runtime/org.freedesktop.Platform.VulkanLayer.MangoHud")) return true;
            string userFp = Path.Combine(LinuxEnvironment.GetUserHome(), ".local", "share", "flatpak", "runtime", "org.freedesktop.Platform.VulkanLayer.MangoHud");
            if (Directory.Exists(userFp)) return true;
        }
        return false;
    }
}
