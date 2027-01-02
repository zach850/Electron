using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ElectronLinux.Services;

public sealed class LinuxLsfgStatus
{
    public bool Installed { get; init; }
    public int Version { get; init; } // 1 or 2
    public bool SupportsLsfg4 { get; init; }
    public string Model { get; init; } = "auto"; // auto | lsfg-4.0 | lsfg-3.1
    public bool LibFound { get; init; }
    public bool LayerFound { get; init; }
    public bool DllFound { get; init; }
    public bool WrapperReady { get; init; }
    public bool ConfVersionMismatch { get; init; }
    public bool ActiveInGame { get; init; }
    public string ActiveProcessName { get; init; } = "";
    public bool IsBrowserCloudSession { get; init; }
    public bool IsCloudBrowserRunning { get; init; }
    public string CloudBrowserName { get; init; } = "";
    public string ProfileName { get; init; } = "electron-lsfg";
    public int Multiplier { get; init; } = 1;
    public int FlowScalePct { get; init; } = 75;
    public bool PerformanceMode { get; init; } = true;
    public bool AllowFp16 { get; init; } = true;
    public string PacingMode { get; init; } = "vsync"; // vsync | none
    public bool HdrMode { get; init; }
    public bool OverridePresentMode { get; init; } = true;
    public bool PreserveSwapchain { get; init; }
    public string PresetId { get; init; } = "off";
    public int RegisteredGameCount { get; init; }
    public List<string> Issues { get; init; } = new();
}

/// <summary>
/// Native desktop &amp; handheld Linux lsfg-vk (v1 &amp; v2) engine for Electron.Linux.
/// Manages ~/.config/lsfg-vk/conf.toml losslessly (preserving custom keys like model="lsfg-4.0"),
/// writes ~/lsfg with LSFGVK_PROFILE + LSFGVK_CONFIG + DXVK_HDR sync, auto-registers per-game
/// executables in active_in so Steam/Proton games activate automatically with zero launch-option edits,
/// detects live liblsfg-vk.so hooks via /proc/&lt;pid&gt;/maps, and repairs broken setups in 1 click.
/// </summary>
public sealed class LinuxLsfgService
{
    private readonly string _userHome;
    private readonly string _confPath;
    private readonly string _procRoot;
    private readonly List<string> _libDirs;
    private string _cachedDll = "";
    private bool _browserAutoOffArmed;

    public event Action? BrowserLsfgAutoStopped;

