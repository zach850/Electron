using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using ElectronLinux.Models;

namespace ElectronLinux.Services;

/// <summary>
/// Auto-discovers installed Linux Steam, Flatpak Steam, Heroic, and Lutris games,
/// checks anti-cheat status, scans DLSS/FSR/XeSS DLLs, and finds Proton Unreal Engine configs.
/// </summary>
public sealed class LinuxGameScannerService
{
    [DllImport("libc", SetLastError = true)]
    private static extern IntPtr realpath(string path, IntPtr resolvedPath);

    [DllImport("libc")]
    private static extern void free(IntPtr ptr);

    private static string CanonicalPath(string path)
    {
        if (OperatingSystem.IsLinux())
        {
            try
            {
                IntPtr ptr = realpath(path, IntPtr.Zero);
                if (ptr != IntPtr.Zero)
                {
                    try
                    {
                        string? resolved = Marshal.PtrToStringUTF8(ptr);
                        if (!string.IsNullOrWhiteSpace(resolved))
                            return resolved.TrimEnd('/');
                    }
                    finally { free(ptr); }
                }
            }
            catch { }
        }
        return Path.GetFullPath(path).TrimEnd('/');
    }
    private static readonly string[] AntiCheatMarkers =
    {
        "EasyAntiCheat", "BattlEye", "EAAntiCheat", "vgc.exe", "vgk.sys", "RICOCHET", "anticheat"
    };

