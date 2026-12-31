using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using ElectronNative.Models;

namespace ElectronNative.Services;

/// <summary>
/// Live active-game detector + telemetry-aware optimization advisor.
/// Recommends honest, hardware-calibrated Max FPS / Balanced / Best Graphics
/// settings tailored to the running game, live GPU/CPU/VRAM bottleneck state,
/// and detected DLSS/FSR/XeSS capabilities.
/// </summary>
public sealed class GameOptimizerService
{
    private static readonly Dictionary<string, (string Title, string Genre)> KnownGames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["VALORANT-Win64-Shipping"] = ("VALORANT", "Competitive FPS"),
        ["cs2"] = ("Counter-Strike 2", "Competitive FPS"),
        ["FortniteClient-Win64-Shipping"] = ("Fortnite", "Battle Royale"),
        ["r5apex"] = ("Apex Legends", "Battle Royale"),
        ["r5apex_dx12"] = ("Apex Legends", "Battle Royale"),
        ["cod"] = ("Call of Duty", "Competitive FPS"),
        ["Overwatch"] = ("Overwatch 2", "Competitive FPS"),
        ["Marvel-Win64-Shipping"] = ("Marvel Rivals", "Competitive FPS"),
        ["RainbowSix"] = ("Rainbow Six Siege", "Competitive FPS"),
        ["TslGame"] = ("PUBG: BATTLEGROUNDS", "Battle Royale"),
        ["Discovery"] = ("THE FINALS", "Competitive FPS"),
        ["Discovery-d"] = ("THE FINALS", "Competitive FPS"),
        ["bf6"] = ("Battlefield 6", "Competitive FPS"),
        ["BF2042"] = ("Battlefield 2042", "Competitive FPS"),
        ["League of Legends"] = ("League of Legends", "MOBA / Esports"),
        ["dota2"] = ("Dota 2", "MOBA / Esports"),
        ["RocketLeague"] = ("Rocket League", "Competitive Esports"),
        ["Cyberpunk2077"] = ("Cyberpunk 2077", "AAA Action / RPG"),
        ["eldenring"] = ("Elden Ring", "AAA Action / RPG"),
        ["RDR2"] = ("Red Dead Redemption 2", "AAA Action / RPG"),
        ["GTA5"] = ("Grand Theft Auto V", "AAA Action / RPG"),
        ["GTA5_Enhanced"] = ("GTA V Enhanced", "AAA Action / RPG"),
        ["bg3"] = ("Baldur's Gate 3", "AAA Action / RPG"),
        ["bg3_dx11"] = ("Baldur's Gate 3", "AAA Action / RPG"),
        ["helldivers2"] = ("Helldivers 2", "AAA Action / RPG"),
        ["Starfield"] = ("Starfield", "AAA Action / RPG"),
        ["ForzaHorizon5"] = ("Forza Horizon 5", "Racing / Sim"),
        ["EscapeFromTarkov"] = ("Escape from Tarkov", "Competitive FPS"),
        ["RustClient"] = ("Rust", "Survival / FPS"),
        ["destiny2"] = ("Destiny 2", "AAA Action / RPG"),
        ["Warframe.x64"] = ("Warframe", "AAA Action / RPG"),
        ["javaw"] = ("Minecraft", "Sandbox"),
    };

    private static readonly HashSet<string> IgnoredProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Electron", "explorer", "dwm", "chrome", "msedge", "msedgewebview2", "firefox", "brave", "opera", "opera_gx", "vivaldi", "zen", "waterfox",
        "Discord", "Spotify", "SpotifyWebHelper", "Slack", "Teams", "ms-teams", "Telegram", "WhatsApp", "Signal",
        "Notion", "Obsidian", "Figma", "Postman",
        "iCloudHome", "iCloudServices", "iCloudDrive", "iCloudPhotos", "ApplePhotoStreams",
        "OneDrive", "Dropbox", "GoogleDriveFS", "Creative Cloud", "CCXProcess", "AdobeIPCBroker",
        "steam", "steamwebhelper", "GameOverlayUI", "EpicGamesLauncher", "EpicWebHelper", "EALauncher", "EADesktop",
        "Battle.net", "RiotClientServices", "RiotClientUx", "XboxPcApp", "UbisoftConnect", "upc", "GalaxyClient", "Playnite.DesktopApp",
        "Code", "devenv", "Antigravity", "Cursor", "WindowsTerminal", "powershell", "pwsh",
        "SearchHost", "ShellExperienceHost", "StartMenuExperienceHost", "TextInputHost", "ShellHost", "LockApp", "Widgets", "PhoneExperienceHost", "CrossDeviceResume",
        "Taskmgr", "SystemSettings", "ApplicationFrameHost", "SnippingTool", "ScreenClippingHost",
        "CalculatorApp", "Notepad", "mspaint", "Microsoft.Photos", "Photos", "WinStore.App", "YourPhone",
        "obs64", "NVIDIA Overlay", "NVIDIA App", "NVIDIA Share", "nvcontainer", "GameBar", "GameBarFTServer", "XboxGameBarWidgets",
        "wallpaper32", "wallpaper64", "LosslessScaling", "Overwolf", "OverwolfBrowser", "Medal", "MedalEncoder",
        "lghub", "lghub_system_tray", "LogiOptionsPlus", "logioptionsplus_agent",
        "SteelSeriesGG", "iCUE", "ArmouryCrate", "NZXT CAM",
        "RazerCentral", "Razer Synapse 3", "RazerAppEngine",
        "StreamDeck", "ElgatoAudioControlServer", "ShareX",
        "PowerToys", "PowerToys.FancyZones", "PowerToys.PowerLauncher", "PowerToys.Settings",
        "MSIAfterburner", "RTSS", "PresentMon", "CrashReportClient", "UnrealCEFSubProcess",
    };

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint STILL_ACTIVE = 259;

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    /// <summary>
    /// Fast (~1 µs) Win32 liveness check for a known PID (zero Process.GetProcesses() snapshot).
    /// Returns false as soon as the process has exited, even if another handle keeps its kernel object around.
    /// </summary>
    public static bool IsProcessAlive(int pid)
    {
        if (pid <= 4) return false;
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (h == IntPtr.Zero)
        {
            // ERROR_ACCESS_DENIED (5) means a protected anti-cheat process still exists;
            // ERROR_INVALID_PARAMETER (87) means the PID no longer exists.
            return System.Runtime.InteropServices.Marshal.GetLastWin32Error() == 5;
        }
        try
        {
            return GetExitCodeProcess(h, out uint code) && code == STILL_ACTIVE;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    public static bool IsIgnoredProcess(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return true;
        return IgnoredProcesses.Contains(StripExe(rawName));
    }

    public static string ResolveCanonicalGameTitle(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return "";
        string clean = CustomGpuProfile.NormalizeGameToken(rawName);
        if (string.IsNullOrWhiteSpace(clean)) return "";

        if (KnownGames.TryGetValue(clean, out var known))
            return known.Title;

        foreach (var kv in KnownGames)
        {
            if (CustomGpuProfile.NormalizeGameToken(kv.Value.Title).Equals(clean, StringComparison.OrdinalIgnoreCase))
                return kv.Value.Title;
        }
        return clean;
    }

    public static string? ResolveExeForGameTitle(
        string gameName,
        IReadOnlyList<DiscoveredGame> library,
        ActiveGameInfo? activeGame)
    {
        if (string.IsNullOrWhiteSpace(gameName)) return null;
        string normTarget = CustomGpuProfile.NormalizeGameToken(gameName);

        if (activeGame != null &&
            CustomGpuProfile.NormalizeGameToken(activeGame.Name).Equals(normTarget, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(activeGame.ExeName))
            return activeGame.ExeName;

        var libMatch = library.FirstOrDefault(g =>
            CustomGpuProfile.NormalizeGameToken(g.Name).Equals(normTarget, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(g.ExeName));
        if (libMatch?.ExeName != null)
            return libMatch.ExeName;

        foreach (var kv in KnownGames)
        {
            if (CustomGpuProfile.NormalizeGameToken(kv.Value.Title).Equals(normTarget, StringComparison.OrdinalIgnoreCase))
                return kv.Key.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? kv.Key : kv.Key + ".exe";
        }

        return gameName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? gameName : null;
    }

    public ActiveGameInfo? DetectRunningGame(
        IReadOnlyList<DiscoveredGame> library,
        IReadOnlyList<string> customExes,
        string? presentMonProcess = null)
    {
        var libByExe = new Dictionary<string, DiscoveredGame>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in library)
        {
            if (!string.IsNullOrWhiteSpace(g.ExeName))
                libByExe[StripExe(g.ExeName)] = g;
        }
        var customSet = new HashSet<string>(customExes.Select(StripExe), StringComparer.OrdinalIgnoreCase);

        int? livePresentPid = null;
        string? presentClean = !string.IsNullOrWhiteSpace(presentMonProcess) ? StripExe(presentMonProcess) : null;
        if (presentClean != null && IgnoredProcesses.Contains(presentClean))
            presentClean = null;

        var allProcs = Array.Empty<Process>();
        try
        {
            allProcs = Process.GetProcesses();
            foreach (var p in allProcs)
            {
                string procName = p.ProcessName;
                if (IgnoredProcesses.Contains(procName)) continue;
                if (!IsProcessAlive(p.Id)) continue;

                if (presentClean != null && procName.Equals(presentClean, StringComparison.OrdinalIgnoreCase))
                    livePresentPid ??= p.Id;

                if (libByExe.TryGetValue(procName, out var disc))
                {
                    var dlss = disc.Upscalers.FirstOrDefault(u => u.Kind == "dlss");
                    string genre = InferGenre(disc.Name, procName);
                    return new ActiveGameInfo
                    {
                        Name = disc.Name,
                        ExeName = procName + ".exe",
                        ProcessId = p.Id,
                        Launcher = disc.Launcher,
                        Genre = genre,
                        ModSafe = disc.ModSafe,
                        DlssVersion = dlss?.Version,
                        HasFsr = disc.Upscalers.Any(u => u.Kind == "fsr"),
                        HasXess = disc.Upscalers.Any(u => u.Kind == "xess"),
                    };
                }

                if (KnownGames.TryGetValue(procName, out var known))
                {
                    return new ActiveGameInfo
                    {
                        Name = known.Title,
                        ExeName = procName + ".exe",
                        ProcessId = p.Id,
                        Launcher = "pc",
                        Genre = known.Genre,
                        ModSafe = known.Genre != "Competitive FPS" && known.Genre != "Battle Royale",
                    };
                }

                if (customSet.Contains(procName))
                {
                    return new ActiveGameInfo
                    {
                        Name = procName,
                        ExeName = procName + ".exe",
                        ProcessId = p.Id,
                        Launcher = "custom",
                        Genre = "PC Game",
                    };
                }
            }
        }
        catch { }
        finally
        {
            foreach (var p in allProcs)
            {
                try { p.Dispose(); } catch { }
            }
        }

        // Fallback: if PresentMon is capturing a live 3D app not in our lists,
        // ONLY report it if a live OS process with that name still exists (never revive an exited game!).
        if (presentClean != null && livePresentPid.HasValue)
        {
            return new ActiveGameInfo
            {
                Name = presentClean,
                ExeName = presentClean + ".exe",
                ProcessId = livePresentPid.Value,
                Launcher = "3d",
                Genre = "PC Game",
            };
        }

        return null;
    }

    public GameOptimizationPlan BuildPlan(ActiveGameInfo? game, TelemetrySnapshot t, string profileId)
    {
        string norm = NvmlService.NormalizeProfileId(profileId);
        string goalLabel = NvmlService.GetProfileDisplayName(norm);

        double vramGbTotal = Math.Round(t.VramTotalMb / 1024.0, 0);
        double vramGbUsed = Math.Round(t.VramUsedMb / 1024.0, 1);
        double vramPct = t.VramTotalMb > 0 ? (t.VramUsedMb * 100.0 / t.VramTotalMb) : 0;
        bool isCompetitive = game?.Genre is "Competitive FPS" or "Battle Royale" or "MOBA / Esports" or "Competitive Esports";
        bool hasGame = game != null;
        bool underLoad = t.GpuLoadPercent >= 25 || hasGame;

        // 1. Live Bottleneck Detection — only diagnose GPU Busy vs FrameTime when a game is actually running or GPU is loaded!
        string badge = "READY";
        string severity = "ok";
        string diagnosis;
        bool cpuBound = false;
        bool vramCapped = false;
        bool gpuBound = false;
        bool hasGpuBusy = (hasGame || t.GpuLoadPercent >= 25) && t.FrametimeMs >= 0.5 && t.GpuBusyMs >= 0.2;

        if (t.ActiveGameVramSpilloverMb >= 300)
        {
            vramCapped = true;
            badge = "VRAM SPILLOVER";
            severity = "critical";
            string hogNote = !string.IsNullOrEmpty(t.TopBackgroundVramHogs) ? $" (Bg: {t.TopBackgroundVramHogs})" : "";
            diagnosis = $"Spilling {t.ActiveGameVramSpilloverMb} MB to system RAM{hogNote} — drop Textures 1 step or offload desktop apps to iGPU.";
        }
        else if (t.IsLsfgActive && vramPct >= 92)
        {
            vramCapped = true;
            badge = "LSFG VRAM FULL";
            severity = "warn";
            string lsfgFpsDesc = t.FpsBaseCurrent > 0 ? $"{t.FpsBaseCurrent:F0}→{t.FpsCurrent:F0} FPS" : $"{t.FpsCurrent:F0} FPS";
            diagnosis = $"VRAM {vramGbUsed:F1}/{vramGbTotal:F0} GB during LSFG ({lsfgFpsDesc}) — drop Textures 1 step or use LSFG 3.1 Perf.";
        }
        else if (t.IsLsfgActive && t.GpuLoadPercent >= 96)
        {
            gpuBound = true;
            badge = "LSFG STARVED";
            severity = "warn";
            string lsfgFpsDesc = t.FpsBaseCurrent > 0 ? $"{t.FpsBaseCurrent:F0}→{t.FpsCurrent:F0} FPS" : $"{t.FpsCurrent:F0} FPS";
            diagnosis = $"GPU at {t.GpuLoadPercent}% during LSFG ({lsfgFpsDesc}) — cap base FPS (45–60) or use LSFG 3.1 Perf.";
        }
        else if (vramPct >= 88)
        {
            vramCapped = true;
            badge = "VRAM-CAPPED";
            severity = "critical";
            diagnosis = $"VRAM {vramGbUsed:F1}/{vramGbTotal:F0} GB — drop Textures 1 step.";
        }
        else if (hasGpuBusy)
        {
            double ratio = t.GpuBusyMs / t.FrametimeMs;
            double cpuDeltaMs = Math.Max(0, Math.Round(t.FrametimeMs - t.GpuBusyMs, 1));
            if (ratio >= 0.88)
            {
                gpuBound = true;
                badge = $"GPU-BOUND ({Math.Round(ratio * 100)}%)";
                severity = t.TempC >= 80 ? "warn" : "ok";
                diagnosis = $"GPU Busy {t.GpuBusyMs:F1} ms / Frame {t.FrametimeMs:F1} ms — lower Volumetrics or use DLSS for more FPS.";
            }
            else if (ratio <= 0.72)
            {
                cpuBound = true;
                badge = $"CPU-BOUND (+{cpuDeltaMs:F1}ms)";
                severity = "warn";
                diagnosis = $"GPU Busy {t.GpuBusyMs:F1} ms / Frame {t.FrametimeMs:F1} ms — CPU-limited (trim View Distance / Crowds).";
            }
            else
            {
                badge = "BALANCED";
                diagnosis = $"GPU Busy {t.GpuBusyMs:F1} ms / Frame {t.FrametimeMs:F1} ms — GPU & CPU well-matched.";
            }
        }
        else if (underLoad && t.GpuLoadPercent >= 92)
        {
            gpuBound = true;
            badge = "GPU-BOUND";
            severity = t.TempC >= 80 ? "warn" : "ok";
            diagnosis = $"GPU at {t.GpuLoadPercent}% — lower Volumetrics or enable DLSS for more FPS.";
        }
        else if (underLoad && t.GpuLoadPercent >= 12 && t.GpuLoadPercent < 75 && t.CpuLoadPercent >= 62)
        {
            cpuBound = true;
            badge = "CPU-BOUND";
            severity = "warn";
            diagnosis = $"CPU-limited (GPU {t.GpuLoadPercent}% vs CPU {t.CpuLoadPercent}%) — trim View Distance / Crowds.";
        }
        else if (t.TempC >= 78)
        {
            badge = "WARM GPU";
            severity = "warn";
            diagnosis = $"GPU at {t.TempC}°C (Hotspot {t.HotspotTempC:F0}°C) — Smart Undervolt cuts heat.";
        }
        else
        {
            badge = hasGame ? "ACTIVE" : "STANDBY";
            diagnosis = hasGame
                ? $"{game!.Name} • {t.TempC}°C • {vramGbUsed:F1}/{vramGbTotal:F0} GB VRAM"
                : "Click a mode to tune GPU clocks & power.";
        }

        // 2. Unified 4-Profile Mapping (matches Overview, Undervolt, Overlay, and Game Profiles 1:1)
        string recProfId = norm;
        string recProfName = goalLabel;

        // 3. Crisp, Ultra-Scannable Hardware & Bottleneck Readout Chips
        var tips = new List<OptimizationTip>();

        if (norm == "max-power")
        {
            tips.Add(new OptimizationTip
            {
                Setting = "GPU Power & Boost",
                Recommendation = "Full BIOS Power · Uncapped Boost · +60 MHz V/F",
            });
            tips.Add(new OptimizationTip
            {
                Setting = "Upscaler & Latency",
                Recommendation = isCompetitive ? "Reflex On+Boost · Native / DLSS Qual" : "DLSS Balanced · Reflex On",
            });
            tips.Add(new OptimizationTip
            {
                Setting = vramCapped ? "VRAM Limit" : (cpuBound ? "CPU Bottleneck" : "Heavy Settings"),
                Recommendation = vramCapped ? "Drop Textures 1 Step" : (cpuBound ? "Trim Crowds & View Distance" : "Volumetrics Low · Shadows Med"),
            });
        }
        else if (norm == "quiet-uv")
        {
            tips.Add(new OptimizationTip
            {
                Setting = "GPU Power & Boost",
                Recommendation = "Stock Power · Lower Clock Cap · Coolest Fans",
            });
            tips.Add(new OptimizationTip
            {
                Setting = "Best For",
                Recommendation = "Quiet sessions · Lower heat & wattage (~0.88V)",
            });
            tips.Add(new OptimizationTip
            {
                Setting = vramCapped ? "VRAM Limit" : "Visuals",
                Recommendation = vramCapped ? "Drop Textures 1 Step" : $"Textures High ({vramGbTotal:F0} GB) · DLSS Qual",
            });
        }
        else if (norm == "balanced-uv")
        {
            tips.Add(new OptimizationTip
            {
                Setting = "GPU Power & Boost",
                Recommendation = "Full BIOS Power · Undervolt Cap · Steady MHz",
            });
            tips.Add(new OptimizationTip
            {
                Setting = "Upscaler",
                Recommendation = "DLSS / FSR Quality · Reflex On",
            });
            tips.Add(new OptimizationTip
            {
                Setting = vramCapped ? "VRAM Limit" : "Frame Pacing",
                Recommendation = vramCapped ? "Drop Textures 1 Step" : "Lower voltage/heat with full wattage headroom",
            });
        }
        else // stock
        {
            tips.Add(new OptimizationTip
            {
                Setting = "GPU Power & Boost",
                Recommendation = "Factory Stock · 0 MHz V/F · Default Power",
            });
            tips.Add(new OptimizationTip
            {
                Setting = "Benchmark Baseline",
                Recommendation = "Record 15s Stock first to compare deltas",
            });
            tips.Add(new OptimizationTip
            {
                Setting = vramCapped ? "VRAM Limit" : (gpuBound ? "GPU-Bound" : "Status"),
                Recommendation = vramCapped ? "Drop Textures 1 Step" : (gpuBound ? "Try Balanced UV or Max Power" : "Clean factory NVIDIA defaults"),
            });
        }

        return new GameOptimizationPlan
        {
            Goal = norm,
            GoalLabel = goalLabel,
            BottleneckBadge = badge,
            BottleneckSeverity = severity,
            LiveDiagnosis = diagnosis,
            RecommendedGpuProfileId = recProfId,
            RecommendedGpuProfileName = recProfName,
            Tips = tips,
        };
    }

    public (bool Ok, string Message) ApplyGoalSystemActions(
        GameOptimizationPlan plan,
        ActiveGameInfo? game,
        NvmlService nvml)
    {
        return nvml.ApplyUnifiedProfile(plan.Goal);
    }

    public sealed class ProfileFpsForecast
    {
        public string ProfileId { get; init; } = "stock";
        public string Label { get; init; } = "Stock";
        public string PrimaryFpsText { get; init; } = "100% Baseline";
        public string SubText { get; init; } = "";
        public string DeltaText { get; init; } = "";
        public bool IsMeasured { get; init; }
        public bool IsLiveEstimate { get; init; }
    }

    /// <summary>
    /// 100% real electrical telemetry &amp; hardware specs for each GPU Tuning profile (zero FPS guesses):
    /// - Active profile: live Watts &amp; Voltage (mV) + real Core Clock MHz.
    /// - Inactive profiles: exact Clock Cap, V/F offset, and Power Limit spec.
    /// </summary>
    public List<ProfileFpsForecast> EstimateAllProfiles(
        TelemetrySnapshot t,
        NvmlService nvml,
        string activeProfileId,
        IReadOnlyList<CustomGpuProfile>? customProfiles = null)
    {
        bool isCustomActive = customProfiles != null && customProfiles.Any(c => c.Id.Equals(activeProfileId, StringComparison.OrdinalIgnoreCase));
        string active = isCustomActive ? activeProfileId : NvmlService.NormalizeProfileId(activeProfileId);
        var rec = nvml.GetSmartUndervoltRecommendation();
        var quietPreset = rec.Presets.FirstOrDefault(p => p.Id == "quiet-uv");
        var balPreset = rec.Presets.FirstOrDefault(p => p.Id == "balanced-uv");
        var maxPreset = rec.Presets.FirstOrDefault(p => p.Id == "max-power");

        int quietCap = quietPreset?.MaxClockMhz ?? 1830;
        int quietOff = quietPreset?.CoreVfOffsetMhz ?? 90;
        int balCap = balPreset?.MaxClockMhz ?? 1920;
        int balOff = balPreset?.CoreVfOffsetMhz ?? 105;
        int maxOff = maxPreset?.CoreVfOffsetMhz ?? 60;

        string PrimarySpecFor(string id, CustomGpuProfile? cp)
        {
            if (cp != null)
                return cp.MaxClockMhz > 0 ? $"{cp.MaxClockMhz} MHz Cap" : "Uncapped Boost";
            return id switch
            {
                "quiet-uv" => $"{quietCap} MHz Cap",
                "balanced-uv" => $"{balCap} MHz Cap",
                "max-power" => "Uncapped Boost",
                _ => "Factory Default",
            };
        }

        string SubSpecFor(string id, CustomGpuProfile? cp)
        {
            if (cp != null)
            {
                int w = cp.PowerLimitW > 0 ? cp.PowerLimitW : nvml.PowerDefaultW;
                return $"{cp.CoreVfOffsetMhz:+#;-#;0} MHz V/F • {w}W";
            }
            return id switch
            {
                "quiet-uv" => $"+{quietOff} MHz UV • {nvml.PowerDefaultW}W",
                "balanced-uv" => $"+{balOff} MHz UV • {nvml.PowerMaxW}W",
                "max-power" => $"+{maxOff} MHz • {nvml.PowerMaxW}W",
                _ => $"Stock curve • {nvml.PowerDefaultW}W",
            };
        }

        var items = new List<(string Id, string Label, CustomGpuProfile? Custom)>
        {
            ("stock", "Stock", null),
            ("quiet-uv", "Quiet", null),
            ("balanced-uv", "Balanced", null),
            ("max-power", "Max Power", null),
        };
        if (customProfiles != null)
        {
            foreach (var cp in customProfiles)
                items.Add((cp.Id, cp.Name, cp));
        }

        var result = new List<ProfileFpsForecast>(items.Count);

        foreach (var (id, label, cp) in items)
        {
            bool isThisActive = id.Equals(active, StringComparison.OrdinalIgnoreCase);

            if (isThisActive && t.PowerDrawW > 0)
            {
                string primary = t.VoltageMv > 0
                    ? $"{t.PowerDrawW:F0}W · {t.VoltageMv:F0} mV"
                    : $"{t.PowerDrawW:F0}W · {t.CoreClockMhz} MHz";
                string sub = t.VoltageMv > 0
                    ? $"{t.CoreClockMhz} MHz • {SubSpecFor(id, cp)}"
                    : SubSpecFor(id, cp);

                result.Add(new ProfileFpsForecast
                {
                    ProfileId = id,
                    Label = label,
                    PrimaryFpsText = primary,
                    SubText = sub,
                    DeltaText = "ACTIVE",
                    IsMeasured = true,
                    IsLiveEstimate = false,
                });
                continue;
            }

            result.Add(new ProfileFpsForecast
            {
                ProfileId = id,
                Label = label,
                PrimaryFpsText = PrimarySpecFor(id, cp),
                SubText = SubSpecFor(id, cp),
                DeltaText = isThisActive ? "ACTIVE" : (cp != null ? "Custom" : ""),
                IsMeasured = isThisActive,
                IsLiveEstimate = false,
            });
        }

        return result;
    }

    private static string InferGenre(string name, string exe)
    {
        string combined = (name + " " + exe).ToLowerInvariant();
        if (combined.Contains("valorant") || combined.Contains("counter-strike") || combined.Contains("cs2") ||
            combined.Contains("overwatch") || combined.Contains("rivals") || combined.Contains("rainbow") ||
            combined.Contains("call of duty") || combined.Contains("finals") || combined.Contains("tarkov"))
            return "Competitive FPS";
        if (combined.Contains("fortnite") || combined.Contains("apex") || combined.Contains("pubg") || combined.Contains("warzone"))
            return "Battle Royale";
        if (combined.Contains("league") || combined.Contains("dota") || combined.Contains("rocket"))
            return "MOBA / Esports";
        if (combined.Contains("forza") || combined.Contains("f1") || combined.Contains("assetto") || combined.Contains("iracing"))
            return "Racing / Sim";
        return "AAA Action / RPG";
    }

    private static string StripExe(string name)
    {
        var n = name.Trim();
        return n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n[..^4] : n;
    }
}
