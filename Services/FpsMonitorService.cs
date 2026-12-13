using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace ElectronNative.Services;

/// <summary>
/// Optional MIT-licensed Intel PresentMon ETW FPS/1%-Low/Frametime collector.
/// Injects ZERO DLLs into games (100% Anti-Cheat safe).
/// </summary>
public sealed class FpsMonitorService : IDisposable
{
    private static readonly HashSet<string> IgnoredDesktopApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "dwm.exe", "Electron.exe", "explorer.exe", "SearchHost.exe", "ShellExperienceHost.exe",
        "StartMenuExperienceHost.exe", "TextInputHost.exe", "ShellHost.exe", "ApplicationFrameHost.exe",
        "SystemSettings.exe", "Taskmgr.exe", "CrossDeviceResume.exe", "LockApp.exe",
        "Code.exe", "devenv.exe", "WindowsTerminal.exe", "powershell.exe", "pwsh.exe",
        "Discord.exe", "Spotify.exe", "Slack.exe", "Teams.exe", "ms-teams.exe",
        "chrome.exe", "msedge.exe", "msedgewebview2.exe", "brave.exe", "firefox.exe", "opera.exe",
        "steam.exe", "steamwebhelper.exe", "EpicGamesLauncher.exe", "EALauncher.exe", "EADesktop.exe",
        "Battle.net.exe", "RiotClientUx.exe", "RiotClientServices.exe", "XboxPcApp.exe",
        "NVIDIA Overlay.exe", "nvcontainer.exe", "lghub.exe", "lghub_system_tray.exe",
        "obs64.exe", "PDFMonitor.exe", "Widgets.exe", "PhoneExperienceHost.exe",
    };

    private readonly string _toolsDir;
    private readonly string _exePath;
    private readonly string _logPath;
    private readonly object _lock = new();
    private readonly Queue<(DateTime Time, double FrameTimeMs, double GpuBusyMs, double CpuBusyMs, string Process)> _window = new();

    private Process? _proc;
    private int _colApp = -1;
    private int _colMsBetween = -1;
    private int _colGpuBusy = -1;
    private int _colCpuBusy = -1;
    private int _pendingCpuStutters;
    private int _pendingGpuStutters;
    private double _pendingWorstSpikeMs;
    private double _rollingAvgMs = 16.6;
    private bool _running;
    private DateTime _lastStartAttempt = DateTime.MinValue;
    private int _linesParsed;
    private string _statusMessage = "Not installed (optional MIT ETW engine)";

    public bool IsInstalled => File.Exists(_exePath);
    public bool IsRunning => _running && _proc != null && !_proc.HasExited;
    public bool IsBlockedByAntiCheat { get; private set; }
    public bool UserPaused { get; set; }
    public string StatusMessage => _statusMessage;
    public string ExecutablePath => _exePath;

    public FpsMonitorService(string dataDir)
    {
        _toolsDir = Path.Combine(dataDir, "tools");
        _exePath = Path.Combine(_toolsDir, "PresentMon.exe");
        _logPath = Path.Combine(dataDir, "presentmon.log");
        if (IsInstalled)
        {
            _statusMessage = "Installed (ready)";
        }
    }

    private void AppendLog(string msg)
    {
        try
        {
            File.AppendAllText(_logPath, $"[{DateTime.Now:HH:mm:ss}] {msg}{Environment.NewLine}");
        }
        catch { }
    }

    private void TerminateExistingEtwSession()
    {
        try
        {
            if (!IsInstalled) return;
            using var killer = Process.Start(new ProcessStartInfo
            {
                FileName = _exePath,
                Arguments = "--terminate_existing_session --session_name ElectronFPS",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            killer?.WaitForExit(1500);
        }
        catch { }
    }

    public (bool Ok, string Message) Start()
    {
        if (!IsInstalled)
            return (false, "PresentMon.exe not installed yet. Click 'Install Intel PresentMon' first.");

        if (IsRunning)
            return (true, "Intel PresentMon ETW FPS monitor is already active.");

        // Avoid tight restart loops if ETW permissions fail
        if ((DateTime.UtcNow - _lastStartAttempt).TotalSeconds < 4.0)
            return (false, _statusMessage);
        _lastStartAttempt = DateTime.UtcNow;

        try
        {
            try { File.WriteAllText(_logPath, ""); } catch { }
            // Cleanly close any orphaned kernel ETW session left behind by a prior hard exit!
            TerminateExistingEtwSession();

            var args = "--stop_existing_session --session_name ElectronFPS --v2_metrics --output_stdout --no_console_stats --no_track_input --exclude dwm.exe --exclude Electron.exe --exclude explorer.exe --exclude SearchHost.exe --exclude ShellExperienceHost.exe --exclude StartMenuExperienceHost.exe --exclude TextInputHost.exe --exclude Code.exe --exclude Discord.exe --exclude brave.exe --exclude chrome.exe --exclude msedge.exe --exclude msedgewebview2.exe --exclude firefox.exe --exclude steamwebhelper.exe --exclude steam.exe --exclude Spotify.exe";
            AppendLog($"Starting: {args}");

            var psi = new ProcessStartInfo
            {
                FileName = _exePath,
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            _proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            _colApp = -1;
            _colMsBetween = -1;
            _colGpuBusy = -1;
            _colCpuBusy = -1;
            _linesParsed = 0;

            _proc.OutputDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                    ParseCsvLine(e.Data);
            };
            _proc.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    string err = e.Data.Trim();
                    AppendLog($"STDERR: {err}");
                    if (err.Contains("access denied", StringComparison.OrdinalIgnoreCase) && NvmlService.IsAdministrator())
                    {
                        IsBlockedByAntiCheat = true;
                        _statusMessage = "Anti-cheat locked ETW — restart game while Electron is already running";
                    }
                    else
                    {
                        _statusMessage = err;
                    }
                }
            };
            _proc.Exited += (_, _) =>
            {
                int code = -1;
                try { code = _proc?.ExitCode ?? -1; } catch { }
                AppendLog($"Exited (code={code}, lines={_linesParsed})");
                _running = false;
                if (_statusMessage.StartsWith("Live"))
                    _statusMessage = $"Stopped (code {code})";
            };

            if (!_proc.Start())
                return (false, "Failed to start PresentMon.exe.");

            _proc.BeginOutputReadLine();
            _proc.BeginErrorReadLine();
            _running = true;
            IsBlockedByAntiCheat = false;
            _statusMessage = "Live (ETW zero-injection FPS capture active)";
            AppendLog($"Started PID {_proc.Id}");
            return (true, _statusMessage);
        }
        catch (Exception ex)
        {
            _running = false;
            _statusMessage = ex.Message;
            AppendLog($"Start exception: {ex.Message}");
            return (false, $"Could not start PresentMon: {ex.Message}");
        }
    }

    public void Stop()
    {
        _running = false;
        try
        {
            // Ask PresentMon to close its ETW trace cleanly first so no orphaned kernel session remains
            TerminateExistingEtwSession();
            if (_proc != null && !_proc.HasExited)
            {
                if (!_proc.WaitForExit(800))
                    _proc.Kill(entireProcessTree: true);
            }
        }
        catch { }
        finally
        {
            _proc?.Dispose();
            _proc = null;
            lock (_lock) _window.Clear();
            _statusMessage = IsInstalled ? "Installed (stopped)" : "Not installed";
        }
    }

    private void ParseCsvLine(string line)
    {
        var parts = line.Split(',');
        if (parts.Length < 4) return;

        if (_colMsBetween < 0)
        {
            for (int i = 0; i < parts.Length; i++)
            {
                string h = parts[i].Trim().ToLowerInvariant();
                if (h == "application") _colApp = i;
                else if (h == "frametime" || h == "msbetweenpresents" || h == "msbetweendisplaychange")
                {
                    if (_colMsBetween < 0 || h == "frametime") _colMsBetween = i;
                }
                else if (h == "gpubusy") _colGpuBusy = i;
                else if (h == "cpubusy") _colCpuBusy = i;
            }
            if (_colMsBetween >= 0)
                AppendLog($"CSV Header parsed: app={_colApp}, ft={_colMsBetween}, gpu={_colGpuBusy}, cpu={_colCpuBusy}");
            return;
        }

        if (_colMsBetween >= parts.Length) return;
        if (!double.TryParse(parts[_colMsBetween], NumberStyles.Float, CultureInfo.InvariantCulture, out double ms)) return;
        if (ms <= 0.1 || ms > 1000.0) return;

        _linesParsed++;
        if (_linesParsed == 1)
            AppendLog($"First frame captured: app={parts[Math.Max(0, _colApp)]}, ft={ms:F2}ms");

        double gpuBusy = 0;
        if (_colGpuBusy >= 0 && _colGpuBusy < parts.Length)
            double.TryParse(parts[_colGpuBusy], NumberStyles.Float, CultureInfo.InvariantCulture, out gpuBusy);
        double cpuBusy = 0;
        if (_colCpuBusy >= 0 && _colCpuBusy < parts.Length)
            double.TryParse(parts[_colCpuBusy], NumberStyles.Float, CultureInfo.InvariantCulture, out cpuBusy);

        string app = (_colApp >= 0 && _colApp < parts.Length) ? parts[_colApp].Trim() : "Game";
        if (string.IsNullOrEmpty(app)) app = "Game";

        var now = DateTime.UtcNow;
        lock (_lock)
        {
            // Real-time Frametime Hitch / Stutter Classifier (PresentMon GPUBusy vs FrameTime!)
            if (ms >= 25.0 && _rollingAvgMs > 2.0 && ms >= _rollingAvgMs * 2.2)
            {
                if (ms > _pendingWorstSpikeMs) _pendingWorstSpikeMs = ms;
                if (gpuBusy > 0.2 && (gpuBusy / ms) >= 0.78)
                    _pendingGpuStutters++;
                else
                    _pendingCpuStutters++;
            }
            else if (ms < 80.0)
            {
                _rollingAvgMs = (_rollingAvgMs * 0.94) + (ms * 0.06);
            }

            _window.Enqueue((now, ms, gpuBusy, cpuBusy, app));
            var cutoff = now.AddSeconds(-2.0);
            while (_window.Count > 0 && _window.Peek().Time < cutoff)
                _window.Dequeue();
        }
    }

    /// <summary>
    /// Drains newly observed per-frame stutter counts since last call so SessionLogger
    /// can correlate them with live VRAM/thermal telemetry.
    /// </summary>
    public (int CpuStutters, int GpuStutters, double WorstSpikeMs) DrainStutterDelta()
    {
        lock (_lock)
        {
            var result = (_pendingCpuStutters, _pendingGpuStutters, Math.Round(_pendingWorstSpikeMs, 1));
            _pendingCpuStutters = 0;
            _pendingGpuStutters = 0;
            _pendingWorstSpikeMs = 0;
            return result;
        }
    }

    public (double Fps, double OnePercentLow, double FrametimeMs, double GpuBusyMs, double CpuBusyMs, string? ProcessName) GetLatest(string? preferredExe = null)
    {
        if (!IsRunning) return (0, 0, 0, 0, 0, null);

        var now = DateTime.UtcNow;
        var cutoff = now.AddSeconds(-2.0);
        List<(double Ms, double GpuBusy, double CpuBusy, string App)> recent;

        lock (_lock)
        {
            while (_window.Count > 0 && _window.Peek().Time < cutoff)
                _window.Dequeue();

            if (_window.Count < 3) return (0, 0, 0, 0, 0, null);
            recent = _window.Select(x => (x.FrameTimeMs, x.GpuBusyMs, x.CpuBusyMs, x.Process)).ToList();
        }

        var groups = recent
            .Where(x => !IgnoredDesktopApps.Contains(x.App) && !IgnoredDesktopApps.Contains(x.App + ".exe"))
            .GroupBy(x => x.App, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .ToList();

        if (groups.Count == 0) return (0, 0, 0, 0, 0, null);

        IGrouping<string, (double Ms, double GpuBusy, double CpuBusy, string App)>? topApp = null;
        if (!string.IsNullOrWhiteSpace(preferredExe))
        {
            string bare = preferredExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? preferredExe[..^4] : preferredExe;
            topApp = groups.FirstOrDefault(g =>
                g.Count() >= 3 &&
                (g.Key.Equals(preferredExe, StringComparison.OrdinalIgnoreCase) ||
                 g.Key.Equals(bare, StringComparison.OrdinalIgnoreCase) ||
                 g.Key.Equals(bare + ".exe", StringComparison.OrdinalIgnoreCase)));
        }
        topApp ??= groups.First();

        var frameTimes = topApp.Select(x => x.Ms).OrderBy(x => x).ToList();
        if (frameTimes.Count < 3) return (0, 0, 0, 0, 0, null);

        double avgMs = frameTimes.Average();
        var validGpu = topApp.Where(x => x.GpuBusy > 0.05 && x.GpuBusy < 500).Select(x => x.GpuBusy).ToList();
        var validCpu = topApp.Where(x => x.CpuBusy > 0.05 && x.CpuBusy < 500).Select(x => x.CpuBusy).ToList();
        double avgGpuBusy = validGpu.Count > 0 ? Math.Round(validGpu.Average(), 2) : 0;
        double avgCpuBusy = validCpu.Count > 0 ? Math.Round(validCpu.Average(), 2) : 0;

        int idx99 = Math.Clamp((int)Math.Floor(frameTimes.Count * 0.99), 0, frameTimes.Count - 1);
        double p99Ms = frameTimes[idx99];

        double fps = Math.Round(1000.0 / avgMs, 0);
        double low1 = Math.Round(1000.0 / Math.Max(0.1, p99Ms), 0);
        return (fps, low1, Math.Round(avgMs, 1), avgGpuBusy, avgCpuBusy, topApp.Key);
    }

    public async Task<(bool Ok, string Message)> DownloadOfficialPresentMonAsync()
    {
        try
        {
            Directory.CreateDirectory(_toolsDir);
            using var http = new HttpClient();
            http.DefaultRequestHeaders.UserAgent.ParseAdd("ElectronGamingControlCenter/2.0");
            http.Timeout = TimeSpan.FromSeconds(30);

            var releaseJson = await http.GetStringAsync("https://api.github.com/repos/GameTechDev/PresentMon/releases/latest");
            using var doc = JsonDocument.Parse(releaseJson);
            string? downloadUrl = null;
            string? assetName = null;

            if (doc.RootElement.TryGetProperty("assets", out var assets))
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = asset.GetProperty("name").GetString() ?? "";
                    if (name.StartsWith("PresentMon-", StringComparison.OrdinalIgnoreCase) &&
                        name.EndsWith("-x64.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        downloadUrl = asset.GetProperty("browser_download_url").GetString();
                        assetName = name;
                        break;
                    }
                }
            }

            if (string.IsNullOrEmpty(downloadUrl))
                return (false, "Could not locate x64 PresentMon binary on official GitHub releases.");

            var bytes = await http.GetByteArrayAsync(downloadUrl);
            await File.WriteAllBytesAsync(_exePath, bytes);
            _statusMessage = $"Installed ({assetName})";
            return (true, $"Downloaded official MIT {assetName} ({bytes.Length / 1024} KB).");
        }
        catch (Exception ex)
        {
            return (false, $"PresentMon download failed: {ex.Message}");
        }
    }

    public void Dispose()
    {
        Stop();
    }
}
