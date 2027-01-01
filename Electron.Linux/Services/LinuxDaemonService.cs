using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ElectronLinux.Models;

namespace ElectronLinux.Services;

/// <summary>
/// Privileged headless tuning daemon (Electron --daemon) + unprivileged Unix Domain Socket client.
/// Eliminates Wayland/X11 root-GUI crashes completely: the Avalonia UI always runs as the normal user
/// and sends strictly whitelisted JSON-RPC hardware tuning commands over /run/electron/electrond.sock.
/// </summary>
public static class LinuxDaemonClient
{
    public const string DefaultSocketPath = "/run/electron/electrond.sock";
    public static string SocketPath { get; set; } = DefaultSocketPath;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static DateTime _lastAvailCheckUtc = DateTime.MinValue;
    private static bool _cachedAvail;

    public static void InvalidateCache() => _lastAvailCheckUtc = DateTime.MinValue;

    public static bool IsAvailable(bool forceCheck = false)
    {
        if (!OperatingSystem.IsLinux()) return false;
        if (!forceCheck && (DateTime.UtcNow - _lastAvailCheckUtc).TotalSeconds < 2.0)
            return _cachedAvail;

        _lastAvailCheckUtc = DateTime.UtcNow;
        if (!Path.Exists(SocketPath))
        {
            _cachedAvail = false;
            return false;
        }
        var r = Call("ping", timeoutMs: 1200);
        _cachedAvail = r.Ok;
        return _cachedAvail;
    }

    public static (bool Ok, string Message) Call(string cmd, object? args = null, int timeoutMs = 4000)
    {
        if (!OperatingSystem.IsLinux() || !Path.Exists(SocketPath))
            return (false, "Electron background tuning daemon is not running.");

        try
        {
            using var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            sock.ReceiveTimeout = timeoutMs;
            sock.SendTimeout = timeoutMs;
            sock.Connect(new UnixDomainSocketEndPoint(SocketPath));

            string payload = JsonSerializer.Serialize(new DaemonRequest { Cmd = cmd, Args = args }) + "\n";
            byte[] sendBytes = Encoding.UTF8.GetBytes(payload);
            int sent = 0;
            while (sent < sendBytes.Length)
                sent += sock.Send(sendBytes, sent, sendBytes.Length - sent, SocketFlags.None);

            using var ms = new MemoryStream();
            var buf = new byte[4096];
            while (ms.Length < 32768)
            {
                int n = sock.Receive(buf);
                if (n <= 0) break;
                ms.Write(buf, 0, n);
                if (Array.IndexOf(buf, (byte)'\n', 0, n) >= 0) break;
            }

            string respLine = Encoding.UTF8.GetString(ms.ToArray()).Trim();
            if (string.IsNullOrEmpty(respLine))
                return (false, "Empty response from electron-daemon.");

            var resp = JsonSerializer.Deserialize<DaemonResponse>(respLine, JsonOpts);
            return resp != null
                ? (resp.Ok, resp.Message ?? "")
                : (false, "Invalid response from electron-daemon.");
        }
        catch (Exception ex)
        {
            _cachedAvail = false;
            return (false, $"Daemon IPC error: {ex.Message}");
        }
    }

