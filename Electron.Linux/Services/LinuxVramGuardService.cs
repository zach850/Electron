using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace ElectronLinux.Services;

public sealed record LinuxVramHog(string Name, int VramMb, int GttMb);

public sealed class LinuxVramGuardSnapshot
{
    public bool Sampled { get; init; }
    public int TotalBackgroundVramMb { get; init; }
    public List<LinuxVramHog> TopBackgroundHogs { get; init; } = new();
    public string ActiveGameName { get; init; } = "";
    public int ActiveGameVramMb { get; init; }
    public int ActiveGameGttSpilloverMb { get; init; }
    public bool LargeShaderCacheEnabled { get; init; }
}

/// <summary>
/// Linux parity for Electron's VRAM Guard &amp; Shader Cache engine:
/// - Reads kernel /proc/&lt;pid&gt;/fdinfo/* drm-memory-vram &amp; drm-memory-gtt (PCIe/GTT spillover)
/// - Manages non-root ~/.config/environment.d/ drop-in for 10 GB Mesa/NVIDIA shader disk cache
/// </summary>
public sealed class LinuxVramGuardService
{
    private static readonly HashSet<string> DesktopBgComms = new(StringComparer.OrdinalIgnoreCase)
    {
        "brave", "chrome", "chromium", "chromium-browse", "firefox", "firefox-bin", "firefox-esr",
        "msedge", "opera", "vivaldi-bin", "zen-bin",
        "Discord", "discord", "WebCord", "vesktop", "spotify", "slack", "code", "cursor",
        "steamwebhelper", "obsidian", "electron",
    };

    private static readonly HashSet<string> SystemCompositorComms = new(StringComparer.OrdinalIgnoreCase)
    {
        "kwin_wayland", "kwin_x11", "gnome-shell", "Xwayland", "Xorg", "Hyprland", "sway",
        "plasmashell", "mutter", "gamescope", "weston", "niri", "cosmic-comp", "wayfire",
        "river", "labwc", "cinnamon", "xfwm4", "picom", "compton",
    };