    private static readonly HashSet<string> IgnoredExeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "unins000.exe", "uninstall.exe", "crashreporter.exe", "crashreportclient.exe",
        "ue4prereqsetup_x64.exe", "ueprereqsetup_x64.exe", "vc_redist.x64.exe",
        "dxsetup.exe", "dotnetfx35.exe", "easyanticheat_eos_setup.exe", "unitycrashhandler64.exe",
    };

    public LinuxLsfgService(
        string? userHomeOverride = null,
        string? confPathOverride = null,
        string? procRootOverride = null,
        IEnumerable<string>? libDirsOverride = null)
    {
        _userHome = !string.IsNullOrWhiteSpace(userHomeOverride)
            ? userHomeOverride
            : LinuxEnvironment.GetUserHome();
        _confPath = !string.IsNullOrWhiteSpace(confPathOverride)
            ? confPathOverride
            : Path.Combine(_userHome, ".config", "lsfg-vk", "conf.toml");
        _procRoot = !string.IsNullOrWhiteSpace(procRootOverride) ? procRootOverride : "/proc";
        _libDirs = libDirsOverride != null
            ? libDirsOverride.ToList()
            : new List<string>
            {
                Path.Combine(_userHome, ".local", "lib"),
                "/usr/local/lib64",
                "/usr/local/lib",
                "/usr/lib64",
                "/usr/lib",
                "/usr/lib/x86_64-linux-gnu",
            };
    }

    public string ConfPath => _confPath;
    public string WrapperPath => Path.Combine(_userHome, "lsfg");

    public static int ParseMultiplier(string? lsfgMode) => (lsfgMode ?? "").Trim().ToLowerInvariant() switch
    {
        "off" or "1x" => 1,
        "2x" => 2,
        "3x" => 3,
        "4x" => 4,
        _ => 0,
    };

    private string? FindLib()
    {
        foreach (var libName in new[] { "liblsfg-vk-layer.so", "liblsfg-vk.so" })
        {
            foreach (var d in _libDirs)
            {
                string p = Path.Combine(d, libName);
                if (File.Exists(p)) return p;
            }
        }
        return null;
    }

    private string? FindLayer()
    {
        string[] layerNames =
        {
            "VkLayer_LSFGVK_frame_generation.json",
            "VkLayer_LS_frame_generation.json",
        };
        string[] layerDirs =
        {
            "/usr/share/vulkan/implicit_layer.d",
            "/usr/local/share/vulkan/implicit_layer.d",
            Path.Combine(_userHome, ".local", "share", "vulkan", "implicit_layer.d"),
            "/etc/vulkan/implicit_layer.d",
        };
        foreach (var name in layerNames)
        {
            foreach (var dir in layerDirs)
            {
                string p = Path.Combine(dir, name);
                if (File.Exists(p)) return p;
            }
        }
        return null;
    }

    private (int Version, bool SupportsLsfg4) DetectRuntimeCapabilities()
    {
        bool supports40 = false;
        string? lib = FindLib();
        if (lib != null)
        {
            if (Path.GetFileName(lib).Equals("liblsfg-vk-layer.so", StringComparison.Ordinal))
                return (2, true);
            try
            {
                string ascii = Encoding.Latin1.GetString(File.ReadAllBytes(lib));
                supports40 = ascii.Contains("lsfg-4.0", StringComparison.OrdinalIgnoreCase);
                if (ascii.Contains("expected 1", StringComparison.Ordinal)) return (1, false);
                if (ascii.Contains("expected 2", StringComparison.Ordinal) || ascii.Contains("[[profile]]", StringComparison.Ordinal))
                    return (2, supports40);
            }
            catch { }
        }
        if (File.Exists(Path.Combine(_userHome, ".local", "bin", "lsfg-vk-cli")) || File.Exists("/usr/bin/lsfg-vk-cli"))
            return (2, supports40);
        if (File.Exists(_confPath))
        {
            try
            {
                string txt = File.ReadAllText(_confPath);
                var m = Regex.Match(txt, @"^\s*version\s*=\s*([12])\b", RegexOptions.Multiline);
                if (m.Success && int.TryParse(m.Groups[1].Value, out int fv)) return (fv, supports40);
            }
            catch { }
        }
        return (2, supports40);
    }

    private int DetectVersion() => DetectRuntimeCapabilities().Version;

    public static string NormalizeModel(string? model)
    {
        string m = (model ?? "").Trim().ToLowerInvariant();
        if (m is "lsfg-4.0" or "4.0" or "lsfg4") return "lsfg-4.0";
        if (m is "lsfg-3.1" or "3.1" or "lsfg3") return "lsfg-3.1";
        return "auto";
    }

    private string FindLosslessDll(int? version = null)
    {
        int targetVer = version ?? DetectVersion();
        string[] dllNames = targetVer == 2
            ? new[] { "lsfg-vk.dll", "Lossless.dll" }
            : new[] { "Lossless.dll", "lsfg-vk.dll" };

        if (!string.IsNullOrEmpty(_cachedDll) && File.Exists(_cachedDll) &&
            Path.GetFileName(_cachedDll).Equals(dllNames[0], StringComparison.Ordinal))
            return _cachedDll;

        var saDirs = new List<string>();
        string[] roots =
        {
            Path.Combine(_userHome, ".local", "share", "Steam"),
            Path.Combine(_userHome, ".steam", "steam"),
            Path.Combine(_userHome, ".steam", "root"),
            Path.Combine(_userHome, ".steam", "debian-installation"),
            Path.Combine(_userHome, ".var", "app", "com.valvesoftware.Steam", "data", "Steam"),
            Path.Combine(_userHome, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam"),
        };
        foreach (var r in roots)
        {
            string sa = Path.Combine(r, "steamapps");
            if (Directory.Exists(sa)) saDirs.Add(sa);
            string vdf = Path.Combine(sa, "libraryfolders.vdf");
            if (File.Exists(vdf))
            {
                try
                {
                    foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                    {
                        string lib = m.Groups[1].Value.Replace("\\\\", "/");
                        string libSa = Path.Combine(lib, "steamapps");
                        if (Directory.Exists(libSa)) saDirs.Add(libSa);
                    }
                }
                catch { }
            }
        }
        foreach (var mountBase in new[] { "/run/media", "/var/mnt" })
        {
            if (!Directory.Exists(mountBase)) continue;
            try
            {
                foreach (var d1 in Directory.GetDirectories(mountBase))
                {
                    string sa1 = Path.Combine(d1, "steamapps");
                    if (Directory.Exists(sa1)) saDirs.Add(sa1);
                    foreach (var d2 in Directory.GetDirectories(d1))
                    {
                        string sa2 = Path.Combine(d2, "steamapps");
                        if (Directory.Exists(sa2)) saDirs.Add(sa2);
                    }
                }
            }
            catch { }
        }

        var distinctSa = saDirs.Distinct(StringComparer.Ordinal).ToList();
        foreach (var dllName in dllNames)
        {
            foreach (var sa in distinctSa)
            {
                string cand = Path.Combine(sa, "common", "Lossless Scaling", dllName);
                if (File.Exists(cand))
                {
                    _cachedDll = cand;
                    return cand;
                }
            }
        }
        return "";
    }

    private (bool Exists, bool Managed, bool HasProfileVar, string ProfileName) InspectWrapper()
    {
        if (!File.Exists(WrapperPath)) return (false, false, false, "");
        try
        {
            string txt = File.ReadAllText(WrapperPath);
            bool managed = txt.Contains("# Managed by Electron", StringComparison.Ordinal);
            static string UnwrapShellDefault(string v)
            {
                string s = v.Trim();
                var dm = Regex.Match(s, @"^\$\{[A-Za-z0-9_]+:-([^}]+)\}$");
                return dm.Success ? dm.Groups[1].Value.Trim() : s;
            }
            var m2 = Regex.Match(txt, "LSFGVK_PROFILE=(?:\"([^\"]+)\"|'([^']+)'|([^\\s]+))");
            var m1 = Regex.Match(txt, "LSFG_PROCESS=(?:\"([^\"]+)\"|'([^']+)'|([^\\s]+))");
            if (m2.Success)
            {
                string val = !string.IsNullOrEmpty(m2.Groups[1].Value) ? m2.Groups[1].Value
                           : !string.IsNullOrEmpty(m2.Groups[2].Value) ? m2.Groups[2].Value : m2.Groups[3].Value;
                return (true, managed, true, UnwrapShellDefault(val));
            }
            if (m1.Success)
            {
                string val = !string.IsNullOrEmpty(m1.Groups[1].Value) ? m1.Groups[1].Value
                           : !string.IsNullOrEmpty(m1.Groups[2].Value) ? m1.Groups[2].Value : m1.Groups[3].Value;
                return (true, managed, true, UnwrapShellDefault(val));
            }
            return (true, managed, false, "");
        }
        catch
        {
            return (true, false, false, "");
        }
    }

    private string ResolveProfileName()
    {
        var w = InspectWrapper();
        if (!string.IsNullOrWhiteSpace(w.ProfileName)) return w.ProfileName;
        return "decky-lsfg-vk";
    }

    private static readonly HashSet<string> BrowserProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "chromium", "chromium-browser", "chromium-browse", "google-chrome", "msedge", "microsoft-edge",
        "brave", "brave-browser", "firefox", "firefox-bin", "firefox-esr", "opera", "vivaldi-bin", "zen-bin", "waterfox",
    };

    public static bool IsBrowserProcess(string? commOrName)
    {
        if (string.IsNullOrWhiteSpace(commOrName)) return false;
        string clean = Path.GetFileName(commOrName.Trim());
        if (clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) clean = clean[..^4];
        return BrowserProcessNames.Contains(clean);
    }

    public (bool Hooked, string ProcessName, bool IsBrowser) DetectHookedProcess()
    {
        if (!Directory.Exists(_procRoot)) return (false, "", false);
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(_procRoot))
            {
                string name = Path.GetFileName(dir);
                if (name.Length == 0 || !char.IsDigit(name[0])) continue;
                string maps = Path.Combine(dir, "maps");
                if (!File.Exists(maps)) continue;
                try
                {
                    string statFile = Path.Combine(dir, "stat");
                    if (File.Exists(statFile) && LinuxPerGameProfileService.IsZombieStat(File.ReadAllText(statFile)))
                        continue;

                    using var sr = new StreamReader(maps);
                    string? line;
                    while ((line = sr.ReadLine()) != null)
                    {
                        if (line.Contains("liblsfg-vk-layer.so", StringComparison.Ordinal) ||
                            line.Contains("liblsfg-vk.so", StringComparison.Ordinal))
                        {
                            string comm = "";
                            try
                            {
                                string commFile = Path.Combine(dir, "comm");
                                if (File.Exists(commFile)) comm = File.ReadAllText(commFile).Trim();
                            }
                            catch { }
                            return (true, comm, IsBrowserProcess(comm));
                        }
                    }
                }
                catch { }
            }
        }
        catch { }
        return (false, "", false);
    }

    private static readonly string[] CloudGamingUrlMarkers =
    {
        "luna.amazon.", "play.geforcenow.", "xbox.com/play", "boosteroid.com", "cloud.boosteroid", "amazon luna", "geforce now", "xbox cloud gaming",
    };

    public static bool IsCloudGamingCmdline(string? cmdline)
    {
        if (string.IsNullOrWhiteSpace(cmdline)) return false;
        foreach (var marker in CloudGamingUrlMarkers)
        {
            if (cmdline.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public (bool Running, string BrowserName) DetectActiveCloudBrowser()
    {
        if (!Directory.Exists(_procRoot)) return (false, "");
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(_procRoot))
            {
                string name = Path.GetFileName(dir);
                if (name.Length == 0 || !char.IsDigit(name[0])) continue;
                try
                {
                    string statFile = Path.Combine(dir, "stat");
                    if (File.Exists(statFile) && LinuxPerGameProfileService.IsZombieStat(File.ReadAllText(statFile)))
                        continue;

                    string commFile = Path.Combine(dir, "comm");
                    if (!File.Exists(commFile)) continue;
                    string comm = File.ReadAllText(commFile).Trim();
                    if (!IsBrowserProcess(comm)) continue;

                    string cmdFile = Path.Combine(dir, "cmdline");
                    if (!File.Exists(cmdFile)) continue;
                    string cmd = File.ReadAllText(cmdFile).Replace('\0', ' ');
                    if (IsCloudGamingCmdline(cmd))
                        return (true, comm);
                }
                catch { }
            }
        }
        catch { }
        return (false, "");
    }

    private static readonly string[] LinuxBrowserBinaries =
    {
        "brave-browser", "brave", "google-chrome-stable", "google-chrome",
        "chromium", "chromium-browser", "microsoft-edge-stable", "microsoft-edge", "firefox",
    };

    public static string? FindInstalledBrowserBinary(IEnumerable<string>? searchDirsOverride = null)
    {
        var dirs = searchDirsOverride != null
            ? searchDirsOverride.ToList()
            : new List<string> { "/usr/bin", "/usr/local/bin", "/opt/brave.com/brave", "/opt/google/chrome" };
        foreach (var bin in LinuxBrowserBinaries)
        {
            foreach (var d in dirs)
            {
                string cand = Path.Combine(d, bin);
                if (File.Exists(cand)) return cand;
            }
        }
        return null;
    }

    public static string[] BuildBrowserLaunchArgs(string browserPath, string? url = null)
    {
        var args = new List<string>();
        string fn = Path.GetFileName(browserPath).ToLowerInvariant();
        if (!fn.Contains("firefox"))
            args.Add("--enable-features=Vulkan");
        if (!string.IsNullOrWhiteSpace(url))
            args.Add(url.Trim());
        return args.ToArray();
    }

    public (bool Ok, string Message) LaunchBrowserWithLsfg(string? url = null, bool cloudBrowserTuning = false, int preferredMultiplier = 2)
    {
        var st = GetStatus();
        if (!st.Installed)
            return (false, "lsfg-vk is not installed.");

        string? browser = FindInstalledBrowserBinary();
        if (string.IsNullOrEmpty(browser))
            return (false, "No supported browser (Brave, Chrome, Chromium, Edge, Firefox) found in /usr/bin.");

        EnsureWrapperReady();
        if (!File.Exists(WrapperPath))
            return (false, $"Could not create {WrapperPath}.");

        int mult = Math.Clamp(preferredMultiplier, 2, 4);
        bool wasOffBeforeLaunch = st.Multiplier <= 1;
        if (cloudBrowserTuning)
        {
            var tuned = ApplyCloudBrowserTuning(enableActive: true, preserveUserTuning: true, activeMultiplier: mult);
            if (!tuned.Ok) return tuned;
        }
        else if (wasOffBeforeLaunch)
        {
            var preset = UpdateSettings(multiplier: mult, label: $"LSFG {mult}× enabled for browser");
            if (!preset.Ok) return preset;
        }

        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = WrapperPath,
                UseShellExecute = false,
                RedirectStandardOutput = false,
                RedirectStandardError = false,
            };
            psi.ArgumentList.Add(browser);
            foreach (var arg in BuildBrowserLaunchArgs(browser, url))
                psi.ArgumentList.Add(arg);
            var proc = System.Diagnostics.Process.Start(psi);
            if (proc != null && wasOffBeforeLaunch)
            {
                _browserAutoOffArmed = true;
                try
                {
                    proc.EnableRaisingEvents = true;
                    proc.Exited += (_, _) =>
                    {
                        try { proc.Dispose(); } catch { }
                        HandleTrackedBrowserExited();
                    };
                    if (proc.HasExited)
                    {
                        try { proc.Dispose(); } catch { }
                        HandleTrackedBrowserExited();
                    }
                }
                catch { }
            }
            else if (proc != null)
            {
                try { proc.Dispose(); } catch { }
            }
            return (true, $"Launched {Path.GetFileName(browser)} via ~/lsfg (2× Vulkan Frame Gen — auto-resets Off on close).");
        }
        catch (Exception ex)
        {
            return (false, $"Could not launch browser via ~/lsfg: {ex.Message}");
        }
    }

    public bool EnsureDefaultOffOnStartup()
    {
        var st = GetStatus();
        if (!st.Installed || st.Multiplier <= 1 || st.ActiveInGame)
            return false;
        return ApplyPreset("off").Ok;
    }

    public bool HandleTrackedBrowserExited(bool forceForTest = false)
    {
        if (!_browserAutoOffArmed && !forceForTest) return false;
        _browserAutoOffArmed = false;
        if (!IsHookedInAnyRunningGame())
        {
            ApplyPreset("off");
            BrowserLsfgAutoStopped?.Invoke();
            return true;
        }
        return false;
    }

    public bool IsHookedInAnyRunningGame() => DetectHookedProcess().Hooked;

    /// <summary>
    /// Best-effort discovery of a game's primary Windows .exe inside its Steam/Heroic install directory
    /// so lsfg-vk v2 can auto-activate via active_in with zero Steam Launch Options required.
    /// </summary>
    public static string? DiscoverPrimaryGameExe(string? installDir)
    {
        if (string.IsNullOrWhiteSpace(installDir) || !Directory.Exists(installDir))
            return null;
        try
        {
            var exes = new List<FileInfo>();
            void Scan(string dir, int depth)
            {
                if (depth > 3) return;
                foreach (var f in Directory.EnumerateFiles(dir, "*.exe", new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive }))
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
            return best?.Name;
        }
        catch { return null; }
    }

    public LinuxLsfgStatus GetStatus()
    {
        string? lib = FindLib();
        string? layer = FindLayer();
        var wrap = InspectWrapper();
        bool installed = lib != null || layer != null || File.Exists(_confPath) || wrap.Exists;
        if (!installed)
            return new LinuxLsfgStatus { Installed = false };

        var data = ReadConf();
        string pname = ActiveProfileName(data);
        var prof = data.Profiles[pname];
        string dll = !string.IsNullOrEmpty(data.Dll) ? data.Dll : FindLosslessDll(data.Version);
        bool dllFound = !string.IsNullOrEmpty(dll) && File.Exists(dll);
        bool confMismatch = File.Exists(_confPath) && data.FileVersion > 0 && data.FileVersion != data.Version;

        var issues = new List<string>();
        if (lib == null) issues.Add("lsfg-vk layer library missing");
        if (layer == null && lib != null) issues.Add("Vulkan implicit layer JSON missing");
        if (!dllFound) issues.Add(data.Version == 2
            ? "lsfg-vk.dll missing (select 'lsfg-vk' beta in Steam)"
            : "Lossless.dll missing (install Lossless Scaling on Steam)");
        if (confMismatch) issues.Add($"conf.toml v{data.FileVersion} ≠ runtime v{data.Version}");
        if (wrap.Managed && data.Version == 2 && !wrap.HasProfileVar) issues.Add("~/lsfg missing LSFGVK_PROFILE");

        var (_, supportsLsfg4) = DetectRuntimeCapabilities();
        int flowPct = (int)Math.Round(prof.FlowScale * 100.0);
        bool is40 = prof.Model == "lsfg-4.0" || (prof.Model == "auto" && supportsLsfg4);
        string preset = prof.Multiplier <= 1 ? "off"
            : (prof.Multiplier == 2 && flowPct == 75 && (is40 || prof.PerformanceMode) && prof.PacingMode == "vsync" && data.AllowFp16) ? "smooth"
            : (prof.Multiplier == 2 && flowPct == 90 && (is40 || !prof.PerformanceMode) && prof.PacingMode == "vsync" && data.AllowFp16) ? "crisp"
            : (prof.Multiplier == 3 && flowPct == 65 && (is40 || prof.PerformanceMode) && prof.PacingMode == "none" && data.AllowFp16) ? "vrr"
            : "custom";

        var hooked = DetectHookedProcess();
        var cloudBrowser = DetectActiveCloudBrowser();
        return new LinuxLsfgStatus
        {
            Installed = true,
            Version = data.Version,
            SupportsLsfg4 = supportsLsfg4 || prof.Model == "lsfg-4.0",
            Model = prof.Model,
            LibFound = lib != null,
            LayerFound = layer != null,
            DllFound = dllFound,
            WrapperReady = wrap.Exists,
            ConfVersionMismatch = confMismatch,
            ActiveInGame = hooked.Hooked,
            ActiveProcessName = hooked.ProcessName,
            IsBrowserCloudSession = hooked.Hooked && hooked.IsBrowser,
            IsCloudBrowserRunning = cloudBrowser.Running,
            CloudBrowserName = cloudBrowser.BrowserName,
            ProfileName = pname,
            Multiplier = prof.Multiplier,
            FlowScalePct = flowPct,
            PerformanceMode = prof.PerformanceMode,
            AllowFp16 = data.AllowFp16,
            PacingMode = prof.PacingMode,
            HdrMode = prof.HdrMode,
            OverridePresentMode = prof.OverridePresentMode,
            PreserveSwapchain = prof.PreserveSwapchain,
            PresetId = preset,
            RegisteredGameCount = data.Profiles.Values.Sum(p => p.ActiveIn.Count),
            Issues = issues,
        };
    }

    public (bool Ok, string Message) ApplyPreset(string presetId)
    {
        var st = GetStatus();
        bool is40 = st.Model == "lsfg-4.0" || (st.Model == "auto" && st.SupportsLsfg4);
        // Performance Mode only applies to LSFG 3.1 — keep false on LSFG 4.0
        bool usePerf = !is40;
        string pid = (presetId ?? "").Trim().ToLowerInvariant();
        return pid switch
        {
            "off" => UpdateSettings(multiplier: 1, label: "LSFG Off (1×)"),
            "smooth" => UpdateSettings(multiplier: 2, flowScalePct: 75, performanceMode: usePerf, allowFp16: true, pacingMode: "vsync", label: is40 ? "Smooth 2× (75% · LSFG 4.0 · VSync · FP16)" : "Smooth 2× (75% · Perf · VSync · FP16)"),
            "crisp" => UpdateSettings(multiplier: 2, flowScalePct: 90, performanceMode: false, allowFp16: true, pacingMode: "vsync", label: "Crisp 2× (90% · Quality · VSync · FP16)"),
            "vrr" => UpdateSettings(multiplier: 3, flowScalePct: 65, performanceMode: usePerf, allowFp16: true, pacingMode: "none", label: is40 ? "VRR 3× (65% · LSFG 4.0 · Low-Lat · FP16)" : "VRR 3× (65% · Perf · Low-Lat · FP16)"),
            _ => (false, $"Unknown LSFG preset: {presetId}"),
        };
    }

    /// <summary>
    /// Tunes ONLY the global active lsfg-vk profile for Cloud Gaming &amp; Browser video streams
    /// (Amazon Luna, GeForce NOW, Xbox Cloud Gaming):
    /// LSFG 4.0 (when supported), 75% Flow Scale, Quality (PerformanceMode=false), FP16 On,
    /// VSync pacing (absorbs WebRTC 60Hz jitter), preserving the user's HDR toggle so HDR Wayland
    /// desktops don't blow out brightness.
    /// Leaves per-game electron-game-* profiles untouched and never enables global LSFG unless enableActive=true.
    /// </summary>
    public (bool Ok, string Message) ApplyCloudBrowserTuning(bool enableActive = false, bool preserveUserTuning = false, int activeMultiplier = 2)
    {
        try
        {
            var data = ReadConf();
            string pname = ActiveProfileName(data);
            var prof = data.Profiles[pname];
            var (_, supportsLsfg4) = DetectRuntimeCapabilities();

            bool wasOff = prof.Multiplier <= 1;
            if (enableActive)
                prof.Multiplier = Math.Clamp(activeMultiplier, 2, 4);

            if (data.Version >= 2)
                prof.Model = supportsLsfg4 ? "lsfg-4.0" : "lsfg-3.1";

            prof.PerformanceMode = false;
            data.AllowFp16 = true;
            if (!preserveUserTuning)
            {
                prof.FlowScale = 0.75;
                prof.PacingMode = "vsync";
                if (data.Version == 1)
                    prof.ExperimentalPresentMode = "fifo";
                else
                    prof.OverridePresentMode = true;
            }

            if (string.IsNullOrEmpty(data.Dll))
                data.Dll = FindLosslessDll(data.Version);

            WriteConf(data);

            string mLbl = (data.Version >= 2 && supportsLsfg4) ? "LSFG 4.0" : "LSFG 3.1";
            int flowPct = (int)Math.Round(prof.FlowScale * 100.0);
            string hdrLbl = prof.HdrMode ? "HDR On" : "HDR Off";
            string stateNote = (!enableActive && wasOff) ? " (LSFG stays Off until Scale Browser)" : "";
            return (true, $"Cloud / Browser Tuning · {mLbl} · 2× · {flowPct}% Flow · {hdrLbl}{stateNote}");
        }
        catch (Exception ex)
        {
            return (false, $"lsfg-vk cloud tuning failed: {ex.Message}");
        }
    }

    public (bool Ok, string Message) UpdateSettings(
        int? multiplier = null,
        int? flowScalePct = null,
        bool? performanceMode = null,
        bool? allowFp16 = null,
        string? pacingMode = null,
        bool? hdrMode = null,
        bool? overridePresentMode = null,
        bool? preserveSwapchain = null,
        string? model = null,
        string? label = null)
    {
        try
        {
            var data = ReadConf();
            string pname = ActiveProfileName(data);
            var prof = data.Profiles[pname];

            if (multiplier.HasValue) prof.Multiplier = Math.Clamp(multiplier.Value, 1, 4);
            if (flowScalePct.HasValue) prof.FlowScale = Math.Round(Math.Clamp(flowScalePct.Value, 25, 100) / 100.0, 2);
            if (performanceMode.HasValue) prof.PerformanceMode = performanceMode.Value;
            if (allowFp16.HasValue) data.AllowFp16 = allowFp16.Value;
            if (model != null)
            {
                string normModel = NormalizeModel(model);
                prof.Model = normModel;
                var (_, supportsLsfg4) = DetectRuntimeCapabilities();
                bool is40 = normModel == "lsfg-4.0" || (normModel == "auto" && supportsLsfg4);
                if (is40 && !performanceMode.HasValue)
                    prof.PerformanceMode = false;
                foreach (var kv in data.Profiles)
                {
                    if (kv.Key.StartsWith("electron-game-", StringComparison.OrdinalIgnoreCase))
                    {
                        kv.Value.Model = normModel;
                        if (is40 && !performanceMode.HasValue)
                            kv.Value.PerformanceMode = false;
                    }
                }
            }
            if (!string.IsNullOrWhiteSpace(pacingMode))
            {
                string pm = pacingMode.Trim().ToLowerInvariant() == "none" ? "none" : "vsync";
                prof.PacingMode = pm;
                if (data.Version == 1)
                    prof.ExperimentalPresentMode = pm == "none" ? "immediate" : "fifo";
                else if (!overridePresentMode.HasValue)
                    prof.OverridePresentMode = pm == "vsync";
            }
            if (hdrMode.HasValue)
            {
                prof.HdrMode = hdrMode.Value;
                if (hdrMode.Value)
                {
                    if (prof.ColorSpace is not ("scrgb" or "hdr10")) prof.ColorSpace = "scrgb";
                    if (prof.TransferFunction is not ("linear" or "pq" or "hlg")) prof.TransferFunction = "linear";
                }
                else
                {
                    prof.ColorSpace = "srgb";
                    prof.TransferFunction = "srgb";
                }
                if (InspectWrapper().Managed)
                    EnsureWrapper(data.Version, pname, prof.HdrMode);
            }
            if (overridePresentMode.HasValue)
            {
                prof.OverridePresentMode = overridePresentMode.Value;
                if (data.Version == 2 && string.IsNullOrWhiteSpace(pacingMode))
                    prof.PacingMode = overridePresentMode.Value ? "vsync" : "none";
            }
            if (preserveSwapchain.HasValue) prof.PreserveSwapchain = preserveSwapchain.Value;

            if (string.IsNullOrEmpty(data.Dll))
                data.Dll = FindLosslessDll(data.Version);

            WriteConf(data);
            return (true, label ?? $"LSFG v{data.Version} {(prof.Multiplier <= 1 ? "OFF (1×)" : $"{prof.Multiplier}×")} · Flow {(int)Math.Round(prof.FlowScale * 100)}%");
        }
        catch (Exception ex)
        {
            return (false, $"lsfg-vk update failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Registers or unregisters a game's executable basename in lsfg-vk v2 active_in so the game
    /// auto-activates Frame Generation without needing Steam Launch Options!
    /// </summary>
    public (bool Ok, string Message) SyncPerGameExe(string? exeOrInstallDir, bool enable, int? multiplier = null)
    {
        try
        {
            var data = ReadConf();
            string pname = ActiveProfileName(data);
            var prof = data.Profiles[pname];

            string? exe = null;
            if (!string.IsNullOrWhiteSpace(exeOrInstallDir))
            {
                exe = Directory.Exists(exeOrInstallDir)
                    ? DiscoverPrimaryGameExe(exeOrInstallDir)
                    : Path.GetFileName(exeOrInstallDir);
            }

            if (data.Version == 2 && !string.IsNullOrWhiteSpace(exe) && !exe.All(char.IsDigit))
            {
                string gameProfileName = $"electron-game-{Path.GetFileNameWithoutExtension(exe)}";
                // Clean up any legacy shared active_in entry on the global profile so global LSFG stays Off!
                prof.ActiveIn.RemoveAll(x => x.Equals(exe, StringComparison.OrdinalIgnoreCase));

                if (enable)
                {
                    int gameMult = Math.Clamp(multiplier ?? 2, 2, 4);
                    if (!data.Profiles.TryGetValue(gameProfileName, out var gameProf))
                    {
                        gameProf = new LsfgProfileEntry
                        {
                            Name = gameProfileName,
                            Model = prof.Model,
                            FlowScale = prof.FlowScale,
                            PerformanceMode = prof.PerformanceMode,
                            PacingMode = prof.PacingMode,
                            HdrMode = prof.HdrMode,
                            ColorSpace = prof.ColorSpace,
                            TransferFunction = prof.TransferFunction,
                            OverridePresentMode = prof.OverridePresentMode,
                            PreserveSwapchain = prof.PreserveSwapchain,
                        };
                        data.Profiles[gameProfileName] = gameProf;
                    }
                    gameProf.Multiplier = gameMult;
                    gameProf.ActiveIn.Clear();
                    gameProf.ActiveIn.Add(exe);
                }
                else
                {
                    data.Profiles.Remove(gameProfileName);
                    foreach (var kv in data.Profiles.Where(kv => kv.Key != pname).ToList())
                    {
                        kv.Value.ActiveIn.RemoveAll(x => x.Equals(exe, StringComparison.OrdinalIgnoreCase));
                        if (kv.Key.StartsWith("electron-game-", StringComparison.OrdinalIgnoreCase) && kv.Value.ActiveIn.Count == 0)
                            data.Profiles.Remove(kv.Key);
                    }
                }
            }
            else if (enable && multiplier.HasValue && multiplier.Value >= 2 && data.Version == 1)
            {
                prof.Multiplier = Math.Clamp(multiplier.Value, 2, 4);
            }

            if (string.IsNullOrEmpty(data.Dll))
                data.Dll = FindLosslessDll(data.Version);

            EnsureWrapper(data.Version, pname, prof.HdrMode);
            WriteConf(data);
            return (true, enable
                ? (exe != null ? $"LSFG auto-registered {exe} (dedicated per-game profile, global stays Off)" : "LSFG profile updated (use ~/lsfg %command%)")
                : "LSFG per-game registration removed");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to sync lsfg-vk per-game config: {ex.Message}");
        }
    }

    public void EnsureWrapperReady()
    {
        try
        {
            var data = ReadConf();
            string pname = ActiveProfileName(data);
            var prof = data.Profiles[pname];
            EnsureWrapper(data.Version, pname, prof.HdrMode);
        }
        catch { }
    }

    public (bool Ok, string Message) RepairAndVerify()
    {
        try
        {
            _cachedDll = "";
            var data = ReadConf();
            var fixes = new List<string>();
            if (data.FileVersion > 0 && data.FileVersion != data.Version)
                fixes.Add($"migrated conf.toml → v{data.Version}");

            string dll = FindLosslessDll(data.Version);
            if (!string.IsNullOrEmpty(dll) && data.Dll != dll)
            {
                data.Dll = dll;
                fixes.Add($"linked {Path.GetFileName(dll)}");
            }
            if (!data.AllowFp16)
            {
                data.AllowFp16 = true;
                fixes.Add("enabled FP16");
            }

            string pname = ActiveProfileName(data);
            var prof = data.Profiles[pname];
            EnsureWrapper(data.Version, pname, prof.HdrMode);
            fixes.Add("verified ~/lsfg");
            WriteConf(data);

            return (true, $"LSFG v{data.Version} verified ({string.Join(", ", fixes)})");
        }
        catch (Exception ex)
        {
            return (false, $"LSFG repair failed: {ex.Message}");
        }
    }

    private void EnsureWrapper(int ver, string profileName, bool hdrMode)
    {
        var wrap = InspectWrapper();
        if (wrap.Exists && !wrap.Managed)
            return;

        string dxvkHdr = hdrMode ? "1" : "0";
        string script = ver == 1
            ? string.Join('\n',
                "#!/bin/sh",
                "# Managed by Electron (lsfg-vk v1)",
                "export ENABLE_GAMESCOPE_WSI=0",
                $"export DXVK_HDR={dxvkHdr}",
                $"export LSFG_PROCESS={profileName}",
                "exec \"$@\"",
                "")
            : string.Join('\n',
                "#!/bin/sh",
                "# Managed by Electron (lsfg-vk v2)",
                "export ENABLE_GAMESCOPE_WSI=0",
                $"export DXVK_HDR={dxvkHdr}",
                $"export LSFGVK_CONFIG=\"{_confPath}\"",
                $"export LSFGVK_PROFILE=\"${{LSFGVK_PROFILE:-{profileName}}}\"",
                "exec \"$@\"",
                "");

        string tmp = WrapperPath + ".electron.tmp";
        File.WriteAllText(tmp, script, new UTF8Encoding(false));
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(tmp,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
            catch { }
        }
        File.Move(tmp, WrapperPath, overwrite: true);
    }

    // ==================== LOSSLESS TOML READER / WRITER (ZERO EXTERNAL DEPS) ====================

    private sealed class LsfgConfData
    {
        public int Version { get; set; } = 2;
        public int FileVersion { get; set; }
        public string Dll { get; set; } = "";
        public bool AllowFp16 { get; set; } = true;
        public Dictionary<string, string> ExtraGlobalRaw { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, LsfgProfileEntry> Profiles { get; } = new(StringComparer.Ordinal);
    }

    private sealed class LsfgProfileEntry
    {
        public string Name { get; set; } = "decky-lsfg-vk";
        public string Model { get; set; } = "auto"; // auto | lsfg-4.0 | lsfg-3.1
        public List<string> ActiveIn { get; } = new();
        public string PacingMode { get; set; } = "vsync";
        public int Multiplier { get; set; } = 2;
        public double FlowScale { get; set; } = 0.75;
        public bool PerformanceMode { get; set; } = true;
        public bool HdrMode { get; set; }
        public string ColorSpace { get; set; } = "srgb";
        public string TransferFunction { get; set; } = "srgb";
        public string ExperimentalPresentMode { get; set; } = "";
        public bool OverridePresentMode { get; set; } = true;
        public bool PreserveSwapchain { get; set; }
        public Dictionary<string, string> ExtraRaw { get; } = new(StringComparer.Ordinal);
    }

    private string ActiveProfileName(LsfgConfData data)
    {
        string target = ResolveProfileName();
        if (data.Profiles.ContainsKey(target)) return target;
        if (data.Profiles.Count > 0) return data.Profiles.Keys.First();
        data.Profiles[target] = new LsfgProfileEntry { Name = target };
        return target;
    }

    private LsfgConfData ReadConf()
    {
        int ver = DetectVersion();
        string targetName = ResolveProfileName();
        var data = new LsfgConfData
        {
            Version = ver,
            FileVersion = ver,
            Dll = FindLosslessDll(ver),
            AllowFp16 = true,
        };

        if (!File.Exists(_confPath))
        {
            data.Profiles[targetName] = new LsfgProfileEntry { Name = targetName };
            return data;
        }

        try
        {
            string section = "root";
            LsfgProfileEntry? cur = null;
            var pendingList = new List<LsfgProfileEntry>();
            int fileVer = 0;

            string[] rawLines = File.ReadAllLines(_confPath);
            for (int li = 0; li < rawLines.Length; li++)
            {
                string line = StripTomlComment(rawLines[li]).Trim();
                if (string.IsNullOrEmpty(line)) continue;

                if (line.Equals("[global]", StringComparison.OrdinalIgnoreCase))
                {
                    section = "global";
                    cur = null;
                    continue;
                }
                if (line.Equals("[[profile]]", StringComparison.OrdinalIgnoreCase) ||
                    line.Equals("[[game]]", StringComparison.OrdinalIgnoreCase))
                {
                    section = "entry";
                    cur = new LsfgProfileEntry();
                    pendingList.Add(cur);
                    continue;
                }

                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line[..eq].Trim();
                string val = line[(eq + 1)..].Trim();

                // Buffer multi-line TOML arrays (e.g. active_in = [\n "game.exe",\n])
                if (val.StartsWith('[') && !val.Contains(']'))
                {
                    var arrayBuf = new StringBuilder(val);
                    while (li + 1 < rawLines.Length)
                    {
                        li++;
                        string nextPart = StripTomlComment(rawLines[li]).Trim();
                        if (nextPart.Length == 0) continue;
                        arrayBuf.Append(' ').Append(nextPart);
                        if (nextPart.Contains(']')) break;
                    }
                    val = arrayBuf.ToString();
                }

                if (section == "root")
                {
                    if (key == "version" && int.TryParse(val, out int fv) && fv is 1 or 2)
                        fileVer = fv;
                }
                else if (section == "global")
                {
                    if (key == "dll") data.Dll = UnquoteToml(val);
                    else if (key == "allow_fp16") data.AllowFp16 = ParseTomlBool(val, true);
                    else if (key == "no_fp16") data.AllowFp16 = !ParseTomlBool(val, false);
                    else data.ExtraGlobalRaw[key] = val;
                }
                else if (section == "entry" && cur != null)
                {
                    switch (key)
                    {
                        case "name":
                        case "exe":
                            cur.Name = UnquoteToml(val);
                            break;
                        case "model":
                            cur.Model = NormalizeModel(UnquoteToml(val));
                            break;
                        case "active_in":
                            cur.ActiveIn.Clear();
                            foreach (var item in ParseTomlStringArray(val))
                                if (!string.IsNullOrWhiteSpace(item)) cur.ActiveIn.Add(item);
                            break;
                        case "pacing_mode":
                        case "pacing":
                            string pm = UnquoteToml(val).ToLowerInvariant();
                            cur.PacingMode = pm is "none" or "immediate" or "off" ? "none" : "vsync";
                            break;
                        case "multiplier":
                            if (int.TryParse(val, out int mult)) cur.Multiplier = Math.Clamp(mult, 1, 4);
                            break;
                        case "flow_scale":
                            if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double fs))
                                cur.FlowScale = Math.Clamp(fs, 0.25, 1.0);
                            break;
                        case "performance_mode":
                            cur.PerformanceMode = ParseTomlBool(val, false);
                            break;
                        case "hdr_mode":
                            cur.HdrMode = ParseTomlBool(val, false);
                            break;
                        case "color_space":
                            cur.ColorSpace = UnquoteToml(val).ToLowerInvariant();
                            if (cur.ColorSpace is "scrgb" or "hdr10") cur.HdrMode = true;
                            break;
                        case "transfer_function":
                            cur.TransferFunction = UnquoteToml(val).ToLowerInvariant();
                            if (cur.TransferFunction is "linear" or "pq" or "hlg") cur.HdrMode = true;
                            break;
                        case "experimental_present_mode":
                            cur.ExperimentalPresentMode = UnquoteToml(val).ToLowerInvariant();
                            if (cur.ExperimentalPresentMode == "immediate") cur.PacingMode = "none";
                            break;
                        case "override_present_mode":
                            cur.OverridePresentMode = ParseTomlBool(val, true);
                            if (!cur.OverridePresentMode) cur.PacingMode = "none";
                            break;
                        case "preserve_swapchain_image_count":
                            cur.PreserveSwapchain = ParseTomlBool(val, false);
                            break;
                        default:
                            cur.ExtraRaw[key] = val;
                            break;
                    }
                }
            }

            if (fileVer is 1 or 2) data.FileVersion = fileVer;
            foreach (var p in pendingList)
            {
                if (!string.IsNullOrWhiteSpace(p.Name))
                    data.Profiles[p.Name] = p;
            }
        }
        catch { }

        if (!data.Profiles.ContainsKey(targetName))
            data.Profiles[targetName] = new LsfgProfileEntry { Name = targetName };
        return data;
    }

    private void WriteConf(LsfgConfData data)
    {
        var sb = new StringBuilder();
        if (data.Version == 1)
        {
            sb.AppendLine("version = 1");
            sb.AppendLine();
            sb.AppendLine("[global]");
            if (!string.IsNullOrEmpty(data.Dll))
                sb.AppendLine($"dll = {QuoteToml(data.Dll)}");
            if (!data.AllowFp16)
                sb.AppendLine("no_fp16 = true");
            foreach (var kv in data.ExtraGlobalRaw.OrderBy(k => k.Key, StringComparer.Ordinal))
                sb.AppendLine($"{kv.Key} = {kv.Value}");

            foreach (var p in data.Profiles.Values.OrderBy(x => x.Name, StringComparer.Ordinal))
            {
                sb.AppendLine();
                sb.AppendLine("[[game]]");
                sb.AppendLine($"exe = {QuoteToml(p.Name)}");
                sb.AppendLine($"multiplier = {p.Multiplier}");
                sb.AppendLine($"flow_scale = {p.FlowScale.ToString("0.##", CultureInfo.InvariantCulture)}");
                sb.AppendLine($"performance_mode = {(p.PerformanceMode ? "true" : "false")}");
                sb.AppendLine($"hdr_mode = {(p.HdrMode ? "true" : "false")}");
                string epm = !string.IsNullOrEmpty(p.ExperimentalPresentMode)
                    ? p.ExperimentalPresentMode
                    : (p.PacingMode == "none" ? "immediate" : "");
                if (!string.IsNullOrEmpty(epm))
                    sb.AppendLine($"experimental_present_mode = {QuoteToml(epm)}");
                foreach (var kv in p.ExtraRaw.OrderBy(k => k.Key, StringComparer.Ordinal))
                    sb.AppendLine($"{kv.Key} = {kv.Value}");
            }
        }
        else
        {
            sb.AppendLine("version = 2");
            sb.AppendLine();
            sb.AppendLine("[global]");
            if (!string.IsNullOrEmpty(data.Dll))
                sb.AppendLine($"dll = {QuoteToml(data.Dll)}");
            sb.AppendLine($"allow_fp16 = {(data.AllowFp16 ? "true" : "false")}");
            foreach (var kv in data.ExtraGlobalRaw.OrderBy(k => k.Key, StringComparer.Ordinal))
                sb.AppendLine($"{kv.Key} = {kv.Value}");

            foreach (var p in data.Profiles.Values.OrderBy(x => x.Name, StringComparer.Ordinal))
            {
                sb.AppendLine();
                sb.AppendLine("[[profile]]");
                sb.AppendLine($"name = {QuoteToml(p.Name)}");
                if (p.Model is "lsfg-4.0" or "lsfg-3.1")
                    sb.AppendLine($"model = {QuoteToml(p.Model)}");
                var cleanActive = p.ActiveIn.Where(x => !string.IsNullOrWhiteSpace(x) && !x.Trim().All(char.IsDigit)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (cleanActive.Count > 0)
                    sb.AppendLine($"active_in = [ {string.Join(", ", cleanActive.Select(QuoteToml))} ]");
                bool overridePm = p.PacingMode != "none" && p.OverridePresentMode;
                string cs = p.HdrMode ? (p.ColorSpace is "scrgb" or "hdr10" ? p.ColorSpace : "scrgb") : "srgb";
                string tf = p.HdrMode ? (p.TransferFunction is "linear" or "pq" or "hlg" ? p.TransferFunction : "linear") : "srgb";
                sb.AppendLine("pacing = \"vsync\"");
                sb.AppendLine($"multiplier = {p.Multiplier}");
                sb.AppendLine($"flow_scale = {p.FlowScale.ToString("0.##", CultureInfo.InvariantCulture)}");
                sb.AppendLine($"performance_mode = {(p.PerformanceMode ? "true" : "false")}");
                sb.AppendLine($"color_space = {QuoteToml(cs)}");
                sb.AppendLine($"transfer_function = {QuoteToml(tf)}");
                sb.AppendLine($"override_present_mode = {(overridePm ? "true" : "false")}");
                sb.AppendLine($"preserve_swapchain_image_count = {(p.PreserveSwapchain ? "true" : "false")}");
                foreach (var kv in p.ExtraRaw.OrderBy(k => k.Key, StringComparer.Ordinal))
                    sb.AppendLine($"{kv.Key} = {kv.Value}");
            }
        }

        string? dir = Path.GetDirectoryName(_confPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = _confPath + ".tmp";
        File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
        File.Move(tmp, _confPath, overwrite: true);
    }

    private static string StripTomlComment(string line)
    {
        bool inStr = false;
        char quote = '\0';
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inStr)
            {
                if (c == '\\' && quote == '"') { i++; continue; }
                if (c == quote) inStr = false;
            }
            else
            {
                if (c is '"' or '\'') { inStr = true; quote = c; }
                else if (c == '#') return line[..i];
            }
        }
        return line;
    }

    private static string QuoteToml(string s) =>
        "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static string UnquoteToml(string s)
    {
        s = s.Trim();
        if (s.Length >= 2 && ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\'')))
            return s[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\");
        return s;
    }

    private static bool ParseTomlBool(string s, bool fallback) => s.Trim().ToLowerInvariant() switch
    {
        "true" => true,
        "false" => false,
        _ => fallback,
    };

    private static List<string> ParseTomlStringArray(string s)
    {
        var list = new List<string>();
        s = s.Trim();
        if (s.StartsWith('[') && s.EndsWith(']'))
        {
            foreach (Match m in Regex.Matches(s, "\"((?:\\\\.|[^\"\\\\])*)\"|'([^']*)'"))
            {
                string val = m.Groups[1].Success
                    ? m.Groups[1].Value.Replace("\\\"", "\"").Replace("\\\\", "\\")
                    : m.Groups[2].Value;
                list.Add(val);
            }
        }
        else
        {
            string single = UnquoteToml(s);
            if (!string.IsNullOrEmpty(single)) list.Add(single);
        }
        return list;
    }
}
