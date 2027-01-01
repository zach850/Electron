using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ElectronLinux.Models;

namespace ElectronLinux.Services;

/// <summary>
/// Lightweight Linux per-game GPU profile auto-switcher via /proc cmdline matching.
/// Works for both native Linux titles AND Windows games running under Steam Proton / Wine!
/// Every game defaults cleanly to Stock unless customized on the Games tab.
/// </summary>
public sealed class LinuxPerGameProfileService
{
    public const int ProvenThresholdMinutes = 30;

    public sealed class LinuxSilentCrashPrompt
    {
        public string GameName { get; init; } = "";
        public string ProfileId { get; init; } = "";
        public string ProfileLabel { get; init; } = "";
        public int OldCoreVf { get; init; }
        public int SuggestedCoreVf { get; init; }
        public string Reason { get; init; } = "";
    }

    private readonly LinuxGpuService _gpu;
    private readonly object _sessionLock = new();
    private readonly LinuxSettingsStore _store;
    private readonly Action<string>? _onProfileApplied;
    private readonly LinuxLsfgService? _lsfg;

    private List<LinuxGameInfo> _games = new();
    private volatile string? _activeGameKey;
    private volatile string? _activeGameName;
    private volatile string? _activeProfileId;
    private string _preGameProfileId = "stock";
    private bool _appliedFanPreset;
    private FanCurveConfig? _savedFanCurve;
    private bool _appliedLsfgOverride;
    private int _savedLsfgMultiplier;
    private (string Game, string ProfileId, string ProfileLabel, int CoreVf, DateTime ExitedAtUtc)? _recentUnprovenExit;

    // Lightweight Post-Match Telemetry Card accumulator (zero extra timers!)
    private DateTime _sessionStartedAt;
    private readonly List<(double Fps, double Watts, int TempC, int ClockMhz, bool Hitch)> _sessionSamples = new();

    public bool IsSessionActive => !string.IsNullOrEmpty(_activeGameKey);
    public string? ActiveGameName => _activeGameName;
    public string? ActiveProfileId => _activeProfileId;
    public LinuxSilentCrashPrompt? PendingSilentCrashPrompt { get; private set; }

    public event Action<string>? ProfileAutoApplied;
    public event Action? ActiveGameChanged;
    public event Action? SessionsChanged;
    public event Action<LinuxSilentCrashPrompt?>? SilentCrashPromptChanged;

    public LinuxPerGameProfileService(LinuxGpuService gpu, LinuxSettingsStore store, Action<string>? onProfileApplied = null, LinuxLsfgService? lsfg = null)
    {
        _gpu = gpu;
        _store = store;
        _onProfileApplied = onProfileApplied;
        _lsfg = lsfg;
    }

    public void UpdateGames(List<LinuxGameInfo> games) => _games = games ?? new();

    public static string GetGameKey(LinuxGameInfo game) =>
        !string.IsNullOrWhiteSpace(game.AppId) ? $"steam:{game.AppId}" : game.Name;

    public string GetAssignedProfileId(LinuxGameInfo game)
    {
        string key = GetGameKey(game);
        if (_store.Settings.PerGameProfiles.TryGetValue(key, out var prof) && !string.IsNullOrWhiteSpace(prof))
        {
            // Guard against orphaned deleted custom profile IDs
            if (prof.StartsWith("custom-", StringComparison.OrdinalIgnoreCase) &&
                !_store.Settings.CustomProfiles.Any(c => c.Id.Equals(prof, StringComparison.OrdinalIgnoreCase)))
                return "stock";
            return prof;
        }
        return "stock";
    }

    public void SetAssignedProfileId(LinuxGameInfo game, string profileId)
    {
        string key = GetGameKey(game);
        if (string.IsNullOrWhiteSpace(profileId) || profileId.Equals("stock", StringComparison.OrdinalIgnoreCase))
            _store.Settings.PerGameProfiles.Remove(key);
        else
            _store.Settings.PerGameProfiles[key] = profileId;
        _store.Save();
    }

