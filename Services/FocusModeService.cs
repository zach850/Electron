using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using ElectronNative.Models;

namespace ElectronNative.Services;

/// <summary>
/// Ultra-lightweight 3-second native Process watcher (zero tasklist spawns!).
/// Automatically engages High Performance power plan, High process priority,
/// optional GPU profile, and optional Corner HUD when a game launches — and
/// cleanly reverts everything when the game exits.
/// </summary>
public sealed class FocusModeService : IDisposable
{
    private readonly NvmlService _nvml;
    private readonly SettingsStore _store;
    private readonly SessionLoggerService _sessionLogger;
    private readonly NvidiaDrsService? _nvidiaDrs;
    private readonly LosslessScalingService? _losslessScaling;
    private readonly Action<bool> _setCornerHud;
    private readonly Action<string>? _onProfileApplied;
    private readonly HashSet<string> _watchedExes = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _tickLock = new();

    private Timer? _timer;
    private FocusModeConfig _config;
    private volatile string? _activeGameName;
    private volatile string? _activeExeName;
    private int _activePid;
    private int _idleScanTick;
    private string _activeProfileId = "stock";
    private string _activeProfileLabel = "Stock";
    private DateTime _sessionStartedUtc = DateTime.MinValue;
    private Process? _watchedProcess;
    private string? _savedPowerPlanGuid;
    private bool _appliedGpuProfile;
    private bool _appliedFanPreset;
    private FanCurveConfig? _savedFanCurve;
    private bool _appliedFpsCap;
    private uint _savedFpsCap;
    private bool _autoShowedHud;
    private bool _autoLaunchedLsfg;
    private readonly List<string> _lastActions = new();

    public event Action? StateChanged;
    public event Action<string>? GameSessionStarted;
    public event Action<string, string, string, int, bool>? GameSessionEnded;

    public bool IsSessionActive => !string.IsNullOrEmpty(_activeExeName);
    public string? ActiveGameName => _activeGameName;
    public string? ActiveExeName => _activeExeName;
    public IReadOnlyList<string> LastActions => _lastActions;

