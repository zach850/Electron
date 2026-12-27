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
    public bool HasDualGpu { get; init; }
    public string IgpuLabel { get; init; } = "";
    public string DgpuLabel { get; init; } = "";
    public int TotalBackgroundVramMb { get; init; }
    public List<LinuxVramHog> TopBackgroundHogs { get; init; } = new();
    public string ActiveGameName { get; init; } = "";
    public int ActiveGameVramMb { get; init; }
    public int ActiveGameGttSpilloverMb { get; init; }
    public bool LargeShaderCacheEnabled { get; init; }
    public bool IgpuOffloadEnabled { get; init; }
}

/// <summary>
/// Linux parity for Electron's VRAM Guard &amp; Shader Cache engine:
/// - Reads kernel /proc/&lt;pid&gt;/fdinfo/* drm-memory-vram &amp; drm-memory-gtt (PCIe/GTT spillover)
/// - Detects dual-GPU DRM topology (/sys/class/drm/card*) for iGPU background offload
/// - Manages non-root ~/.config/environment.d/ drop-ins for 10 GB Mesa/NVIDIA shader disk cache &amp; iGPU offload
/// </summary>
public sealed class LinuxVramGuardService
{
    private static readonly HashSet<string> DesktopBgComms = new(StringComparer.OrdinalIgnoreCase)
    {
        "brave", "chrome", "chromium", "firefox", "msedge", "opera", "vivaldi-bin", "zen-bin",
        "Discord", "discord", "WebCord", "vesktop", "spotify", "slack", "code", "cursor",
        "steamwebhelper", "obsidian", "electron",
    };

    private static readonly Regex FdMemRx = new(
        @"^drm-memory-(vram|gtt):\s*(\d+)\s*(KiB|MiB|GiB|B)?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Multiline);

    private readonly string _envDir;
    private readonly string _drmRoot;
    private readonly string _procRoot;

    public string ShaderCacheConfPath => Path.Combine(_envDir, "90-electron-shader-cache.conf");
    public string IgpuOffloadConfPath => Path.Combine(_envDir, "91-electron-igpu-offload.conf");

    public LinuxVramGuardService(string? envDirOverride = null, string? drmRootOverride = null, string? procRootOverride = null)
    {
        _envDir = !string.IsNullOrWhiteSpace(envDirOverride)
            ? envDirOverride
            : Path.Combine(LinuxEnvironment.GetUserHome(), ".config", "environment.d");
        _drmRoot = !string.IsNullOrWhiteSpace(drmRootOverride) ? drmRootOverride : "/sys/class/drm";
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
            if (m.Groups[1].Value.Equals("vram", StringComparison.OrdinalIgnoreCase))
                vram = Math.Max(vram, bytes);
            else
                gtt = Math.Max(gtt, bytes);
        }
        return (vram, gtt);
    }

    public (bool HasDualGpu, string IgpuLabel, string DgpuLabel) DetectDualGpu()
    {
        if (!Directory.Exists(_drmRoot)) return (false, "", "");
        string igpu = "";
        string dgpu = "";
        try
        {
            foreach (var cardDir in Directory.EnumerateDirectories(_drmRoot, "card*"))
            {
                string cardName = Path.GetFileName(cardDir);
                if (cardName.Contains('-')) continue;
                string devDir = Path.Combine(cardDir, "device");
                string vendPath = Path.Combine(devDir, "vendor");
                if (!File.Exists(vendPath)) continue;
                string vend = File.ReadAllText(vendPath).Trim().ToLowerInvariant();
                long vramBytes = 0;
                string vramPath = Path.Combine(devDir, "mem_info_vram_total");
                if (File.Exists(vramPath))
                    long.TryParse(File.ReadAllText(vramPath).Trim(), out vramBytes);

                bool isNvidia = vend == "0x10de";
                bool isIntel = vend == "0x8086";
                bool isAmd = vend == "0x1002";

                if (isNvidia || (isAmd && vramBytes >= 4L * 1024 * 1024 * 1024))
                {
                    if (string.IsNullOrEmpty(dgpu))
                        dgpu = isNvidia ? $"NVIDIA dGPU ({cardName})" : $"AMD dGPU ({cardName})";
                }
                else if (isIntel || (isAmd && vramBytes > 0 && vramBytes < 4L * 1024 * 1024 * 1024))
                {
                    if (string.IsNullOrEmpty(igpu))
                        igpu = isIntel ? $"Intel iGPU ({cardName})" : $"AMD iGPU ({cardName})";
                }
            }
        }
        catch { }
        return (!string.IsNullOrEmpty(igpu) && !string.IsNullOrEmpty(dgpu), igpu, dgpu);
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

    public bool IsIgpuOffloadEnabled() => File.Exists(IgpuOffloadConfPath);

    public (bool Ok, string Message) EnableIgpuOffload()
    {
        var (hasDual, igpu, _) = DetectDualGpu();
        if (!hasDual)
            return (false, "No integrated GPU detected alongside your discrete GPU.");
        try
        {
            Directory.CreateDirectory(_envDir);
            string body =
                "# Managed by Electron (Linux) — Route desktop session apps to iGPU (Steam/Proton games still pick dGPU)\n" +
                "DRI_PRIME=0\n";
            File.WriteAllText(IgpuOffloadConfPath, body);
            return (true, $"Configured desktop iGPU offload ({igpu}) in {IgpuOffloadConfPath}. Re-login once to reclaim dGPU VRAM.");
        }
        catch (Exception ex)
        {
            return (false, $"Could not write iGPU offload config: {ex.Message}");
        }
    }

    public (bool Ok, string Message) RevertIgpuOffload()
    {
        try
        {
            if (File.Exists(IgpuOffloadConfPath))
                File.Delete(IgpuOffloadConfPath);
            return (true, "Removed Electron Linux iGPU offload config.");
        }
        catch (Exception ex)
        {
            return (false, $"Could not remove iGPU offload config: {ex.Message}");
        }
    }

    public LinuxVramGuardSnapshot Sample()
    {
        var (hasDual, igpu, dgpu) = DetectDualGpu();
        var bgByComm = new Dictionary<string, (int VramMb, int GttMb)>(StringComparer.OrdinalIgnoreCase);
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
                    if (pidName.Length == 0 || !char.IsDigit(pidName[0])) continue;
                    string fdDir = Path.Combine(pidDir, "fdinfo");
                    if (!Directory.Exists(fdDir)) continue;

                    long maxVram = 0, maxGtt = 0;
                    try
                    {
                        foreach (var fd in Directory.EnumerateFiles(fdDir))
                        {
                            string txt;
                            try { txt = File.ReadAllText(fd); } catch { continue; }
                            if (!txt.Contains("drm-memory-", StringComparison.OrdinalIgnoreCase)) continue;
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
                    string comm = File.Exists(commPath) ? File.ReadAllText(commPath).Trim() : $"pid-{pidName}";
                    if (comm.Equals("Electron", StringComparison.OrdinalIgnoreCase)) continue;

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
            Sampled = true,
            HasDualGpu = hasDual,
            IgpuLabel = igpu,
            DgpuLabel = dgpu,
            TotalBackgroundVramMb = bgTotal,
            TopBackgroundHogs = topHogs,
            ActiveGameName = gameName,
            ActiveGameVramMb = gameVram,
            ActiveGameGttSpilloverMb = gameGtt,
            LargeShaderCacheEnabled = IsLargeShaderCacheEnabled(),
            IgpuOffloadEnabled = IsIgpuOffloadEnabled(),
        };
    }
}