    public LinuxPerGameExtraSettings GetExtras(LinuxGameInfo game)
    {
        string key = GetGameKey(game);
        return _store.Settings.PerGameExtras.TryGetValue(key, out var ex) && ex != null
            ? ex
            : new LinuxPerGameExtraSettings();
    }

    public void SetExtras(LinuxGameInfo game, LinuxPerGameExtraSettings extras)
    {
        string key = GetGameKey(game);
        if (!extras.HasAnyOverride)
            _store.Settings.PerGameExtras.Remove(key);
        else
            _store.Settings.PerGameExtras[key] = extras;
        _store.Save();

        // If this game is currently playing, apply Fan Preset & LSFG multiplier live while keeping saved pre-game values for exit revert
        lock (_sessionLock)
        {
            if (IsSessionActive && string.Equals(_activeGameKey, key, StringComparison.OrdinalIgnoreCase))
            {
                if (CanControlHardware())
                {
                    if (!string.IsNullOrWhiteSpace(extras.FanPreset))
                    {
                        if (!_appliedFanPreset)
                            _savedFanCurve = SnapshotGpuFanCurve();
                        ApplyGpuFanPreset(extras.FanPreset);
                        _appliedFanPreset = true;
                    }
                    else if (_appliedFanPreset && _savedFanCurve != null)
                    {
                        RestoreSavedGpuFanCurve();
                    }
                }

                if (_lsfg != null)
                {
                    int lsMult = LinuxLsfgService.ParseMultiplier(extras.LsfgMode);
                    if (lsMult >= 1)
                    {
                        var lsSt = _lsfg.GetStatus();
                        if (lsSt.Installed)
                        {
                            if (!_appliedLsfgOverride) _savedLsfgMultiplier = lsSt.Multiplier;
                            if (_lsfg.UpdateSettings(multiplier: lsMult).Ok)
                                _appliedLsfgOverride = true;
                        }
                    }
                    else if (_appliedLsfgOverride)
                    {
                        _lsfg.UpdateSettings(multiplier: Math.Clamp(_savedLsfgMultiplier, 1, 4));
                        _appliedLsfgOverride = false;
                        _savedLsfgMultiplier = 0;
                    }
                }

                ActiveGameChanged?.Invoke();
            }
        }
    }

    public void RecordSessionSample(LinuxTelemetrySnapshot snap, double liveFps = 0)
    {
        if (snap.GpuLoadPercent < 25) return;
        lock (_sessionLock)
        {
            if (!IsSessionActive) return;
            bool hitch = _sessionSamples.Count >= 5 && snap.CoreClockMhz > 0 &&
                         snap.CoreClockMhz <= _sessionSamples[^1].ClockMhz - 180;
            _sessionSamples.Add((liveFps, snap.PowerDrawW, snap.TempC, snap.CoreClockMhz, hitch));
            if (_sessionSamples.Count > 14400) _sessionSamples.RemoveAt(0);
        }
    }

    private static readonly string[] IgnoredCmdlineTokens =
    {
        "CrashReportClient", "UnrealCEFSubProcess", "steamwebhelper", "GameOverlayUI", "wineserver", "xdg-open",
        "onedrive", "dropbox", "icloud", "nextcloud", "syncthing", "obsidian", "slack", "discord", "spotify",
    };

    /// <summary>
    /// Returns true if a /proc/[pid]/stat line indicates a Zombie ('Z') or Dead ('X'/'x') process.
    /// </summary>
    public static bool IsZombieStat(string? statContent)
    {
        if (string.IsNullOrWhiteSpace(statContent)) return false;
        int closeParen = statContent.LastIndexOf(')');
        if (closeParen < 0 || closeParen + 2 >= statContent.Length) return false;
        char state = statContent[closeParen + 2];
        return state is 'Z' or 'X' or 'x';
    }