    /// <summary>
    /// If the user edits per-game Extras (FPS Cap, Fan Preset, LSFG mode) while that game is
    /// currently running, apply the changes live immediately and update the active session banner
    /// while preserving the pre-game saved values for clean revert on game exit.
    /// </summary>
    public bool ApplyLiveExtrasIfActive(string exeKey, PerGameExtraSettings? ex)
    {
        if (string.IsNullOrWhiteSpace(exeKey)) return false;
        bool updated = false;
        lock (_tickLock)
        {
            if (string.IsNullOrEmpty(_activeExeName)) return false;
            bool match = _activeExeName.Equals(exeKey, StringComparison.OrdinalIgnoreCase) ||
                         StripExe(_activeExeName).Equals(StripExe(exeKey), StringComparison.OrdinalIgnoreCase);
            if (!match) return false;

            // 1. Live Driver FPS Cap update
            _lastActions.RemoveAll(a => a.StartsWith("FPS Cap →", StringComparison.Ordinal));
            if (ex != null && ex.FpsCap > 0)
            {
                if (_nvidiaDrs is { IsAvailable: true })
                {
                    if (!_appliedFpsCap)
                        _savedFpsCap = _nvidiaDrs.ReadStatus().FrameRateLimitFps;
                    var capRes = _nvidiaDrs.SetExactFpsCap((uint)ex.FpsCap);
                    if (capRes.Ok)
                    {
                        _appliedFpsCap = true;
                        _lastActions.Add($"FPS Cap → {ex.FpsCap}");
                    }
                }
                else if (!_nvml.IsNvidia)
                {
                    var capRes = _nvml.SetVendorDriverFpsCap(ex.FpsCap);
                    if (capRes.Ok)
                    {
                        if (!_appliedFpsCap) _savedFpsCap = 0;
                        _appliedFpsCap = true;
                        _lastActions.Add($"FPS Cap → {ex.FpsCap}");
                    }
                }
            }
            else if (_appliedFpsCap)
            {
                if (_nvidiaDrs is { IsAvailable: true })
                    _nvidiaDrs.SetExactFpsCap(_savedFpsCap);
                else if (!_nvml.IsNvidia)
                    _nvml.SetVendorDriverFpsCap(0);
                _appliedFpsCap = false;
                _savedFpsCap = 0;
            }

            // 2. Live GPU Fan Preset update
            _lastActions.RemoveAll(a => a.StartsWith("Fans →", StringComparison.Ordinal));
            if (ex != null && !string.IsNullOrWhiteSpace(ex.FanPreset))
            {
                if (!_appliedFanPreset)
                {
                    _savedFanCurve = new FanCurveConfig
                    {
                        Enabled = _nvml.FanCurve.Enabled,
                        TempLowC = _nvml.FanCurve.TempLowC,
                        FanLowPct = _nvml.FanCurve.FanLowPct,
                        TempMidC = _nvml.FanCurve.TempMidC,
                        FanMidPct = _nvml.FanCurve.FanMidPct,
                        TempHighC = _nvml.FanCurve.TempHighC,
                        FanHighPct = _nvml.FanCurve.FanHighPct,
                    };
                }
                ApplyGpuFanPreset(ex.FanPreset);
                _appliedFanPreset = true;
                _lastActions.Add($"Fans → {ex.FanPreset}");
            }
            else if (_appliedFanPreset && _savedFanCurve != null)
            {
                _nvml.FanCurve.TempLowC = _savedFanCurve.TempLowC;
                _nvml.FanCurve.FanLowPct = _savedFanCurve.FanLowPct;
                _nvml.FanCurve.TempMidC = _savedFanCurve.TempMidC;
                _nvml.FanCurve.FanMidPct = _savedFanCurve.FanMidPct;
                _nvml.FanCurve.TempHighC = _savedFanCurve.TempHighC;
                _nvml.FanCurve.FanHighPct = _savedFanCurve.FanHighPct;
                _nvml.SetFanCurveEnabled(_savedFanCurve.Enabled);
                _appliedFanPreset = false;
                _savedFanCurve = null;
            }

            // 3. Live LSFG session badge update
            _lastActions.RemoveAll(a => a.StartsWith("LSFG (", StringComparison.Ordinal));
            if (ex != null && LosslessScalingService.IsActiveMode(ex.LsfgMode))
            {
                if (_config.AutoLaunchLosslessScaling && _losslessScaling != null)
                {
                    if (!LosslessScalingService.IsProcessRunning())
                    {
                        var lsRes = _losslessScaling.EnsureRunningMinimized();
                        if (lsRes.Ok) _autoLaunchedLsfg = true;
                    }
                }
                _lastActions.Add($"LSFG ({ex.LsfgMode.ToUpperInvariant()}) → Tray Active");
            }

            updated = true;
        }
        if (updated) StateChanged?.Invoke();
        return updated;
    }

    public FocusModeService(NvmlService nvml, SettingsStore store, SessionLoggerService sessionLogger, FocusModeConfig config, Action<bool> setCornerHud, Action<string>? onProfileApplied = null, NvidiaDrsService? nvidiaDrs = null, LosslessScalingService? losslessScaling = null)
    {
        _nvml = nvml;
        _store = store;
        _sessionLogger = sessionLogger;
        _nvidiaDrs = nvidiaDrs;
        _losslessScaling = losslessScaling;
        _config = config;
        _setCornerHud = setCornerHud;
        _onProfileApplied = onProfileApplied;
        RebuildWatchList(Array.Empty<DiscoveredGame>());
    }

    public void UpdateConfig(FocusModeConfig config, IEnumerable<DiscoveredGame> games)
    {
        _config = config;
        RebuildWatchList(games);
        if (_config.Enabled) StartWatcher();
        else StopWatcher();
        StateChanged?.Invoke();
    }

    public void RebuildWatchList(IEnumerable<DiscoveredGame> games)
    {
        lock (_watchedExes)
        {
            _watchedExes.Clear();
            // Always include popular anti-cheat / UE5 variant EXEs like THE FINALS (Discovery-d)
            _watchedExes.Add("Discovery-d");
            _watchedExes.Add("Discovery");
            _watchedExes.Add("bf6");
            _watchedExes.Add("BF2042");
            foreach (var g in games)
            {
                if (!string.IsNullOrWhiteSpace(g.ExeName))
                    _watchedExes.Add(StripExe(g.ExeName));
            }
            foreach (var custom in _config.CustomExes)
            {
                if (!string.IsNullOrWhiteSpace(custom))
                    _watchedExes.Add(StripExe(custom));
            }
        }
    }

