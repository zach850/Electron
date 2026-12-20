using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using ElectronLinux.Models;

namespace ElectronLinux.Services;

/// <summary>
/// SOTA Linux In-Game A/B Profile Diff Tracker &amp; Hardware-Grounded Smart Profile Advisor.
/// - Zero extra timers or sysfs/NVML calls: O(1) online updates piggybacking on existing PollTick.
/// - Active-gameplay gating (filters menus/idle &lt; 35% GPU load) + High-Load (&gt;= 70% GPU) buckets.
/// - SOTA #1: 24-bin empirical V/F (or Power-vs-Clock when sysfs mV is absent) + Satopaa Kneedle Pareto-knee solver.
/// - SOTA #2: Welford online variance + Welch's t-test (over Gamescope FPS when active, or sustained Clock/Watts).
/// - SOTA #3: Closed-loop 2D Pareto frontier convergence + vendor-aware NVIDIA (+MHz) / AMD (-mV) Sweet Spot, Max Push &amp; Ultra Cool proposals.
/// </summary>
public sealed class LinuxProfileDiffService
{
    private const int MaxStoredGames = 12;
    private const int HighLoadThresholdPct = 70;
    private const int ActiveGameplayMinLoadPct = 35;
    private const int MinSecondsForRecommendation = 45;

    private const int VfBinMinMv = 700;
    private const int VfBinStepMv = 20;
    private const int VfBinCount = 24;

    public sealed class VfCurveBin
    {
        public int BinIndex { get; set; }
        public int Samples { get; set; }
        public double SumVoltageMv { get; set; }
        public double SumBaseClockMhz { get; set; }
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
        public bool VoltageBacked { get; init; }
    }

    public sealed class ProfileDiffEntry
    {
        public string ProfileId { get; set; } = "";
        public string ProfileLabel { get; set; } = "";
        public int SampleSeconds { get; set; }
        public double SumFps { get; set; }
        public int FpsCount { get; set; }
        public double SumWatts { get; set; }
        public double SumTempC { get; set; }
        public double SumHotspotC { get; set; }
        public int HotspotCount { get; set; }
        public double SumClockMhz { get; set; }
        public double SumVoltageMv { get; set; }
        public int VoltageCount { get; set; }
        public double SumGpuLoadPct { get; set; }
        public int GpuLoadCount { get; set; }

        // Welford O(1) online variance for FPS (or Clock when FPS is unavailable)
        public int WelfordFpsCount { get; set; }
        public double WelfordFpsMean { get; set; }
        public double WelfordFpsM2 { get; set; }
        public int WelfordClockCount { get; set; }
        public double WelfordClockMean { get; set; }
        public double WelfordClockM2 { get; set; }

        // SOTA #4: Stutter / VRAM / Render-Queue Saturation telemetry
        public int PeakVramPct { get; set; }
        public int VramPressureTicks { get; set; }
        public int ClockDropTicks { get; set; }
        public int QueueSaturatedSeconds { get; set; }

        // High-load (>= 70% GPU load) buckets
        public int HighLoadSeconds { get; set; }
        public double HighSumFps { get; set; }
        public int HighFpsCount { get; set; }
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

        public DateTime LastUpdatedUtc { get; set; } = DateTime.UtcNow;

        public double AvgFps => FpsCount > 0 ? Math.Round(SumFps / FpsCount, 1) : 0;
        public double AvgWatts => SampleSeconds > 0 ? Math.Round(SumWatts / SampleSeconds, 1) : 0;
        public double AvgTempC => SampleSeconds > 0 ? Math.Round(SumTempC / SampleSeconds, 1) : 0;
        public double AvgHotspotC => HotspotCount > 0 ? Math.Round(SumHotspotC / HotspotCount, 1) : 0;
        public int AvgClockMhz => SampleSeconds > 0 ? (int)Math.Round(SumClockMhz / SampleSeconds) : 0;
        public int AvgVoltageMv => VoltageCount > 0 ? (int)Math.Round(SumVoltageMv / VoltageCount) : 0;
        public int AvgGpuLoadPct => GpuLoadCount > 0 ? (int)Math.Round(SumGpuLoadPct / GpuLoadCount) : 0;
        public int QueueSaturatedPct => SampleSeconds > 0 ? (int)Math.Round(QueueSaturatedSeconds * 100.0 / SampleSeconds) : 0;

        public double FpsVariance => WelfordFpsCount > 1 ? WelfordFpsM2 / (WelfordFpsCount - 1) : 0;
        public double HighFpsVariance => HighWelfordFpsCount > 1 ? HighWelfordFpsM2 / (HighWelfordFpsCount - 1) : FpsVariance;
        public double ClockVariance => WelfordClockCount > 1 ? WelfordClockM2 / (WelfordClockCount - 1) : 0;

        public double HighAvgFps => HighFpsCount > 0 ? Math.Round(HighSumFps / HighFpsCount, 1) : AvgFps;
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
        public double FpsVariance { get; init; }
        public int FpsVarianceSamples { get; init; }
        public double ClockVariance { get; init; }
        public int ClockVarianceSamples { get; init; }
        public double AvgWatts { get; init; }
        public double AvgTempC { get; init; }
        public double AvgHotspotC { get; init; }
        public int AvgClockMhz { get; init; }
        public int AvgVoltageMv { get; init; }
        public int AvgGpuLoadPct { get; init; }
        public int PeakVramPct { get; init; }
        public int VramPressureTicks { get; init; }
        public int ClockDropTicks { get; init; }
        public int QueueSaturatedPct { get; init; }
        public bool IsParetoOptimal { get; init; }
        public bool IsBaseline { get; init; }
        public double ClockDeltaPct { get; init; }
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
        public string PhysicsForecast { get; init; } = "";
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
        public string? StutterRootCause { get; init; }
        public string? InputLatencyNote { get; init; }
        public EmpiricalVfKnee? MeasuredKnee { get; init; }
        public bool IsCpuBound { get; init; }
        public bool ParetoOptimalAchieved { get; init; }
        public List<ProposedCustomProfile> CustomProposals { get; init; } = new();
    }

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private static readonly string[] PreferredOrder = { "stock", "quiet-uv", "balanced-uv", "max-power" };

