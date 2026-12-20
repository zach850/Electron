using System;
using System.Collections.Generic;
using System.Linq;
using ElectronNative.Models;

namespace ElectronNative.Services;

/// <summary>
/// Hands-Free Live Auto-A/B Match Tester (0% idle CPU, zero extra timers).
/// Piggybacks on the existing 1 Hz telemetry loop while a game is actively running:
/// - Builds a smart 2-3 profile queue (skips profiles already having >= 60s recorded for this game!)
/// - Holds each profile for 60s of active combat (GpuLoad >= 45%, Fps >= 20; pauses in menus)
/// - Uses stepped crash-safe profile switches with ProfileDiff's 2s settle guard
/// - Runs Welch's t-test + Kneedle V/F knee via ProfileDiffService and auto-assigns the verified winner!
/// </summary>
public sealed class AutoAbTesterService
{
    public const int SecondsPerProfile = 60;
    private const int MinActiveGpuLoadPct = 45;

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

    private bool _running;
    private string _targetGame = "";
    private string _goal = "balanced";
    private readonly List<(string Id, string Label)> _queue = new();
    private int _queueIndex;
    private int _activeSecondsOnCurrent;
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
        Action<string, string, string> assignWinnerToGame)
    {
        _profileDiff = profileDiff;
        _store = store;
        _nvml = nvml;
        _applyProfile = applyProfile;
        _assignWinnerToGame = assignWinnerToGame;
    }

    public (bool Ok, string Message) Start(string gameName, string? advisorGoal = null)
    {
        if (string.IsNullOrWhiteSpace(gameName))
            return (false, "Launch a game first to run Hands-Free Auto-A/B.");
        if (!_nvml.IsDirectNvmlReady)
            return (false, "Auto-A/B requires direct GPU tuning access (run as Administrator).");
        if (_running)
            return (true, "Auto-A/B test is already running.");

        _targetGame = gameName;
        _goal = string.IsNullOrWhiteSpace(advisorGoal)
            ? ProfileDiffService.RecommendDefaultGoal(gameName)
            : advisorGoal.Trim().ToLowerInvariant();

        // Build smart 3-profile candidate list (include any game-scoped custom profile automatically!)
        var candidates = new List<(string Id, string Label)>
        {
            ("quiet-uv", "Quiet"),
            ("balanced-uv", "Balanced"),
        };
        var gameCustom = _store.Settings.CustomProfiles.FirstOrDefault(c =>
            c.IsGameScoped && c.MatchesGame(gameName));
        if (gameCustom != null)
            candidates.Add((gameCustom.Id, gameCustom.Name));
        else
            candidates.Add(("max-power", "Max Power"));

        // Skip profiles that already have >= SecondsPerProfile recorded for this game!
        var (_, existingRows) = _profileDiff.GetComparison(minSecondsPerProfile: 1, gameName: gameName, minProfiles: 1);
        _queue.Clear();
        foreach (var cand in candidates)
        {
            var row = existingRows.FirstOrDefault(r => r.ProfileId.Equals(cand.Id, StringComparison.OrdinalIgnoreCase));
            if (row == null || row.SampleSeconds < SecondsPerProfile)
                _queue.Add(cand);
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
        return (true, $"Auto-A/B started for {gameName}: testing {_queue.Count} profile(s) ({SecondsPerProfile}s active combat each).");
    }

    public void Cancel()
    {
        if (!_running) return;
        _running = false;
        _statusText = "";
        _queue.Clear();
        StateChanged?.Invoke();
    }

    /// <summary>
    /// Called at 1 Hz from existing telemetry loop — O(1) instant return when idle.
    /// </summary>
    public void Tick(TelemetrySnapshot snap, string? currentActiveGame)
    {
        if (!_running) return;

        // If user closed the game or switched to a different game, cancel cleanly
        if (string.IsNullOrWhiteSpace(currentActiveGame) ||
            !CustomGpuProfile.NormalizeGameToken(currentActiveGame)
                .Equals(CustomGpuProfile.NormalizeGameToken(_targetGame), StringComparison.OrdinalIgnoreCase))
        {
            Cancel();
            return;
        }

        var step = _queue[_queueIndex];

        // Pause cleanly in menus / loading screens (never pollute A/B timing with idle lobby frames)
        if (snap.GpuLoadPercent < MinActiveGpuLoadPct || snap.FpsCurrent < 20)
        {
            _statusText = $"A/B {_queueIndex + 1}/{_queue.Count} · {step.Label} (paused in menu)";
            StateChanged?.Invoke();
            return;
        }

        _activeSecondsOnCurrent++;
        _statusText = $"A/B {_queueIndex + 1}/{_queue.Count} · {step.Label} ({_activeSecondsOnCurrent}/{SecondsPerProfile}s)";

        if (_activeSecondsOnCurrent >= SecondsPerProfile)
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
        _applyProfile(step.Id);
        _statusText = $"A/B {_queueIndex + 1}/{_queue.Count} · {step.Label} (0/{SecondsPerProfile}s)";
    }

    private void CompleteAndAssign()
    {
        _running = false;
        var gpuRec = _nvml.GetSmartUndervoltRecommendation();
        var rec = _profileDiff.EvaluateRecommendation(
            gpuRec,
            _nvml.PowerMaxW,
            _store.Settings.AdaptiveGuard.LearnedSafeMaxVfOffsetMhz,
            _store.Settings.AdaptiveGuard.LearnedSafeMaxMemOffsetMhz,
            _nvml.IsNvidia,
            _store.Settings.CustomProfiles,
            _targetGame,
            minSecondsPerProfile: 30,
            advisorGoal: _goal);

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