    public (List<LinuxGameInfo> Games, List<LinuxUeConfigInfo> UeConfigs) ScanAll(string? homeOverride = null)
    {
        var games = new List<LinuxGameInfo>();
        var ueConfigs = new List<LinuxUeConfigInfo>();
        string home = homeOverride ?? LinuxEnvironment.GetUserHome();

        var steamRoots = new[]
        {
            Path.Combine(home, ".local", "share", "Steam"),
            Path.Combine(home, ".steam", "steam"),
            Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam"),
        }
        .Where(Directory.Exists)
        .Select(CanonicalPath)
        .Distinct(StringComparer.Ordinal)
        .ToList();

        var librarySteamApps = new HashSet<string>(StringComparer.Ordinal);
        foreach (string root in steamRoots)
        {
            string sa = Path.Combine(root, "steamapps");
            if (Directory.Exists(sa)) librarySteamApps.Add(CanonicalPath(sa));

            string vdf = Path.Combine(sa, "libraryfolders.vdf");
            if (File.Exists(vdf))
            {
                try
                {
                    foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                    {
                        string libSa = Path.Combine(m.Groups[1].Value.Replace("\\\\", "/"), "steamapps");
                        if (Directory.Exists(libSa)) librarySteamApps.Add(CanonicalPath(libSa));
                    }
                }
                catch { }
            }
        }

        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenAppIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenUePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string steamApps in librarySteamApps)
        {
            try
            {
                foreach (string acf in Directory.GetFiles(steamApps, "appmanifest_*.acf"))
                {
                    string txt = File.ReadAllText(acf);
                    string name = MatchVdf(txt, "name");
                    string installDir = MatchVdf(txt, "installdir");
                    string appId = MatchVdf(txt, "appid");
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(installDir)) continue;
                    if (name.Contains("Proton", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("Steam Linux Runtime", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("Steamworks Common", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string fullDir = Path.Combine(steamApps, "common", installDir);
                    if (!Directory.Exists(fullDir)) continue;
                    string canonDir = CanonicalPath(fullDir);
                    if (!seenDirs.Add(canonDir)) continue;
                    if (!string.IsNullOrWhiteSpace(appId) && !seenAppIds.Add(appId)) continue;

                    var (modSafe, upscalers) = InspectGameDir(canonDir);
                    games.Add(new LinuxGameInfo
                    {
                        Name = name,
                        Launcher = "Steam",
                        InstallDir = canonDir,
                        AppId = appId,
                        ModSafe = modSafe,
                        Upscalers = upscalers,
                    });

                    // Check Proton compatdata for Unreal Engine GameUserSettings.ini!
                    if (!string.IsNullOrWhiteSpace(appId))
                    {
                        string pfxLocal = Path.Combine(steamApps, "compatdata", appId, "pfx", "drive_c", "users", "steamuser", "AppData", "Local");
                        if (Directory.Exists(pfxLocal))
                            FindUeInis(pfxLocal, name, ueConfigs, seenUePaths);
                    }
                }
            }
            catch { }
        }

        // Also scan Heroic / Lutris game folders if present
        string heroicInstalled = Path.Combine(home, ".config", "heroic", "legendaryConfig", "legendary", "installed.json");
        if (File.Exists(heroicInstalled))
        {
            try
            {
                string json = File.ReadAllText(heroicInstalled);
                foreach (Match m in Regex.Matches(json, "\"title\"\\s*:\\s*\"([^\"]+)\"[\\s\\S]*?\"install_path\"\\s*:\\s*\"([^\"]+)\""))
                {
                    string title = m.Groups[1].Value;
                    string path = m.Groups[2].Value;
                    if (!Directory.Exists(path)) continue;
                    string canonPath = CanonicalPath(path);
                    if (seenDirs.Add(canonPath))
                    {
                        var (modSafe, upscalers) = InspectGameDir(canonPath);
                        games.Add(new LinuxGameInfo
                        {
                            Name = title,
                            Launcher = "Heroic",
                            InstallDir = canonPath,
                            ModSafe = modSafe,
                            Upscalers = upscalers,
                        });
                    }
                }
            }
            catch { }
        }

        return (games.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList(), ueConfigs);
    }

    public (bool Ok, string Message) ApplyUePreset(LinuxUeConfigInfo cfg, string goal)
    {
        try
        {
            if (!File.Exists(cfg.IniPath)) return (false, "GameUserSettings.ini not found.");
            string bak = cfg.IniPath + ".electron-backup";
            if (!File.Exists(bak)) File.Copy(cfg.IniPath, bak, overwrite: false);

            int q = goal switch { "max-fps" => 1, "best-graphics" => 3, _ => 2 };
            int shadows = goal switch { "max-fps" => 0, "best-graphics" => 3, _ => 2 };
            int foliage = goal switch { "max-fps" => 0, "best-graphics" => 3, _ => 1 };

            var lines = File.ReadAllLines(cfg.IniPath).ToList();
            void SetKey(string key, string val)
            {
                int idx = lines.FindIndex(l => l.StartsWith(key + "=", StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) lines[idx] = $"{key}={val}";
            }
            SetKey("sg.ShadowQuality", shadows.ToString());
            SetKey("sg.GlobalIlluminationQuality", shadows.ToString());
            SetKey("sg.ReflectionQuality", q.ToString());
            SetKey("sg.EffectsQuality", q.ToString());
            SetKey("sg.FoliageQuality", foliage.ToString());
            SetKey("sg.ShadingQuality", q.ToString());
            SetKey("sg.PostProcessQuality", q.ToString());

            File.WriteAllLines(cfg.IniPath, lines);
            return (true, $"Applied '{goal}' preset to {cfg.DisplayName} (backup saved).");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    public (bool Ok, string Message) RestoreUeBackup(LinuxUeConfigInfo cfg)
    {
        try
        {
            string bak = cfg.IniPath + ".electron-backup";
            if (!File.Exists(bak)) return (false, "No backup found.");
            File.Copy(bak, cfg.IniPath, overwrite: true);
            return (true, $"Restored original GameUserSettings.ini for {cfg.DisplayName}.");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    private static void FindUeInis(string localAppData, string gameName, List<LinuxUeConfigInfo> results, HashSet<string> seenUePaths)
    {
        try
        {
            foreach (string sub in Directory.GetDirectories(localAppData))
            {
                string ini = Path.Combine(sub, "Saved", "Config", "WindowsClient", "GameUserSettings.ini");
                if (!File.Exists(ini))
                    ini = Path.Combine(sub, "Saved", "Config", "WindowsNoEditor", "GameUserSettings.ini");
                if (!File.Exists(ini)) continue;

                string canonIni = CanonicalPath(ini);
                if (!seenUePaths.Add(canonIni)) continue;

                results.Add(new LinuxUeConfigInfo
                {
                    DisplayName = gameName,
                    IniPath = canonIni,
                    HasBackup = File.Exists(canonIni + ".electron-backup"),
                    Summary = "Proton UE4/UE5 GameUserSettings.ini",
                });
                return;
            }
        }
        catch { }
    }

    private static (bool ModSafe, List<string> Upscalers) InspectGameDir(string dir)
    {
        bool modSafe = true;
        var upscalers = new List<string>();
        try
        {
            var stack = new Stack<(string Path, int Depth)>();
            stack.Push((dir, 0));
            while (stack.Count > 0)
            {
                var (cur, depth) = stack.Pop();
                if (depth > 4) continue;
                foreach (string file in Directory.GetFiles(cur))
                {
                    string fn = Path.GetFileName(file);
                    if (AntiCheatMarkers.Any(m => fn.Contains(m, StringComparison.OrdinalIgnoreCase)))
                        modSafe = false;
                    if (fn.Equals("nvngx_dlss.dll", StringComparison.OrdinalIgnoreCase) && !upscalers.Contains("DLSS"))
                        upscalers.Add("DLSS");
                    else if (fn.Equals("nvngx_dlssg.dll", StringComparison.OrdinalIgnoreCase) && !upscalers.Contains("DLSS Frame Gen"))
                        upscalers.Add("DLSS Frame Gen");
                    else if (fn.Contains("ffx_fsr", StringComparison.OrdinalIgnoreCase) && fn.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && !upscalers.Contains("AMD FSR"))
                        upscalers.Add("AMD FSR");
                    else if (fn.Equals("libxess.dll", StringComparison.OrdinalIgnoreCase) && !upscalers.Contains("Intel XeSS"))
                        upscalers.Add("Intel XeSS");
                }
                if (depth < 4)
                {
                    foreach (string sub in Directory.GetDirectories(cur))
                    {
                        string dn = Path.GetFileName(sub);
                        if (AntiCheatMarkers.Any(m => dn.Contains(m, StringComparison.OrdinalIgnoreCase)))
                            modSafe = false;
                        stack.Push((sub, depth + 1));
                    }
                }
            }
        }
        catch { }
        return (modSafe, upscalers);
    }

    private static string MatchVdf(string content, string key)
    {
        var m = Regex.Match(content, $"\"{key}\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : "";
    }
}
