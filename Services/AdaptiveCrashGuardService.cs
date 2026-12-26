using System;
using System.Diagnostics.Eventing.Reader;
using System.Linq;
using ElectronNative.Models;

namespace ElectronNative.Services;

/// <summary>
/// Self-Healing Adaptive Undervolt Crash Guard v2:
/// 1) Listens to the Windows System Event Log in real time (zero polling CPU!) for
///    Display Driver TDR resets (Event ID 4101 — nvlddmkm / amdkmdag / igfx) and
///    NVIDIA driver faults (Event ID 14 / 153).
/// 2) Detects silent driver V/F offset resets on telemetry ticks.
/// 3) Detects non-TDR silent game crashes (abnormal exit code or quick crash-relaunch on an
///    unproven undervolt/custom profile) and prompts 1-click -15 MHz per-game step-back.
/// 4) Tracks per-game safe V/F ceilings &amp; cumulative crash-free Proven minutes (>=30m).
/// </summary>
public sealed class AdaptiveCrashGuardService : IDisposable
{
    public const int ProvenThresholdMinutes = 30;

    public sealed class SilentCrashPrompt
    {
        public string GameName { get; init; } = "";
        public string ProfileId { get; init; } = "";
        public string ProfileLabel { get; init; } = "";
        public int OldCoreVf { get; init; }
        public int SuggestedCoreVf { get; init; }
        public int OldMemOffset { get; init; }
        public int SuggestedMemOffset { get; init; }
        public string Reason { get; init; } = "";
    }

    private readonly SettingsStore _store;
    private readonly NvmlService _nvml;
    private readonly Func<string?> _getActiveGameName;
    private readonly Action<string> _notifyUser;

    private EventLogWatcher? _tdrWatcher;
    private int _expectedCoreVfOffset;
    private int _expectedMaxClock;
    private int _expectedPowerW;
    private int _expectedMemOffset;
    private DateTime _lastAppliedAt = DateTime.MinValue;
    private DateTime _lastAutoBackoffAt = DateTime.MinValue;
    private int _unexpectedZeroStreak;
    private (string Game, string ProfileId, string ProfileLabel, int CoreVf, int MemOff, DateTime ExitedAtUtc)? _recentUnprovenExit;

    public SilentCrashPrompt? PendingSilentCrashPrompt { get; private set; }
    public event Action<string>? GuardAdjusted;
    public event Action<SilentCrashPrompt?>? SilentCrashPromptChanged;

    public AdaptiveCrashGuardService(
        SettingsStore store,
        NvmlService nvml,
        Func<string?> getActiveGameName,
        Action<string> notifyUser)
    {
        _store = store;
        _nvml = nvml;
        _getActiveGameName = getActiveGameName;
        _notifyUser = notifyUser;

        StartEventLogWatcher();
    }

    /// <summary>
    /// Called whenever Electron intentionally applies an undervolt/OC profile so the guard
    /// knows the exact active tuning parameters to back off from if a GPU crash happens.
    /// </summary>
    public void RecordExpectedTuning(int coreVfOffset, int maxClockMhz, int powerW, int memOffset)
    {
        _expectedCoreVfOffset = coreVfOffset;
        _expectedMaxClock = maxClockMhz;
        _expectedPowerW = powerW;
        _expectedMemOffset = memOffset;
        _lastAppliedAt = DateTime.UtcNow;
        _unexpectedZeroStreak = 0;
    }

    public void ClearExpectedTuning()
    {
        _expectedCoreVfOffset = 0;
        _expectedMaxClock = 0;
        _expectedPowerW = 0;
        _expectedMemOffset = 0;
        _unexpectedZeroStreak = 0;
    }

    private void StartEventLogWatcher()
    {
        try
        {
            // Official Windows Display Driver TDR (Event 4101) + NVIDIA / AMD / Intel vendor driver fault events
            const string xpath =
                "*[System[(Provider[@Name='Display'] and EventID=4101) or " +
                "(Provider[@Name='nvlddmkm'] and (EventID=14 or EventID=153)) or " +
                "((Provider[@Name='amdkmdag'] or Provider[@Name='amdwddmg']) and (EventID=4101 or EventID=1 or EventID=14)) or " +
                "((Provider[@Name='igfx'] or Provider[@Name='igdkmdn64'] or Provider[@Name='igdkmdnd64'] or Provider[@Name='xe']) and (EventID=4101 or EventID=14))]]";

            var query = new EventLogQuery("System", PathType.LogName, xpath);
            _tdrWatcher = new EventLogWatcher(query);
            _tdrWatcher.EventRecordWritten += (_, e) =>
            {
                if (e.EventRecord == null) return;
                string provider = e.EventRecord.ProviderName ?? "Display";
                int eventId = e.EventRecord.Id;
                TriggerSmartBackoff($"Windows GPU Driver Reset ({provider} Event {eventId})");
            };
            _tdrWatcher.Enabled = true;
        }
        catch
        {
            // Falls back gracefully to telemetry driver-reset detection
        }
    }

