using System;
using System.Collections.Generic;
using System.Linq;
using ElectronNative.Models;

namespace ElectronNative.Services;

/// <summary>
/// Real In-Game Profile Comparison (Auto-Passive + Optional 15s Firing-Range Snapshot).
/// - Automatically accumulates live PresentMon FPS / 1% Low + NVML Watts / Temp / Clock / Voltage
///   for each profile you play on while a real 3D game is rendering (never records desktop idle!).
/// - Play on Stock, switch to Balanced or Max Power mid-game, and immediately see real side-by-side
///   averages + vs Stock deltas with sample duration.
/// </summary>
public sealed class ProfileBenchmarkService
{
    public const int DefaultDurationSeconds = 15;
    private const int MinPassiveSamplesToShow = 4; // ~10-12s of real game rendering

    private sealed class RunningBucket
    {
        public string GameName = "";
        public string ProfileId = "stock";
        public string ProfileLabel = "Stock";
        public double FpsSum;
        public double LowSum;
        public int LowCount;
        public double PowerSum;
        public double TempSum;
        public double ClockSum;
        public double VoltSum;
        public int VoltCount;
        public int Samples;
        public DateTime FirstSeen = DateTime.Now;
        public DateTime LastSeen = DateTime.Now;
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, RunningBucket> _passiveBuckets = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ProfileBenchmarkEntry> _manualEntries = new();

    private bool _isRunning;
    private DateTime _startedAt;
    private int _durationSec = DefaultDurationSeconds;
    private string _profileId = "stock";
    private string _profileLabel = "Stock";
    private string _gameName = "";

    private readonly List<double> _fpsSamples = new();
    private readonly List<double> _lowSamples = new();
    private readonly List<double> _powerSamples = new();
    private readonly List<double> _tempSamples = new();
    private readonly List<double> _clockSamples = new();
    private readonly List<double> _voltSamples = new();

    public event Action? StateChanged;

    public bool IsRunning { get { lock (_lock) return _isRunning; } }
    public string ActiveProfileId { get { lock (_lock) return _profileId; } }
    public string ActiveProfileLabel { get { lock (_lock) return _profileLabel; } }
    public string ActiveGameName { get { lock (_lock) return _gameName; } }

    public int RemainingSeconds
    {
        get
        {
            lock (_lock)
            {
                if (!_isRunning) return 0;
                double left = _durationSec - (DateTime.UtcNow - _startedAt).TotalSeconds;
                return Math.Max(0, (int)Math.Ceiling(left));
            }
        }
    }

    public int ElapsedSeconds
    {
        get
        {
            lock (_lock)
            {
                if (!_isRunning) return 0;
                return Math.Clamp((int)Math.Floor((DateTime.UtcNow - _startedAt).TotalSeconds), 0, _durationSec);
            }
        }
    }

    private static int Rank(string id) => id switch
    {
        "stock" => 0,
        "quiet-uv" => 1,
        "balanced-uv" => 2,
        "max-power" => 3,
        _ => 4,
    };

