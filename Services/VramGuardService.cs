using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace ElectronNative.Services;

public sealed record BackgroundVramHog(string Name, int DedicatedMb, int SharedMb, string ExePath);

public sealed class VramGuardSnapshot
{
    public bool Sampled { get; init; }
    public int TotalBackgroundDedicatedMb { get; init; }
    public List<BackgroundVramHog> TopBackgroundHogs { get; init; } = new();
    public string ActiveGameName { get; init; } = "";
    public int ActiveGameDedicatedMb { get; init; }
    public int ActiveGameSharedSpilloverMb { get; init; }
}

/// <summary>
/// Real-time Windows GPU Process Memory (Dedicated + PCIe Shared RAM Spillover) monitor.
/// Tracks top background desktop VRAM hogs and active-game PCIe RAM spillover without modifying
/// Windows per-app GPU assignment preferences.
/// </summary>
public sealed class VramGuardService
{
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    // Common non-game desktop apps that routinely hold 100–800 MB of VRAM via Chromium/Electron/WebView2 HW acceleration
    public static readonly HashSet<string> BackgroundDesktopApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "brave.exe", "chrome.exe", "msedge.exe", "msedgewebview2.exe", "firefox.exe", "opera.exe", "opera_gx.exe", "vivaldi.exe", "zen.exe",
        "Discord.exe", "Spotify.exe", "Slack.exe", "ms-teams.exe", "Teams.exe",
        "Code.exe", "Cursor.exe", "steamwebhelper.exe", "Obsidian.exe",
    };

    private static readonly Regex PidRegex = new(@"^pid_(\d+)_", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private DateTime _lastSampleUtc = DateTime.MinValue;
    private VramGuardSnapshot _cachedSnapshot = new();

    public VramGuardService(string? configDirOverride = null)
    {
        _ = configDirOverride;
    }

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

            bool isBg = BackgroundDesktopApps.Contains(exeName) || FpsMonitorService.IsIgnoredDesktopApp(exeName);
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

        var rawSamples = ReadPerProcessGpuMemoryCounters();
        var (bgDed, topHogs, gameName, gameDed, gameShared) = AggregateSamples(rawSamples);

        _cachedSnapshot = new VramGuardSnapshot
        {
            Sampled = true,
            TotalBackgroundDedicatedMb = bgDed,
            TopBackgroundHogs = topHogs,
            ActiveGameName = gameName,
            ActiveGameDedicatedMb = gameDed,
            ActiveGameSharedSpilloverMb = gameShared,
        };
        _lastSampleUtc = DateTime.UtcNow;
        return _cachedSnapshot;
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
