using System;
using System.Collections.Generic;
using System.Linq;
using ElectronLinux.Models;

namespace ElectronLinux.Services;

/// <summary>
/// SOTA Linux Hands-Free Live Auto-A/B Match Tester (0% idle CPU, zero extra timers).
/// Runs an interleaved 2-pass schedule (A -> B -> C -> A -> B -> C, 2×30s = 60s each, pausing in menus &amp; idle clocks),
/// auto-includes a Silicon-Calibrated candidate when available, waits out the 2s settle guard,
/// runs 10s-block Welch's t-test + Kneedle knee scoped strictly to tested candidates, and auto-assigns the winner!
/// </summary>
public sealed class LinuxAutoAbTesterService
{
    public const int PassesPerProfile = 2;
    public const int SecondsPerPass = 30;
    public const int SecondsPerProfile = PassesPerProfile * SecondsPerPass;
    private const int SettleSecondsPerStep = 2;
    private const int MinActiveGpuLoadPct = 45;
    private const int MinActiveCoreClockMhz = 800;

    private readonly LinuxProfileDiffService _profileDiff;
    private readonly LinuxSettingsStore _store;
    private readonly LinuxGpuService _gpu;
    private readonly Func<string, (bool Ok, string Message)> _applyProfile;
    private readonly Action<string, string, string> _assignWinner;

    private bool _running;
    private string _targetGame = "";
    private string _goal = "balanced";
    private readonly List<string> _testedCandidateIds = new();
    private readonly List<(string Id, string Label, int TargetSeconds, int PassNumber)> _queue = new();
    private int _queueIndex;
    private int _activeSeconds;
    private int _settleTicksRemaining;
    private string _statusText = "";

    public event Action? StateChanged;
    public event Action<string>? TestCompleted;

    public bool IsRunning => _running;
    public string StatusText => _statusText;
    public int CurrentStep => _queueIndex + 1;
    public int TotalSteps => _queue.Count;

    public LinuxAutoAbTesterService(
        LinuxProfileDiffService profileDiff,
        LinuxSettingsStore store,
        LinuxGpuService gpu,
        Func<string, (bool Ok, string Message)> applyProfile,
        Action<string, string, string> assignWinner)
    {
        _profileDiff = profileDiff;
        _store = store;
        _gpu = gpu;
        _applyProfile = applyProfile;
        _assignWinner = assignWinner;
    }

