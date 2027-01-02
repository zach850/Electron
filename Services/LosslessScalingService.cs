using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml.Linq;
using ElectronNative.Models;
using Microsoft.Win32;

namespace ElectronNative.Services;

public sealed class WindowsLsfgStatus
{
    public bool Installed { get; init; }
    public bool IsRunning { get; init; }
    public string ExePath { get; init; } = "";
    public string AppVersion { get; init; } = "";
    public bool SupportsLsfg4 { get; init; }
    public string SettingsXmlPath { get; init; } = "";
    public bool HasSettingsXml { get; init; }
    public bool Enabled { get; init; }
    public string FrameGenType { get; init; } = "Off"; // Off | LSFG4 | LSFG3 | LSFG2 | LSFG1
    public string PreferredModel { get; init; } = "LSFG4"; // LSFG4 | LSFG3
    public string Mode { get; init; } = "FIXED";       // FIXED | ADAPTIVE
    public int Multiplier { get; init; } = 2;
    public int AdaptiveTargetFps { get; init; } = 120;
    public int FlowScale { get; init; } = 75;
    public bool PerformanceMode { get; init; } = true;
    public bool GsyncSupport { get; init; } = true;
    public bool HdrSupport { get; init; }
    public bool MinimizeToTray { get; init; }
    public string CaptureApi { get; init; } = "DXGI";
    public int QueueTarget { get; init; } = 1;
    public string SyncMode { get; init; } = "DEFAULT";
    public int MaxFrameLatency { get; init; } = 2;
    public string PacingMode => (QueueTarget >= 1 && !string.Equals(SyncMode, "OFF", StringComparison.OrdinalIgnoreCase)) ? "smooth" : "lowlat";
    public string PresetId { get; init; } = "off";
    public int GameProfileCount { get; init; }
}

