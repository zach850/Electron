using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using ElectronNative.Models;

namespace ElectronNative.Services;

/// <summary>
/// Records real gaming session benchmarks (Avg FPS, 1% Low, Avg/Max GPU Temp,
/// Max Hotspot, Avg Watts, Avg Voltage mV, Energy Wh) and exports clean CSVs.
/// </summary>
public sealed class SessionLoggerService
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly string _historyPath;
    private readonly List<TelemetrySnapshot> _activeSamples = new();
    private readonly List<int> _stutterSampleIndices = new();

    private bool _recording;
    private string _activeGameName = "";
    private string _activeProfileLabel = "Stock";
    private DateTime _startedAt;
    private int _cpuStutters;
    private int _gpuStutters;
    private int _vramStutters;
    private double _worstSpikeMs;

    public event Action? SessionsChanged;

    public bool IsRecording => _recording;
    public string ActiveGameName => _activeGameName;
    public List<GameSessionRecord> History { get; private set; } = new();

    public SessionLoggerService(string dataDir)
    {
        _historyPath = Path.Combine(dataDir, "sessions.json");
        LoadHistory();
    }

    public void StartSession(string gameName, string profileLabel)
    {
        if (_recording) StopSession();
        _recording = true;
        _activeGameName = string.IsNullOrWhiteSpace(gameName) ? "Manual Session" : gameName;
        _activeProfileLabel = string.IsNullOrWhiteSpace(profileLabel) ? "Stock" : profileLabel;
        _startedAt = DateTime.Now;
        _activeSamples.Clear();
        _stutterSampleIndices.Clear();
        _cpuStutters = 0;
        _gpuStutters = 0;
        _vramStutters = 0;
        _worstSpikeMs = 0;
        SessionsChanged?.Invoke();
    }

    public void RecordSample(TelemetrySnapshot snap, FpsMonitorService? fpsMonitor = null)
    {
        if (!_recording) return;
        _activeSamples.Add(snap);

        if (fpsMonitor != null)
        {
            var (cpuS, gpuS, worstMs) = fpsMonitor.DrainStutterDelta();
            if (worstMs > _worstSpikeMs) _worstSpikeMs = worstMs;
            double vramPct = snap.VramTotalMb > 0 ? (snap.VramUsedMb * 100.0 / snap.VramTotalMb) : 0;
            if ((cpuS + gpuS) > 0)
                _stutterSampleIndices.Add(_activeSamples.Count - 1);
            if ((cpuS + gpuS) > 0 && vramPct >= 88.0)
            {
                _vramStutters += (cpuS + gpuS);
            }
            else
            {
                _cpuStutters += cpuS;
                _gpuStutters += gpuS;
            }
        }
    }

    public GameSessionRecord? StopSession()
    {
        if (!_recording) return null;
        _recording = false;

        int durationSec = Math.Max(1, (int)(DateTime.Now - _startedAt).TotalSeconds);
        if (_activeSamples.Count < 3)
        {
            _activeSamples.Clear();
            SessionsChanged?.Invoke();
            return null;
        }

        var fpsSamples = _activeSamples.Where(s => s.FpsCurrent > 0).ToList();
        var low01Samples = _activeSamples.Where(s => s.FpsZeroPointOnePercentLow > 0).ToList();
        var voltSamples = _activeSamples.Where(s => s.VoltageMv > 0).ToList();
        var clkSamples = _activeSamples.Where(s => s.CoreClockMhz > 0).ToList();

        // Downsample active session FPS into 24 compact buckets (~96 bytes) + mark stutter buckets
        const int bucketCount = 24;
        var sparkline = new List<int>(bucketCount);
        var hitchBuckets = new HashSet<int>();
        int totalN = _activeSamples.Count;
        if (fpsSamples.Count >= 3)
        {
            int bins = Math.Min(bucketCount, totalN);
            for (int b = 0; b < bins; b++)
            {
                int start = (b * totalN) / bins;
                int end = Math.Max(start + 1, ((b + 1) * totalN) / bins);
                double sum = 0;
                int cnt = 0;
                for (int idx = start; idx < end && idx < totalN; idx++)
                {
                    if (_activeSamples[idx].FpsCurrent > 0)
                    {
                        sum += _activeSamples[idx].FpsCurrent;
                        cnt++;
                    }
                }
                sparkline.Add(cnt > 0 ? (int)Math.Round(sum / cnt) : (sparkline.Count > 0 ? sparkline[^1] : 0));
            }
            foreach (int si in _stutterSampleIndices)
            {
                int bi = Math.Clamp((si * bins) / Math.Max(1, totalN), 0, bins - 1);
                hitchBuckets.Add(bi);
            }
        }

        int totalStutters = _cpuStutters + _gpuStutters + _vramStutters;
        string diag;
        if (totalStutters == 0)
        {
            diag = fpsSamples.Count > 0
                ? "Smooth · 0 hitches"
                : "Telemetry logged";
        }
        else
        {
            var parts = new List<string>();
            if (_cpuStutters > 0) parts.Add($"{_cpuStutters} CPU");
            if (_gpuStutters > 0) parts.Add($"{_gpuStutters} GPU");
            if (_vramStutters > 0) parts.Add($"{_vramStutters} VRAM");
            diag = $"{totalStutters} hitches ({_worstSpikeMs:F0}ms): {string.Join(" · ", parts)}";
        }

        var rec = new GameSessionRecord
        {
            GameName = _activeGameName,
            GpuProfile = _activeProfileLabel,
            StartedAt = _startedAt,
            EndedAt = DateTime.Now,
            DurationSeconds = durationSec,
            AvgFps = fpsSamples.Count > 0 ? Math.Round(fpsSamples.Average(s => s.FpsCurrent), 1) : 0,
            OnePercentLowFps = fpsSamples.Count > 0 ? Math.Round(fpsSamples.Average(s => s.FpsOnePercentLow), 1) : 0,
            ZeroPointOnePctLowFps = low01Samples.Count > 0 ? Math.Round(low01Samples.Average(s => s.FpsZeroPointOnePercentLow), 1) : 0,
            AvgFrametimeMs = fpsSamples.Count > 0 ? Math.Round(fpsSamples.Average(s => s.FrametimeMs), 1) : 0,
            AvgGpuTempC = Math.Round(_activeSamples.Average(s => s.TempC), 1),
            MaxGpuTempC = _activeSamples.Max(s => s.TempC),
            MaxHotspotC = Math.Round(_activeSamples.Max(s => s.HotspotTempC), 1),
            AvgPowerW = Math.Round(_activeSamples.Average(s => s.PowerDrawW), 1),
            AvgVoltageMv = voltSamples.Count > 0 ? Math.Round(voltSamples.Average(s => s.VoltageMv), 0) : 0,
            AvgClockMhz = clkSamples.Count > 0 ? (int)Math.Round(clkSamples.Average(s => s.CoreClockMhz)) : 0,
            StutterCount = totalStutters,
            CpuStutters = _cpuStutters,
            GpuStutters = _gpuStutters,
            VramStutters = _vramStutters,
            WorstSpikeMs = Math.Round(_worstSpikeMs, 1),
            StutterDiagnosis = diag,
            FpsSparkline = sparkline,
            HitchBuckets = hitchBuckets.OrderBy(x => x).ToList(),
        };

        History.Insert(0, rec);
        if (History.Count > 40) History.RemoveRange(40, History.Count - 40);
        SaveHistory();
        _activeSamples.Clear();
        _stutterSampleIndices.Clear();
        SessionsChanged?.Invoke();
        return rec;
    }

    public (bool Ok, string Message) ExportCsv(string outputPath)
    {
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("StartedAt,Game,Profile,DurationSec,AvgFPS,OnePercentLowFPS,AvgFrametimeMs,AvgTempC,MaxTempC,MaxHotspotC,AvgPowerW,AvgVoltageMv,Stutters,CpuStutters,GpuStutters,VramStutters,WorstSpikeMs,EnergyWh");
            foreach (var r in History)
            {
                sb.AppendLine($"{r.StartedAt:yyyy-MM-dd HH:mm:ss},\"{r.GameName.Replace("\"", "")}\",\"{r.GpuProfile}\",{r.DurationSeconds},{r.AvgFps},{r.OnePercentLowFps},{r.AvgFrametimeMs},{r.AvgGpuTempC},{r.MaxGpuTempC},{r.MaxHotspotC},{r.AvgPowerW},{r.AvgVoltageMv},{r.StutterCount},{r.CpuStutters},{r.GpuStutters},{r.VramStutters},{r.WorstSpikeMs},{r.EnergyWh}");
            }
            File.WriteAllText(outputPath, sb.ToString(), Encoding.UTF8);
            return (true, $"Exported {History.Count} session benchmarks to {Path.GetFileName(outputPath)}.");
        }
        catch (Exception ex)
        {
            return (false, $"CSV export failed: {ex.Message}");
        }
    }

    private void LoadHistory()
    {
        try
        {
            if (File.Exists(_historyPath))
            {
                var list = JsonSerializer.Deserialize<List<GameSessionRecord>>(File.ReadAllText(_historyPath));
                if (list != null) History = list;
            }
        }
        catch { }
    }

    private void SaveHistory()
    {
        try { File.WriteAllText(_historyPath, JsonSerializer.Serialize(History, JsonOpts)); }
        catch { }
    }
}