    public void StartWatcher()
    {
        if (_timer != null) return;
        _timer = new Timer(_ => Tick(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
    }

    public void StopWatcher()
    {
        _timer?.Dispose();
        _timer = null;
        lock (_tickLock)
        {
            if (IsSessionActive) RevertSession();
        }
    }

    private void Tick()
    {
        if (!_config.Enabled) return;
        if (!Monitor.TryEnter(_tickLock)) return;
        try
        {
            // While a session is active, check the tracked PID every 2s (~1 µs Win32 call, zero snapshot overhead)
            // so game exit reverts promptly instead of waiting 6 seconds!
            if (IsSessionActive)
            {
                if (_activePid > 0 && GameOptimizerService.IsProcessAlive(_activePid))
                    return;
            }
            else
            {
                // While idle, only enumerate Process.GetProcesses() every 6s (every 3rd 2s tick)
                _idleScanTick++;
                if (_idleScanTick != 1 && _idleScanTick % 3 != 0)
                    return;
            }

            List<string> targets;
            lock (_watchedExes) targets = _watchedExes.ToList();
            if (targets.Count == 0)
            {
                if (IsSessionActive) RevertSession();
                return;
            }

            Process? matched = null;
            var allProcs = Array.Empty<Process>();
            try
            {
                allProcs = Process.GetProcesses();
                foreach (var p in allProcs)
                {
                    if (matched == null &&
                        targets.Contains(p.ProcessName, StringComparer.OrdinalIgnoreCase) &&
                        GameOptimizerService.IsProcessAlive(p.Id))
                    {
                        matched = p;
                        continue;
                    }
                    try { p.Dispose(); } catch { }
                }
            }
            catch
            {
                foreach (var p in allProcs)
                {
                    if (!ReferenceEquals(p, matched))
                    {
                        try { p.Dispose(); } catch { }
                    }
                }
            }

            if (matched != null && !IsSessionActive)
            {
                EngageSession(matched);
            }
            else if (matched == null && IsSessionActive)
            {
                RevertSession();
            }
            else if (matched != null && IsSessionActive)
            {
                _activePid = matched.Id;
                matched.Dispose();
            }
            else
            {
                matched?.Dispose();
            }
        }
        finally
        {
            Monitor.Exit(_tickLock);
        }
    }

    private void EngageSession(Process proc)
    {
        _watchedProcess?.Dispose();
        _watchedProcess = proc;
        _activePid = proc.Id;
        _sessionStartedUtc = DateTime.UtcNow;
        _activeExeName = proc.ProcessName + ".exe";
        _activeGameName = proc.ProcessName;
        _activeProfileId = "stock";
        _activeProfileLabel = "Stock";
        _lastActions.Clear();

        if (_config.AutoSwitchPowerPlan)
        {
            var (guid, name) = HealthAuditService.GetActivePowerPlan();
            if (!string.IsNullOrEmpty(guid) &&
                !name.Contains("High", StringComparison.OrdinalIgnoreCase) &&
                !name.Contains("Ultimate", StringComparison.OrdinalIgnoreCase))
            {
                _savedPowerPlanGuid = guid;
                if (HealthAuditService.SetPowerPlan("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c"))
                    _lastActions.Add("Power Plan → High Performance");
            }
        }

        if (_config.BoostGamePriority)
        {
            try
            {
                proc.PriorityClass = ProcessPriorityClass.High;
                _lastActions.Add($"Priority → High ({_activeExeName})");
            }
            catch { }
        }

        // Every game defaults to Stock unless a specific Per-Game GPU Profile is assigned!
        var perGameEntry = _store.Settings.PerGameProfiles.FirstOrDefault(kv =>
            kv.Key.Equals(_activeExeName, StringComparison.OrdinalIgnoreCase) ||
            StripExe(kv.Key).Equals(StripExe(_activeExeName), StringComparison.OrdinalIgnoreCase));
        string profileId = !string.IsNullOrWhiteSpace(perGameEntry.Value) ? perGameEntry.Value : "stock";

        string profLabel = "Stock";
        if (!string.IsNullOrWhiteSpace(profileId))
        {
            var custom = _store.Settings.CustomProfiles.FirstOrDefault(c =>
                c.Id.Equals(profileId, StringComparison.OrdinalIgnoreCase));
            if (custom != null)
            {
                var cRes = _nvml.ApplyUndervolt(
                    custom.CoreVfOffsetMhz,
                    custom.MaxClockMhz,
                    custom.PowerLimitW > 0 ? custom.PowerLimitW : null,
                    custom.MemVfOffsetMhz);
                if (cRes.Ok)
                {
                    _appliedGpuProfile = true;
                    _activeProfileId = custom.Id;
                    _activeProfileLabel = custom.Name;
                    profLabel = custom.Name;
                    _lastActions.Add($"GPU Profile → {custom.Name}");
                    _onProfileApplied?.Invoke(custom.Id);
                }
            }
            else
            {
                string norm = NvmlService.NormalizeProfileId(profileId);
                var res = _nvml.ApplyUnifiedProfile(norm);
                if (res.Ok)
                {
                    _appliedGpuProfile = true;
                    _activeProfileId = norm;
                    _activeProfileLabel = NvmlService.GetProfileDisplayName(norm);
                    profLabel = _activeProfileLabel;
                    _lastActions.Add($"GPU Profile → {profLabel}");
                    _onProfileApplied?.Invoke(norm);
                }
            }
        }

        // Per-Game Extras: Fan Curve Preset & Driver FPS Cap (auto-reverted on game exit)
        var extraEntry = _store.Settings.PerGameExtras.FirstOrDefault(kv =>
            kv.Key.Equals(_activeExeName, StringComparison.OrdinalIgnoreCase) ||
            StripExe(kv.Key).Equals(StripExe(_activeExeName), StringComparison.OrdinalIgnoreCase));
        if (extraEntry.Value != null)
        {
            var ex = extraEntry.Value;
            if (!string.IsNullOrWhiteSpace(ex.FanPreset))
            {
                _savedFanCurve = new FanCurveConfig
                {
                    Enabled = _nvml.FanCurve.Enabled,
                    TempLowC = _nvml.FanCurve.TempLowC,
                    FanLowPct = _nvml.FanCurve.FanLowPct,
                    TempMidC = _nvml.FanCurve.TempMidC,
                    FanMidPct = _nvml.FanCurve.FanMidPct,
                    TempHighC = _nvml.FanCurve.TempHighC,
                    FanHighPct = _nvml.FanCurve.FanHighPct,
                };
                ApplyGpuFanPreset(ex.FanPreset);
                _appliedFanPreset = true;
                _lastActions.Add($"Fans → {ex.FanPreset}");
            }
            if (ex.FpsCap > 0)
            {
                if (_nvidiaDrs is { IsAvailable: true })
                {
                    _savedFpsCap = _nvidiaDrs.ReadStatus().FrameRateLimitFps;
                    var capRes = _nvidiaDrs.SetExactFpsCap((uint)ex.FpsCap);
                    if (capRes.Ok)
                    {
                        _appliedFpsCap = true;
                        _lastActions.Add($"FPS Cap → {ex.FpsCap}");
                    }
                }
                else if (!_nvml.IsNvidia)
                {
                    var capRes = _nvml.SetVendorDriverFpsCap(ex.FpsCap);
                    if (capRes.Ok)
                    {
                        _appliedFpsCap = true;
                        _savedFpsCap = 0;
                        _lastActions.Add($"FPS Cap → {ex.FpsCap}");
                    }
                }
            }
            if (LosslessScalingService.IsActiveMode(ex.LsfgMode) &&
                _config.AutoLaunchLosslessScaling &&
                _losslessScaling != null)
            {
                bool wasRunning = LosslessScalingService.IsProcessRunning();
                var lsRes = _losslessScaling.EnsureRunningMinimized();
                if (lsRes.Ok)
                {
                    if (!wasRunning) _autoLaunchedLsfg = true;
                    _lastActions.Add($"LSFG ({ex.LsfgMode.ToUpperInvariant()}) → Tray Active");
                }
            }
        }

        if (_config.AutoShowCornerHud)
        {
            _autoShowedHud = true;
            _setCornerHud(true);
            _lastActions.Add("Corner HUD → Shown");
        }

        _sessionLogger.StartSession(_activeGameName ?? "Game", profLabel);
        GameSessionStarted?.Invoke(_activeGameName ?? "");

        StateChanged?.Invoke();
    }

    private void RevertSession()
    {
        string endedGame = _activeGameName ?? "";
        string endedProfileId = _activeProfileId;
        string endedProfileLabel = _activeProfileLabel;
        int durSec = _sessionStartedUtc > DateTime.MinValue
            ? Math.Max(1, (int)(DateTime.UtcNow - _sessionStartedUtc).TotalSeconds)
            : 0;
        bool abnormalExit = false;
        if (_watchedProcess != null)
        {
            try
            {
                if (_watchedProcess.HasExited)
                {
                    int code = _watchedProcess.ExitCode;
                    // Common Windows crash / access-violation / DXGI abort exit codes (non-zero & not normal close)
                    abnormalExit = code != 0 && code != 1;
                }
            }
            catch { }
            try { _watchedProcess.Dispose(); } catch { }
            _watchedProcess = null;
        }

        _sessionLogger.StopSession();
        _activeExeName = null;
        _activeGameName = null;
        _activePid = 0;
        _lastActions.Clear();

        if (!string.IsNullOrWhiteSpace(endedGame) && durSec > 0)
            GameSessionEnded?.Invoke(endedGame, endedProfileId, endedProfileLabel, durSec, abnormalExit);

        if (!string.IsNullOrEmpty(_savedPowerPlanGuid))
        {
            HealthAuditService.SetPowerPlan(_savedPowerPlanGuid);
            _lastActions.Add("Power Plan → Reverted");
            _savedPowerPlanGuid = null;
        }

        if (_appliedGpuProfile)
        {
            _nvml.ResetToStock();
            _lastActions.Add("GPU Tuning → Restored Stock");
            _appliedGpuProfile = false;
            _onProfileApplied?.Invoke("stock");
        }

        if (_appliedFanPreset && _savedFanCurve != null)
        {
            _nvml.FanCurve.TempLowC = _savedFanCurve.TempLowC;
            _nvml.FanCurve.FanLowPct = _savedFanCurve.FanLowPct;
            _nvml.FanCurve.TempMidC = _savedFanCurve.TempMidC;
            _nvml.FanCurve.FanMidPct = _savedFanCurve.FanMidPct;
            _nvml.FanCurve.TempHighC = _savedFanCurve.TempHighC;
            _nvml.FanCurve.FanHighPct = _savedFanCurve.FanHighPct;
            _nvml.SetFanCurveEnabled(_savedFanCurve.Enabled);
            _lastActions.Add("Fans → Restored");
            _appliedFanPreset = false;
            _savedFanCurve = null;
        }

        if (_appliedFpsCap)
        {
            if (_nvidiaDrs is { IsAvailable: true })
            {
                _nvidiaDrs.SetExactFpsCap(_savedFpsCap);
                _lastActions.Add(_savedFpsCap > 0 ? $"FPS Cap → {_savedFpsCap}" : "FPS Cap → Restored");
            }
            else if (!_nvml.IsNvidia)
            {
                _nvml.SetVendorDriverFpsCap(0);
                _lastActions.Add("FPS Cap → Restored");
            }
            _appliedFpsCap = false;
            _savedFpsCap = 0;
        }

        if (_autoLaunchedLsfg)
        {
            if (_losslessScaling != null && !_losslessScaling.GetStatus().Enabled)
            {
                _losslessScaling.StopRunningInstances();
                _lastActions.Add("LSFG Tray → Stopped");
            }
            _autoLaunchedLsfg = false;
        }

        if (_autoShowedHud)
        {
            _setCornerHud(false);
            _lastActions.Add("Corner HUD → Hidden");
            _autoShowedHud = false;
        }

        StateChanged?.Invoke();
    }

    private void ApplyGpuFanPreset(string preset)
    {
        switch (preset.Trim().ToLowerInvariant())
        {
            case "auto":
                _nvml.SetFanCurveEnabled(false);
                break;
            case "silent":
                _nvml.FanCurve.FanLowPct = 30; _nvml.FanCurve.FanMidPct = 50; _nvml.FanCurve.FanHighPct = 75;
                _nvml.SetFanCurveEnabled(true);
                break;
            case "balanced":
                _nvml.FanCurve.FanLowPct = 35; _nvml.FanCurve.FanMidPct = 60; _nvml.FanCurve.FanHighPct = 85;
                _nvml.SetFanCurveEnabled(true);
                break;
            case "cool":
                _nvml.FanCurve.FanLowPct = 45; _nvml.FanCurve.FanMidPct = 75; _nvml.FanCurve.FanHighPct = 95;
                _nvml.SetFanCurveEnabled(true);
                break;
        }
    }

    private static string StripExe(string name)
    {
        var n = name.Trim();
        return n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n[..^4] : n;
    }

    public void Dispose()
    {
        StopWatcher();
    }
}
