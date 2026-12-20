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
    private readonly LinuxGpuService _gpu;
    private readonly LinuxSettingsStore _store;
    private readonly Action<string>? _onProfileApplied;

    private List<LinuxGameInfo> _games = new();
    private string? _activeGameKey;
    private string? _activeGameName;
    private string? _activeProfileId;
    private string _preGameProfileId = "stock";
    private bool _appliedFanPreset;
    private FanCurveConfig? _savedFanCurve;

    // Lightweight Post-Match Telemetry Card accumulator (zero extra timers!)
    private DateTime _sessionStartedAt;
    private readonly List<(double Fps, double Watts, int TempC, int ClockMhz, bool Hitch)> _sessionSamples = new();

    public bool IsSessionActive => !string.IsNullOrEmpty(_activeGameKey);
    public string? ActiveGameName => _activeGameName;
    public string? ActiveProfileId => _activeProfileId;

    public event Action<string>? ProfileAutoApplied;
    public event Action? SessionsChanged;

    public LinuxPerGameProfileService(LinuxGpuService gpu, LinuxSettingsStore store, Action<string>? onProfileApplied = null)
    {
        _gpu = gpu;
        _store = store;
        _onProfileApplied = onProfileApplied;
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
    }

    public void RecordSessionSample(LinuxTelemetrySnapshot snap, double liveFps = 0)
    {
        if (!IsSessionActive) return;
        if (snap.GpuLoadPercent < 25) return;
        bool hitch = _sessionSamples.Count >= 5 && snap.CoreClockMhz > 0 &&
                     snap.CoreClockMhz <= _sessionSamples[^1].ClockMhz - 180;
        _sessionSamples.Add((liveFps, snap.PowerDrawW, snap.TempC, snap.CoreClockMhz, hitch));
        if (_sessionSamples.Count > 14400) _sessionSamples.RemoveAt(0);
    }

    /// <summary>
    /// Matches a running process cmdline (native or Proton/Wine) against configured per-game profiles.
    /// </summary>
    public LinuxGameInfo? MatchCmdlineToCustomizedGame(string cmdline)
    {
        if (string.IsNullOrWhiteSpace(cmdline) || (_store.Settings.PerGameProfiles.Count == 0 && _store.Settings.PerGameExtras.Count == 0))
            return null;

        foreach (var g in _games)
        {
            string assigned = GetAssignedProfileId(g);
            bool hasExtra = GetExtras(g).HasAnyOverride;
            if (assigned.Equals("stock", StringComparison.OrdinalIgnoreCase) && !hasExtra) continue;

            if (!string.IsNullOrWhiteSpace(g.InstallDir) &&
                cmdline.Contains(g.InstallDir, StringComparison.OrdinalIgnoreCase))
                return g;

            string dirName = Path.GetFileName(g.InstallDir.TrimEnd('/', '\\'));
            if (dirName.Length >= 4 && cmdline.Contains(dirName, StringComparison.OrdinalIgnoreCase))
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
                    var hit = MatchCmdlineToCustomizedGame(raw);
                    if (hit != null)
                    {
                        matched = hit;
                        break;
                    }
                }
                catch { }
            }
        }
        catch { }

        if (matched != null)
        {
            string key = GetGameKey(matched);
            if (_activeGameKey != key)
            {
                if (!IsSessionActive)
                    _preGameProfileId = _store.Settings.ActiveProfileId;

                string targetProf = GetAssignedProfileId(matched);
                ApplyProfileById(targetProf);

                var ex = GetExtras(matched);
                if (!string.IsNullOrWhiteSpace(ex.FanPreset) && LinuxEnvironment.IsRoot())
                {
                    _savedFanCurve = new FanCurveConfig
                    {
                        Enabled = _gpu.FanCurve.Enabled,
                        FanLowPct = _gpu.FanCurve.FanLowPct,
                        FanMidPct = _gpu.FanCurve.FanMidPct,
                        FanHighPct = _gpu.FanCurve.FanHighPct,
                    };
                    ApplyGpuFanPreset(ex.FanPreset);
                    _appliedFanPreset = true;
                }

                _activeGameKey = key;
                _activeGameName = matched.Name;
                _activeProfileId = targetProf;
                _sessionStartedAt = DateTime.Now;
                _sessionSamples.Clear();
            }
        }
        else if (IsSessionActive)
        {
            SaveCompletedSession();
            // Game exited -> cleanly revert to pre-game profile & fan curve
            ApplyProfileById(_preGameProfileId);
            if (_appliedFanPreset && _savedFanCurve != null && LinuxEnvironment.IsRoot())
            {
                _gpu.FanCurve.FanLowPct = _savedFanCurve.FanLowPct;
                _gpu.FanCurve.FanMidPct = _savedFanCurve.FanMidPct;
                _gpu.FanCurve.FanHighPct = _savedFanCurve.FanHighPct;
                _gpu.FanCurve.Enabled = _savedFanCurve.Enabled;
                if (!_savedFanCurve.Enabled) _gpu.RestoreGpuBiosFan();
                _appliedFanPreset = false;
                _savedFanCurve = null;
            }
            _activeGameKey = null;
            _activeGameName = null;
            _activeProfileId = null;
        }
    }

    private void SaveCompletedSession()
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

    private void ApplyGpuFanPreset(string preset)
    {
        switch (preset.Trim().ToLowerInvariant())
        {
            case "auto":
                _gpu.FanCurve.Enabled = false;
                _gpu.RestoreGpuBiosFan();
                break;
            case "silent":
                _gpu.FanCurve.FanLowPct = 30; _gpu.FanCurve.FanMidPct = 50; _gpu.FanCurve.FanHighPct = 75;
                _gpu.FanCurve.Enabled = true;
                break;
            case "balanced":
                _gpu.FanCurve.FanLowPct = 35; _gpu.FanCurve.FanMidPct = 60; _gpu.FanCurve.FanHighPct = 85;
                _gpu.FanCurve.Enabled = true;
                break;
            case "cool":
                _gpu.FanCurve.FanLowPct = 45; _gpu.FanCurve.FanMidPct = 75; _gpu.FanCurve.FanHighPct = 95;
                _gpu.FanCurve.Enabled = true;
                break;
        }
    }

    private void ApplyProfileById(string profileId)
    {
        if (!LinuxEnvironment.IsRoot()) return;
        var res = _gpu.ApplyProfile(profileId, _store.Settings.CustomProfiles);
        if (res.Ok)
        {
            _onProfileApplied?.Invoke(profileId);
            ProfileAutoApplied?.Invoke(profileId);
        }
    }
}
