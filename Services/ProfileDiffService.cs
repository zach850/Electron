using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using ElectronNative.Models;

namespace ElectronNative.Services;

/// <summary>
/// Automatic In-Game A/B Profile Diff Tracker.
/// - Zero manual start/stop buttons: passively records real telemetry buckets whenever a 3D game is rendering.
/// - Automatically skips the first 2 seconds after any profile switch so clock/voltage ramp transitions never skew diffs.
/// - Computes exact FPS, 1% Low, 0.1% Low, Watts, Temp &amp; Clock deltas vs. Stock (or first tested profile).
/// </summary>
public sealed class ProfileDiffService
{
    public sealed class ProfileDiffEntry
    {
        public string ProfileId { get; set; } = "";
        public string ProfileLabel { get; set; } = "";
        public int SampleSeconds { get; set; }
        public double SumFps { get; set; }
        public double SumOnePct { get; set; }
        public double SumZeroPointOnePct { get; set; }
        public int ZeroPointOneCount { get; set; }
        public double SumWatts { get; set; }
        public double SumTempC { get; set; }
        public double SumClockMhz { get; set; }
        public double SumVoltageMv { get; set; }
        public int VoltageCount { get; set; }
        public DateTime LastUpdatedUtc { get; set; } = DateTime.UtcNow;

        public double AvgFps => SampleSeconds > 0 ? Math.Round(SumFps / SampleSeconds, 1) : 0;
        public double AvgOnePct => SampleSeconds > 0 ? Math.Round(SumOnePct / SampleSeconds, 1) : 0;
        public double AvgZeroPointOnePct => ZeroPointOneCount > 0 ? Math.Round(SumZeroPointOnePct / ZeroPointOneCount, 1) : 0;
        public double AvgWatts => SampleSeconds > 0 ? Math.Round(SumWatts / SampleSeconds, 1) : 0;
        public double AvgTempC => SampleSeconds > 0 ? Math.Round(SumTempC / SampleSeconds, 1) : 0;
        public int AvgClockMhz => SampleSeconds > 0 ? (int)Math.Round(SumClockMhz / SampleSeconds) : 0;
        public int AvgVoltageMv => VoltageCount > 0 ? (int)Math.Round(SumVoltageMv / VoltageCount) : 0;
    }

    public sealed class GameProfileDiffSet
    {
        public string GameName { get; set; } = "";
        public DateTime UpdatedAt { get; set; } = DateTime.Now;
        public List<ProfileDiffEntry> Profiles { get; set; } = new();
    }

    public sealed class DiffRowView
    {
        public string ProfileId { get; init; } = "";
        public string ProfileLabel { get; init; } = "";
        public int SampleSeconds { get; init; }
        public double AvgFps { get; init; }
        public double AvgOnePct { get; init; }
        public double AvgZeroPointOnePct { get; init; }
        public double AvgWatts { get; init; }
        public double AvgTempC { get; init; }
        public int AvgClockMhz { get; init; }
        public int AvgVoltageMv { get; init; }
        public bool IsBaseline { get; init; }
        public double FpsDeltaPct { get; init; }
        public double WattsDelta { get; init; }
        public double TempDelta { get; init; }
        public string DeltaSummary { get; init; } = "Baseline";
    }

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private static readonly string[] PreferredOrder = { "stock", "quiet-uv", "balanced-uv", "max-power" };

    private readonly string _savePath;
    private readonly object _lock = new();
    private GameProfileDiffSet _current = new();
    private DateTime _settleUntilUtc = DateTime.MinValue;
    private string _lastProfileId = "";
    private int _unsavedTicks;

    public event Action? DiffUpdated;

    public ProfileDiffService(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        _savePath = Path.Combine(dataDir, "profile-diffs.json");
        Load();
    }

