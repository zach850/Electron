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
    private readonly Action<bool> _setCornerHud;
    private readonly HashSet<string> _watchedExes = new(StringComparer.OrdinalIgnoreCase);

    private Timer? _timer;
    private FocusModeConfig _config;
    private string? _activeGameName;
    private string? _activeExeName;
    private string? _savedPowerPlanGuid;
    private bool _appliedGpuProfile;
    private bool _autoShowedHud;
    private readonly List<string> _lastActions = new();

    public event Action? StateChanged;

    public bool IsSessionActive => !string.IsNullOrEmpty(_activeExeName);
    public string? ActiveGameName => _activeGameName;
    public IReadOnlyList<string> LastActions => _lastActions;

    public FocusModeService(NvmlService nvml, SettingsStore store, SessionLoggerService sessionLogger, FocusModeConfig config, Action<bool> setCornerHud)
    {
        _nvml = nvml;
        _store = store;
        _sessionLogger = sessionLogger;
        _config = config;
        _setCornerHud = setCornerHud;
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
        _timer = new Timer(_ => Tick(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(6));
    }

    public void StopWatcher()
    {
        _timer?.Dispose();
        _timer = null;
        if (IsSessionActive) RevertSession();
    }

    private void Tick()
    {
        if (!_config.Enabled) return;

        List<string> targets;
        lock (_watchedExes) targets = _watchedExes.ToList();
        if (targets.Count == 0) return;

        Process? matched = null;
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                if (targets.Contains(p.ProcessName, StringComparer.OrdinalIgnoreCase))
                {
                    matched = p;
                    break;
                }
                p.Dispose();
            }
        }
        catch { }

        if (matched != null && !IsSessionActive)
        {
            EngageSession(matched);
            matched.Dispose();
        }
        else if (matched == null && IsSessionActive)
        {
            RevertSession();
        }
        else
        {
            matched?.Dispose();
        }
    }

    private void EngageSession(Process proc)
    {
        _activeExeName = proc.ProcessName + ".exe";
        _activeGameName = proc.ProcessName;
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

        // Per-Game assigned GPU profile overrides the global Focus Mode default!
        string profileId = _config.AutoGpuProfileId;
        if (_store.Settings.PerGameProfiles.TryGetValue(_activeExeName, out var perGame) &&
            !string.IsNullOrWhiteSpace(perGame))
        {
            profileId = perGame;
        }

        if (!string.IsNullOrWhiteSpace(profileId))
        {
            string norm = NvmlService.NormalizeProfileId(profileId);
            var res = _nvml.ApplyUnifiedProfile(norm);
            if (res.Ok)
            {
                _appliedGpuProfile = true;
                _lastActions.Add($"GPU Profile → {NvmlService.GetProfileDisplayName(norm)}");
            }
        }

        if (_config.AutoShowCornerHud)
        {
            _autoShowedHud = true;
            _setCornerHud(true);
            _lastActions.Add("Corner HUD → Shown");
        }

        string profLabel = string.IsNullOrEmpty(profileId) ? "Stock" : NvmlService.GetProfileDisplayName(profileId);
        _sessionLogger.StartSession(_activeGameName ?? "Game", profLabel);

        StateChanged?.Invoke();
    }

    private void RevertSession()
    {
        _sessionLogger.StopSession();
        _activeExeName = null;
        _activeGameName = null;
        _lastActions.Clear();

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
        }

        if (_autoShowedHud)
        {
            _setCornerHud(false);
            _lastActions.Add("Corner HUD → Hidden");
            _autoShowedHud = false;
        }

        StateChanged?.Invoke();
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
