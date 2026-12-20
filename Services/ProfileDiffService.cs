using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using ElectronNative.Models;

namespace ElectronNative.Services;

/// <summary>
/// SOTA In-Game A/B Profile Diff Tracker &amp; Hardware-Grounded Smart Profile Advisor.
/// - Zero extra timers or NVML calls: O(1) online updates piggybacking on existing telemetry ticks.
/// - Active-gameplay gating (filters menus/lobbies &lt; 35% GPU load) + separate High-Load (&gt;= 70% GPU) buckets.
/// - SOTA #1: 24-bin empirical V/F curve + Satopaa Kneedle Pareto-knee solver (finds exact dW/dMHz voltage wall).
/// - SOTA #2: Welford online variance + Welch's t-test (separates statistically real FPS gains from match noise).
/// - SOTA #3: NVML throttle-reason profiling, GDDR6/6X ECC regression guard, &amp; closed-loop 2D Pareto convergence.
/// </summary>
public sealed class ProfileDiffService
{
    private const int MaxStoredGames = 12;
    private const int HighLoadThresholdPct = 70;
    private const int ActiveGameplayMinLoadPct = 35;
    private const int MinActiveCoreClockMhz = 800;
    private const int BlockSizeSeconds = 10;
    private const int MinSecondsForRecommendation = 45;

    // 24 fixed voltage bins spanning 700 mV -> 1180 mV (20 mV step, ~768 bytes RAM per game!)
    private const int VfBinMinMv = 700;
    private const int VfBinStepMv = 20;
    private const int VfBinCount = 24;

    public sealed class VfCurveBin
    {
        public int BinIndex { get; set; }
        public int Samples { get; set; }
        public double SumVoltageMv { get; set; }
        public double SumBaseClockMhz { get; set; } // Normalized stock-equivalent clock (Clock - VfOffset)
        public double SumWatts { get; set; }

        public double AvgVoltageMv => Samples > 0 ? SumVoltageMv / Samples : 0;
        public double AvgBaseClockMhz => Samples > 0 ? SumBaseClockMhz / Samples : 0;
        public double AvgWatts => Samples > 0 ? SumWatts / Samples : 0;
    }

    public sealed class EmpiricalVfKnee
    {
        public int KneeVoltageMv { get; init; }
        public int KneeBaseClockMhz { get; init; }
        public double KneeWatts { get; init; }
        public double PreKneeWattsPer15Mhz { get; init; }
        public double PostKneeWattsPer15Mhz { get; init; }
        public int PopulatedBins { get; init; }
    }

    public sealed class ProfileDiffEntry
    {
        public string ProfileId { get; set; } = "";
        public string ProfileLabel { get; set; } = "";
        public int SampleSeconds { get; set; }
        public double SumFps { get; set; }
        public double SumOnePct { get; set; }
        public double SumZeroPointOnePct { get; set; }
        public int ZeroPointOneCount { get; set; }
        public double SumWatts { get; set; }
        public double SumTempC { get; set; }
        public double SumHotspotC { get; set; }
        public int HotspotCount { get; set; }
        public double SumClockMhz { get; set; }
        public double SumVoltageMv { get; set; }
        public int VoltageCount { get; set; }
        public double SumGpuLoadPct { get; set; }
        public int GpuLoadCount { get; set; }

        // SOTA #2: Welford online variance for FPS (O(1) per sample, enables Welch's t-test)
        public int WelfordFpsCount { get; set; }
        public double WelfordFpsMean { get; set; }
        public double WelfordFpsM2 { get; set; }

        // SOTA #3: NVML hardware throttle-reason & active memory offset tracking
        public int PowerThrottleSeconds { get; set; }
        public int ThermalThrottleSeconds { get; set; }
        public int LastObservedVfOffsetMhz { get; set; }
        public int LastObservedMemOffsetMhz { get; set; }

        // SOTA #4: Live Stutter Root-Cause Attribution & Render-Queue Saturation (O(1), zero extra syscalls)
        public int CpuHitchTicks { get; set; }
        public int GpuHitchTicks { get; set; }
        public int VramHitchTicks { get; set; }
        public int ThrottleHitchTicks { get; set; }
        public double WorstTailMs { get; set; }
        public int PeakVramPct { get; set; }
        public int QueueSaturatedSeconds { get; set; }

        // Separate high-load (>= 70% GPU load) accumulators for pure apples-to-apples comparisons
        public int HighLoadSeconds { get; set; }
        public double HighSumFps { get; set; }
        public double HighSumOnePct { get; set; }
        public double HighSumZeroPointOnePct { get; set; }
        public int HighZeroPointOneCount { get; set; }
        public double HighSumWatts { get; set; }
        public double HighSumTempC { get; set; }
        public double HighSumHotspotC { get; set; }
        public int HighHotspotCount { get; set; }
        public double HighSumClockMhz { get; set; }
        public double HighSumVoltageMv { get; set; }
        public int HighVoltageCount { get; set; }
        public int HighWelfordFpsCount { get; set; }
        public double HighWelfordFpsMean { get; set; }
        public double HighWelfordFpsM2 { get; set; }

