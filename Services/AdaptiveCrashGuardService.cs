using System;
using System.Diagnostics.Eventing.Reader;
using ElectronNative.Models;

namespace ElectronNative.Services;

/// <summary>
/// Self-Healing Adaptive Undervolt Crash Guard:
/// 1) Listens to the Windows System Event Log in real time (zero polling CPU!) for
///    Display Driver TDR resets (Event ID 4101 — nvlddmkm / amdkmdag / igfx) and
///    NVIDIA driver faults (Event ID 14 / 153).
/// 2) Also detects sudden driver V/F offset resets on telemetry ticks while a game
///    is running and an undervolt was expected to be active.
/// 3) Automatically backs off your Core V/F offset by -15 MHz (NVIDIA) or -10 mV (AMD),
///    trims aggressive VRAM OC by -100 MHz, persists the safer ceiling for this GPU
///    silicon, and re-applies the stabilized profile cleanly!
/// </summary>
public sealed class AdaptiveCrashGuardService : IDisposable
{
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

    public event Action<string>? GuardAdjusted;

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
            // Official Windows Display Driver TDR (Event 4101) & NVIDIA nvlddmkm fault (14 / 153)
            const string xpath =
                "*[System[(Provider[@Name='Display'] and EventID=4101) or " +
                "(Provider[@Name='nvlddmkm'] and (EventID=14 or EventID=153))]]";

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

        // Persist learned rock-solid silicon ceiling so future presets & boots never repeat the crash!
        guard.LearnedSafeMaxVfOffsetMhz = newCore;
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

    public void ResetLearnedCeiling()
    {
        var guard = _store.Settings.AdaptiveGuard;
        guard.LearnedSafeMaxVfOffsetMhz = 0;
        guard.LearnedSafeMaxMemOffsetMhz = 1000;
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
