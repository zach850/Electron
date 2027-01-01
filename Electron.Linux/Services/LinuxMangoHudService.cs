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

    private readonly bool _hasExplicitOverride;

    public LinuxMangoHudService(string? configPathOverride = null)
    {
        _hasExplicitOverride = !string.IsNullOrWhiteSpace(configPathOverride);
        if (_hasExplicitOverride)
        {
            ConfigPath = configPathOverride!;
        }
        else
        {
            string home = LinuxEnvironment.GetUserHome();
            string? xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            string cfgBase = !string.IsNullOrWhiteSpace(xdg) &&
                             xdg.StartsWith(home, StringComparison.Ordinal) &&
                             Directory.Exists(xdg)
                ? xdg
                : Path.Combine(home, ".config");
            ConfigPath = Path.Combine(cfgBase, "MangoHud", "MangoHud.conf");
        }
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

    public string GetRecommendedLaunchOption()
    {
        bool nativeMango = LinuxEnvironment.CommandInPath("mangohud");
        string mangoPart = nativeMango ? "mangohud" : (IsInstalled ? "MANGOHUD=1" : "mangohud");
        return IsGameModeInstalled ? $"gamemoderun {mangoPart} %command%" : $"{mangoPart} %command%";
    }

    public bool HasBackup => File.Exists(BackupPath);

    public (bool Ok, string Message) ApplyConfig(MangoHudSettings cfg)
    {
        try
        {
            string? dir = Path.GetDirectoryName(ConfigPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            if (File.Exists(ConfigPath) && !File.Exists(BackupPath))
                File.Copy(ConfigPath, BackupPath, overwrite: false);

            double alpha = Math.Clamp(cfg.OpacityPct / 100.0, 0.0, 1.0);
            int fontSize = (cfg.HudFontScale ?? "md").Trim().ToLowerInvariant() switch
            {
                "sm" => 16,
                "lg" => 24,
                _ => 20,
            };
            string layout = cfg.ResolvedLayout;

            var sb = new StringBuilder();
            sb.AppendLine("# Managed by Electron (Linux) — 1-click backup saved as MangoHud.conf.electron-backup");
            sb.AppendLine($"position={cfg.Position}");
            sb.AppendLine($"background_alpha={alpha.ToString("0.00", CultureInfo.InvariantCulture)}");
            sb.AppendLine("round_corners=8");
            sb.AppendLine($"font_size={fontSize}");
            sb.AppendLine($"toggle_hud={cfg.ToggleKey}");
            sb.AppendLine("fps");
            sb.AppendLine("fps_metrics=avg,0.01,0.001");
            sb.AppendLine("frametime=1");
            if (cfg.ShowGpu)
            {
                sb.AppendLine("gpu_stats");
                sb.AppendLine("gpu_temp");
            }
            if (cfg.ShowPower)
                sb.AppendLine("gpu_power");
            if (cfg.ShowVram)
                sb.AppendLine("vram");
            if (cfg.ShowCpu)
            {
                sb.AppendLine("cpu_stats");
                sb.AppendLine("cpu_temp");
            }
            if (cfg.ShowBattery)
            {
                sb.AppendLine("battery");
                sb.AppendLine("battery_watt");
                sb.AppendLine("battery_time");
            }
            if (cfg.ShowFans)
                sb.AppendLine("fan");

            if (layout == "bar")
            {
                sb.AppendLine("horizontal");
                sb.AppendLine("hud_no_margin");
                sb.AppendLine("hud_compact");
                sb.AppendLine("no_display=0");
                sb.AppendLine(cfg.ShowFrameGraph ? "frame_timing=1" : "frame_timing=0");
            }
            else if (layout == "stack")
            {
                sb.AppendLine("hud_no_margin");
                sb.AppendLine("hud_compact");
                sb.AppendLine("no_display=0");
                sb.AppendLine(cfg.ShowFrameGraph ? "frame_timing=1" : "frame_timing=0");
            }
            else
            {
                sb.AppendLine("present_mode");
                sb.AppendLine(cfg.ShowFrameGraph ? "frame_timing=1" : "frame_timing=0");
            }

            string content = sb.ToString();
            string tmp = ConfigPath + $".{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tmp, content);
            File.Move(tmp, ConfigPath, overwrite: true);

            // Mirror to Flatpak Steam's sandboxed MangoHud config if Flatpak Steam is installed
            if (!_hasExplicitOverride)
            {
                try
                {
                    string fpSteamRoot = Path.Combine(LinuxEnvironment.GetUserHome(), ".var", "app", "com.valvesoftware.Steam");
                    if (Directory.Exists(fpSteamRoot))
                    {
                        string fpConf = Path.Combine(fpSteamRoot, "config", "MangoHud", "MangoHud.conf");
                        string? fpDir = Path.GetDirectoryName(fpConf);
                        if (!string.IsNullOrEmpty(fpDir)) Directory.CreateDirectory(fpDir);
                        string fpTmp = fpConf + $".{Guid.NewGuid():N}.tmp";
                        File.WriteAllText(fpTmp, content);
                        File.Move(fpTmp, fpConf, overwrite: true);
                    }
                }
                catch { }
            }

            RefreshStatus();
            string layoutLabel = layout switch { "card" => "Expanded Card", "stack" => "Compact Stack", _ => "Subtle 1-Line Bar" };
            return (true, $"Saved MangoHud config ({layoutLabel}, {cfg.Position}, {cfg.ToggleKey}).");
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