    /// <summary>
    /// Secondary hardware-level detection: if Electron applied a non-zero V/F offset
    /// and the GPU driver suddenly resets it back to 0 MHz on its own (classic silent TDR
    /// after a game crashes), automatically step down and save the safer ceiling!
    /// </summary>
    public void CheckTelemetryForSilentDriverReset(TelemetrySnapshot t)
    {
        if (!_store.Settings.AdaptiveGuard.Enabled) return;
        if (_expectedCoreVfOffset <= 0 || !t.SupportsVfOffset)
        {
            _unexpectedZeroStreak = 0;
            return;
        }

        // Ignore first 5 seconds right after applying a profile
        if ((DateTime.UtcNow - _lastAppliedAt).TotalSeconds < 5) return;

        if (t.CoreVfOffsetMhz == 0)
        {
            _unexpectedZeroStreak++;
            if (_unexpectedZeroStreak >= 2)
            {
                _unexpectedZeroStreak = 0;
                TriggerSmartBackoff("GPU driver unexpectedly reset V/F curve to 0 MHz");
            }
        }
        else
        {
            _unexpectedZeroStreak = 0;
        }
    }

    private void TriggerSmartBackoff(string cause)
    {
        var guard = _store.Settings.AdaptiveGuard;
        if (!guard.Enabled) return;

        // Cooldown (20s) so a burst of multiple EventLog entries only steps down ONCE!
        if ((DateTime.UtcNow - _lastAutoBackoffAt).TotalSeconds < 20) return;

        // Only back off if an undervolt/OC was actually active!
        if (_expectedCoreVfOffset <= 0 && _expectedMemOffset <= 0) return;

        _lastAutoBackoffAt = DateTime.UtcNow;

        bool isNvidia = _nvml.IsNvidia;
        int stepCore = isNvidia ? 15 : 10; // -15 MHz V/F on NVIDIA, -10 mV less aggressive on AMD
        int oldCore = _expectedCoreVfOffset;
        int newCore = Math.Max(0, oldCore - stepCore);

        int oldMem = _expectedMemOffset;
        int newMem = oldMem > 0 ? Math.Max(0, oldMem - 100) : 0;

        string? game = _getActiveGameName();
        string during = !string.IsNullOrWhiteSpace(game) ? $" during {game}" : "";

        // Persist learned rock-solid silicon ceiling (global + per-game) so future presets & boots never repeat the crash!
        guard.LearnedSafeMaxVfOffsetMhz = newCore;
        if (!string.IsNullOrWhiteSpace(game))
        {
            string canon = ProfileDiffService.CanonicalizeGameName(game);
            if (!string.IsNullOrWhiteSpace(canon))
            {
                if (!guard.PerGameSafeMaxVfOffsetMhz.TryGetValue(canon, out int curGameCap) || curGameCap == 0 || newCore < curGameCap)
                    guard.PerGameSafeMaxVfOffsetMhz[canon] = newCore;
            }
        }
        if (oldMem > 0) guard.LearnedSafeMaxMemOffsetMhz = newMem;
        guard.TotalAutoAdjustments++;

        string unit = isNvidia ? "MHz" : "mV";
        string memNote = oldMem != newMem ? $" & VRAM +{oldMem}→+{newMem} MHz" : "";
        string note = $"Auto-stabilized{during} ({cause}): Core {oldCore}→{newCore} {unit}{memNote}.";
        guard.LastAdjustmentNote = $"{DateTime.Now:MMM d, h:mm tt} — {note}";

        // Also update StartupProfile if it was using the unstable higher offset
        var sp = _store.Settings.StartupProfile;
        if (sp.CoreVfOffsetMhz > newCore)
        {
            sp.CoreVfOffsetMhz = newCore;
            if (sp.MemVfOffsetMhz > newMem) sp.MemVfOffsetMhz = newMem;
            sp.SavedLabel = newCore == 0 && sp.MaxClockMhz == 0
                ? "Factory Stock"
                : $"V/F +{newCore} {unit} • Cap {(sp.MaxClockMhz > 0 ? sp.MaxClockMhz + " MHz" : "Stock")} • {sp.PowerLimitW}W (Auto-Tuned)";
        }

        _store.Save();

        // Re-apply the safer, stabilized curve immediately!
        if (newCore == 0 && newMem == 0)
        {
            _nvml.ResetToStock();
            ClearExpectedTuning();
        }
        else
        {
            var res = _nvml.ApplyUndervolt(newCore, _expectedMaxClock, _expectedPowerW > 0 ? _expectedPowerW : null, newMem);
            if (res.Ok)
            {
                RecordExpectedTuning(newCore, _expectedMaxClock, _expectedPowerW, newMem);
            }
        }

        string userMsg = $"🛡 Undervolt Crash Guard: {note}";
        _notifyUser(userMsg);
        GuardAdjusted?.Invoke(userMsg);
    }