    /// <summary>
    /// Matches a running process cmdline (native or Proton/Wine) against configured per-game profiles.
    /// </summary>
    public LinuxGameInfo? MatchCmdlineToCustomizedGame(string cmdline, string? cwdPath = null)
    {
        if ((string.IsNullOrWhiteSpace(cmdline) && string.IsNullOrWhiteSpace(cwdPath)) ||
            (_store.Settings.PerGameProfiles.Count == 0 && _store.Settings.PerGameExtras.Count == 0))
            return null;

        string normCmd = (cmdline ?? "").Replace('\\', '/');
        string normCwd = (cwdPath ?? "").Replace('\\', '/');

        foreach (var tok in IgnoredCmdlineTokens)
        {
            if (normCmd.Contains(tok, StringComparison.OrdinalIgnoreCase))
                return null;
        }

        foreach (var g in _games)
        {
            string assigned = GetAssignedProfileId(g);
            bool hasExtra = GetExtras(g).HasAnyOverride;
            if (assigned.Equals("stock", StringComparison.OrdinalIgnoreCase) && !hasExtra) continue;

            string normInstall = (g.InstallDir ?? "").Replace('\\', '/').TrimEnd('/');
            if (!string.IsNullOrWhiteSpace(normInstall))
            {
                if (normCmd.Contains(normInstall, StringComparison.OrdinalIgnoreCase))
                    return g;
                if (!string.IsNullOrWhiteSpace(normCwd) &&
                    normCwd.StartsWith(normInstall, StringComparison.OrdinalIgnoreCase))
                    return g;
            }

            // Require path-separator boundaries so games like "Portal", "Control", "Rust" never false-match
            // system binaries like xdg-desktop-portal, gnome-control-center, or rust-analyzer.
            string dirName = Path.GetFileName(normInstall);
            if (dirName.Length >= 4 &&
                (normCmd.Contains($"/{dirName}/", StringComparison.OrdinalIgnoreCase) ||
                 normCmd.EndsWith($"/{dirName}", StringComparison.OrdinalIgnoreCase)))
                return g;
        }
        return null;
    }