    public void NotifyProfileSwitched(string profileId)
    {
        lock (_lock)
        {
            string norm = NormalizeKey(profileId);
            if (!string.Equals(_lastProfileId, norm, StringComparison.OrdinalIgnoreCase))
            {
                _lastProfileId = norm;
                // 2-second settle guard so mid-switch clock/voltage transition never taints A/B samples
                _settleUntilUtc = DateTime.UtcNow.AddSeconds(2.0);
            }
        }
    }

    public void RecordSample(string gameName, string profileId, string profileLabel, TelemetrySnapshot snap, bool bypassSettle = false)
    {
        if (string.IsNullOrWhiteSpace(gameName) || snap.FpsCurrent < 10) return;

        bool changed = false;
        lock (_lock)
        {
            string normKey = NormalizeKey(profileId);
            if (!string.Equals(_lastProfileId, normKey, StringComparison.OrdinalIgnoreCase))
            {
                _lastProfileId = normKey;
                if (!bypassSettle)
                {
                    _settleUntilUtc = DateTime.UtcNow.AddSeconds(2.0);
                    return;
                }
            }

            if (!bypassSettle && DateTime.UtcNow < _settleUntilUtc)
                return;

            // Start a fresh comparison set when switching to a different game
            if (!string.Equals(_current.GameName, gameName, StringComparison.OrdinalIgnoreCase))
            {
                _current = new GameProfileDiffSet { GameName = gameName, UpdatedAt = DateTime.Now };
            }

            var entry = _current.Profiles.FirstOrDefault(p => p.ProfileId.Equals(normKey, StringComparison.OrdinalIgnoreCase));
            if (entry == null)
            {
                entry = new ProfileDiffEntry { ProfileId = normKey, ProfileLabel = profileLabel };
                _current.Profiles.Add(entry);
            }
            else
            {
                entry.ProfileLabel = profileLabel;
            }

            entry.SampleSeconds++;
            entry.SumFps += snap.FpsCurrent;
            entry.SumOnePct += snap.FpsOnePercentLow > 0 ? snap.FpsOnePercentLow : snap.FpsCurrent;
            if (snap.FpsZeroPointOnePercentLow > 0)
            {
                entry.SumZeroPointOnePct += snap.FpsZeroPointOnePercentLow;
                entry.ZeroPointOneCount++;
            }
            entry.SumWatts += snap.PowerDrawW;
            entry.SumTempC += snap.TempC;
            entry.SumClockMhz += snap.CoreClockMhz;
            if (snap.VoltageMv > 0)
            {
                entry.SumVoltageMv += snap.VoltageMv;
                entry.VoltageCount++;
            }
            entry.LastUpdatedUtc = DateTime.UtcNow;
            _current.UpdatedAt = DateTime.Now;
            changed = true;

            if (++_unsavedTicks >= 5)
            {
                _unsavedTicks = 0;
                SaveLocked();
            }
        }

        if (changed) DiffUpdated?.Invoke();
    }

