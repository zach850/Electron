using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using ElectronLinux.Models;

namespace ElectronLinux.Services;

/// <summary>
/// Auto-discovers installed Linux Steam, Flatpak Steam, Heroic, and Lutris games,
/// checks anti-cheat status, and scans DLSS/FSR/XeSS DLLs.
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

    public List<LinuxGameInfo> ScanAll(string? homeOverride = null)
    {
        var games = new List<LinuxGameInfo>();
        string home = homeOverride ?? LinuxEnvironment.GetUserHome();

        var steamRoots = new[]
        {
            Path.Combine(home, ".local", "share", "Steam"),
            Path.Combine(home, ".steam", "steam"),
            Path.Combine(home, ".steam", "root"),
            Path.Combine(home, ".steam", "debian-installation"),
            Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", "data", "Steam"),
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
                }
            }
            catch { }
        }

        // Also scan Heroic (native + Flatpak) Legendary installed.json using real JSON parsing
        string[] heroicInstalledPaths =
        {
            Path.Combine(home, ".config", "heroic", "legendaryConfig", "legendary", "installed.json"),
            Path.Combine(home, ".var", "app", "com.heroicgameslauncher.hgl", "config", "heroic", "legendaryConfig", "legendary", "installed.json"),
        };
        foreach (string heroicInstalled in heroicInstalledPaths)
        {
            if (!File.Exists(heroicInstalled)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(heroicInstalled));
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                foreach (var entry in doc.RootElement.EnumerateObject())
                {
                    if (entry.Value.ValueKind != JsonValueKind.Object) continue;
                    string title = entry.Value.TryGetProperty("title", out var tEl) ? (tEl.GetString() ?? "") : "";
                    string path = entry.Value.TryGetProperty("install_path", out var pEl) ? (pEl.GetString() ?? "") : "";
                    if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) continue;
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

        return games.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();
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
                try
                {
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
                }
                catch { }
                if (depth < 4)
                {
                    try
                    {
                        foreach (string sub in Directory.GetDirectories(cur))
                        {
                            try
                            {
                                if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0)
                                    continue;
                            }
                            catch { continue; }
                            string dn = Path.GetFileName(sub);
                            if (AntiCheatMarkers.Any(m => dn.Contains(m, StringComparison.OrdinalIgnoreCase)))
                                modSafe = false;
                            stack.Push((sub, depth + 1));
                        }
                    }
                    catch { }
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