    private static readonly Regex FdMemRx = new(
        @"^drm-(?:memory|resident)-(vram\d*|local\d*|gtt|system):\s*(\d+)\s*(KiB|MiB|GiB|B)?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Multiline);

    private static readonly Regex FdClientIdRx = new(
        @"^drm-client-id:\s*(\S+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Multiline);

    private static readonly Regex FdPdevRx = new(
        @"^drm-pdev:\s*(\S+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Multiline);

    private readonly string _envDir;
    private readonly string _procRoot;

    public string ShaderCacheConfPath => Path.Combine(_envDir, "90-electron-shader-cache.conf");

    public LinuxVramGuardService(string? envDirOverride = null, string? drmRootOverride = null, string? procRootOverride = null)
    {
        _ = drmRootOverride;
        _envDir = !string.IsNullOrWhiteSpace(envDirOverride)
            ? envDirOverride
            : Path.Combine(LinuxEnvironment.GetUserHome(), ".config", "environment.d");
        _procRoot = !string.IsNullOrWhiteSpace(procRootOverride) ? procRootOverride : "/proc";
    }

    public static (long VramBytes, long GttBytes) ParseFdinfoBytes(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return (0, 0);
        long vram = 0, gtt = 0;
        foreach (Match m in FdMemRx.Matches(content))
        {
            if (!long.TryParse(m.Groups[2].Value, out long raw)) continue;
            string unit = m.Groups[3].Value.ToLowerInvariant();
            long bytes = unit switch
            {
                "kib" => raw * 1024L,
                "mib" => raw * 1024L * 1024L,
                "gib" => raw * 1024L * 1024L * 1024L,
                _ => raw,
            };
            string region = m.Groups[1].Value.ToLowerInvariant();
            if (region.StartsWith("vram", StringComparison.Ordinal) || region.StartsWith("local", StringComparison.Ordinal))
                vram = Math.Max(vram, bytes);
            else
                gtt = Math.Max(gtt, bytes);
        }
        return (vram, gtt);
    }

    public bool IsLargeShaderCacheEnabled()
    {
        if (!File.Exists(ShaderCacheConfPath)) return false;
        try
        {
            string txt = File.ReadAllText(ShaderCacheConfPath);
            return txt.Contains("MESA_SHADER_CACHE_MAX_SIZE=10G", StringComparison.OrdinalIgnoreCase) &&
                   txt.Contains("__GL_SHADER_DISK_CACHE_SIZE=", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public (bool Ok, string Message) EnableLargeShaderCache()
    {
        try
        {
            Directory.CreateDirectory(_envDir);
            string body =
                "# Managed by Electron (Linux) — 10 GB GPU Shader Disk Cache (cuts UE5/DX12/Vulkan shader stutters)\n" +
                "MESA_SHADER_CACHE_MAX_SIZE=10G\n" +
                "__GL_SHADER_DISK_CACHE_SIZE=10737418240\n" +
                "__GL_SHADER_DISK_CACHE_SKIP_CLEANUP=1\n";
            File.WriteAllText(ShaderCacheConfPath, body);
            return (true, $"Enabled 10 GB Mesa & NVIDIA Shader Disk Cache in {ShaderCacheConfPath} (applies on next login/session).");
        }
        catch (Exception ex)
        {
            return (false, $"Could not write shader cache config: {ex.Message}");
        }
    }

    public LinuxVramGuardSnapshot Sample()
    {
        var bgByComm = new Dictionary<string, (int VramMb, int GttMb)>(StringComparer.OrdinalIgnoreCase);
        var seenClients = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string selfPid = Environment.ProcessId.ToString();
        bool observedDrmFd = false;
        int bgTotal = 0;
        string gameName = "";
        int gameVram = 0, gameGtt = 0;

        if (Directory.Exists(_procRoot))
        {
            try
            {
                foreach (var pidDir in Directory.EnumerateDirectories(_procRoot))
                {
                    string pidName = Path.GetFileName(pidDir);
                    if (pidName.Length == 0 || !char.IsDigit(pidName[0]) || pidName == selfPid) continue;
                    string fdDir = Path.Combine(pidDir, "fdinfo");
                    if (!Directory.Exists(fdDir)) continue;

                    long maxVram = 0, maxGtt = 0;
                    try
                    {
                        foreach (var fd in Directory.EnumerateFiles(fdDir))
                        {
                            string txt;
                            try { txt = File.ReadAllText(fd); } catch { continue; }
                            if (!txt.Contains("drm-memory-", StringComparison.OrdinalIgnoreCase) &&
                                !txt.Contains("drm-resident-", StringComparison.OrdinalIgnoreCase)) continue;
                            observedDrmFd = true;

                            var cm = FdClientIdRx.Match(txt);
                            if (cm.Success)
                            {
                                var pm = FdPdevRx.Match(txt);
                                string clientKey = $"{(pm.Success ? pm.Groups[1].Value : "")}:{cm.Groups[1].Value}";
                                if (!seenClients.Add(clientKey)) continue;
                            }

                            var (v, g) = ParseFdinfoBytes(txt);
                            if (v > maxVram) maxVram = v;
                            if (g > maxGtt) maxGtt = g;
                        }
                    }
                    catch { continue; }

                    int vMb = (int)Math.Round(maxVram / (1024.0 * 1024.0));
                    int gMb = (int)Math.Round(maxGtt / (1024.0 * 1024.0));
                    if (vMb < 12 && gMb < 64) continue;

                    string commPath = Path.Combine(pidDir, "comm");
                    string comm;
                    try { comm = File.Exists(commPath) ? File.ReadAllText(commPath).Trim() : $"pid-{pidName}"; }
                    catch { continue; }

                    if (SystemCompositorComms.Contains(comm)) continue;

                    if (DesktopBgComms.Contains(comm))
                    {
                        bgTotal += vMb;
                        bgByComm.TryGetValue(comm, out var cur);
                        bgByComm[comm] = (cur.VramMb + vMb, cur.GttMb + gMb);
                    }
                    else if (vMb > gameVram)
                    {
                        gameVram = vMb;
                        gameGtt = gMb;
                        gameName = comm;
                    }
                }
            }
            catch { }
        }

        var topHogs = bgByComm
            .Where(kv => kv.Value.VramMb >= 25)
            .OrderByDescending(kv => kv.Value.VramMb)
            .Take(3)
            .Select(kv => new LinuxVramHog(kv.Key, kv.Value.VramMb, kv.Value.GttMb))
            .ToList();

        return new LinuxVramGuardSnapshot
        {
            Sampled = observedDrmFd,
            TotalBackgroundVramMb = bgTotal,
            TopBackgroundHogs = topHogs,
            ActiveGameName = gameName,
            ActiveGameVramMb = gameVram,
            ActiveGameGttSpilloverMb = gameGtt,
            LargeShaderCacheEnabled = IsLargeShaderCacheEnabled(),
        };
    }
}