    public int GetEffectiveSafeVfCeiling(string? gameName = null)
    {
        var guard = _store.Settings.AdaptiveGuard;
        int globalCap = guard.LearnedSafeMaxVfOffsetMhz;
        int gameCap = 0;
        if (!string.IsNullOrWhiteSpace(gameName))
        {
            string canon = ProfileDiffService.CanonicalizeGameName(gameName);
            if (!string.IsNullOrWhiteSpace(canon))
                guard.PerGameSafeMaxVfOffsetMhz.TryGetValue(canon, out gameCap);
        }
        if (globalCap > 0 && gameCap > 0) return Math.Min(globalCap, gameCap);
        return gameCap > 0 ? gameCap : globalCap;
    }

    public static string ProvenKey(string gameName, string profileId) =>
        $"{ProfileDiffService.CanonicalizeGameName(gameName)}|{profileId.Trim().ToLowerInvariant()}";

    public int GetProvenMinutes(string? gameName, string? profileId)
    {
        if (string.IsNullOrWhiteSpace(gameName) || string.IsNullOrWhiteSpace(profileId)) return 0;
        string key = ProvenKey(gameName, profileId);
        return _store.Settings.AdaptiveGuard.PerGameProvenMinutes.TryGetValue(key, out int mins) ? mins : 0;
    }

    public bool IsProfileProven(string? gameName, string? profileId) =>
        GetProvenMinutes(gameName, profileId) >= ProvenThresholdMinutes;

    public void NotifyGameLaunched(string gameName)
    {
        if (!_store.Settings.AdaptiveGuard.Enabled) return;
        string canon = ProfileDiffService.CanonicalizeGameName(gameName);
        if (string.IsNullOrWhiteSpace(canon) || _recentUnprovenExit == null) return;

        var prev = _recentUnprovenExit.Value;
        // Classic silent DX12 crash pattern: unproven undervolt exited within 1-20 min & user immediately relaunched within 3 min!
        if (prev.Game.Equals(canon, StringComparison.OrdinalIgnoreCase) &&
            (DateTime.UtcNow - prev.ExitedAtUtc).TotalSeconds <= 180)
        {
            _recentUnprovenExit = null;
            RaiseSilentCrashPrompt(prev.Game, prev.ProfileId, prev.ProfileLabel, prev.CoreVf, prev.MemOff,
                "Quick relaunch after short match on unproven undervolt");
        }
    }

    public void RecordCompletedGameSession(
        string gameName,
        string profileId,
        string profileLabel,
        int durationSeconds,
        bool abnormalExit,
        int activeCoreVfOverride = -1,
        int activeMemOffsetOverride = -1)
    {
        string canon = ProfileDiffService.CanonicalizeGameName(gameName);
        if (string.IsNullOrWhiteSpace(canon)) return;

        int coreVf = activeCoreVfOverride >= 0 ? activeCoreVfOverride : _expectedCoreVfOffset;
        int memOff = activeMemOffsetOverride >= 0 ? activeMemOffsetOverride : _expectedMemOffset;
        bool hadTdrRecently = (DateTime.UtcNow - _lastAutoBackoffAt).TotalSeconds < 60;
        int mins = durationSeconds / 60;

        if (!abnormalExit && !hadTdrRecently && mins >= 5)
        {
            string key = ProvenKey(canon, profileId);
            var map = _store.Settings.AdaptiveGuard.PerGameProvenMinutes;
            map[key] = (map.TryGetValue(key, out int prev) ? prev : 0) + mins;
            _store.Save();
        }

        if (!_store.Settings.AdaptiveGuard.Enabled || hadTdrRecently) return;
        if (coreVf <= 0 && memOff <= 0) return;

        if (abnormalExit && durationSeconds >= 20)
        {
            RaiseSilentCrashPrompt(canon, profileId, profileLabel, coreVf, memOff,
                "Game exited with non-zero crash code (non-TDR)");
        }
        else if (!abnormalExit && durationSeconds is >= 60 and <= 1200 && !IsProfileProven(canon, profileId))
        {
            // Remember this short exit; if the user relaunches the same game within 3 min, prompt 1-click step-back!
            _recentUnprovenExit = (canon, profileId, profileLabel, coreVf, memOff, DateTime.UtcNow);
        }
    }