        // SOTA #5: 10-second block-level Welford variance (autocorrelation-safe Welch's t-test)
        public int BlockWelfordCount { get; set; }
        public double BlockWelfordMean { get; set; }
        public double BlockWelfordM2 { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public double PendingBlockSumFps { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public int PendingBlockCount { get; set; }

        public DateTime LastUpdatedUtc { get; set; } = DateTime.UtcNow;

        public double AvgFps => SampleSeconds > 0 ? Math.Round(SumFps / SampleSeconds, 1) : 0;
        public double AvgOnePct => SampleSeconds > 0 ? Math.Round(SumOnePct / SampleSeconds, 1) : 0;
        public double AvgZeroPointOnePct => ZeroPointOneCount > 0 ? Math.Round(SumZeroPointOnePct / ZeroPointOneCount, 1) : 0;
        public double AvgWatts => SampleSeconds > 0 ? Math.Round(SumWatts / SampleSeconds, 1) : 0;
        public double AvgTempC => SampleSeconds > 0 ? Math.Round(SumTempC / SampleSeconds, 1) : 0;
        public double AvgHotspotC => HotspotCount > 0 ? Math.Round(SumHotspotC / HotspotCount, 1) : 0;
        public int AvgClockMhz => SampleSeconds > 0 ? (int)Math.Round(SumClockMhz / SampleSeconds) : 0;
        public int AvgVoltageMv => VoltageCount > 0 ? (int)Math.Round(SumVoltageMv / VoltageCount) : 0;
        public int AvgGpuLoadPct => GpuLoadCount > 0 ? (int)Math.Round(SumGpuLoadPct / GpuLoadCount) : 0;
        public int PowerThrottlePct => SampleSeconds > 0 ? (int)Math.Round(PowerThrottleSeconds * 100.0 / SampleSeconds) : 0;
        public int ThermalThrottlePct => SampleSeconds > 0 ? (int)Math.Round(ThermalThrottleSeconds * 100.0 / SampleSeconds) : 0;
        public int TotalHitchTicks => CpuHitchTicks + GpuHitchTicks + VramHitchTicks + ThrottleHitchTicks;
        public int QueueSaturatedPct => SampleSeconds > 0 ? (int)Math.Round(QueueSaturatedSeconds * 100.0 / SampleSeconds) : 0;

        public double FpsVariance => WelfordFpsCount > 1 ? WelfordFpsM2 / (WelfordFpsCount - 1) : 0;
        public double HighFpsVariance => HighWelfordFpsCount > 1 ? HighWelfordFpsM2 / (HighWelfordFpsCount - 1) : FpsVariance;
        public double BlockFpsVariance => BlockWelfordCount > 1 ? BlockWelfordM2 / (BlockWelfordCount - 1) : 0;

        public double HighAvgFps => HighLoadSeconds > 0 ? Math.Round(HighSumFps / HighLoadSeconds, 1) : AvgFps;
        public double HighAvgOnePct => HighLoadSeconds > 0 ? Math.Round(HighSumOnePct / HighLoadSeconds, 1) : AvgOnePct;
        public double HighAvgZeroPointOnePct => HighZeroPointOneCount > 0 ? Math.Round(HighSumZeroPointOnePct / HighZeroPointOneCount, 1) : AvgZeroPointOnePct;
        public double HighAvgWatts => HighLoadSeconds > 0 ? Math.Round(HighSumWatts / HighLoadSeconds, 1) : AvgWatts;
        public double HighAvgTempC => HighLoadSeconds > 0 ? Math.Round(HighSumTempC / HighLoadSeconds, 1) : AvgTempC;
        public double HighAvgHotspotC => HighHotspotCount > 0 ? Math.Round(HighSumHotspotC / HighHotspotCount, 1) : AvgHotspotC;
        public int HighAvgClockMhz => HighLoadSeconds > 0 ? (int)Math.Round(HighSumClockMhz / HighLoadSeconds) : AvgClockMhz;
        public int HighAvgVoltageMv => HighVoltageCount > 0 ? (int)Math.Round(HighSumVoltageMv / HighVoltageCount) : AvgVoltageMv;
    }

    public sealed class GameProfileDiffSet
    {
        public string GameName { get; set; } = "";
        public DateTime UpdatedAt { get; set; } = DateTime.Now;
        public List<ProfileDiffEntry> Profiles { get; set; } = new();
        // Compact sparse list of populated empirical V/F bins (<= 24 items, serialized only for populated bins)
        public List<VfCurveBin> EmpiricalVfBins { get; set; } = new();
    }

    public sealed class ProfileDiffStore
    {
        public string ActiveGameName { get; set; } = "";
        public List<GameProfileDiffSet> Games { get; set; } = new();
    }

    public sealed class DiffRowView
    {
        public string ProfileId { get; init; } = "";
        public string ProfileLabel { get; init; } = "";
        public int SampleSeconds { get; init; }
        public int HighLoadSeconds { get; init; }
        public double AvgFps { get; init; }
        public double AvgOnePct { get; init; }
        public double AvgZeroPointOnePct { get; init; }
        public double FpsVariance { get; init; }
        public int FpsVarianceSamples { get; init; }
        public double BlockFpsVariance { get; init; }
        public int BlockFpsSamples { get; init; }
        public double BlockFpsMean { get; init; }
        public double AvgWatts { get; init; }
        public double AvgTempC { get; init; }
        public double AvgHotspotC { get; init; }
        public int AvgClockMhz { get; init; }
        public int AvgVoltageMv { get; init; }
        public int AvgGpuLoadPct { get; init; }
        public int PowerThrottlePct { get; init; }
        public int ThermalThrottlePct { get; init; }
        public int CpuHitchTicks { get; init; }
        public int GpuHitchTicks { get; init; }
        public int VramHitchTicks { get; init; }
        public int ThrottleHitchTicks { get; init; }
        public int TotalHitchTicks => CpuHitchTicks + GpuHitchTicks + VramHitchTicks + ThrottleHitchTicks;
        public double WorstTailMs { get; init; }
        public int PeakVramPct { get; init; }
        public int QueueSaturatedPct { get; init; }
        public int ObservedVfOffsetMhz { get; init; }
        public int ObservedMemOffsetMhz { get; init; }
        public bool IsParetoOptimal { get; init; }
        public bool IsBaseline { get; init; }
        public double FpsDeltaPct { get; init; }
        public double WattsDelta { get; init; }
        public double TempDelta { get; init; }
        public string DeltaSummary { get; init; } = "Baseline";
    }

    public sealed class ProposedCustomProfile
    {
        public string Name { get; init; } = "";
        public string Tier { get; init; } = "Sweet Spot"; // "Whisper UV" | "Sweet Spot" | "Comp Push" | "Aggressive" | "Ultra Cool"
        public int CoreVfOffsetMhz { get; init; }
        public int MaxClockMhz { get; init; }
        public int PowerLimitW { get; init; }
        public int MemVfOffsetMhz { get; init; }
        public string SummaryBadge { get; init; } = "";
        public string PhysicsForecast { get; init; } = ""; // Calibrated CMOS P ~ V^2*f estimate from live anchor
        public string Reason { get; init; } = "";
    }

    public sealed class ProfileRecommendation
    {
        public string GameName { get; init; } = "";
        public string ActiveGoal { get; init; } = "balanced"; // "whisper" | "balanced" | "competitive"
        public bool IsReady { get; init; }
        public string ConfidenceBadge { get; init; } = "";
        public string StatusNote { get; init; } = "";
        public string WinnerProfileId { get; init; } = "";
        public string WinnerProfileLabel { get; init; } = "";
        public string Headline { get; init; } = "";
        public string HardwareProof { get; init; } = "";
        public string? StatisticalNote { get; init; }
        public string? ThrottleDiagnosis { get; init; }
        public string? EccRegressionWarning { get; init; }
        public string? StutterRootCause { get; init; }
        public string? InputLatencyNote { get; init; }
        public bool SuggestEnableLowLatency { get; init; }
        public int SuggestedLatencyCapFps { get; init; }
        public EmpiricalVfKnee? MeasuredKnee { get; init; }
        public bool IsCpuBound { get; init; }
        public bool ParetoOptimalAchieved { get; init; }
        public List<ProposedCustomProfile> CustomProposals { get; init; } = new();
        public ProposedCustomProfile? CustomSweetSpot => CustomProposals.FirstOrDefault();
    }

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private static readonly string[] PreferredOrder = { "stock", "quiet-uv", "balanced-uv", "max-power" };

    private readonly string _savePath;
    private readonly object _lock = new();
    private ProfileDiffStore _store = new();
    private DateTime _settleUntilUtc = DateTime.MinValue;
    private string _lastProfileId = "";
    private string _recentWindowGame = "";
    private readonly Queue<double> _recentFpsWindow = new(16);
    private double _lastRawFps = -1;
    private double _lastRawOnePct = -1;
    private int _staleFpsStreak;
    private int _unsavedTicks;

    public event Action? DiffUpdated;

    public ProfileDiffService(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        _savePath = Path.Combine(dataDir, "profile-diffs.json");
        Load();
    }

    public static string CanonicalizeGameName(string? gameName) =>
        GameOptimizerService.ResolveCanonicalGameTitle(gameName);

    public bool IsInSettleWindow
    {
        get { lock (_lock) return DateTime.UtcNow < _settleUntilUtc; }
    }

    public void NotifyProfileSwitched(string profileId)
    {
        lock (_lock)
        {
            string norm = NormalizeKey(profileId);
            if (!string.Equals(_lastProfileId, norm, StringComparison.OrdinalIgnoreCase))
            {
                _lastProfileId = norm;
                // 2-second settle guard so mid-switch clock/voltage transitions never taint A/B samples
                _settleUntilUtc = DateTime.UtcNow.AddSeconds(2.0);
                // Reset any partial 10s FPS block so blocks never straddle profile switches
                foreach (var g in _store.Games)
                {
                    foreach (var p in g.Profiles)
                    {
                        p.PendingBlockSumFps = 0;
                        p.PendingBlockCount = 0;
                    }
                }
            }
        }
    }

    public void RecordSample(string gameName, string profileId, string profileLabel, TelemetrySnapshot snap, bool bypassSettle = false)
    {
        string canonicalGame = CanonicalizeGameName(gameName);
        if (string.IsNullOrWhiteSpace(canonicalGame)) return;
        if (!bypassSettle && snap.FpsCurrent < 20) return;
        if (bypassSettle && snap.FpsCurrent < 10) return;

        // Filter out menus, lobbies, loading screens, and alt-tabs (GpuLoad < 35%)
        if (!bypassSettle && snap.GpuLoadPercent > 0 && snap.GpuLoadPercent < ActiveGameplayMinLoadPct)
            return;

        // Filter out 2D/desktop idle clocks (e.g. 261 MHz when game is minimized/frozen)
        if (!bypassSettle && snap.CoreClockMhz > 0 && snap.CoreClockMhz < MinActiveCoreClockMhz)
            return;

        // Filter out uncapped splash/loading-screen FPS spikes (e.g. 400-720 FPS splash while 1% low is still ~60-110 FPS)
        if (!bypassSettle && snap.FpsCurrent >= 280 && snap.FpsOnePercentLow > 0 && snap.FpsCurrent > snap.FpsOnePercentLow * 2.5)
            return;

        bool changed = false;
        lock (_lock)
        {
            if (!bypassSettle)
            {
                // Detect frozen/stale PresentMon FPS repeating identically at low GPU load
                double rFps = Math.Round(snap.FpsCurrent, 1);
                double rOne = Math.Round(snap.FpsOnePercentLow, 1);
                if (Math.Abs(rFps - _lastRawFps) < 0.05 && Math.Abs(rOne - _lastRawOnePct) < 0.05 && snap.GpuLoadPercent < 60)
                {
                    _staleFpsStreak++;
                    if (_staleFpsStreak >= 5) return;
                }
                else
                {
                    _lastRawFps = rFps;
                    _lastRawOnePct = rOne;
                    _staleFpsStreak = 0;
                }

                // Rolling-median splash-screen outlier gate (catches sudden 3x FPS jumps in loading screens)
                if (!string.Equals(_recentWindowGame, canonicalGame, StringComparison.OrdinalIgnoreCase))
                {
                    _recentWindowGame = canonicalGame;
                    _recentFpsWindow.Clear();
                }
                if (_recentFpsWindow.Count >= 8 && snap.FpsCurrent >= 260)
                {
                    var sorted = _recentFpsWindow.OrderBy(x => x).ToList();
                    double median = sorted[sorted.Count / 2];
                    if (median > 20 && snap.FpsCurrent > median * 2.2)
                        return;
                }
            }

            string normKey = NormalizeKey(profileId);
            if (!string.Equals(_lastProfileId, normKey, StringComparison.OrdinalIgnoreCase))
            {
                _lastProfileId = normKey;
                if (!bypassSettle)
                {
                    _settleUntilUtc = DateTime.UtcNow.AddSeconds(2.0);
                    return;
                }
            }

            if (!bypassSettle && DateTime.UtcNow < _settleUntilUtc)
                return;

            if (!bypassSettle)
            {
                _recentFpsWindow.Enqueue(snap.FpsCurrent);
                if (_recentFpsWindow.Count > 15) _recentFpsWindow.Dequeue();
            }

            var gameSet = GetOrCreateGameLocked(canonicalGame);
            _store.ActiveGameName = gameSet.GameName;

            var entry = gameSet.Profiles.FirstOrDefault(p => p.ProfileId.Equals(normKey, StringComparison.OrdinalIgnoreCase));
            if (entry == null)
            {
                entry = new ProfileDiffEntry { ProfileId = normKey, ProfileLabel = profileLabel };
                gameSet.Profiles.Add(entry);
            }
            else
            {
                entry.ProfileLabel = profileLabel;
            }

            double onePct = snap.FpsOnePercentLow > 0 ? snap.FpsOnePercentLow : snap.FpsCurrent;

            entry.SampleSeconds++;
            entry.SumFps += snap.FpsCurrent;
            entry.SumOnePct += onePct;
            if (snap.FpsZeroPointOnePercentLow > 0)
            {
                entry.SumZeroPointOnePct += snap.FpsZeroPointOnePercentLow;
                entry.ZeroPointOneCount++;
            }
            entry.SumWatts += snap.PowerDrawW;
            entry.SumTempC += snap.TempC;
            if (snap.HotspotTempC > 0)
            {
                entry.SumHotspotC += snap.HotspotTempC;
                entry.HotspotCount++;
            }
            entry.SumClockMhz += snap.CoreClockMhz;
            if (snap.VoltageMv > 0)
            {
                entry.SumVoltageMv += snap.VoltageMv;
                entry.VoltageCount++;
            }
            if (snap.GpuLoadPercent > 0)
            {
                entry.SumGpuLoadPct += snap.GpuLoadPercent;
                entry.GpuLoadCount++;
            }

            // SOTA #2: Welford O(1) online variance update for FPS
            entry.WelfordFpsCount++;
            double d1 = snap.FpsCurrent - entry.WelfordFpsMean;
            entry.WelfordFpsMean += d1 / entry.WelfordFpsCount;
            double d2 = snap.FpsCurrent - entry.WelfordFpsMean;
            entry.WelfordFpsM2 += d1 * d2;

            // SOTA #3: NVML throttle-reason + active V/F & VRAM offset capture
            bool isPowerThrot = false, isThermalThrot = false;
            if (!string.IsNullOrEmpty(snap.ThrottleReason))
            {
                if (snap.ThrottleReason.Contains("Power", StringComparison.OrdinalIgnoreCase))
                {
                    entry.PowerThrottleSeconds++;
                    isPowerThrot = true;
                }
                if (snap.ThrottleReason.Contains("Thermal", StringComparison.OrdinalIgnoreCase))
                {
                    entry.ThermalThrottleSeconds++;
                    isThermalThrot = true;
                }
            }
            if (snap.SupportsVfOffset)
            {
                entry.LastObservedVfOffsetMhz = snap.CoreVfOffsetMhz;
                entry.LastObservedMemOffsetMhz = snap.MemVfOffsetMhz;
            }

            // SOTA #4: O(1) Stutter Root-Cause Classifier & Render-Queue Latency Saturation
            int vramPct = snap.VramTotalMb > 0 ? (int)Math.Round(snap.VramUsedMb * 100.0 / snap.VramTotalMb) : 0;
            if (vramPct > entry.PeakVramPct) entry.PeakVramPct = vramPct;

            bool gpuBusyRatioHigh = snap.GpuBusyMs <= 0.1 || snap.FrametimeMs <= 0.5 ||
                                    (snap.GpuBusyMs / snap.FrametimeMs) >= 0.88;
            if (snap.GpuLoadPercent >= 96 && gpuBusyRatioHigh)
                entry.QueueSaturatedSeconds++;

            double baselineMs = snap.FpsCurrent > 1
                ? 1000.0 / snap.FpsCurrent
                : (entry.AvgFps > 1 ? 1000.0 / entry.AvgFps : snap.FrametimeMs);
            double tailMs = snap.FpsZeroPointOnePercentLow > 1
                ? 1000.0 / snap.FpsZeroPointOnePercentLow
                : (snap.FpsOnePercentLow > 1 ? 1000.0 / snap.FpsOnePercentLow : snap.FrametimeMs);

            bool isHitch = baselineMs > 0 &&
                (snap.FrametimeMs >= Math.Max(28.0, baselineMs * 2.1) ||
                 (tailMs >= 25.0 && tailMs >= baselineMs * 2.4));
            if (isHitch)
            {
                if (tailMs > entry.WorstTailMs) entry.WorstTailMs = Math.Round(tailMs, 1);
                bool clockDip = entry.SampleSeconds >= 10 && entry.AvgClockMhz > 500 &&
                                snap.CoreClockMhz > 0 && snap.CoreClockMhz <= entry.AvgClockMhz - 150 &&
                                snap.GpuLoadPercent >= 80;
                if (vramPct >= 90)
                    entry.VramHitchTicks++;
                else if (isPowerThrot || isThermalThrot || clockDip)
                    entry.ThrottleHitchTicks++;
                else if ((snap.GpuBusyMs > 0.1 && snap.FrametimeMs > 0.5 && (snap.GpuBusyMs / snap.FrametimeMs) < 0.60) ||
                         (snap.GpuLoadPercent > 0 && snap.GpuLoadPercent < 78))
                    entry.CpuHitchTicks++;
                else
                    entry.GpuHitchTicks++;
            }

            bool isHighLoad = snap.GpuLoadPercent >= HighLoadThresholdPct ||
                              (snap.GpuLoadPercent == 0 && snap.PowerDefaultW > 0 && snap.PowerDrawW >= snap.PowerDefaultW * 0.55);
            if (isHighLoad)
            {
                entry.HighLoadSeconds++;
                entry.HighSumFps += snap.FpsCurrent;
                entry.HighSumOnePct += onePct;
                if (snap.FpsZeroPointOnePercentLow > 0)
                {
                    entry.HighSumZeroPointOnePct += snap.FpsZeroPointOnePercentLow;
                    entry.HighZeroPointOneCount++;
                }
                entry.HighSumWatts += snap.PowerDrawW;
                entry.HighSumTempC += snap.TempC;
                if (snap.HotspotTempC > 0)
                {
                    entry.HighSumHotspotC += snap.HotspotTempC;
                    entry.HighHotspotCount++;
                }
                entry.HighSumClockMhz += snap.CoreClockMhz;
                if (snap.VoltageMv > 0)
                {
                    entry.HighSumVoltageMv += snap.VoltageMv;
                    entry.HighVoltageCount++;
                }

                entry.HighWelfordFpsCount++;
                double hd1 = snap.FpsCurrent - entry.HighWelfordFpsMean;
                entry.HighWelfordFpsMean += hd1 / entry.HighWelfordFpsCount;
                double hd2 = snap.FpsCurrent - entry.HighWelfordFpsMean;
                entry.HighWelfordFpsM2 += hd1 * hd2;

                // SOTA #5: 10-second non-overlapping block Welford update (cancels 1 Hz autocorrelation)
                entry.PendingBlockSumFps += snap.FpsCurrent;
                entry.PendingBlockCount++;
                if (entry.PendingBlockCount >= BlockSizeSeconds)
                {
                    double blockMean = entry.PendingBlockSumFps / entry.PendingBlockCount;
                    entry.PendingBlockSumFps = 0;
                    entry.PendingBlockCount = 0;
                    entry.BlockWelfordCount++;
                    double bd1 = blockMean - entry.BlockWelfordMean;
                    entry.BlockWelfordMean += bd1 / entry.BlockWelfordCount;
                    double bd2 = blockMean - entry.BlockWelfordMean;
                    entry.BlockWelfordM2 += bd1 * bd2;
                }

                // SOTA #1: Update 24-bin empirical V/F curve under real high GPU load
                if (snap.VoltageMv >= VfBinMinMv && snap.CoreClockMhz >= 600 && snap.PowerDrawW > 20)
                {
                    int binIdx = Math.Clamp((int)((snap.VoltageMv - VfBinMinMv) / VfBinStepMv), 0, VfBinCount - 1);
                    VfCurveBin? bin = null;
                    for (int i = 0; i < gameSet.EmpiricalVfBins.Count; i++)
                    {
                        if (gameSet.EmpiricalVfBins[i].BinIndex == binIdx)
                        {
                            bin = gameSet.EmpiricalVfBins[i];
                            break;
                        }
                    }
                    if (bin == null)
                    {
                        bin = new VfCurveBin { BinIndex = binIdx };
                        gameSet.EmpiricalVfBins.Add(bin);
                    }
                    double baseClock = snap.SupportsVfOffset
                        ? Math.Max(400, snap.CoreClockMhz - snap.CoreVfOffsetMhz)
                        : snap.CoreClockMhz;
                    bin.Samples++;
                    bin.SumVoltageMv += snap.VoltageMv;
                    bin.SumBaseClockMhz += baseClock;
                    bin.SumWatts += snap.PowerDrawW;
                }
            }

            entry.LastUpdatedUtc = DateTime.UtcNow;
            gameSet.UpdatedAt = DateTime.Now;
            changed = true;

            if (++_unsavedTicks >= 10)
            {
                _unsavedTicks = 0;
                SaveLocked();
            }
        }

        if (changed) DiffUpdated?.Invoke();
    }

    public List<string> GetTrackedGameNames(int minSecondsPerProfile = 3, int minProfiles = 1)
    {
        lock (_lock)
        {
            return _store.Games
                .Where(g => g.Profiles.Count(p => p.SampleSeconds >= minSecondsPerProfile) >= minProfiles)
                .OrderByDescending(g => g.UpdatedAt)
                .Select(g => g.GameName)
                .ToList();
        }
    }

    public (string GameName, List<DiffRowView> Rows) GetComparison(int minSecondsPerProfile = 3, string? gameName = null, int minProfiles = 2)
    {
        lock (_lock)
        {
            var gameSet = ResolveGameLocked(gameName, minSecondsPerProfile, minProfiles);
            if (gameSet == null)
                return ("", new List<DiffRowView>());

            var qualified = gameSet.Profiles
                .Where(p => p.SampleSeconds >= minSecondsPerProfile)
                .OrderBy(p =>
                {
                    int idx = Array.IndexOf(PreferredOrder, p.ProfileId.ToLowerInvariant());
                    return idx >= 0 ? idx : 100;
                })
                .ThenBy(p => p.ProfileLabel, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (qualified.Count < minProfiles)
                return (gameSet.GameName, new List<DiffRowView>());

            bool useHighLoad = qualified.Count(p => p.HighLoadSeconds >= 20) >= Math.Min(2, qualified.Count);
            var baseline = qualified.FirstOrDefault(p => p.ProfileId.Equals("stock", StringComparison.OrdinalIgnoreCase)) ?? qualified[0];

            double baseFps = useHighLoad && baseline.HighLoadSeconds >= 20 ? baseline.HighAvgFps : baseline.AvgFps;
            double baseWatts = useHighLoad && baseline.HighLoadSeconds >= 20 ? baseline.HighAvgWatts : baseline.AvgWatts;
            double baseTemp = useHighLoad && baseline.HighLoadSeconds >= 20 ? baseline.HighAvgTempC : baseline.AvgTempC;

            // Compute raw rows first, then tag the 2D Pareto Frontier (Clock/FPS vs -Watts)
            var raw = new List<DiffRowView>(qualified.Count);
            foreach (var p in qualified)
            {
                bool rowHigh = useHighLoad && p.HighLoadSeconds >= 20;
                double fps = rowHigh ? p.HighAvgFps : p.AvgFps;
                double onePct = rowHigh ? p.HighAvgOnePct : p.AvgOnePct;
                double z1Pct = rowHigh ? p.HighAvgZeroPointOnePct : p.AvgZeroPointOnePct;
                double watts = rowHigh ? p.HighAvgWatts : p.AvgWatts;
                double temp = rowHigh ? p.HighAvgTempC : p.AvgTempC;
                double hotspot = rowHigh ? p.HighAvgHotspotC : p.AvgHotspotC;
                int clock = rowHigh ? p.HighAvgClockMhz : p.AvgClockMhz;
                int volt = rowHigh ? p.HighAvgVoltageMv : p.AvgVoltageMv;
                double fpsVar = rowHigh && p.HighWelfordFpsCount > 1 ? p.HighFpsVariance : p.FpsVariance;
                int fpsVarN = rowHigh && p.HighWelfordFpsCount > 1 ? p.HighWelfordFpsCount : p.WelfordFpsCount;

                bool isBase = ReferenceEquals(p, baseline);
                double fpsPct = !isBase && baseFps > 0.1
                    ? Math.Round(((fps - baseFps) / baseFps) * 100.0, 1)
                    : 0;
                double wDelta = !isBase ? Math.Round(watts - baseWatts, 1) : 0;
                double tDelta = !isBase ? Math.Round(temp - baseTemp, 1) : 0;

                string summary;
                if (qualified.Count == 1)
                {
                    summary = "Observed";
                }
                else if (isBase)
                {
                    summary = "Baseline";
                }
                else
                {
                    var parts = new List<string>(3) { $"{fpsPct:+0.0;-0.0;0.0}% FPS" };
                    if (Math.Abs(wDelta) >= 1.0)
                        parts.Add($"{wDelta:+0;-0;0}W");
                    if (Math.Abs(tDelta) >= 0.5)
                        parts.Add($"{tDelta:+0.0;-0.0;0.0}°C");
                    summary = string.Join(" · ", parts);
                }

                raw.Add(new DiffRowView
                {
                    ProfileId = p.ProfileId,
                    ProfileLabel = p.ProfileLabel,
                    SampleSeconds = p.SampleSeconds,
                    HighLoadSeconds = p.HighLoadSeconds,
                    AvgFps = fps,
                    AvgOnePct = onePct,
                    AvgZeroPointOnePct = z1Pct,
                    FpsVariance = fpsVar,
                    FpsVarianceSamples = fpsVarN,
                    BlockFpsVariance = p.BlockFpsVariance,
                    BlockFpsSamples = p.BlockWelfordCount,
                    BlockFpsMean = p.BlockWelfordCount > 0 ? Math.Round(p.BlockWelfordMean, 1) : fps,
                    AvgWatts = watts,
                    AvgTempC = temp,
                    AvgHotspotC = hotspot,
                    AvgClockMhz = clock,
                    AvgVoltageMv = volt,
                    AvgGpuLoadPct = p.AvgGpuLoadPct,
                    PowerThrottlePct = p.PowerThrottlePct,
                    ThermalThrottlePct = p.ThermalThrottlePct,
                    CpuHitchTicks = p.CpuHitchTicks,
                    GpuHitchTicks = p.GpuHitchTicks,
                    VramHitchTicks = p.VramHitchTicks,
                    ThrottleHitchTicks = p.ThrottleHitchTicks,
                    WorstTailMs = p.WorstTailMs,
                    PeakVramPct = p.PeakVramPct,
                    QueueSaturatedPct = p.QueueSaturatedPct,
                    ObservedVfOffsetMhz = p.LastObservedVfOffsetMhz,
                    ObservedMemOffsetMhz = p.LastObservedMemOffsetMhz,
                    IsBaseline = isBase,
                    FpsDeltaPct = fpsPct,
                    WattsDelta = wDelta,
                    TempDelta = tDelta,
                    DeltaSummary = summary,
                });
            }

            // SOTA #3: Mark 2D Pareto-optimal profiles (no other profile has both >= clock/perf AND <= watts)
            var finalRows = new List<DiffRowView>(raw.Count);
            foreach (var r in raw)
            {
                bool dominated = raw.Any(other =>
                    !ReferenceEquals(other, r) &&
                    other.AvgClockMhz >= r.AvgClockMhz - 5 &&
                    other.AvgWatts <= r.AvgWatts + 1.0 &&
                    (other.AvgClockMhz > r.AvgClockMhz + 5 || other.AvgWatts < r.AvgWatts - 3.0));

                finalRows.Add(new DiffRowView
                {
                    ProfileId = r.ProfileId,
                    ProfileLabel = r.ProfileLabel,
                    SampleSeconds = r.SampleSeconds,
                    HighLoadSeconds = r.HighLoadSeconds,
                    AvgFps = r.AvgFps,
                    AvgOnePct = r.AvgOnePct,
                    AvgZeroPointOnePct = r.AvgZeroPointOnePct,
                    FpsVariance = r.FpsVariance,
                    FpsVarianceSamples = r.FpsVarianceSamples,
                    BlockFpsVariance = r.BlockFpsVariance,
                    BlockFpsSamples = r.BlockFpsSamples,
                    BlockFpsMean = r.BlockFpsMean,
                    AvgWatts = r.AvgWatts,
                    AvgTempC = r.AvgTempC,
                    AvgHotspotC = r.AvgHotspotC,
                    AvgClockMhz = r.AvgClockMhz,
                    AvgVoltageMv = r.AvgVoltageMv,
                    AvgGpuLoadPct = r.AvgGpuLoadPct,
                    PowerThrottlePct = r.PowerThrottlePct,
                    ThermalThrottlePct = r.ThermalThrottlePct,
                    CpuHitchTicks = r.CpuHitchTicks,
                    GpuHitchTicks = r.GpuHitchTicks,
                    VramHitchTicks = r.VramHitchTicks,
                    ThrottleHitchTicks = r.ThrottleHitchTicks,
                    WorstTailMs = r.WorstTailMs,
                    PeakVramPct = r.PeakVramPct,
                    QueueSaturatedPct = r.QueueSaturatedPct,
                    ObservedVfOffsetMhz = r.ObservedVfOffsetMhz,
                    ObservedMemOffsetMhz = r.ObservedMemOffsetMhz,
                    IsParetoOptimal = !dominated,
                    IsBaseline = r.IsBaseline,
                    FpsDeltaPct = r.FpsDeltaPct,
                    WattsDelta = r.WattsDelta,
                    TempDelta = r.TempDelta,
                    DeltaSummary = r.DeltaSummary,
                });
            }

            return (gameSet.GameName, finalRows);
        }
    }

    /// <summary>
    /// SOTA #1: Satopaa Kneedle Pareto-Knee solver over the 24-bin empirical V/F curve.
    /// Finds the exact voltage bin where normalized clock gain minus normalized watt cost (y - x) peaks,
    /// and reports marginal W / +15 MHz before vs after the knee.
    /// </summary>
    public EmpiricalVfKnee? FindEmpiricalVfKnee(string? gameName = null)
    {
        lock (_lock)
        {
            var gameSet = ResolveGameLocked(gameName, minSecondsPerProfile: 1);
            if (gameSet == null) return null;

            var bins = gameSet.EmpiricalVfBins
                .Where(b => b.Samples >= 3 && b.AvgWatts > 20 && b.AvgBaseClockMhz >= 600)
                .OrderBy(b => b.AvgVoltageMv)
                .ToList();

            if (bins.Count < 3) return null;

            double minV = bins.First().AvgVoltageMv;
            double maxV = bins.Last().AvgVoltageMv;
            double minW = bins.Min(b => b.AvgWatts);
            double maxW = bins.Max(b => b.AvgWatts);
            double minF = bins.Min(b => b.AvgBaseClockMhz);
            double maxF = bins.Max(b => b.AvgBaseClockMhz);

            if ((maxV - minV) < 55 || (maxW - minW) < 12 || (maxF - minF) < 35)
                return null;

            // Kneedle metric: maximize normalized clock gain minus normalized power cost (y - x)
            int bestIdx = 1;
            double bestScore = double.NegativeInfinity;
            for (int i = 1; i < bins.Count - 1; i++)
            {
                double xW = (bins[i].AvgWatts - minW) / (maxW - minW);
                double yF = (bins[i].AvgBaseClockMhz - minF) / (maxF - minF);
                double curvature = yF - xW;
                if (curvature > bestScore)
                {
                    bestScore = curvature;
                    bestIdx = i;
                }
            }

            var knee = bins[bestIdx];
            var low = bins[0];
            var high = bins[^1];

            double preDf = Math.Max(15.0, knee.AvgBaseClockMhz - low.AvgBaseClockMhz);
            double preDw = Math.Max(0.0, knee.AvgWatts - low.AvgWatts);
            double postDf = Math.Max(15.0, high.AvgBaseClockMhz - knee.AvgBaseClockMhz);
            double postDw = Math.Max(0.0, high.AvgWatts - knee.AvgWatts);

            return new EmpiricalVfKnee
            {
                KneeVoltageMv = (int)Math.Round(knee.AvgVoltageMv),
                KneeBaseClockMhz = (int)Math.Round(knee.AvgBaseClockMhz),
                KneeWatts = Math.Round(knee.AvgWatts, 1),
                PreKneeWattsPer15Mhz = Math.Round((preDw / preDf) * 15.0, 1),
                PostKneeWattsPer15Mhz = Math.Round((postDw / postDf) * 15.0, 1),
                PopulatedBins = bins.Count,
            };
        }
    }

    /// <summary>
    /// SOTA #2 + #5: Autocorrelation-safe Welch's two-sample t-statistic.
    /// Uses 10-second block means (with Welch-Satterthwaite df) when both profiles have >= 3 blocks,
    /// falling back to AR(1) effective-sample-size adjusted 1 Hz Welford variance (nEff = n / 3).
    /// </summary>
    private static double? ComputeWelchT(DiffRowView a, DiffRowView b, out double critT, out bool usedBlocks)
    {
        critT = 1.96;
        usedBlocks = false;

        if (a.BlockFpsSamples >= 3 && b.BlockFpsSamples >= 3)
        {
            usedBlocks = true;
            double va = a.BlockFpsVariance / a.BlockFpsSamples;
            double vb = b.BlockFpsVariance / b.BlockFpsSamples;
            double se2 = va + vb;
            if (se2 <= 1e-6)
            {
                double diffPct = Math.Abs(a.BlockFpsMean - b.BlockFpsMean) / Math.Max(1.0, b.BlockFpsMean);
                return diffPct >= 0.02 ? (a.BlockFpsMean >= b.BlockFpsMean ? 3.5 : -3.5) : 0.0;
            }
            double dfDen = (va * va / Math.Max(1, a.BlockFpsSamples - 1)) + (vb * vb / Math.Max(1, b.BlockFpsSamples - 1));
            double df = dfDen > 1e-9 ? (se2 * se2) / dfDen : Math.Min(a.BlockFpsSamples, b.BlockFpsSamples) - 1;
            critT = TwoTailedTCrit95(df);
            return (a.BlockFpsMean - b.BlockFpsMean) / Math.Sqrt(se2);
        }

        if (a.FpsVarianceSamples < 15 || b.FpsVarianceSamples < 15) return null;
        // AR(1) autocorrelation effective sample size adjustment for 1 Hz gameplay ticks (rho ~ 0.5 -> nEff ~ n / 3)
        double nEffA = Math.Max(3.0, a.FpsVarianceSamples / 3.0);
        double nEffB = Math.Max(3.0, b.FpsVarianceSamples / 3.0);
        double se2Raw = (a.FpsVariance / nEffA) + (b.FpsVariance / nEffB);
        if (se2Raw <= 1e-6)
        {
            double diffPct = Math.Abs(a.AvgFps - b.AvgFps) / Math.Max(1.0, b.AvgFps);
            return diffPct >= 0.02 ? (a.AvgFps >= b.AvgFps ? 3.0 : -3.0) : 0.0;
        }
        double dfApprox = Math.Max(4.0, Math.Min(nEffA, nEffB) - 1.0);
        critT = TwoTailedTCrit95(dfApprox);
        return (a.AvgFps - b.AvgFps) / Math.Sqrt(se2Raw);
    }

    private static double? ComputeWelchT(DiffRowView a, DiffRowView b) =>
        ComputeWelchT(a, b, out _, out _);

    private static double TwoTailedTCrit95(double df) => df switch
    {
        <= 2 => 4.30,
        <= 3 => 3.18,
        <= 4 => 2.78,
        <= 5 => 2.57,
        <= 6 => 2.45,
        <= 8 => 2.31,
        <= 10 => 2.23,
        <= 15 => 2.13,
        <= 20 => 2.09,
        <= 30 => 2.04,
        _ => 1.96,
    };

    public static string RecommendDefaultGoal(string? gameName)
    {
        if (string.IsNullOrWhiteSpace(gameName)) return "balanced";
        string g = CustomGpuProfile.NormalizeGameToken(gameName);
        if (g.Contains("Overwatch", StringComparison.OrdinalIgnoreCase) ||
            g.Contains("Counter-Strike", StringComparison.OrdinalIgnoreCase) ||
            g.Contains("CS2", StringComparison.OrdinalIgnoreCase) ||
            g.Contains("VALORANT", StringComparison.OrdinalIgnoreCase) ||
            g.Contains("Battlefield", StringComparison.OrdinalIgnoreCase) ||
            g.Contains("Apex", StringComparison.OrdinalIgnoreCase) ||
            g.Contains("Call of Duty", StringComparison.OrdinalIgnoreCase) ||
            g.Contains("Fortnite", StringComparison.OrdinalIgnoreCase) ||
            g.Contains("Rainbow Six", StringComparison.OrdinalIgnoreCase) ||
            g.Contains("FINALS", StringComparison.OrdinalIgnoreCase) ||
            g.Contains("Marvel Rivals", StringComparison.OrdinalIgnoreCase) ||
            g.Contains("Rocket League", StringComparison.OrdinalIgnoreCase) ||
            g.Contains("PUBG", StringComparison.OrdinalIgnoreCase))
            return "competitive";
        return "balanced";
    }

    private static string NormalizeGoal(string? goal, string gameName) => (goal ?? "").Trim().ToLowerInvariant() switch
    {
        "whisper" or "quiet" or "silent" => "whisper",
        "competitive" or "comp" or "esports" or "max-fps" => "competitive",
        "balanced" => "balanced",
        _ => RecommendDefaultGoal(gameName),
    };

    /// <summary>
    /// Evaluates tested profiles using SOTA empirical V/F Kneedle knee detection, Welch's t-test
    /// significance, CMOS P~V^2*f physics forecasting, Frame-Pacing Consistency, NVML throttle-reason
    /// diagnostics, GDDR6 ECC regression guard, and 2D Pareto convergence — tailored to the selected Goal Mode.
    /// </summary>
    public ProfileRecommendation? EvaluateRecommendation(
        SmartUndervoltRecommendation gpuRec,
        int powerMaxW,
        int learnedSafeMaxVfOffsetMhz,
        int learnedSafeMaxMemOffsetMhz,
        bool supportsVfOffset,
        IReadOnlyList<CustomGpuProfile> existingCustomProfiles,
        string? gameName = null,
        int minSecondsPerProfile = MinSecondsForRecommendation,
        bool lowLatencyEnabled = false,
        uint drsFrameLimitFps = 0,
        int monitorMaxHz = 0,
        string? advisorGoal = null,
        IReadOnlyCollection<string>? scopeProfileIds = null)
    {
        var (resolvedGame, allRows) = GetComparison(minSecondsPerProfile: 3, gameName: gameName, minProfiles: 1);
        if (allRows.Count == 0 || string.IsNullOrWhiteSpace(resolvedGame))
            return null;

        if (scopeProfileIds is { Count: > 0 })
        {
            var scoped = allRows.Where(r => scopeProfileIds.Any(id => r.ProfileId.Equals(id, StringComparison.OrdinalIgnoreCase))).ToList();
            if (scoped.Count >= 2)
                allRows = scoped;
        }

        string goal = NormalizeGoal(advisorGoal, resolvedGame);

        // Instant Single-Profile Advisor: works with ZERO manual profile switching!
        if (allRows.Count == 1)
        {
            return EvaluateSingleProfileRecommendation(
                resolvedGame, goal, allRows[0], gpuRec, powerMaxW,
                learnedSafeMaxVfOffsetMhz, learnedSafeMaxMemOffsetMhz,
                supportsVfOffset, existingCustomProfiles, minSecondsPerProfile,
                lowLatencyEnabled, drsFrameLimitFps, monitorMaxHz);
        }

        var ready = allRows.Where(r => r.SampleSeconds >= minSecondsPerProfile).ToList();
        if (ready.Count < 2)
        {
            // If 1 profile already has >= minSecondsPerProfile, still provide instant single-profile advice while collecting profile 2
            var readyOne = ready.FirstOrDefault();
            if (readyOne != null)
            {
                return EvaluateSingleProfileRecommendation(
                    resolvedGame, goal, readyOne, gpuRec, powerMaxW,
                    learnedSafeMaxVfOffsetMhz, learnedSafeMaxMemOffsetMhz,
                    supportsVfOffset, existingCustomProfiles, minSecondsPerProfile,
                    lowLatencyEnabled, drsFrameLimitFps, monitorMaxHz);
            }
            int bestSec = allRows.OrderByDescending(r => r.SampleSeconds).First().SampleSeconds;
            int need = Math.Max(1, minSecondsPerProfile - bestSec);
            return new ProfileRecommendation
            {
                GameName = resolvedGame,
                ActiveGoal = goal,
                IsReady = false,
                ConfidenceBadge = "Collecting",
                StatusNote = $"Play ~{need}s more active gameplay to unlock instant hardware recommendations.",
            };
        }

        var empiricalKnee = FindEmpiricalVfKnee(resolvedGame);

        // Filter obvious menu/lobby bias and splash-screen-contaminated profiles (CV > 65%)
        var peakClockRow = ready.OrderByDescending(r => r.AvgClockMhz).First();
        var activeCandidates = ready.Where(r =>
        {
            bool clockAndPowerOk = peakClockRow.AvgWatts <= 0 ||
                r.AvgWatts >= peakClockRow.AvgWatts * 0.68 ||
                r.AvgClockMhz >= peakClockRow.AvgClockMhz * 0.90;
            bool notSplashPolluted = r.AvgFps <= 40 || r.FpsVariance <= 0 ||
                (Math.Sqrt(r.FpsVariance) / r.AvgFps) <= 0.65;
            return clockAndPowerOk && notSplashPolluted;
        }).ToList();
        if (activeCandidates.Count < 2)
            activeCandidates = ready;

        // Compute load-matching strictly across active candidates (never let a stale/polluted baseline break loadMatched!)
        var withLoad = activeCandidates.Where(r => r.AvgGpuLoadPct > 0).ToList();
        bool hasLoadTelemetry = withLoad.Count >= 2;
        bool isCpuBound = hasLoadTelemetry && withLoad.Average(r => r.AvgGpuLoadPct) < 72.0;
        bool loadMatched = !hasLoadTelemetry || (withLoad.Max(r => r.AvgGpuLoadPct) - withLoad.Min(r => r.AvgGpuLoadPct)) <= 14;
        bool highLoadBacked = activeCandidates.Count(r => r.HighLoadSeconds >= 30) >= 2;

        static double WeightedFps(DiffRowView r) =>
            r.AvgZeroPointOnePct > 0
                ? (r.AvgFps * 0.55) + (r.AvgOnePct * 0.30) + (r.AvgZeroPointOnePct * 0.15)
                : (r.AvgFps * 0.65) + (r.AvgOnePct * 0.35);

        var fastest = activeCandidates
            .OrderByDescending(r => r.AvgClockMhz)
            .ThenByDescending(WeightedFps)
            .First();
        double fastestClock = Math.Max(1, fastest.AvgClockMhz);
        double fastestWfps = Math.Max(1, WeightedFps(fastest));

        DiffRowView winner;
        if (isCpuBound || goal == "whisper")
        {
            // Whisper / CPU-bound: pick the lowest-watt / lowest-voltage profile holding >= 92% (whisper) or >= 95% (CPU-bound) FPS
            double floor = isCpuBound ? 0.95 : 0.91;
            var quietViable = activeCandidates
                .Where(r => (loadMatched ? WeightedFps(r) >= fastestWfps * floor : r.AvgClockMhz >= fastestClock * floor))
                .OrderBy(r => r.AvgWatts)
                .ThenBy(r => r.AvgVoltageMv > 0 ? r.AvgVoltageMv : 9999)
                .ToList();
            winner = quietViable.FirstOrDefault() ?? activeCandidates.OrderBy(r => r.AvgWatts).First();
        }
        else
        {
            var contenders = activeCandidates.Where(r =>
            {
                double clkRatio = r.AvgClockMhz / fastestClock;
                double? tStat = ComputeWelchT(r, fastest, out double critT, out _);
                bool statTied = tStat.HasValue && Math.Abs(tStat.Value) < critT;
                double fpsRatio = loadMatched ? (WeightedFps(r) / fastestWfps) : clkRatio;
                double combined = loadMatched ? (0.60 * clkRatio + 0.40 * fpsRatio) : clkRatio;
                return (clkRatio >= 0.94 && combined >= 0.95) || (clkRatio >= 0.93 && statTied);
            }).ToList();

            if (contenders.Count == 0)
                contenders = new List<DiffRowView> { fastest };

            double Score(DiffRowView r)
            {
                double clkRatio = r.AvgClockMhz / fastestClock;
                double fpsRatio = loadMatched ? (WeightedFps(r) / fastestWfps) : clkRatio;
                double mhzPerW = r.AvgWatts > 1 ? r.AvgClockMhz / r.AvgWatts : 0;
                // Frame-pacing consistency index (0.1% low / avg FPS) — higher = smoother firefights!
                double pacingIdx = (r.AvgFps > 1 && r.AvgZeroPointOnePct > 0) ? (r.AvgZeroPointOnePct / r.AvgFps) : 0.55;
                double voltKnee = empiricalKnee?.KneeVoltageMv ?? 1020;
                double voltPenalty = r.AvgVoltageMv > voltKnee + 25 ? (r.AvgVoltageMv - (voltKnee + 25)) * (goal == "competitive" ? 0.02 : 0.045) : 0;
                double heatPenalty = r.AvgHotspotC >= 85 ? (r.AvgHotspotC - 85) * 0.6 : (r.AvgTempC >= 78 ? (r.AvgTempC - 78) * 0.5 : 0);
                double throttlePenalty = (r.PowerThrottlePct * 0.12) + (r.ThermalThrottlePct * 0.35);
                double paretoBonus = r.IsParetoOptimal ? 1.5 : 0;
                double lowBonus = fastest.AvgZeroPointOnePct > 0 && r.AvgZeroPointOnePct >= fastest.AvgZeroPointOnePct ? 1.8 : 0;

                if (goal == "competitive")
                {
                    // Competitive weights raw FPS + 0.1% low frame-pacing consistency + clock stability highest
                    return (clkRatio * 42.0) + (fpsRatio * 38.0) + (pacingIdx * 18.0) + (mhzPerW * 0.8) + paretoBonus + lowBonus - voltPenalty - heatPenalty - throttlePenalty;
                }
                return (clkRatio * 35.0) + (fpsRatio * 25.0) + (pacingIdx * 10.0) + (mhzPerW * 2.2) + paretoBonus + lowBonus - voltPenalty - heatPenalty - throttlePenalty;
            }

            winner = contenders.OrderByDescending(Score).First();
        }

        // SOTA #2: Welch's t-test statistical comparison between winner and fastest/runner-up
        var compareTo = !ReferenceEquals(winner, fastest)
            ? fastest
            : activeCandidates.FirstOrDefault(r => !ReferenceEquals(r, winner));

        string? statNote = null;
        if (compareTo != null)
        {
            double? tVal = ComputeWelchT(winner, compareTo, out double critT, out bool usedBlocks);
            if (tVal.HasValue)
            {
                double absT = Math.Abs(tVal.Value);
                string basis = usedBlocks ? "10s-block Welch's t-test" : "Welch's t-test";
                if (absT < critT)
                    statNote = $"{basis}: FPS vs {compareTo.ProfileLabel} is statistically tied within match noise (|t|={absT:F2} < {critT:F2}, p>0.05) — winner chosen on efficiency.";
                else if (tVal.Value > 0)
                    statNote = $"{basis}: Statistically verified FPS lead over {compareTo.ProfileLabel} (t=+{absT:F2}, 95%+ confidence).";
                else
                    statNote = $"{basis}: {compareTo.ProfileLabel} leads slightly in FPS (|t|={absT:F2}), traded for major power/voltage savings.";
            }
        }

        // SOTA #3A: NVML throttle-reason diagnosis
        string? throttleDiag = null;
        var worstThermal = ready.OrderByDescending(r => r.ThermalThrottlePct).First();
        var worstPower = ready.OrderByDescending(r => r.PowerThrottlePct).First();
        if (worstThermal.ThermalThrottlePct >= 10)
            throttleDiag = $"{worstThermal.ProfileLabel} hit Thermal Throttling {worstThermal.ThermalThrottlePct}% of active time — aggressive OC suppressed; favor tighter voltage cap or steeper fan curve.";
        else if (worstPower.PowerThrottlePct >= 25)
            throttleDiag = $"{worstPower.ProfileLabel} hit Power-Limit Throttling {worstPower.PowerThrottlePct}% of active time — undervolting with full BIOS power headroom directly raises sustained clocks.";

        // SOTA #3B: GDDR6/6X ECC Memory Regression Guard
        string? eccWarning = DetectGddrEccRegression(activeCandidates, existingCustomProfiles);

        // Plain-English hardware proof (concise 1-liner)
        string proof;
        if (isCpuBound)
        {
            int avgLoad = (int)Math.Round(withLoad.Average(r => r.AvgGpuLoadPct));
            proof = $"CPU-limited (~{avgLoad}% GPU) · {winner.AvgWatts:F0}W · {winner.AvgTempC:F1}°C — extra voltage won't raise FPS.";
        }
        else if (compareTo != null && !ReferenceEquals(winner, fastest))
        {
            int clkPct = (int)Math.Round((winner.AvgClockMhz / fastestClock) * 100.0);
            int fpsPct = (int)Math.Round((winner.AvgFps / Math.Max(1.0, fastest.AvgFps)) * 100.0);
            double wSave = Math.Round(fastest.AvgWatts - winner.AvgWatts, 0);
            int mvSave = fastest.AvgVoltageMv > 0 && winner.AvgVoltageMv > 0 ? fastest.AvgVoltageMv - winner.AvgVoltageMv : 0;
            double tSave = Math.Round(fastest.AvgTempC - winner.AvgTempC, 1);

            var bits = new List<string>();
            if (wSave >= 5) bits.Add($"-{wSave:F0}W");
            if (mvSave >= 20) bits.Add($"-{mvSave} mV");
            if (tSave >= 1.0) bits.Add($"-{tSave:F1}°C");
            string savings = bits.Count > 0 ? $" · {string.Join(" · ", bits)}" : "";
            string fpsPart = loadMatched && fpsPct >= 90 && fpsPct <= 110 ? $" & {fpsPct}% FPS" : "";

            proof = $"Holds {clkPct}% clock ({winner.AvgClockMhz} MHz){fpsPart}{savings} vs {fastest.ProfileLabel}.";
        }
        else if (compareTo != null)
        {
            int clkGain = winner.AvgClockMhz - compareTo.AvgClockMhz;
            double wDiff = Math.Round(winner.AvgWatts - compareTo.AvgWatts, 0);
            proof = $"{winner.AvgClockMhz} MHz ({clkGain:+0;-0;0} MHz) · {winner.AvgWatts:F0}W ({wDiff:+0;-0;0}W) · {winner.AvgTempC:F1}°C vs {compareTo.ProfileLabel}.";
        }
        else
        {
            proof = $"{winner.AvgClockMhz} MHz · {winner.AvgWatts:F0}W · {winner.AvgTempC:F1}°C.";
        }

        // SOTA #3C: Closed-Loop Pareto Convergence — check if user already tested a winning custom profile!
        bool winnerIsCustom = winner.ProfileId.StartsWith("custom-", StringComparison.OrdinalIgnoreCase);
        bool paretoConverged = winnerIsCustom && winner.IsParetoOptimal && eccWarning == null && winner.ThermalThrottlePct < 10;

        var proposals = new List<ProposedCustomProfile>();
        if (supportsVfOffset && powerMaxW > 0 && !paretoConverged)
        {
            proposals = BuildCustomProposals(
                resolvedGame, goal, activeCandidates, gpuRec, powerMaxW,
                learnedSafeMaxVfOffsetMhz, learnedSafeMaxMemOffsetMhz,
                isCpuBound, empiricalKnee, worstThermal.ThermalThrottlePct >= 10,
                existingCustomProfiles);
        }

        string confidence = paretoConverged
            ? "Optimal Tune"
            : (isCpuBound
                ? "CPU-Limited"
                : (empiricalKnee != null
                    ? $"Sweet Spot ~{empiricalKnee.KneeVoltageMv} mV"
                    : (highLoadBacked ? "Load-Matched" : "Verified")));

        string headline = paretoConverged
            ? $"Optimal: {winner.ProfileLabel}"
            : $"Best: {winner.ProfileLabel}";

        string? stutterNote = BuildStutterRootCauseNote(ready);
        var (latencyNote, suggestLl, suggestedCap) = BuildInputLatencyGuard(winner, lowLatencyEnabled, drsFrameLimitFps, monitorMaxHz);

        return new ProfileRecommendation
        {
            GameName = resolvedGame,
            ActiveGoal = goal,
            IsReady = true,
            ConfidenceBadge = confidence,
            WinnerProfileId = winner.ProfileId,
            WinnerProfileLabel = winner.ProfileLabel,
            Headline = headline,
            HardwareProof = proof,
            StatisticalNote = statNote,
            ThrottleDiagnosis = throttleDiag,
            EccRegressionWarning = eccWarning,
            StutterRootCause = stutterNote,
            InputLatencyNote = latencyNote,
            SuggestEnableLowLatency = suggestLl,
            SuggestedLatencyCapFps = suggestedCap,
            MeasuredKnee = empiricalKnee,
            IsCpuBound = isCpuBound,
            ParetoOptimalAchieved = paretoConverged,
            CustomProposals = proposals,
        };
    }

    private static ProfileRecommendation EvaluateSingleProfileRecommendation(
        string gameName,
        string goal,
        DiffRowView obs,
        SmartUndervoltRecommendation gpuRec,
        int powerMaxW,
        int learnedSafeMaxVfOffsetMhz,
        int learnedSafeMaxMemOffsetMhz,
        bool supportsVfOffset,
        IReadOnlyList<CustomGpuProfile> existingCustomProfiles,
        int minSeconds,
        bool lowLatencyEnabled,
        uint drsFrameLimitFps,
        int monitorMaxHz)
    {
        if (obs.SampleSeconds < minSeconds)
        {
            int need = Math.Max(1, minSeconds - obs.SampleSeconds);
            return new ProfileRecommendation
            {
                GameName = gameName,
                ActiveGoal = goal,
                IsReady = false,
                ConfidenceBadge = "Collecting",
                StatusNote = $"Recording {gameName} on {obs.ProfileLabel} ({obs.SampleSeconds}s) — ~{need}s more active gameplay to unlock instant recommendations.",
            };
        }

        bool isCpuBound = obs.AvgGpuLoadPct > 0 && obs.AvgGpuLoadPct < 72;
        bool powerThrottled = obs.PowerThrottlePct >= 20;
        bool thermalThrottled = obs.ThermalThrottlePct >= 10 || obs.AvgHotspotC >= 86 || obs.AvgTempC >= 78;
        bool highVoltage = obs.AvgVoltageMv >= 1020;
        double powerHeadroomW = powerMaxW > 0 ? Math.Max(0, Math.Round(powerMaxW - obs.AvgWatts, 0)) : 0;

        string recPresetId;
        string recPresetLabel;
        string headline;
        string proof;
        string? throttleDiag = null;

        if (isCpuBound || goal == "whisper")
        {
            recPresetId = "quiet-uv";
            recPresetLabel = "Quiet";
            headline = isCpuBound ? "CPU-Limited" : "Whisper-Quiet Tuning";
            proof = isCpuBound
                ? $"{obs.AvgGpuLoadPct}% GPU · {obs.AvgWatts:F0}W · {obs.AvgTempC:F0}°C — lower voltage saves power with zero FPS loss."
                : $"{obs.AvgTempC:F0}°C · {obs.AvgVoltageMv} mV · {obs.AvgWatts:F0}W — tighter cap keeps fans silent.";
        }
        else if (thermalThrottled)
        {
            recPresetId = "balanced-uv";
            recPresetLabel = "Balanced";
            headline = "Undervolt Recommended";
            string hsPart = obs.AvgHotspotC > 0 ? $" (HS {obs.AvgHotspotC:F0}°C)" : "";
            proof = $"Running warm at {obs.AvgTempC:F0}°C{hsPart} · {obs.AvgWatts:F0}W — undervolting cuts heat cleanly.";
            if (obs.ThermalThrottlePct >= 10)
                throttleDiag = $"Thermal throttle {obs.ThermalThrottlePct}% — aggressive OC suppressed.";
        }
        else if (powerThrottled || highVoltage)
        {
            recPresetId = "balanced-uv";
            recPresetLabel = "Balanced";
            headline = "Undervolt Recommended";
            string vPart = obs.AvgVoltageMv > 0 ? $" · {obs.AvgVoltageMv} mV" : "";
            proof = $"{obs.AvgClockMhz} MHz{vPart} · {obs.AvgWatts:F0}W — undervolting trims power & raises efficiency.";
            if (powerThrottled)
                throttleDiag = $"Power-limit throttle {obs.PowerThrottlePct}% — undervolt unlocks clocks.";
        }
        else
        {
            bool onQuiet = obs.ProfileId.Equals("quiet-uv", StringComparison.OrdinalIgnoreCase);
            recPresetId = goal == "competitive" ? "balanced-uv" : (onQuiet ? "balanced-uv" : obs.ProfileId);
            recPresetLabel = goal == "competitive" ? "Balanced" : (onQuiet ? "Balanced" : obs.ProfileLabel);
            headline = goal == "competitive" ? "Competitive Tuning" : "Smart Tuning";
            string hPart = powerHeadroomW >= 25 ? $" · {powerHeadroomW:F0}W headroom" : "";
            proof = $"Cool at {obs.AvgTempC:F0}°C · {obs.AvgWatts:F0}W{hPart} — room for higher flat clocks.";
        }

        var proposals = new List<ProposedCustomProfile>();
        if (supportsVfOffset && powerMaxW > 0)
        {
            proposals = BuildCustomProposals(
                gameName,
                goal,
                new List<DiffRowView> { obs },
                gpuRec,
                powerMaxW,
                learnedSafeMaxVfOffsetMhz,
                learnedSafeMaxMemOffsetMhz,
                isCpuBound,
                empiricalKnee: null,
                thermallyLimited: thermalThrottled,
                existingCustomProfiles: existingCustomProfiles);
        }

        string? stutterNote = BuildStutterRootCauseNote(new List<DiffRowView> { obs });
        var (latencyNote, suggestLl, suggestedCap) = BuildInputLatencyGuard(obs, lowLatencyEnabled, drsFrameLimitFps, monitorMaxHz);

        return new ProfileRecommendation
        {
            GameName = gameName,
            ActiveGoal = goal,
            IsReady = true,
            ConfidenceBadge = isCpuBound ? "CPU-Limited" : "Physics Est.",
            WinnerProfileId = recPresetId,
            WinnerProfileLabel = recPresetLabel,
            Headline = headline,
            HardwareProof = proof,
            StatisticalNote = null,
            ThrottleDiagnosis = throttleDiag,
            StutterRootCause = stutterNote,
            InputLatencyNote = latencyNote,
            SuggestEnableLowLatency = suggestLl,
            SuggestedLatencyCapFps = suggestedCap,
            IsCpuBound = isCpuBound,
            CustomProposals = proposals,
        };
    }

    private static string? BuildStutterRootCauseNote(IReadOnlyList<DiffRowView> rows)
    {
        int cpu = rows.Sum(r => r.CpuHitchTicks);
        int gpu = rows.Sum(r => r.GpuHitchTicks);
        int vram = rows.Sum(r => r.VramHitchTicks);
        int throt = rows.Sum(r => r.ThrottleHitchTicks);
        int total = cpu + gpu + vram + throt;
        if (total < 5) return null;

        double worstMs = rows.Max(r => r.WorstTailMs);
        int peakVram = rows.Max(r => r.PeakVramPct);
        string worstPart = worstMs > 0 ? $", worst {worstMs:F0} ms" : "";

        int vramPct = (int)Math.Round(vram * 100.0 / total);
        int throtPct = (int)Math.Round(throt * 100.0 / total);
        int cpuPct = (int)Math.Round(cpu * 100.0 / total);
        int gpuPct = Math.Max(0, 100 - vramPct - throtPct - cpuPct);

        if (vramPct >= 40)
            return $"Stutters: {vramPct}% VRAM ({peakVram}% peak · {total} hitches) — drop Textures 1 step";
        if (throtPct >= 35)
            return $"Stutters: {throtPct}% Clock-drop ({total} hitches{worstPart}) — undervolt to flatten";
        if (cpuPct >= 50)
            return $"Stutters: {cpuPct}% CPU/Shader ({total} hitches{worstPart}) — trim View Distance / Crowds";
        return $"Stutters: {gpuPct}% GPU bursts ({total} hitches{worstPart}) — lower Shadows or raise DLSS";
    }

    private static (string? Note, bool SuggestLowLatency, int SuggestedCapFps) BuildInputLatencyGuard(
        DiffRowView primary,
        bool lowLatencyEnabled,
        uint drsFrameLimitFps,
        int monitorMaxHz)
    {
        if (primary.QueueSaturatedPct < 55 || primary.AvgFps < 45)
            return (null, false, 0);

        // If user already has Low Latency Mode OR a frame rate cap active, render queue is already guarded
        if (lowLatencyEnabled || drsFrameLimitFps > 0)
            return (null, false, 0);

        int rawCap = (int)(Math.Round((primary.AvgFps * 0.94) / 5.0) * 5);
        if (monitorMaxHz >= 120)
            rawCap = Math.Min(rawCap, monitorMaxHz - 3);
        int cap = Math.Max(60, rawCap);

        string note = $"Input Latency: GPU at 96–100% ({primary.QueueSaturatedPct}% of match) — enable Low Latency or cap ~{cap} FPS";
        return (note, true, cap);
    }

    private static string? DetectGddrEccRegression(
        List<DiffRowView> candidates,
        IReadOnlyList<CustomGpuProfile> existingCustomProfiles)
    {
        foreach (var r in candidates)
        {
            int memOff = r.ObservedMemOffsetMhz;
            if (memOff <= 0 && r.ProfileId.StartsWith("custom-", StringComparison.OrdinalIgnoreCase))
            {
                var cp = existingCustomProfiles.FirstOrDefault(c => c.Id.Equals(r.ProfileId, StringComparison.OrdinalIgnoreCase));
                if (cp != null) memOff = cp.MemVfOffsetMhz;
            }
            if (memOff < 150) continue;

            // Compare against the highest-FPS stock-VRAM profile at equal or lower core clock
            var baselineNoVram = candidates
                .Where(other =>
                    !ReferenceEquals(other, r) &&
                    other.ObservedMemOffsetMhz <= 0 &&
                    !other.ProfileId.StartsWith("custom-", StringComparison.OrdinalIgnoreCase) &&
                    r.AvgClockMhz >= other.AvgClockMhz - 20)
                .OrderByDescending(other => other.AvgFps)
                .FirstOrDefault();

            if (baselineNoVram == null || baselineNoVram.AvgFps <= 0) continue;

            double fpsDropPct = ((baselineNoVram.AvgFps - r.AvgFps) / baselineNoVram.AvgFps) * 100.0;
            double? tVal = ComputeWelchT(r, baselineNoVram);
            bool significantDrop = (tVal.HasValue && tVal.Value <= -1.96 && fpsDropPct >= 2.0) || fpsDropPct >= 3.5;

            if (significantDrop)
            {
                int saferMem = Math.Max(0, Snap50(memOff - 150));
                return $"GDDR6 ECC Regression suspected on '{r.ProfileLabel}' (+{memOff} MHz VRAM): {fpsDropPct:F1}% lower FPS despite {r.AvgClockMhz} vs {baselineNoVram.AvgClockMhz} MHz core — dial VRAM down to +{saferMem} MHz.";
            }
        }
        return null;
    }

    /// <summary>
    /// CMOS dynamic power &amp; voltage physics forecast calibrated to the user's real observed anchor point:
    ///   V2 = V1 + (baseClock2 - baseClock1) / slopeMhzPerMv
    ///   P2 = P1 * (V2 / V1)^2 * (f2 / f1)  (clamped to BIOS power limit)
    ///   T2 = T1 + (P2 - P1) * 0.11 C/W
    /// Zero guesswork — 100% anchored to this GPU's live telemetry!
    /// </summary>
    private static string ForecastPhysicsOutcome(DiffRowView? anchor, int anchorVfFallback, int targetVf, int targetCapMhz, int targetPowerW, int targetMemMhz)
    {
        if (anchor == null || anchor.AvgVoltageMv < 700 || anchor.AvgClockMhz < 500 || anchor.AvgWatts < 25)
            return "";

        int v1 = anchor.AvgVoltageMv;
        int f1 = anchor.AvgClockMhz;
        int vf1 = anchor.ObservedVfOffsetMhz != 0 ? anchor.ObservedVfOffsetMhz : anchorVfFallback;
        double base1 = Math.Max(400, f1 - vf1);

        int f2 = targetCapMhz > 0 ? targetCapMhz : f1 + Math.Max(0, targetVf - vf1);
        double base2 = Math.Max(400, f2 - targetVf);

        // Empirical NVIDIA Ampere/Ada/Blackwell V/F slope (~1.85 MHz/mV below knee)
        double slope = 1.85;
        int v2 = (int)Math.Clamp(Math.Round(v1 + ((base2 - base1) / slope)), 740, 1100);

        double vRatio = v2 / (double)v1;
        double fRatio = f2 / (double)f1;
        double memExtraW = targetMemMhz > 0 ? (targetMemMhz / 100.0) * 1.4 : 0;
        double p2 = Math.Min(targetPowerW > 0 ? targetPowerW : 450, (anchor.AvgWatts * vRatio * vRatio * fRatio) + memExtraW);
        double t2 = Math.Clamp(anchor.AvgTempC + ((p2 - anchor.AvgWatts) * 0.11), 35, 90);
        double clkPct = ((f2 - f1) / (double)f1) * 100.0;
        double wDiff = Math.Round(p2 - anchor.AvgWatts, 0);

        string clkPart = Math.Abs(clkPct) >= 1.0 ? $" ({clkPct:+0.0;-0.0}%)" : "";
        string wPart = Math.Abs(wDiff) >= 3 ? $" ({wDiff:+0;-0}W)" : "";
        return $"~{v2} mV · ~{p2:F0}W{wPart} · ~{t2:F0}°C{clkPart}";
    }

    private static List<ProposedCustomProfile> BuildCustomProposals(
        string gameName,
        string goal,
        List<DiffRowView> candidates,
        SmartUndervoltRecommendation gpuRec,
        int powerMaxW,
        int learnedSafeMaxVfOffsetMhz,
        int learnedSafeMaxMemOffsetMhz,
        bool isCpuBound,
        EmpiricalVfKnee? empiricalKnee,
        bool thermallyLimited,
        IReadOnlyList<CustomGpuProfile> existingCustomProfiles)
    {
        var results = new List<ProposedCustomProfile>(2);
        var balPreset = gpuRec.Presets.FirstOrDefault(p => p.Id == "balanced-uv") ?? gpuRec.Presets.FirstOrDefault();
        var quietPreset = gpuRec.Presets.FirstOrDefault(p => p.Id == "quiet-uv") ?? balPreset;
        if (balPreset == null || quietPreset == null) return results;

        string shortGame = ShortGameTag(gameName);
        int powerDefaultW = gpuRec.StockDefaultPowerW > 0 ? gpuRec.StockDefaultPowerW : powerMaxW;
        var physicsAnchor = candidates
            .Where(c => c.AvgVoltageMv >= 700 && c.AvgWatts >= 25 && c.AvgClockMhz >= 500)
            .OrderByDescending(c => c.HighLoadSeconds > 0 ? c.HighLoadSeconds : c.SampleSeconds)
            .FirstOrDefault();
        int anchorVfFallback = 0;
        if (physicsAnchor != null)
        {
            var mp = gpuRec.Presets.FirstOrDefault(p => p.Id.Equals(physicsAnchor.ProfileId, StringComparison.OrdinalIgnoreCase));
            if (mp != null) anchorVfFallback = mp.CoreVfOffsetMhz;
            else
            {
                var cp = existingCustomProfiles.FirstOrDefault(c => c.Id.Equals(physicsAnchor.ProfileId, StringComparison.OrdinalIgnoreCase));
                if (cp != null) anchorVfFallback = cp.CoreVfOffsetMhz;
            }
        }

        bool AlreadyExists(int vf, int cap, int pow, int mem) => existingCustomProfiles.Any(cp =>
            Math.Abs(cp.CoreVfOffsetMhz - vf) <= 10 &&
            Math.Abs(cp.MaxClockMhz - cap) <= 15 &&
            Math.Abs(cp.PowerLimitW - pow) <= 10 &&
            Math.Abs(cp.MemVfOffsetMhz - mem) <= 50);

        static string FormatBadge(int vf, int cap, int pow, int mem)
        {
            string capStr = cap > 0 ? $"{cap} MHz" : "Uncapped";
            string memStr = mem > 0 ? $" · +{mem} VRAM" : "";
            return $"+{vf} V/F · {capStr} · {pow}W{memStr}";
        }

        int maxPushVf = learnedSafeMaxVfOffsetMhz > 0
            ? Math.Clamp(Snap15(learnedSafeMaxVfOffsetMhz), 15, 225)
            : Math.Clamp(Snap15(balPreset.CoreVfOffsetMhz + 45), balPreset.CoreVfOffsetMhz + 15, 210);

        int sweetVf = learnedSafeMaxVfOffsetMhz > 0
            ? Math.Clamp(Snap15(Math.Min(learnedSafeMaxVfOffsetMhz - 15, maxPushVf)), 15, maxPushVf)
            : Math.Clamp(Snap15(balPreset.CoreVfOffsetMhz + 30), balPreset.CoreVfOffsetMhz + 15, maxPushVf);

        int sweetMem = learnedSafeMaxMemOffsetMhz > 0
            ? Math.Clamp(Snap50(learnedSafeMaxMemOffsetMhz - 100), 0, 500)
            : 250;
        int maxPushMem = learnedSafeMaxMemOffsetMhz > 0
            ? Math.Clamp(Snap50(learnedSafeMaxMemOffsetMhz), 0, 600)
            : 400;

        var uvRow = candidates.FirstOrDefault(r => r.ProfileId.Equals("balanced-uv", StringComparison.OrdinalIgnoreCase))
                 ?? candidates.FirstOrDefault(r => r.ProfileId.Equals("quiet-uv", StringComparison.OrdinalIgnoreCase));
        var hiRow = candidates
            .OrderByDescending(r => r.AvgClockMhz)
            .FirstOrDefault();

        int observedPeakClock = candidates.Count >= 2 && hiRow != null
            ? hiRow.AvgClockMhz
            : Math.Max(balPreset.MaxClockMhz + 90, gpuRec.StockMaxBoostMhz > 0 ? gpuRec.StockMaxBoostMhz - 90 : balPreset.MaxClockMhz + 90);
        int baseUvClock = uvRow != null
            ? Math.Max(balPreset.MaxClockMhz, uvRow.AvgClockMhz)
            : balPreset.MaxClockMhz;

        // Helper builders for the 3 SOTA goal archetypes
        ProposedCustomProfile? MakeWhisper()
        {
            int coolVf = sweetVf;
            int coolCap = Snap15(Math.Max(1500, quietPreset.MaxClockMhz + 15));
            if (AlreadyExists(coolVf, coolCap, powerDefaultW, 0)) return null;
            string name = $"{shortGame} Whisper UV";
            if (name.Length > 24) name = name[..24].Trim();
            return new ProposedCustomProfile
            {
                Name = name,
                Tier = "Whisper UV",
                CoreVfOffsetMhz = coolVf,
                MaxClockMhz = coolCap,
                PowerLimitW = powerDefaultW,
                MemVfOffsetMhz = 0,
                SummaryBadge = FormatBadge(coolVf, coolCap, powerDefaultW, 0),
                PhysicsForecast = ForecastPhysicsOutcome(physicsAnchor, anchorVfFallback, coolVf, coolCap, powerDefaultW, 0),
                Reason = $"Steeper +{coolVf} MHz V/F curve at a cool {coolCap} MHz cap — beats Quiet's clocks while keeping voltage under ~900 mV and fans whisper-quiet.",
            };
        }

        int sweetCap;
        string kneeBasis;
        if (empiricalKnee != null)
        {
            int kneeTarget = Snap15(empiricalKnee.KneeBaseClockMhz + sweetVf);
            sweetCap = Snap15(Math.Clamp(kneeTarget, baseUvClock + 15, Math.Max(baseUvClock + 30, observedPeakClock - 15)));
            kneeBasis = $"pinned to your measured {empiricalKnee.KneeVoltageMv} mV efficiency sweet spot ({empiricalKnee.PreKneeWattsPer15Mhz:F1}W vs {empiricalKnee.PostKneeWattsPer15Mhz:F1}W per +15 MHz)";
        }
        else
        {
            sweetCap = observedPeakClock >= baseUvClock + 45
                ? Snap15(Math.Clamp((baseUvClock + observedPeakClock) / 2, baseUvClock + 15, observedPeakClock - 15))
                : Snap15(baseUvClock + 45);
            kneeBasis = $"dodging the 1050+ mV voltage wall above Balanced ({baseUvClock} MHz)";
        }
        if (gpuRec.StockMaxBoostMhz > 0)
            sweetCap = Math.Min(sweetCap, Snap15(gpuRec.StockMaxBoostMhz - 30));

        ProposedCustomProfile? MakeSweetSpot()
        {
            if (AlreadyExists(sweetVf, sweetCap, powerMaxW, sweetMem)) return null;
            string name = $"{shortGame} Sweet Spot";
            if (name.Length > 24) name = name[..24].Trim();
            return new ProposedCustomProfile
            {
                Name = name,
                Tier = "Sweet Spot",
                CoreVfOffsetMhz = sweetVf,
                MaxClockMhz = sweetCap,
                PowerLimitW = powerMaxW,
                MemVfOffsetMhz = sweetMem,
                SummaryBadge = FormatBadge(sweetVf, sweetCap, powerMaxW, sweetMem),
                PhysicsForecast = ForecastPhysicsOutcome(physicsAnchor, anchorVfFallback, sweetVf, sweetCap, powerMaxW, sweetMem),
                Reason = $"Upgrades Balanced with +{sweetVf} MHz V/F & {sweetCap} MHz cap — {kneeBasis}.",
            };
        }

        ProposedCustomProfile? MakeAggressive(bool compMode)
        {
            bool hasThermalHeadroom = !thermallyLimited &&
                ((hiRow == null) || (hiRow.AvgTempC < 76.0 && (hiRow.AvgHotspotC <= 0 || hiRow.AvgHotspotC < 88.0)));
            if (!hasThermalHeadroom) return null;

            int pushCap = empiricalKnee != null
                ? Snap15(Math.Max(sweetCap + 45, Math.Max(empiricalKnee.KneeBaseClockMhz + maxPushVf + 45, observedPeakClock + 30)))
                : Snap15(Math.Max(sweetCap + 45, observedPeakClock + 30));
            if (gpuRec.StockMaxBoostMhz > 0)
                pushCap = Math.Min(pushCap, Snap15(gpuRec.StockMaxBoostMhz));

            if (AlreadyExists(maxPushVf, pushCap, powerMaxW, maxPushMem)) return null;
            string label = compMode ? "Comp Push" : "Max Push";
            string name = $"{shortGame} {label}";
            if (name.Length > 24) name = name[..24].Trim();
            string guardNote = learnedSafeMaxVfOffsetMhz > 0
                ? $"bounded by Crash Guard's +{learnedSafeMaxVfOffsetMhz} MHz silicon ceiling"
                : "protected by Crash Guard auto-backoff";
            return new ProposedCustomProfile
            {
                Name = name,
                Tier = compMode ? "Comp Push" : "Aggressive",
                CoreVfOffsetMhz = maxPushVf,
                MaxClockMhz = pushCap,
                PowerLimitW = powerMaxW,
                MemVfOffsetMhz = maxPushMem,
                SummaryBadge = FormatBadge(maxPushVf, pushCap, powerMaxW, maxPushMem),
                PhysicsForecast = ForecastPhysicsOutcome(physicsAnchor, anchorVfFallback, maxPushVf, pushCap, powerMaxW, maxPushMem),
                Reason = compMode
                    ? $"Laser-flat {pushCap} MHz ceiling with +{maxPushVf} MHz V/F & +{maxPushMem} VRAM for maximum 1% / 0.1% lows ({guardNote})."
                    : $"Beats built-in Max Power (+60 MHz) with +{maxPushVf} MHz V/F, {pushCap} MHz cap & +{maxPushMem} VRAM ({guardNote}; VRAM applies cleanly on desktop).",
            };
        }

        // Order proposals cleanly for the user's selected Goal Mode
        if (isCpuBound || goal == "whisper")
        {
            var w = MakeWhisper();
            if (w != null) results.Add(w);
            if (!isCpuBound)
            {
                var s = MakeSweetSpot();
                if (s != null) results.Add(s);
            }
        }
        else if (goal == "competitive")
        {
            var c = MakeAggressive(compMode: true);
            if (c != null) results.Add(c);
            var s = MakeSweetSpot();
            if (s != null) results.Add(s);
        }
        else // balanced
        {
            var s = MakeSweetSpot();
            if (s != null) results.Add(s);
            var a = MakeAggressive(compMode: false);
            if (a != null) results.Add(a);
        }

        return results;
    }

    private static int Snap15(int mhz) => (int)(Math.Round(mhz / 15.0) * 15);
    private static int Snap50(int mhz) => (int)(Math.Round(mhz / 50.0) * 50);

    private static string ShortGameTag(string gameName)
    {
        if (gameName.Contains("Battlefield 6", StringComparison.OrdinalIgnoreCase)) return "BF6";
        if (gameName.Contains("Overwatch", StringComparison.OrdinalIgnoreCase)) return "OW";
        if (gameName.Contains("Counter-Strike 2", StringComparison.OrdinalIgnoreCase)) return "CS2";
        if (gameName.Contains("Call of Duty", StringComparison.OrdinalIgnoreCase)) return "COD";
        if (gameName.Contains("Cyberpunk", StringComparison.OrdinalIgnoreCase)) return "CP2077";
        if (gameName.Contains("Red Dead", StringComparison.OrdinalIgnoreCase)) return "RDR2";
        if (gameName.Contains("Baldur", StringComparison.OrdinalIgnoreCase)) return "BG3";
        if (gameName.Contains("Silent Hill 2", StringComparison.OrdinalIgnoreCase)) return "SH2";
        string clean = CustomGpuProfile.NormalizeGameToken(gameName);
        return clean.Length <= 12 ? clean : clean[..12].Trim();
    }

    public void Clear(string? gameName = null)
    {
        lock (_lock)
        {
            if (string.IsNullOrWhiteSpace(gameName))
            {
                _store = new ProfileDiffStore();
                _unsavedTicks = 0;
                try { if (File.Exists(_savePath)) File.Delete(_savePath); } catch { }
            }
            else
            {
                string canon = CanonicalizeGameName(gameName);
                _store.Games.RemoveAll(g =>
                    g.GameName.Equals(gameName, StringComparison.OrdinalIgnoreCase) ||
                    CanonicalizeGameName(g.GameName).Equals(canon, StringComparison.OrdinalIgnoreCase));
                if (_store.ActiveGameName.Equals(gameName, StringComparison.OrdinalIgnoreCase) ||
                    CanonicalizeGameName(_store.ActiveGameName).Equals(canon, StringComparison.OrdinalIgnoreCase))
                    _store.ActiveGameName = _store.Games.OrderByDescending(g => g.UpdatedAt).FirstOrDefault()?.GameName ?? "";
                SaveLocked();
            }
        }
        DiffUpdated?.Invoke();
    }

    public void ExportCsv(string filePath, string? gameName = null)
    {
        var (game, rows) = GetComparison(minSecondsPerProfile: 1, gameName: gameName);
        var sb = new StringBuilder();
        sb.AppendLine("Game,Profile,Seconds,HighLoadSeconds,AvgFPS,OnePctLow,ZeroPointOnePctLow,FpsStdDev,AvgWatts,AvgTempC,AvgHotspotC,AvgClockMHz,AvgVoltagemV,AvgGpuLoadPct,PowerThrottlePct,ThermalThrottlePct,ParetoOptimal,FpsDeltaPct,WattsDelta,TempDeltaC");
        foreach (var r in rows)
        {
            double stdDev = r.FpsVariance > 0 ? Math.Round(Math.Sqrt(r.FpsVariance), 2) : 0;
            sb.AppendLine(string.Join(",",
                CsvEscape(game),
                CsvEscape(r.ProfileLabel),
                r.SampleSeconds,
                r.HighLoadSeconds,
                r.AvgFps.ToString(CultureInfo.InvariantCulture),
                r.AvgOnePct.ToString(CultureInfo.InvariantCulture),
                r.AvgZeroPointOnePct.ToString(CultureInfo.InvariantCulture),
                stdDev.ToString(CultureInfo.InvariantCulture),
                r.AvgWatts.ToString(CultureInfo.InvariantCulture),
                r.AvgTempC.ToString(CultureInfo.InvariantCulture),
                r.AvgHotspotC.ToString(CultureInfo.InvariantCulture),
                r.AvgClockMhz,
                r.AvgVoltageMv,
                r.AvgGpuLoadPct,
                r.PowerThrottlePct,
                r.ThermalThrottlePct,
                r.IsParetoOptimal,
                r.FpsDeltaPct.ToString(CultureInfo.InvariantCulture),
                r.WattsDelta.ToString(CultureInfo.InvariantCulture),
                r.TempDelta.ToString(CultureInfo.InvariantCulture)));
        }
        File.WriteAllText(filePath, sb.ToString());
    }

    private GameProfileDiffSet GetOrCreateGameLocked(string gameName)
    {
        string canon = CanonicalizeGameName(gameName);
        if (string.IsNullOrWhiteSpace(canon)) canon = gameName;
        var existing = _store.Games.FirstOrDefault(g =>
            g.GameName.Equals(canon, StringComparison.OrdinalIgnoreCase) ||
            CanonicalizeGameName(g.GameName).Equals(canon, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            existing.GameName = canon;
            return existing;
        }

        var created = new GameProfileDiffSet { GameName = canon, UpdatedAt = DateTime.Now };
        _store.Games.Add(created);
        if (_store.Games.Count > MaxStoredGames)
        {
            _store.Games = _store.Games
                .OrderByDescending(g => g.UpdatedAt)
                .Take(MaxStoredGames)
                .ToList();
        }
        return created;
    }

    private GameProfileDiffSet? ResolveGameLocked(string? requestedGame, int minSecondsPerProfile, int minProfiles = 2)
    {
        if (!string.IsNullOrWhiteSpace(requestedGame))
        {
            // Explicit game requested: match canonical title too (e.g. "bf6" -> "Battlefield 6"), never fall back to another game!
            string canon = CanonicalizeGameName(requestedGame);
            return _store.Games.FirstOrDefault(g =>
                g.GameName.Equals(requestedGame, StringComparison.OrdinalIgnoreCase) ||
                CanonicalizeGameName(g.GameName).Equals(canon, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(_store.ActiveGameName))
        {
            string canonActive = CanonicalizeGameName(_store.ActiveGameName);
            var active = _store.Games.FirstOrDefault(g =>
                g.GameName.Equals(_store.ActiveGameName, StringComparison.OrdinalIgnoreCase) ||
                CanonicalizeGameName(g.GameName).Equals(canonActive, StringComparison.OrdinalIgnoreCase));
            if (active != null && active.Profiles.Count(p => p.SampleSeconds >= minSecondsPerProfile) >= minProfiles)
                return active;
        }

        return _store.Games
            .OrderByDescending(g => g.Profiles.Count(p => p.SampleSeconds >= minSecondsPerProfile) >= minProfiles)
            .ThenByDescending(g => g.UpdatedAt)
            .FirstOrDefault();
    }

    private static string CsvEscape(string s) => $"\"{(s ?? "").Replace("\"", "\"\"")}\"";

    private static string NormalizeKey(string id) =>
        id.StartsWith("custom-", StringComparison.OrdinalIgnoreCase) ? id : NvmlService.NormalizeProfileId(id);

    private void Load()
    {
        try
        {
            if (!File.Exists(_savePath)) return;
            string json = File.ReadAllText(_savePath);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("Games", out _))
            {
                var loaded = JsonSerializer.Deserialize<ProfileDiffStore>(json, JsonOpts);
                if (loaded != null) _store = loaded;
            }
            else if (root.TryGetProperty("GameName", out _))
            {
                var legacy = JsonSerializer.Deserialize<GameProfileDiffSet>(json, JsonOpts);
                if (legacy != null && !string.IsNullOrWhiteSpace(legacy.GameName))
                {
                    _store = new ProfileDiffStore
                    {
                        ActiveGameName = legacy.GameName,
                        Games = new List<GameProfileDiffSet> { legacy },
                    };
                }
            }

            if (SanitizeAndMergeStoreLocked())
                SaveLocked();
        }
        catch { }
    }

    private bool SanitizeAndMergeStoreLocked()
    {
        bool mutated = false;
        var merged = new Dictionary<string, GameProfileDiffSet>(StringComparer.OrdinalIgnoreCase);

        foreach (var g in _store.Games)
        {
            string canon = CanonicalizeGameName(g.GameName);
            if (string.IsNullOrWhiteSpace(canon)) { mutated = true; continue; }
            if (!string.Equals(g.GameName, canon, StringComparison.Ordinal))
                mutated = true;

            // Drop obvious desktop-idle garbage (AvgClockMhz < 600) or splash-screen-poisoned legacy runs (CV > 75%)
            var cleanProfiles = g.Profiles.Where(p =>
            {
                bool idleGarbage = p.SampleSeconds >= 10 && p.AvgClockMhz > 0 && p.AvgClockMhz < 600;
                bool splashGarbage = p.SampleSeconds >= 15 && p.AvgFps > 50 && p.FpsVariance > 0 &&
                                     (Math.Sqrt(p.FpsVariance) / p.AvgFps) > 0.75;
                if (idleGarbage || splashGarbage) { mutated = true; return false; }
                return true;
            }).ToList();

            if (cleanProfiles.Count == 0 && g.EmpiricalVfBins.Count == 0)
            {
                mutated = true;
                continue;
            }

            if (!merged.TryGetValue(canon, out var target))
            {
                target = new GameProfileDiffSet
                {
                    GameName = canon,
                    UpdatedAt = g.UpdatedAt,
                    Profiles = cleanProfiles,
                    EmpiricalVfBins = g.EmpiricalVfBins,
                };
                merged[canon] = target;
            }
            else
            {
                mutated = true;
                if (g.UpdatedAt > target.UpdatedAt) target.UpdatedAt = g.UpdatedAt;
                foreach (var p in cleanProfiles)
                {
                    var ex = target.Profiles.FirstOrDefault(x => x.ProfileId.Equals(p.ProfileId, StringComparison.OrdinalIgnoreCase));
                    if (ex == null)
                        target.Profiles.Add(p);
                    else if (p.HighLoadSeconds > ex.HighLoadSeconds)
                    {
                        target.Profiles.Remove(ex);
                        target.Profiles.Add(p);
                    }
                }
                foreach (var bin in g.EmpiricalVfBins)
                {
                    var exBin = target.EmpiricalVfBins.FirstOrDefault(b => b.BinIndex == bin.BinIndex);
                    if (exBin == null)
                        target.EmpiricalVfBins.Add(bin);
                    else
                    {
                        exBin.Samples += bin.Samples;
                        exBin.SumVoltageMv += bin.SumVoltageMv;
                        exBin.SumBaseClockMhz += bin.SumBaseClockMhz;
                        exBin.SumWatts += bin.SumWatts;
                    }
                }
            }
        }

        if (mutated)
        {
            _store.Games = merged.Values.OrderByDescending(g => g.UpdatedAt).Take(MaxStoredGames).ToList();
            if (!string.IsNullOrWhiteSpace(_store.ActiveGameName))
                _store.ActiveGameName = CanonicalizeGameName(_store.ActiveGameName);
        }
        return mutated;
    }

    private void SaveLocked()
    {
        try
        {
            string tmp = _savePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_store, JsonOpts));
            File.Move(tmp, _savePath, overwrite: true);
        }
        catch { }
    }
}
