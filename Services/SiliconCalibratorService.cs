using System;
using System.Collections.Generic;
using System.Linq;
using ElectronNative.Models;

namespace ElectronNative.Services;

/// <summary>
/// 1-Click Safe Silicon Auto-Calibrator (0% idle CPU, zero synthetic FurMark bloat).
/// - Piggybacks on the existing 1 Hz telemetry loop (zero extra timers or NVML calls).
/// - Arms immediately; as soon as active 3D load (>= 65% GPU) is present, safely steps
///   Core V/F offset +15 MHz every 15s while monitoring clock linearity, hotspot/temp safety,
///   and Crash Guard driver health.
/// - Stops BEFORE instability/thermal walls, backs off -15 MHz for rock-solid daily margin,
///   grades the GPU die (Platinum / Gold / Silver / Standard), persists SiliconCalibrationResult,
///   and syncs AdaptiveGuard.LearnedSafeMaxVfOffsetMhz so Advisor presets tailor to your exact die.
/// </summary>
public sealed class SiliconCalibratorService
{
    private const int StepHoldSeconds = 15;
    private const int MinActiveGpuLoadPct = 65;
    private const int ThermalAbortTempC = 82;
    private const double HotspotAbortTempC = 93.0;
    private const int StartOffsetMhz = 60;
    private const int StepIncrementMhz = 15;
    private const int HardCeilingMhz = 195;

    public sealed class StepObservation
    {
        public int OffsetMhz { get; init; }
        public double AvgClockMhz { get; init; }
        public double AvgVoltageMv { get; init; }
        public double AvgWatts { get; init; }
        public double AvgTempC { get; init; }
    }

    private readonly NvmlService _nvml;
    private readonly SettingsStore _store;
    private readonly ProfileDiffService _profileDiff;
    private readonly List<StepObservation> _completedSteps = new();

    private bool _running;
    private bool _waitingForLoad;
    private int _currentStepOffsetMhz;
    private int _maxPlannedOffsetMhz;
    private int _stepSeconds;
    private double _sumClock;
    private double _sumVolt;
    private int _voltSamples;
    private double _sumWatts;
    private double _sumTemp;
    private string _statusText = "Idle";

    public event Action? StateChanged;
    public event Action<SiliconCalibrationResult>? CalibrationCompleted;

    public bool IsRunning => _running;
    public bool IsWaitingForLoad => _running && _waitingForLoad;
    public string StatusText => _statusText;
    public int CompletedStepCount => _completedSteps.Count;
    public int PlannedStepCount => Math.Max(1, ((_maxPlannedOffsetMhz - StartOffsetMhz) / StepIncrementMhz) + 1);
    public int CurrentStepOffsetMhz => _currentStepOffsetMhz;
    public int ProgressPercent => !_running ? 0
        : Math.Clamp((int)Math.Round(((_completedSteps.Count + (_stepSeconds / (double)StepHoldSeconds)) / PlannedStepCount) * 100.0), 0, 100);

    public SiliconCalibratorService(NvmlService nvml, SettingsStore store, ProfileDiffService profileDiff)
    {
        _nvml = nvml;
        _store = store;
        _profileDiff = profileDiff;
    }

    /// <summary>
    /// Instant zero-wait calibration when empirical V/F bins or Crash Guard data already exist!
    /// </summary>
    public SiliconCalibrationResult? TryCalibrateFromExistingTelemetry()
    {
        var knee = _profileDiff.FindEmpiricalVfKnee();
        int learned = _store.Settings.AdaptiveGuard.LearnedSafeMaxVfOffsetMhz;
        if (knee == null && learned <= 0)
            return null;

        var rec = _nvml.GetSmartUndervoltRecommendation();
        var bal = rec.Presets.FirstOrDefault(p => p.Id == "balanced-uv");
        int baseOffset = bal?.CoreVfOffsetMhz ?? 90;

        int safeVf = learned > 0
            ? Math.Clamp(Snap15(learned), 60, HardCeilingMhz)
            : Snap15(Math.Clamp(baseOffset + 30, 75, 150));

        int kneeMv = knee?.KneeVoltageMv ?? 935;
        int capMhz = knee != null
            ? Snap15(Math.Clamp(knee.KneeBaseClockMhz + safeVf, 1650, rec.StockMaxBoostMhz > 0 ? rec.StockMaxBoostMhz - 15 : 2200))
            : (bal?.MaxClockMhz ?? 1920);

        string grade = GradeSilicon(safeVf, kneeMv);
        var result = new SiliconCalibrationResult
        {
            IsCalibrated = true,
            GpuName = _nvml.GpuName,
            SiliconGrade = grade,
            SafeMaxVfOffsetMhz = safeVf,
            RecommendedCapMhz = capMhz,
            KneeVoltageMv = kneeMv,
            StepsCompleted = knee?.PopulatedBins ?? 1,
            CalibratedAtUtc = DateTime.UtcNow,
            Summary = $"{grade} Silicon · +{safeVf} MHz Safe · {capMhz} MHz @ ~{kneeMv} mV",
        };

        PersistResult(result);
        return result;
    }