    private readonly string _savePath;
    private readonly object _lock = new();
    private ProfileDiffStore _store = new();
    private DateTime _settleUntilUtc = DateTime.MinValue;
    private string _lastProfileId = "";
    private int _unsavedTicks;

    public event Action? DiffUpdated;

    public LinuxProfileDiffService(string configDir)
    {
        Directory.CreateDirectory(configDir);
        _savePath = Path.Combine(configDir, "profile-diffs.json");
        Load();
    }

    public void NotifyProfileSwitched(string profileId)
    {
        lock (_lock)
        {
            string norm = NormalizeKey(profileId);
            if (!string.Equals(_lastProfileId, norm, StringComparison.OrdinalIgnoreCase))
            {
                _lastProfileId = norm;
                _settleUntilUtc = DateTime.UtcNow.AddSeconds(2.0);
            }
        }
    }

    public void RecordSample(
        string gameName,
        string profileId,
        string profileLabel,
        LinuxTelemetrySnapshot snap,
        double liveFps = 0,
        bool bypassSettle = false)
    {
        if (string.IsNullOrWhiteSpace(gameName)) return;

        // Filter out menus/lobbies/desktop idle (< 35% GPU load)
        if (!bypassSettle && snap.GpuLoadPercent < ActiveGameplayMinLoadPct)
            return;

        bool changed = false;
        lock (_lock)
        {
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

            var gameSet = GetOrCreateGameLocked(gameName);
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

            entry.SampleSeconds++;
            if (liveFps >= 10)
            {
                entry.SumFps += liveFps;
                entry.FpsCount++;
                entry.WelfordFpsCount++;
                double d1 = liveFps - entry.WelfordFpsMean;
                entry.WelfordFpsMean += d1 / entry.WelfordFpsCount;
                double d2 = liveFps - entry.WelfordFpsMean;
                entry.WelfordFpsM2 += d1 * d2;
            }

            entry.SumWatts += snap.PowerDrawW;
            entry.SumTempC += snap.TempC;
            if (snap.HotspotTempC > 0)
            {
                entry.SumHotspotC += snap.HotspotTempC;
                entry.HotspotCount++;
            }
            entry.SumClockMhz += snap.CoreClockMhz;
            if (snap.CoreClockMhz > 0)
            {
                entry.WelfordClockCount++;
                double c1 = snap.CoreClockMhz - entry.WelfordClockMean;
                entry.WelfordClockMean += c1 / entry.WelfordClockCount;
                double c2 = snap.CoreClockMhz - entry.WelfordClockMean;
                entry.WelfordClockM2 += c1 * c2;
            }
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

            // SOTA #4: VRAM pressure, sudden clock-drop hitches & render-queue saturation
            int vramPct = snap.VramTotalMb > 0 ? (int)Math.Round(snap.VramUsedMb * 100.0 / snap.VramTotalMb) : 0;
            if (vramPct > entry.PeakVramPct) entry.PeakVramPct = vramPct;
            if (vramPct >= 90) entry.VramPressureTicks++;
            if (snap.GpuLoadPercent >= 96) entry.QueueSaturatedSeconds++;
            if (entry.SampleSeconds >= 10 && entry.AvgClockMhz > 500 &&
                snap.CoreClockMhz > 0 && snap.CoreClockMhz <= entry.AvgClockMhz - 150 &&
                snap.GpuLoadPercent >= 80)
                entry.ClockDropTicks++;

            bool isHighLoad = snap.GpuLoadPercent >= HighLoadThresholdPct;
            if (isHighLoad)
            {
                entry.HighLoadSeconds++;
                if (liveFps >= 10)
                {
                    entry.HighSumFps += liveFps;
                    entry.HighFpsCount++;
                    entry.HighWelfordFpsCount++;
                    double hd1 = liveFps - entry.HighWelfordFpsMean;
                    entry.HighWelfordFpsMean += hd1 / entry.HighWelfordFpsCount;
                    double hd2 = liveFps - entry.HighWelfordFpsMean;
                    entry.HighWelfordFpsM2 += hd1 * hd2;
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

                // SOTA #1: 24-bin empirical V/F curve (or Watt-binned P/F curve when sysfs mV isn't exposed)
                if (snap.CoreClockMhz >= 500 && snap.PowerDrawW > 10)
                {
                    int binIdx;
                    if (snap.VoltageMv >= VfBinMinMv)
                    {
                        binIdx = Math.Clamp((int)((snap.VoltageMv - VfBinMinMv) / VfBinStepMv), 0, VfBinCount - 1);
                    }
                    else
                    {
                        int maxW = Math.Max(40, snap.PowerMaxW > 0 ? snap.PowerMaxW : 300);
                        binIdx = Math.Clamp((int)((snap.PowerDrawW / maxW) * (VfBinCount - 1)), 0, VfBinCount - 1);
                    }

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
                    double baseClock = snap.GpuVendor.Equals("NVIDIA", StringComparison.OrdinalIgnoreCase) && snap.SupportsVfOffset
                        ? Math.Max(400, snap.CoreClockMhz - snap.CoreVfOffsetMhz)
                        : snap.CoreClockMhz;
                    bin.Samples++;
                    if (snap.VoltageMv >= VfBinMinMv) bin.SumVoltageMv += snap.VoltageMv;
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
            int baseClock = useHighLoad && baseline.HighLoadSeconds >= 20 ? baseline.HighAvgClockMhz : baseline.AvgClockMhz;
            double baseWatts = useHighLoad && baseline.HighLoadSeconds >= 20 ? baseline.HighAvgWatts : baseline.AvgWatts;
            double baseTemp = useHighLoad && baseline.HighLoadSeconds >= 20 ? baseline.HighAvgTempC : baseline.AvgTempC;

            var raw = new List<DiffRowView>(qualified.Count);
            foreach (var p in qualified)
            {
                bool rowHigh = useHighLoad && p.HighLoadSeconds >= 20;
                double fps = rowHigh ? p.HighAvgFps : p.AvgFps;
                double watts = rowHigh ? p.HighAvgWatts : p.AvgWatts;
                double temp = rowHigh ? p.HighAvgTempC : p.AvgTempC;
                double hotspot = rowHigh ? p.HighAvgHotspotC : p.AvgHotspotC;
                int clock = rowHigh ? p.HighAvgClockMhz : p.AvgClockMhz;
                int volt = rowHigh ? p.HighAvgVoltageMv : p.AvgVoltageMv;
                double fpsVar = rowHigh && p.HighWelfordFpsCount > 1 ? p.HighFpsVariance : p.FpsVariance;
                int fpsVarN = rowHigh && p.HighWelfordFpsCount > 1 ? p.HighWelfordFpsCount : p.WelfordFpsCount;

                bool isBase = ReferenceEquals(p, baseline);
                double fpsPct = !isBase && baseFps > 0.1 && fps > 0.1
                    ? Math.Round(((fps - baseFps) / baseFps) * 100.0, 1)
                    : 0;
                double clkPct = !isBase && baseClock > 0
                    ? Math.Round(((clock - baseClock) / (double)baseClock) * 100.0, 1)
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
                    var parts = new List<string>(3);
                    if (baseFps > 0.1 && fps > 0.1)
                        parts.Add($"{fpsPct:+0.0;-0.0;0.0}% FPS");
                    else
                        parts.Add($"{clkPct:+0.0;-0.0;0.0}% MHz");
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
                    FpsVariance = fpsVar,
                    FpsVarianceSamples = fpsVarN,
                    ClockVariance = p.ClockVariance,
                    ClockVarianceSamples = p.WelfordClockCount,
                    AvgWatts = watts,
                    AvgTempC = temp,
                    AvgHotspotC = hotspot,
                    AvgClockMhz = clock,
                    AvgVoltageMv = volt,
                    AvgGpuLoadPct = p.AvgGpuLoadPct,
                    PeakVramPct = p.PeakVramPct,
                    VramPressureTicks = p.VramPressureTicks,
                    ClockDropTicks = p.ClockDropTicks,
                    QueueSaturatedPct = p.QueueSaturatedPct,
                    IsBaseline = isBase,
                    ClockDeltaPct = clkPct,
                    FpsDeltaPct = fpsPct,
                    WattsDelta = wDelta,
                    TempDelta = tDelta,
                    DeltaSummary = summary,
                });
            }

            // 2D Pareto Frontier (Sustained Clock vs -Watts)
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
                    FpsVariance = r.FpsVariance,
                    FpsVarianceSamples = r.FpsVarianceSamples,
                    ClockVariance = r.ClockVariance,
                    ClockVarianceSamples = r.ClockVarianceSamples,
                    AvgWatts = r.AvgWatts,
                    AvgTempC = r.AvgTempC,
                    AvgHotspotC = r.AvgHotspotC,
                    AvgClockMhz = r.AvgClockMhz,
                    AvgVoltageMv = r.AvgVoltageMv,
                    AvgGpuLoadPct = r.AvgGpuLoadPct,
                    PeakVramPct = r.PeakVramPct,
                    VramPressureTicks = r.VramPressureTicks,
                    ClockDropTicks = r.ClockDropTicks,
                    QueueSaturatedPct = r.QueueSaturatedPct,
                    IsParetoOptimal = !dominated,
                    IsBaseline = r.IsBaseline,
                    ClockDeltaPct = r.ClockDeltaPct,
                    FpsDeltaPct = r.FpsDeltaPct,
                    WattsDelta = r.WattsDelta,
                    TempDelta = r.TempDelta,
                    DeltaSummary = r.DeltaSummary,
                });
            }