    private void RaiseSilentCrashPrompt(string canonGame, string profileId, string profileLabel, int oldCoreVf, int oldMemOff, string reason)
    {
        int step = _nvml.IsNvidia ? 15 : 10;
        int newCore = Math.Max(0, oldCoreVf - step);
        int newMem = oldMemOff > 0 ? Math.Max(0, oldMemOff - 100) : 0;

        PendingSilentCrashPrompt = new SilentCrashPrompt
        {
            GameName = canonGame,
            ProfileId = profileId,
            ProfileLabel = string.IsNullOrWhiteSpace(profileLabel) ? profileId : profileLabel,
            OldCoreVf = oldCoreVf,
            SuggestedCoreVf = newCore,
            OldMemOffset = oldMemOff,
            SuggestedMemOffset = newMem,
            Reason = reason,
        };
        SilentCrashPromptChanged?.Invoke(PendingSilentCrashPrompt);
    }

    public void DismissSilentCrashPrompt()
    {
        PendingSilentCrashPrompt = null;
        SilentCrashPromptChanged?.Invoke(null);
    }

    public (bool Ok, string Message) ApplyManualGameStepBack(SilentCrashPrompt? prompt = null)
    {
        var p = prompt ?? PendingSilentCrashPrompt;
        if (p == null) return (false, "No pending crash prompt.");

        var guard = _store.Settings.AdaptiveGuard;
        string canon = ProfileDiffService.CanonicalizeGameName(p.GameName);
        if (!string.IsNullOrWhiteSpace(canon) && p.SuggestedCoreVf >= 0)
            guard.PerGameSafeMaxVfOffsetMhz[canon] = p.SuggestedCoreVf;

        // Directly step down the custom profile if the crash happened on a custom profile
        var custom = _store.Settings.CustomProfiles.FirstOrDefault(c =>
            c.Id.Equals(p.ProfileId, StringComparison.OrdinalIgnoreCase));
        if (custom != null)
        {
            custom.CoreVfOffsetMhz = p.SuggestedCoreVf;
            if (p.OldMemOffset > 0) custom.MemVfOffsetMhz = p.SuggestedMemOffset;
        }

        guard.TotalAutoAdjustments++;
        string unit = _nvml.IsNvidia ? "MHz" : "mV";
        string memPart = p.OldMemOffset != p.SuggestedMemOffset ? $" & VRAM +{p.OldMemOffset}→+{p.SuggestedMemOffset} MHz" : "";
        string note = $"Stepped back {canon} ({p.ProfileLabel}): Core +{p.OldCoreVf}→+{p.SuggestedCoreVf} {unit}{memPart}.";
        guard.LastAdjustmentNote = $"{DateTime.Now:MMM d, h:mm tt} — {note}";
        _store.Save();

        // Re-apply immediately if this game is currently running
        string? liveGame = _getActiveGameName();
        if (!string.IsNullOrWhiteSpace(liveGame) &&
            ProfileDiffService.CanonicalizeGameName(liveGame).Equals(canon, StringComparison.OrdinalIgnoreCase))
        {
            int cap = custom?.MaxClockMhz ?? _expectedMaxClock;
            int pow = custom?.PowerLimitW ?? _expectedPowerW;
            var res = _nvml.ApplyUndervolt(p.SuggestedCoreVf, cap, pow > 0 ? pow : null, p.SuggestedMemOffset);
            if (res.Ok) RecordExpectedTuning(p.SuggestedCoreVf, cap, pow, p.SuggestedMemOffset);
        }

        PendingSilentCrashPrompt = null;
        SilentCrashPromptChanged?.Invoke(null);
        GuardAdjusted?.Invoke(note);
        return (true, note);
    }

    public void ResetLearnedCeiling()
    {
        var guard = _store.Settings.AdaptiveGuard;
        guard.LearnedSafeMaxVfOffsetMhz = 0;
        guard.LearnedSafeMaxMemOffsetMhz = 1000;
        guard.PerGameSafeMaxVfOffsetMhz.Clear();
        guard.LastAdjustmentNote = null;
        _store.Save();
    }

    public void Dispose()
    {
        if (_tdrWatcher != null)
        {
            try
            {
                _tdrWatcher.Enabled = false;
                _tdrWatcher.Dispose();
            }
            catch { }
            _tdrWatcher = null;
        }
    }
}
