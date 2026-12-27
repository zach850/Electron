using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ElectronNative.Services;

public sealed record BackgroundVramHog(string Name, int DedicatedMb, int SharedMb, string ExePath);

public sealed class VramGuardSnapshot
{
    public bool Sampled { get; init; }
    public bool HasDualGpu { get; init; }
    public string IgpuName { get; init; } = "";
    public string DgpuName { get; init; } = "";
    public int TotalBackgroundDedicatedMb { get; init; }
    public List<BackgroundVramHog> TopBackgroundHogs { get; init; } = new();
    public string ActiveGameName { get; init; } = "";
    public int ActiveGameDedicatedMb { get; init; }
    public int ActiveGameSharedSpilloverMb { get; init; }
    public int OffloadedAppCount { get; init; }
    public int EligibleAppCount { get; init; }
}

/// <summary>
/// Real-time Windows GPU Process Memory (Dedicated + PCIe Shared RAM Spillover) monitor
/// and 1-click reversible iGPU Background App Offload (HKCU\Software\Microsoft\DirectX\UserGpuPreferences).
/// Hands ~500 MB–1.2 GB of dedicated VRAM back to games on dual-GPU PCs (especially 8 GB cards).
/// </summary>
public sealed class VramGuardService
{
    private const string DirectXPrefsSubKey = @"Software\Microsoft\DirectX\UserGpuPreferences";
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    // Safe, non-game desktop apps that routinely hold 100–800 MB of dGPU VRAM via Chromium/Electron/WebView2 HW acceleration
    public static readonly HashSet<string> OffloadableDesktopApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "brave.exe", "chrome.exe", "msedge.exe", "msedgewebview2.exe", "firefox.exe", "opera.exe", "opera_gx.exe", "vivaldi.exe", "zen.exe",
        "Discord.exe", "Spotify.exe", "Slack.exe", "ms-teams.exe", "Teams.exe",
        "Code.exe", "Cursor.exe", "steamwebhelper.exe", "Obsidian.exe",
    };

    private static readonly Regex PidRegex = new(@"^pid_(\d+)_", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private sealed class OffloadBackup
    {
        public string SavedAt { get; set; } = "";
        public Dictionary<string, string?> OriginalValues { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly string _backupPath;
    private bool _dualGpuChecked;
    private bool _hasDualGpu;
    private string _igpuName = "";
    private string _dgpuName = "";

    private DateTime _lastSampleUtc = DateTime.MinValue;
    private VramGuardSnapshot _cachedSnapshot = new();

    public VramGuardService(string? configDirOverride = null)
    {
        string dir = !string.IsNullOrWhiteSpace(configDirOverride)
            ? configDirOverride
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Electron");
        Directory.CreateDirectory(dir);
        _backupPath = Path.Combine(dir, "igpu-offload-snapshot.json");
    }

    public bool HasOffloadBackup => File.Exists(_backupPath);

    /// <summary>
    /// Classifies a list of GPU adapter names into dual-GPU (iGPU + discrete GPU) topology.
    /// </summary>
    public static (bool HasDualGpu, string IgpuName, string DgpuName) ClassifyDualGpu(IEnumerable<string> adapterNames)
    {
        string igpu = "";
        string dgpu = "";
        foreach (string raw in adapterNames)
        {
            string n = (raw ?? "").Trim();
            if (string.IsNullOrEmpty(n)) continue;
            if (n.Contains("Basic Display", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("Remote", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("Parsec", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("Virtual", StringComparison.OrdinalIgnoreCase))
                continue;

            bool isNvidiaDgpu = n.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) &&
                (n.Contains("RTX", StringComparison.OrdinalIgnoreCase) ||
                 n.Contains("GTX", StringComparison.OrdinalIgnoreCase) ||
                 n.Contains("GeForce", StringComparison.OrdinalIgnoreCase) ||
                 n.Contains("Quadro", StringComparison.OrdinalIgnoreCase) ||
                 n.Contains("TITAN", StringComparison.OrdinalIgnoreCase));
            bool isAmdDgpu = n.Contains("Radeon", StringComparison.OrdinalIgnoreCase) &&
                (n.Contains("RX ", StringComparison.OrdinalIgnoreCase) ||
                 n.Contains("PRO W", StringComparison.OrdinalIgnoreCase));
            bool isIntelArc = n.Contains("Intel", StringComparison.OrdinalIgnoreCase) &&
                n.Contains("Arc", StringComparison.OrdinalIgnoreCase) &&
                !n.Contains("Graphics", StringComparison.OrdinalIgnoreCase);

            bool isIntelIgpu = n.Contains("Intel", StringComparison.OrdinalIgnoreCase) &&
                (n.Contains("UHD", StringComparison.OrdinalIgnoreCase) ||
                 n.Contains("HD Graphics", StringComparison.OrdinalIgnoreCase) ||
                 n.Contains("Iris", StringComparison.OrdinalIgnoreCase) ||
                 (n.Contains("Arc", StringComparison.OrdinalIgnoreCase) && n.Contains("Graphics", StringComparison.OrdinalIgnoreCase)));
            bool isAmdIgpu = (n.Contains("AMD", StringComparison.OrdinalIgnoreCase) || n.Contains("Radeon", StringComparison.OrdinalIgnoreCase)) &&
                !isAmdDgpu &&
                (n.Contains("Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase) ||
                 n.Contains("Radeon Graphics", StringComparison.OrdinalIgnoreCase) ||
                 n.Contains("780M", StringComparison.OrdinalIgnoreCase) ||
                 n.Contains("890M", StringComparison.OrdinalIgnoreCase) ||
                 n.Contains("680M", StringComparison.OrdinalIgnoreCase) ||
                 n.Contains("Vega", StringComparison.OrdinalIgnoreCase));

            if ((isNvidiaDgpu || isAmdDgpu || isIntelArc) && string.IsNullOrEmpty(dgpu))
                dgpu = n;
            else if ((isIntelIgpu || isAmdIgpu) && string.IsNullOrEmpty(igpu))
                igpu = n;
        }
        return (!string.IsNullOrEmpty(igpu) && !string.IsNullOrEmpty(dgpu), igpu, dgpu);
    }

    public (bool HasDualGpu, string IgpuName, string DgpuName) DetectDualGpu()
    {
        if (_dualGpuChecked) return (_hasDualGpu, _igpuName, _dgpuName);
        _dualGpuChecked = true;
        try
        {
            var names = new List<string>();
            using var searcher = new ManagementObjectSearcher("SELECT Name FROM Win32_VideoController");
            foreach (var obj in searcher.Get())
            {
                string? name = obj["Name"]?.ToString();
                if (!string.IsNullOrWhiteSpace(name)) names.Add(name);
            }
            (_hasDualGpu, _igpuName, _dgpuName) = ClassifyDualGpu(names);
        }
        catch
        {
            _hasDualGpu = false;
        }
        return (_hasDualGpu, _igpuName, _dgpuName);
    }

    /// <summary>
    /// Updates or inserts GpuPreference=N; into a Windows DirectX UserGpuPreferences string while preserving all other tokens.
    /// 1 = Power Saving (iGPU), 2 = High Performance (dGPU).
    /// </summary>
    public static string SetGpuPreferenceToken(string? existing, int preference)
    {
        var parts = (existing ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim())
            .Where(p => p.Length > 0 && !p.StartsWith("GpuPreference=", StringComparison.OrdinalIgnoreCase))
            .ToList();
        parts.Insert(0, $"GpuPreference={preference}");
        return string.Join(";", parts) + ";";
    }

    public static bool HasPowerSavingPreference(string? rawValue) =>
        !string.IsNullOrWhiteSpace(rawValue) &&
        rawValue.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Any(p => p.Trim().Equals("GpuPreference=1", StringComparison.OrdinalIgnoreCase));

    public static string FriendlyAppName(string exeName)
    {
        string bare = exeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exeName[..^4] : exeName;
        return bare.ToLowerInvariant() switch
        {
            "brave" => "Brave",
            "chrome" => "Chrome",
            "msedge" => "Edge",
            "msedgewebview2" => "WebView2",
            "firefox" => "Firefox",
            "discord" => "Discord",
            "spotify" => "Spotify",
            "code" => "VS Code",
            "cursor" => "Cursor",
            "steamwebhelper" => "Steam UI",
            "slack" => "Slack",
            "ms-teams" or "teams" => "Teams",
            _ => bare,
        };
    }

    /// <summary>
    /// Aggregates per-process Dedicated &amp; Shared (PCIe RAM spillover) VRAM samples into top background hogs + active game spillover.
    /// </summary>
    public static (int BgDedicatedMb, List<BackgroundVramHog> TopHogs, string GameName, int GameDedicatedMb, int GameSharedSpilloverMb)
        AggregateSamples(IEnumerable<(string ExePath, int DedicatedMb, int SharedMb)> perProcessSamples)
    {
        var bgGroups = new Dictionary<string, (int Ded, int Shared, string Path)>(StringComparer.OrdinalIgnoreCase);
        int bgTotal = 0;

        string bestGame = "";
        int bestGameDed = 0;
        int bestGameShared = 0;

        foreach (var s in perProcessSamples)
        {
            if (string.IsNullOrWhiteSpace(s.ExePath)) continue;
            string exeName = Path.GetFileName(s.ExePath);
            if (string.IsNullOrWhiteSpace(exeName)) continue;
            if (exeName.Equals("Electron.exe", StringComparison.OrdinalIgnoreCase) ||
                exeName.Equals("dwm.exe", StringComparison.OrdinalIgnoreCase) ||
                exeName.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase))
                continue;

            bool isBg = OffloadableDesktopApps.Contains(exeName) || FpsMonitorService.IsIgnoredDesktopApp(exeName);
            if (isBg)
            {
                if (s.DedicatedMb < 10) continue;
                bgTotal += s.DedicatedMb;
                string friendly = FriendlyAppName(exeName);
                if (bgGroups.TryGetValue(friendly, out var cur))
                    bgGroups[friendly] = (cur.Ded + s.DedicatedMb, cur.Shared + s.SharedMb, cur.Path);
                else
                    bgGroups[friendly] = (s.DedicatedMb, s.SharedMb, s.ExePath);
            }
            else if (s.DedicatedMb > bestGameDed)
            {
                bestGameDed = s.DedicatedMb;
                bestGameShared = s.SharedMb;
                bestGame = GameOptimizerService.ResolveCanonicalGameTitle(exeName);
                if (string.IsNullOrWhiteSpace(bestGame)) bestGame = FriendlyAppName(exeName);
            }
        }

        var topHogs = bgGroups
            .Where(kv => kv.Value.Ded >= 25)
            .OrderByDescending(kv => kv.Value.Ded)
            .Take(3)
            .Select(kv => new BackgroundVramHog(kv.Key, kv.Value.Ded, kv.Value.Shared, kv.Value.Path))
            .ToList();

        return (bgTotal, topHogs, bestGame, bestGameDed, bestGameShared);
    }

    public VramGuardSnapshot SampleVramUsage(bool force = false)
    {
        if (!force && (DateTime.UtcNow - _lastSampleUtc).TotalSeconds < 5.0 && _cachedSnapshot.Sampled)
            return _cachedSnapshot;

        var (hasDual, igpu, dgpu) = DetectDualGpu();
        var eligiblePaths = DiscoverEligibleDesktopExePaths();
        int offloadedCount = CountOffloadedPaths(eligiblePaths);

        var rawSamples = ReadPerProcessGpuMemoryCounters();
        var (bgDed, topHogs, gameName, gameDed, gameShared) = AggregateSamples(rawSamples);

        _cachedSnapshot = new VramGuardSnapshot
        {
            Sampled = true,
            HasDualGpu = hasDual,
            IgpuName = igpu,
            DgpuName = dgpu,
            TotalBackgroundDedicatedMb = bgDed,
            TopBackgroundHogs = topHogs,
            ActiveGameName = gameName,
            ActiveGameDedicatedMb = gameDed,
            ActiveGameSharedSpilloverMb = gameShared,
            OffloadedAppCount = offloadedCount,
            EligibleAppCount = eligiblePaths.Count,
        };
        _lastSampleUtc = DateTime.UtcNow;
        return _cachedSnapshot;
    }

    /// <summary>
    /// Configures installed/running background desktop apps (Brave, Chrome, Edge, Discord, VS Code, Spotify, Steam UI)
    /// to use the integrated GPU (GpuPreference=1) via official Windows Graphics Settings, freeing dGPU VRAM for games.
    /// Fully reversible via RevertIgpuOffload().
    /// </summary>
    public (bool Ok, string Message, int UpdatedCount) ApplyIgpuOffload(IEnumerable<string>? exePathsOverride = null)
    {
        var (hasDual, igpu, _) = DetectDualGpu();
        if (exePathsOverride == null && !hasDual)
            return (false, "No integrated GPU detected alongside your discrete GPU.", 0);

        var targets = exePathsOverride != null
            ? exePathsOverride.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : DiscoverEligibleDesktopExePaths();

        if (targets.Count == 0)
            return (false, "No supported background desktop apps (browsers, Discord, VS Code, Spotify) found to offload.", 0);

        try
        {
            OffloadBackup backup;
            if (File.Exists(_backupPath))
            {
                backup = JsonSerializer.Deserialize<OffloadBackup>(File.ReadAllText(_backupPath)) ?? new OffloadBackup();
            }
            else
            {
                backup = new OffloadBackup { SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm") };
            }

            int updated = 0;
            using (var key = Registry.CurrentUser.CreateSubKey(DirectXPrefsSubKey))
            {
                foreach (string exePath in targets)
                {
                    string? curVal = key.GetValue(exePath)?.ToString();
                    if (!backup.OriginalValues.ContainsKey(exePath))
                        backup.OriginalValues[exePath] = curVal;

                    if (!HasPowerSavingPreference(curVal))
                    {
                        key.SetValue(exePath, SetGpuPreferenceToken(curVal, 1), RegistryValueKind.String);
                        updated++;
                    }
                }
            }

            File.WriteAllText(_backupPath, JsonSerializer.Serialize(backup, JsonOpts));
            _lastSampleUtc = DateTime.MinValue;

            string igpuShort = string.IsNullOrWhiteSpace(igpu) ? "iGPU" : igpu;
            return updated > 0
                ? (true, $"Offloaded {updated} background app(s) to {igpuShort} — restart open browsers/Discord once to reclaim dGPU VRAM.", updated)
                : (true, $"All {targets.Count} detected background apps are already set to {igpuShort}.", 0);
        }
        catch (Exception ex)
        {
            return (false, $"Could not apply iGPU offload: {ex.Message}", 0);
        }
    }

    public (bool Ok, string Message) RevertIgpuOffload()
    {
        if (!File.Exists(_backupPath))
            return (false, "No iGPU offload backup found.");

        try
        {
            var backup = JsonSerializer.Deserialize<OffloadBackup>(File.ReadAllText(_backupPath));
            if (backup == null || backup.OriginalValues.Count == 0)
                return (false, "iGPU offload backup was empty.");

            using (var key = Registry.CurrentUser.OpenSubKey(DirectXPrefsSubKey, writable: true))
            {
                if (key != null)
                {
                    foreach (var kv in backup.OriginalValues)
                    {
                        if (kv.Value == null)
                            key.DeleteValue(kv.Key, throwOnMissingValue: false);
                        else
                            key.SetValue(kv.Key, kv.Value, RegistryValueKind.String);
                    }
                }
            }
            try { File.Delete(_backupPath); } catch { }
            _lastSampleUtc = DateTime.MinValue;
            return (true, $"Restored original Windows GPU preferences for {backup.OriginalValues.Count} app(s).");
        }
        catch (Exception ex)
        {
            return (false, $"Could not revert iGPU offload: {ex.Message}");
        }
    }

    public List<string> DiscoverEligibleDesktopExePaths()
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Live running processes (captures exact Discord versioned paths, Steam CEF, custom browser installs)
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    string? full = TryGetProcessPath((uint)p.Id);
                    if (!string.IsNullOrWhiteSpace(full) && File.Exists(full))
                    {
                        string fn = Path.GetFileName(full);
                        if (OffloadableDesktopApps.Contains(fn))
                            found.Add(LosslessScalingService.CanonicalizePathCase(full));
                    }
                }
                catch { }
                finally { try { p.Dispose(); } catch { } }
            }
        }
        catch { }

        // 2. Well-known default install locations (instant O(1) File.Exists checks, zero disk crawl)
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string roam = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        string[] candidates =
        {
            Path.Combine(pf, "BraveSoftware", "Brave-Browser", "Application", "brave.exe"),
            Path.Combine(local, "BraveSoftware", "Brave-Browser", "Application", "brave.exe"),
            Path.Combine(pf, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(pf86, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(pf86, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(pf, "Mozilla Firefox", "firefox.exe"),
            Path.Combine(local, "Programs", "Microsoft VS Code", "Code.exe"),
            Path.Combine(roam, "Spotify", "Spotify.exe"),
            Path.Combine(pf86, "Steam", "bin", "cef", "cef.win64", "steamwebhelper.exe"),
        };
        foreach (string c in candidates)
        {
            if (File.Exists(c))
                found.Add(LosslessScalingService.CanonicalizePathCase(c));
        }

        // Latest Discord app-*/Discord.exe if installed
        try
        {
            string discordRoot = Path.Combine(local, "Discord");
            if (Directory.Exists(discordRoot))
            {
                string? latest = Directory.EnumerateDirectories(discordRoot, "app-*")
                    .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                    .Select(d => Path.Combine(d, "Discord.exe"))
                    .FirstOrDefault(File.Exists);
                if (!string.IsNullOrEmpty(latest))
                    found.Add(LosslessScalingService.CanonicalizePathCase(latest));
            }
        }
        catch { }

        // Installed Microsoft Edge WebView2 runtimes (often holds 200–400 MB of dGPU VRAM via Widgets/launchers)
        try
        {
            string wvRoot = Path.Combine(pf86, "Microsoft", "EdgeWebView", "Application");
            if (Directory.Exists(wvRoot))
            {
                foreach (var verDir in Directory.EnumerateDirectories(wvRoot).OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase).Take(3))
                {
                    string exe = Path.Combine(verDir, "msedgewebview2.exe");
                    if (File.Exists(exe))
                        found.Add(LosslessScalingService.CanonicalizePathCase(exe));
                }
            }
        }
        catch { }

        return found.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static int CountOffloadedPaths(IEnumerable<string> paths)
    {
        int count = 0;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(DirectXPrefsSubKey);
            if (key == null) return 0;
            foreach (string p in paths)
            {
                if (HasPowerSavingPreference(key.GetValue(p)?.ToString()))
                    count++;
            }
        }
        catch { }
        return count;
    }

    private static List<(string ExePath, int DedicatedMb, int SharedMb)> ReadPerProcessGpuMemoryCounters()
    {
        var byPid = new Dictionary<uint, (long DedBytes, long SharedBytes)>();
        try
        {
            if (!PerformanceCounterCategory.Exists("GPU Process Memory"))
                return new List<(string, int, int)>();

            var cat = new PerformanceCounterCategory("GPU Process Memory");
            var data = cat.ReadCategory();

            if (data.Contains("Dedicated Usage"))
            {
                var instCol = data["Dedicated Usage"];
                foreach (InstanceData id in instCol.Values)
                {
                    var m = PidRegex.Match(id.InstanceName);
                    if (!m.Success || !uint.TryParse(m.Groups[1].Value, out uint pid)) continue;
                    long val = id.RawValue;
                    if (val <= 0) continue;
                    byPid.TryGetValue(pid, out var cur);
                    byPid[pid] = (cur.DedBytes + val, cur.SharedBytes);
                }
            }
            if (data.Contains("Shared Usage"))
            {
                var instCol = data["Shared Usage"];
                foreach (InstanceData id in instCol.Values)
                {
                    var m = PidRegex.Match(id.InstanceName);
                    if (!m.Success || !uint.TryParse(m.Groups[1].Value, out uint pid)) continue;
                    long val = id.RawValue;
                    if (val <= 0) continue;
                    byPid.TryGetValue(pid, out var cur);
                    byPid[pid] = (cur.DedBytes, cur.SharedBytes + val);
                }
            }
        }
        catch
        {
            return new List<(string, int, int)>();
        }

        var result = new List<(string, int, int)>(byPid.Count);
        foreach (var kv in byPid)
        {
            int dedMb = (int)Math.Round(kv.Value.DedBytes / (1024.0 * 1024.0));
            int shMb = (int)Math.Round(kv.Value.SharedBytes / (1024.0 * 1024.0));
            if (dedMb < 8 && shMb < 32) continue;
            string? path = TryGetProcessPath(kv.Key);
            if (!string.IsNullOrWhiteSpace(path))
                result.Add((path, dedMb, shMb));
        }
        return result;
    }

    private static string? TryGetProcessPath(uint pid)
    {
        if (pid <= 4) return null;
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(512);
            uint len = (uint)sb.Capacity;
            if (QueryFullProcessImageNameW(h, 0, sb, ref len) && len > 0)
                return sb.ToString(0, (int)len);
            return null;
        }
        catch { return null; }
        finally { CloseHandle(h); }
    }
}