    /// <summary>
    /// Installs &amp; enables electron-daemon.service + udev tuning rules via a single headless pkexec call.
    /// Zero root GUI windows are ever launched — works reliably on Wayland &amp; X11 across all Linux distros!
    /// </summary>
    public static (bool Ok, string Message) InstallAndStartDaemon()
    {
        if (!OperatingSystem.IsLinux())
            return (false, "Background tuning daemon is Linux-only.");
        if (IsAvailable(forceCheck: true))
            return (true, "Background tuning daemon is already active.");

        string? exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe))
            return (false, "Could not locate Electron executable path.");

        if (!LinuxEnvironment.IsRoot() && !LinuxEnvironment.CommandInPath("pkexec"))
            return (false, "PolicyKit (pkexec) not found. Install via terminal: sudo electron --install-daemon");

        string home = LinuxEnvironment.GetUserHome();
        string? sudoUser = Environment.GetEnvironmentVariable("SUDO_USER");
        string? envUser = Environment.GetEnvironmentVariable("USER");
        string user = !string.IsNullOrWhiteSpace(sudoUser) && !sudoUser.Equals("root", StringComparison.OrdinalIgnoreCase)
            ? sudoUser
            : (!string.IsNullOrWhiteSpace(envUser) && !envUser.Equals("root", StringComparison.OrdinalIgnoreCase)
                ? envUser
                : Path.GetFileName(home.TrimEnd('/')));
        string adminGroup = ResolveAdminGroup(user);
        string? managedDll = Environment.GetCommandLineArgs().FirstOrDefault();
        string? dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        bool isDotnetHost = Path.GetFileName(exe).StartsWith("dotnet", StringComparison.OrdinalIgnoreCase);

        // Install standalone binary into /usr/local/bin/electron-daemon (proper root:root 0755 + SELinux bin_t on Fedora/Bazzite,
        // and survives even if the user ran Electron from ~/Downloads!)
        string daemonExe = isDotnetHost ? exe : "/usr/local/bin/electron-daemon";
        string execStart = BuildDaemonExecStart(daemonExe, isDotnetHost ? managedDll : null, home, adminGroup);
        string unitContent = BuildSystemdUnit(execStart, home, dotnetRoot);
        string udevContent = BuildUdevRules(adminGroup);

        string tmpUnit = Path.Combine(Path.GetTempPath(), $"electron-daemon-{Guid.NewGuid():N}.service");
        string tmpUdev = Path.Combine(Path.GetTempPath(), $"electron-udev-{Guid.NewGuid():N}.rules");
        try
        {
            File.WriteAllText(tmpUnit, unitContent);
            File.WriteAllText(tmpUdev, udevContent);

            string copyBinCmd = isDotnetHost
                ? $"chcon -t bin_t '{exe}' 2>/dev/null || true; "
                : $"install -d /usr/local/bin && install -m 755 '{exe}' /usr/local/bin/electron-daemon && (chcon -t bin_t /usr/local/bin/electron-daemon 2>/dev/null || true) && ";

            string installCmd =
                copyBinCmd +
                $"install -m 644 '{tmpUnit}' /etc/systemd/system/electron-daemon.service && " +
                $"install -m 644 '{tmpUdev}' /etc/udev/rules.d/99-electron-tuning.rules && " +
                "(udevadm control --reload-rules 2>/dev/null || true) && " +
                "systemctl daemon-reload && " +
                "(systemctl reset-failed electron-daemon.service 2>/dev/null || true) && " +
                "systemctl enable electron-daemon.service && " +
                "systemctl restart electron-daemon.service";

            var psi = LinuxEnvironment.IsRoot()
                ? new ProcessStartInfo("/bin/sh")
                {
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                }
                : new ProcessStartInfo("pkexec")
                {
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                };
            if (!LinuxEnvironment.IsRoot())
                psi.ArgumentList.Add("/bin/sh");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(installCmd);

            using var p = Process.Start(psi);
            if (p == null) return (false, "Failed to start PolicyKit prompt.");
            var stdoutTask = p.StandardOutput.ReadToEndAsync();
            var stderrTask = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(60000))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return (false, "Daemon installation timed out waiting for authorization.");
            }
            _ = stdoutTask.Wait(1000);
            string stderr = stderrTask.Wait(1000) ? stderrTask.Result.Trim() : "";

            if (p.ExitCode is 126 or 127)
                return (false, "Authorization cancelled. Staying in Read-Only mode.");
            if (p.ExitCode != 0)
                return (false, $"Daemon install failed: {(string.IsNullOrEmpty(stderr) ? $"exit {p.ExitCode}" : stderr)}");

            // Wait up to 15s for first-time single-file extraction + daemon socket startup
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                if (IsAvailable(forceCheck: true))
                    return (true, "Background Tuning Daemon active! Zero password prompts on future launches.");
                Thread.Sleep(200);
            }
            return (false, "Daemon service started, but socket did not respond yet. Check: systemctl status electron-daemon");
        }
        catch (Exception ex)
        {
            return (false, $"Daemon setup error: {ex.Message}");
        }
        finally
        {
            try { if (File.Exists(tmpUnit)) File.Delete(tmpUnit); } catch { }
            try { if (File.Exists(tmpUdev)) File.Delete(tmpUdev); } catch { }
        }
    }

    public static string BuildDaemonExecStart(string exePath, string? managedDllPath, string userHome, string socketGroup)
    {
        var sb = new StringBuilder();
        sb.Append('"').Append(exePath).Append('"');
        if (!string.IsNullOrWhiteSpace(managedDllPath) &&
            Path.GetFileName(exePath).StartsWith("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append(" \"").Append(managedDllPath).Append('"');
        }
        sb.Append(" --daemon --user-home \"").Append(userHome).Append('"');
        if (!string.IsNullOrWhiteSpace(socketGroup))
            sb.Append(" --socket-group \"").Append(socketGroup).Append('"');
        return sb.ToString();
    }

    public static string BuildSystemdUnit(string execStart, string userHome, string? dotnetRoot = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[Unit]");
        sb.AppendLine("Description=Electron Hardware Tuning & Handheld Governor Daemon");
        sb.AppendLine("After=multi-user.target");
        sb.AppendLine();
        sb.AppendLine("[Service]");
        sb.AppendLine("Type=simple");
        sb.AppendLine("RuntimeDirectory=electron");
        sb.AppendLine("RuntimeDirectoryMode=0755");
        sb.AppendLine($"Environment=ELECTRON_USER_HOME={userHome}");
        sb.AppendLine("Environment=DOTNET_BUNDLE_EXTRACT_BASE_DIR=/tmp/electron-net-daemon");
        if (!string.IsNullOrWhiteSpace(dotnetRoot))
            sb.AppendLine($"Environment=DOTNET_ROOT={dotnetRoot}");
        sb.AppendLine($"ExecStart={execStart}");
        sb.AppendLine("Restart=on-failure");
        sb.AppendLine("RestartSec=2");
        sb.AppendLine();
        sb.AppendLine("[Install]");
        sb.AppendLine("WantedBy=multi-user.target");
        return sb.ToString();
    }

    public static string BuildUdevRules(string group = "wheel") =>
        "# Electron Linux Hardware Tuning udev rules (safe sysfs controls for local admin users)\n" +
        $"ACTION==\"add|change\", SUBSYSTEM==\"firmware-attributes\", KERNEL==\"asus-armoury\", RUN+=\"/bin/sh -c 'chmod 664 /sys/class/firmware-attributes/asus-armoury/attributes/*/current_value 2>/dev/null; chgrp {group} /sys/class/firmware-attributes/asus-armoury/attributes/*/current_value 2>/dev/null || true'\"\n" +
        $"ACTION==\"add|change\", SUBSYSTEM==\"hwmon\", ATTR{{name}}==\"asus_custom_fan_curve\", RUN+=\"/bin/sh -c 'chmod 664 /sys%p/pwm* 2>/dev/null; chgrp {group} /sys%p/pwm* 2>/dev/null || true'\"\n" +
        $"ACTION==\"add|change\", SUBSYSTEM==\"power_supply\", KERNEL==\"BAT*\", RUN+=\"/bin/sh -c 'chmod 664 /sys%p/charge_control_end_threshold 2>/dev/null; chgrp {group} /sys%p/charge_control_end_threshold 2>/dev/null || true'\"\n";

    internal static string ResolveAdminGroup(string user, string? etcGroupOverride = null)
    {
        try
        {
            string? groupContent = etcGroupOverride;
            if (groupContent == null && File.Exists("/etc/group"))
                groupContent = File.ReadAllText("/etc/group");

            if (!string.IsNullOrWhiteSpace(groupContent) && !string.IsNullOrWhiteSpace(user))
            {
                var userGroups = new HashSet<string>(StringComparer.Ordinal);
                foreach (string rawLine in groupContent.Split('\n'))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line[0] == '#') continue;
                    string[] parts = line.Split(':');
                    if (parts.Length < 4) continue;
                    string gName = parts[0].Trim();
                    if (string.IsNullOrEmpty(gName)) continue;
                    foreach (string member in parts[3].Split(',', StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (member.Trim().Equals(user, StringComparison.Ordinal))
                            userGroups.Add(gName);
                    }
                }
                if (userGroups.Contains("wheel")) return "wheel";
                if (userGroups.Contains("sudo")) return "sudo";
            }

            if (etcGroupOverride == null && OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(user))
            {
                using var idProc = Process.Start(new ProcessStartInfo("id")
                {
                    ArgumentList = { "-Gn", user },
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                });
                if (idProc != null && idProc.WaitForExit(1000) && idProc.ExitCode == 0)
                {
                    var groups = idProc.StandardOutput.ReadToEnd()
                        .Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    if (groups.Contains("wheel", StringComparer.Ordinal)) return "wheel";
                    if (groups.Contains("sudo", StringComparer.Ordinal)) return "sudo";
                    if (groups.Length > 0) return groups[0];
                }
            }
        }
        catch { }
        return string.IsNullOrWhiteSpace(user) ? "wheel" : user;
    }

    internal sealed class DaemonRequest
    {
        public string Cmd { get; set; } = "";
        public object? Args { get; set; }
    }

    internal sealed class DaemonResponse
    {
        public bool Ok { get; set; }
        public string Message { get; set; } = "";
    }
}

