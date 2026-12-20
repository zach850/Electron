using System;
using System.Collections.Generic;
using System.Linq;
using ElectronLinux.Models;

namespace ElectronLinux.Services;

/// <summary>
/// Linux 1-Click Safe Silicon Auto-Calibrator (0% idle CPU, NVIDIA +MHz &amp; AMD -mV).
/// Piggybacks on existing 1 Hz telemetry ticks during active 3D load (&gt;= 65% GPU),
/// safely steps V/F offset while watching thermal &amp; clock stability, backs off 1 step
/// for rock-solid stability, grades silicon, and saves LinuxSiliconCalibrationResult.
/// </summary>
public sealed class LinuxSiliconCalibratorService
{
    private const int StepHoldSeconds = 15;
    private const int MinActiveGpuLoadPct = 65;
    private const int ThermalAbortTempC = 82;
    private const double HotspotAbortTempC = 93.0;

    private readonly LinuxGpuService _gpu;
    private readonly LinuxSettingsStore _store;
    private readonly LinuxProfileDiffService _profileDiff;
    private readonly List<(int Offset, double AvgClock, double AvgVolt)> _steps = new();

    private bool _running;
    private bool _waitingForLoad;
    private bool _isAmd;
    private int _currentOffset;
    private int _stepDelta;
    private int _targetEndOffset;
    private int _stepSeconds;
    private double _sumClock;
    private double _sumVolt;
    private int _voltCount;
    private string _statusText = "Idle";

    public event Action? StateChanged;
    public event Action<LinuxSiliconCalibrationResult>? CalibrationCompleted;

    public bool IsRunning => _running;
    public string StatusText => _statusText;

    public LinuxSiliconCalibratorService(LinuxGpuService gpu, LinuxSettingsStore store, LinuxProfileDiffService profileDiff)
    {
        _gpu = gpu;
        _store = store;
        _profileDiff = profileDiff;
    }

    public LinuxSiliconCalibrationResult? TryCalibrateFromExistingTelemetry()
    {
        var knee = _profileDiff.FindEmpiricalVfKnee();
        if (knee == null) return null;

        bool isAmd = _gpu.Vendor.Equals("AMD", StringComparison.OrdinalIgnoreCase);
        var bal = _gpu.GetBuiltInPresets().FirstOrDefault(p => p.Id == "balanced-uv");
        int safeVf = isAmd
            ? Math.Clamp((bal?.CoreVfOffsetMhz ?? -40) - 10, -85, -15)
            : Snap15(Math.Clamp((bal?.CoreVfOffsetMhz ?? 90) + 30, 75, 150));
        int kneeMv = knee.VoltageBacked ? knee.KneeVoltageMv : 940;
        int capMhz = isAmd ? Snap15(knee.KneeBaseClockMhz + 30) : Snap15(knee.KneeBaseClockMhz + safeVf);
        string grade = GradeSilicon(isAmd, safeVf);

        var res = new LinuxSiliconCalibrationResult
        {
            IsCalibrated = true,
            GpuName = _gpu.GpuName,
            SiliconGrade = grade,
            SafeMaxVfOffsetMhz = safeVf,
            RecommendedCapMhz = capMhz,
            KneeVoltageMv = kneeMv,
            StepsCompleted = knee.PopulatedBins,
            CalibratedAtUtc = DateTime.UtcNow,
            Summary = $"{grade} Silicon · {safeVf:+#;-#;0} {(isAmd ? "mV" : "MHz")} Safe · {capMhz} MHz",
        };
        _store.Settings.SiliconCalibration = res;
        _store.Save();
        return res;
    }

    public (bool Ok, string Message) Start()
    {
        if (!_gpu.IsTuningSupported)
            return (false, "Auto-Calibrator requires a tunable NVIDIA or AMD Overdrive GPU.");
        if (_running)
            return (true, "Auto-Calibrator is already running.");

        _steps.Clear();
        _isAmd = _gpu.Vendor.Equals("AMD", StringComparison.OrdinalIgnoreCase);
        _currentOffset = _isAmd ? -20 : 60;
        _stepDelta = _isAmd ? -10 : 15;
        _targetEndOffset = _isAmd ? -80 : 165;
        _running = true;
        _waitingForLoad = true;
        ResetAcc();
        _statusText = "Armed — waiting for 3D load (≥65% GPU)";
        StateChanged?.Invoke();
        return (true, "Linux Silicon Auto-Calibrator armed — starts automatically when a game launches.");
    }

    public void Cancel(bool restoreStock = true)
    {
        if (!_running) return;
        _running = false;
        _waitingForLoad = false;
        _statusText = "Cancelled";
        if (restoreStock) _gpu.ResetToStock();
        StateChanged?.Invoke();
    }

    public LinuxSiliconCalibrationResult? StopAndSaveEarly()
    {
        if (!_running) return null;
        if (_steps.Count == 0) { Cancel(true); return null; }
        return FinishAndSave("Stopped by user");
    }