/// <summary>
/// Native, zero-injection Windows integration for the official Steam Lossless Scaling app.
/// Reads and atomically updates %LocalAppData%\Lossless Scaling\Settings.xml (matching the exact
/// Lossless Scaling v3.x XmlSerializer schema), manages per-game AutoScale profiles, computes
/// optimal VRR/fixed base FPS caps, and launches Lossless Scaling silently minimized to tray.
/// </summary>
public sealed class LosslessScalingService
{
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements, [Out] DISPLAYCONFIG_PATH_INFO[] pathArray, ref uint numModeInfoArrayElements, [Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray, IntPtr currentTopologyId);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO requestPacket);

    private const uint QDC_ONLY_ACTIVE_PATHS = 0x00000002;
    private const uint DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_RATIONAL { public uint Numerator; public uint Denominator; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_SOURCE_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_TARGET_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint outputTechnology;
        public uint rotation;
        public uint scaling;
        public DISPLAYCONFIG_RATIONAL refreshRate;
        public uint scanLineOrdering;
        [MarshalAs(UnmanagedType.Bool)] public bool targetAvailable;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_INFO
    {
        public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
        public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
        public uint flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_MODE_INFO
    {
        public uint infoType;
        public uint id;
        public LUID adapterId;
        public ulong d0, d1, d2, d3, d4, d5; // 48-byte union (blittable, 64 bytes total)
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_DEVICE_INFO_HEADER
    {
        public uint type;
        public uint size;
        public LUID adapterId;
        public uint id;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        public uint value;
        public uint colorEncoding;
        public int bitsPerColorChannel;
    }

    /// <summary>
    /// Detects whether Windows Display HDR (Advanced Color) is currently enabled on any active monitor.
    /// Lossless Scaling's HdrSupport toggle MUST match the monitor's Windows HDR state (even for SDR
    /// browser streams like Amazon Luna), otherwise WGC + mismatched HDR blows out brightness/gamma.
    /// </summary>
    public static bool? DetectWindowsHdrEnabled()
    {
        try
        {
            if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount) != 0 || pathCount == 0)
                return null;
            var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
            var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
            if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0)
                return null;

            bool queriedAny = false;
            for (int i = 0; i < pathCount; i++)
            {
                var info = new DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO
                {
                    header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                    {
                        type = DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO,
                        size = (uint)Marshal.SizeOf<DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO>(),
                        adapterId = paths[i].targetInfo.adapterId,
                        id = paths[i].targetInfo.id,
                    }
                };
                if (DisplayConfigGetDeviceInfo(ref info) == 0)
                {
                    queriedAny = true;
                    // Bit 1 (0x2) = advancedColorEnabled
                    if ((info.value & 0x2u) != 0)
                        return true;
                }
            }
            return queriedAny ? false : null;
        }
        catch
        {
            return null;
        }
    }

    private const int SW_RESTORE = 9;
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    public static int NativeInputStructSize => Marshal.SizeOf<INPUT>();

    private static readonly HashSet<string> IgnoredExeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "unins000.exe", "uninstall.exe", "crashreporter.exe", "crashreportclient.exe",
        "ue4prereqsetup_x64.exe", "ueprereqsetup_x64.exe", "vc_redist.x64.exe",
        "dxsetup.exe", "dotnetfx35.exe", "easyanticheat_eos_setup.exe", "unitycrashhandler64.exe",
    };

    private readonly string _settingsXmlPath;
    private readonly bool _isXmlOverride;
    private string? _cachedExePath;
    private readonly bool? _supportsLsfg4Override;
    private string? _preferredModelOverride;

    public LosslessScalingService(string? settingsXmlOverride = null, string? exePathOverride = null, bool? supportsLsfg4Override = null)
    {
        _isXmlOverride = !string.IsNullOrWhiteSpace(settingsXmlOverride);
        _settingsXmlPath = _isXmlOverride
            ? settingsXmlOverride!
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Lossless Scaling",
                "Settings.xml");
        if (!string.IsNullOrWhiteSpace(exePathOverride))
            _cachedExePath = exePathOverride;
        _supportsLsfg4Override = supportsLsfg4Override;
    }

    public (string AppVersion, bool SupportsLsfg4) DetectInstalledAppVersion(string? exePath = null)
    {
        if (_supportsLsfg4Override.HasValue)
            return (_supportsLsfg4Override.Value ? "3.3" : "3.1", _supportsLsfg4Override.Value);
        string exe = !string.IsNullOrWhiteSpace(exePath) ? exePath : FindExePath();
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
            return ("", false);
        try
        {
            var vi = FileVersionInfo.GetVersionInfo(exe);
            string raw = !string.IsNullOrWhiteSpace(vi.ProductVersion) ? vi.ProductVersion : (vi.FileVersion ?? "");
            var m = Regex.Match(raw, @"(\d+)\.(\d+)");
            if (m.Success && int.TryParse(m.Groups[1].Value, out int maj) && int.TryParse(m.Groups[2].Value, out int min))
                return ($"{maj}.{min}", maj > 3 || (maj == 3 && min >= 3));
        }
        catch { }
        return ("", false);
    }

    public string ResolvePreferredModel(string? currentFrameGenType = null, string? explicitModel = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitModel))
        {
            string norm = explicitModel.Trim().ToUpperInvariant();
            if (norm is "LSFG4" or "4.0" or "LSFG-4.0") return "LSFG4";
            if (norm is "LSFG3" or "3.1" or "LSFG-3.1") return "LSFG3";
        }
        if (string.Equals(currentFrameGenType, "LSFG4", StringComparison.OrdinalIgnoreCase)) return "LSFG4";
        if (string.Equals(currentFrameGenType, "LSFG3", StringComparison.OrdinalIgnoreCase)) return "LSFG3";
        if (!string.IsNullOrWhiteSpace(_preferredModelOverride)) return _preferredModelOverride;
        return DetectInstalledAppVersion().SupportsLsfg4 ? "LSFG4" : "LSFG3";
    }

    public string SettingsXmlPath => _settingsXmlPath;

    public string FindExePath()
    {
        if (!string.IsNullOrWhiteSpace(_cachedExePath) && File.Exists(_cachedExePath))
            return _cachedExePath;

        var candidates = new List<string>();
        try
        {
            string? steamPath =
                Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null)?.ToString() ??
                Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null)?.ToString();
            if (!string.IsNullOrWhiteSpace(steamPath))
            {
                string norm = steamPath.Replace('/', '\\');
                candidates.Add(Path.Combine(norm, "steamapps", "common", "Lossless Scaling", "LosslessScaling.exe"));
                string vdf = Path.Combine(norm, "steamapps", "libraryfolders.vdf");
                if (File.Exists(vdf))
                {
                    string txt = File.ReadAllText(vdf);
                    foreach (Match m in Regex.Matches(txt, "\"path\"\\s+\"([^\"]+)\""))
                    {
                        string lib = m.Groups[1].Value.Replace("\\\\", "\\");
                        candidates.Add(Path.Combine(lib, "steamapps", "common", "Lossless Scaling", "LosslessScaling.exe"));
                    }
                }
            }
        }
        catch { }

        candidates.Add(@"C:\Program Files (x86)\Steam\steamapps\common\Lossless Scaling\LosslessScaling.exe");
        candidates.Add(@"C:\Program Files\Steam\steamapps\common\Lossless Scaling\LosslessScaling.exe");
        candidates.Add(@"D:\SteamLibrary\steamapps\common\Lossless Scaling\LosslessScaling.exe");
        candidates.Add(@"E:\SteamLibrary\steamapps\common\Lossless Scaling\LosslessScaling.exe");

        foreach (string c in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (File.Exists(c))
                {
                    _cachedExePath = c;
                    return c;
                }
            }
            catch { }
        }
        return "";
    }

    public static bool IsProcessRunning()
    {
        try
        {
            var procs = Process.GetProcessesByName("LosslessScaling");
            bool any = procs.Length > 0;
            foreach (var p in procs) { try { p.Dispose(); } catch { } }
            return any;
        }
        catch { return false; }
    }

    /// <summary>
    /// Computes the ideal base FPS cap for fixed LSFG multiplication on a given monitor refresh rate.
    /// Leaves VRR headroom (Hz - 3) and ensures the base framerate stays comfortable (>= 40 FPS).
    /// </summary>
    public static int ComputeRecommendedBaseFpsCap(int monitorHz, int multiplier)
    {
        int hz = Math.Clamp(monitorHz > 0 ? monitorHz : 120, 60, 500);
        int mult = Math.Clamp(multiplier, 2, 4);
        int targetOut = Math.Max(60, hz - 3);
        int rawBase = targetOut / mult;
        // Snap cleanly to common silky-smooth pacing targets when very close (e.g. 58..61 -> 60)
        if (rawBase is >= 58 and <= 61 && mult * 60 <= hz) return 60;
        if (rawBase is >= 70 and <= 73 && mult * 72 <= hz) return 72;
        return Math.Clamp(rawBase, 40, 180);
    }

    public static int ParseMultiplier(string? lsfgMode) => (lsfgMode ?? "").Trim().ToLowerInvariant() switch
    {
        "2x" => 2,
        "3x" => 3,
        "4x" => 4,
        _ => 0,
    };

    public static bool IsActiveMode(string? lsfgMode)
    {
        string m = (lsfgMode ?? "").Trim().ToLowerInvariant();
        return m is "2x" or "3x" or "4x" or "adaptive";
    }

    /// <summary>
    /// Converts a Windows file path (e.g. lowercase steam registry paths like c:\program files (x86)\...)
    /// to its exact on-disk filesystem casing so Lossless Scaling's AutoScale path matcher always hits.
    /// </summary>
    public static string CanonicalizePathCase(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        try
        {
            string full = Path.GetFullPath(path);
            if (!File.Exists(full) && !Directory.Exists(full))
                return path;

            string root = Path.GetPathRoot(full) ?? "";
            if (root.Length >= 2 && root[1] == ':')
                root = char.ToUpperInvariant(root[0]) + root[1..];

            string rel = full[root.Length..];
            string[] parts = rel.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            string cur = root;
            foreach (string part in parts)
            {
                if (!Directory.Exists(cur))
                {
                    cur = Path.Combine(cur, part);
                    continue;
                }
                string? matched = null;
                try
                {
                    matched = Directory.EnumerateFileSystemEntries(cur, part).FirstOrDefault();
                }
                catch { }
                cur = !string.IsNullOrEmpty(matched) ? matched : Path.Combine(cur, part);
            }
            return cur;
        }
        catch
        {
            return path;
        }
    }

    /// <summary>
    /// Resolves the best full .exe path inside a game's install directory (preferring exact hint,
    /// then *Shipping*.exe, then largest non-redist .exe) so Lossless Scaling's AutoScale filter always hits.
    /// </summary>
    public static string DiscoverPrimaryGameExe(string? installDir, string? hintExeOrName)
    {
        string hint = (hintExeOrName ?? "").Trim();
        if (!string.IsNullOrWhiteSpace(installDir) && Directory.Exists(installDir))
        {
            if (hint.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                string direct = Path.Combine(installDir, hint);
                if (File.Exists(direct)) return CanonicalizePathCase(direct);
                try
                {
                    var exact = Directory.EnumerateFiles(installDir, hint, SearchOption.AllDirectories).FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(exact)) return CanonicalizePathCase(exact);
                }
                catch { }
            }

            try
            {
                var exes = new List<FileInfo>();
                void Scan(string dir, int depth)
                {
                    if (depth > 3) return;
                    foreach (var f in Directory.EnumerateFiles(dir, "*.exe"))
                    {
                        string fn = Path.GetFileName(f);
                        if (IgnoredExeNames.Contains(fn)) continue;
                        try { exes.Add(new FileInfo(f)); } catch { }
                    }
                    if (depth < 3)
                    {
                        foreach (var sub in Directory.EnumerateDirectories(dir))
                        {
                            string sn = Path.GetFileName(sub);
                            if (sn.Equals("_CommonRedist", StringComparison.OrdinalIgnoreCase) ||
                                sn.Equals("Redist", StringComparison.OrdinalIgnoreCase)) continue;
                            Scan(sub, depth + 1);
                        }
                    }
                }
                Scan(installDir, 0);
                var best = exes
                    .OrderByDescending(f => f.Name.Contains("Shipping", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                    .ThenByDescending(f => f.Length)
                    .FirstOrDefault();
                if (best != null) return CanonicalizePathCase(best.FullName);
            }
            catch { }
        }
        return CanonicalizePathCase(hint);
    }

    public WindowsLsfgStatus GetStatus()
    {
        string exe = FindExePath();
        bool hasXml = File.Exists(_settingsXmlPath);
        bool installed = !string.IsNullOrEmpty(exe) || hasXml;
        bool running = installed && IsProcessRunning();
        var (appVer, supportsLsfg4) = DetectInstalledAppVersion(exe);

        if (!installed)
        {
            return new WindowsLsfgStatus
            {
                Installed = false,
                IsRunning = false,
                SettingsXmlPath = _settingsXmlPath,
            };
        }

        string fg = "Off";
        string mode = "FIXED";
        int mult = 2;
        int target = Math.Max(60, NvidiaDrsService.GetMonitorMaxHz() - 3);
        int flow = 75;
        bool perf = true;
        bool gsync = true;
        bool hdr = false;
        bool minTray = false;
        string capApi = "DXGI";
        int queueTarget = 1;
        string syncMode = "DEFAULT";
        int maxFrameLatency = 2;
        int customCount = 0;

        if (hasXml)
        {
            try
            {
                var doc = XDocument.Load(_settingsXmlPath);
                var root = doc.Root;
                if (root != null)
                {
                    minTray = ReadBool(root, "MinimizeToTray", false);
                    var profiles = root.Element("GameProfiles")?.Elements("Profile").ToList() ?? new List<XElement>();
                    customCount = profiles.Count(p => !string.Equals(ReadStr(p, "Title", ""), "Default", StringComparison.OrdinalIgnoreCase));
                    var def = profiles.FirstOrDefault(p => string.Equals(ReadStr(p, "Title", ""), "Default", StringComparison.OrdinalIgnoreCase))
                              ?? profiles.FirstOrDefault();
                    if (def != null)
                    {
                        fg = ReadStr(def, "FrameGeneration", "Off");
                        mode = ReadStr(def, "LSFG3Mode1", "FIXED").ToUpperInvariant();
                        mult = Math.Clamp(ReadInt(def, "LSFG3Multiplier", 2), 2, 4);
                        target = Math.Clamp(ReadInt(def, "LSFG3Target", target), 30, 500);
                        flow = Math.Clamp(ReadInt(def, "LSFGFlowScale", 75), 25, 100);
                        perf = string.Equals(ReadStr(def, "LSFGSize", "PERFORMANCE"), "PERFORMANCE", StringComparison.OrdinalIgnoreCase);
                        gsync = ReadBool(def, "GsyncSupport", true);
                        hdr = ReadBool(def, "HdrSupport", false);
                        capApi = ReadStr(def, "CaptureApi", "DXGI");
                        queueTarget = Math.Clamp(ReadInt(def, "QueueTarget", 1), 0, 2);
                        syncMode = ReadStr(def, "SyncMode", "DEFAULT").ToUpperInvariant();
                        maxFrameLatency = Math.Clamp(ReadInt(def, "MaxFrameLatency", 2), 1, 10);
                    }
                }
            }
            catch { }
        }

        bool enabled = !string.Equals(fg, "Off", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(fg);
        string preferredModel = ResolvePreferredModel(fg);
        bool isLsfg4 = string.Equals(fg, "LSFG4", StringComparison.OrdinalIgnoreCase);
        string preset = !enabled ? "off"
            : mode == "ADAPTIVE" ? "adaptive"
            : (mult == 2 && flow == 75 && (isLsfg4 || perf)) ? "smooth"
            : (mult == 2 && flow == 100 && (isLsfg4 || !perf)) ? "crisp"
            : (mult == 3 && flow == 65 && (isLsfg4 || perf)) ? "vrr"
            : "custom";

        return new WindowsLsfgStatus
        {
            Installed = true,
            IsRunning = running,
            ExePath = exe,
            AppVersion = appVer,
            SupportsLsfg4 = supportsLsfg4 || isLsfg4,
            SettingsXmlPath = _settingsXmlPath,
            HasSettingsXml = hasXml,
            Enabled = enabled,
            FrameGenType = fg,
            PreferredModel = preferredModel,
            Mode = mode,
            Multiplier = mult,
            AdaptiveTargetFps = target,
            FlowScale = flow,
            PerformanceMode = perf,
            GsyncSupport = gsync,
            HdrSupport = hdr,
            MinimizeToTray = minTray,
            CaptureApi = capApi,
            QueueTarget = queueTarget,
            SyncMode = syncMode,
            MaxFrameLatency = maxFrameLatency,
            PresetId = preset,
            GameProfileCount = customCount,
        };
    }

    public (bool Ok, string Message) ApplyPreset(string presetId, int monitorHz = 0, bool reloadIfRunning = false, string? model = null)
    {
        int hz = monitorHz > 0 ? monitorHz : NvidiaDrsService.GetMonitorMaxHz();
        int adaptiveTarget = Math.Max(60, hz - 3);
        string activeModel = ResolvePreferredModel(GetStatus().FrameGenType, model);
        bool isLsfg4 = activeModel == "LSFG4";
        // Performance Mode (LSFGSize=PERFORMANCE) only exists in LSFG 3.1 — keep BALANCED on LSFG 4.0
        bool usePerf = !isLsfg4;
        string mLbl = isLsfg4 ? "LSFG 4.0" : "LSFG 3.1";
        string pid = (presetId ?? "").Trim().ToLowerInvariant();
        return pid switch
        {
            "off" => UpdateDefaultProfile(enabled: false, reloadIfRunning: reloadIfRunning, stopWhenDisabled: true, label: "LSFG Off"),
            "smooth" => UpdateDefaultProfile(enabled: true, model: activeModel, mode: "FIXED", multiplier: 2, flowScale: 75, performanceMode: usePerf, gsyncSupport: true, minimizeToTray: true, drawFps: false, reloadIfRunning: reloadIfRunning, label: $"{mLbl} Smooth 2× (75% Flow · G-Sync)"),
            "crisp" => UpdateDefaultProfile(enabled: true, model: activeModel, mode: "FIXED", multiplier: 2, flowScale: 100, performanceMode: false, gsyncSupport: true, minimizeToTray: true, drawFps: false, reloadIfRunning: reloadIfRunning, label: $"{mLbl} Crisp 2× (100% Flow · G-Sync)"),
            "vrr" => UpdateDefaultProfile(enabled: true, model: activeModel, mode: "FIXED", multiplier: 3, flowScale: 65, performanceMode: usePerf, gsyncSupport: true, minimizeToTray: true, drawFps: false, reloadIfRunning: reloadIfRunning, label: $"{mLbl} VRR 3× (65% Flow · G-Sync)"),
            "adaptive" => UpdateDefaultProfile(enabled: true, model: activeModel, mode: "ADAPTIVE", adaptiveTargetFps: adaptiveTarget, flowScale: 75, performanceMode: usePerf, gsyncSupport: true, minimizeToTray: true, drawFps: false, reloadIfRunning: reloadIfRunning, label: $"{mLbl} Adaptive ({adaptiveTarget} FPS target)"),
            _ => (false, $"Unknown LSFG preset: {presetId}"),
        };
    }

    /// <summary>
    /// Configures Fixed (2×/3×/4×) or Adaptive (custom Target FPS) mode on the Default profile
    /// WITHOUT turning global LSFG On if it is currently Off.
    /// </summary>
    public (bool Ok, string Message) SetFrameGenMode(
        string mode,
        int? multiplier = null,
        int? adaptiveTargetFps = null,
        bool reloadIfRunning = false)
    {
        try
        {
            string normMode = string.Equals(mode?.Trim(), "ADAPTIVE", StringComparison.OrdinalIgnoreCase) ? "ADAPTIVE" : "FIXED";
            var doc = LoadOrCreateDocument();
            var root = doc.Root!;
            var profilesEl = root.Element("GameProfiles") ?? new XElement("GameProfiles");
            if (profilesEl.Parent == null) root.Add(profilesEl);
            var def = profilesEl.Elements("Profile")
                .FirstOrDefault(p => string.Equals(ReadStr(p, "Title", ""), "Default", StringComparison.OrdinalIgnoreCase));
            if (def == null)
            {
                def = CreateDefaultProfileElement();
                profilesEl.AddFirst(def);
            }

            SetElement(def, "LSFG3Mode1", normMode);
            if (multiplier.HasValue)
                SetElement(def, "LSFG3Multiplier", Math.Clamp(multiplier.Value, 2, 4).ToString());
            if (adaptiveTargetFps.HasValue)
                SetElement(def, "LSFG3Target", Math.Clamp(adaptiveTargetFps.Value, 30, 500).ToString());

            SaveDocumentAtomically(doc);

            string reloadNote = "";
            if (reloadIfRunning && !_isXmlOverride && IsProcessRunning())
            {
                var rel = ReloadMinimized();
                if (rel.Ok) reloadNote = " (reloaded in tray)";
            }

            bool isEnabled = !string.Equals(ReadStr(def, "FrameGeneration", "Off"), "Off", StringComparison.OrdinalIgnoreCase);
            int curMult = Math.Clamp(ReadInt(def, "LSFG3Multiplier", 2), 2, 4);
            int curTarget = Math.Clamp(ReadInt(def, "LSFG3Target", 120), 30, 500);
            string desc = normMode == "ADAPTIVE" ? $"Adaptive ({curTarget} FPS target)" : $"Fixed {curMult}×";
            string offNote = isEnabled ? "" : " (LSFG stays Off until Scale 5s)";
            return (true, $"LSFG Mode → {desc}{offNote}{reloadNote}");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to set LSFG mode: {ex.Message}");
        }
    }

    /// <summary>
    /// Enables Default FrameGeneration using the user's already-configured Mode (Fixed 2×/3× or Adaptive Target FPS),
    /// Flow Scale, Capture API, Pacing, and HDR settings without overwriting them.
    /// </summary>
    public (bool Ok, string Message) EnableDefaultWithCurrentTuning(bool reloadIfRunning = false)
    {
        try
        {
            var doc = LoadOrCreateDocument();
            var root = doc.Root!;
            SetElement(root, "MinimizeToTray", "true");
            SetElement(root, "CloseToTray", "true");

            var profilesEl = root.Element("GameProfiles") ?? new XElement("GameProfiles");
            if (profilesEl.Parent == null) root.Add(profilesEl);
            var def = profilesEl.Elements("Profile")
                .FirstOrDefault(p => string.Equals(ReadStr(p, "Title", ""), "Default", StringComparison.OrdinalIgnoreCase));
            if (def == null)
            {
                def = CreateDefaultProfileElement();
                profilesEl.AddFirst(def);
            }

            string activeModel = ResolvePreferredModel(ReadStr(def, "FrameGeneration", "Off"));
            ApplyFieldsToProfile(
                def,
                enabled: true,
                model: activeModel,
                mode: null,
                multiplier: null,
                adaptiveTargetFps: null,
                flowScale: null,
                performanceMode: activeModel == "LSFG4" ? false : null,
                gsyncSupport: null,
                hdrSupport: null,
                drawFps: false);

            SaveDocumentAtomically(doc);

            string reloadNote = "";
            if (reloadIfRunning && !_isXmlOverride && IsProcessRunning())
            {
                var rel = ReloadMinimized();
                if (rel.Ok) reloadNote = " (reloaded in tray)";
            }

            string mLbl = activeModel == "LSFG4" ? "LSFG 4.0" : "LSFG 3.1";
            string curMode = ReadStr(def, "LSFG3Mode1", "FIXED").ToUpperInvariant();
            int curMult = Math.Clamp(ReadInt(def, "LSFG3Multiplier", 2), 2, 4);
            int curTarget = Math.Clamp(ReadInt(def, "LSFG3Target", 120), 30, 500);
            string desc = curMode == "ADAPTIVE" ? $"Adaptive {curTarget} FPS" : $"Fixed {curMult}×";
            return (true, $"{mLbl} {desc} enabled{reloadNote}");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to enable Lossless Scaling: {ex.Message}");
        }
    }

    /// <summary>
    /// Tunes the Default profile specifically for Cloud Gaming &amp; Browser video streams
    /// (Amazon Luna, GeForce NOW, Xbox Cloud Gaming):
    /// WGC capture (clean Chromium MPO/DComp frames), LSFG 4.0 (or 3.1 Balanced), preserves Adaptive + Target FPS
    /// if selected (or defaults to Fixed 2×), 75% Flow Scale, HDR Support matched to Windows Display HDR,
    /// QueueTarget 1 + SyncMode DEFAULT, G-Sync On, MaxFrameLatency 1, ScalingType Off, DrawFps Off.
    /// Does NOT touch per-game AutoScale profiles and never enables global LSFG unless enableActive=true.
    /// When preserveUserTuning=true (arming Scale 5s), preserves any manual Mode/Target/Capture/Flow/HDR tweaks.
    /// </summary>
    public (bool Ok, string Message) ApplyCloudBrowserTuning(
        bool enableActive = false,
        bool reloadIfRunning = false,
        bool? hdrSupportOverride = null,
        bool preserveUserTuning = false)
    {
        try
        {
            var doc = LoadOrCreateDocument();
            var root = doc.Root!;
            SetElement(root, "MinimizeToTray", "true");
            SetElement(root, "CloseToTray", "true");

            var profilesEl = root.Element("GameProfiles") ?? new XElement("GameProfiles");
            if (profilesEl.Parent == null) root.Add(profilesEl);
            var def = profilesEl.Elements("Profile")
                .FirstOrDefault(p => string.Equals(ReadStr(p, "Title", ""), "Default", StringComparison.OrdinalIgnoreCase));
            if (def == null)
            {
                def = CreateDefaultProfileElement();
                profilesEl.AddFirst(def);
            }

            string currentFg = ReadStr(def, "FrameGeneration", "Off");
            bool currentlyEnabled = !string.Equals(currentFg, "Off", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(currentFg);
            string preferredModel = DetectInstalledAppVersion().SupportsLsfg4 ? "LSFG4" : ResolvePreferredModel(currentFg);
            _preferredModelOverride = preferredModel;

            string curMode = ReadStr(def, "LSFG3Mode1", "FIXED").ToUpperInvariant();
            bool keepAdaptive = curMode == "ADAPTIVE";

            bool? targetHdr = preserveUserTuning
                ? hdrSupportOverride
                : (hdrSupportOverride ?? (_isXmlOverride ? null : DetectWindowsHdrEnabled()));

            ApplyFieldsToProfile(
                def,
                enabled: enableActive ? true : (currentlyEnabled ? true : null),
                model: preferredModel,
                mode: (preserveUserTuning || keepAdaptive) ? null : "FIXED",
                multiplier: (preserveUserTuning || keepAdaptive) ? null : 2,
                adaptiveTargetFps: null,
                flowScale: preserveUserTuning ? null : 75,
                performanceMode: false,
                gsyncSupport: preserveUserTuning ? null : true,
                hdrSupport: targetHdr,
                drawFps: false);

            SetElement(def, "ScalingType", "Off");
            if (!preserveUserTuning)
            {
                SetElement(def, "CaptureApi", "WGC");
                SetElement(def, "QueueTarget", "1");
                SetElement(def, "SyncMode", "DEFAULT");
            }
            SetElement(def, "MaxFrameLatency", "1");

            SaveDocumentAtomically(doc);

            string reloadNote = "";
            if (reloadIfRunning && !_isXmlOverride && IsProcessRunning())
            {
                var rel = ReloadMinimized();
                if (rel.Ok) reloadNote = " (reloaded in tray)";
            }

            bool finalHdr = ReadBool(def, "HdrSupport", false);
            string finalCap = ReadStr(def, "CaptureApi", "WGC");
            int finalFlow = Math.Clamp(ReadInt(def, "LSFGFlowScale", 75), 25, 100);
            string finalMode = ReadStr(def, "LSFG3Mode1", "FIXED").ToUpperInvariant();
            int finalMult = Math.Clamp(ReadInt(def, "LSFG3Multiplier", 2), 2, 4);
            int finalTarget = Math.Clamp(ReadInt(def, "LSFG3Target", 120), 30, 500);
            string modeLbl = finalMode == "ADAPTIVE" ? $"Adaptive {finalTarget}" : $"{finalMult}×";
            string mLbl = preferredModel == "LSFG4" ? "LSFG 4.0" : "LSFG 3.1";
            string hdrLbl = finalHdr ? "HDR On" : "HDR Off";
            string stateNote = (!enableActive && !currentlyEnabled) ? " (LSFG stays Off until Scale 5s)" : "";
            return (true, $"Cloud / Browser Tuning · {finalCap} · {mLbl} · {modeLbl} · {finalFlow}% Flow · {hdrLbl} · Lat 1{stateNote}{reloadNote}");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to apply Cloud / Browser LSFG tuning: {ex.Message}");
        }
    }

    public (bool Ok, string Message) SetModel(string model, bool reloadIfRunning = false)
    {
        string targetModel = ResolvePreferredModel(explicitModel: model);
        _preferredModelOverride = targetModel;
        bool isLsfg4 = targetModel == "LSFG4";
        string mLbl = isLsfg4 ? "LSFG 4.0" : "LSFG 3.1";
        bool currentlyEnabled = GetStatus().Enabled;
        // Preserve Off state: changing the model (4.0 / 3.1) updates active per-game profiles and preference
        // without turning Default LSFG on globally! Also clear 3.1-only Perf Mode when switching to LSFG 4.0.
        return UpdateDefaultProfile(
            enabled: currentlyEnabled ? true : null,
            model: targetModel,
            performanceMode: isLsfg4 ? false : null,
            reloadIfRunning: reloadIfRunning,
            label: currentlyEnabled ? $"Frame Gen Model → {mLbl}" : $"Preferred Model → {mLbl} (LSFG stays Off)");
    }

    public (bool Ok, string Message) SetCaptureApi(string captureApi, bool reloadIfRunning = false)
    {
        string api = string.Equals(captureApi?.Trim(), "WGC", StringComparison.OrdinalIgnoreCase) ? "WGC" : "DXGI";
        try
        {
            var doc = LoadOrCreateDocument();
            var root = doc.Root!;
            var profilesEl = root.Element("GameProfiles") ?? new XElement("GameProfiles");
            if (profilesEl.Parent == null) root.Add(profilesEl);
            if (!profilesEl.Elements("Profile").Any())
                profilesEl.Add(CreateDefaultProfileElement());

            foreach (var p in profilesEl.Elements("Profile"))
            {
                SetElement(p, "CaptureApi", api);
                if (api == "WGC")
                {
                    int curQ = ReadInt(p, "QueueTarget", -1);
                    if (curQ < 0 || curQ > 1)
                        SetElement(p, "QueueTarget", "1");
                }
            }
            SaveDocumentAtomically(doc);

            string reloadNote = "";
            if (reloadIfRunning && IsProcessRunning())
            {
                var rel = ReloadMinimized();
                if (rel.Ok) reloadNote = " (reloaded in tray)";
            }
            return (true, $"Lossless Scaling Capture API → {api}{reloadNote}");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to set Capture API: {ex.Message}");
        }
    }

    /// <summary>
    /// Switches frame pacing across Default and all per-game profiles:
    /// "smooth" = QueueTarget 1 + SyncMode DEFAULT (best for UE5 / VRR smoothness);
    /// "lowlat" = QueueTarget 0 + SyncMode OFF (lowest latency when base FPS is rock-solid).
    /// </summary>
    public (bool Ok, string Message) SetPacingMode(string pacingMode, bool reloadIfRunning = false)
    {
        bool smooth = !string.Equals(pacingMode?.Trim(), "lowlat", StringComparison.OrdinalIgnoreCase);
        try
        {
            var doc = LoadOrCreateDocument();
            var root = doc.Root!;
            var profilesEl = root.Element("GameProfiles") ?? new XElement("GameProfiles");
            if (profilesEl.Parent == null) root.Add(profilesEl);
            if (!profilesEl.Elements("Profile").Any())
                profilesEl.Add(CreateDefaultProfileElement());

            int customSynced = 0;
            foreach (var p in profilesEl.Elements("Profile"))
            {
                SetElement(p, "QueueTarget", smooth ? "1" : "0");
                SetElement(p, "SyncMode", smooth ? "DEFAULT" : "OFF");
                if (!string.Equals(ReadStr(p, "Title", ""), "Default", StringComparison.OrdinalIgnoreCase))
                    customSynced++;
            }
            SaveDocumentAtomically(doc);

            string reloadNote = "";
            if (reloadIfRunning && IsProcessRunning())
            {
                var rel = ReloadMinimized();
                if (rel.Ok) reloadNote = " (reloaded in tray)";
            }
            string syncNote = customSynced > 0 ? $" (+{customSynced} game profile{(customSynced == 1 ? "" : "s")})" : "";
            string desc = smooth ? "Smooth (Queue 1 · VSync Default)" : "Low-Latency (Queue 0 · Allow Tearing)";
            return (true, $"LSFG Pacing → {desc}{syncNote}{reloadNote}");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to set Pacing mode: {ex.Message}");
        }
    }

    public (bool Ok, string Message) UpdateDefaultProfile(
        bool? enabled = null,
        string? model = null,
        string? mode = null,
        int? multiplier = null,
        int? adaptiveTargetFps = null,
        int? flowScale = null,
        bool? performanceMode = null,
        bool? gsyncSupport = null,
        bool? hdrSupport = null,
        bool? minimizeToTray = null,
        bool? drawFps = null,
        bool reloadIfRunning = false,
        bool stopWhenDisabled = false,
        string? label = null)
    {
        try
        {
            var doc = LoadOrCreateDocument();
            var root = doc.Root!;
            if (minimizeToTray.HasValue)
            {
                SetElement(root, "MinimizeToTray", minimizeToTray.Value ? "true" : "false");
                SetElement(root, "CloseToTray", minimizeToTray.Value ? "true" : "false");
            }

            var profilesEl = root.Element("GameProfiles") ?? new XElement("GameProfiles");
            if (profilesEl.Parent == null) root.Add(profilesEl);
            var def = profilesEl.Elements("Profile")
                .FirstOrDefault(p => string.Equals(ReadStr(p, "Title", ""), "Default", StringComparison.OrdinalIgnoreCase));
            if (def == null)
            {
                def = CreateDefaultProfileElement();
                profilesEl.AddFirst(def);
            }

            string resolvedModel = ResolvePreferredModel(ReadStr(def, "FrameGeneration", "Off"), model);
            ApplyFieldsToProfile(def, enabled, resolvedModel, mode, multiplier, adaptiveTargetFps, flowScale, performanceMode, gsyncSupport, hdrSupport, drawFps);

            // Propagate global tuning knobs (Model, Flow, Perf, G-Sync, HDR, DrawFps) AND global On/Off state to existing
            // per-game AutoScale profiles:
            // - Global Off pauses AutoScale=false on all per-game profiles (preserving their per-game FrameGeneration/Multiplier
            //   so turning an active preset back ON seamlessly restores them without re-enabling games explicitly set to Off).
            // - Global On restores AutoScale=true on per-game profiles whose FrameGeneration != "Off".
            bool hasGlobalKnob = enabled.HasValue || model != null || flowScale.HasValue || performanceMode.HasValue || gsyncSupport.HasValue || hdrSupport.HasValue || drawFps.HasValue;
            int customSynced = 0;
            if (hasGlobalKnob)
            {
                foreach (var p in profilesEl.Elements("Profile"))
                {
                    if (ReferenceEquals(p, def) || string.Equals(ReadStr(p, "Title", ""), "Default", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string existingFg = ReadStr(p, "FrameGeneration", "Off");
                    bool pActive = !string.Equals(existingFg, "Off", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(existingFg);

                    if (enabled == false)
                    {
                        SetElement(p, "AutoScale", "false");
                    }
                    else if (enabled == true && pActive && !string.IsNullOrWhiteSpace(ReadStr(p, "Path", "")))
                    {
                        SetElement(p, "AutoScale", "true");
                    }

                    ApplyFieldsToProfile(
                        p,
                        enabled: (model != null && pActive) ? true : null,
                        model: model != null ? resolvedModel : null,
                        mode: null,
                        multiplier: null,
                        adaptiveTargetFps: null,
                        flowScale: flowScale,
                        performanceMode: performanceMode,
                        gsyncSupport: gsyncSupport,
                        hdrSupport: hdrSupport,
                        drawFps: drawFps);
                    customSynced++;
                }
            }

            SaveDocumentAtomically(doc);

            string reloadNote = "";
            if (enabled == false && stopWhenDisabled && !_isXmlOverride && IsProcessRunning())
            {
                // Immediately stop active scaling overlay & LS FPS counter (zero impact on the running game!)
                KillRunningInstances();
                reloadNote = " (stopped active overlay)";
            }
            else if (reloadIfRunning && !_isXmlOverride && IsProcessRunning())
            {
                var rel = ReloadMinimized();
                if (rel.Ok) reloadNote = " (reloaded in tray)";
            }
            string syncNote = customSynced > 0 ? $" · synced {customSynced} game profile{(customSynced == 1 ? "" : "s")}" : "";

            return (true, $"{label ?? "Lossless Scaling updated"}{syncNote}{reloadNote}");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to update Lossless Scaling Settings.xml: {ex.Message}");
        }
    }

    /// <summary>
    /// Creates, updates, or removes an AutoScale per-game Profile inside Lossless Scaling's Settings.xml.
    /// Clones the user's Default profile so GPU, CaptureApi, Cursor &amp; Display settings stay intact.
    /// </summary>
    public (bool Ok, string Message) SyncPerGameProfile(
        string gameTitle,
        string exePathOrName,
        string lsfgMode,
        int? flowScale = null,
        bool? performanceMode = null,
        int monitorHz = 0,
        bool reloadIfRunning = false)
    {
        if (string.IsNullOrWhiteSpace(gameTitle) || string.IsNullOrWhiteSpace(exePathOrName))
            return (false, "Missing game title or executable path.");

        try
        {
            var doc = LoadOrCreateDocument();
            var root = doc.Root!;
            var profilesEl = root.Element("GameProfiles") ?? new XElement("GameProfiles");
            if (profilesEl.Parent == null) root.Add(profilesEl);

            var def = profilesEl.Elements("Profile")
                .FirstOrDefault(p => string.Equals(ReadStr(p, "Title", ""), "Default", StringComparison.OrdinalIgnoreCase));
            if (def == null)
            {
                def = CreateDefaultProfileElement();
                profilesEl.AddFirst(def);
            }

            string targetExeName = Path.GetFileName(exePathOrName);
            var existing = profilesEl.Elements("Profile").FirstOrDefault(p =>
            {
                string t = ReadStr(p, "Title", "");
                if (string.Equals(t, "Default", StringComparison.OrdinalIgnoreCase)) return false;
                string pathVal = ReadStr(p, "Path", "");
                if (!string.IsNullOrWhiteSpace(pathVal) &&
                    (string.Equals(pathVal, exePathOrName, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(Path.GetFileName(pathVal), targetExeName, StringComparison.OrdinalIgnoreCase)))
                    return true;
                return string.Equals(t, gameTitle, StringComparison.OrdinalIgnoreCase);
            });

            string modeNorm = (lsfgMode ?? "").Trim().ToLowerInvariant();
            if (!IsActiveMode(modeNorm))
            {
                if (existing != null)
                {
                    if (modeNorm == "off")
                    {
                        SetElement(existing, "AutoScale", "false");
                        SetElement(existing, "FrameGeneration", "Off");
                    }
                    else
                    {
                        existing.Remove();
                    }
                    SaveDocumentAtomically(doc);
                }
                if (reloadIfRunning && !_isXmlOverride && IsProcessRunning())
                    KillRunningInstances();
                return (true, $"LSFG disabled for {gameTitle}");
            }

            // Ensure MinimizeToTray so background launches never steal focus from the game!
            SetElement(root, "MinimizeToTray", "true");
            SetElement(root, "CloseToTray", "true");

            // Keep global Default FrameGeneration untouched (Off stays Off); only enable LSFG on this game's profile
            string defFg = ReadStr(def, "FrameGeneration", "Off");
            string activeModel = ResolvePreferredModel(defFg);

            var prof = existing ?? new XElement(def);
            if (existing == null)
                profilesEl.Add(prof);

            string canonicalExePath = CanonicalizePathCase(exePathOrName);
            SetElement(prof, "Title", gameTitle);
            SetElement(prof, "Path", canonicalExePath);
            SetElement(prof, "AutoScale", "true");
            SetElement(prof, "AutoScaleDelay", "3");
            // On Windows 11 24H2+ (build >= 26100), WGC + QueueTarget 1 + SyncMode DEFAULT gives smooth VRR pacing for DX12/UE5 games
            if (existing == null && Environment.OSVersion.Version.Build >= 26100)
            {
                SetElement(prof, "CaptureApi", "WGC");
                SetElement(prof, "QueueTarget", "1");
                SetElement(prof, "SyncMode", "DEFAULT");
            }

            int hz = monitorHz > 0 ? monitorHz : NvidiaDrsService.GetMonitorMaxHz();
            bool adaptive = modeNorm == "adaptive";
            int mult = ParseMultiplier(modeNorm);
            if (mult < 2) mult = 2;

            ApplyFieldsToProfile(
                prof,
                enabled: true,
                model: activeModel,
                mode: adaptive ? "ADAPTIVE" : "FIXED",
                multiplier: adaptive ? null : mult,
                adaptiveTargetFps: adaptive ? Math.Max(60, hz - 3) : null,
                flowScale: flowScale,
                performanceMode: activeModel == "LSFG4" ? false : performanceMode,
                gsyncSupport: true,
                hdrSupport: null,
                drawFps: false);

            SaveDocumentAtomically(doc);

            if (reloadIfRunning && !_isXmlOverride && IsProcessRunning())
                ReloadMinimized();

            string mTag = activeModel == "LSFG4" ? "LSFG 4.0" : "LSFG 3.1";
            string desc = adaptive ? $"Adaptive ({Math.Max(60, hz - 3)} FPS)" : $"{mult}× Fixed";
            return (true, $"{mTag} {desc} AutoScale synced for {gameTitle}");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to sync Lossless Scaling profile: {ex.Message}");
        }
    }

    public (bool Ok, string Message) EnsureRunningMinimized()
    {
        if (IsProcessRunning())
            return (true, "Lossless Scaling is already running.");
        return LaunchApp(minimized: true);
    }

    public (bool Ok, string Message) LaunchApp(bool minimized = false)
    {
        string exe = FindExePath();
        if (string.IsNullOrEmpty(exe))
            return (false, "LosslessScaling.exe not found — install Lossless Scaling on Steam.");

        try
        {
            if (!minimized && IsProcessRunning())
            {
                // If already running with a visible/minimized window handle, restore & bring to front cleanly.
                bool restored = false;
                var procs = Process.GetProcessesByName("LosslessScaling");
                foreach (var p in procs)
                {
                    try
                    {
                        if (p.MainWindowHandle != IntPtr.Zero)
                        {
                            ShowWindow(p.MainWindowHandle, SW_RESTORE);
                            SetForegroundWindow(p.MainWindowHandle);
                            restored = true;
                        }
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
                if (restored)
                    return (true, "Lossless Scaling brought to front.");
                // Hidden in tray (hWnd == 0): restart visibly so Open App always shows the GUI
                KillRunningInstances();
            }

            // Update MinimizeToTray in Settings.xml so tray launches stay hidden and "Open App" actually opens visibly!
            try
            {
                if (File.Exists(_settingsXmlPath))
                {
                    var doc = XDocument.Load(_settingsXmlPath);
                    if (doc.Root != null)
                    {
                        bool curMin = ReadBool(doc.Root, "MinimizeToTray", false);
                        if (minimized && !curMin)
                        {
                            SetElement(doc.Root, "MinimizeToTray", "true");
                            SetElement(doc.Root, "CloseToTray", "true");
                            SaveDocumentAtomically(doc);
                        }
                        else if (!minimized && curMin)
                        {
                            SetElement(doc.Root, "MinimizeToTray", "false");
                            SetElement(doc.Root, "CloseToTray", "true");
                            SaveDocumentAtomically(doc);
                        }
                    }
                }
            }
            catch { }

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
                UseShellExecute = true,
                WindowStyle = minimized ? ProcessWindowStyle.Minimized : ProcessWindowStyle.Normal,
            };
            Process.Start(psi);
            WaitForRunningState(wantRunning: true, timeoutMs: 1200);
            return (true, minimized ? "Lossless Scaling launched minimized in tray." : "Lossless Scaling opened.");
        }
        catch (Exception ex)
        {
            return (false, $"Could not start Lossless Scaling: {ex.Message}");
        }
    }

    public (string Key, string Modifiers, string DisplayLabel) ReadConfiguredHotkey()
    {
        string key = "S";
        string mods = "Alt Control";
        try
        {
            if (File.Exists(_settingsXmlPath))
            {
                var doc = XDocument.Load(_settingsXmlPath);
                if (doc.Root != null)
                {
                    string k = ReadStr(doc.Root, "Hotkey", "S").Trim();
                    string m = ReadStr(doc.Root, "HotkeyModifierKeys", "Alt Control").Trim();
                    if (!string.IsNullOrEmpty(k)) key = k;
                    if (!string.IsNullOrEmpty(m)) mods = m;
                }
            }
        }
        catch { }

        var labelParts = new List<string>();
        foreach (string tok in mods.Split(new[] { ' ', ',', '+' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string t = tok.Trim().ToLowerInvariant();
            if (t is "control" or "ctrl" && !labelParts.Contains("Ctrl")) labelParts.Add("Ctrl");
            else if (t == "alt" && !labelParts.Contains("Alt")) labelParts.Add("Alt");
            else if (t == "shift" && !labelParts.Contains("Shift")) labelParts.Add("Shift");
            else if (t is "windows" or "win" && !labelParts.Contains("Win")) labelParts.Add("Win");
        }
        labelParts.Add(key.ToUpperInvariant());
        return (key, mods, string.Join("+", labelParts));
    }

    public static (ushort[] ModifierVks, ushort KeyVk) ParseHotkeyToVirtualKeys(string? keyName, string? modifiers)
    {
        var modList = new List<ushort>();
        foreach (string tok in (modifiers ?? "").Split(new[] { ' ', ',', '+' }, StringSplitOptions.RemoveEmptyEntries))
        {
            ushort mv = tok.Trim().ToLowerInvariant() switch
            {
                "control" or "ctrl" => 0x11, // VK_CONTROL
                "alt" => 0x12,               // VK_MENU
                "shift" => 0x10,             // VK_SHIFT
                "windows" or "win" => 0x5B,  // VK_LWIN
                _ => 0,
            };
            if (mv != 0 && !modList.Contains(mv))
                modList.Add(mv);
        }

        string k = (keyName ?? "").Trim().ToUpperInvariant();
        ushort keyVk = 0;
        if (k.Length == 1 && k[0] >= 'A' && k[0] <= 'Z')
            keyVk = k[0];
        else if (k.Length == 1 && k[0] >= '0' && k[0] <= '9')
            keyVk = k[0];
        else if (k.Length == 2 && k[0] == 'D' && k[1] >= '0' && k[1] <= '9')
            keyVk = k[1];
        else if (k.StartsWith("F", StringComparison.Ordinal) && int.TryParse(k[1..], out int fNum) && fNum is >= 1 and <= 24)
            keyVk = (ushort)(0x6F + fNum);
        else if (k.StartsWith("NUMPAD", StringComparison.Ordinal) && int.TryParse(k[6..], out int np) && np is >= 0 and <= 9)
            keyVk = (ushort)(0x60 + np);
        else
            keyVk = k switch
            {
                "SPACE" => 0x20,
                "TAB" => 0x09,
                "INSERT" => 0x2D,
                "DELETE" => 0x2E,
                "HOME" => 0x24,
                "END" => 0x23,
                "PAGEUP" or "PRIOR" => 0x21,
                "PAGEDOWN" or "NEXT" => 0x22,
                _ => 0,
            };

        return (modList.ToArray(), keyVk);
    }

    /// <summary>
    /// Decides when an active Scale (5s) session should automatically stop Lossless Scaling and reset global LSFG to Off:
    /// - Immediately (after threshold) when the target window/process exits.
    /// - When scaling a cloud-gaming browser tab (e.g. Amazon Luna) and the user closes/leaves the cloud tab.
    /// </summary>
    public static bool ShouldAutoStopScaleSession(
        bool targetWindowAlive,
        bool wasCloudBrowser,
        bool stillCloudGamingTab,
        int consecutiveIdleTicks,
        int idleThresholdTicks = 3)
    {
        if (!targetWindowAlive) return true;
        if (wasCloudBrowser && !stillCloudGamingTab && consecutiveIdleTicks >= idleThresholdTicks) return true;
        return false;
    }

    public static bool IsScaleTargetWindowAlive(IntPtr hWnd, uint pid)
    {
        if (pid > 4 && !GameOptimizerService.IsProcessAlive((int)pid))
            return false;
        if (hWnd != IntPtr.Zero && !IsWindow(hWnd))
            return false;
        return hWnd != IntPtr.Zero || pid > 4;
    }

    public static bool IsScaleTargetStillCloudGaming(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero || !IsWindow(hWnd) || !IsWindowVisible(hWnd) || IsIconic(hWnd))
            return false;
        var sb = new System.Text.StringBuilder(256);
        int len = GetWindowTextW(hWnd, sb, sb.Capacity);
        return len > 0 && FpsMonitorService.IsCloudGamingWindowTitle(sb.ToString(0, len));
    }

    /// <summary>
    /// Ensures global Default LSFG always starts Off when Electron launches (preserving all per-game AutoScale profiles).
    /// Also ensures Lossless Scaling's built-in DrawFps is Off so there is no duplicate FPS overlay.
    /// </summary>
    public bool EnsureDefaultOffOnStartup()
    {
        if (!File.Exists(_settingsXmlPath)) return false;
        var st = GetStatus();
        if (!st.Installed) return false;
        if (st.Enabled)
        {
            StopActiveSessionAndResetGlobal("startup default off");
            return true;
        }
        return false;
    }

    /// <summary>
    /// Stops Lossless Scaling immediately and resets ONLY the Default profile's FrameGeneration back to Off
    /// (preserving all per-game AutoScale profiles intact for future game launches).
    /// </summary>
    public (bool Ok, string Message) StopActiveSessionAndResetGlobal(string? reason = null)
    {
        try
        {
            if (!_isXmlOverride && IsProcessRunning())
                KillRunningInstances();

            if (File.Exists(_settingsXmlPath))
            {
                var doc = LoadOrCreateDocument();
                var def = doc.Root?.Element("GameProfiles")?.Elements("Profile")
                    .FirstOrDefault(p => string.Equals(ReadStr(p, "Title", ""), "Default", StringComparison.OrdinalIgnoreCase));
                if (def != null)
                {
                    bool changed = false;
                    if (!string.Equals(ReadStr(def, "FrameGeneration", "Off"), "Off", StringComparison.OrdinalIgnoreCase))
                    {
                        SetElement(def, "FrameGeneration", "Off");
                        changed = true;
                    }
                    if (ReadBool(def, "DrawFps", false))
                    {
                        SetElement(def, "DrawFps", "false");
                        changed = true;
                    }
                    if (changed)
                        SaveDocumentAtomically(doc);
                }
            }
            string note = string.IsNullOrWhiteSpace(reason) ? "LSFG closed & reset to Off." : $"LSFG auto-closed ({reason}).";
            return (true, note);
        }
        catch (Exception ex)
        {
            return (false, $"Could not stop LSFG session: {ex.Message}");
        }
    }

    /// <summary>
    /// Triggers Lossless Scaling's configured global scale hotkey on the currently focused window
    /// (e.g. Amazon Luna in Brave/Chrome, emulators, or non-Steam games) via Win32 SendInput.
    /// Refuses to trigger if Electron itself still has focus.
    /// </summary>
    public (bool Ok, string Message, IntPtr TargetHwnd, uint TargetPid, bool TargetIsCloudBrowser) TriggerScaleHotkey()
    {
        if (!IsProcessRunning())
            return (false, "Lossless Scaling is not running in the tray.", IntPtr.Zero, 0, false);

        IntPtr fg = GetForegroundWindow();
        uint fgPid = 0;
        bool isCloudBrowser = false;
        if (fg != IntPtr.Zero)
        {
            GetWindowThreadProcessId(fg, out fgPid);
            if (fgPid == (uint)Environment.ProcessId)
                return (false, "Click your browser or game window during the 5s countdown so Electron doesn't scale itself.", IntPtr.Zero, 0, false);
            isCloudBrowser = IsScaleTargetStillCloudGaming(fg);
        }

        var (key, mods, label) = ReadConfiguredHotkey();
        var (modVks, keyVk) = ParseHotkeyToVirtualKeys(key, mods);
        if (keyVk == 0)
            return (false, $"Unsupported Lossless Scaling hotkey '{label}' — press it manually in your game/browser.", fg, fgPid, isCloudBrowser);

        try
        {
            static INPUT MakeKey(ushort vk, bool keyUp) => new()
            {
                type = INPUT_KEYBOARD,
                U = new InputUnion
                {
                    ki = new KEYBDINPUT
                    {
                        wVk = vk,
                        wScan = 0,
                        dwFlags = keyUp ? KEYEVENTF_KEYUP : 0,
                        time = 0,
                        dwExtraInfo = IntPtr.Zero,
                    }
                }
            };

            int cb = Marshal.SizeOf<INPUT>();
            if (modVks.Length > 0)
            {
                var downMods = modVks.Select(v => MakeKey(v, keyUp: false)).ToArray();
                SendInput((uint)downMods.Length, downMods, cb);
                Thread.Sleep(25);
            }

            SendInput(1, new[] { MakeKey(keyVk, keyUp: false) }, cb);
            Thread.Sleep(40);
            SendInput(1, new[] { MakeKey(keyVk, keyUp: true) }, cb);

            if (modVks.Length > 0)
            {
                Thread.Sleep(25);
                var upMods = modVks.Reverse().Select(v => MakeKey(v, keyUp: true)).ToArray();
                SendInput((uint)upMods.Length, upMods, cb);
            }

            return (true, $"Triggered Lossless Scaling ({label}) — will auto-close when you leave the game.", fg, fgPid, isCloudBrowser);
        }
        catch (Exception ex)
        {
            return (false, $"Could not send Lossless Scaling hotkey ({label}): {ex.Message}", fg, fgPid, isCloudBrowser);
        }
    }

    public (bool Ok, string Message) ReloadMinimized()
    {
        try
        {
            KillRunningInstances();
            return LaunchApp(minimized: true);
        }
        catch (Exception ex)
        {
            return (false, $"Reload failed: {ex.Message}");
        }
    }

    public void StopRunningInstances()
    {
        if (_isXmlOverride) return;
        KillRunningInstances();
    }

    private static void KillRunningInstances()
    {
        var procs = Process.GetProcessesByName("LosslessScaling");
        foreach (var p in procs)
        {
            try
            {
                // Kill directly instead of CloseMainWindow so Lossless Scaling does NOT overwrite our newly saved Settings.xml on exit!
                p.Kill(entireProcessTree: false);
                p.WaitForExit(1500);
            }
            catch { }
            finally { try { p.Dispose(); } catch { } }
        }
    }

    private static void WaitForRunningState(bool wantRunning, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (IsProcessRunning() == wantRunning) return;
            Thread.Sleep(50);
        }
    }

    private XDocument LoadOrCreateDocument()
    {
        if (File.Exists(_settingsXmlPath))
        {
            try
            {
                var doc = XDocument.Load(_settingsXmlPath);
                if (doc.Root != null) return doc;
            }
            catch { }
        }
        return new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement("Settings",
                new XElement("MinimizeToTray", "true"),
                new XElement("CloseToTray", "true"),
                new XElement("GameProfiles", CreateDefaultProfileElement())));
    }

    private static XElement CreateDefaultProfileElement() => new("Profile",
        new XElement("Title", "Default"),
        new XElement("AutoScale", "false"),
        new XElement("AutoScaleDelay", "0"),
        new XElement("ScalingMode", "Auto"),
        new XElement("ScalingFitMode", "AspectRatio"),
        new XElement("ScalingType", "Off"),
        new XElement("LSFG3Mode1", "FIXED"),
        new XElement("LSFG3Multiplier", "2"),
        new XElement("LSFG3Target", "120"),
        new XElement("LSFGFlowScale", "75"),
        new XElement("LSFGSize", "PERFORMANCE"),
        new XElement("FrameGeneration", "Off"),
        new XElement("SyncMode", "DEFAULT"),
        new XElement("MaxFrameLatency", "2"),
        new XElement("GsyncSupport", "true"),
        new XElement("HdrSupport", "false"),
        new XElement("DrawFps", "false"),
        new XElement("CaptureApi", "DXGI"),
        new XElement("QueueTarget", "1"));

    private static void ApplyFieldsToProfile(
        XElement prof,
        bool? enabled,
        string? model,
        string? mode,
        int? multiplier,
        int? adaptiveTargetFps,
        int? flowScale,
        bool? performanceMode,
        bool? gsyncSupport,
        bool? hdrSupport,
        bool? drawFps = null)
    {
        if (enabled.HasValue)
        {
            string fgToken = string.Equals(model, "LSFG4", StringComparison.OrdinalIgnoreCase) ? "LSFG4" : "LSFG3";
            SetElement(prof, "FrameGeneration", enabled.Value ? fgToken : "Off");
        }
        if (!string.IsNullOrWhiteSpace(mode))
        {
            string m = mode.Trim().ToUpperInvariant();
            if (m is "FIXED" or "ADAPTIVE")
                SetElement(prof, "LSFG3Mode1", m);
        }
        if (multiplier.HasValue)
            SetElement(prof, "LSFG3Multiplier", Math.Clamp(multiplier.Value, 2, 4).ToString());
        if (adaptiveTargetFps.HasValue)
            SetElement(prof, "LSFG3Target", Math.Clamp(adaptiveTargetFps.Value, 30, 500).ToString());
        if (flowScale.HasValue)
            SetElement(prof, "LSFGFlowScale", Math.Clamp(flowScale.Value, 25, 100).ToString());
        if (performanceMode.HasValue)
            SetElement(prof, "LSFGSize", performanceMode.Value ? "PERFORMANCE" : "BALANCED");
        if (gsyncSupport.HasValue)
            SetElement(prof, "GsyncSupport", gsyncSupport.Value ? "true" : "false");
        if (hdrSupport.HasValue)
            SetElement(prof, "HdrSupport", hdrSupport.Value ? "true" : "false");
        if (drawFps.HasValue)
            SetElement(prof, "DrawFps", drawFps.Value ? "true" : "false");
    }

    private void SaveDocumentAtomically(XDocument doc)
    {
        // Auto-heal any legacy invalid <LSFGSize>DEFAULT</LSFGSize> written by older builds to valid BALANCED enum
        foreach (var el in doc.Descendants("LSFGSize"))
        {
            if (string.Equals(el.Value?.Trim(), "DEFAULT", StringComparison.OrdinalIgnoreCase))
                el.Value = "BALANCED";
        }

        string? dir = Path.GetDirectoryName(_settingsXmlPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        // One-time safety backup of the user's original Lossless Scaling Settings.xml
        string bakPath = _settingsXmlPath + ".electron.bak";
        if (File.Exists(_settingsXmlPath) && !File.Exists(bakPath))
        {
            try { File.Copy(_settingsXmlPath, bakPath, overwrite: false); } catch { }
        }

        string tmpPath = _settingsXmlPath + ".electron.tmp";
        doc.Save(tmpPath);
        File.Move(tmpPath, _settingsXmlPath, overwrite: true);
    }

    private static string ReadStr(XElement parent, string name, string fallback) =>
        parent.Element(name)?.Value?.Trim() is { Length: > 0 } v ? v : fallback;

    private static bool ReadBool(XElement parent, string name, bool fallback) =>
        bool.TryParse(parent.Element(name)?.Value?.Trim(), out bool b) ? b : fallback;

    private static int ReadInt(XElement parent, string name, int fallback) =>
        int.TryParse(parent.Element(name)?.Value?.Trim(), out int n) ? n : fallback;

    private static void SetElement(XElement parent, string name, string value)
    {
        var el = parent.Element(name);
        if (el != null) el.Value = value;
        else parent.Add(new XElement(name, value));
    }
}