            return (gameSet.GameName, finalRows);
        }
    }

    public EmpiricalVfKnee? FindEmpiricalVfKnee(string? gameName = null)
    {
        lock (_lock)
        {
            var gameSet = ResolveGameLocked(gameName, minSecondsPerProfile: 1);
            if (gameSet == null) return null;

            var bins = gameSet.EmpiricalVfBins
                .Where(b => b.Samples >= 3 && b.AvgWatts > 10 && b.AvgBaseClockMhz >= 500)
                .OrderBy(b => b.AvgVoltageMv > 0 ? b.AvgVoltageMv : b.AvgWatts)
                .ToList();

            if (bins.Count < 3) return null;

            double minW = bins.Min(b => b.AvgWatts);
            double maxW = bins.Max(b => b.AvgWatts);
            double minF = bins.Min(b => b.AvgBaseClockMhz);
            double maxF = bins.Max(b => b.AvgBaseClockMhz);
            if ((maxW - minW) < 8 || (maxF - minF) < 35) return null;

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
                VoltageBacked = knee.AvgVoltageMv >= VfBinMinMv,
            };
        }
    }

    private static double? ComputeWelchT(DiffRowView a, DiffRowView b, out bool usedFps)
    {
        if (a.FpsVarianceSamples >= 15 && b.FpsVarianceSamples >= 15 && a.AvgFps > 0 && b.AvgFps > 0)
        {
            usedFps = true;
            double se2 = (a.FpsVariance / a.FpsVarianceSamples) + (b.FpsVariance / b.FpsVarianceSamples);
            if (se2 <= 1e-6)
            {
                double diffPct = Math.Abs(a.AvgFps - b.AvgFps) / Math.Max(1.0, b.AvgFps);
                return diffPct >= 0.02 ? (a.AvgFps >= b.AvgFps ? 3.0 : -3.0) : 0.0;
            }
            return (a.AvgFps - b.AvgFps) / Math.Sqrt(se2);
        }

        usedFps = false;
        if (a.ClockVarianceSamples >= 15 && b.ClockVarianceSamples >= 15 && a.AvgClockMhz > 0 && b.AvgClockMhz > 0)
        {
            double se2 = (a.ClockVariance / a.ClockVarianceSamples) + (b.ClockVariance / b.ClockVarianceSamples);
            if (se2 <= 1e-6)
            {
                double diffPct = Math.Abs(a.AvgClockMhz - b.AvgClockMhz) / Math.Max(1.0, b.AvgClockMhz);
                return diffPct >= 0.02 ? (a.AvgClockMhz >= b.AvgClockMhz ? 3.0 : -3.0) : 0.0;
            }
            return (a.AvgClockMhz - b.AvgClockMhz) / Math.Sqrt(se2);
        }

        return null;
    }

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

    private static string NormalizeGoal(string? goal, string gameName)
    {
        if (string.IsNullOrWhiteSpace(goal)) return RecommendDefaultGoal(gameName);
        return goal.Trim().ToLowerInvariant() switch
        {
            "whisper" or "quiet" or "cool" => "whisper",
            "competitive" or "comp" or "esports" or "max" => "competitive",
            _ => "balanced",
        };
    }

    public ProfileRecommendation? EvaluateRecommendation(
        string gpuVendor,
        IReadOnlyList<GpuProfilePreset> builtInPresets,
        int powerDefaultW,
        int powerMaxW,
        int maxClockMhz,
        bool supportsTuning,
        IReadOnlyList<CustomGpuProfile> existingCustomProfiles,
        string? gameName = null,
        int minSecondsPerProfile = MinSecondsForRecommendation,
        string? advisorGoal = null)
    {
        var (resolvedGame, allRows) = GetComparison(minSecondsPerProfile: 3, gameName: gameName, minProfiles: 1);
        if (allRows.Count == 0 || string.IsNullOrWhiteSpace(resolvedGame))
            return null;

        string goal = NormalizeGoal(advisorGoal, resolvedGame);

        if (allRows.Count == 1)
        {
            return EvaluateSingleProfileRecommendation(
                resolvedGame, goal, allRows[0], gpuVendor, builtInPresets,
                powerDefaultW, powerMaxW, maxClockMhz, supportsTuning,
                existingCustomProfiles, minSecondsPerProfile);
        }

        var ready = allRows.Where(r => r.SampleSeconds >= minSecondsPerProfile).ToList();
        if (ready.Count < 2)
        {
            var readyOne = ready.FirstOrDefault();
            if (readyOne != null)
            {
                return EvaluateSingleProfileRecommendation(
                    resolvedGame, goal, readyOne, gpuVendor, builtInPresets,
                    powerDefaultW, powerMaxW, maxClockMhz, supportsTuning,
                    existingCustomProfiles, minSecondsPerProfile);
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
        var withLoad = ready.Where(r => r.AvgGpuLoadPct > 0).ToList();
        bool hasLoadTelemetry = withLoad.Count >= 2;
        bool isCpuBound = hasLoadTelemetry && withLoad.Average(r => r.AvgGpuLoadPct) < 72.0;
        bool loadMatched = !hasLoadTelemetry || (withLoad.Max(r => r.AvgGpuLoadPct) - withLoad.Min(r => r.AvgGpuLoadPct)) <= 14;
        bool highLoadBacked = ready.Count(r => r.HighLoadSeconds >= 30) >= 2;
        bool hasFps = ready.Count(r => r.AvgFps > 0) >= 2;

        var fastest = ready
            .OrderByDescending(r => r.AvgClockMhz)
            .ThenByDescending(r => r.AvgFps)
            .First();
        double fastestClock = Math.Max(1, fastest.AvgClockMhz);
        double fastestFps = Math.Max(1, fastest.AvgFps);

        DiffRowView winner;
        if (isCpuBound || goal == "whisper")
        {
            double floor = isCpuBound ? 0.95 : 0.91;
            var quietViable = ready
                .Where(r => (hasFps && loadMatched ? r.AvgFps >= fastestFps * floor : r.AvgClockMhz >= fastestClock * floor))
                .OrderBy(r => r.AvgWatts)
                .ThenBy(r => r.AvgTempC)
                .ToList();
            winner = quietViable.FirstOrDefault() ?? ready.OrderBy(r => r.AvgWatts).First();
        }
        else
        {
            var contenders = ready.Where(r =>
            {
                double clkRatio = r.AvgClockMhz / fastestClock;
                double fpsRatio = hasFps && loadMatched ? (r.AvgFps / fastestFps) : clkRatio;
                double combined = hasFps && loadMatched ? (0.60 * clkRatio + 0.40 * fpsRatio) : clkRatio;
                return clkRatio >= 0.94 && combined >= 0.95;
            }).ToList();
            if (contenders.Count == 0) contenders = new List<DiffRowView> { fastest };

            double Score(DiffRowView r)
            {
                double clkRatio = r.AvgClockMhz / fastestClock;
                double fpsRatio = hasFps && loadMatched ? (r.AvgFps / fastestFps) : clkRatio;
                double mhzPerW = r.AvgWatts > 1 ? r.AvgClockMhz / r.AvgWatts : 0;
                double voltKnee = empiricalKnee is { VoltageBacked: true } ? empiricalKnee.KneeVoltageMv : 1020;
                double voltPenalty = r.AvgVoltageMv > voltKnee + 25 ? (r.AvgVoltageMv - (voltKnee + 25)) * (goal == "competitive" ? 0.02 : 0.045) : 0;
                double heatPenalty = r.AvgHotspotC >= 85 ? (r.AvgHotspotC - 85) * 0.6 : (r.AvgTempC >= 78 ? (r.AvgTempC - 78) * 0.5 : 0);
                double paretoBonus = r.IsParetoOptimal ? 1.5 : 0;
                if (goal == "competitive")
                    return (clkRatio * 46.0) + (fpsRatio * 34.0) + (mhzPerW * 0.8) + paretoBonus - voltPenalty - heatPenalty;
                return (clkRatio * 35.0) + (fpsRatio * 25.0) + (mhzPerW * 2.2) + paretoBonus - voltPenalty - heatPenalty;
            }

            winner = contenders.OrderByDescending(Score).First();
        }

        var compareTo = !ReferenceEquals(winner, fastest)
            ? fastest
            : ready.FirstOrDefault(r => !ReferenceEquals(r, winner));

        string? statNote = null;
        if (compareTo != null)
        {
            double? tVal = ComputeWelchT(winner, compareTo, out bool usedFps);
            if (tVal.HasValue)
            {
                string metric = usedFps ? "FPS" : "Sustained Clock";
                double absT = Math.Abs(tVal.Value);
                if (absT < 1.96)
                    statNote = $"Welch's t-test: {metric} vs {compareTo.ProfileLabel} is statistically tied within noise (|t|={absT:F2} < 1.96) — winner chosen on efficiency.";
                else if (tVal.Value > 0)
                    statNote = $"Welch's t-test: Statistically verified {metric} lead over {compareTo.ProfileLabel} (t=+{absT:F2}, 95%+ confidence).";
                else
                    statNote = $"Welch's t-test: {compareTo.ProfileLabel} leads slightly in {metric} (|t|={absT:F2}), traded for power/thermal savings.";
            }
        }

        string proof;
        if (isCpuBound)
        {
            int avgLoad = (int)Math.Round(withLoad.Average(r => r.AvgGpuLoadPct));
            proof = $"{winner.ProfileLabel} matches performance while CPU-limited (~{avgLoad}% GPU load) at {winner.AvgWatts:F0}W and {winner.AvgTempC:F1}°C.";
        }
        else if (compareTo != null && !ReferenceEquals(winner, fastest))
        {
            int clkPct = (int)Math.Round((winner.AvgClockMhz / fastestClock) * 100.0);
            double wSave = Math.Round(fastest.AvgWatts - winner.AvgWatts, 0);
            int mvSave = fastest.AvgVoltageMv > 0 && winner.AvgVoltageMv > 0 ? fastest.AvgVoltageMv - winner.AvgVoltageMv : 0;
            double tSave = Math.Round(fastest.AvgTempC - winner.AvgTempC, 1);

            var bits = new List<string>();
            if (wSave >= 5) bits.Add($"-{wSave:F0}W");
            if (mvSave >= 20) bits.Add($"-{mvSave} mV");
            if (tSave >= 1.0) bits.Add($"-{tSave:F1}°C");
            string savings = bits.Count > 0 ? $" while saving {string.Join(", ", bits)}" : "";
            string fpsPart = hasFps && loadMatched ? $" & {(int)Math.Round((winner.AvgFps / fastestFps) * 100.0)}% FPS" : "";
            proof = $"{winner.ProfileLabel} holds {clkPct}% of {fastest.ProfileLabel}'s clock ({winner.AvgClockMhz} vs {fastest.AvgClockMhz} MHz){fpsPart}{savings}.";
        }
        else if (compareTo != null)
        {
            int clkGain = winner.AvgClockMhz - compareTo.AvgClockMhz;
            double wDiff = Math.Round(winner.AvgWatts - compareTo.AvgWatts, 0);
            proof = $"{winner.ProfileLabel} sustains {winner.AvgClockMhz} MHz ({clkGain:+0;-0;0} MHz vs {compareTo.ProfileLabel}) at {winner.AvgWatts:F0}W ({wDiff:+0;-0;0}W) and {winner.AvgTempC:F1}°C.";
        }
        else
        {
            proof = $"{winner.ProfileLabel} led at {winner.AvgClockMhz} MHz, {winner.AvgWatts:F0}W, {winner.AvgTempC:F1}°C.";
        }

        bool winnerIsCustom = winner.ProfileId.StartsWith("custom-", StringComparison.OrdinalIgnoreCase);
        bool paretoConverged = winnerIsCustom && winner.IsParetoOptimal && winner.AvgTempC < 78.0;

        var proposals = new List<ProposedCustomProfile>();
        if (supportsTuning && powerMaxW > 0 && !paretoConverged)
        {
            proposals = BuildCustomProposals(
                resolvedGame, goal, gpuVendor, ready, builtInPresets,
                powerDefaultW, powerMaxW, maxClockMhz,
                isCpuBound, empiricalKnee, existingCustomProfiles);
        }

        string confidence = paretoConverged
            ? "Pareto-Optimal Achieved"
            : (isCpuBound
                ? "CPU-Limited"
                : (empiricalKnee != null
                    ? "SOTA V/F Knee Verified"
                    : (highLoadBacked ? "High Confidence (Load-Matched)" : "Hardware-Verified")));

        string headline = paretoConverged
            ? $"Pareto-Optimal for {resolvedGame}: {winner.ProfileLabel}"
            : $"Best for {resolvedGame}: {winner.ProfileLabel}";

        var (stutterNote, latencyNote) = BuildLinuxFrametimeDiagnostics(ready, winner);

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
            StutterRootCause = stutterNote,
            InputLatencyNote = latencyNote,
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
        string gpuVendor,
        IReadOnlyList<GpuProfilePreset> builtInPresets,
        int powerDefaultW,
        int powerMaxW,
        int maxClockMhz,
        bool supportsTuning,
        IReadOnlyList<CustomGpuProfile> existingCustomProfiles,
        int minSeconds)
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
        bool warmOrHighV = obs.AvgTempC >= 78 || obs.AvgHotspotC >= 86 || obs.AvgVoltageMv >= 1020;
        double headroomW = powerMaxW > 0 ? Math.Max(0, Math.Round(powerMaxW - obs.AvgWatts, 0)) : 0;

        string recId, recLabel, headline, proof;
        if (isCpuBound || goal == "whisper")
        {
            recId = "quiet-uv"; recLabel = "Quiet";
            headline = isCpuBound
                ? $"{gameName} is CPU-Limited — Save Power & Heat"
                : $"Whisper-Quiet Tuning for {gameName}";
            proof = isCpuBound
                ? $"Observed {obs.AvgGpuLoadPct}% GPU load on {obs.ProfileLabel} ({obs.AvgWatts:F0}W, {obs.AvgTempC:F1}°C) — Quiet or Whisper UV saves power without losing FPS."
                : $"Observed {obs.ProfileLabel} at {obs.AvgTempC:F1}°C, {obs.AvgWatts:F0}W ({obs.AvgClockMhz} MHz) — Whisper UV holds cool voltage & silent fans.";
        }
        else if (warmOrHighV)
        {
            recId = "balanced-uv"; recLabel = "Balanced";
            headline = $"Undervolt Recommended for {gameName}";
            proof = $"{obs.ProfileLabel} ran at {obs.AvgTempC:F1}°C and {obs.AvgWatts:F0}W ({obs.AvgClockMhz} MHz) — Balanced or Sweet Spot lowers heat & voltage while preserving clocks.";
        }
        else
        {
            bool onQuiet = obs.ProfileId.Equals("quiet-uv", StringComparison.OrdinalIgnoreCase);
            recId = goal == "competitive" ? "balanced-uv" : (onQuiet ? "balanced-uv" : obs.ProfileId);
            recLabel = goal == "competitive" ? "Balanced" : (onQuiet ? "Balanced" : obs.ProfileLabel);
            headline = goal == "competitive"
                ? $"Competitive Tuning Ideas for {gameName}"
                : $"Tuning Ideas for {gameName} (from {obs.ProfileLabel} telemetry)";
            string hPart = headroomW >= 25 ? $" with ~{headroomW:F0}W headroom" : "";
            proof = $"{obs.ProfileLabel} runs cool at {obs.AvgTempC:F1}°C, {obs.AvgWatts:F0}W ({obs.AvgClockMhz} MHz){hPart} — plenty of headroom to step up clocks while staying cool.";
        }

        var proposals = supportsTuning && powerMaxW > 0
            ? BuildCustomProposals(gameName, goal, gpuVendor, new List<DiffRowView> { obs }, builtInPresets, powerDefaultW, powerMaxW, maxClockMhz, isCpuBound, null, existingCustomProfiles)
            : new List<ProposedCustomProfile>();

        var (stutterNote, latencyNote) = BuildLinuxFrametimeDiagnostics(new List<DiffRowView> { obs }, obs);

        return new ProfileRecommendation
        {
            GameName = gameName,
            ActiveGoal = goal,
            IsReady = true,
            ConfidenceBadge = isCpuBound ? "CPU-Limited" : "Single-Profile Physics",
            WinnerProfileId = recId,
            WinnerProfileLabel = recLabel,
            Headline = headline,
            HardwareProof = proof,
            StatisticalNote = "Tip: Create a custom profile below or test a 2nd preset to unlock full A/B Kneedle V/F knee & Welch's t-test proof.",
            StutterRootCause = stutterNote,
            InputLatencyNote = latencyNote,
            IsCpuBound = isCpuBound,
            CustomProposals = proposals,
        };
    }

    private static (string? StutterNote, string? LatencyNote) BuildLinuxFrametimeDiagnostics(
        IReadOnlyList<DiffRowView> rows,
        DiffRowView primary)
    {
        int vramTicks = rows.Sum(r => r.VramPressureTicks);
        int clkDrops = rows.Sum(r => r.ClockDropTicks);
        int peakVram = rows.Max(r => r.PeakVramPct);

        string? stutter = null;
        if (vramTicks >= 8 && peakVram >= 90)
            stutter = $"VRAM Pressure Guard: Hit {peakVram}% VRAM ({vramTicks}s ≥ 90%) — drop Textures 1 step to avoid PCIe paging stutters.";
        else if (clkDrops >= 5)
            stutter = $"Clock-Drop Hitch Guard: Detected {clkDrops} sudden ≥150 MHz clock dips under load — undervolting with Balanced/Sweet Spot flattens frametimes.";

        string? latency = null;
        if (primary.QueueSaturatedPct >= 60)
            latency = $"Render-Queue Latency Guard: GPU pegged at 96–100% load {primary.QueueSaturatedPct}% of active time — capping FPS slightly via MangoHud/Gamescope cuts input latency & flattens 1% lows.";

        return (stutter, latency);
    }

    private static string ForecastLinuxPhysics(
        DiffRowView? anchor,
        bool isAmd,
        int anchorVfFallback,
        int targetVf,
        int targetCapMhz,
        int targetPowerW)
    {
        if (anchor == null || anchor.AvgClockMhz < 500 || anchor.AvgWatts < 20)
            return "";

        int f1 = anchor.AvgClockMhz;
        int f2 = targetCapMhz > 0 ? targetCapMhz : f1 + (isAmd ? 0 : Math.Max(0, targetVf - anchorVfFallback));
        double fRatio = f2 / (double)f1;
        double clkPct = ((f2 - f1) / (double)f1) * 100.0;
        string clkPart = Math.Abs(clkPct) >= 1.0 ? $" ({clkPct:+0.0;-0.0}% MHz)" : "";

        if (anchor.AvgVoltageMv >= 700)
        {
            int v1 = anchor.AvgVoltageMv;
            int v2;
            if (isAmd)
            {
                // AMD direct mV offset delta + frequency scaling (~0.5 mV/MHz)
                int mvDelta = targetVf - anchorVfFallback;
                v2 = (int)Math.Clamp(Math.Round(v1 + mvDelta + ((f2 - f1) * 0.45)), 720, 1180);
            }
            else
            {
                double base1 = Math.Max(400, f1 - anchorVfFallback);
                double base2 = Math.Max(400, f2 - targetVf);
                v2 = (int)Math.Clamp(Math.Round(v1 + ((base2 - base1) / 1.85)), 740, 1100);
            }
            double vRatio = v2 / (double)v1;
            double p2 = Math.Min(targetPowerW > 0 ? targetPowerW : 450, anchor.AvgWatts * vRatio * vRatio * fRatio);
            double t2 = Math.Clamp(anchor.AvgTempC + ((p2 - anchor.AvgWatts) * 0.11), 35, 92);
            double wDiff = Math.Round(p2 - anchor.AvgWatts, 0);
            string wPart = Math.Abs(wDiff) >= 3 ? $" ({wDiff:+0;-0}W)" : "";
            return $"Est. ~{v2} mV · ~{p2:F0}W{wPart} · ~{t2:F0}°C{clkPart}";
        }
        else
        {
            // Watt-only fallback when sysfs doesn't expose mV (e.g., some Linux drivers)
            double uvFactor = isAmd
                ? Math.Clamp(1.0 + ((targetVf - anchorVfFallback) * 0.0022), 0.78, 1.15)
                : Math.Clamp(1.0 - ((targetVf - anchorVfFallback) * 0.0012), 0.80, 1.12);
            double p2 = Math.Min(targetPowerW > 0 ? targetPowerW : 450, anchor.AvgWatts * Math.Pow(fRatio, 1.8) * uvFactor);
            double t2 = Math.Clamp(anchor.AvgTempC + ((p2 - anchor.AvgWatts) * 0.11), 35, 92);
            double wDiff = Math.Round(p2 - anchor.AvgWatts, 0);
            string wPart = Math.Abs(wDiff) >= 3 ? $" ({wDiff:+0;-0}W)" : "";
            return $"Est. ~{p2:F0}W{wPart} · ~{t2:F0}°C{clkPart}";
        }
    }

    private static List<ProposedCustomProfile> BuildCustomProposals(
        string gameName,
        string goal,
        string gpuVendor,
        List<DiffRowView> candidates,
        IReadOnlyList<GpuProfilePreset> builtIns,
        int powerDefaultW,
        int powerMaxW,
        int maxClockMhz,
        bool isCpuBound,
        EmpiricalVfKnee? empiricalKnee,
        IReadOnlyList<CustomGpuProfile> existingCustomProfiles)
    {
        var results = new List<ProposedCustomProfile>(2);
        var balPreset = builtIns.FirstOrDefault(p => p.Id == "balanced-uv") ?? builtIns.FirstOrDefault();
        var quietPreset = builtIns.FirstOrDefault(p => p.Id == "quiet-uv") ?? balPreset;
        if (balPreset == null || quietPreset == null) return results;

        bool isAmd = gpuVendor.Equals("AMD", StringComparison.OrdinalIgnoreCase);
        string unit = isAmd ? "mV" : "MHz";
        string shortGame = ShortGameTag(gameName);
        int defW = powerDefaultW > 0 ? powerDefaultW : powerMaxW;

        var physicsAnchor = candidates
            .Where(c => c.AvgWatts >= 20 && c.AvgClockMhz >= 500)
            .OrderByDescending(c => c.HighLoadSeconds > 0 ? c.HighLoadSeconds : c.SampleSeconds)
            .FirstOrDefault();
        int anchorVfFallback = 0;
        if (physicsAnchor != null)
        {
            var mp = builtIns.FirstOrDefault(p => p.Id.Equals(physicsAnchor.ProfileId, StringComparison.OrdinalIgnoreCase));
            if (mp != null) anchorVfFallback = mp.CoreVfOffsetMhz;
            else
            {
                var cp = existingCustomProfiles.FirstOrDefault(c => c.Id.Equals(physicsAnchor.ProfileId, StringComparison.OrdinalIgnoreCase));
                if (cp != null) anchorVfFallback = cp.CoreVfOffsetMhz;
            }
        }

        bool AlreadyExists(int vf, int cap, int pow) => existingCustomProfiles.Any(cp =>
            Math.Abs(cp.CoreVfOffsetMhz - vf) <= 10 &&
            Math.Abs(cp.MaxClockMhz - cap) <= 15 &&
            Math.Abs(cp.PowerLimitW - pow) <= 10);

        string FormatBadge(int vf, int cap, int pow)
        {
            string capStr = cap > 0 ? $"{cap} MHz Cap" : "Uncapped";
            return $"{vf:+#;-#;0} {unit} • {capStr} • {pow}W";
        }

        var uvRow = candidates.FirstOrDefault(r => r.ProfileId.Equals("balanced-uv", StringComparison.OrdinalIgnoreCase))
                 ?? candidates.FirstOrDefault(r => r.ProfileId.Equals("quiet-uv", StringComparison.OrdinalIgnoreCase));
        var hiRow = candidates.OrderByDescending(r => r.AvgClockMhz).FirstOrDefault();

        int observedPeak = candidates.Count >= 2 && hiRow != null
            ? hiRow.AvgClockMhz
            : Math.Max(balPreset.MaxClockMhz + 90, maxClockMhz > 0 ? maxClockMhz - 90 : balPreset.MaxClockMhz + 90);
        int baseUvClock = uvRow != null
            ? Math.Max(balPreset.MaxClockMhz, uvRow.AvgClockMhz)
            : (balPreset.MaxClockMhz > 0 ? balPreset.MaxClockMhz : observedPeak - 75);

        int sweetVf = isAmd
            ? Math.Clamp(balPreset.CoreVfOffsetMhz - 15, -90, 0)
            : Snap15(Math.Clamp(balPreset.CoreVfOffsetMhz + 30, balPreset.CoreVfOffsetMhz, 195));
        int maxPushVf = isAmd
            ? Math.Clamp(balPreset.CoreVfOffsetMhz - 25, -100, 0)
            : Snap15(Math.Clamp(balPreset.CoreVfOffsetMhz + 45, balPreset.CoreVfOffsetMhz + 15, 210));

        ProposedCustomProfile? MakeWhisper()
        {
            int coolVf = isAmd
                ? Math.Clamp(quietPreset.CoreVfOffsetMhz - 10, -85, 0)
                : Snap15(Math.Clamp(quietPreset.CoreVfOffsetMhz + 30, 0, 180));
            int coolCap = quietPreset.MaxClockMhz > 0 ? Snap15(Math.Max(1400, quietPreset.MaxClockMhz + 15)) : 0;
            if (AlreadyExists(coolVf, coolCap, defW)) return null;
            string name = $"{shortGame} Whisper UV";
            if (name.Length > 24) name = name[..24].Trim();
            return new ProposedCustomProfile
            {
                Name = name,
                Tier = "Whisper UV",
                CoreVfOffsetMhz = coolVf,
                MaxClockMhz = coolCap,
                PowerLimitW = defW,
                SummaryBadge = FormatBadge(coolVf, coolCap, defW),
                PhysicsForecast = ForecastLinuxPhysics(physicsAnchor, isAmd, anchorVfFallback, coolVf, coolCap, defW),
                Reason = $"Steeper {coolVf:+#;-#;0} {unit} undervolt at a cool cap — beats Quiet's efficiency for lowest heat & fan noise.",
            };
        }

        int sweetCap;
        string kneeBasis;
        if (empiricalKnee != null)
        {
            int kneeTarget = isAmd
                ? Snap15(empiricalKnee.KneeBaseClockMhz + 30)
                : Snap15(empiricalKnee.KneeBaseClockMhz + sweetVf);
            sweetCap = Snap15(Math.Clamp(kneeTarget, baseUvClock + 15, Math.Max(baseUvClock + 30, observedPeak - 15)));
            string kneeLabel = empiricalKnee.VoltageBacked ? $"{empiricalKnee.KneeVoltageMv} mV" : $"{empiricalKnee.KneeWatts:F0}W";
            kneeBasis = $"pinned to your measured {kneeLabel} Pareto knee ({empiricalKnee.PreKneeWattsPer15Mhz:F1}W vs {empiricalKnee.PostKneeWattsPer15Mhz:F1}W per +15 MHz)";
        }
        else
        {
            sweetCap = observedPeak >= baseUvClock + 45
                ? Snap15(Math.Clamp((baseUvClock + observedPeak) / 2, baseUvClock + 15, observedPeak - 15))
                : Snap15(baseUvClock + 45);
            kneeBasis = $"avoiding the steep voltage wall above Balanced ({baseUvClock} MHz)";
        }
        if (maxClockMhz > 0)
            sweetCap = Math.Min(sweetCap, Snap15(maxClockMhz - 30));

        ProposedCustomProfile? MakeSweetSpot()
        {
            if (AlreadyExists(sweetVf, sweetCap, powerMaxW)) return null;
            string name = $"{shortGame} Sweet Spot";
            if (name.Length > 24) name = name[..24].Trim();
            return new ProposedCustomProfile
            {
                Name = name,
                Tier = "Sweet Spot",
                CoreVfOffsetMhz = sweetVf,
                MaxClockMhz = sweetCap,
                PowerLimitW = powerMaxW,
                SummaryBadge = FormatBadge(sweetVf, sweetCap, powerMaxW),
                PhysicsForecast = ForecastLinuxPhysics(physicsAnchor, isAmd, anchorVfFallback, sweetVf, sweetCap, powerMaxW),
                Reason = $"Upgrades Balanced with {sweetVf:+#;-#;0} {unit} & {sweetCap} MHz cap — {kneeBasis}.",
            };
        }

        ProposedCustomProfile? MakeAggressive(bool compMode)
        {
            bool hasThermalHeadroom = (hiRow == null) || (hiRow.AvgTempC < 76.0 && (hiRow.AvgHotspotC <= 0 || hiRow.AvgHotspotC < 88.0));
            if (!hasThermalHeadroom) return null;

            int pushCap = Snap15(Math.Max(sweetCap + 45, observedPeak + 30));
            if (maxClockMhz > 0)
                pushCap = Math.Min(pushCap, Snap15(maxClockMhz));
            if (AlreadyExists(maxPushVf, pushCap, powerMaxW)) return null;

            string lbl = compMode ? "Comp Push" : "Max Push";
            string name = $"{shortGame} {lbl}";
            if (name.Length > 24) name = name[..24].Trim();
            return new ProposedCustomProfile
            {
                Name = name,
                Tier = compMode ? "Comp Push" : "Aggressive",
                CoreVfOffsetMhz = maxPushVf,
                MaxClockMhz = pushCap,
                PowerLimitW = powerMaxW,
                SummaryBadge = FormatBadge(maxPushVf, pushCap, powerMaxW),
                PhysicsForecast = ForecastLinuxPhysics(physicsAnchor, isAmd, anchorVfFallback, maxPushVf, pushCap, powerMaxW),
                Reason = compMode
                    ? $"Laser-flat {pushCap} MHz ceiling with {maxPushVf:+#;-#;0} {unit} undervolt for maximum frame-pacing consistency at {powerMaxW}W."
                    : $"Beats built-in Max Power with {maxPushVf:+#;-#;0} {unit} undervolt & {pushCap} MHz cap at full {powerMaxW}W BIOS headroom.",
            };
        }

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
        else
        {
            var s = MakeSweetSpot();
            if (s != null) results.Add(s);
            var a = MakeAggressive(compMode: false);
            if (a != null) results.Add(a);
        }

        return results;
    }

    private static int Snap15(int mhz) => (int)(Math.Round(mhz / 15.0) * 15);

    private static string ShortGameTag(string gameName)
    {
        if (gameName.Contains("Battlefield 6", StringComparison.OrdinalIgnoreCase)) return "BF6";
        if (gameName.Contains("Overwatch", StringComparison.OrdinalIgnoreCase)) return "OW";
        if (gameName.Contains("Counter-Strike 2", StringComparison.OrdinalIgnoreCase)) return "CS2";
        if (gameName.Contains("Cyberpunk", StringComparison.OrdinalIgnoreCase)) return "CP2077";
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
                _store.Games.RemoveAll(g => g.GameName.Equals(gameName, StringComparison.OrdinalIgnoreCase));
                if (_store.ActiveGameName.Equals(gameName, StringComparison.OrdinalIgnoreCase))
                    _store.ActiveGameName = _store.Games.OrderByDescending(g => g.UpdatedAt).FirstOrDefault()?.GameName ?? "";
                SaveLocked();
            }
        }
        DiffUpdated?.Invoke();
    }

    private GameProfileDiffSet GetOrCreateGameLocked(string gameName)
    {
        var existing = _store.Games.FirstOrDefault(g => g.GameName.Equals(gameName, StringComparison.OrdinalIgnoreCase));
        if (existing != null) return existing;

        var created = new GameProfileDiffSet { GameName = gameName, UpdatedAt = DateTime.Now };
        _store.Games.Add(created);
        if (_store.Games.Count > MaxStoredGames)
        {
            _store.Games = _store.Games.OrderByDescending(g => g.UpdatedAt).Take(MaxStoredGames).ToList();
        }
        return created;
    }

    private GameProfileDiffSet? ResolveGameLocked(string? requestedGame, int minSecondsPerProfile, int minProfiles = 2)
    {
        if (!string.IsNullOrWhiteSpace(requestedGame))
        {
            // Explicit game requested: never fall back to a different game's diff!
            return _store.Games.FirstOrDefault(g => g.GameName.Equals(requestedGame, StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrWhiteSpace(_store.ActiveGameName))
        {
            var active = _store.Games.FirstOrDefault(g => g.GameName.Equals(_store.ActiveGameName, StringComparison.OrdinalIgnoreCase));
            if (active != null && active.Profiles.Count(p => p.SampleSeconds >= minSecondsPerProfile) >= minProfiles)
                return active;
        }
        return _store.Games
            .OrderByDescending(g => g.Profiles.Count(p => p.SampleSeconds >= minSecondsPerProfile) >= minProfiles)
            .ThenByDescending(g => g.UpdatedAt)
            .FirstOrDefault();
    }

    private static string NormalizeKey(string id) =>
        id.StartsWith("custom-", StringComparison.OrdinalIgnoreCase) ? id : id.Trim().ToLowerInvariant();

    private void Load()
    {
        try
        {
            if (!File.Exists(_savePath)) return;
            var loaded = JsonSerializer.Deserialize<ProfileDiffStore>(File.ReadAllText(_savePath), JsonOpts);
            if (loaded != null) _store = loaded;
        }
        catch { }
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
