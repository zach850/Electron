using System;
using System.Collections.Generic;
using System.Linq;
using ElectronNative.Models;

namespace ElectronNative.Services;

/// <summary>
/// SOTA Hands-Free Live Auto-A/B Match Tester (0% idle CPU, zero extra timers).
/// Piggybacks on the existing 1 Hz telemetry loop while a game is actively running:
/// - Builds a smart candidate list (auto-includes game-scoped or Silicon-Calibrated custom profile!)
/// - Runs an interleaved 2-pass schedule (A -> B -> C -> A -> B -> C, 2×30s = 60s each) to cancel match drift
/// - Waits out the 2s settle guard after every switch and pauses in menus / idle clocks (<800 MHz)
/// - Runs 10s-block Welch's t-test + Kneedle V/F knee scoped strictly to tested candidates & auto-assigns winner!
/// </summary>
public sealed class AutoAbTesterService
{
    public const int PassesPerProfile = 2;
    public const int SecondsPerPass = 30;
    public const int SecondsPerProfile = PassesPerProfile * SecondsPerPass;
    private const int SettleSecondsPerStep = 2;
    private const int MinActiveGpuLoadPct = 45;
    private const int MinActiveCoreClockMhz = 800;

    public sealed class AutoAbVerdict
    {
        public string GameName { get; init; } = "";
        public string WinnerProfileId { get; init; } = "";
        public string WinnerProfileLabel { get; init; } = "";
        public string Goal { get; init; } = "balanced";
        public string Summary { get; init; } = "";
    }

    private readonly ProfileDiffService _profileDiff;
    private readonly SettingsStore _store;
    private readonly NvmlService _nvml;
    private readonly Func<string, (bool Ok, string Message)> _applyProfile;
    private readonly Action<string, string, string> _assignWinnerToGame;
    private readonly Func<(bool LowLatency, uint FrameLimit, int MonitorHz)>? _getLatencyContext;

    private bool _running;
    private string _targetGame = "";
    private string _goal = "balanced";
    private readonly List<string> _testedCandidateIds = new();
    private readonly List<(string Id, string Label, int TargetSeconds, int PassNumber)> _queue = new();
    private int _queueIndex;
    private int _activeSecondsOnCurrent;
    private int _settleTicksRemaining;
    private string _statusText = "";

    public event Action? StateChanged;
    public event Action<AutoAbVerdict>? TestCompleted;

    public bool IsRunning => _running;
    public string TargetGame => _targetGame;
    public string StatusText => _statusText;
    public int CurrentStep => _queueIndex + 1;
    public int TotalSteps => _queue.Count;

    public AutoAbTesterService(
        ProfileDiffService profileDiff,
        SettingsStore store,
        NvmlService nvml,
        Func<string, (bool Ok, string Message)> applyProfile,
        Action<string, string, string> assignWinnerToGame,
        Func<(bool LowLatency, uint FrameLimit, int MonitorHz)>? getLatencyContext = null)
    {
        _profileDiff = profileDiff;
        _store = store;
        _nvml = nvml;
        _applyProfile = applyProfile;
        _assignWinnerToGame = assignWinnerToGame;
        _getLatencyContext = getLatencyContext;
    }

