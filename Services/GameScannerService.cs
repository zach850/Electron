using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using ElectronNative.Models;
using Microsoft.Win32;

namespace ElectronNative.Services;

/// <summary>
/// Auto-discovers installed Steam, Epic, Xbox/Game Pass, and Riot games,
/// scans for kernel/multiplayer anti-cheat signatures (read-only safety guard),
/// and inspects/safely swaps DLSS, FSR, and XeSS DLLs with .electron-backup snapshots.
/// </summary>
public sealed class GameScannerService
{
    private static readonly (string Pattern, string Label)[] AntiCheatSignatures =
    {
        ("easyanticheat", "EasyAntiCheat"),
        ("eac_launcher", "EasyAntiCheat"),
        ("battleye", "BattlEye"),
        ("beservice", "BattlEye"),
        ("vgk.sys", "Riot Vanguard"),
        ("vgc.exe", "Riot Vanguard"),
        ("vanguard", "Riot Vanguard"),
        ("eaanticheat", "EA Javelin Anti-Cheat"),
        ("randgrid", "Ricochet Anti-Cheat"),
        ("denuvo", "Denuvo Anti-Cheat"),
        ("gameguard", "nProtect GameGuard"),
        ("xigncode", "XIGNCODE3"),
    };

    private static readonly HashSet<string> KnownMultiplayerTitles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Counter-Strike 2", "VALORANT", "League of Legends", "Apex Legends", "Fortnite",
        "Call of Duty", "PUBG: BATTLEGROUNDS", "Tom Clancy's Rainbow Six Siege",
        "Destiny 2", "Escape from Tarkov", "Rust", "Overwatch", "Overwatch 2",
        "Marvel Rivals", "THE FINALS", "Dead by Daylight", "Dota 2", "Warframe",
        "EA SPORTS FC", "Rocket League", "Halo Infinite", "Battlefield 2042",
    };

    private static readonly (string FileName, string Kind, string Label)[] UpscalerTargets =
    {
        ("nvngx_dlss.dll", "dlss", "NVIDIA DLSS Super Resolution"),
        ("nvngx_dlssg.dll", "dlssg", "NVIDIA DLSS Frame Generation"),
        ("nvngx_dlssd.dll", "dlssd", "NVIDIA DLSS Ray Reconstruction"),
        ("amd_fidelityfx_dx12.dll", "fsr", "AMD FidelityFX / FSR"),
        ("amd_fidelityfx_vk.dll", "fsr", "AMD FidelityFX Vulkan"),
        ("ffx_fsr2_api_x64.dll", "fsr", "AMD FSR 2"),
        ("ffx_fsr3upscaler_x64.dll", "fsr", "AMD FSR 3"),
        ("libxess.dll", "xess", "Intel XeSS"),
    };

    private static readonly HashSet<string> NonGameAppNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Wallpaper Engine", "Lossless Scaling", "Steamworks Common Redistributables",
        "SteamVR", "Soundpad", "Borderless Gaming", "Controller Companion",
        "Crosshair X", "Crosshair V2", "OBS Studio", "OVR Toolkit", "XSOverlay",
        "Shaders", "ShaderCache", "Cache", "Temp", "Logs", "GameSave", "Common",
    };

    private static readonly string[] SkipDirNames =
    {
        "__pycache__", "_commonredist", "directx", "vcredist", "redist", "crashpad", "logs", "saved", ".git"
    };

    public List<DiscoveredGame> ScanAllGames()
    {
        var discovered = new List<DiscoveredGame>();
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string name, string launcher, string dir, double? sizeGb = null, bool requireExe = false)
        {
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(dir)) return;
            string cleanName = name.Trim();
            if (NonGameAppNames.Contains(cleanName)) return;
            if (cleanName.EndsWith(".old", StringComparison.OrdinalIgnoreCase) ||
                cleanName.EndsWith(".bak", StringComparison.OrdinalIgnoreCase) ||
                cleanName.StartsWith("Riot Client", StringComparison.OrdinalIgnoreCase))
                return;
            if (!Directory.Exists(dir)) return;
            string norm = Path.GetFullPath(dir).TrimEnd('\\');
            if (!seenDirs.Add(norm)) return;

            var (antiCheats, upscalers, mainExe) = InspectGameDirectory(norm, cleanName, launcher);
            if (requireExe && string.IsNullOrWhiteSpace(mainExe)) return;

            discovered.Add(new DiscoveredGame
            {
                Id = $"{launcher}:{norm.ToLowerInvariant()}",
                Name = cleanName,
                Launcher = launcher,
                InstallDir = norm,
                ExeName = mainExe,
                SizeGb = sizeGb,
                AntiCheatDetected = antiCheats,
                Upscalers = upscalers,
            });
        }

        // 1. Steam
        foreach (var libPath in GetSteamLibraryPaths())
        {
            string steamApps = Path.Combine(libPath, "steamapps");
            if (!Directory.Exists(steamApps)) continue;
            foreach (var acf in SafeEnumerateFiles(steamApps, "appmanifest_*.acf"))
            {
                try
                {
                    string txt = File.ReadAllText(acf);
                    string? name = ExtractVdfValue(txt, "name");
                    string? installDir = ExtractVdfValue(txt, "installdir");
                    string? sizeStr = ExtractVdfValue(txt, "SizeOnDisk");
                    if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(installDir)) continue;
                    if (name.Contains("Steamworks Common Redistributables", StringComparison.OrdinalIgnoreCase)) continue;
                    if (name.StartsWith("Proton ", StringComparison.OrdinalIgnoreCase)) continue;

                    double? sizeGb = long.TryParse(sizeStr, out long bytes) && bytes > 0
                        ? Math.Round(bytes / (1024.0 * 1024.0 * 1024.0), 1)
                        : null;

                    TryAdd(name, "steam", Path.Combine(steamApps, "common", installDir), sizeGb);
                }
                catch { }
            }
        }

        // 2. Epic Games
        string epicManifests = @"C:\ProgramData\Epic\EpicGamesLauncher\Data\Manifests";
        if (Directory.Exists(epicManifests))
        {
            foreach (var item in SafeEnumerateFiles(epicManifests, "*.item"))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(item));
                    var root = doc.RootElement;
                    string? name = root.TryGetProperty("DisplayName", out var n) ? n.GetString() : null;
                    string? loc = root.TryGetProperty("InstallLocation", out var l) ? l.GetString() : null;
                    double? sizeGb = root.TryGetProperty("InstallSize", out var s) && s.TryGetInt64(out long sb) && sb > 0
                        ? Math.Round(sb / (1024.0 * 1024.0 * 1024.0), 1)
                        : null;
                    if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(loc))
                        TryAdd(name, "epic", loc, sizeGb);
                }
                catch { }
            }
        }

        // 3. Xbox / Game Pass & Riot Games across C:-F:
        foreach (char drive in new[] { 'C', 'D', 'E', 'F' })
        {
            string xboxDir = $@"{drive}:\XboxGames";
            if (Directory.Exists(xboxDir))
            {
                foreach (var dir in SafeEnumerateDirs(xboxDir))
                {
                    string name = Path.GetFileName(dir);
                    if (!string.IsNullOrEmpty(name) && !name.StartsWith("."))
                        TryAdd(name, "xbox", dir, requireExe: true);
                }
            }

            string riotDir = $@"{drive}:\Riot Games";
            if (Directory.Exists(riotDir))
            {
                foreach (var dir in SafeEnumerateDirs(riotDir))
                {
                    string name = Path.GetFileName(dir);
                    if (string.IsNullOrEmpty(name) || name.StartsWith("Riot Client", StringComparison.OrdinalIgnoreCase))
                        continue;
                    TryAdd(name, "riot", dir, requireExe: true);
                }
            }
        }

        return discovered
            .OrderByDescending(g => g.Upscalers.Count > 0)
            .ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<string> GetSteamLibraryPaths()
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            var regPath = key?.GetValue("SteamPath")?.ToString();
            if (!string.IsNullOrWhiteSpace(regPath))
                paths.Add(regPath.Replace('/', '\\'));
        }
        catch { }

        foreach (var fallback in new[] { @"C:\Program Files (x86)\Steam", @"C:\Program Files\Steam", @"D:\SteamLibrary", @"E:\SteamLibrary" })
        {
            if (Directory.Exists(fallback)) paths.Add(fallback);
        }

        var expanded = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        foreach (var root in paths)
        {
            string vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdf)) continue;
            try
            {
                string content = File.ReadAllText(vdf);
                foreach (Match m in Regex.Matches(content, "\"path\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase))
                {
                    string lib = m.Groups[1].Value.Replace("\\\\", "\\");
                    if (Directory.Exists(lib)) expanded.Add(lib);
                }
            }
            catch { }
        }

        return expanded.ToList();
    }

    private static string? ExtractVdfValue(string text, string key)
    {
        var m = Regex.Match(text, $"\"{Regex.Escape(key)}\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }

    private static (List<string> AntiCheats, List<UpscalerDllInfo> Upscalers, string? MainExe)
        InspectGameDirectory(string rootDir, string gameName, string launcher)
    {
        var antiCheats = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var upscalers = new List<UpscalerDllInfo>();
        string? largestExeName = null;
        long largestExeSize = 0;

        if (launcher == "riot") antiCheats.Add("Riot Vanguard");
        if (KnownMultiplayerTitles.Any(t => gameName.Contains(t, StringComparison.OrdinalIgnoreCase)))
            antiCheats.Add("Online Anti-Cheat / VAC");

        var targetMap = UpscalerTargets.ToDictionary(x => x.FileName, x => x, StringComparer.OrdinalIgnoreCase);

        void Walk(string dir, int depth)
        {
            if (depth > 4) return;
            foreach (var file in SafeEnumerateFiles(dir, "*"))
            {
                string fname = Path.GetFileName(file);
                string lower = fname.ToLowerInvariant();

                foreach (var sig in AntiCheatSignatures)
                {
                    if (lower.Contains(sig.Pattern, StringComparison.Ordinal))
                        antiCheats.Add(sig.Label);
                }

                if (lower.EndsWith(".exe", StringComparison.Ordinal) &&
                    !lower.Contains("unins") && !lower.Contains("crash") &&
                    !lower.Contains("setup") && !lower.Contains("redist") &&
                    !lower.Contains("helper") && !lower.Contains("launcher"))
                {
                    try
                    {
                        long len = new FileInfo(file).Length;
                        if (len > largestExeSize)
                        {
                            largestExeSize = len;
                            largestExeName = fname;
                        }
                    }
                    catch { }
                }

                if (targetMap.TryGetValue(fname, out var target))
                {
                    string version = ReadDllVersion(file);
                    double sizeMb = 0;
                    try { sizeMb = Math.Round(new FileInfo(file).Length / (1024.0 * 1024.0), 1); } catch { }
                    bool isOutdated = target.Kind == "dlss" && IsDlssOutdated(version);

                    upscalers.Add(new UpscalerDllInfo
                    {
                        Kind = target.Kind,
                        Label = target.Label,
                        FileName = fname,
                        FilePath = file,
                        Version = version,
                        SizeMb = sizeMb,
                        HasBackup = File.Exists(file + ".electron-backup"),
                        IsOutdated = isOutdated,
                    });
                }
            }

            if (depth < 4)
            {
                foreach (var sub in SafeEnumerateDirs(dir))
                {
                    string dname = Path.GetFileName(sub).ToLowerInvariant();
                    if (SkipDirNames.Contains(dname)) continue;

                    foreach (var sig in AntiCheatSignatures)
                    {
                        if (dname.Contains(sig.Pattern, StringComparison.Ordinal))
                            antiCheats.Add(sig.Label);
                    }

                    Walk(sub, depth + 1);
                }
            }
        }

        Walk(rootDir, 0);
        return (antiCheats.ToList(), upscalers, largestExeName);
    }

    private static string ReadDllVersion(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            if (!string.IsNullOrWhiteSpace(info.FileVersion))
                return info.FileVersion.Replace(", ", ".").Replace(",", ".").Trim();
            if (info.FileMajorPart > 0)
                return $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}.{info.FilePrivatePart}";
        }
        catch { }
        return "Unknown";
    }

    private static bool IsDlssOutdated(string version)
    {
        var parts = version.Split('.');
        if (parts.Length >= 2 && int.TryParse(parts[0], out int maj) && int.TryParse(parts[1], out int min))
        {
            return maj < 3 || (maj == 3 && min < 7);
        }
        return false;
    }

    public (bool Ok, string Message) SwapUpscalerDll(DiscoveredGame game, UpscalerDllInfo target, string replacementDllPath)
    {
        if (!game.ModSafe)
            return (false, $"Blocked by Anti-Cheat Guard: {game.Name} uses {string.Join(", ", game.AntiCheatDetected)}.");

        if (!File.Exists(target.FilePath))
            return (false, "Original upscaler DLL was not found on disk.");

        if (!File.Exists(replacementDllPath))
            return (false, "Selected replacement DLL does not exist.");

        if (!Path.GetExtension(replacementDllPath).Equals(".dll", StringComparison.OrdinalIgnoreCase))
            return (false, "Replacement file must be a .dll file.");

        try
        {
            string backupPath = target.FilePath + ".electron-backup";
            if (!File.Exists(backupPath))
            {
                File.Copy(target.FilePath, backupPath, overwrite: false);
            }

            File.Copy(replacementDllPath, target.FilePath, overwrite: true);
            string newVer = ReadDllVersion(target.FilePath);
            return (true, $"Swapped {target.FileName} → v{newVer} (original safely backed up).");
        }
        catch (Exception ex)
        {
            return (false, $"Swap failed: {ex.Message}");
        }
    }

    public (bool Ok, string Message) RestoreUpscalerBackup(UpscalerDllInfo target)
    {
        string backupPath = target.FilePath + ".electron-backup";
        if (!File.Exists(backupPath))
            return (false, "No .electron-backup file exists for this DLL.");

        try
        {
            File.Copy(backupPath, target.FilePath, overwrite: true);
            File.Delete(backupPath);
            return (true, $"Restored original {target.FileName} cleanly.");
        }
        catch (Exception ex)
        {
            return (false, $"Restore failed: {ex.Message}");
        }
    }

    private static IEnumerable<string> SafeEnumerateFiles(string dir, string pattern)
    {
        try { return Directory.EnumerateFiles(dir, pattern); }
        catch { return Array.Empty<string>(); }
    }

    private static IEnumerable<string> SafeEnumerateDirs(string dir)
    {
        try { return Directory.EnumerateDirectories(dir); }
        catch { return Array.Empty<string>(); }
    }
}