    public (bool Ok, string Message) Start(string gameName, string? advisorGoal = null, bool forceRetest = false)
    {
        string canonicalGame = LinuxProfileDiffService.CanonicalizeGameName(gameName);
        if (string.IsNullOrWhiteSpace(canonicalGame))
            return (false, "Launch a game first to run Hands-Free Auto-A/B.");
        if (!_gpu.IsTuningSupported)
            return (false, "Auto-A/B requires a tunable NVIDIA or AMD Overdrive GPU.");
        if (_running)
            return (true, "Auto-A/B test is already running.");

        _targetGame = canonicalGame;
        _goal = string.IsNullOrWhiteSpace(advisorGoal)
            ? LinuxProfileDiffService.RecommendDefaultGoal(canonicalGame)
            : advisorGoal.Trim().ToLowerInvariant();

        var candidates = new List<(string Id, string Label)>
        {
            ("quiet-uv", "Quiet"),
            ("balanced-uv", "Balanced"),
        };
        var gameCustom = _store.Settings.CustomProfiles.FirstOrDefault(c => c.IsGameScoped && c.MatchesGame(canonicalGame));
        if (gameCustom == null)
            gameCustom = TryEnsureSiliconCalibratedCandidate(canonicalGame);
        if (gameCustom != null)
            candidates.Add((gameCustom.Id, gameCustom.Name));
        if (_goal != "whisper")
            candidates.Add(("max-power", "Max Power"));

        _testedCandidateIds.Clear();
        _testedCandidateIds.AddRange(candidates.Select(c => c.Id));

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
                if (pass == 1 && item.Remaining - passSecs > 0 && item.Remaining - passSecs < 10)
                    passSecs = item.Remaining;
                _queue.Add((item.Id, item.Label, passSecs, pass));
                remainingByCandidate[i] = (item.Id, item.Label, item.Remaining - passSecs);
            }
        }

        if (_queue.Count == 0)
        {
            CompleteAndAssign();
            return (true, $"All profiles already have ≥{SecondsPerProfile}s — locked in verified winner!");
        }

        _running = true;
        _queueIndex = 0;
        _activeSeconds = 0;
        ApplyCurrentStep();
        StateChanged?.Invoke();
        int uniqueCount = _queue.Select(q => q.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        return (true, $"Interleaved Auto-A/B started for {canonicalGame}: {uniqueCount} profile(s) across {_queue.Count} passes ({SecondsPerPass}s/pass).");
    }

    private CustomGpuProfile? TryEnsureSiliconCalibratedCandidate(string canonicalGame)
    {
        var cal = _store.Settings.SiliconCalibration;
        if (cal == null || !cal.IsCalibrated) return null;

        bool isAmd = _gpu.Vendor.Equals("AMD", StringComparison.OrdinalIgnoreCase);
        int targetVf;
        if (isAmd)
        {
            if (cal.SafeMaxVfOffsetMhz > -15) return null;
            targetVf = Math.Clamp(cal.SafeMaxVfOffsetMhz + 10, -120, -10);
        }
        else
        {
            if (cal.SafeMaxVfOffsetMhz < 45) return null;
            targetVf = (int)(Math.Round(Math.Clamp(cal.SafeMaxVfOffsetMhz - 15, 30, 210) / 15.0) * 15);
        }

        var knee = _profileDiff.FindEmpiricalVfKnee(canonicalGame);
        int targetCap = knee != null
            ? (int)(Math.Round((knee.KneeBaseClockMhz + (isAmd ? 0 : targetVf)) / 15.0) * 15)
            : (cal.RecommendedCapMhz > 1200 ? (int)(Math.Round(cal.RecommendedCapMhz / 15.0) * 15) : 0);
        if (targetCap > 0 && _gpu.MaxClockMhz > 0)
            targetCap = Math.Min(targetCap, (int)(Math.Round(_gpu.MaxClockMhz / 15.0) * 15));

        int powerW = _gpu.PowerMaxW > 0 ? _gpu.PowerMaxW : _gpu.PowerDefaultW;
        string tag = canonicalGame.Length <= 12 ? canonicalGame : canonicalGame[..12].Trim();
        if (canonicalGame.Contains("Battlefield 6", StringComparison.OrdinalIgnoreCase)) tag = "BF6";

        var created = new CustomGpuProfile
        {
            Id = "custom-" + Guid.NewGuid().ToString("N")[..8],
            Name = $"{tag} Calibrated",
            CoreVfOffsetMhz = targetVf,
            MaxClockMhz = targetCap,
            PowerLimitW = powerW,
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

    public void Tick(LinuxTelemetrySnapshot snap, string? currentActiveGame)
    {
        if (!_running) return;
        string canonActive = LinuxProfileDiffService.CanonicalizeGameName(currentActiveGame);
        if (string.IsNullOrWhiteSpace(canonActive) ||
            !canonActive.Equals(_targetGame, StringComparison.OrdinalIgnoreCase))
        {
            Cancel();
            return;
        }

        var step = _queue[_queueIndex];
        if (snap.GpuLoadPercent < MinActiveGpuLoadPct ||
            (snap.CoreClockMhz > 0 && snap.CoreClockMhz < MinActiveCoreClockMhz))
        {
            _statusText = $"A/B {_queueIndex + 1}/{_queue.Count} · {step.Label} (paused in menu)";
            StateChanged?.Invoke();
            return;
        }

        if (_settleTicksRemaining > 0)
        {
            _settleTicksRemaining--;
            _statusText = $"A/B {_queueIndex + 1}/{_queue.Count} · {step.Label} (settling...)";
            StateChanged?.Invoke();
            return;
        }

        _activeSeconds++;
        _statusText = $"A/B {_queueIndex + 1}/{_queue.Count} · {step.Label} P{step.PassNumber} ({_activeSeconds}/{step.TargetSeconds}s)";
        if (_activeSeconds >= step.TargetSeconds)
        {
            _queueIndex++;
            if (_queueIndex >= _queue.Count)
            {
                CompleteAndAssign();
                return;
            }
            _activeSeconds = 0;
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
        var rec = _profileDiff.EvaluateRecommendation(
            _gpu.Vendor,
            _gpu.GetBuiltInPresets(),
            _gpu.PowerDefaultW,
            _gpu.PowerMaxW,
            _gpu.MaxClockMhz,
            _gpu.IsTuningSupported,
            _store.Settings.CustomProfiles,
            _targetGame,
            minSecondsPerProfile: 30,
            advisorGoal: _goal,
            scopeProfileIds: _testedCandidateIds);

        if (rec is { IsReady: true } && !string.IsNullOrWhiteSpace(rec.WinnerProfileId))
        {
            _applyProfile(rec.WinnerProfileId);
            _assignWinner(_targetGame, rec.WinnerProfileId, rec.WinnerProfileLabel);
            string msg = $"Auto-A/B Winner ({_targetGame}): {rec.WinnerProfileLabel} — {rec.HardwareProof}";
            _statusText = $"Winner: {rec.WinnerProfileLabel}";
            StateChanged?.Invoke();
            TestCompleted?.Invoke(msg);
        }
        else
        {
            _statusText = "";
            StateChanged?.Invoke();
        }
    }
}