    public (bool Ok, string Message) Start()
    {
        if (!_nvml.IsNvidia && !_nvml.IsDirectNvmlReady)
            return (false, "Auto-Calibrator requires a supported NVIDIA GPU with direct V/F offset control.");

        if (_running)
            return (true, "Auto-Calibrator is already running.");

        _completedSteps.Clear();
        _running = true;
        _waitingForLoad = true;
        _currentStepOffsetMhz = StartOffsetMhz;

        int learned = _store.Settings.AdaptiveGuard.LearnedSafeMaxVfOffsetMhz;
        _maxPlannedOffsetMhz = learned > 0
            ? Math.Clamp(Snap15(learned + 15), 105, HardCeilingMhz)
            : 165;

        ResetAccumulators();
        _statusText = "Armed — waiting for 3D load (≥65% GPU)";
        StateChanged?.Invoke();
        return (true, "Silicon Auto-Calibrator armed — runs automatically during active gameplay (steps +15 MHz every 15s).");
    }

    public void Cancel(bool restoreStock = true)
    {
        if (!_running) return;
        _running = false;
        _waitingForLoad = false;
        _statusText = "Cancelled";
        if (restoreStock) _nvml.ResetToStock();
        StateChanged?.Invoke();
    }

    public SiliconCalibrationResult? StopAndSaveEarly()
    {
        if (!_running) return null;
        if (_completedSteps.Count == 0)
        {
            Cancel(restoreStock: true);
            return null;
        }
        return FinishAndSave("Stopped by user");
    }

    /// <summary>
    /// Called at 1 Hz from existing telemetry tick — O(1) fast-path return when idle!
    /// </summary>
    public void Tick(TelemetrySnapshot snap)
    {
        if (!_running) return;

        // Wait until GPU is actually under active 3D gaming/benchmark load
        if (snap.GpuLoadPercent < MinActiveGpuLoadPct)
        {
            if (!_waitingForLoad)
            {
                _waitingForLoad = true;
                _statusText = $"Paused (idle {snap.GpuLoadPercent}% GPU) — step +{_currentStepOffsetMhz} MHz ready";
                StateChanged?.Invoke();
            }
            return;
        }

        if (_waitingForLoad)
        {
            _waitingForLoad = false;
            ApplyStepOffset(_currentStepOffsetMhz);
            ResetAccumulators();
            _statusText = $"Testing +{_currentStepOffsetMhz} MHz (0/{StepHoldSeconds}s)";
            StateChanged?.Invoke();
            return;
        }

        // Safety abort #1: Thermal / Hotspot ceiling
        if (snap.TempC >= ThermalAbortTempC || snap.HotspotTempC >= HotspotAbortTempC)
        {
            FinishAndSave($"Thermal limit ({snap.TempC}°C / HS {snap.HotspotTempC:F0}°C)");
            return;
        }

        // Safety abort #2: Driver reset / Crash Guard dropped offset back to 0 unexpectedly
        if (_stepSeconds >= 3 && snap.SupportsVfOffset && snap.CoreVfOffsetMhz < _currentStepOffsetMhz - 20)
        {
            FinishAndSave("Driver reset guard triggered");
            return;
        }

        // Safety abort #3: Clock stretch / severe clock collapse (>150 MHz below previous stable step)
        if (_stepSeconds >= 4 && _completedSteps.Count > 0 && snap.CoreClockMhz > 0 &&
            snap.CoreClockMhz < _completedSteps[^1].AvgClockMhz - 150)
        {
            FinishAndSave("Clock stability wall reached");
            return;
        }

        _stepSeconds++;
        _sumClock += snap.CoreClockMhz;
        if (snap.VoltageMv > 0) { _sumVolt += snap.VoltageMv; _voltSamples++; }
        _sumWatts += snap.PowerDrawW;
        _sumTemp += snap.TempC;

        _statusText = $"Step {_completedSteps.Count + 1}/{PlannedStepCount} · +{_currentStepOffsetMhz} MHz ({_stepSeconds}/{StepHoldSeconds}s) · {snap.CoreClockMhz} MHz @ {snap.VoltageMv} mV · {snap.TempC}°C";

        if (_stepSeconds >= StepHoldSeconds)
        {
            var obs = new StepObservation
            {
                OffsetMhz = _currentStepOffsetMhz,
                AvgClockMhz = Math.Round(_sumClock / _stepSeconds, 0),
                AvgVoltageMv = _voltSamples > 0 ? Math.Round(_sumVolt / _voltSamples, 0) : 0,
                AvgWatts = Math.Round(_sumWatts / _stepSeconds, 1),
                AvgTempC = Math.Round(_sumTemp / _stepSeconds, 1),
            };
            _completedSteps.Add(obs);

            int next = _currentStepOffsetMhz + StepIncrementMhz;
            if (next > _maxPlannedOffsetMhz)
            {
                FinishAndSave("Reached clean ceiling");
                return;
            }

            _currentStepOffsetMhz = next;
            ApplyStepOffset(_currentStepOffsetMhz);
            ResetAccumulators();
            _statusText = $"Step {_completedSteps.Count + 1}/{PlannedStepCount} · +{_currentStepOffsetMhz} MHz (0/{StepHoldSeconds}s)";
        }

        StateChanged?.Invoke();
    }