public sealed class LinuxDaemonServer : IDisposable
{
    private readonly string _socketPath;
    private readonly string? _socketGroup;
    private readonly LinuxSettingsStore _store;
    private readonly LinuxCpuSensorService _cpu;
    private readonly LinuxHandheldService _handheld;
    private readonly LinuxGpuService _gpu;
    private readonly LinuxHwmonFanService _pcFans;
    private readonly LinuxHealthAuditService _health;
    private readonly object _hwLock = new();
    private Socket? _listener;
    private bool _disposed;

    public LinuxDaemonServer(
        string socketPath,
        string? socketGroup = null,
        string? sysRootOverride = null,
        string? drmRootOverride = null,
        string? hwmonRootOverride = null,
        string? configDirOverride = null)
    {
        _socketPath = socketPath;
        _socketGroup = socketGroup;
        _store = new LinuxSettingsStore(configDirOverride);
        _cpu = new LinuxCpuSensorService();
        _handheld = new LinuxHandheldService(sysRootOverride, configDirOverride);
        _gpu = new LinuxGpuService(_cpu, drmRootOverride, _handheld);
        _pcFans = new LinuxHwmonFanService(hwmonRootOverride);
        _health = new LinuxHealthAuditService(_gpu, _handheld);

        // Restore persisted fan curves on daemon start so reboot preserves user curves
        try
        {
            var savedGpu = _store.Settings.GpuFanCurve;
            _gpu.FanCurve.TempLowC = savedGpu.TempLowC;
            _gpu.FanCurve.FanLowPct = savedGpu.FanLowPct;
            _gpu.FanCurve.TempMidC = savedGpu.TempMidC;
            _gpu.FanCurve.FanMidPct = savedGpu.FanMidPct;
            _gpu.FanCurve.TempHighC = savedGpu.TempHighC;
            _gpu.FanCurve.FanHighPct = savedGpu.FanHighPct;
            _gpu.FanCurve.HysteresisC = savedGpu.HysteresisC;
            _gpu.FanCurve.RampDelaySeconds = savedGpu.RampDelaySeconds;
            if (savedGpu.Enabled) _gpu.SetFanCurveEnabled(true);

            var savedPc = _store.Settings.PcFans;
            _pcFans.Config.TempSource = savedPc.TempSource;
            _pcFans.Config.TempLowC = savedPc.TempLowC;
            _pcFans.Config.FanLowPct = savedPc.FanLowPct;
            _pcFans.Config.TempMidC = savedPc.TempMidC;
            _pcFans.Config.FanMidPct = savedPc.FanMidPct;
            _pcFans.Config.TempHighC = savedPc.TempHighC;
            _pcFans.Config.FanHighPct = savedPc.FanHighPct;
            _pcFans.Config.HysteresisC = savedPc.HysteresisC;
            _pcFans.Config.RampDelaySeconds = savedPc.RampDelaySeconds;
            _pcFans.Config.EnabledChannels.Clear();
            _pcFans.Config.EnabledChannels.AddRange(savedPc.EnabledChannels);
            _pcFans.Config.ChannelOverrides.Clear();
            foreach (var kv in savedPc.ChannelOverrides)
                _pcFans.Config.ChannelOverrides[kv.Key] = kv.Value;
            if (savedPc.Enabled && _pcFans.IsSupported) _pcFans.SetEnabled(true);
        }
        catch { }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        string? dir = Path.GetDirectoryName(_socketPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
            if (OperatingSystem.IsLinux())
            {
                try
                {
                    File.SetUnixFileMode(dir,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                        UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                }
                catch { }
            }
        }
        // NOTE: In .NET on Linux, File.Exists() returns FALSE for Unix domain sockets (S_IFSOCK)!
        // Always use Path.Exists() + direct File.Delete() so daemon restarts never hit EADDRINUSE.
        if (Path.Exists(_socketPath))
            File.Delete(_socketPath);

        _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        _listener.Bind(new UnixDomainSocketEndPoint(_socketPath));
        _listener.Listen(16);

        ConfigureSocketPermissions();
        Console.WriteLine($"[electron-daemon] Listening on {_socketPath} (Handheld={_handheld.IsHandheld}, Backend={_handheld.Backend})");

        using var bgCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var bgTask = Task.Run(() => BackgroundGovernorLoopAsync(bgCts.Token), bgCts.Token);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                Socket client;
                try { client = await _listener.AcceptAsync(ct); }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }

                _ = Task.Run(() => HandleClient(client), ct);
            }
        }
        finally
        {
            bgCts.Cancel();
            try { await bgTask; } catch { }
            Cleanup();
        }
    }

    private void ConfigureSocketPermissions()
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            if (!string.IsNullOrWhiteSpace(_socketGroup))
            {
                using var ch = Process.Start(new ProcessStartInfo("chgrp")
                {
                    ArgumentList = { _socketGroup, _socketPath },
                    UseShellExecute = false,
                    RedirectStandardError = true,
                });
                ch?.WaitForExit(1000);
            }
            File.SetUnixFileMode(_socketPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite |
                UnixFileMode.GroupRead | UnixFileMode.GroupWrite);
        }
        catch { }
    }

    private async Task BackgroundGovernorLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                lock (_hwLock)
                {
                    bool needGpuPoll = _gpu.FanCurve.Enabled || _pcFans.Config.Enabled ||
                                       (_handheld.IsHandheld && _handheld.Settings.AutoTdp.Enabled);
                    if (needGpuPoll)
                    {
                        var g = _gpu.Poll();
                        if (_pcFans.Config.Enabled)
                            _pcFans.Tick(g.TempC, g.CpuTempC, g.CpuTempAvailable);
                        if (_handheld.IsHandheld)
                        {
                            var h = _handheld.Poll();
                            if (_handheld.Settings.AutoTdp.Enabled)
                                _handheld.TickAutoTdp(g.GpuLoadPercent, h.ApuPowerW);
                        }
                    }
                    else if (_handheld.IsHandheld && (_handheld.Settings.AcAutoSwitch || _handheld.Settings.TdpGuard))
                    {
                        _handheld.Poll();
                    }
                }
            }
            catch { }

            try { await Task.Delay(1500, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void HandleClient(Socket client)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 3000;
                client.SendTimeout = 3000;

                using var ms = new MemoryStream();
                var buf = new byte[4096];
                while (ms.Length < 262144)
                {
                    int n = client.Receive(buf);
                    if (n <= 0) break;
                    ms.Write(buf, 0, n);
                    if (Array.IndexOf(buf, (byte)'\n', 0, n) >= 0) break;
                }

                string line = Encoding.UTF8.GetString(ms.ToArray()).Trim();
                var resp = DispatchJson(line);
                var wire = new LinuxDaemonClient.DaemonResponse { Ok = resp.Ok, Message = resp.Message };
                byte[] outBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(wire) + "\n");
                int sent = 0;
                while (sent < outBytes.Length)
                {
                    int chunk = client.Send(outBytes, sent, outBytes.Length - sent, SocketFlags.None);
                    if (chunk <= 0) break;
                    sent += chunk;
                }
            }
            catch { }
        }
    }

    public (bool Ok, string Message) DispatchJson(string jsonLine)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonLine);
            var root = doc.RootElement;
            string cmd = root.TryGetProperty("Cmd", out var c1) ? (c1.GetString() ?? "")
                       : root.TryGetProperty("cmd", out var c2) ? (c2.GetString() ?? "") : "";
            JsonElement args = root.TryGetProperty("Args", out var a1) ? a1
                             : root.TryGetProperty("args", out var a2) ? a2 : default;

            if (cmd == "ping")
                return (true, $"electron-daemon v{LinuxUpdateCheckService.CurrentVersion} ready");

            // pc_fans_identify sleeps for 4-6s; execute outside _hwLock (LinuxHwmonFanService has its own lock)
            // so concurrent ping/telemetry/tuning calls never time out.
            if (cmd == "pc_fans_identify")
                return _pcFans.IdentifyChannelAsync(GetStr(args, "channelId"), Math.Clamp(GetInt(args, "durationMs", 4000), 100, 6000)).GetAwaiter().GetResult();

            lock (_hwLock)
            {
                return DispatchWhitelisted(cmd, args);
            }
        }
        catch (Exception ex)
        {
            return (false, $"Malformed daemon request: {ex.Message}");
        }
    }

    private (bool Ok, string Message) DispatchWhitelisted(string cmd, JsonElement a) => cmd switch
    {
        "gpu_apply_profile" => HandleGpuApplyProfile(a),
        "gpu_apply_custom" => _gpu.ApplyCustomTuning(GetInt(a, "vfOffset"), GetInt(a, "maxClockMhz"), GetInt(a, "powerWatts"), GetInt(a, "memOffsetMhz")),
        "gpu_reset_stock" => _gpu.ResetToStock(),
        "gpu_set_fan_curve" => HandleGpuFanCurve(a),

        "pc_fans_set_enabled" => _pcFans.SetEnabled(GetBool(a, "enabled")),
        "pc_fans_sync_config" => HandlePcFansSync(a),

        "hh_apply_preset" => _handheld.ApplyPreset(GetStr(a, "presetId")),
        "hh_set_tdp" => _handheld.SetTdp(GetInt(a, "splW"), GetNullableInt(a, "spptW"), GetNullableInt(a, "fpptW")),
        "hh_set_thermal" => _handheld.SetThermalProfile(GetStr(a, "profile")),
        "hh_set_fan_preset" => _handheld.ApplyHardwareFanPreset(GetStr(a, "preset")),
        "hh_set_fan_curve" => HandleHhFanCurve(a),
        "hh_set_cpu_boost" => _handheld.SetCpuBoost(GetBool(a, "enabled")),
        "hh_set_smt" => _handheld.SetCpuSmt(GetBool(a, "enabled")),
        "hh_set_cpu_max_clock" => _handheld.SetCpuMaxClock(GetInt(a, "maxMhz")),
        "hh_set_cpu_epp" => _handheld.SetCpuEpp(GetStr(a, "epp")),
        "hh_set_gpu_clock" => _handheld.SetGpuClockRange(GetInt(a, "minMhz"), GetInt(a, "maxMhz")),
        "hh_set_charge_limit" => _handheld.SetChargeLimit(GetInt(a, "limitPct")),
        "hh_set_boot_sound" => _handheld.SetBootSound(GetBool(a, "enabled")),
        "hh_set_mcu_powersave" => _handheld.SetMcuPowersave(GetBool(a, "enabled")),
        "hh_factory_auto" => HandleHhFactoryAuto(),

        "health_apply_fix" => HandleHealthFix(GetStr(a, "id")),
        _ => (false, $"Rejected unknown or non-whitelisted command '{cmd}'."),
    };

    private (bool Ok, string Message) HandleGpuApplyProfile(JsonElement a)
    {
        string id = GetStr(a, "profileId");
        var custom = new List<CustomGpuProfile>();
        if (a.ValueKind == JsonValueKind.Object && a.TryGetProperty("customProfiles", out var cpEl) && cpEl.ValueKind == JsonValueKind.Array)
        {
            custom = JsonSerializer.Deserialize<List<CustomGpuProfile>>(cpEl.GetRawText(),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();
        }
        return _gpu.ApplyProfile(id, custom);
    }

    private (bool Ok, string Message) HandleGpuFanCurve(JsonElement a)
    {
        _gpu.FanCurve.TempLowC = GetInt(a, "tempLowC", _gpu.FanCurve.TempLowC);
        _gpu.FanCurve.FanLowPct = GetInt(a, "fanLowPct", _gpu.FanCurve.FanLowPct);
        _gpu.FanCurve.TempMidC = GetInt(a, "tempMidC", _gpu.FanCurve.TempMidC);
        _gpu.FanCurve.FanMidPct = GetInt(a, "fanMidPct", _gpu.FanCurve.FanMidPct);
        _gpu.FanCurve.TempHighC = GetInt(a, "tempHighC", _gpu.FanCurve.TempHighC);
        _gpu.FanCurve.FanHighPct = GetInt(a, "fanHighPct", _gpu.FanCurve.FanHighPct);
        _gpu.FanCurve.HysteresisC = GetInt(a, "hysteresisC", _gpu.FanCurve.HysteresisC);
        _gpu.FanCurve.RampDelaySeconds = GetInt(a, "rampDelaySeconds", _gpu.FanCurve.RampDelaySeconds);
        return _gpu.SetFanCurveEnabled(GetBool(a, "enabled"));
    }

    private (bool Ok, string Message) HandlePcFansSync(JsonElement a)
    {
        var cfg = JsonSerializer.Deserialize<PcFanConfig>(a.GetRawText(),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (cfg == null) return (false, "Invalid PcFanConfig payload.");

        var prevEnabled = new HashSet<string>(_pcFans.Config.EnabledChannels, StringComparer.OrdinalIgnoreCase);
        var nextEnabled = new HashSet<string>(cfg.EnabledChannels, StringComparer.OrdinalIgnoreCase);

        _pcFans.Config.TempSource = cfg.TempSource;
        _pcFans.Config.TempLowC = cfg.TempLowC;
        _pcFans.Config.FanLowPct = cfg.FanLowPct;
        _pcFans.Config.TempMidC = cfg.TempMidC;
        _pcFans.Config.FanMidPct = cfg.FanMidPct;
        _pcFans.Config.TempHighC = cfg.TempHighC;
        _pcFans.Config.FanHighPct = cfg.FanHighPct;
        _pcFans.Config.HysteresisC = cfg.HysteresisC;
        _pcFans.Config.RampDelaySeconds = cfg.RampDelaySeconds;
        _pcFans.Config.EnabledChannels.Clear();
        _pcFans.Config.EnabledChannels.AddRange(cfg.EnabledChannels);
        _pcFans.Config.ChannelOverrides.Clear();
        foreach (var kv in cfg.ChannelOverrides)
            _pcFans.Config.ChannelOverrides[kv.Key] = kv.Value;

        foreach (string removed in prevEnabled)
        {
            if (!nextEnabled.Contains(removed))
                _pcFans.RestoreChannelBios(removed);
        }

        return _pcFans.SetEnabled(cfg.Enabled);
    }

    private (bool Ok, string Message) HandleHhFanCurve(JsonElement a)
    {
        var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var fan1 = a.ValueKind == JsonValueKind.Object && a.TryGetProperty("fan1", out var f1)
            ? JsonSerializer.Deserialize<List<HandheldFanPoint>>(f1.GetRawText(), opts) : null;
        var fan2 = a.ValueKind == JsonValueKind.Object && a.TryGetProperty("fan2", out var f2)
            ? JsonSerializer.Deserialize<List<HandheldFanPoint>>(f2.GetRawText(), opts) : null;
        string presetName = GetStr(a, "presetName", "custom");
        return _handheld.ApplyHardwareFanCurve(fan1 ?? new(), fan2 ?? new(), presetName);
    }

    private (bool Ok, string Message) HandleHhFactoryAuto()
    {
        _handheld.SetGpuClockRange(0, 0);
        var res = _handheld.ApplyPreset("balanced");
        _handheld.ApplyHardwareFanPreset("auto", saveToSettings: true);
        return res;
    }

    private (bool Ok, string Message) HandleHealthFix(string id)
    {
        if (id is not ("max-map-count" or "cpu-governor" or "battery-care"))
            return (false, $"Health fix '{id}' is not whitelisted for daemon execution.");
        return _health.ApplyFix(id);
    }

    private static string GetStr(JsonElement el, string prop, string fb = "") =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? fb) : fb;

    private static int GetInt(JsonElement el, string prop, int fb = 0) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.TryGetInt32(out int i) ? i : fb;

    private static int? GetNullableInt(JsonElement el, string prop) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.TryGetInt32(out int i) ? i : null;

    private static bool GetBool(JsonElement el, string prop, bool fb = false) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) &&
        (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)
            ? v.GetBoolean() : fb;

    private void Cleanup()
    {
        try { _pcFans.RestoreAllBiosDefaults(); } catch { }
        try { _gpu.RestoreGpuBiosFan(); } catch { }
        try { _listener?.Close(); } catch { }
        try { if (Path.Exists(_socketPath)) File.Delete(_socketPath); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Cleanup();
        try { _gpu.Dispose(); } catch { }
        try { _pcFans.Dispose(); } catch { }
        try { _handheld.Dispose(); } catch { }
    }
}