    /// <summary>
    /// Polls /proc/[pid]/cmdline cheaply only when at least one game has a custom profile assigned.
    /// </summary>
    public void PollTick()
    {
        if (!OperatingSystem.IsLinux()) return;
        if (_store.Settings.PerGameProfiles.Count == 0 && _store.Settings.PerGameExtras.Count == 0 && !IsSessionActive) return;

        LinuxGameInfo? matched = null;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories("/proc"))
            {
                string pidStr = Path.GetFileName(dir);
                if (pidStr.Length == 0 || !char.IsDigit(pidStr[0])) continue;
                string cmdFile = Path.Combine(dir, "cmdline");
                try
                {
                    if (!File.Exists(cmdFile)) continue;
                    string raw = File.ReadAllText(cmdFile).Replace('\0', ' ');
                    if (raw.Length < 4) continue;
                    string? cwd = null;
                    try
                    {
                        var cwdInfo = new FileInfo(Path.Combine(dir, "cwd"));
                        cwd = cwdInfo.LinkTarget;
                    }
                    catch { }
                    var hit = MatchCmdlineToCustomizedGame(raw, cwd);
                    if (hit != null)
                    {
                        string statFile = Path.Combine(dir, "stat");
                        if (File.Exists(statFile) && IsZombieStat(File.ReadAllText(statFile)))
                            continue;
                        matched = hit;
                        break;
                    }
                }
                catch { }
            }
        }
        catch { }

        bool notifyChanged = false;
        lock (_sessionLock)
        {
            if (matched != null)
            {
                string key = GetGameKey(matched);
                if (_activeGameKey != key)
                {
                    if (IsSessionActive)
                    {
                        // Finalize previous Game A session & revert its overrides before switching directly to Game B
                        int prevDurSec = Math.Max(1, (int)(DateTime.Now - _sessionStartedAt).TotalSeconds);
                        string prevName = _activeGameName ?? "";
                        string prevProf = _activeProfileId ?? "stock";
                        SaveCompletedSessionLocked();
                        RecordSessionStability(prevName, prevProf, prevDurSec);
                        RestoreSavedGpuFanCurve();
                        RestoreSavedLsfg();
                    }
                    else
                    {
                        _preGameProfileId = _store.Settings.ActiveProfileId;
                    }

                    string targetProf = GetAssignedProfileId(matched);
                    ApplyProfileById(targetProf);

                    var ex = GetExtras(matched);
                    if (!string.IsNullOrWhiteSpace(ex.FanPreset) && CanControlHardware())
                    {
                        if (!_appliedFanPreset)
                            _savedFanCurve = SnapshotGpuFanCurve();
                        ApplyGpuFanPreset(ex.FanPreset);
                        _appliedFanPreset = true;
                    }
                    int lsMult = LinuxLsfgService.ParseMultiplier(ex.LsfgMode);
                    if (lsMult >= 1 && _lsfg != null)
                    {
                        var lsSt = _lsfg.GetStatus();
                        if (lsSt.Installed)
                        {
                            if (!_appliedLsfgOverride) _savedLsfgMultiplier = lsSt.Multiplier;
                            if (_lsfg.UpdateSettings(multiplier: lsMult).Ok)
                                _appliedLsfgOverride = true;
                        }
                    }

                    _activeGameKey = key;
                    _activeGameName = matched.Name;
                    _activeProfileId = targetProf;
                    _sessionStartedAt = DateTime.Now;
                    _sessionSamples.Clear();
                    CheckQuickRelaunchSilentCrash(matched.Name);
                    notifyChanged = true;
                }
            }
            else if (IsSessionActive)
            {
                int endedDurSec = Math.Max(1, (int)(DateTime.Now - _sessionStartedAt).TotalSeconds);
                string endedName = _activeGameName ?? "";
                string endedProf = _activeProfileId ?? "stock";
                SaveCompletedSessionLocked();
                RecordSessionStability(endedName, endedProf, endedDurSec);
                // Game exited -> cleanly revert to pre-game profile, fan curve & LSFG
                ApplyProfileById(_preGameProfileId);
                RestoreSavedGpuFanCurve();
                RestoreSavedLsfg();
                _activeGameKey = null;
                _activeGameName = null;
                _activeProfileId = null;
                notifyChanged = true;
            }
        }
        if (notifyChanged)
            ActiveGameChanged?.Invoke();
    }

    public static string ProvenKey(string gameName, string profileId) =>
        $"{LinuxProfileDiffService.CanonicalizeGameName(gameName)}|{profileId.Trim().ToLowerInvariant()}";

    public int GetProvenMinutes(string? gameName, string? profileId)
    {
        if (string.IsNullOrWhiteSpace(gameName) || string.IsNullOrWhiteSpace(profileId)) return 0;
        return _store.Settings.AdaptiveGuard.PerGameProvenMinutes.TryGetValue(ProvenKey(gameName, profileId), out int m) ? m : 0;
    }

    public bool IsProfileProven(string? gameName, string? profileId) =>
        GetProvenMinutes(gameName, profileId) >= ProvenThresholdMinutes;

    public int GetEffectiveSafeVfCeiling(string? gameName = null)
    {
        var guard = _store.Settings.AdaptiveGuard;
        int globalCap = guard.LearnedSafeMaxVfOffsetMhz;
        int gameCap = 0;
        if (!string.IsNullOrWhiteSpace(gameName))
        {
            string canon = LinuxProfileDiffService.CanonicalizeGameName(gameName);
            if (!string.IsNullOrWhiteSpace(canon))
                guard.PerGameSafeMaxVfOffsetMhz.TryGetValue(canon, out gameCap);
        }
        if (globalCap != 0 && gameCap != 0)
            return Math.Abs(gameCap) < Math.Abs(globalCap) ? gameCap : globalCap;
        return gameCap != 0 ? gameCap : globalCap;
    }

    private void CheckQuickRelaunchSilentCrash(string gameName)
    {
        if (!_store.Settings.AdaptiveGuard.Enabled || _recentUnprovenExit == null) return;
        string canon = LinuxProfileDiffService.CanonicalizeGameName(gameName);
        var prev = _recentUnprovenExit.Value;
        if (prev.Game.Equals(canon, StringComparison.OrdinalIgnoreCase) &&
            (DateTime.UtcNow - prev.ExitedAtUtc).TotalSeconds <= 180)
        {
            _recentUnprovenExit = null;
            bool isAmd = _gpu.Vendor.Equals("AMD", StringComparison.OrdinalIgnoreCase);
            int suggested = isAmd ? Math.Min(0, prev.CoreVf + 10) : Math.Max(0, prev.CoreVf - 15);
            PendingSilentCrashPrompt = new LinuxSilentCrashPrompt
            {
                GameName = canon,
                ProfileId = prev.ProfileId,
                ProfileLabel = prev.ProfileLabel,
                OldCoreVf = prev.CoreVf,
                SuggestedCoreVf = suggested,
                Reason = "Quick relaunch after short match on unproven undervolt",
            };
            SilentCrashPromptChanged?.Invoke(PendingSilentCrashPrompt);
        }
    }

    public void RecordSessionStability(string gameName, string profileId, int durationSeconds, bool abnormalExit = false)
    {
        string canon = LinuxProfileDiffService.CanonicalizeGameName(gameName);
        if (string.IsNullOrWhiteSpace(canon)) return;
        int mins = durationSeconds / 60;
        if (!abnormalExit && mins >= 5)
        {
            string key = ProvenKey(canon, profileId);
            var map = _store.Settings.AdaptiveGuard.PerGameProvenMinutes;
            map[key] = (map.TryGetValue(key, out int prev) ? prev : 0) + mins;
            _store.Save();
        }

        if (!_store.Settings.AdaptiveGuard.Enabled) return;
        var custom = _store.Settings.CustomProfiles.FirstOrDefault(c => c.Id.Equals(profileId, StringComparison.OrdinalIgnoreCase));
        int coreVf = custom?.CoreVfOffsetMhz ?? 0;
        if (coreVf == 0) return;

        string label = custom?.Name ?? profileId;
        if (abnormalExit && durationSeconds >= 20)
        {
            bool isAmd = _gpu.Vendor.Equals("AMD", StringComparison.OrdinalIgnoreCase);
            PendingSilentCrashPrompt = new LinuxSilentCrashPrompt
            {
                GameName = canon,
                ProfileId = profileId,
                ProfileLabel = label,
                OldCoreVf = coreVf,
                SuggestedCoreVf = isAmd ? Math.Min(0, coreVf + 10) : Math.Max(0, coreVf - 15),
                Reason = "Game exited unexpectedly while running unproven undervolt",
            };
            SilentCrashPromptChanged?.Invoke(PendingSilentCrashPrompt);
        }
        else if (!abnormalExit && durationSeconds is >= 60 and <= 1200 && !IsProfileProven(canon, profileId))
        {
            _recentUnprovenExit = (canon, profileId, label, coreVf, DateTime.UtcNow);
        }
    }

    public void DismissSilentCrashPrompt()
    {
        PendingSilentCrashPrompt = null;
        SilentCrashPromptChanged?.Invoke(null);
    }

    public (bool Ok, string Message) ApplyManualGameStepBack(LinuxSilentCrashPrompt? prompt = null)
    {
        var p = prompt ?? PendingSilentCrashPrompt;
        if (p == null) return (false, "No pending crash prompt.");

        string canon = LinuxProfileDiffService.CanonicalizeGameName(p.GameName);
        var guard = _store.Settings.AdaptiveGuard;
        if (!string.IsNullOrWhiteSpace(canon))
            guard.PerGameSafeMaxVfOffsetMhz[canon] = p.SuggestedCoreVf;

        var custom = _store.Settings.CustomProfiles.FirstOrDefault(c => c.Id.Equals(p.ProfileId, StringComparison.OrdinalIgnoreCase));
        if (custom != null) custom.CoreVfOffsetMhz = p.SuggestedCoreVf;

        guard.TotalAutoAdjustments++;
        bool isAmd = _gpu.Vendor.Equals("AMD", StringComparison.OrdinalIgnoreCase);
        string unit = isAmd ? "mV" : "MHz";
        string note = $"Stepped back {canon} ({p.ProfileLabel}): {p.OldCoreVf:+#;-#;0}→{p.SuggestedCoreVf:+#;-#;0} {unit}.";
        guard.LastAdjustmentNote = $"{DateTime.Now:MMM d, h:mm tt} — {note}";
        _store.Save();

        if (!string.IsNullOrWhiteSpace(_activeGameName) &&
            LinuxProfileDiffService.CanonicalizeGameName(_activeGameName).Equals(canon, StringComparison.OrdinalIgnoreCase))
            ApplyProfileById(p.ProfileId);

        PendingSilentCrashPrompt = null;
        SilentCrashPromptChanged?.Invoke(null);
        return (true, note);
    }

    private void SaveCompletedSessionLocked()
    {
        if (_sessionSamples.Count < 10 || string.IsNullOrWhiteSpace(_activeGameName))
        {
            _sessionSamples.Clear();
            return;
        }
        int dur = Math.Max(1, (int)(DateTime.Now - _sessionStartedAt).TotalSeconds);
        const int bins = 24;
        int n = _sessionSamples.Count;
        int bCount = Math.Min(bins, n);
        bool hasFps = _sessionSamples.Any(s => s.Fps > 0);
        var spark = new List<int>(bCount);
        var hitchBins = new HashSet<int>();
        for (int b = 0; b < bCount; b++)
        {
            int st = (b * n) / bCount;
            int en = Math.Max(st + 1, ((b + 1) * n) / bCount);
            double sum = 0; int cnt = 0;
            for (int i = st; i < en && i < n; i++)
            {
                double val = hasFps ? _sessionSamples[i].Fps : _sessionSamples[i].ClockMhz;
                if (val > 0) { sum += val; cnt++; }
                if (_sessionSamples[i].Hitch) hitchBins.Add(b);
            }
            spark.Add(cnt > 0 ? (int)Math.Round(sum / cnt) : (spark.Count > 0 ? spark[^1] : 0));
        }

        int hitches = _sessionSamples.Count(s => s.Hitch);
        var rec = new LinuxGameSessionRecord
        {
            GameName = _activeGameName!,
            GpuProfile = _activeProfileId ?? "stock",
            StartedAt = _sessionStartedAt,
            EndedAt = DateTime.Now,
            DurationSeconds = dur,
            AvgFps = hasFps ? Math.Round(_sessionSamples.Where(s => s.Fps > 0).Average(s => s.Fps), 1) : 0,
            AvgPowerW = Math.Round(_sessionSamples.Average(s => s.Watts), 1),
            AvgTempC = Math.Round(_sessionSamples.Average(s => s.TempC), 1),
            MaxTempC = _sessionSamples.Max(s => s.TempC),
            AvgClockMhz = (int)Math.Round(_sessionSamples.Average(s => s.ClockMhz)),
            HitchCount = hitches,
            StutterSummary = hitches == 0 ? "Smooth · 0 dips" : $"{hitches} clock dips",
            FpsSparkline = spark,
            HitchBuckets = hitchBins.OrderBy(x => x).ToList(),
        };
        _store.Settings.RecentSessions.Insert(0, rec);
        if (_store.Settings.RecentSessions.Count > 20)
            _store.Settings.RecentSessions.RemoveRange(20, _store.Settings.RecentSessions.Count - 20);
        _store.Save();
        _sessionSamples.Clear();
        SessionsChanged?.Invoke();
    }

    private static bool CanControlHardware() => LinuxEnvironment.IsRoot() || LinuxDaemonClient.IsAvailable();

    private FanCurveConfig SnapshotGpuFanCurve() => new()
    {
        Enabled = _gpu.FanCurve.Enabled,
        TempLowC = _gpu.FanCurve.TempLowC,
        FanLowPct = _gpu.FanCurve.FanLowPct,
        TempMidC = _gpu.FanCurve.TempMidC,
        FanMidPct = _gpu.FanCurve.FanMidPct,
        TempHighC = _gpu.FanCurve.TempHighC,
        FanHighPct = _gpu.FanCurve.FanHighPct,
        HysteresisC = _gpu.FanCurve.HysteresisC,
        RampDelaySeconds = _gpu.FanCurve.RampDelaySeconds,
    };

    private void RestoreSavedGpuFanCurve()
    {
        if (!_appliedFanPreset || _savedFanCurve == null || !CanControlHardware()) return;
        _gpu.FanCurve.TempLowC = _savedFanCurve.TempLowC;
        _gpu.FanCurve.FanLowPct = _savedFanCurve.FanLowPct;
        _gpu.FanCurve.TempMidC = _savedFanCurve.TempMidC;
        _gpu.FanCurve.FanMidPct = _savedFanCurve.FanMidPct;
        _gpu.FanCurve.TempHighC = _savedFanCurve.TempHighC;
        _gpu.FanCurve.FanHighPct = _savedFanCurve.FanHighPct;
        _gpu.FanCurve.HysteresisC = _savedFanCurve.HysteresisC;
        _gpu.FanCurve.RampDelaySeconds = _savedFanCurve.RampDelaySeconds;
        _gpu.SetFanCurveEnabled(_savedFanCurve.Enabled);
        _appliedFanPreset = false;
        _savedFanCurve = null;
    }

    private void RestoreSavedLsfg()
    {
        if (!_appliedLsfgOverride || _lsfg == null) return;
        _lsfg.UpdateSettings(multiplier: Math.Clamp(_savedLsfgMultiplier, 1, 4));
        _appliedLsfgOverride = false;
        _savedLsfgMultiplier = 0;
    }

    private void ApplyGpuFanPreset(string preset)
    {
        switch (preset.Trim().ToLowerInvariant())
        {
            case "auto":
                _gpu.SetFanCurveEnabled(false);
                break;
            case "silent":
                _gpu.FanCurve.FanLowPct = 30; _gpu.FanCurve.FanMidPct = 50; _gpu.FanCurve.FanHighPct = 75;
                _gpu.SetFanCurveEnabled(true);
                break;
            case "balanced":
                _gpu.FanCurve.FanLowPct = 35; _gpu.FanCurve.FanMidPct = 60; _gpu.FanCurve.FanHighPct = 85;
                _gpu.SetFanCurveEnabled(true);
                break;
            case "cool":
                _gpu.FanCurve.FanLowPct = 45; _gpu.FanCurve.FanMidPct = 75; _gpu.FanCurve.FanHighPct = 95;
                _gpu.SetFanCurveEnabled(true);
                break;
        }
    }

    private void ApplyProfileById(string profileId)
    {
        if (!CanControlHardware()) return;
        var res = _gpu.ApplyProfile(profileId, _store.Settings.CustomProfiles);
        if (res.Ok)
        {
            _onProfileApplied?.Invoke(profileId);
            ProfileAutoApplied?.Invoke(profileId);
        }
    }
}