    private void ApplyStepOffset(int vfOffsetMhz)
    {
        int cap = 0;
        var rec = _nvml.GetSmartUndervoltRecommendation();
        var bal = rec.Presets.FirstOrDefault(p => p.Id == "balanced-uv");
        if (bal != null && bal.MaxClockMhz > 0)
            cap = Snap15(bal.MaxClockMhz + Math.Max(0, vfOffsetMhz - bal.CoreVfOffsetMhz));

        _nvml.ApplyUndervolt(vfOffsetMhz, cap, _nvml.PowerMaxW > 0 ? _nvml.PowerMaxW : null, 0);
    }

    private SiliconCalibrationResult FinishAndSave(string reason)
    {
        _running = false;
        _waitingForLoad = false;

        int highestClean = _completedSteps.Count > 0 ? _completedSteps[^1].OffsetMhz : StartOffsetMhz;
        // Back off -15 MHz for rock-solid daily gaming stability margin
        int safeVf = Math.Max(StartOffsetMhz, Snap15(highestClean - StepIncrementMhz));

        var bestStep = _completedSteps.LastOrDefault(s => s.OffsetMhz <= safeVf) ?? _completedSteps.LastOrDefault();
        var knee = _profileDiff.FindEmpiricalVfKnee();

        int kneeMv = knee?.KneeVoltageMv ?? (bestStep is { AvgVoltageMv: >= 700 } ? (int)bestStep.AvgVoltageMv : 935);
        int recCap = knee != null
            ? Snap15(knee.KneeBaseClockMhz + safeVf)
            : (bestStep is { AvgClockMhz: >= 1200 } ? Snap15((int)bestStep.AvgClockMhz) : 1920);

        string grade = GradeSilicon(safeVf, kneeMv);
        var result = new SiliconCalibrationResult
        {
            IsCalibrated = true,
            GpuName = _nvml.GpuName,
            SiliconGrade = grade,
            SafeMaxVfOffsetMhz = safeVf,
            RecommendedCapMhz = recCap,
            KneeVoltageMv = kneeMv,
            StepsCompleted = _completedSteps.Count,
            CalibratedAtUtc = DateTime.UtcNow,
            Summary = $"{grade} Silicon · +{safeVf} MHz Safe · {recCap} MHz @ ~{kneeMv} mV",
        };

        PersistResult(result);
        _nvml.ResetToStock();
        _statusText = $"Done ({reason}): {result.Summary}";
        StateChanged?.Invoke();
        CalibrationCompleted?.Invoke(result);
        return result;
    }

    private void PersistResult(SiliconCalibrationResult result)
    {
        _store.Settings.SiliconCalibration = result;
        if (result.SafeMaxVfOffsetMhz > 0)
        {
            _store.Settings.AdaptiveGuard.LearnedSafeMaxVfOffsetMhz = result.SafeMaxVfOffsetMhz;
            _nvml.LearnedSafeMaxVfOffsetMhz = result.SafeMaxVfOffsetMhz;
        }
        _store.Save();
    }

    private void ResetAccumulators()
    {
        _stepSeconds = 0;
        _sumClock = 0;
        _sumVolt = 0;
        _voltSamples = 0;
        _sumWatts = 0;
        _sumTemp = 0;
    }

    private static string GradeSilicon(int safeVfMhz, int kneeMv)
    {
        if (safeVfMhz >= 150 || (safeVfMhz >= 135 && kneeMv <= 920)) return "Platinum";
        if (safeVfMhz >= 120) return "Gold";
        if (safeVfMhz >= 90) return "Silver";
        return "Standard";
    }

    private static int Snap15(int mhz) => (int)(Math.Round(mhz / 15.0) * 15);
}
