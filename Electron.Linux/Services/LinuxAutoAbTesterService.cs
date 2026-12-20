using System;
using System.Collections.Generic;
using System.Linq;
using ElectronLinux.Models;

namespace ElectronLinux.Services;

/// <summary>
/// Linux Hands-Free Live Auto-A/B Match Tester (0% idle CPU, zero extra timers).
/// Automatically steps through 2-3 profiles (60s active gameplay each, pausing in menus),
/// runs Welch's t-test + Kneedle knee, and auto-assigns the verified winner to the active game.
/// </summary>
public sealed class LinuxAutoAbTesterService
{
    public const int SecondsPerProfile = 60;
    private const int MinActiveGpuLoadPct = 45;

    private readonly LinuxProfileDiffService _profileDiff;
    private readonly LinuxSettingsStore _store;
    private readonly LinuxGpuService _gpu;
    private readonly Func<string, (bool Ok, string Message)> _applyProfile;
    private readonly Action<string, string, string> _assignWinner;

    private bool _running;
    private string _targetGame = "";
    private string _goal = "balanced";
    private readonly List<(string Id, string Label)> _queue = new();
    private int _queueIndex;
    private int _activeSeconds;
    private string _statusText = "";

    public event Action? StateChanged;
    public event Action<string>? TestCompleted;

    public bool IsRunning => _running;
    public string StatusText => _statusText;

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

    public (bool Ok, string Message) Start(string gameName, string? advisorGoal = null)
    {
        if (string.IsNullOrWhiteSpace(gameName))
            return (false, "Launch a game first to run Hands-Free Auto-A/B.");
        if (!_gpu.IsTuningSupported)
            return (false, "Auto-A/B requires a tunable NVIDIA or AMD Overdrive GPU.");
        if (_running)
            return (true, "Auto-A/B test is already running.");

        _targetGame = gameName;
        _goal = string.IsNullOrWhiteSpace(advisorGoal)
            ? LinuxProfileDiffService.RecommendDefaultGoal(gameName)
            : advisorGoal.Trim().ToLowerInvariant();

        var candidates = new List<(string Id, string Label)>
        {
            ("quiet-uv", "Quiet"),
            ("balanced-uv", "Balanced"),
        };
        var gameCustom = _store.Settings.CustomProfiles.FirstOrDefault(c => c.IsGameScoped && c.MatchesGame(gameName));
        candidates.Add(gameCustom != null ? (gameCustom.Id, gameCustom.Name) : ("max-power", "Max Power"));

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
            CompleteAndAssign();
            return (true, $"All profiles already have ≥{SecondsPerProfile}s — locked in verified winner!");
        }

        _running = true;
        _queueIndex = 0;
        _activeSeconds = 0;
        ApplyCurrentStep();
        StateChanged?.Invoke();
        return (true, $"Auto-A/B started for {gameName}: testing {_queue.Count} profile(s) ({SecondsPerProfile}s each).");
    }

    public void Cancel()
    {
        if (!_running) return;
        _running = false;
        _statusText = "";
        _queue.Clear();
        StateChanged?.Invoke();
    }

    public void Tick(LinuxTelemetrySnapshot snap, string? currentActiveGame)
    {
        if (!_running) return;
        if (string.IsNullOrWhiteSpace(currentActiveGame) ||
            !CustomGpuProfile.NormalizeGameToken(currentActiveGame)
                .Equals(CustomGpuProfile.NormalizeGameToken(_targetGame), StringComparison.OrdinalIgnoreCase))
        {
            Cancel();
            return;
        }

        var step = _queue[_queueIndex];
        if (snap.GpuLoadPercent < MinActiveGpuLoadPct)
        {
            _statusText = $"A/B {_queueIndex + 1}/{_queue.Count} · {step.Label} (paused in menu)";
            StateChanged?.Invoke();
            return;
        }

        _activeSeconds++;
        _statusText = $"A/B {_queueIndex + 1}/{_queue.Count} · {step.Label} ({_activeSeconds}/{SecondsPerProfile}s)";
        if (_activeSeconds >= SecondsPerProfile)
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
        _applyProfile(step.Id);
        _statusText = $"A/B {_queueIndex + 1}/{_queue.Count} · {step.Label} (0/{SecondsPerProfile}s)";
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
            advisorGoal: _goal);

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
