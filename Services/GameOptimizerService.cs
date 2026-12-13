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
        "Electron", "explorer", "dwm", "chrome", "msedge", "firefox", "brave", "Discord",
        "Spotify", "steam", "steamwebhelper", "EpicGamesLauncher", "RiotClientServices",
        "Code", "devenv", "SearchHost", "ShellExperienceHost", "StartMenuExperienceHost",
        "Taskmgr", "SystemSettings", "ApplicationFrameHost", "obs64", "NVIDIA Overlay",
    };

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

        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    string procName = p.ProcessName;
                    if (IgnoredProcesses.Contains(procName)) continue;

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
                finally
                {
                    p.Dispose();
                }
            }
        }
        catch { }

        // Fallback: if PresentMon is capturing a live 3D app not in our lists
        if (!string.IsNullOrWhiteSpace(presentMonProcess))
        {
            string clean = StripExe(presentMonProcess);
            if (!IgnoredProcesses.Contains(clean))
            {
                return new ActiveGameInfo
                {
                    Name = clean,
                    ExeName = clean + ".exe",
                    Launcher = "3d",
                    Genre = "PC Game",
                };
            }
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

        if (vramPct >= 88)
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
    /// Honest, physics-grounded FPS expectations per profile:
    /// 1) Measured 15s benchmark FPS if recorded for this game + profile.
    /// 2) Live PresentMon GPUBusy vs CPUBusy + Core Clock scaling when a game is running
    ///    (FrameTime_new = max(CPU_floor, GPUBusy / clock_scale) — automatically shows "CPU-limited" when GPU clocks can't add FPS!).
    /// 3) Honest clock-scaled % range on desktop standby (never invents fake absolute FPS numbers).
    /// </summary>
    public List<ProfileFpsForecast> EstimateAllProfiles(
        TelemetrySnapshot t,
        NvmlService nvml,
        ProfileBenchmarkService bench,
        string? gameName,
        string activeProfileId,
        IReadOnlyList<CustomGpuProfile>? customProfiles = null)
    {
        bool isCustomActive = customProfiles != null && customProfiles.Any(c => c.Id.Equals(activeProfileId, StringComparison.OrdinalIgnoreCase));
        string active = isCustomActive ? activeProfileId : NvmlService.NormalizeProfileId(activeProfileId);
        var rec = nvml.GetSmartUndervoltRecommendation();
        var quietPreset = rec.Presets.FirstOrDefault(p => p.Id == "quiet-uv");
        var balPreset = rec.Presets.FirstOrDefault(p => p.Id == "balanced-uv");

        int quietCap = quietPreset?.MaxClockMhz ?? 1830;
        int balCap = balPreset?.MaxClockMhz ?? 1920;
        // Real stock sustained gaming boost is ~30-45 MHz above the Balanced UV cap (not NVML's theoretical P0 ceiling of 2100 MHz!)
        int stockEstMhz = balCap + 30;
        int maxEstMhz = stockEstMhz + 55;

        // If user is currently running Stock or Max Power under game load, anchor that clock to live silicon reality!
        bool hasLiveGameFps = t.FpsCurrent >= 10 && t.CoreClockMhz >= 600 && (t.GpuLoadPercent >= 20 || !string.IsNullOrWhiteSpace(gameName));
        if (hasLiveGameFps)
        {
            if (active == "stock") stockEstMhz = t.CoreClockMhz;
            else if (active == "max-power") maxEstMhz = Math.Max(stockEstMhz + 30, t.CoreClockMhz);
        }

        // Also anchor to measured 15s benchmark clocks if recorded
        string benchGame = string.IsNullOrWhiteSpace(gameName) ? (t.ActivePresentProcess ?? "Live Load") : gameName;
        var entries = bench.GetEntries()
            .Where(e => string.IsNullOrWhiteSpace(gameName) || e.GameName.Equals(benchGame, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var stockBench = entries.FirstOrDefault(e => e.ProfileId == "stock");
        if (stockBench != null && stockBench.AvgClockMhz >= 600)
            stockEstMhz = stockBench.AvgClockMhz;

        int TargetMhzFor(string id, CustomGpuProfile? cp)
        {
            if (cp != null)
            {
                if (cp.MaxClockMhz > 0) return cp.MaxClockMhz;
                int offsetBoost = Math.Clamp(cp.CoreVfOffsetMhz / 2, -60, 75);
                return Math.Max(1200, stockEstMhz + offsetBoost);
            }
            return id switch
            {
                "quiet-uv" => quietCap,
                "balanced-uv" => balCap,
                "max-power" => maxEstMhz,
                _ => stockEstMhz,
            };
        }

        string SpecFor(string id, CustomGpuProfile? cp)
        {
            if (cp != null)
            {
                string capStr = cp.MaxClockMhz > 0 ? $"{cp.MaxClockMhz} MHz" : "Uncapped";
                int w = cp.PowerLimitW > 0 ? cp.PowerLimitW : nvml.PowerDefaultW;
                return $"{cp.CoreVfOffsetMhz:+#;-#;0} · {capStr} · {w}W";
            }
            return id switch
            {
                "quiet-uv" => $"{quietCap} MHz · {nvml.PowerDefaultW}W",
                "balanced-uv" => $"{balCap} MHz · {nvml.PowerMaxW}W",
                "max-power" => $"Uncapped · {nvml.PowerMaxW}W",
                _ => $"Default · {nvml.PowerDefaultW}W",
            };
        }

        double liveFrameMs = hasLiveGameFps ? 1000.0 / t.FpsCurrent : 0;
        double liveGpuBusyMs = hasLiveGameFps
            ? ((t.GpuBusyMs >= 0.2 && t.GpuBusyMs <= liveFrameMs * 1.15)
                ? t.GpuBusyMs
                : liveFrameMs * (Math.Clamp(t.GpuLoadPercent, 10, 100) / 100.0))
            : 0;
        bool currentlyGpuBound = hasLiveGameFps && liveFrameMs > 0 && (liveGpuBusyMs / liveFrameMs) >= 0.84;
        double cpuFloorMs = 0;
        if (hasLiveGameFps)
        {
            if (currentlyGpuBound)
                cpuFloorMs = t.CpuBusyMs >= 0.2 ? Math.Min(t.CpuBusyMs, liveFrameMs * 0.92) : liveFrameMs * 0.75;
            else
                cpuFloorMs = Math.Max(liveFrameMs, t.CpuBusyMs);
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
            var measured = entries.FirstOrDefault(e => e.ProfileId.Equals(id, StringComparison.OrdinalIgnoreCase) && e.AvgFps > 0);
            bool isThisActive = id.Equals(active, StringComparison.OrdinalIgnoreCase);

            if (hasLiveGameFps)
            {
                double estFps;
                if (isThisActive)
                {
                    // Active profile ALWAYS matches live FPS readout (never contradicted by an older menu/loading average!)
                    estFps = t.FpsCurrent;
                }
                else
                {
                    double r = TargetMhzFor(id, cp) / (double)Math.Max(600, t.CoreClockMhz);
                    // ~85% of GPU frame time scales with core clock; ~15% is VRAM bandwidth / fixed-function
                    double gpuScale = Math.Clamp(1.0 + 0.85 * (r - 1.0), 0.72, 1.22);
                    double newGpuBusy = liveGpuBusyMs / gpuScale;
                    double newFrameMs = Math.Max(cpuFloorMs, newGpuBusy);
                    estFps = 1000.0 / Math.Max(0.5, newFrameMs);
                }

                double deltaPct = ((estFps - t.FpsCurrent) / Math.Max(1.0, t.FpsCurrent)) * 100.0;
                string sub;
                string badgeTxt;
                if (isThisActive)
                {
                    sub = measured != null
                        ? $"Avg {measured.AvgFps:F0} • {t.PowerDrawW:F0}W • {t.CoreClockMhz} MHz"
                        : $"Live now • {t.PowerDrawW:F0}W • {t.CoreClockMhz} MHz";
                    badgeTxt = "LIVE";
                }
                else if (!currentlyGpuBound)
                {
                    sub = measured != null
                        ? $"CPU-limited • Avg {measured.AvgFps:F0} ({measured.AvgPowerW:F0}W)"
                        : $"CPU-limited • {SpecFor(id, cp)}";
                    badgeTxt = "CPU-bound";
                }
                else
                {
                    sub = measured != null
                        ? $"Avg {measured.AvgFps:F0} ({measured.AvgPowerW:F0}W) • Est. {deltaPct:+0.0;-0.0;0.0}%"
                        : $"Est. ({deltaPct:+0.0;-0.0;0.0}%) • {SpecFor(id, cp)}";
                    badgeTxt = cp != null ? "Custom" : "Est.";
                }

                result.Add(new ProfileFpsForecast
                {
                    ProfileId = id,
                    Label = label,
                    PrimaryFpsText = isThisActive ? $"{estFps:F0} FPS" : $"~{estFps:F0} FPS",
                    SubText = sub,
                    DeltaText = badgeTxt,
                    IsMeasured = isThisActive,
                    IsLiveEstimate = !isThisActive,
                });
                continue;
            }

            if (measured != null)
            {
                string delta = "";
                if (id != "stock" && stockBench != null && stockBench.AvgFps > 0)
                {
                    double d = measured.AvgFps - stockBench.AvgFps;
                    delta = $"{d:+0.0;-0.0;0.0} vs Stock";
                }
                else if (id == "stock")
                {
                    delta = "Last Measured";
                }

                result.Add(new ProfileFpsForecast
                {
                    ProfileId = id,
                    Label = label,
                    PrimaryFpsText = $"{measured.AvgFps:F0} FPS ✓",
                    SubText = $"Measured • {measured.AvgPowerW:F0}W • {measured.AvgTempC}°C",
                    DeltaText = delta,
                    IsMeasured = true,
                    IsLiveEstimate = false,
                });
                continue;
            }

            {
                // Desktop standby: honest clock-scaled relative range for GPU-bound games (zero fake absolute FPS!)
                double ratio = TargetMhzFor(id, cp) / (double)Math.Max(600, stockEstMhz);
                double relPct = Math.Round((1.0 + 0.85 * (ratio - 1.0)) * 100.0);
                string primary = cp != null
                    ? $"~{Math.Clamp(relPct - 1, 75, 108):F0}–{Math.Clamp(relPct + 1, 77, 110):F0}% FPS"
                    : id switch
                    {
                        "stock" => "100% Baseline",
                        "quiet-uv" => $"~{Math.Min(98, relPct - 1):F0}–{Math.Min(99, relPct + 1):F0}% FPS",
                        "balanced-uv" => $"~{Math.Min(100, relPct):F0}–{Math.Max(100, relPct + 2):F0}% FPS",
                        "max-power" => $"~{Math.Max(101, relPct):F0}–{Math.Max(104, relPct + 2):F0}% FPS",
                        _ => "100% FPS",
                    };
                string note = cp != null
                    ? SpecFor(id, cp)
                    : id switch
                    {
                        "quiet-uv" => $"Coolest • {SpecFor(id, null)}",
                        "balanced-uv" => $"Cooler & steady • {SpecFor(id, null)}",
                        "max-power" => $"Peak boost • {SpecFor(id, null)}",
                        _ => $"Factory default • {SpecFor(id, null)}",
                    };

                result.Add(new ProfileFpsForecast
                {
                    ProfileId = id,
                    Label = label,
                    PrimaryFpsText = primary,
                    SubText = note,
                    DeltaText = cp != null ? "Custom" : "GPU-bound est.",
                    IsMeasured = false,
                    IsLiveEstimate = false,
                });
            }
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