    public void Tick(LinuxTelemetrySnapshot snap)
    {
        if (!_running) return;
        if (snap.GpuLoadPercent < MinActiveGpuLoadPct)
        {
            if (!_waitingForLoad)
            {
                _waitingForLoad = true;
                _statusText = $"Paused ({snap.GpuLoadPercent}% GPU) — waiting for game load";
                StateChanged?.Invoke();
            }
            return;
        }

        string unit = _isAmd ? "mV" : "MHz";
        if (_waitingForLoad)
        {
            _waitingForLoad = false;
            ApplyStep(_currentOffset);
            ResetAcc();
            _statusText = $"Testing {_currentOffset:+#;-#;0} {unit} (0/{StepHoldSeconds}s)";
            StateChanged?.Invoke();
            return;
        }

        if (snap.TempC >= ThermalAbortTempC || snap.HotspotTempC >= HotspotAbortTempC)
        {
            FinishAndSave($"Thermal limit ({snap.TempC}°C)");
            return;
        }

        if (_stepSeconds >= 4 && _steps.Count > 0 && snap.CoreClockMhz > 0 &&
            snap.CoreClockMhz < _steps[^1].AvgClock - 150)
        {
            FinishAndSave("Clock stability wall reached");
            return;
        }

        _stepSeconds++;
        _sumClock += snap.CoreClockMhz;
        if (snap.VoltageMv > 0) { _sumVolt += snap.VoltageMv; _voltCount++; }
        _statusText = $"Step {_steps.Count + 1} · {_currentOffset:+#;-#;0} {unit} ({_stepSeconds}/{StepHoldSeconds}s) · {snap.CoreClockMhz} MHz · {snap.TempC}°C";

        if (_stepSeconds >= StepHoldSeconds)
        {
            _steps.Add((_currentOffset, Math.Round(_sumClock / _stepSeconds, 0), _voltCount > 0 ? Math.Round(_sumVolt / _voltCount, 0) : 0));
            int next = _currentOffset + _stepDelta;
            bool pastEnd = _isAmd ? next < _targetEndOffset : next > _targetEndOffset;
            if (pastEnd)
            {
                FinishAndSave("Reached clean ceiling");
                return;
            }
            _currentOffset = next;
            ApplyStep(_currentOffset);
            ResetAcc();
        }
        StateChanged?.Invoke();
    }

    private void ApplyStep(int offset)
    {
        _gpu.ApplyCustomTuning(offset, 0, _gpu.PowerMaxW > 0 ? _gpu.PowerMaxW : _gpu.PowerDefaultW, 0);
    }

    private LinuxSiliconCalibrationResult FinishAndSave(string reason)
    {
        _running = false;
        _waitingForLoad = false;
        int best = _steps.Count > 0 ? _steps[^1].Offset : _currentOffset;
        int safeVf = _isAmd ? Math.Min(-15, best + 10) : Math.Max(60, Snap15(best - 15));
        var knee = _profileDiff.FindEmpiricalVfKnee();
        int capMhz = _steps.Count > 0 ? Snap15((int)_steps[^1].AvgClock) : (_gpu.MaxClockMhz > 0 ? Snap15(_gpu.MaxClockMhz - 60) : 1920);
        int kneeMv = knee is { VoltageBacked: true } ? knee.KneeVoltageMv : (_steps.LastOrDefault().AvgVolt >= 700 ? (int)_steps.LastOrDefault().AvgVolt : 940);
        string grade = GradeSilicon(_isAmd, safeVf);
        string unit = _isAmd ? "mV" : "MHz";

        var res = new LinuxSiliconCalibrationResult
        {
            IsCalibrated = true,
            GpuName = _gpu.GpuName,
            SiliconGrade = grade,
            SafeMaxVfOffsetMhz = safeVf,
            RecommendedCapMhz = capMhz,
            KneeVoltageMv = kneeMv,
            StepsCompleted = _steps.Count,
            CalibratedAtUtc = DateTime.UtcNow,
            Summary = $"{grade} Silicon · {safeVf:+#;-#;0} {unit} Safe · {capMhz} MHz",
        };
        _store.Settings.SiliconCalibration = res;
        _store.Save();
        _gpu.ResetToStock();
        _statusText = $"Done ({reason}): {res.Summary}";
        StateChanged?.Invoke();
        CalibrationCompleted?.Invoke(res);
        return res;
    }

    private void ResetAcc() { _stepSeconds = 0; _sumClock = 0; _sumVolt = 0; _voltCount = 0; }

    private static string GradeSilicon(bool isAmd, int safeVf)
    {
        if (isAmd)
            return safeVf <= -70 ? "Platinum" : (safeVf <= -50 ? "Gold" : (safeVf <= -30 ? "Silver" : "Standard"));
        return safeVf >= 150 ? "Platinum" : (safeVf >= 120 ? "Gold" : (safeVf >= 90 ? "Silver" : "Standard"));
    }

    private static int Snap15(int mhz) => (int)(Math.Round(mhz / 15.0) * 15);
}