    public IReadOnlyList<ProfileBenchmarkEntry> GetEntries()
    {
        lock (_lock)
        {
            var merged = new Dictionary<string, ProfileBenchmarkEntry>(StringComparer.OrdinalIgnoreCase);

            // 1) Auto-passive live in-game profile averages (only when enough real frames recorded)
            foreach (var b in _passiveBuckets.Values)
            {
                if (b.Samples < MinPassiveSamplesToShow) continue;
                int durSec = Math.Max(b.Samples, (int)Math.Round((b.LastSeen - b.FirstSeen).TotalSeconds));
                string key = $"{b.GameName}|{b.ProfileId}";
                merged[key] = new ProfileBenchmarkEntry
                {
                    GameName = b.GameName,
                    ProfileId = b.ProfileId,
                    ProfileLabel = b.ProfileLabel,
                    AvgFps = Math.Round(b.FpsSum / b.Samples, 1),
                    OnePercentLowFps = b.LowCount > 0 ? Math.Round(b.LowSum / b.LowCount, 1) : 0,
                    AvgPowerW = Math.Round(b.PowerSum / b.Samples, 1),
                    AvgTempC = (int)Math.Round(b.TempSum / b.Samples),
                    AvgClockMhz = (int)Math.Round(b.ClockSum / b.Samples),
                    AvgVoltageMv = b.VoltCount > 0 ? (int)Math.Round(b.VoltSum / b.VoltCount) : 0,
                    SampleCount = b.Samples,
                    DurationSeconds = Math.Max(10, durSec),
                    IsManual15s = false,
                    CapturedAt = b.LastSeen,
                };
            }

            // 2) Manual 15s Firing-Range snapshots take priority for their (Game, Profile)
            foreach (var m in _manualEntries)
            {
                string key = $"{m.GameName}|{m.ProfileId}";
                merged[key] = m;
            }

            return merged.Values
                .OrderByDescending(e => e.CapturedAt.Date)
                .ThenBy(e => e.GameName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(e => Rank(e.ProfileId))
                .ToList();
        }
    }

    public bool StartCapture(string profileId, string profileLabel, string? gameName, int durationSec = DefaultDurationSeconds)
    {
        if (string.IsNullOrWhiteSpace(gameName))
            return false;

        lock (_lock)
        {
            _isRunning = true;
            _startedAt = DateTime.UtcNow;
            _durationSec = Math.Clamp(durationSec, 5, 60);
            _profileId = profileId.StartsWith("custom-", StringComparison.OrdinalIgnoreCase)
                ? profileId
                : NvmlService.NormalizeProfileId(profileId);
            _profileLabel = profileLabel;
            _gameName = gameName.Trim();

            _fpsSamples.Clear();
            _lowSamples.Clear();
            _powerSamples.Clear();
            _tempSamples.Clear();
            _clockSamples.Clear();
            _voltSamples.Clear();
        }
        StateChanged?.Invoke();
        return true;
    }

    public void CancelCapture()
    {
        bool changed;
        lock (_lock)
        {
            changed = _isRunning;
            _isRunning = false;
        }
        if (changed) StateChanged?.Invoke();
    }

    public void ClearEntries()
    {
        lock (_lock)
        {
            _passiveBuckets.Clear();
            _manualEntries.Clear();
        }
        StateChanged?.Invoke();
    }

    /// <summary>
    /// Called on every telemetry tick:
    /// - Automatically accumulates real in-game FPS/Watts/Temp per profile while a real 3D game is rendering.
    /// - Also drives any active manual 15s snapshot capture.
    /// </summary>
    public ProfileBenchmarkEntry? RecordTick(TelemetrySnapshot t, string activeProfileId, string activeProfileLabel, string? liveGameName)
    {
        ProfileBenchmarkEntry? completed = null;
        bool shouldNotify = false;

        lock (_lock)
        {
            // 1. Auto-passive real in-game accumulation (strictly requires real gameplay FPS >= 10 AND GPU load >= 45%
            //    so pause menus, loading screens, and alt-tabbed background frames NEVER drag down the average!)
            if (t.FpsCurrent >= 10 && t.GpuLoadPercent >= 45 && !string.IsNullOrWhiteSpace(liveGameName))
            {
                string profKey = activeProfileId.StartsWith("custom-", StringComparison.OrdinalIgnoreCase)
                    ? activeProfileId
                    : NvmlService.NormalizeProfileId(activeProfileId);
                string cleanGame = liveGameName.Trim();
                string key = $"{cleanGame}|{profKey}";
                if (!_passiveBuckets.TryGetValue(key, out var b))
                {
                    b = new RunningBucket
                    {
                        GameName = cleanGame,
                        ProfileId = profKey,
                        ProfileLabel = string.IsNullOrWhiteSpace(activeProfileLabel) ? NvmlService.GetProfileDisplayName(profKey) : activeProfileLabel,
                        FirstSeen = DateTime.Now,
                    };
                    _passiveBuckets[key] = b;
                }

                b.FpsSum += t.FpsCurrent;
                if (t.FpsOnePercentLow > 1) { b.LowSum += t.FpsOnePercentLow; b.LowCount++; }
                b.PowerSum += t.PowerDrawW;
                b.TempSum += t.TempC;
                b.ClockSum += t.CoreClockMhz;
                if (t.VoltageMv > 0) { b.VoltSum += t.VoltageMv; b.VoltCount++; }
                b.Samples++;
                b.LastSeen = DateTime.Now;

                if (b.Samples == MinPassiveSamplesToShow || b.Samples % 3 == 0)
                    shouldNotify = true;
            }

            // 2. Manual 15s focused snapshot (e.g. Firing Range A/B test)
            if (_isRunning)
            {
                if (!string.IsNullOrWhiteSpace(liveGameName) && string.IsNullOrWhiteSpace(_gameName))
                    _gameName = liveGameName.Trim();

                if (t.FpsCurrent >= 10)
                {
                    _fpsSamples.Add(t.FpsCurrent);
                    if (t.FpsOnePercentLow > 1) _lowSamples.Add(t.FpsOnePercentLow);
                    if (t.PowerDrawW > 0) _powerSamples.Add(t.PowerDrawW);
                    if (t.TempC > 0) _tempSamples.Add(t.TempC);
                    if (t.CoreClockMhz > 0) _clockSamples.Add(t.CoreClockMhz);
                    if (t.VoltageMv > 0) _voltSamples.Add(t.VoltageMv);
                }

                shouldNotify = true;

                if ((DateTime.UtcNow - _startedAt).TotalSeconds >= _durationSec)
                {
                    _isRunning = false;
                    if (_fpsSamples.Count > 0)
                    {
                        completed = new ProfileBenchmarkEntry
                        {
                            GameName = _gameName,
                            ProfileId = _profileId,
                            ProfileLabel = _profileLabel,
                            AvgFps = Math.Round(_fpsSamples.Average(), 1),
                            OnePercentLowFps = _lowSamples.Count > 0 ? Math.Round(_lowSamples.Average(), 1) : 0,
                            AvgPowerW = _powerSamples.Count > 0 ? Math.Round(_powerSamples.Average(), 1) : 0,
                            AvgTempC = _tempSamples.Count > 0 ? (int)Math.Round(_tempSamples.Average()) : 0,
                            AvgClockMhz = _clockSamples.Count > 0 ? (int)Math.Round(_clockSamples.Average()) : 0,
                            AvgVoltageMv = _voltSamples.Count > 0 ? (int)Math.Round(_voltSamples.Average()) : 0,
                            SampleCount = _fpsSamples.Count,
                            DurationSeconds = _durationSec,
                            IsManual15s = true,
                            CapturedAt = DateTime.Now,
                        };

                        _manualEntries.RemoveAll(e =>
                            e.ProfileId.Equals(completed.ProfileId, StringComparison.OrdinalIgnoreCase) &&
                            e.GameName.Equals(completed.GameName, StringComparison.OrdinalIgnoreCase));
                        _manualEntries.Add(completed);
                    }
                }
            }
        }

        if (shouldNotify) StateChanged?.Invoke();
        return completed;
    }

    public ProfileBenchmarkEntry? FindStockBaseline(string gameName)
    {
        var all = GetEntries();
        return all.FirstOrDefault(e =>
            e.ProfileId == "stock" &&
            e.GameName.Equals(gameName, StringComparison.OrdinalIgnoreCase));
    }
}