    public (string GameName, List<DiffRowView> Rows) GetComparison(int minSecondsPerProfile = 3)
    {
        lock (_lock)
        {
            var qualified = _current.Profiles
                .Where(p => p.SampleSeconds >= minSecondsPerProfile)
                .OrderBy(p =>
                {
                    int idx = Array.IndexOf(PreferredOrder, p.ProfileId.ToLowerInvariant());
                    return idx >= 0 ? idx : 100;
                })
                .ThenBy(p => p.ProfileLabel, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (qualified.Count < 2)
                return (_current.GameName, new List<DiffRowView>());

            // Prefer Stock as baseline; otherwise use the first tested profile
            var baseline = qualified.FirstOrDefault(p => p.ProfileId.Equals("stock", StringComparison.OrdinalIgnoreCase)) ?? qualified[0];
            var rows = new List<DiffRowView>(qualified.Count);

            foreach (var p in qualified)
            {
                bool isBase = ReferenceEquals(p, baseline);
                double fpsPct = !isBase && baseline.AvgFps > 0.1
                    ? Math.Round(((p.AvgFps - baseline.AvgFps) / baseline.AvgFps) * 100.0, 1)
                    : 0;
                double wDelta = !isBase ? Math.Round(p.AvgWatts - baseline.AvgWatts, 1) : 0;
                double tDelta = !isBase ? Math.Round(p.AvgTempC - baseline.AvgTempC, 1) : 0;

                string summary;
                if (isBase)
                {
                    summary = "Baseline";
                }
                else
                {
                    var parts = new List<string> { $"{fpsPct:+0.0;-0.0;0.0}% FPS" };
                    if (Math.Abs(wDelta) >= 1.0)
                        parts.Add($"{wDelta:+0;-0;0}W");
                    if (Math.Abs(tDelta) >= 0.5)
                        parts.Add($"{tDelta:+0.0;-0.0;0.0}°C");
                    summary = string.Join(" · ", parts);
                }

                rows.Add(new DiffRowView
                {
                    ProfileId = p.ProfileId,
                    ProfileLabel = p.ProfileLabel,
                    SampleSeconds = p.SampleSeconds,
                    AvgFps = p.AvgFps,
                    AvgOnePct = p.AvgOnePct,
                    AvgZeroPointOnePct = p.AvgZeroPointOnePct,
                    AvgWatts = p.AvgWatts,
                    AvgTempC = p.AvgTempC,
                    AvgClockMhz = p.AvgClockMhz,
                    AvgVoltageMv = p.AvgVoltageMv,
                    IsBaseline = isBase,
                    FpsDeltaPct = fpsPct,
                    WattsDelta = wDelta,
                    TempDelta = tDelta,
                    DeltaSummary = summary,
                });
            }

            return (_current.GameName, rows);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _current = new GameProfileDiffSet();
            _unsavedTicks = 0;
            try { if (File.Exists(_savePath)) File.Delete(_savePath); } catch { }
        }
        DiffUpdated?.Invoke();
    }

    public void ExportCsv(string filePath)
    {
        var (game, rows) = GetComparison(minSecondsPerProfile: 1);
        var sb = new StringBuilder();
        sb.AppendLine("Game,Profile,Seconds,AvgFPS,OnePctLow,ZeroPointOnePctLow,AvgWatts,AvgTempC,AvgClockMHz,AvgVoltagemV,FpsDeltaPct,WattsDelta,TempDeltaC");
        foreach (var r in rows)
        {
            sb.AppendLine(string.Join(",",
                CsvEscape(game),
                CsvEscape(r.ProfileLabel),
                r.SampleSeconds,
                r.AvgFps.ToString(CultureInfo.InvariantCulture),
                r.AvgOnePct.ToString(CultureInfo.InvariantCulture),
                r.AvgZeroPointOnePct.ToString(CultureInfo.InvariantCulture),
                r.AvgWatts.ToString(CultureInfo.InvariantCulture),
                r.AvgTempC.ToString(CultureInfo.InvariantCulture),
                r.AvgClockMhz,
                r.AvgVoltageMv,
                r.FpsDeltaPct.ToString(CultureInfo.InvariantCulture),
                r.WattsDelta.ToString(CultureInfo.InvariantCulture),
                r.TempDelta.ToString(CultureInfo.InvariantCulture)));
        }
        File.WriteAllText(filePath, sb.ToString());
    }

    private static string CsvEscape(string s) => $"\"{(s ?? "").Replace("\"", "\"\"")}\"";

    private static string NormalizeKey(string id) =>
        id.StartsWith("custom-", StringComparison.OrdinalIgnoreCase) ? id : NvmlService.NormalizeProfileId(id);

    private void Load()
    {
        try
        {
            if (!File.Exists(_savePath)) return;
            var loaded = JsonSerializer.Deserialize<GameProfileDiffSet>(File.ReadAllText(_savePath), JsonOpts);
            if (loaded != null && !string.IsNullOrWhiteSpace(loaded.GameName))
                _current = loaded;
        }
        catch { }
    }

    private void SaveLocked()
    {
        try { File.WriteAllText(_savePath, JsonSerializer.Serialize(_current, JsonOpts)); }
        catch { }
    }
}
