using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ElectronNative.Models;
using ElectronNative.Services;

int passed = 0;
int failed = 0;

void Assert(bool condition, string label)
{
    if (condition)
    {
        passed++;
        Console.WriteLine($"  [PASS] {label}");
    }
    else
    {
        failed++;
        Console.Error.WriteLine($"  [FAIL] {label}");
    }
}

string tmpRoot = Path.Combine(Path.GetTempPath(), "electron-win-tests-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(tmpRoot);

try
{
    Console.WriteLine("=== Electron Windows Automated Test Suite ===");

    // 1. Smart Profile Advisor: Goal Auto-Defaults (case-insensitive)
    Assert(ProfileDiffService.RecommendDefaultGoal("Overwatch®") == "competitive", "Goal default: Overwatch -> competitive");
    Assert(ProfileDiffService.RecommendDefaultGoal("Battlefield™ 6") == "competitive", "Goal default: Battlefield 6 -> competitive");
    Assert(ProfileDiffService.RecommendDefaultGoal("counter-strike 2") == "competitive", "Goal default: lowercase CS2 -> competitive");
    Assert(ProfileDiffService.RecommendDefaultGoal("The Witcher 3: Wild Hunt") == "balanced", "Goal default: RPG -> balanced");

    // 2. Smart Profile Advisor: Kneedle Pareto V/F Knee + Multi-Profile A/B + Welch's t-test + CMOS Physics + Goal Modes
    string diffDir = Path.Combine(tmpRoot, "diff");
    Directory.CreateDirectory(diffDir);
    var diffSvc = new ProfileDiffService(diffDir);

    // Feed a realistic RTX 3070 V/F curve across voltage bins (780mV..1075mV) with a sharp power wall above ~950mV
    var vfPoints = new (double Mv, int Clk, double Watts)[]
    {
        (790, 1680, 118), (825, 1740, 130), (860, 1800, 144),
        (895, 1860, 160), (930, 1920, 178), (965, 1950, 202),
        (1000, 1965, 224), (1035, 1980, 244), (1070, 1995, 260),
    };
    foreach (var pt in vfPoints)
    {
        for (int s = 0; s < 5; s++)
        {
            diffSvc.RecordSample("Battlefield 6", "stock", "Stock", new TelemetrySnapshot
            {
                FpsCurrent = 112 + (s % 3),
                FpsOnePercentLow = 84,
                FpsZeroPointOnePercentLow = 68,
                GpuLoadPercent = 96,
                TempC = 70,
                HotspotTempC = 82,
                PowerDrawW = pt.Watts,
                PowerLimitW = 220,
                CoreClockMhz = pt.Clk,
                CoreVfOffsetMhz = 0,
                VoltageMv = pt.Mv,
                VramUsedMb = 6200,
                VramTotalMb = 8192,
                ThrottleReason = pt.Watts >= 220 ? "Power Limit" : null,
            }, bypassSettle: true);
        }
    }

    // Add Balanced UV (sweet spot), Quiet UV (whisper), and Max Power (competitive peak) samples
    for (int s = 0; s < 35; s++)
    {
        diffSvc.RecordSample("Battlefield 6", "balanced-uv", "Balanced", new TelemetrySnapshot
        {
            FpsCurrent = 132 + (s % 3),
            FpsOnePercentLow = 107,
            FpsZeroPointOnePercentLow = 92,
            GpuLoadPercent = 94,
            TempC = 58,
            HotspotTempC = 69,
            PowerDrawW = 165,
            PowerLimitW = 220,
            CoreClockMhz = 1980,
            CoreVfOffsetMhz = 120,
            VoltageMv = 915,
            VramUsedMb = 6200,
            VramTotalMb = 8192,
        }, bypassSettle: true);

        diffSvc.RecordSample("Battlefield 6", "quiet-uv", "Quiet", new TelemetrySnapshot
        {
            FpsCurrent = 127 + (s % 2),
            FpsOnePercentLow = 105,
            FpsZeroPointOnePercentLow = 91,
            GpuLoadPercent = 92,
            TempC = 52,
            HotspotTempC = 62,
            PowerDrawW = 142,
            PowerLimitW = 220,
            CoreClockMhz = 1875,
            CoreVfOffsetMhz = 105,
            VoltageMv = 850,
            VramUsedMb = 6200,
            VramTotalMb = 8192,
        }, bypassSettle: true);

        diffSvc.RecordSample("Battlefield 6", "max-power", "Max Power", new TelemetrySnapshot
        {
            FpsCurrent = 138 + (s % 2),
            FpsOnePercentLow = 115,
            FpsZeroPointOnePercentLow = 103,
            GpuLoadPercent = 98,
            TempC = 69,
            HotspotTempC = 80,
            PowerDrawW = 235,
            PowerLimitW = 264,
            CoreClockMhz = 2055,
            CoreVfOffsetMhz = 60,
            VoltageMv = 1035,
            VramUsedMb = 6200,
            VramTotalMb = 8192,
        }, bypassSettle: true);
    }

    var knee = diffSvc.FindEmpiricalVfKnee("Battlefield 6");
    Assert(knee != null && knee.PopulatedBins >= 6 && knee.KneeVoltageMv >= 850 && knee.KneeVoltageMv <= 1040,
        $"Kneedle empirical V/F knee solved ({knee?.KneeVoltageMv} mV @ {knee?.KneeBaseClockMhz} MHz, {knee?.PopulatedBins} bins)");
    Assert(knee != null && knee.PostKneeWattsPer15Mhz >= knee.PreKneeWattsPer15Mhz,
        $"Kneedle detects rising W/15MHz power wall (pre={knee?.PreKneeWattsPer15Mhz:F1}, post={knee?.PostKneeWattsPer15Mhz:F1})");

    var gpuRec = new SmartUndervoltRecommendation
    {
        Architecture = "NVIDIA Ampere (RTX 30-Series)",
        GpuName = "NVIDIA GeForce RTX 3070",
        StockDefaultPowerW = 220,
        StockMaxBoostMhz = 2010,
        Presets = new List<GpuProfilePreset>
        {
            new() { Id = "uv-quiet", Name = "Quiet", CoreVfOffsetMhz = 105, MaxClockMhz = 1830, PowerLimitPct = 85, MemVfOffsetMhz = 0 },
            new() { Id = "uv-sweet", Name = "Balanced", CoreVfOffsetMhz = 120, MaxClockMhz = 1920, PowerLimitPct = 100, MemVfOffsetMhz = 200 },
            new() { Id = "uv-perf", Name = "Max Power", CoreVfOffsetMhz = 60, MaxClockMhz = 0, PowerLimitPct = 120, MemVfOffsetMhz = 400 },
        }
    };

    var recBalanced = diffSvc.EvaluateRecommendation(
        gpuRec, powerMaxW: 264, learnedSafeMaxVfOffsetMhz: 135, learnedSafeMaxMemOffsetMhz: 500,
        supportsVfOffset: true, existingCustomProfiles: Array.Empty<CustomGpuProfile>(),
        gameName: "Battlefield 6", minSecondsPerProfile: 20, advisorGoal: "balanced");
    Assert(recBalanced != null && recBalanced.IsReady && recBalanced.WinnerProfileId == "balanced-uv",
        $"Advisor (Balanced) picks Pareto winner Balanced (got {recBalanced?.WinnerProfileId})");
    Assert(recBalanced != null && !string.IsNullOrWhiteSpace(recBalanced.StatisticalNote),
        $"Advisor computes Welch's t-test statistical confidence ({recBalanced?.StatisticalNote})");
    Assert(recBalanced != null && recBalanced.CustomProposals.Count >= 1 &&
           recBalanced.CustomProposals.All(p => p.CoreVfOffsetMhz <= 135 && !string.IsNullOrWhiteSpace(p.PhysicsForecast)),
        $"Advisor generates Crash-Guard-bounded proposals with CMOS physics forecast ({recBalanced?.CustomProposals.Count} proposals)");

    var recWhisper = diffSvc.EvaluateRecommendation(
        gpuRec, powerMaxW: 264, learnedSafeMaxVfOffsetMhz: 135, learnedSafeMaxMemOffsetMhz: 500,
        supportsVfOffset: true, existingCustomProfiles: Array.Empty<CustomGpuProfile>(),
        gameName: "Battlefield 6", minSecondsPerProfile: 20, advisorGoal: "whisper");
    Assert(recWhisper != null && recWhisper.ActiveGoal == "whisper" && recWhisper.WinnerProfileId == "quiet-uv",
        $"Advisor (Whisper) picks lowest-power Quiet profile (got {recWhisper?.WinnerProfileId})");

    var recComp = diffSvc.EvaluateRecommendation(
        gpuRec, powerMaxW: 264, learnedSafeMaxVfOffsetMhz: 135, learnedSafeMaxMemOffsetMhz: 500,
        supportsVfOffset: true, existingCustomProfiles: Array.Empty<CustomGpuProfile>(),
        gameName: "Battlefield 6", minSecondsPerProfile: 20, advisorGoal: "competitive");
    Assert(recComp != null && recComp.ActiveGoal == "competitive" && recComp.WinnerProfileId == "max-power",
        $"Advisor (Competitive) picks highest-FPS Max Power profile (got {recComp?.WinnerProfileId})");

    string csvPath = Path.Combine(tmpRoot, "bf6-diff.csv");
    diffSvc.ExportCsv(csvPath, "Battlefield 6");
    Assert(File.Exists(csvPath) && File.ReadAllText(csvPath).Contains("Balanced"),
        "ProfileDiffService CSV export writes valid comparison table");

    // 3. System Health Audit: 4-pillar rollup, load-aware thermal physics, ReBAR, SMBIOS DIMMs, plain-text report
    string healthDir = Path.Combine(tmpRoot, "health");
    Directory.CreateDirectory(healthDir);
    var healthSvc = new HealthAuditService(healthDir);

    var mockSpecsSymmetric = new SystemHardwareSpecs
    {
        CpuName = "Intel Core i9-10900K",
        BoardManufacturer = "ASUS",
        BoardProduct = "TUF GAMING B560M-PLUS WIFI",
        TotalRamGb = 32,
        RamType = "DDR4",
        RamSpeedMts = 3200,
        Dimms = new List<RamDimmSpec>
        {
            new() { Slot = "DIMM_A2", SizeGb = 16, SpeedMts = 3200, MemoryType = "DDR4" },
            new() { Slot = "DIMM_B2", SizeGb = 16, SpeedMts = 3200, MemoryType = "DDR4" },
        }
    };

    // 3a. Under Load: 28C hotspot delta -> action; 256MB BAR1 -> warn + Hardware pillar says ReBAR Off
    var loadHotSnap = new TelemetrySnapshot
    {
        TempC = 68, HotspotTempC = 96, GpuLoadPercent = 96, PowerDrawW = 215,
        VramTotalMb = 8192, RamUsedGb = 14, RamTotalGb = 32, PcieLink = "PCIe Gen 4 x16"
    };
    var hotReport = healthSvc.RunAudit(mockSpecsSymmetric, loadHotSnap.PcieLink, loadHotSnap, bar1TotalMb: 256);
    Assert(hotReport.Pillars.Count == 4, "Health audit produces 4 pillars (Hardware, Storage, Stability, Gaming OS)");
    Assert(hotReport.Items.First(i => i.Id == "thermal-health").Status == "action",
        "Thermal check flags 28C hotspot delta under load as action");
    var rebarWarnItem = hotReport.Items.First(i => i.Id == "rebar");
    Assert(rebarWarnItem.Status == "warn" && rebarWarnItem.CurrentValue.Contains("Disabled"),
        "ReBAR check flags 256 MB BAR1 on 8 GB VRAM as Disabled");
    Assert(hotReport.Pillars.First(p => p.Name == "Hardware").Subtext.Contains("ReBAR Off"),
        "Hardware pillar surfaces 'ReBAR Off' when ReBAR is disabled");

    // 3b. Under Load healthy delta (12C) + ReBAR Enabled (8192 MB) + 2 Symmetric DIMMs
    var loadHealthySnap = new TelemetrySnapshot
    {
        TempC = 64, HotspotTempC = 76, GpuLoadPercent = 95, PowerDrawW = 200,
        VramTotalMb = 8192, RamUsedGb = 14, RamTotalGb = 32, PcieLink = "PCIe Gen 4 x16"
    };
    var okReport = healthSvc.RunAudit(mockSpecsSymmetric, loadHealthySnap.PcieLink, loadHealthySnap, bar1TotalMb: 8192);
    Assert(okReport.Items.First(i => i.Id == "thermal-health").Status == "optimal" &&
           okReport.Items.First(i => i.Id == "thermal-health").CurrentValue.Contains("Load"),
        "Thermal check verifies healthy 12C load delta as optimal (Load)");
    Assert(okReport.Items.First(i => i.Id == "rebar").Status == "optimal" &&
           okReport.Items.First(i => i.Id == "rebar").CurrentValue.Contains("Enabled"),
        "ReBAR check verifies 8192 MB BAR1 as Enabled");
    Assert(okReport.Items.First(i => i.Id == "ram-channel").CurrentValue.Contains("Symmetric"),
        "SMBIOS 2 matched DIMMs reported factually as Symmetric");

    // 3c. Idle physics check: 54C @ 4% load -> optimal (Idle); 64C @ 4% load -> action (above VBIOS 0-RPM)
    var idleOk = healthSvc.RunAudit(mockSpecsSymmetric, "PCIe Gen 4 x16",
        new TelemetrySnapshot { TempC = 54, HotspotTempC = 66, GpuLoadPercent = 4, PowerDrawW = 18, VramTotalMb = 8192, RamUsedGb = 12, RamTotalGb = 32 },
        bar1TotalMb: 8192);
    var idleHot = healthSvc.RunAudit(mockSpecsSymmetric, "PCIe Gen 4 x16",
        new TelemetrySnapshot { TempC = 64, HotspotTempC = 76, GpuLoadPercent = 4, PowerDrawW = 20, VramTotalMb = 8192, RamUsedGb = 30, RamTotalGb = 32 },
        bar1TotalMb: 8192);
    Assert(idleOk.Items.First(i => i.Id == "thermal-health").Status == "optimal" &&
           idleOk.Items.First(i => i.Id == "thermal-health").CurrentValue.Contains("Idle"),
        "Idle GPU 54C (within 0-RPM fan-stop band) marked optimal (Idle)");
    Assert(idleHot.Items.First(i => i.Id == "thermal-health").Status == "action",
        "Idle GPU 64C at 4% load flagged as action");
    Assert(idleHot.Items.First(i => i.Id == "ram-channel").Status == "warn",
        "94% live physical RAM utilization flagged as warn");

    // 3d. Single-channel 1-DIMM trap & plain-text report integrity
    var singleDimmSpecs = new SystemHardwareSpecs
    {
        CpuName = "Test CPU",
        TotalRamGb = 16,
        RamType = "DDR5",
        RamSpeedMts = 5600,
        Dimms = new List<RamDimmSpec> { new() { Slot = "DIMM_A2", SizeGb = 16, SpeedMts = 5600, MemoryType = "DDR5" } }
    };
    var singleDimmReport = healthSvc.RunAudit(singleDimmSpecs, "PCIe Gen 4 x16", loadHealthySnap, bar1TotalMb: 8192);
    Assert(singleDimmReport.Items.First(i => i.Id == "ram-channel").Status == "warn" &&
           singleDimmReport.Items.First(i => i.Id == "ram-channel").CurrentValue.Contains("Single-Channel"),
        "1 populated DIMM flagged as Single-Channel warn");

    string txtReport = HealthAuditService.FormatPlainTextReport(okReport, new SystemHardwareSpecs { CpuName = "Test CPU", TotalRamGb = 0 });
    Assert(txtReport.Contains("Overall Score:") && !txtReport.Contains("0 GB DDR"),
        "FormatPlainTextReport outputs full snapshot without '0 GB DDR' placeholder");

    // 4. Post-Match SessionLoggerService (24-bucket FPS sparkline + CSV export)
    string sessDir = Path.Combine(tmpRoot, "sessions");
    Directory.CreateDirectory(sessDir);
    var sessSvc = new SessionLoggerService(sessDir);
    sessSvc.StartSession("Overwatch", "Balanced");
    for (int i = 0; i < 24; i++)
    {
        sessSvc.RecordSample(new TelemetrySnapshot
        {
            FpsCurrent = i == 10 ? 75 : 210,
            FpsOnePercentLow = 148,
            FpsZeroPointOnePercentLow = 112,
            FrametimeMs = i == 10 ? 28.0 : 4.7,
            TempC = 58,
            HotspotTempC = 69,
            PowerDrawW = 162,
            VoltageMv = 915,
            CoreClockMhz = 1920,
            GpuLoadPercent = 88,
        });
    }
    var finishedSess = sessSvc.StopSession();
    Assert(finishedSess != null && finishedSess.AvgFps > 180 && finishedSess.FpsSparkline.Count > 0,
        $"SessionLoggerService recorded match (Avg={finishedSess?.AvgFps:F1} FPS, Sparkline={finishedSess?.FpsSparkline.Count} buckets)");
    string sessCsv = Path.Combine(tmpRoot, "sessions.csv");
    var csvRes = sessSvc.ExportCsv(sessCsv);
    Assert(csvRes.Ok && File.Exists(sessCsv), "SessionLoggerService CSV export succeeded");

    // 5. Silicon Auto-Calibrator (empirical From Data calibration)
    string cfgDir = Path.Combine(tmpRoot, "settings");
    var store = new SettingsStore(cfgDir);
    using var nvml = new NvmlService();
    var calSvc = new SiliconCalibratorService(nvml, store, diffSvc);
    var calRes = calSvc.TryCalibrateFromExistingTelemetry();
    Assert(calRes != null && calRes.IsCalibrated && calRes.SafeMaxVfOffsetMhz > 0 && calRes.KneeVoltageMv > 0,
        $"SiliconCalibratorService calibrated from empirical V/F knee ({calRes?.SiliconGrade}, +{calRes?.SafeMaxVfOffsetMhz} MHz, Knee={calRes?.KneeVoltageMv} mV)");

    // 6. SettingsStore, Game-Scoped Custom Profiles, Per-Game Extras, Modular HUD & Fan Curve
    var customProf = new CustomGpuProfile
    {
        Id = "custom-bf6",
        Name = "BF6 Sweet Spot",
        CoreVfOffsetMhz = 120,
        MaxClockMhz = 1950,
        PowerLimitW = 220,
        MemVfOffsetMhz = 300,
        ScopedGame = "Battlefield™ 6",
    };
    Assert(customProf.MatchesGame("Battlefield 6") && !customProf.MatchesGame("Overwatch"),
        "Game-scoped CustomGpuProfile matches target game and excludes other games");

    store.Settings.CustomProfiles.Add(customProf);
    store.Settings.PerGameProfiles["Battlefield 6"] = "custom-bf6";
    store.Settings.PerGameExtras["Battlefield 6"] = new PerGameExtraSettings { FanPreset = "balanced", FpsCap = 240 };
    store.Settings.Overlay.HudLayout = "stack";
    store.Settings.Overlay.HudFontScale = "lg";
    store.Settings.Overlay.ShowVram = true;
    store.Settings.Overlay.ShowProfile = true;
    store.Save();

    var reloaded = new SettingsStore(cfgDir);
    Assert(reloaded.Settings.CustomProfiles.Any(p => p.Id == "custom-bf6" && p.ScopedGame == "Battlefield™ 6"),
        "SettingsStore round-trips game-scoped custom profiles");
    Assert(reloaded.Settings.PerGameExtras.TryGetValue("Battlefield 6", out var ex) && ex.FanPreset == "balanced" && ex.FpsCap == 240,
        "SettingsStore round-trips per-game Fan Preset & Driver FPS Cap");
    Assert(reloaded.Settings.Overlay.ResolvedLayout == "stack" && reloaded.Settings.Overlay.HudFontScale == "lg" && reloaded.Settings.Overlay.ShowProfile,
        "SettingsStore round-trips Modular Mini-HUD layout, font scale & metric toggles");

    // Legacy OverlayConfig backwards-compatibility
    var legacyCard = new OverlayConfig { DetailedLayout = true, HudLayout = "" };
    var legacyBar = new OverlayConfig { DetailedLayout = false, HudLayout = "" };
    Assert(legacyCard.ResolvedLayout == "card" && legacyBar.ResolvedLayout == "bar",
        "OverlayConfig preserves legacy DetailedLayout -> card/bar backwards compatibility");

    // Fan curve monotonic interpolation via NvmlService
    nvml.FanCurve.TempLowC = 45; nvml.FanCurve.FanLowPct = 35;
    nvml.FanCurve.TempMidC = 65; nvml.FanCurve.FanMidPct = 60;
    nvml.FanCurve.TempHighC = 78; nvml.FanCurve.FanHighPct = 85;
    bool monotonic = true;
    int prevFan = 0;
    for (int t = 20; t <= 95; t++)
    {
        int p = nvml.EvaluateFanCurve(t);
        if (p < prevFan || p < 0 || p > 100) monotonic = false;
        prevFan = p;
    }
    Assert(monotonic && nvml.EvaluateFanCurve(45) == 35 && nvml.EvaluateFanCurve(65) == 60 && nvml.EvaluateFanCurve(78) == 85,
        "NvmlService.EvaluateFanCurve monotonic interpolation verified across 20C..95C");

    // 7. AutoAbTesterService guard & lifecycle validation
    var autoAb = new AutoAbTesterService(diffSvc, store, nvml, _ => (true, "ok"), (_, _, _) => { });
    var emptyStart = autoAb.Start("");
    Assert(!emptyStart.Ok && !autoAb.IsRunning, "AutoAbTesterService rejects empty game name cleanly");
    autoAb.Cancel();
    Assert(!autoAb.IsRunning, "AutoAbTesterService Cancel() leaves clean idle state");

    Console.WriteLine($"\nWindows Test Summary: {passed} passed, {failed} failed.");
    return failed == 0 ? 0 : 1;
}
finally
{
    try { Directory.Delete(tmpRoot, true); } catch { }
}
