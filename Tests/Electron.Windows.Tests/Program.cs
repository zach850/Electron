using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using ElectronNative.Models;
using ElectronNative.Services;
using ElectronNative.Windows;

if (args.Any(a => a.Equals("--bench", StringComparison.OrdinalIgnoreCase)))
{
    Console.WriteLine("=== Electron Windows Startup Micro-Benchmark (Optimized UI-Thread Path) ===");
    var total = Stopwatch.StartNew();
    var sw = Stopwatch.StartNew();
    void Mark(string label) { Console.WriteLine($"  {label,-44} {sw.ElapsedMilliseconds,5} ms"); sw.Restart(); }

    var bStore = new SettingsStore(); Mark("SettingsStore()");
    using var bNvml = new NvmlService(); Mark("NvmlService() [async CpuSensor]");
    using var bPcFans = new PcFanService(bNvml.CpuSensors, deferInit: true); Mark("PcFanService(deferInit: true)");
    var bFps = new FpsMonitorService(bStore.DataDirectory); Mark("FpsMonitorService()");
    var bHealth = new HealthAuditService(bStore.DataDirectory); Mark("HealthAuditService()");
    using var bWd = new StartupWatchdogService(bStore.DataDirectory, deferTaskCheck: true); Mark("StartupWatchdogService(deferTaskCheck)");
    var bSess = new SessionLoggerService(bStore.DataDirectory); Mark("SessionLoggerService()");
    var bOpt = new GameOptimizerService(); Mark("GameOptimizerService()");
    var bDrs = new NvidiaDrsService(); Mark("NvidiaDrsService() [ReadStatus deferred]");
    var bLs = new LosslessScalingService(); Mark("LosslessScalingService() [XML deferred]");
    var bHw = new HardwareSpecsService(); _ = bHw.GetSpecs(); Mark("HardwareSpecsService + GetSpecs()");
    var bDiff = new ProfileDiffService(bStore.DataDirectory); Mark("ProfileDiffService()");
    Console.WriteLine($"  {"TOTAL (pre-MainWindow.Show UI work)",-44} {total.ElapsedMilliseconds,5} ms");
    return 0;
}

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
    Console.WriteLine("=== Electron Windows Automated Test Suite (Robustness & Edge Cases) ===");

    // =========================================================================
    // 1. SMART PROFILE ADVISOR: GOAL DEFAULTS, MENU GATE & 2S SETTLE GUARD
    // =========================================================================
    Assert(ProfileDiffService.RecommendDefaultGoal("Overwatch®") == "competitive", "Goal default: Overwatch -> competitive");
    Assert(ProfileDiffService.RecommendDefaultGoal("Battlefield™ 6") == "competitive", "Goal default: Battlefield 6 -> competitive");
    Assert(ProfileDiffService.RecommendDefaultGoal("counter-strike 2") == "competitive", "Goal default: lowercase CS2 -> competitive");
    Assert(ProfileDiffService.RecommendDefaultGoal("The Witcher 3: Wild Hunt") == "balanced", "Goal default: RPG -> balanced");
    Assert(ProfileDiffService.RecommendDefaultGoal("") == "balanced", "Goal default: empty game -> balanced");

    string gateDir = Path.Combine(tmpRoot, "diff-gate");
    Directory.CreateDirectory(gateDir);
    var gateSvc = new ProfileDiffService(gateDir);
    // Low-load menu samples (<35% GPU) & low FPS (<20) must be filtered out
    for (int i = 0; i < 15; i++)
    {
        gateSvc.RecordSample("GateGame", "stock", "Stock", new TelemetrySnapshot
        {
            FpsCurrent = 60, GpuLoadPercent = 18, PowerDrawW = 45, TempC = 44, CoreClockMhz = 1200
        }, bypassSettle: false);
        gateSvc.RecordSample("GateGame", "stock", "Stock", new TelemetrySnapshot
        {
            FpsCurrent = 12, GpuLoadPercent = 90, PowerDrawW = 150, TempC = 60, CoreClockMhz = 1800
        }, bypassSettle: false);
    }
    // Immediate profile-switch samples within 2s settle window must also be discarded
    gateSvc.RecordSample("GateGame", "balanced-uv", "Balanced", new TelemetrySnapshot
    {
        FpsCurrent = 120, GpuLoadPercent = 95, PowerDrawW = 170, TempC = 60, CoreClockMhz = 1920
    }, bypassSettle: false);
    Assert(gateSvc.GetTrackedGameNames(minSecondsPerProfile: 1, minProfiles: 1).Count == 0,
        "Menu load gate (<35% GPU), FPS floor (<20) & 2s settle guard discard transient samples");

    // =========================================================================
    // 2. SMART PROFILE ADVISOR: KNEEDLE KNEE, WELCH T-TEST, GOALS & CRASH GUARD CEILING
    // =========================================================================
    string diffDir = Path.Combine(tmpRoot, "diff");
    Directory.CreateDirectory(diffDir);
    var diffSvc = new ProfileDiffService(diffDir);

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
                FpsCurrent = 112 + (s % 3), FpsOnePercentLow = 84, FpsZeroPointOnePercentLow = 68,
                GpuLoadPercent = 96, TempC = 70, HotspotTempC = 82, PowerDrawW = pt.Watts, PowerLimitW = 220,
                CoreClockMhz = pt.Clk, CoreVfOffsetMhz = 0, VoltageMv = pt.Mv, VramUsedMb = 6200, VramTotalMb = 8192,
                ThrottleReason = pt.Watts >= 220 ? "Power Limit" : null,
            }, bypassSettle: true);
        }
    }

    for (int s = 0; s < 35; s++)
    {
        diffSvc.RecordSample("Battlefield 6", "balanced-uv", "Balanced", new TelemetrySnapshot
        {
            FpsCurrent = 132 + (s % 3), FpsOnePercentLow = 107, FpsZeroPointOnePercentLow = 92,
            GpuLoadPercent = 94, TempC = 58, HotspotTempC = 69, PowerDrawW = 165, PowerLimitW = 220,
            CoreClockMhz = 1980, CoreVfOffsetMhz = 120, VoltageMv = 915, VramUsedMb = 6200, VramTotalMb = 8192,
        }, bypassSettle: true);

        diffSvc.RecordSample("Battlefield 6", "quiet-uv", "Quiet", new TelemetrySnapshot
        {
            FpsCurrent = 127 + (s % 2), FpsOnePercentLow = 105, FpsZeroPointOnePercentLow = 91,
            GpuLoadPercent = 92, TempC = 52, HotspotTempC = 62, PowerDrawW = 142, PowerLimitW = 220,
            CoreClockMhz = 1875, CoreVfOffsetMhz = 105, VoltageMv = 850, VramUsedMb = 6200, VramTotalMb = 8192,
        }, bypassSettle: true);

        diffSvc.RecordSample("Battlefield 6", "max-power", "Max Power", new TelemetrySnapshot
        {
            FpsCurrent = 138 + (s % 2), FpsOnePercentLow = 115, FpsZeroPointOnePercentLow = 103,
            GpuLoadPercent = 98, TempC = 69, HotspotTempC = 80, PowerDrawW = 235, PowerLimitW = 264,
            CoreClockMhz = 2055, CoreVfOffsetMhz = 60, VoltageMv = 1035, VramUsedMb = 6200, VramTotalMb = 8192,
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
            new() { Id = "quiet-uv", Name = "Quiet", CoreVfOffsetMhz = 105, MaxClockMhz = 1830, PowerLimitPct = 85, MemVfOffsetMhz = 0 },
            new() { Id = "balanced-uv", Name = "Balanced", CoreVfOffsetMhz = 120, MaxClockMhz = 1920, PowerLimitPct = 100, MemVfOffsetMhz = 200 },
            new() { Id = "max-power", Name = "Max Power", CoreVfOffsetMhz = 60, MaxClockMhz = 0, PowerLimitPct = 120, MemVfOffsetMhz = 400 },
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

    // Strict Crash Guard ceiling enforcement (+75 MHz learned max must clamp ALL custom proposals!)
    var recCapped = diffSvc.EvaluateRecommendation(
        gpuRec, powerMaxW: 264, learnedSafeMaxVfOffsetMhz: 75, learnedSafeMaxMemOffsetMhz: 200,
        supportsVfOffset: true, existingCustomProfiles: Array.Empty<CustomGpuProfile>(),
        gameName: "Battlefield 6", minSecondsPerProfile: 20, advisorGoal: "competitive");
    Assert(recCapped != null && recCapped.CustomProposals.Count >= 1 &&
           recCapped.CustomProposals.All(p => p.CoreVfOffsetMhz <= 75 && p.MemVfOffsetMhz <= 200),
        "Advisor strictly clamps all custom proposals to Crash Guard learned V/F & VRAM ceilings (+75/+200)");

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

    // Persistence reload + CSV export
    string csvPath = Path.Combine(tmpRoot, "bf6-diff.csv");
    diffSvc.ExportCsv(csvPath, "Battlefield 6");
    Assert(File.Exists(csvPath) && File.ReadAllText(csvPath).Contains("Balanced"),
        "ProfileDiffService CSV export writes valid comparison table");
    var reloadedDiff = new ProfileDiffService(diffDir);
    var (_, reloadedRows) = reloadedDiff.GetComparison(minSecondsPerProfile: 5, gameName: "Battlefield 6", minProfiles: 1);
    Assert(reloadedRows.Count >= 3, $"ProfileDiffService reloads persisted disk telemetry ({reloadedRows.Count} profiles)");

    // =========================================================================
    // 3. SINGLE-PROFILE ADVISOR + STUTTER ROOT-CAUSE + RENDER-QUEUE LATENCY GUARD
    // =========================================================================
    string singleDir = Path.Combine(tmpRoot, "diff-single");
    Directory.CreateDirectory(singleDir);
    var singleSvc = new ProfileDiffService(singleDir);
    for (int s = 0; s < 30; s++)
    {
        bool isHitchTick = s % 3 == 0;
        singleSvc.RecordSample("Overwatch", "stock", "Stock", new TelemetrySnapshot
        {
            FpsCurrent = 180,
            FpsOnePercentLow = 125,
            FpsZeroPointOnePercentLow = isHitchTick ? 22 : 110,
            FrametimeMs = isHitchTick ? 45.0 : 5.5,
            GpuBusyMs = isHitchTick ? 4.5 : 4.2,
            GpuLoadPercent = isHitchTick ? 62 : 70, // CPU/shader hitch (GPU load < 78%, GpuBusy/Frametime < 0.60)
            TempC = 58, HotspotTempC = 70, PowerDrawW = 155, PowerLimitW = 220,
            CoreClockMhz = 1890, VoltageMv = 965, VramUsedMb = 4200, VramTotalMb = 8192,
        }, bypassSettle: true);
    }
    var singleRec = singleSvc.EvaluateRecommendation(
        gpuRec, powerMaxW: 264, learnedSafeMaxVfOffsetMhz: 135, learnedSafeMaxMemOffsetMhz: 500,
        supportsVfOffset: true, existingCustomProfiles: Array.Empty<CustomGpuProfile>(),
        gameName: "Overwatch", minSecondsPerProfile: 20);
    Assert(singleRec != null && singleRec.IsReady && singleRec.CustomProposals.Count >= 1,
        "Instant Single-Profile Advisor produces proposals with zero manual profile switching");
    Assert(singleRec != null && !string.IsNullOrWhiteSpace(singleRec.StutterRootCause) &&
           singleRec.StutterRootCause.Contains("CPU", StringComparison.OrdinalIgnoreCase),
        $"Stutter Root-Cause Classifier identifies CPU/shader hitches ({singleRec?.StutterRootCause})");

    // Render-Queue Latency Saturation + Clock-Drop Stutters (99% GPU load, uncapped, Low Latency OFF)
    string queueDir = Path.Combine(tmpRoot, "diff-queue");
    Directory.CreateDirectory(queueDir);
    var queueSvc = new ProfileDiffService(queueDir);
    for (int s = 0; s < 30; s++)
    {
        bool isThrottleHitch = s % 3 == 0;
        queueSvc.RecordSample("Cyberpunk 2077", "stock", "Stock", new TelemetrySnapshot
        {
            FpsCurrent = 85,
            FpsOnePercentLow = 58,
            FpsZeroPointOnePercentLow = isThrottleHitch ? 20 : 52,
            FrametimeMs = isThrottleHitch ? 42.0 : 11.7,
            GpuBusyMs = isThrottleHitch ? 39.0 : 11.2,
            GpuLoadPercent = 99,
            TempC = 74, HotspotTempC = 86, PowerDrawW = 220, PowerLimitW = 220,
            CoreClockMhz = isThrottleHitch ? 1680 : 1890, VoltageMv = 1020,
            VramUsedMb = 6500, VramTotalMb = 8192,
            ThrottleReason = "Power Limit",
        }, bypassSettle: true);
    }
    var queueRec = queueSvc.EvaluateRecommendation(
        gpuRec, powerMaxW: 264, learnedSafeMaxVfOffsetMhz: 135, learnedSafeMaxMemOffsetMhz: 500,
        supportsVfOffset: true, existingCustomProfiles: Array.Empty<CustomGpuProfile>(),
        gameName: "Cyberpunk 2077", minSecondsPerProfile: 20, lowLatencyEnabled: false, drsFrameLimitFps: 0, monitorMaxHz: 144);
    Assert(queueRec != null && !string.IsNullOrWhiteSpace(queueRec.InputLatencyNote),
        $"Render-Queue Latency Guard flags 99% uncapped GPU saturation ({queueRec?.InputLatencyNote})");
    Assert(queueRec != null && !string.IsNullOrWhiteSpace(queueRec.StutterRootCause) &&
           (queueRec.StutterRootCause.Contains("Power", StringComparison.OrdinalIgnoreCase) ||
            queueRec.StutterRootCause.Contains("Clock", StringComparison.OrdinalIgnoreCase) ||
            queueRec.StutterRootCause.Contains("Throttle", StringComparison.OrdinalIgnoreCase)),
        $"Stutter Root-Cause Classifier identifies Power/Clock-drop hitches ({queueRec?.StutterRootCause})");

    // Corrupted profile-diff.json recovery
    string corruptDiffDir = Path.Combine(tmpRoot, "diff-corrupt");
    Directory.CreateDirectory(corruptDiffDir);
    File.WriteAllText(Path.Combine(corruptDiffDir, "profile-diff.json"), "{ corrupted_json: [1, 2, ");
    var recoveredDiff = new ProfileDiffService(corruptDiffDir);
    Assert(recoveredDiff.GetTrackedGameNames(1, 1).Count == 0,
        "ProfileDiffService recovers cleanly from corrupted profile-diff.json");

    // =========================================================================
    // 4. SYSTEM HEALTH AUDIT: EXHAUSTIVE BOUNDARY & DATA-HONESTY MATRIX
    // =========================================================================
    string healthDir = Path.Combine(tmpRoot, "health");
    Directory.CreateDirectory(healthDir);
    var healthSvc = new HealthAuditService(healthDir);

    var mockSpecsSymmetric = new SystemHardwareSpecs
    {
        CpuName = "Intel Core i9-10900K",
        BoardManufacturer = "ASUS",
        BoardProduct = "TUF GAMING B560M-PLUS WIFI",
        TotalRamGb = 32, RamType = "DDR4", RamSpeedMts = 3200,
        Dimms = new List<RamDimmSpec>
        {
            new() { Slot = "DIMM_A2", SizeGb = 16, SpeedMts = 3200, MemoryType = "DDR4" },
            new() { Slot = "DIMM_B2", SizeGb = 16, SpeedMts = 3200, MemoryType = "DDR4" },
        }
    };

    // 4a. Thermal Load boundaries: 15C optimal, 18C warn, 25C action, 85C core action
    var loadD15 = healthSvc.RunAudit(mockSpecsSymmetric, "PCIe Gen 4 x16",
        new TelemetrySnapshot { TempC = 64, HotspotTempC = 79, GpuLoadPercent = 95, PowerDrawW = 200, VramTotalMb = 8192, RamUsedGb = 14, RamTotalGb = 32 }, 8192);
    var loadD18 = healthSvc.RunAudit(mockSpecsSymmetric, "PCIe Gen 4 x16",
        new TelemetrySnapshot { TempC = 65, HotspotTempC = 83, GpuLoadPercent = 95, PowerDrawW = 200, VramTotalMb = 8192, RamUsedGb = 14, RamTotalGb = 32 }, 8192);
    var loadD25 = healthSvc.RunAudit(mockSpecsSymmetric, "PCIe Gen 4 x16",
        new TelemetrySnapshot { TempC = 66, HotspotTempC = 91, GpuLoadPercent = 95, PowerDrawW = 210, VramTotalMb = 8192, RamUsedGb = 14, RamTotalGb = 32 }, 8192);
    var load85C = healthSvc.RunAudit(mockSpecsSymmetric, "PCIe Gen 4 x16",
        new TelemetrySnapshot { TempC = 85, HotspotTempC = 95, GpuLoadPercent = 98, PowerDrawW = 220, VramTotalMb = 8192, RamUsedGb = 14, RamTotalGb = 32 }, 8192);

    Assert(loadD15.Pillars.Count == 4 && loadD15.Score is >= 0 and <= 100, "Health audit produces 4 pillars & clamped score 0..100");
    Assert(loadD15.Items.First(i => i.Id == "thermal-health").Status == "optimal" &&
           loadD15.Items.First(i => i.Id == "thermal-health").CurrentValue.Contains("Load"),
        "Thermal Load boundary: Δ15°C -> optimal (Load)");
    Assert(loadD18.Items.First(i => i.Id == "thermal-health").Status == "warn",
        "Thermal Load boundary: Δ18°C -> warn");
    Assert(loadD25.Items.First(i => i.Id == "thermal-health").Status == "action",
        "Thermal Load boundary: Δ25°C -> action");
    Assert(load85C.Items.First(i => i.Id == "thermal-health").Status == "action",
        "Thermal Load boundary: 85°C core -> action");

    // 4b. Thermal Idle boundaries: 54C optimal, 59C w/ Δ20°C still optimal at idle (no false warn), 62C -> action
    var idle54 = healthSvc.RunAudit(mockSpecsSymmetric, "PCIe Gen 4 x16",
        new TelemetrySnapshot { TempC = 54, HotspotTempC = 66, GpuLoadPercent = 4, PowerDrawW = 18, VramTotalMb = 8192, RamUsedGb = 12, RamTotalGb = 32 }, 8192);
    var idle59 = healthSvc.RunAudit(mockSpecsSymmetric, "PCIe Gen 4 x16",
        new TelemetrySnapshot { TempC = 59, HotspotTempC = 79, GpuLoadPercent = 5, PowerDrawW = 20, VramTotalMb = 8192, RamUsedGb = 12, RamTotalGb = 32 }, 8192);
    var idle62 = healthSvc.RunAudit(mockSpecsSymmetric, "PCIe Gen 4 x16",
        new TelemetrySnapshot { TempC = 62, HotspotTempC = 74, GpuLoadPercent = 4, PowerDrawW = 20, VramTotalMb = 8192, RamUsedGb = 30, RamTotalGb = 32 }, 8192);
    Assert(idle54.Items.First(i => i.Id == "thermal-health").Status == "optimal" &&
           idle54.Items.First(i => i.Id == "thermal-health").CurrentValue.Contains("Idle"),
        "Thermal Idle boundary: 54°C @ 4% load -> optimal (Idle)");
    Assert(idle59.Items.First(i => i.Id == "thermal-health").Status == "optimal",
        "Thermal Idle boundary: 59°C w/ Δ20°C at 5% idle does NOT false-warn as load paste issue");
    Assert(idle62.Items.First(i => i.Id == "thermal-health").Status == "action",
        "Thermal Idle boundary: 62°C @ 4% load (above 0-RPM fan-stop) -> action");
    Assert(idle62.Items.First(i => i.Id == "ram-channel").Status == "warn",
        "Live physical RAM pressure >=88% (94%) -> warn");

    // 4c. Missing GPU sensor honesty: TempC == 0 -> Hardware pillar says 'Sensors N/A', never 'Healthy'
    var noSensorReport = healthSvc.RunAudit(mockSpecsSymmetric, "", new TelemetrySnapshot { TempC = 0 }, bar1TotalMb: 0);
    Assert(noSensorReport.Pillars.First(p => p.Name == "Hardware").Value == "Sensors N/A" &&
           !noSensorReport.Items.Any(i => i.Id == "rebar"),
        "Zero GPU sensors honestly reports 'Sensors N/A' & omits ReBAR check when BAR1=0");

    // 4d. ReBAR boundaries & motherboard-specific step-by-step guides (ASUS/MSI/Gigabyte/ASRock + RTX 30 VBIOS note)
    var rebar256 = healthSvc.RunAudit(mockSpecsSymmetric, "PCIe Gen 3 x16",
        new TelemetrySnapshot { GpuName = "NVIDIA GeForce RTX 3070", TempC = 52, HotspotTempC = 63, VramTotalMb = 8192, RamUsedGb = 14, RamTotalGb = 32 }, 256);
    var rebar4096 = healthSvc.RunAudit(mockSpecsSymmetric, "PCIe Gen 3 x16",
        new TelemetrySnapshot { GpuName = "NVIDIA GeForce RTX 3070", TempC = 52, HotspotTempC = 63, VramTotalMb = 8192, RamUsedGb = 14, RamTotalGb = 32 }, 4096);
    var rebarItem256 = rebar256.Items.First(i => i.Id == "rebar");
    Assert(rebarItem256.Status == "warn" &&
           rebar256.Pillars.First(p => p.Name == "Hardware").Subtext.Contains("ReBAR Off"),
        "ReBAR 256 MB on 8 GB VRAM -> warn + Hardware pillar surfaces 'ReBAR Off'");
    Assert(rebarItem256.TransparencyNote.Contains("1) Reboot") &&
           rebarItem256.TransparencyNote.Contains("Launch CSM = Disabled") &&
           rebarItem256.TransparencyNote.Contains("RTX 30-series") &&
           !rebarItem256.TransparencyNote.Contains("nvmlDeviceGetBAR1MemoryInfo"),
        "ASUS + RTX 3070 ReBAR fix guide shows clear step-by-step BIOS & VBIOS instructions (no API jargon)");
    Assert(HealthAuditService.BuildRebarGuide(new SystemHardwareSpecs { BoardManufacturer = "MSI" }, null).Contains("A-XMP") == false &&
           HealthAuditService.BuildRebarGuide(new SystemHardwareSpecs { BoardManufacturer = "MSI" }, null).Contains("PCIe Subsystem") &&
           HealthAuditService.BuildRebarGuide(new SystemHardwareSpecs { BoardManufacturer = "Gigabyte" }, null).Contains("IO Ports") &&
           HealthAuditService.BuildRebarGuide(new SystemHardwareSpecs { BoardManufacturer = "ASRock" }, null).Contains("C.A.M."),
        "Board-specific ReBAR guides tailored cleanly for MSI, Gigabyte & ASRock");
    Assert(HealthAuditService.BuildXmpGuide(mockSpecsSymmetric).Contains("Ai Tweaker") &&
           HealthAuditService.BuildXmpGuide(new SystemHardwareSpecs { BoardManufacturer = "MSI" }).Contains("A-XMP"),
        "Board-specific XMP/EXPO guides tailored cleanly for ASUS & MSI");
    Assert(rebar4096.Items.First(i => i.Id == "rebar").Status == "optimal" &&
           !rebar4096.Pillars.First(p => p.Name == "Hardware").Subtext.Contains("ReBAR Off"),
        "ReBAR >=50% VRAM (4096 MB) -> optimal (Enabled)");

    // 4d-ii. Pre-ReBAR RTX 30-series VBIOS detection, EVGA partner guidance, 4-point checklist & VBIOS lookup URL
    var evga3070Id = new GpuPciIdentity
    {
        DeviceId = "10DE:2484",
        SubsystemId = "3842:3751",
        BoardPartner = NvmlService.ResolveBoardPartner(0x3842),
        VbiosVersion = "94.04.25.80.60",
    };
    var preRebarReport = healthSvc.RunAudit(mockSpecsSymmetric, "PCIe Gen 3 x16",
        new TelemetrySnapshot { GpuName = "NVIDIA GeForce RTX 3070", DriverVersion = "621.24", TempC = 45, HotspotTempC = 57, VramTotalMb = 8192, RamUsedGb = 14, RamTotalGb = 32 },
        256, "94.04.25.80.60", evga3070Id, "UEFI");
    var preRebarItem = preRebarReport.Items.First(i => i.Id == "rebar");
    Assert(preRebarItem.Status == "warn" &&
           preRebarItem.CurrentValue.Contains("Pre-ReBAR VBIOS 94.04.25.80.60") &&
           preRebarItem.Impact.Contains("Boot: UEFI ✓") &&
           preRebarItem.Impact.Contains("Driver: 621.24 ✓") &&
           preRebarItem.Impact.Contains("VBIOS: 94.04.25.80.60 ✗") &&
           preRebarItem.Impact.Contains("Subsys 3842:3751") &&
           preRebarItem.TransparencyNote.Contains("EVGA Precision X1's ReBAR update servers are offline") &&
           preRebarItem.TransparencyNote.Contains("10DE:2484") &&
           preRebarItem.TransparencyNote.Contains("Launch CSM = Disabled") &&
           preRebarItem.ActionLabel == "VBIOS Lookup" &&
           (preRebarItem.ActionUrl ?? "").Contains("manufacturer=EVGA") &&
           (preRebarItem.ActionUrl ?? "").Contains("RTX%203070") &&
           (preRebarItem.CopyText ?? "").Contains("3842:3751"),
        "EVGA RTX 3070 pre-ReBAR VBIOS surfaces 4-point checklist, EVGA offline warning, PCI IDs & TechPowerUp lookup");

    var postRebarVbiosReport = healthSvc.RunAudit(mockSpecsSymmetric, "PCIe Gen 3 x16",
        new TelemetrySnapshot { GpuName = "NVIDIA GeForce RTX 3070", DriverVersion = "621.24", TempC = 45, HotspotTempC = 57, VramTotalMb = 8192, RamUsedGb = 14, RamTotalGb = 32 },
        256, "94.04.3A.40.5D", null, "UEFI");
    var postRebarVbiosItem = postRebarVbiosReport.Items.First(i => i.Id == "rebar");
    Assert(!postRebarVbiosItem.CurrentValue.Contains("Pre-ReBAR") &&
           postRebarVbiosItem.CurrentValue.Contains("VBIOS 94.04.3A.40.5D") &&
           !HealthAuditService.IsPreRebarRtx30Vbios("NVIDIA GeForce RTX 3080 Ti", "94.02.26.00.01") &&
           !HealthAuditService.IsPreRebarRtx30Vbios("NVIDIA GeForce RTX 3060", "94.04.25.00.01"),
        "Post-ReBAR VBIOS (94.04.3A.*) & post-ReBAR SKUs (3080 Ti / 3060) do not false-positive as pre-ReBAR");

    // 4d-iii. Legacy/CSM boot & old NVIDIA driver blockers + board partner resolver
    var legacyBootReport = healthSvc.RunAudit(mockSpecsSymmetric, "PCIe Gen 3 x16",
        new TelemetrySnapshot { GpuName = "NVIDIA GeForce RTX 3070", DriverVersion = "621.24", TempC = 45, HotspotTempC = 57, VramTotalMb = 8192, RamUsedGb = 14, RamTotalGb = 32 },
        256, "94.04.3A.40.5D", evga3070Id, "Legacy BIOS");
    var legacyBootItem = legacyBootReport.Items.First(i => i.Id == "rebar");
    Assert(legacyBootItem.Status == "warn" &&
           legacyBootItem.CurrentValue.Contains("Legacy/CSM Boot") &&
           legacyBootItem.Impact.Contains("Boot: Legacy/CSM ✗") &&
           legacyBootItem.TransparencyNote.Contains("mbr2gpt"),
        "Legacy BIOS/CSM boot mode pinpointed as primary ReBAR blocker with UEFI conversion note");

    var oldDriverReport = healthSvc.RunAudit(mockSpecsSymmetric, "PCIe Gen 3 x16",
        new TelemetrySnapshot { GpuName = "NVIDIA GeForce RTX 3070", DriverVersion = "461.92", TempC = 45, HotspotTempC = 57, VramTotalMb = 8192, RamUsedGb = 14, RamTotalGb = 32 },
        256, "94.04.3A.40.5D", null, "UEFI");
    var oldDriverItem = oldDriverReport.Items.First(i => i.Id == "rebar");
    Assert(oldDriverItem.Status == "warn" &&
           oldDriverItem.CurrentValue.Contains("< 465.89") &&
           oldDriverItem.TransparencyNote.Contains("465.89+"),
        "NVIDIA driver < 465.89 flagged cleanly as ReBAR prerequisite blocker");

    Assert(NvmlService.ResolveBoardPartner(0x3842) == "EVGA" &&
           NvmlService.ResolveBoardPartner(0x1043) == "ASUS" &&
           NvmlService.ResolveBoardPartner(0x1462) == "MSI" &&
           NvmlService.ResolveBoardPartner(0x1458) == "Gigabyte" &&
           NvmlService.ResolveBoardPartner(0x10DE) == "NVIDIA",
        "PCI Subvendor ID resolver maps EVGA, ASUS, MSI, Gigabyte & NVIDIA FE accurately");

    // 4d-iv. Pre-ReBAR GPU guard: RTX 20 / GTX 10 series must NOT be penalized as 'ReBAR Off'
    var rtx2080Report = healthSvc.RunAudit(mockSpecsSymmetric, "PCIe Gen 3 x16",
        new TelemetrySnapshot { GpuName = "NVIDIA GeForce RTX 2080", DriverVersion = "566.36", TempC = 45, HotspotTempC = 57, VramTotalMb = 8192, RamUsedGb = 14, RamTotalGb = 32 },
        256, null, null, "UEFI");
    var gtx1080Report = healthSvc.RunAudit(mockSpecsSymmetric, "PCIe Gen 3 x16",
        new TelemetrySnapshot { GpuName = "NVIDIA GeForce GTX 1080 Ti", DriverVersion = "566.36", TempC = 45, HotspotTempC = 57, VramTotalMb = 11264, RamUsedGb = 14, RamTotalGb = 32 },
        256, null, null, "UEFI");
    Assert(rtx2080Report.Items.First(i => i.Id == "rebar").Status == "optimal" &&
           rtx2080Report.Items.First(i => i.Id == "rebar").CurrentValue.Contains("Not Supported") &&
           !rtx2080Report.Pillars.First(p => p.Name == "Hardware").Subtext.Contains("ReBAR Off") &&
           gtx1080Report.Items.First(i => i.Id == "rebar").Status == "optimal",
        "Pre-ReBAR GPUs (RTX 2080 / GTX 1080 Ti) report 'Not Supported' as optimal without penalizing Health Score");

    // 4e. SMBIOS DIMM Topology & XMP/EXPO JEDEC detection + PCIe degraded link width
    var oneDimm = new SystemHardwareSpecs { CpuName = "CPU", TotalRamGb = 16, RamType = "DDR5", RamSpeedMts = 4800,
        Dimms = new() { new() { Slot = "A2", SizeGb = 16, SpeedMts = 4800, MemoryType = "DDR5" } } };
    var threeDimms = new SystemHardwareSpecs { CpuName = "CPU", TotalRamGb = 48, RamType = "DDR4", RamSpeedMts = 2133,
        Dimms = new() { new() { Slot = "A1", SizeGb = 16, SpeedMts = 2133, MemoryType = "DDR4" },
                        new() { Slot = "A2", SizeGb = 16, SpeedMts = 2133, MemoryType = "DDR4" },
                        new() { Slot = "B2", SizeGb = 16, SpeedMts = 2133, MemoryType = "DDR4" } } };
    var noDimms = new SystemHardwareSpecs { CpuName = "CPU", TotalRamGb = 0 };

    var r1Dimm = healthSvc.RunAudit(oneDimm, "PCIe Gen 4 x4", new TelemetrySnapshot { TempC = 50, VramTotalMb = 8192, RamUsedGb = 8, RamTotalGb = 16 }, 8192);
    var r3Dimms = healthSvc.RunAudit(threeDimms, "PCIe Gen 4 x16", new TelemetrySnapshot { TempC = 50, VramTotalMb = 8192, RamUsedGb = 16, RamTotalGb = 48 }, 8192);
    var rNoDimms = healthSvc.RunAudit(noDimms, "PCIe Gen 4 x16", new TelemetrySnapshot { TempC = 50, VramTotalMb = 8192, RamUsedGb = 14, RamTotalGb = 48 }, 8192);

    Assert(r1Dimm.Items.First(i => i.Id == "ram-channel").Status == "warn" &&
           r1Dimm.Items.First(i => i.Id == "ram-channel").CurrentValue.Contains("Single-Channel"),
        "SMBIOS 1 DIMM -> Single-Channel warn");
    Assert(r1Dimm.Items.First(i => i.Id == "ram-xmp").Status == "warn",
        "SMBIOS DDR5 @ 4800 MT/s (Base JEDEC) -> ram-xmp warn");
    Assert(r3Dimms.Items.First(i => i.Id == "ram-channel").CurrentValue.Contains("Mixed/Asymmetric"),
        "SMBIOS 3 DIMMs -> reported factually as Mixed/Asymmetric");
    Assert(r3Dimms.Items.First(i => i.Id == "ram-xmp").Status == "warn",
        "SMBIOS DDR4 @ 2133 MT/s (Base JEDEC) -> ram-xmp warn");
    Assert(rNoDimms.Items.Any(i => i.Id == "ram-channel") &&
           rNoDimms.Items.First(i => i.Id == "ram-channel").CurrentValue.Contains("48 GB"),
        "Missing SMBIOS DIMMs still reports live Win32 RAM pressure cleanly");
    Assert(r1Dimm.Items.First(i => i.Id == "pcie-link").Status != "optimal",
        "Degraded PCIe Gen 4 x4 link flagged non-optimal");

    string txtReport = HealthAuditService.FormatPlainTextReport(rNoDimms, noDimms);
    Assert(txtReport.Contains("Overall Score:") && !txtReport.Contains("0 GB DDR"),
        "FormatPlainTextReport outputs complete snapshot without '0 GB DDR' placeholder");

    // =========================================================================
    // 5. SESSION LOGGER: SHORT-LAUNCH FILTER, 24-BUCKET SPARKLINE & RELOAD
    // =========================================================================
    string sessDir = Path.Combine(tmpRoot, "sessions");
    Directory.CreateDirectory(sessDir);
    var sessSvc = new SessionLoggerService(sessDir);

    // Accidental 2-sample splash screen must be discarded
    sessSvc.StartSession("SplashTest", "Stock");
    sessSvc.RecordSample(new TelemetrySnapshot { FpsCurrent = 60, GpuLoadPercent = 50 });
    sessSvc.RecordSample(new TelemetrySnapshot { FpsCurrent = 60, GpuLoadPercent = 50 });
    Assert(sessSvc.StopSession() == null && sessSvc.History.Count == 0,
        "SessionLoggerService discards short <3 sample accidental launches");

    sessSvc.StartSession("Overwatch", "Balanced");
    for (int i = 0; i < 24; i++)
    {
        sessSvc.RecordSample(new TelemetrySnapshot
        {
            FpsCurrent = i == 10 ? 75 : 210, FpsOnePercentLow = 148, FpsZeroPointOnePercentLow = 112,
            FrametimeMs = i == 10 ? 28.0 : 4.7, TempC = 58, HotspotTempC = 69, PowerDrawW = 162,
            VoltageMv = 915, CoreClockMhz = 1920, GpuLoadPercent = 88,
        });
    }
    var finishedSess = sessSvc.StopSession();
    Assert(finishedSess != null && finishedSess.AvgFps > 180 && finishedSess.FpsSparkline.Count == 24,
        $"SessionLoggerService recorded match (Avg={finishedSess?.AvgFps:F1} FPS, Sparkline={finishedSess?.FpsSparkline.Count} buckets)");
    var sessReload = new SessionLoggerService(sessDir);
    Assert(sessReload.History.Count == 1 && sessReload.History[0].GameName == "Overwatch",
        "SessionLoggerService reloads persisted match history from disk");
    string sessCsv = Path.Combine(tmpRoot, "sessions.csv");
    Assert(sessSvc.ExportCsv(sessCsv).Ok && File.Exists(sessCsv), "SessionLoggerService CSV export succeeded");

    // =========================================================================
    // 6. ADAPTIVE CRASH GUARD LIFECYCLE
    // =========================================================================
    string cfgDir = Path.Combine(tmpRoot, "settings");
    var store = new SettingsStore(cfgDir);
    using var nvml = new NvmlService();

    // AdaptiveCrashGuardService lifecycle & ceiling reset
    using (var guard = new AdaptiveCrashGuardService(store, nvml, () => "Battlefield 6", _ => { }))
    {
        store.Settings.AdaptiveGuard.LearnedSafeMaxVfOffsetMhz = 90;
        guard.RecordExpectedTuning(135, 1950, 220, 400);
        guard.ClearExpectedTuning();
        guard.ResetLearnedCeiling();
        Assert(store.Settings.AdaptiveGuard.LearnedSafeMaxVfOffsetMhz == 0,
            "AdaptiveCrashGuardService ResetLearnedCeiling() cleanly clears learned ceiling");
    }

    // =========================================================================
    // 7. SETTINGS STORE CORRUPTION RECOVERY, PROFILES, HUD & FAN CURVE
    // =========================================================================
    var customProf = new CustomGpuProfile
    {
        Id = "custom-bf6", Name = "BF6 Sweet Spot", CoreVfOffsetMhz = 120,
        MaxClockMhz = 1950, PowerLimitW = 220, MemVfOffsetMhz = 300, ScopedGame = "Battlefield™ 6",
    };
    var globalProf = new CustomGpuProfile { Id = "custom-all", Name = "Global UV", ScopedGame = null };
    Assert(customProf.MatchesGame("Battlefield 6") && customProf.MatchesGame("battlefield™ 6") && !customProf.MatchesGame("Overwatch"),
        "Game-scoped CustomGpuProfile normalizes trademark symbols & excludes other games");
    Assert(globalProf.MatchesGame("Overwatch") && globalProf.MatchesGame("Battlefield 6"),
        "Global CustomGpuProfile (ScopedGame=null) matches all games");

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

    // Corrupted JSON, null-fields JSON & legacy hotkey migration
    string corruptCfgDir = Path.Combine(tmpRoot, "settings-corrupt");
    Directory.CreateDirectory(corruptCfgDir);
    File.WriteAllText(Path.Combine(corruptCfgDir, "settings.json"), "{ invalid json !!!");
    var corruptStore = new SettingsStore(corruptCfgDir);
    Assert(corruptStore.Settings.Overlay != null && corruptStore.Settings.CustomProfiles != null,
        "SettingsStore recovers safely from corrupted settings.json");

    string nullCfgDir = Path.Combine(tmpRoot, "settings-nulls");
    Directory.CreateDirectory(nullCfgDir);
    File.WriteAllText(Path.Combine(nullCfgDir, "settings.json"),
        "{\"Overlay\":{\"HudHotkey\":\"Alt+Shift+O\",\"PanelHotkey\":\"Alt+Shift+G\"},\"CustomProfiles\":null,\"PerGameProfiles\":null,\"PerGameExtras\":null}");
    var nullStore = new SettingsStore(nullCfgDir);
    Assert(nullStore.Settings.Overlay.HudHotkey == "F9" && nullStore.Settings.Overlay.PanelHotkey == "Alt+E" &&
           nullStore.Settings.CustomProfiles != null && nullStore.Settings.PerGameExtras != null,
        "SettingsStore sanitizes null fields & auto-migrates legacy 3-key hotkeys -> F9 / Alt+E");

    var legacyCard = new OverlayConfig { DetailedLayout = true, HudLayout = "" };
    var legacyBar = new OverlayConfig { DetailedLayout = false, HudLayout = "" };
    Assert(legacyCard.ResolvedLayout == "card" && legacyBar.ResolvedLayout == "bar",
        "OverlayConfig preserves legacy DetailedLayout -> card/bar backwards compatibility");

    // Fan curve monotonic interpolation (including extreme temperatures -10C..120C)
    nvml.FanCurve.TempLowC = 45; nvml.FanCurve.FanLowPct = 35;
    nvml.FanCurve.TempMidC = 65; nvml.FanCurve.FanMidPct = 60;
    nvml.FanCurve.TempHighC = 78; nvml.FanCurve.FanHighPct = 85;
    bool monotonic = true;
    int prevFan = 0;
    for (int t = -10; t <= 120; t++)
    {
        int p = nvml.EvaluateFanCurve(t);
        if (p < prevFan || p < 0 || p > 100) monotonic = false;
        prevFan = p;
    }
    Assert(monotonic && nvml.EvaluateFanCurve(45) == 35 && nvml.EvaluateFanCurve(65) == 60 && nvml.EvaluateFanCurve(78) == 85,
        "NvmlService.EvaluateFanCurve monotonic & clamped 0..100% across -10C..120C");

    // =========================================================================
    // 8. 200-ITERATION RANDOMIZED CHAOTIC TELEMETRY FUZZ TEST
    // =========================================================================
    string fuzzDir = Path.Combine(tmpRoot, "diff-fuzz");
    Directory.CreateDirectory(fuzzDir);
    var fuzzDiff = new ProfileDiffService(fuzzDir);
    var rng = new Random(1337);
    bool fuzzClean = true;
    for (int i = 0; i < 200; i++)
    {
        int tempC = rng.Next(-5, 115);
        int hsC = rng.Next(-5, 130); // intentionally includes inverted hotspot < core
        int ramTot = rng.Next(0, 129);
        int ramUsed = rng.Next(0, Math.Max(1, ramTot + 10));
        var chaoticSnap = new TelemetrySnapshot
        {
            TempC = tempC,
            HotspotTempC = hsC,
            GpuLoadPercent = rng.Next(0, 101),
            PowerDrawW = rng.Next(0, 500),
            PowerLimitW = rng.Next(0, 450),
            CoreClockMhz = rng.Next(0, 3200),
            VoltageMv = rng.Next(0, 1400),
            FpsCurrent = rng.Next(0, 600),
            FpsOnePercentLow = rng.Next(0, 500),
            FpsZeroPointOnePercentLow = rng.Next(0, 400),
            FrametimeMs = rng.NextDouble() * 100.0,
            GpuBusyMs = rng.NextDouble() * 100.0,
            VramUsedMb = rng.Next(0, 24576),
            VramTotalMb = rng.Next(0, 24576),
            RamUsedGb = ramUsed,
            RamTotalGb = ramTot,
            PcieLink = i % 5 == 0 ? "" : "PCIe Gen 4 x16",
        };
        try
        {
            fuzzDiff.RecordSample("FuzzGame", i % 2 == 0 ? "stock" : "balanced-uv", "Prof", chaoticSnap, bypassSettle: true);
            int fan = nvml.EvaluateFanCurve(tempC);
            if (fan < 0 || fan > 100) fuzzClean = false;
            if (i % 10 == 0)
            {
                var rep = healthSvc.RunAudit(mockSpecsSymmetric, chaoticSnap.PcieLink, chaoticSnap, bar1TotalMb: rng.Next(0, 16384));
                if (rep.Score < 0 || rep.Score > 100 || rep.Pillars.Count != 4) fuzzClean = false;
            }
        }
        catch
        {
            fuzzClean = false;
            break;
        }
    }
    var fuzzRec = fuzzDiff.EvaluateRecommendation(
        gpuRec, 264, 135, 500, true, Array.Empty<CustomGpuProfile>(), "FuzzGame", minSecondsPerProfile: 5);
    Assert(fuzzClean && (fuzzRec == null || !double.IsNaN(fuzzRec.MeasuredKnee?.KneeWatts ?? 0)),
        "200-iteration chaotic telemetry fuzz test passed with zero crashes, zero NaNs & valid bounds");

    // =========================================================================
    // 7. CORNER HUD OPACITY RANGE (0% TRANSPARENT TO 100% HARDWARE MPO)
    // =========================================================================
    Assert(NativeCornerHud.ClampOpacity(-0.2) == 0.0 && NativeCornerHud.ClampOpacity(0.0) == 0.0 &&
           NativeCornerHud.ClampOpacity(0.25) == 0.25 && NativeCornerHud.ClampOpacity(1.5) == 1.0,
        "Corner HUD opacity clamps across full 0%..100% range");
    Assert(NativeCornerHud.ComputeBackgroundAlpha(0.0) == 0 &&
           NativeCornerHud.ComputeBackgroundAlpha(0.2) == 51 &&
           NativeCornerHud.ComputeBackgroundAlpha(1.0) == 255,
        "Corner HUD background alpha scales smoothly from 0 (fully transparent) to 255");
    Assert(NativeCornerHud.ComputeTextShadowAlpha(0.0) == 210 &&
           NativeCornerHud.ComputeTextShadowAlpha(0.25) > 0 &&
           NativeCornerHud.ComputeTextShadowAlpha(0.6) == 0 &&
           NativeCornerHud.ComputeTextShadowAlpha(1.0) == 0,
        "Corner HUD adaptive text shadow activates below 55% background opacity and peaks at 0%");

    // =========================================================================
    // 8. SOTA A/B HARDENING: CANONICAL NAMES, IDLE/SPLASH GATES & BLOCK WELCH
    // =========================================================================
    Assert(ProfileDiffService.CanonicalizeGameName("bf6.exe") == "Battlefield 6" &&
           ProfileDiffService.CanonicalizeGameName("bf6") == "Battlefield 6" &&
           ProfileDiffService.CanonicalizeGameName("cs2") == "Counter-Strike 2",
        "Canonical game title normalizer merges bf6/bf6.exe -> Battlefield 6 & cs2 -> Counter-Strike 2");

    string sotaAbDir = Path.Combine(tmpRoot, "sota-ab");
    Directory.CreateDirectory(sotaAbDir);
    var sotaDiff = new ProfileDiffService(sotaAbDir);
    // Reject 2D idle clock (<800 MHz) and uncapped splash-screen spikes (720 FPS while 1% low is 90)
    for (int i = 0; i < 12; i++)
    {
        sotaDiff.RecordSample("bf6", "stock", "Stock", new TelemetrySnapshot
        {
            FpsCurrent = 111, FpsOnePercentLow = 78, GpuLoadPercent = 50, PowerDrawW = 42, CoreClockMhz = 261
        }, bypassSettle: false);
        sotaDiff.RecordSample("Battlefield 6", "stock", "Stock", new TelemetrySnapshot
        {
            FpsCurrent = 680, FpsOnePercentLow = 92, GpuLoadPercent = 88, PowerDrawW = 190, CoreClockMhz = 1930
        }, bypassSettle: false);
    }
    var (_, sotaAfterReject) = sotaDiff.GetComparison(minSecondsPerProfile: 1, gameName: "Battlefield 6", minProfiles: 1);
    Assert(sotaAfterReject.Count == 0,
        "ProfileDiffService rejects 261 MHz idle clocks & 680 FPS splash-screen spikes cleanly");

    // Record 35s across canonicalized "bf6" and "Battlefield 6" -> must merge into 1 game & build >=3 10s blocks
    for (int i = 0; i < 35; i++)
    {
        sotaDiff.RecordSample(i % 2 == 0 ? "bf6" : "Battlefield 6", "balanced-uv", "Balanced", new TelemetrySnapshot
        {
            FpsCurrent = 122 + (i % 3), FpsOnePercentLow = 95, FpsZeroPointOnePercentLow = 82,
            GpuLoadPercent = 94, PowerDrawW = 154, TempC = 53, HotspotTempC = 65,
            CoreClockMhz = 1920, CoreVfOffsetMhz = 105, VoltageMv = 960, VramUsedMb = 5200, VramTotalMb = 8192
        }, bypassSettle: true);
        sotaDiff.RecordSample("Battlefield 6", "max-power", "Max Power", new TelemetrySnapshot
        {
            FpsCurrent = 124 + (i % 3), FpsOnePercentLow = 96, FpsZeroPointOnePercentLow = 83,
            GpuLoadPercent = 95, PowerDrawW = 196, TempC = 60, HotspotTempC = 72,
            CoreClockMhz = 1995, CoreVfOffsetMhz = 60, VoltageMv = 1075, VramUsedMb = 5200, VramTotalMb = 8192
        }, bypassSettle: true);
    }
    var (canonName, mergedRows) = sotaDiff.GetComparison(minSecondsPerProfile: 10, gameName: "bf6", minProfiles: 2);
    Assert(canonName == "Battlefield 6" && mergedRows.Count == 2 && mergedRows.All(r => r.BlockFpsSamples >= 3),
        $"bf6 + Battlefield 6 merge into canonical '{canonName}' with 10s-block Welford stats ({mergedRows.FirstOrDefault()?.BlockFpsSamples} blocks)");

    var blockRec = sotaDiff.EvaluateRecommendation(
        gpuRec, 264, 135, 400, true, Array.Empty<CustomGpuProfile>(),
        gameName: "bf6", minSecondsPerProfile: 30, advisorGoal: "balanced",
        scopeProfileIds: new[] { "balanced-uv", "max-power" });
    Assert(blockRec != null && blockRec.IsReady && blockRec.StatisticalNote != null &&
           blockRec.StatisticalNote.Contains("10s-block", StringComparison.OrdinalIgnoreCase),
        $"10s-block Welch's t-test used for autocorrelation-safe verdict ({blockRec?.StatisticalNote})");

    // =========================================================================
    // 9. v1.8.0: FAN HYSTERESIS/RAMP, CRASH GUARD V2 & BACKUP PORTABILITY
    // =========================================================================
    var smoother = new FanSmoothingState();
    var t0 = new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
    Assert(smoother.ResolveEffectiveTemp(60, hysteresisC: 3, rampDelaySeconds: 3, t0) == 60,
        "FanSmoothingState latches initial temp immediately");
    Assert(smoother.ResolveEffectiveTemp(66, hysteresisC: 3, rampDelaySeconds: 3, t0.AddSeconds(1)) == 60 &&
           smoother.ResolveEffectiveTemp(66, hysteresisC: 3, rampDelaySeconds: 3, t0.AddSeconds(4)) == 66,
        "FanSmoothingState holds brief spikes during ramp delay and ramps once sustained");
    Assert(smoother.ResolveEffectiveTemp(64, hysteresisC: 3, rampDelaySeconds: 3, t0.AddSeconds(5)) == 66 &&
           smoother.ResolveEffectiveTemp(63, hysteresisC: 3, rampDelaySeconds: 3, t0.AddSeconds(6)) == 63,
        "FanSmoothingState enforces 3°C step-down hysteresis deadband");
    Assert(smoother.ResolveEffectiveTemp(83, hysteresisC: 3, rampDelaySeconds: 5, t0.AddSeconds(7)) == 83,
        "FanSmoothingState bypasses ramp delay immediately at >=82°C emergency temp");

    string cg2Dir = Path.Combine(tmpRoot, "cg2");
    Directory.CreateDirectory(cg2Dir);
    var cg2Store = new SettingsStore(cg2Dir);
    cg2Store.Settings.AdaptiveGuard.LearnedSafeMaxVfOffsetMhz = 135;
    var bfCustom = new CustomGpuProfile { Id = "custom-bf6test", Name = "BF6 Sweet Spot", CoreVfOffsetMhz = 120, MaxClockMhz = 1935, PowerLimitW = 264, MemVfOffsetMhz = 300, ScopedGame = "Battlefield 6" };
    cg2Store.Settings.CustomProfiles.Add(bfCustom);
    cg2Store.Save();
    using var cg2 = new AdaptiveCrashGuardService(cg2Store, nvml, () => "Battlefield 6", _ => { });
    int expectedStep = nvml.IsNvidia ? 15 : 10;
    int expectedVf = 120 - expectedStep;
    cg2.RecordCompletedGameSession("bf6", bfCustom.Id, bfCustom.Name, durationSeconds: 420, abnormalExit: false, activeCoreVfOverride: 120, activeMemOffsetOverride: 300);
    cg2.NotifyGameLaunched("Battlefield 6");
    Assert(cg2.PendingSilentCrashPrompt != null && cg2.PendingSilentCrashPrompt.SuggestedCoreVf == expectedVf && cg2.PendingSilentCrashPrompt.SuggestedMemOffset == 200,
        $"Crash Guard v2 detects quick relaunch after short unproven exit and proposes -{expectedStep} / -100 VRAM step-back");
    var stepRes = cg2.ApplyManualGameStepBack();
    Assert(stepRes.Ok && bfCustom.CoreVfOffsetMhz == expectedVf && bfCustom.MemVfOffsetMhz == 200 &&
           cg2.GetEffectiveSafeVfCeiling("Battlefield 6") == expectedVf && cg2.GetEffectiveSafeVfCeiling("Overwatch") == 135,
        $"Crash Guard v2 manual step-back updates custom profile & per-game ceiling (BF6={expectedVf}, Overwatch=135)");
    cg2.RecordCompletedGameSession("Battlefield 6", bfCustom.Id, bfCustom.Name, durationSeconds: 1860, abnormalExit: false, activeCoreVfOverride: expectedVf, activeMemOffsetOverride: 200);
    Assert(cg2.IsProfileProven("bf6", bfCustom.Id) && cg2.GetProvenMinutes("Battlefield 6", bfCustom.Id) >= 30,
        $"Crash Guard v2 awards Proven badge after >=30m crash-free gameplay ({cg2.GetProvenMinutes("bf6", bfCustom.Id)}m)");

    string backupFile = Path.Combine(tmpRoot, "electron-backup.json");
    cg2Store.Settings.FanCurve.HysteresisC = 4;
    cg2Store.Settings.FanCurve.RampDelaySeconds = 5;
    cg2Store.Settings.PerGameProfiles["bf6.exe"] = bfCustom.Id;
    cg2Store.Settings.PerGameProfiles["Overwatch.exe"] = "quiet-uv";
    var expRes = cg2Store.ExportBackup(backupFile, "NVIDIA GeForce RTX 3070");
    Assert(expRes.Ok && File.Exists(backupFile), "SettingsStore exports versioned backup cleanly");

    var sameGpuStore = new SettingsStore(Path.Combine(tmpRoot, "imp-same"));
    var impSame = sameGpuStore.ImportBackup(backupFile, "NVIDIA GeForce RTX 3070");
    Assert(impSame.Ok && !impSame.GpuMismatch && sameGpuStore.Settings.CustomProfiles.Count == 1 &&
           sameGpuStore.Settings.FanCurve.HysteresisC == 4 && sameGpuStore.Settings.FanCurve.RampDelaySeconds == 5,
        "SettingsStore same-GPU import restores custom profiles, hysteresis & ramp delay");

    var diffGpuStore = new SettingsStore(Path.Combine(tmpRoot, "imp-diff"));
    var impDiff = diffGpuStore.ImportBackup(backupFile, "NVIDIA GeForce RTX 4080");
    Assert(impDiff.Ok && impDiff.GpuMismatch && diffGpuStore.Settings.CustomProfiles.Count == 0 &&
           diffGpuStore.Settings.PerGameProfiles.TryGetValue("Overwatch.exe", out var owP) && owP == "quiet-uv" &&
           !diffGpuStore.Settings.PerGameProfiles.ContainsKey("bf6.exe"),
        "SettingsStore GPU-mismatch safety guard skips raw V/F offsets while preserving safe presets & fan curves");

    // =========================================================================
    // 10. LIVE GAME EXIT DETECTION & OVERLAY / CRASH-REPORTER FILTERING
    // =========================================================================
    int myPid = Environment.ProcessId;
    Assert(GameOptimizerService.IsProcessAlive(myPid) && !GameOptimizerService.IsProcessAlive(0) && !GameOptimizerService.IsProcessAlive(int.MaxValue - 1),
        "GameOptimizerService.IsProcessAlive accurately distinguishes live vs dead/invalid PIDs");
    Assert(GameOptimizerService.IsIgnoredProcess("CrashReportClient.exe") &&
           GameOptimizerService.IsIgnoredProcess("GameOverlayUI.exe") &&
           GameOptimizerService.IsIgnoredProcess("NVIDIA App.exe") &&
           GameOptimizerService.IsIgnoredProcess("wallpaper64.exe") &&
           !GameOptimizerService.IsIgnoredProcess("SHProto-Win64-Shipping.exe"),
        "GameOptimizerService filters desktop overlays & crash reporters while preserving game EXEs");
    Assert(FpsMonitorService.IsIgnoredDesktopApp("CrashReportClient.exe") &&
           FpsMonitorService.IsIgnoredDesktopApp("GameOverlayUI.exe") &&
           FpsMonitorService.IsIgnoredDesktopApp("wallpaper64.exe") &&
           !FpsMonitorService.IsIgnoredDesktopApp("SHProto-Win64-Shipping.exe"),
        "FpsMonitorService ignores desktop overlays & crash reporters while tracking game EXEs");
    var optSvc = new GameOptimizerService();
    var ghostPresent = optSvc.DetectRunningGame(
        Array.Empty<DiscoveredGame>(),
        Array.Empty<string>(),
        presentMonProcess: "NonExistentExitedGame_99999.exe");
    Assert(ghostPresent == null,
        "DetectRunningGame never revives an exited game from a stale PresentMon process name");

    // =========================================================================
    // 11. v2.0 MULTI-VENDOR GPU PARITY (AMD RADEON ADL2 & INTEL ARC IGCL)
    // =========================================================================
    Assert(AmdRadeonBackend.FormatAmdPcieLink(16000, 16) == "PCIe Gen 4 x16" &&
           AmdRadeonBackend.FormatAmdPcieLink(32000, 16) == "PCIe Gen 5 x16" &&
           AmdRadeonBackend.FormatAmdPcieLink(8000, 8) == "PCIe Gen 3 x8" &&
           AmdRadeonBackend.FormatAmdPcieLink(0, 0) == "",
        "AmdRadeonBackend.FormatAmdPcieLink formats PCIe Gen 3/4/5 link widths accurately");
    var b580 = IntelArcBackend.CalibrateArcTier("Intel(R) Arc(TM) B580 Graphics");
    var a770 = IntelArcBackend.CalibrateArcTier("Intel(R) Arc(TM) A770 Graphics");
    var a380 = IntelArcBackend.CalibrateArcTier("Intel(R) Arc(TM) A380 Graphics");
    Assert(b580 == (120, 190, 228, 2850) && a770 == (135, 225, 252, 2400) && a380 == (45, 75, 90, 2250),
        "IntelArcBackend.CalibrateArcTier resolves Battlemage B580 & Alchemist A770/A380 power & clock tiers");

    // =========================================================================
    // 12. WINDOWS LOSSLESS SCALING (LSFG 3.1) SETTINGS.XML & BASE-CAP ENGINE
    // =========================================================================
    Assert(LosslessScalingService.ComputeRecommendedBaseFpsCap(120, 2) == 60 &&
           LosslessScalingService.ComputeRecommendedBaseFpsCap(144, 2) == 72 &&
           LosslessScalingService.ComputeRecommendedBaseFpsCap(240, 2) == 118 &&
           LosslessScalingService.ComputeRecommendedBaseFpsCap(144, 3) == 47,
        "LosslessScalingService computes VRR-safe base FPS caps cleanly across 120/144/240 Hz");

    string lsXml = Path.Combine(tmpRoot, "LosslessScaling", "Settings.xml");
    Directory.CreateDirectory(Path.GetDirectoryName(lsXml)!);
    File.WriteAllText(lsXml,
        "<?xml version=\"1.0\" encoding=\"utf-8\"?><Settings><Hotkey>S</Hotkey><MinimizeToTray>false</MinimizeToTray><GameProfiles><Profile><Title>Default</Title><AutoScale>false</AutoScale><AutoScaleDelay>0</AutoScaleDelay><LSFG3Mode1>FIXED</LSFG3Mode1><LSFG3Multiplier>2</LSFG3Multiplier><LSFG3Target>360</LSFG3Target><LSFGFlowScale>100</LSFGFlowScale><LSFGSize>PERFORMANCE</LSFGSize><FrameGeneration>Off</FrameGeneration><GsyncSupport>true</GsyncSupport><HdrSupport>false</HdrSupport><CaptureApi>DXGI</CaptureApi></Profile></GameProfiles></Settings>");
    var lsSvc = new LosslessScalingService(settingsXmlOverride: lsXml, exePathOverride: lsXml, supportsLsfg4Override: true);
    var ls0 = lsSvc.GetStatus();
    Assert(ls0.Installed && ls0.SupportsLsfg4 && ls0.PreferredModel == "LSFG4" && !ls0.Enabled && ls0.FlowScale == 100 && ls0.PresetId == "off",
        "LosslessScalingService parses real Lossless Scaling v3.3 Settings.xml & defaults to LSFG 4.0");

    var lsSmooth = lsSvc.ApplyPreset("smooth", monitorHz: 144);
    var ls1 = lsSvc.GetStatus();
    Assert(lsSmooth.Ok && File.Exists(lsXml + ".electron.bak") &&
           ls1.Enabled && ls1.FrameGenType == "LSFG4" && ls1.Mode == "FIXED" &&
           ls1.Multiplier == 2 && ls1.FlowScale == 75 && !ls1.PerformanceMode && ls1.MinimizeToTray && ls1.PresetId == "smooth",
        "LosslessScalingService Smooth 2x preset writes valid LSFG4 XML (Perf Mode Off), creates one-time .bak & enables tray mode");

    Assert(lsSvc.SetModel("LSFG3").Ok && lsSvc.GetStatus().FrameGenType == "LSFG3" && lsSvc.GetStatus().PreferredModel == "LSFG3" &&
           lsSvc.SetModel("LSFG4").Ok && lsSvc.GetStatus().FrameGenType == "LSFG4" && lsSvc.GetStatus().PreferredModel == "LSFG4",
        "LosslessScalingService 1-click LSFG 4.0 / 3.1 model switcher persists accurately");
    Assert(lsSvc.SetCaptureApi("WGC").Ok && lsSvc.GetStatus().CaptureApi == "WGC" &&
           lsSvc.SetCaptureApi("DXGI").Ok && lsSvc.GetStatus().CaptureApi == "DXGI",
        "LosslessScalingService 1-click WGC / DXGI Capture API toggle persists cleanly");
    string lowerTmpExe = Path.Combine(tmpRoot, "CaseCheck", "MyTestGame.exe");
    Directory.CreateDirectory(Path.GetDirectoryName(lowerTmpExe)!);
    File.WriteAllBytes(lowerTmpExe, new byte[64]);
    string canonPath = LosslessScalingService.CanonicalizePathCase(lowerTmpExe.ToLowerInvariant());
    Assert(canonPath.EndsWith(@"CaseCheck\MyTestGame.exe", StringComparison.Ordinal) && char.IsUpper(canonPath[0]),
        $"LosslessScalingService.CanonicalizePathCase restores exact on-disk casing ({Path.GetFileName(canonPath)})");

    var lsAdapt = lsSvc.ApplyPreset("adaptive", monitorHz: 165);
    var ls2 = lsSvc.GetStatus();
    Assert(lsAdapt.Ok && ls2.Mode == "ADAPTIVE" && ls2.AdaptiveTargetFps == 162 && ls2.PresetId == "adaptive",
        "LosslessScalingService Adaptive preset sets target = MonitorHz - 3 (162 FPS)");

    var lsGame = lsSvc.SyncPerGameProfile("Elden Ring", @"C:\Games\EldenRing\eldenring.exe", "2x", monitorHz: 144);
    string lsXmlTxt = File.ReadAllText(lsXml);
    Assert(lsGame.Ok && lsXmlTxt.Contains("eldenring.exe") && lsXmlTxt.Contains("<AutoScale>true</AutoScale>") &&
           lsXmlTxt.Contains("<Hotkey>S</Hotkey>") && lsSvc.GetStatus().GameProfileCount == 1,
        "LosslessScalingService clones Default profile into per-game AutoScale profile while preserving user Hotkey");

    var lsRem = lsSvc.SyncPerGameProfile("Elden Ring", @"C:\Games\EldenRing\eldenring.exe", "", monitorHz: 144);
    Assert(lsRem.Ok && lsSvc.GetStatus().GameProfileCount == 0,
        "LosslessScalingService cleanly removes per-game profile when reset to Keep");

    // Verify Crisp 2x (DEFAULT quality), VRR 3x (65% Flow), Flow 90%, HDR/G-Sync toggles & DiscoverPrimaryGameExe
    Assert(lsSvc.ApplyPreset("crisp", monitorHz: 144).Ok && !lsSvc.GetStatus().PerformanceMode && lsSvc.GetStatus().FlowScale == 100 &&
           File.ReadAllText(lsXml).Contains("<LSFGSize>BALANCED</LSFGSize>") &&
           !File.ReadAllText(lsXml).Contains("<LSFGSize>DEFAULT</LSFGSize>"),
        "Crisp 2x button writes valid <LSFGSize>BALANCED</LSFGSize> & 100% Flow Scale");
    Assert(lsSvc.ApplyPreset("vrr", monitorHz: 144).Ok && lsSvc.GetStatus().Multiplier == 3 && lsSvc.GetStatus().FlowScale == 65 && lsSvc.GetStatus().PresetId == "vrr",
        "VRR 3x button writes 3x multiplier & 65% Flow Scale");
    Assert(lsSvc.UpdateDefaultProfile(flowScale: 90, hdrSupport: true, gsyncSupport: false).Ok &&
           lsSvc.GetStatus().FlowScale == 90 && lsSvc.GetStatus().HdrSupport && !lsSvc.GetStatus().GsyncSupport,
        "Flow 90% & HDR/G-Sync toggle buttons persist accurately to Settings.xml");
    Assert(lsSvc.ApplyPreset("off").Ok && !lsSvc.GetStatus().Enabled && lsSvc.GetStatus().FrameGenType == "Off",
        "Off button sets <FrameGeneration>Off</FrameGeneration>");

    string fakeUeDir = Path.Combine(tmpRoot, "FakeUEGame");
    string fakeBinDir = Path.Combine(fakeUeDir, "Binaries", "Win64");
    Directory.CreateDirectory(fakeBinDir);
    File.WriteAllBytes(Path.Combine(fakeUeDir, "CrashReportClient.exe"), new byte[4096]);
    File.WriteAllBytes(Path.Combine(fakeBinDir, "MyGame-Win64-Shipping.exe"), new byte[2048]);
    string discoveredExe = LosslessScalingService.DiscoverPrimaryGameExe(fakeUeDir, "FakeUEGame");
    Assert(discoveredExe.EndsWith("MyGame-Win64-Shipping.exe", StringComparison.OrdinalIgnoreCase),
        $"DiscoverPrimaryGameExe skips CrashReportClient & finds nested Shipping exe ({Path.GetFileName(discoveredExe)})");

    // Verify live detection on this PC if Lossless Scaling is installed & Settings.xml is readable (read-only!)
    var realLsCheck = new LosslessScalingService();
    string realExe = realLsCheck.FindExePath();
    if (!string.IsNullOrEmpty(realExe))
    {
        var realSt = realLsCheck.GetStatus();
        Assert(realSt.Installed && realSt.FlowScale is >= 25 and <= 100,
            $"Live Lossless Scaling detection verified on this PC ({Path.GetFileName(realExe)}, HasXml={realSt.HasSettingsXml}, Flow={realSt.FlowScale}%, FG={realSt.FrameGenType})");
    }

    store.Settings.PerGameExtras["eldenring.exe"] = new PerGameExtraSettings { FanPreset = "balanced", FpsCap = 60, LsfgMode = "2x" };
    store.Save();
    var lsStoreReload = new SettingsStore(cfgDir);
    Assert(lsStoreReload.Settings.PerGameExtras.TryGetValue("eldenring.exe", out var lsEx) && lsEx.LsfgMode == "2x" && lsEx.FpsCap == 60,
        "SettingsStore round-trips PerGameExtraSettings.LsfgMode cleanly");

    // 13. LOSSLESS SCALING ETW OUTPUT FPS DETECTION, HUD READOUT & GPU STARVATION DIAGNOSTICS (v2.1.3)
    Assert(FpsMonitorService.IsLosslessScalingExe("LosslessScaling.exe") &&
           FpsMonitorService.IsIgnoredDesktopApp("LosslessScaling.exe") &&
           !FpsMonitorService.IsLosslessScalingExe("SHProto-Win64-Shipping.exe"),
        "LosslessScaling.exe is recognized for LSFG output tracking while remaining excluded from primary game selection");
    Assert(FpsMonitorService.ShouldTreatAsActiveLsfgOutput(45, 90, 60) &&
           FpsMonitorService.ShouldTreatAsActiveLsfgOutput(60, 72, 40) &&
           !FpsMonitorService.ShouldTreatAsActiveLsfgOutput(60, 12, 20) &&
           !FpsMonitorService.ShouldTreatAsActiveLsfgOutput(45, 90, 5) &&
           !FpsMonitorService.ShouldTreatAsActiveLsfgOutput(0, 90, 60),
        "ShouldTreatAsActiveLsfgOutput detects genuine 1.2x-4x frame gen and ignores idle WinUI repaints");

    var lsfgSnap = new TelemetrySnapshot
    {
        GpuName = "NVIDIA GeForce RTX 3070",
        GpuLoadPercent = 98,
        VramUsedMb = 6200,
        VramTotalMb = 8192,
        FpsCurrent = 90,
        FpsBaseCurrent = 45,
        IsLsfgActive = true,
        PresentMode = "HW Flip · LSFG",
    };
    var normalSnap = new TelemetrySnapshot
    {
        GpuName = "NVIDIA GeForce RTX 3070",
        GpuLoadPercent = 80,
        VramUsedMb = 5200,
        VramTotalMb = 8192,
        FpsCurrent = 60,
        FpsBaseCurrent = 0,
        IsLsfgActive = false,
    };
    Assert(NativeCornerHud.FormatFpsReadout(lsfgSnap, includeUnit: true) == "45→90 FPS" &&
           NativeCornerHud.FormatFpsReadout(lsfgSnap, includeUnit: false) == "45→90" &&
           NativeCornerHud.FormatFpsReadout(normalSnap, includeUnit: true) == "60 FPS",
        "NativeCornerHud formats Base→Output FPS cleanly when LSFG is active and standard FPS otherwise");

    var lsfgDiags = NvmlService.Diagnose(lsfgSnap);
    var normalDiags = NvmlService.Diagnose(normalSnap);
    Assert(lsfgDiags.Any(d => d.Title.Contains("LSFG GPU Starvation", StringComparison.OrdinalIgnoreCase)) &&
           !normalDiags.Any(d => d.Title.Contains("LSFG", StringComparison.OrdinalIgnoreCase)),
        "NvmlService.Diagnose flags LSFG GPU starvation at >=96% GPU load without false positives");

    var lsfgPlan = new GameOptimizerService().BuildPlan(
        new ActiveGameInfo { Name = "SILENT HILL 2", ExeName = "SHProto-Win64-Shipping.exe" },
        lsfgSnap, "balanced-uv");
    Assert(lsfgPlan.BottleneckBadge == "LSFG STARVED" && lsfgPlan.BottleneckSeverity == "warn",
        $"GameOptimizerService flags LSFG STARVED when GPU is maxed out during scaling ({lsfgPlan.BottleneckBadge})");

    // 14. LSFG GLOBAL->PER-GAME PROPAGATION, SMOOTH PACING (Q1+DEFAULT) & VRAM SPILLOVER WARNING (v2.1.4)
    var lsfgVramSnap = new TelemetrySnapshot
    {
        GpuName = "NVIDIA GeForce RTX 3070",
        GpuLoadPercent = 77,
        VramUsedMb = 7600,
        VramTotalMb = 8192,
        FpsCurrent = 120,
        FpsBaseCurrent = 60,
        IsLsfgActive = true,
        PresentMode = "HW Flip · LSFG",
    };
    var lsfgVramDiags = NvmlService.Diagnose(lsfgVramSnap);
    var lsfgVramPlan = new GameOptimizerService().BuildPlan(
        new ActiveGameInfo { Name = "SILENT HILL 2", ExeName = "SHProto-Win64-Shipping.exe" },
        lsfgVramSnap, "balanced-uv");
    Assert(lsfgVramDiags.Any(d => d.Title.Contains("LSFG VRAM Spillover", StringComparison.OrdinalIgnoreCase)) &&
           lsfgVramPlan.BottleneckBadge == "LSFG VRAM FULL",
        "LSFG VRAM spillover (>=92% VRAM) triggers dedicated diagnostics even when GPU load is <96%");

    // Propagate global Model (4.0 -> 3.1), Flow (65%), Pacing (Smooth Q1 / Low-Lat Q0) & Capture (WGC) to existing per-game profile
    var syncSh2 = lsSvc.SyncPerGameProfile("SILENT HILL 2", @"C:\Games\SH2\SHProto-Win64-Shipping.exe", "3x", monitorHz: 360);
    var propModel = lsSvc.SetModel("LSFG3");
    var propFlow = lsSvc.UpdateDefaultProfile(flowScale: 65, performanceMode: true);
    var propCap = lsSvc.SetCaptureApi("WGC");
    var propPace = lsSvc.SetPacingMode("smooth");
    string propXml = File.ReadAllText(lsXml);
    var propDoc = System.Xml.Linq.XDocument.Load(lsXml);
    var sh2Prof = propDoc.Root!.Element("GameProfiles")!.Elements("Profile")
        .FirstOrDefault(p => p.Element("Title")?.Value == "SILENT HILL 2");
    Assert(syncSh2.Ok && propModel.Ok && propFlow.Ok && propCap.Ok && propPace.Ok && sh2Prof != null &&
           sh2Prof.Element("FrameGeneration")?.Value == "LSFG3" &&
           sh2Prof.Element("LSFG3Multiplier")?.Value == "3" &&
           sh2Prof.Element("LSFGFlowScale")?.Value == "65" &&
           sh2Prof.Element("CaptureApi")?.Value == "WGC" &&
           sh2Prof.Element("QueueTarget")?.Value == "1" &&
           sh2Prof.Element("SyncMode")?.Value == "DEFAULT" &&
           lsSvc.GetStatus().PacingMode == "smooth",
        "Global Model/Flow/Capture/Pacing propagate to existing per-game profiles while preserving per-game 3x multiplier & Q1 smooth pacing");

    var lowLatRes = lsSvc.SetPacingMode("lowlat");
    var lowLatDoc = System.Xml.Linq.XDocument.Load(lsXml);
    var sh2LowLat = lowLatDoc.Root!.Element("GameProfiles")!.Elements("Profile")
        .FirstOrDefault(p => p.Element("Title")?.Value == "SILENT HILL 2");
    Assert(lowLatRes.Ok && lsSvc.GetStatus().PacingMode == "lowlat" &&
           sh2LowLat?.Element("QueueTarget")?.Value == "0" && sh2LowLat?.Element("SyncMode")?.Value == "OFF",
        "SetPacingMode(lowlat) writes QueueTarget=0 & SyncMode=OFF across Default and per-game profiles");

    // Global Off pauses per-game AutoScale=false (preserving per-game config), and Smooth 2x restores AutoScale=true without re-enabling explicitly-Off games
    lsSvc.SyncPerGameProfile("ExplicitOffGame", @"C:\Games\OffGame\off.exe", "2x", monitorHz: 144);
    lsSvc.SyncPerGameProfile("ExplicitOffGame", @"C:\Games\OffGame\off.exe", "off", monitorHz: 144);
    var offAll = lsSvc.ApplyPreset("off");
    var offDoc = System.Xml.Linq.XDocument.Load(lsXml);
    var sh2Paused = offDoc.Root!.Element("GameProfiles")!.Elements("Profile")
        .FirstOrDefault(p => p.Element("Title")?.Value == "SILENT HILL 2");
    Assert(offAll.Ok && sh2Paused?.Element("AutoScale")?.Value == "false" && sh2Paused?.Element("FrameGeneration")?.Value == "LSFG3",
        "Global Off pauses AutoScale=false on per-game profiles while preserving per-game FrameGeneration");

    var resumeSmooth = lsSvc.ApplyPreset("smooth", monitorHz: 360);
    var resumeDoc = System.Xml.Linq.XDocument.Load(lsXml);
    var sh2Resumed = resumeDoc.Root!.Element("GameProfiles")!.Elements("Profile")
        .FirstOrDefault(p => p.Element("Title")?.Value == "SILENT HILL 2");
    var explicitOffAfter = resumeDoc.Root!.Element("GameProfiles")!.Elements("Profile")
        .FirstOrDefault(p => p.Element("Title")?.Value == "ExplicitOffGame");
    Assert(resumeSmooth.Ok && sh2Resumed?.Element("AutoScale")?.Value == "true" &&
           explicitOffAfter?.Element("AutoScale")?.Value == "false" && explicitOffAfter?.Element("FrameGeneration")?.Value == "Off",
        "Global preset restores AutoScale=true on active games while keeping explicitly-Off games disabled");

    // 15. VRAM GUARD (LIVE PCIe SPILLOVER & HOGS) & NVIDIA 10 GB SHADER CACHE (v2.2.0 / v2.2.7)
    Assert(NvidiaDrsService.FormatShaderCacheLabel(0) == "Default (4 GB)" &&
           NvidiaDrsService.FormatShaderCacheLabel(NvidiaDrsService.SHADER_CACHE_10GB_MB) == "10 GB" &&
           NvidiaDrsService.FormatShaderCacheLabel(NvidiaDrsService.SHADER_CACHE_UNLIMITED) == "Unlimited" &&
           !NvidiaDrsService.IsLargeShaderCache(0) &&
           NvidiaDrsService.IsLargeShaderCache(NvidiaDrsService.SHADER_CACHE_10GB_MB) &&
           NvidiaDrsService.IsLargeShaderCache(NvidiaDrsService.SHADER_CACHE_UNLIMITED),
        "NvidiaDrsService shader cache size helpers classify Default (4 GB), 10 GB & Unlimited accurately");

    var vramAgg = VramGuardService.AggregateSamples(new[]
    {
        (@"C:\Program Files\BraveSoftware\Brave-Browser\Application\brave.exe", 420, 40),
        (@"C:\Program Files\BraveSoftware\Brave-Browser\Application\brave.exe", 180, 10),
        (@"C:\Users\Zach\AppData\Local\Discord\app-1.0\Discord.exe", 210, 15),
        (@"C:\Users\Zach\AppData\Local\Programs\Microsoft VS Code\Code.exe", 160, 10),
        (@"C:\Program Files (x86)\Steam\steamapps\common\SILENT HILL 2\SHProto\Binaries\Win64\SHProto-Win64-Shipping.exe", 6359, 1113),
    });
    Assert(vramAgg.BgDedicatedMb == 970 && vramAgg.TopHogs.Count == 3 &&
           vramAgg.TopHogs[0].Name == "Brave" && vramAgg.TopHogs[0].DedicatedMb == 600 &&
           vramAgg.GameDedicatedMb == 6359 && vramAgg.GameSharedSpilloverMb == 1113,
        $"VramGuardService aggregates top 3 background VRAM hogs ({vramAgg.BgDedicatedMb} MB) & active game PCIe spillover ({vramAgg.GameSharedSpilloverMb} MB)");

    var spillSnap = new TelemetrySnapshot
    {
        GpuName = "NVIDIA GeForce RTX 3070",
        GpuLoadPercent = 78,
        VramUsedMb = 7550,
        VramTotalMb = 8192,
        ActiveGameVramSpilloverMb = 1113,
        BackgroundVramMb = 970,
        TopBackgroundVramHogs = "Brave 600M, Discord 210M",
    };
    Assert(NvmlService.Diagnose(spillSnap).Any(d => d.Title.Contains("PCIe VRAM Spillover", StringComparison.OrdinalIgnoreCase)) &&
           new GameOptimizerService().BuildPlan(new ActiveGameInfo { Name = "SILENT HILL 2", ExeName = "SHProto-Win64-Shipping.exe" }, spillSnap, "balanced-uv").BottleneckBadge == "VRAM SPILLOVER",
        "NvmlService.Diagnose & GameOptimizerService flag PCIe VRAM spillover (>=300 MB) with culprit background hogs");

    var cleanAudit = healthSvc.RunAudit(liveTelemetry: new TelemetrySnapshot { TempC = 54, HotspotTempC = 66, GpuLoadPercent = 50, VramUsedMb = 4000, VramTotalMb = 8192 });
    Assert(!cleanAudit.Items.Any(i => i.Id is "mouse-accel" or "hvci" or "shader-cache" or "igpu-offload" or "vram-spillover") &&
           cleanAudit.Items.Any(i => i.Id == "vram-guard" && !i.CanAutoFix),
        "System Health keeps vram-guard strictly read-only (no iGPU offload auto-fix) and omits placebo checks");

    // 16. CLOUD GAMING / BROWSER LSFG DETECTION & STRAY BACKGROUND APP FILTERING (v2.2.5)
    Assert(FpsMonitorService.IsIgnoredDesktopApp("iCloudHome.exe") &&
           FpsMonitorService.IsIgnoredDesktopApp("OneDrive.exe") &&
           FpsMonitorService.IsIgnoredDesktopApp("chrome.exe") &&
           GameOptimizerService.IsIgnoredProcess("iCloudHome.exe") &&
           FpsMonitorService.IsBrowserExe("chrome.exe") &&
           FpsMonitorService.IsBrowserExe("msedge.exe") &&
           !FpsMonitorService.IsBrowserExe("eldenring.exe"),
        "Background sync apps (iCloudHome/OneDrive) are ignored and browsers are classified for LSFG cloud-gaming pairing");

    Assert(!FpsMonitorService.ShouldAcceptProcessSample(isPreferred: false, recentFramesIn2s: 6, fps: 3) &&
           !FpsMonitorService.ShouldAcceptProcessSample(isPreferred: false, recentFramesIn2s: 12, fps: 6) &&
           FpsMonitorService.ShouldAcceptProcessSample(isPreferred: false, recentFramesIn2s: 40, fps: 60) &&
           FpsMonitorService.ShouldAcceptProcessSample(isPreferred: true, recentFramesIn2s: 4, fps: 3),
        "ShouldAcceptProcessSample rejects stray 3 FPS background app redraws while keeping real games & low-FPS loading screens");

    Assert(FpsMonitorService.ShouldTreatAsStandaloneLsfgOutput(120, 80, isHwFlip: true) &&
           FpsMonitorService.ShouldTreatAsStandaloneLsfgOutput(120, 90, isHwFlip: false) &&
           !FpsMonitorService.ShouldTreatAsStandaloneLsfgOutput(24, 15, isHwFlip: false) &&
           !FpsMonitorService.ShouldTreatAsStandaloneLsfgOutput(60, 20, isHwFlip: true),
        "ShouldTreatAsStandaloneLsfgOutput detects active browser/cloud LSFG (e.g. Luna 120 FPS) while ignoring idle WinUI repaints");

    var standaloneLsfgSnap = new TelemetrySnapshot
    {
        GpuName = "NVIDIA GeForce RTX 3070",
        GpuLoadPercent = 97,
        VramUsedMb = 4200,
        VramTotalMb = 8192,
        FpsCurrent = 120,
        FpsBaseCurrent = 0,
        IsLsfgActive = true,
        ActivePresentProcess = "chrome.exe",
        PresentMode = "HW Flip · LSFG",
    };
    Assert(NativeCornerHud.FormatFpsReadout(standaloneLsfgSnap, includeUnit: true) == "120 FPS (LSFG)" &&
           NativeCornerHud.FormatFpsReadout(standaloneLsfgSnap, includeUnit: false) == "120" &&
           !NvmlService.Diagnose(standaloneLsfgSnap).Any(d => d.Detail.Contains("0→")),
        "Standalone LSFG (without base FPS) formats cleanly in HUD and diagnostics without '0→120 FPS'");

    // 17. NATIVE AMAZON LUNA / CLOUD GAMING & FULLSCREEN BROWSER FPS (NO LSFG REQUIRED) (v2.2.6)
    Assert(FpsMonitorService.IsIgnoredDesktopApp("XboxGameBarWidgets.exe") &&
           GameOptimizerService.IsIgnoredProcess("XboxGameBarWidgets.exe") &&
           FpsMonitorService.IsCloudGamingWindowTitle("Fortnite - Amazon Luna - Google Chrome") &&
           FpsMonitorService.IsCloudGamingWindowTitle("Cyberpunk 2077 | GeForce NOW - Microsoft Edge") &&
           FpsMonitorService.IsCloudGamingWindowTitle("Halo Infinite | Xbox Cloud Gaming - Google Chrome") &&
           !FpsMonitorService.IsCloudGamingWindowTitle("YouTube - Google Chrome") &&
           !FpsMonitorService.IsCloudGamingWindowTitle("GitHub - Google Chrome"),
        "Cloud gaming browser title detection matches Amazon Luna/GeForce NOW/Xbox Cloud Gaming while ignoring regular tabs");

    Assert(FpsMonitorService.IsWindowCoveringMonitor(0, 0, 2560, 1440, 0, 0, 2560, 1440) &&
           FpsMonitorService.IsWindowCoveringMonitor(-2, 0, 2562, 1440, 0, 0, 2560, 1440) &&
           !FpsMonitorService.IsWindowCoveringMonitor(0, 0, 2560, 1392, 0, 0, 2560, 1440) &&
           !FpsMonitorService.IsWindowCoveringMonitor(100, 100, 1280, 720, 0, 0, 2560, 1440),
        "IsWindowCoveringMonitor accurately distinguishes fullscreen browsers from maximized/windowed tabs");

    // 18. 1-CLICK SCALE (5S) HOTKEY PARSER, NON-ENABLING MODEL SWITCH & PERF MODE TOGGLE (v2.2.8)
    var parsedHk = LosslessScalingService.ParseHotkeyToVirtualKeys("S", "Alt Control");
    var parsedF8 = LosslessScalingService.ParseHotkeyToVirtualKeys("F8", "Shift");
    Assert(parsedHk.KeyVk == (ushort)'S' && parsedHk.ModifierVks.Contains((ushort)0x11) && parsedHk.ModifierVks.Contains((ushort)0x12) &&
           parsedF8.KeyVk == 0x77 && parsedF8.ModifierVks.Length == 1 && parsedF8.ModifierVks[0] == 0x10 &&
           LosslessScalingService.NativeInputStructSize == (IntPtr.Size == 8 ? 40 : 28),
        $"LosslessScalingService parses global hotkeys & x64 INPUT struct cleanly (size={LosslessScalingService.NativeInputStructSize})");

    lsSvc.ApplyPreset("off");
    var offModelSw = lsSvc.SetModel("LSFG3");
    var stAfterOffModel = lsSvc.GetStatus();
    Assert(offModelSw.Ok && !stAfterOffModel.Enabled && stAfterOffModel.FrameGenType == "Off" && stAfterOffModel.PreferredModel == "LSFG3",
        "SetModel(LSFG3) preserves global LSFG=Off while remembering 3.1 preference for per-game profiles");
    Assert(lsSvc.UpdateDefaultProfile(performanceMode: false).Ok && !lsSvc.GetStatus().PerformanceMode && !lsSvc.GetStatus().Enabled &&
           lsSvc.UpdateDefaultProfile(performanceMode: true).Ok && lsSvc.GetStatus().PerformanceMode && !lsSvc.GetStatus().Enabled,
        "Perf Mode toggles cleanly on/off without turning global LSFG on");

    // Default Lossless Scaling's built-in DrawFps OFF when Electron applies LSFG (avoid duplicate FPS counter)
    var drawTestGame = lsSvc.SyncPerGameProfile("LunaTest", @"C:\Games\Luna\luna.exe", "2x", monitorHz: 144);
    var drawDoc = System.Xml.Linq.XDocument.Load(lsXml);
    var lunaProf = drawDoc.Root!.Element("GameProfiles")!.Elements("Profile").FirstOrDefault(p => p.Element("Title")?.Value == "LunaTest");
    var defAfterGame = drawDoc.Root!.Element("GameProfiles")!.Elements("Profile").FirstOrDefault(p => p.Element("Title")?.Value == "Default");
    Assert(drawTestGame.Ok && lunaProf?.Element("DrawFps")?.Value == "false" &&
           defAfterGame?.Element("FrameGeneration")?.Value == "Off",
        "SyncPerGameProfile defaults Lossless Scaling DrawFps=false and keeps Default FrameGeneration=Off");

    lsSvc.ApplyPreset("smooth", monitorHz: 144);
    Assert(File.ReadAllText(lsXml).Contains("<DrawFps>false</DrawFps>") && !File.ReadAllText(lsXml).Contains("<DrawFps>true</DrawFps>"),
        "ApplyPreset defaults Lossless Scaling DrawFps=false so Electron's HUD is the single FPS readout");

    // Auto-close LSFG session resets ONLY Default FrameGeneration=Off while preserving per-game AutoScale profiles
    Assert(LosslessScalingService.ShouldAutoStopScaleSession(targetWindowAlive: false, wasCloudBrowser: false, stillCloudGamingTab: false, consecutiveIdleTicks: 0) &&
           LosslessScalingService.ShouldAutoStopScaleSession(targetWindowAlive: true, wasCloudBrowser: true, stillCloudGamingTab: false, consecutiveIdleTicks: 4, idleThresholdTicks: 4) &&
           !LosslessScalingService.ShouldAutoStopScaleSession(targetWindowAlive: true, wasCloudBrowser: true, stillCloudGamingTab: false, consecutiveIdleTicks: 2, idleThresholdTicks: 4) &&
           !LosslessScalingService.ShouldAutoStopScaleSession(targetWindowAlive: true, wasCloudBrowser: true, stillCloudGamingTab: true, consecutiveIdleTicks: 0),
        "ShouldAutoStopScaleSession triggers cleanly on window exit or sustained exit from cloud-gaming tab");

    var autoStopRes = lsSvc.StopActiveSessionAndResetGlobal("left cloud game");
    var afterStopDoc = System.Xml.Linq.XDocument.Load(lsXml);
    var defAfterStop = afterStopDoc.Root!.Element("GameProfiles")!.Elements("Profile").FirstOrDefault(p => p.Element("Title")?.Value == "Default");
    var lunaAfterStop = afterStopDoc.Root!.Element("GameProfiles")!.Elements("Profile").FirstOrDefault(p => p.Element("Title")?.Value == "LunaTest");
    Assert(autoStopRes.Ok && defAfterStop?.Element("FrameGeneration")?.Value == "Off" &&
           lunaAfterStop?.Element("AutoScale")?.Value == "true" && lunaAfterStop?.Element("FrameGeneration")?.Value != "Off",
        "StopActiveSessionAndResetGlobal resets Default to Off while preserving per-game AutoScale profiles");

    lsSvc.ApplyPreset("smooth", monitorHz: 144);
    Assert(lsSvc.GetStatus().Enabled && lsSvc.EnsureDefaultOffOnStartup() && !lsSvc.GetStatus().Enabled && !lsSvc.EnsureDefaultOffOnStartup(),
        "EnsureDefaultOffOnStartup resets stale global LSFG back to Off on launch while preserving per-game profiles");

    // 19. MULTI-GPU REGISTRY DISCRETE SCORING (AMD RADEON iGPU + DISCRETE RX 9070) & RAW SETTINGS IMPORT
    var bestAmd = AmdRadeonBackend.SelectBestRegistryCandidate(new[]
    {
        ("AMD Radeon(TM) Graphics", (string?)"32.0.1", 512),
        ("AMD Radeon RX 9070", (string?)"32.0.1", 16384),
    });
    Assert(bestAmd.Name == "AMD Radeon RX 9070" && bestAmd.VramMb == 16384,
        $"SelectBestRegistryCandidate prefers discrete AMD GPU over integrated Radeon Graphics (got '{bestAmd.Name}', {bestAmd.VramMb} MB)");

    string rawWinSettings = Path.Combine(tmpRoot, "raw-win-settings.json");
    File.WriteAllText(rawWinSettings, "{\"CustomProfiles\":[{\"Id\":\"custom-raw\",\"Name\":\"Raw UV\",\"CoreVfOffsetMhz\":105,\"MaxClockMhz\":1950,\"PowerLimitW\":220}],\"PerGameProfiles\":{\"Overwatch\":\"custom-raw\"}}");
    var rawWinStore = new SettingsStore(Path.Combine(tmpRoot, "raw-win-cfg"));
    var rawWinImp = rawWinStore.ImportBackup(rawWinSettings, "NVIDIA GeForce RTX 3070");
    Assert(rawWinImp.Ok && rawWinStore.Settings.CustomProfiles.Count == 1 && rawWinStore.Settings.CustomProfiles[0].Name == "Raw UV",
        "SettingsStore.ImportBackup preserves raw settings.json without wiping custom profiles");

    // 20. WINDOWS STARTUP TASK XML (UNLIMITED UPTIME, BATTERY-SAFE, OPENS VISIBLY BY DEFAULT)
    string xmlOpen = StartupWatchdogService.BuildScheduledTaskXml(@"C:\Apps\Electron\Electron.exe", @"C:\Apps\Electron", startMinimized: false);
    string xmlMin = StartupWatchdogService.BuildScheduledTaskXml(@"C:\Apps\Electron\Electron.exe", @"C:\Apps\Electron", startMinimized: true);
    Assert(xmlOpen.Contains("<RunLevel>HighestAvailable</RunLevel>") &&
           xmlOpen.Contains("<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>") &&
           xmlOpen.Contains("<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>") &&
           xmlOpen.Contains("<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>") &&
           xmlOpen.Contains("<WorkingDirectory>C:\\Apps\\Electron</WorkingDirectory>") &&
           !xmlOpen.Contains("--minimized") &&
           xmlMin.Contains("<Arguments>--minimized</Arguments>"),
        "StartupWatchdogService XML configures HighestAvailable Admin logon, battery-safe, unlimited PT0S uptime & visible-on-start default");

    Assert(UpdateCheckService.ParseTagFromRedirectUrl("https://github.com/zach850/Electron/releases/tag/v2.3.2") == "v2.3.2" &&
           UpdateCheckService.ParseTagFromRedirectUrl("https://github.com/zach850/Electron/releases/tag/v2.3.3/") == "v2.3.3" &&
           UpdateCheckService.ParseTagFromRedirectUrl("https://github.com/zach850/Electron/releases") == null,
        "UpdateCheckService parses rate-limit-free GitHub /releases/latest 302 redirect URL cleanly");

    // 21. LSFG 4.0 PERF MODE GUARD & CLOUD / BROWSER TUNING (AMAZON LUNA / GFN)
    lsSvc.ApplyPreset("off");
    lsSvc.SetModel("LSFG3");
    lsSvc.UpdateDefaultProfile(performanceMode: true, hdrSupport: true);
    var st31Perf = lsSvc.GetStatus();
    lsSvc.SetModel("LSFG4");
    var st40Cleared = lsSvc.GetStatus();
    Assert(st31Perf.PerformanceMode && !st31Perf.Enabled &&
           st40Cleared.PreferredModel == "LSFG4" && !st40Cleared.PerformanceMode && !st40Cleared.Enabled,
        "Switching to LSFG 4.0 clears 3.1-only Perf Mode while keeping global LSFG Off");

    lsSvc.SyncPerGameProfile("HdrLocalGame", @"C:\Games\HdrLocal\game.exe", "2x", monitorHz: 144);
    var preCloudDoc = System.Xml.Linq.XDocument.Load(lsXml);
    preCloudDoc.Root!.Element("GameProfiles")!.Elements("Profile")
        .First(p => p.Element("Title")?.Value == "HdrLocalGame")
        .SetElementValue("HdrSupport", "true");
    preCloudDoc.Save(lsXml);

    lsSvc.SetCaptureApi("DXGI");
    lsSvc.UpdateDefaultProfile(hdrSupport: true, flowScale: 100, performanceMode: true);
    var cloudOffRes = lsSvc.ApplyCloudBrowserTuning(enableActive: false, hdrSupportOverride: true);
    var stCloudOff = lsSvc.GetStatus();
    var postCloudDoc = System.Xml.Linq.XDocument.Load(lsXml);
    string hdrGameHdr = postCloudDoc.Root!.Element("GameProfiles")!.Elements("Profile")
        .First(p => p.Element("Title")?.Value == "HdrLocalGame").Element("HdrSupport")?.Value ?? "";
    // Verify manual tweaks (e.g., Flow 90%, HDR On) survive Scale (5s) arming via preserveUserTuning=true
    lsSvc.UpdateDefaultProfile(flowScale: 90, hdrSupport: true);
    var cloudOnRes = lsSvc.ApplyCloudBrowserTuning(enableActive: true, preserveUserTuning: true);
    var stCloudOn = lsSvc.GetStatus();
    var cloudSdrRes = lsSvc.ApplyCloudBrowserTuning(enableActive: false, hdrSupportOverride: false);
    var stCloudSdr = lsSvc.GetStatus();
    Assert(cloudOffRes.Ok && !stCloudOff.Enabled && stCloudOff.CaptureApi == "WGC" &&
           stCloudOff.FlowScale == 75 && !stCloudOff.PerformanceMode && stCloudOff.HdrSupport &&
           stCloudOff.GsyncSupport && stCloudOff.QueueTarget == 1 && stCloudOff.SyncMode == "DEFAULT" &&
           stCloudOff.MaxFrameLatency == 1 && stCloudOff.Multiplier == 2 && stCloudOff.Mode == "FIXED" &&
           hdrGameHdr == "true" &&
           cloudOnRes.Ok && stCloudOn.Enabled && stCloudOn.FrameGenType == "LSFG4" &&
           stCloudOn.CaptureApi == "WGC" && stCloudOn.FlowScale == 90 && stCloudOn.HdrSupport &&
           cloudSdrRes.Ok && !stCloudSdr.HdrSupport,
        "ApplyCloudBrowserTuning matches display HDR, preserves user Scale (5s) tweaks & never clobbers per-game profiles");

    store.Settings.Focus.LsfgCloudBrowserTuning = true;
    store.Save();
    bool? liveWinHdr = LosslessScalingService.DetectWindowsHdrEnabled();
    bool isHeadlessCi = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI")) || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"));
    Assert(new SettingsStore(cfgDir).Settings.Focus.LsfgCloudBrowserTuning && (liveWinHdr.HasValue || isHeadlessCi),
        $"SettingsStore round-trips LsfgCloudBrowserTuning & DetectWindowsHdrEnabled() probed live display (HDR={liveWinHdr})");

    // 22. ADAPTIVE MODE + CUSTOM TARGET FPS (STAYS OFF UNTIL ENABLED & SURVIVES SCALE 5S)
    lsSvc.ApplyPreset("off");
    var adaptModeRes = lsSvc.SetFrameGenMode("ADAPTIVE", adaptiveTargetFps: 180);
    var stAdaptOff = lsSvc.GetStatus();
    var cloudKeepAdapt = lsSvc.ApplyCloudBrowserTuning(enableActive: true, preserveUserTuning: true);
    var stCloudAdapt = lsSvc.GetStatus();
    lsSvc.ApplyPreset("off");
    var customTargetRes = lsSvc.SetFrameGenMode("ADAPTIVE", adaptiveTargetFps: 165);
    var enCurrentRes = lsSvc.EnableDefaultWithCurrentTuning();
    var stEnCurrent = lsSvc.GetStatus();
    Assert(adaptModeRes.Ok && !stAdaptOff.Enabled && stAdaptOff.Mode == "ADAPTIVE" && stAdaptOff.AdaptiveTargetFps == 180 &&
           cloudKeepAdapt.Ok && stCloudAdapt.Enabled && stCloudAdapt.Mode == "ADAPTIVE" && stCloudAdapt.AdaptiveTargetFps == 180 &&
           customTargetRes.Ok && enCurrentRes.Ok && stEnCurrent.Enabled && stEnCurrent.Mode == "ADAPTIVE" && stEnCurrent.AdaptiveTargetFps == 165,
        "SetFrameGenMode(ADAPTIVE) & EnableDefaultWithCurrentTuning persist custom Target FPS without auto-enabling global LSFG");

    Console.WriteLine($"\nWindows Test Summary: {passed} passed, {failed} failed.");
    return failed == 0 ? 0 : 1;
}
finally
{
    try { Directory.Delete(tmpRoot, true); } catch { }
}