    public (bool Ok, string Message) Start(string gameName, string? advisorGoal = null, bool forceRetest = false)
    {
        string canonicalGame = ProfileDiffService.CanonicalizeGameName(gameName);
        if (string.IsNullOrWhiteSpace(canonicalGame))
            return (false, "Launch a game first to run Hands-Free Auto-A/B.");
        if (!_nvml.IsDirectNvmlReady)
            return (false, "Auto-A/B requires direct GPU tuning access (run as Administrator).");
        if (_running)
            return (true, "Auto-A/B test is already running.");

        _targetGame = canonicalGame;
        _goal = string.IsNullOrWhiteSpace(advisorGoal)
            ? ProfileDiffService.RecommendDefaultGoal(canonicalGame)
            : advisorGoal.Trim().ToLowerInvariant();

        // Build candidate list: Quiet + Balanced + (Game Custom or Auto Silicon-Calibrated Sweet Spot) + Max Power
        var candidates = new List<(string Id, string Label)>
        {
            ("quiet-uv", "Quiet"),
            ("balanced-uv", "Balanced"),
        };

        var gameCustom = _store.Settings.CustomProfiles.FirstOrDefault(c =>
            c.IsGameScoped && c.MatchesGame(canonicalGame));
        if (gameCustom == null && _nvml.IsNvidia)
            gameCustom = TryEnsureSiliconCalibratedCandidate(canonicalGame);

        if (gameCustom != null)
            candidates.Add((gameCustom.Id, gameCustom.Name));
        if (_goal != "whisper")
            candidates.Add(("max-power", "Max Power"));

        _testedCandidateIds.Clear();
        _testedCandidateIds.AddRange(candidates.Select(c => c.Id));

        // Build round-robin interleaved 2-pass schedule (A -> B -> C -> A -> B -> C, 30s per pass)
        // so map/firefight drift cancels out instead of biasing a single contiguous 60s block!
        var (_, existingRows) = _profileDiff.GetComparison(minSecondsPerProfile: 1, gameName: canonicalGame, minProfiles: 1);
        var remainingByCandidate = new List<(string Id, string Label, int Remaining)>();
        foreach (var cand in candidates)
        {
            var row = existingRows.FirstOrDefault(r => r.ProfileId.Equals(cand.Id, StringComparison.OrdinalIgnoreCase));
            int already = (!forceRetest && row != null) ? row.HighLoadSeconds : 0;
            int need = Math.Max(0, SecondsPerProfile - already);
            if (need > 0)
                remainingByCandidate.Add((cand.Id, cand.Label, need));
        }

        _queue.Clear();
        for (int pass = 1; pass <= PassesPerProfile; pass++)
        {
            for (int i = 0; i < remainingByCandidate.Count; i++)
            {
                var item = remainingByCandidate[i];
                if (item.Remaining <= 0) continue;
                int passSecs = pass < PassesPerProfile
                    ? Math.Min(SecondsPerPass, item.Remaining)
                    : item.Remaining;
                // Avoid tiny trailing pass (<10s) by folding into pass 1
                if (pass == 1 && item.Remaining - passSecs > 0 && item.Remaining - passSecs < 10)
                    passSecs = item.Remaining;
                _queue.Add((item.Id, item.Label, passSecs, pass));
                remainingByCandidate[i] = (item.Id, item.Label, item.Remaining - passSecs);
            }
        }

        if (_queue.Count == 0)
        {
            // All candidates already have >= 60s recorded — evaluate & assign immediately!
            CompleteAndAssign();
            return (true, $"All {candidates.Count} profiles already have ≥{SecondsPerProfile}s — locked in verified winner!");
        }

        _running = true;
        _queueIndex = 0;
        _activeSecondsOnCurrent = 0;
        ApplyCurrentStep();
        StateChanged?.Invoke();
        int uniqueCount = _queue.Select(q => q.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        return (true, $"Interleaved Auto-A/B started for {canonicalGame}: {uniqueCount} profile(s) across {_queue.Count} passes ({SecondsPerPass}s active combat/pass).");
    }

    private CustomGpuProfile? TryEnsureSiliconCalibratedCandidate(string canonicalGame)
    {
        var cal = _store.Settings.SiliconCalibration;
        if (cal == null || !cal.IsCalibrated || cal.SafeMaxVfOffsetMhz < 45)
            return null;

        int guardVf = _store.Settings.AdaptiveGuard.LearnedSafeMaxVfOffsetMhz;
        if (_store.Settings.AdaptiveGuard.PerGameSafeMaxVfOffsetMhz.TryGetValue(canonicalGame, out int perGameVf) && perGameVf > 0)
            guardVf = guardVf > 0 ? Math.Min(guardVf, perGameVf) : perGameVf;
        int safeCeiling = guardVf > 0 ? Math.Min(cal.SafeMaxVfOffsetMhz, guardVf) : cal.SafeMaxVfOffsetMhz;
        int targetVf = (int)(Math.Round(Math.Clamp(safeCeiling - 15, 30, 210) / 15.0) * 15);

        var gpuRec = _nvml.GetSmartUndervoltRecommendation();
        var knee = _profileDiff.FindEmpiricalVfKnee(canonicalGame);
        int targetCap = knee != null
            ? (int)(Math.Round((knee.KneeBaseClockMhz + targetVf) / 15.0) * 15)
            : (cal.RecommendedCapMhz > 1200 ? (int)(Math.Round(cal.RecommendedCapMhz / 15.0) * 15) : 0);
        if (targetCap > 0 && gpuRec.StockMaxBoostMhz > 0)
            targetCap = Math.Min(targetCap, (int)(Math.Round(gpuRec.StockMaxBoostMhz / 15.0) * 15));

        int guardMem = _store.Settings.AdaptiveGuard.LearnedSafeMaxMemOffsetMhz;
        int targetMem = guardMem >= 200 ? (int)(Math.Round(Math.Clamp(guardMem - 100, 0, 400) / 50.0) * 50) : 0;
        int powerW = _nvml.PowerMaxW > 0 ? _nvml.PowerMaxW : gpuRec.StockDefaultPowerW;

        string tag = canonicalGame.Length <= 12 ? canonicalGame : canonicalGame[..12].Trim();
        if (canonicalGame.Contains("Battlefield 6", StringComparison.OrdinalIgnoreCase)) tag = "BF6";
        string name = $"{tag} Calibrated";

        var created = new CustomGpuProfile
        {
            Id = "custom-" + Guid.NewGuid().ToString("N")[..8],
            Name = name,
            CoreVfOffsetMhz = targetVf,
            MaxClockMhz = targetCap,
            PowerLimitW = powerW,
            MemVfOffsetMhz = targetMem,
            ScopedGame = canonicalGame,
        };
        _store.Settings.CustomProfiles.Add(created);
        _store.Save();
        return created;
    }

    public void Cancel()
    {
        if (!_running) return;
        _running = false;
        _statusText = "";
        _queue.Clear();
        _testedCandidateIds.Clear();
        StateChanged?.Invoke();
    }

    /// <summary>
    /// Called at 1 Hz from existing telemetry loop — O(1) instant return when idle.
    /// </summary>
    public void Tick(TelemetrySnapshot snap, string? currentActiveGame)
    {
        if (!_running) return;

        // If user closed the game or switched to a different game, cancel cleanly
        string canonActive = ProfileDiffService.CanonicalizeGameName(currentActiveGame);
        if (string.IsNullOrWhiteSpace(canonActive) ||
            !canonActive.Equals(_targetGame, StringComparison.OrdinalIgnoreCase))
        {
            Cancel();
            return;
        }

        var step = _queue[_queueIndex];

        // Pause cleanly in menus / loading screens / 2D idle clocks (never pollute A/B timing!)
        if (snap.GpuLoadPercent < MinActiveGpuLoadPct ||
            snap.FpsCurrent < 20 ||
            (snap.CoreClockMhz > 0 && snap.CoreClockMhz < MinActiveCoreClockMhz))
        {
            _statusText = $"A/B {_queueIndex + 1}/{_queue.Count} · {step.Label} (paused in menu)";
            StateChanged?.Invoke();
            return;
        }

        // Wait out ProfileDiff's 2s settle window so every pass records its full target settled seconds
        if (_settleTicksRemaining > 0)
        {
            _settleTicksRemaining--;
            _statusText = $"A/B {_queueIndex + 1}/{_queue.Count} · {step.Label} (settling...)";
            StateChanged?.Invoke();
            return;
        }

        _activeSecondsOnCurrent++;
        _statusText = $"A/B {_queueIndex + 1}/{_queue.Count} · {step.Label} P{step.PassNumber} ({_activeSecondsOnCurrent}/{step.TargetSeconds}s)";

        if (_activeSecondsOnCurrent >= step.TargetSeconds)
        {
            _queueIndex++;
            if (_queueIndex >= _queue.Count)
            {
                CompleteAndAssign();
                return;
            }
            _activeSecondsOnCurrent = 0;
            ApplyCurrentStep();
        }

        StateChanged?.Invoke();
    }

    private void ApplyCurrentStep()
    {
        var step = _queue[_queueIndex];
        _settleTicksRemaining = SettleSecondsPerStep;
        _applyProfile(step.Id);
        _statusText = $"A/B {_queueIndex + 1}/{_queue.Count} · {step.Label} P{step.PassNumber} (settling...)";
    }

    private void CompleteAndAssign()
    {
        _running = false;
        var gpuRec = _nvml.GetSmartUndervoltRecommendation();
        var (lowLatency, frameLimit, monitorHz) = _getLatencyContext?.Invoke() ?? (false, 0u, 0);
        int effectiveVfCap = _store.Settings.AdaptiveGuard.LearnedSafeMaxVfOffsetMhz;
        if (_store.Settings.AdaptiveGuard.PerGameSafeMaxVfOffsetMhz.TryGetValue(_targetGame, out int gameCap) && gameCap > 0)
            effectiveVfCap = effectiveVfCap > 0 ? Math.Min(effectiveVfCap, gameCap) : gameCap;
        var rec = _profileDiff.EvaluateRecommendation(
            gpuRec,
            _nvml.PowerMaxW,
            effectiveVfCap,
            _store.Settings.AdaptiveGuard.LearnedSafeMaxMemOffsetMhz,
            _nvml.IsNvidia,
            _store.Settings.CustomProfiles,
            _targetGame,
            minSecondsPerProfile: 30,
            lowLatencyEnabled: lowLatency,
            drsFrameLimitFps: frameLimit,
            monitorMaxHz: monitorHz,
            advisorGoal: _goal,
            scopeProfileIds: _testedCandidateIds);

        if (rec is { IsReady: true } && !string.IsNullOrWhiteSpace(rec.WinnerProfileId))
        {
            _applyProfile(rec.WinnerProfileId);
            _assignWinnerToGame(_targetGame, rec.WinnerProfileId, rec.WinnerProfileLabel);
            var verdict = new AutoAbVerdict
            {
                GameName = _targetGame,
                WinnerProfileId = rec.WinnerProfileId,
                WinnerProfileLabel = rec.WinnerProfileLabel,
                Goal = rec.ActiveGoal,
                Summary = $"Auto-A/B Winner ({_targetGame}): {rec.WinnerProfileLabel} — {rec.HardwareProof}",
            };
            _statusText = $"Winner: {rec.WinnerProfileLabel}";
            StateChanged?.Invoke();
            TestCompleted?.Invoke(verdict);
        }
        else
        {
            _statusText = "";
            StateChanged?.Invoke();
        }
    }
}
