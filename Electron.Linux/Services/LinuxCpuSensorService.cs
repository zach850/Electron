using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace ElectronLinux.Services;

public static class LinuxEnvironment
{
    [DllImport("libc")]
    private static extern uint geteuid();

    public static bool IsRoot()
    {
        try
        {
            return OperatingSystem.IsLinux() && geteuid() == 0;
        }
        catch
        {
            return false;
        }
    }

    public static string? ElevatedReadyFile { get; set; }

    public static void SignalElevatedReady()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(ElevatedReadyFile))
                File.WriteAllText(ElevatedReadyFile, "ready\n");
        }
        catch { }
    }

    public static string GetUserHome()
    {
        string? explicitHome = Environment.GetEnvironmentVariable("ELECTRON_USER_HOME");
        if (!string.IsNullOrWhiteSpace(explicitHome) && Directory.Exists(explicitHome))
            return explicitHome;

        string? sudoUser = Environment.GetEnvironmentVariable("SUDO_USER");
        if (!string.IsNullOrWhiteSpace(sudoUser))
        {
            string h = Path.Combine("/home", sudoUser);
            if (Directory.Exists(h)) return h;
        }
        string? pkUid = Environment.GetEnvironmentVariable("PKEXEC_UID");
        if (!string.IsNullOrWhiteSpace(pkUid) && File.Exists("/etc/passwd"))
        {
            try
            {
                foreach (string line in File.ReadLines("/etc/passwd"))
                {
                    var parts = line.Split(':');
                    if (parts.Length >= 6 && parts[2] == pkUid && Directory.Exists(parts[5]))
                        return parts[5];
                }
            }
            catch { }
        }
        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    public static string? ResolveDisplay(string? envDisplay = null, string x11SocketsDir = "/tmp/.X11-unix")
    {
        string? d = envDisplay ?? Environment.GetEnvironmentVariable("DISPLAY");
        if (!string.IsNullOrWhiteSpace(d)) return d.Trim();
        try
        {
            if (Directory.Exists(x11SocketsDir))
            {
                var sock = Directory.GetFiles(x11SocketsDir, "X*")
                    .Select(Path.GetFileName)
                    .Where(n => n != null && n.Length > 1 && n[1..].All(char.IsDigit))
                    .OrderBy(n => int.Parse(n![1..], CultureInfo.InvariantCulture))
                    .FirstOrDefault();
                if (!string.IsNullOrEmpty(sock)) return ":" + sock[1..];
            }
        }
        catch { }
        return null;
    }

    public static string? ResolveXAuthority(string? envXauth = null, string? xdgRuntimeDir = null, string? userHome = null)
    {
        string? xa = envXauth ?? Environment.GetEnvironmentVariable("XAUTHORITY");
        if (!string.IsNullOrWhiteSpace(xa) && File.Exists(xa)) return xa;

        string? xdg = xdgRuntimeDir ?? Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrWhiteSpace(xdg) && Directory.Exists(xdg))
        {
            try
            {
                foreach (string pattern in new[] { "xauth_*", ".mutter-Xwaylandauth.*" })
                {
                    string? found = Directory.GetFiles(xdg, pattern)
                        .OrderByDescending(f => { try { return File.GetLastWriteTimeUtc(f); } catch { return DateTime.MinValue; } })
                        .FirstOrDefault();
                    if (!string.IsNullOrEmpty(found)) return found;
                }
            }
            catch { }
        }

        string home = userHome ?? GetUserHome();
        string dotXauth = Path.Combine(home, ".Xauthority");
        return File.Exists(dotXauth) ? dotXauth : xa;
    }

    public static List<string> BuildElevationArgs(
        string exePath,
        string? managedDllPath,
        string readyFilePath,
        string userHome,
        string? display,
        string? waylandDisplay,
        string? xauth,
        string? xdgRuntimeDir,
        string? sessionType,
        string? currentDesktop = null,
        string? dbusAddr = null,
        string? dotnetRoot = null)
    {
        var args = new List<string> { "env" };
        if (!string.IsNullOrWhiteSpace(display)) args.Add($"DISPLAY={display}");
        if (!string.IsNullOrWhiteSpace(waylandDisplay)) args.Add($"WAYLAND_DISPLAY={waylandDisplay}");
        if (!string.IsNullOrWhiteSpace(xauth)) args.Add($"XAUTHORITY={xauth}");
        if (!string.IsNullOrWhiteSpace(xdgRuntimeDir)) args.Add($"XDG_RUNTIME_DIR={xdgRuntimeDir}");
        if (!string.IsNullOrWhiteSpace(sessionType)) args.Add($"XDG_SESSION_TYPE={sessionType}");
        if (!string.IsNullOrWhiteSpace(currentDesktop)) args.Add($"XDG_CURRENT_DESKTOP={currentDesktop}");
        if (!string.IsNullOrWhiteSpace(dbusAddr)) args.Add($"DBUS_SESSION_BUS_ADDRESS={dbusAddr}");
        if (!string.IsNullOrWhiteSpace(dotnetRoot)) args.Add($"DOTNET_ROOT={dotnetRoot}");

        // Keep single-file .NET native extraction in /tmp so root NEVER collides with or poisons $HOME/.net
        args.Add("DOTNET_BUNDLE_EXTRACT_BASE_DIR=/tmp/electron-net-root");
        args.Add($"ELECTRON_USER_HOME={userHome}");
        args.Add($"XDG_CONFIG_HOME={Path.Combine(userHome, ".config")}");

        args.Add(exePath);
        if (!string.IsNullOrWhiteSpace(managedDllPath) &&
            Path.GetFileName(exePath).StartsWith("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            args.Add(managedDllPath);
        }
        args.Add("--elevated-ready-file");
        args.Add(readyFilePath);
        return args;
    }

    public static (bool Ok, string Message) RelaunchAsRoot()
    {
        if (!OperatingSystem.IsLinux())
            return (false, "Root elevation is only supported on Linux.");
        if (IsRoot())
            return (true, "Already running with root tuning privileges.");

        string? exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe))
            return (false, "Could not determine Electron executable path.");

        if (!CommandInPath("pkexec"))
            return (false, "PolicyKit (pkexec) not found. Launch from terminal with: sudo -E electron");

        string readyFile = Path.Combine(Path.GetTempPath(), $"electron-elevated-{Guid.NewGuid():N}.ready");
        try { if (File.Exists(readyFile)) File.Delete(readyFile); } catch { }

        try
        {
            string home = GetUserHome();
            string? xdg = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            string? display = ResolveDisplay();
            string? wayland = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY");
            string? xauth = ResolveXAuthority(xdgRuntimeDir: xdg, userHome: home);
            string? sessionType = Environment.GetEnvironmentVariable("XDG_SESSION_TYPE");
            string? desktop = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP");
            string? dbus = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
            string? dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");

            // Allow local root X11/XWayland access best-effort so pkexec GUI opens cleanly on Wayland/X11
            if (CommandInPath("xhost") && !string.IsNullOrWhiteSpace(display))
            {
                try
                {
                    var xhPsi = new ProcessStartInfo("xhost")
                    {
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    xhPsi.ArgumentList.Add("+SI:localuser:root");
                    xhPsi.Environment["DISPLAY"] = display;
                    if (!string.IsNullOrWhiteSpace(xauth)) xhPsi.Environment["XAUTHORITY"] = xauth;
                    using var xh = Process.Start(xhPsi);
                    xh?.WaitForExit(800);
                }
                catch { }
            }

            string? managedDll = Environment.GetCommandLineArgs().FirstOrDefault();
            var pkArgs = BuildElevationArgs(exe, managedDll, readyFile, home, display, wayland, xauth, xdg, sessionType, desktop, dbus, dotnetRoot);

            var psi = new ProcessStartInfo("pkexec")
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = false,
            };
            foreach (string a in pkArgs) psi.ArgumentList.Add(a);

            var proc = Process.Start(psi);
            if (proc == null)
                return (false, "Could not launch pkexec. Run 'sudo -E electron' in terminal.");

            // Drain stderr asynchronously so we can report the EXACT reason if the elevated GUI fails to open
            var stderrLines = new System.Collections.Concurrent.ConcurrentQueue<string>();
            proc.ErrorDataReceived += (_, ev) =>
            {
                if (!string.IsNullOrWhiteSpace(ev.Data))
                    stderrLines.Enqueue(ev.Data.Trim());
            };
            proc.BeginErrorReadLine();

            // Wait until the elevated Electron window ACTUALLY signals ready (up to 60s for typing password),
            // or pkexec/child exits early. NEVER close the parent blindly while password prompt is open!
            var deadline = DateTime.UtcNow.AddSeconds(60);
            while (DateTime.UtcNow < deadline)
            {
                if (File.Exists(readyFile))
                {
                    try { File.Delete(readyFile); } catch { }
                    return (true, "Root Electron window opened — switching over...");
                }

                if (proc.HasExited)
                {
                    // Brief wait for async stderr flush
                    System.Threading.Thread.Sleep(150);
                    string err = string.Join(" | ", stderrLines.Take(3));
                    if (proc.ExitCode is 126 or 127)
                        return (false, "Root authentication cancelled. Staying in Read-Only mode.");
                    string detail = string.IsNullOrWhiteSpace(err)
                        ? $"exit code {proc.ExitCode}"
                        : err;
                    return (false, $"Elevated window failed to start ({detail}). Try running 'sudo -E electron' in terminal.");
                }

                System.Threading.Thread.Sleep(120);
            }

            return (false, "Timed out waiting for elevated Electron window. Staying in Read-Only mode.");
        }
        catch (Exception ex)
        {
            return (false, $"pkexec failed ({ex.Message}). Run 'sudo -E electron' in terminal to unlock tuning.");
        }
        finally
        {
            try { if (File.Exists(readyFile)) File.Delete(readyFile); } catch { }
        }
    }

    public static bool CommandInPath(string cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return false;
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv)) return false;
        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string full = Path.Combine(dir, cmd);
                if (File.Exists(full)) return true;
            }
            catch { }
        }
        return false;
    }
}

public sealed class LinuxCpuSensorService
{
    public string CpuName { get; private set; } = "Linux CPU";
    private string? _cpuTempFile;
    private long _prevTotal;
    private long _prevIdle;

    public LinuxCpuSensorService()
    {
        CpuName = ReadCpuModelName();
        _cpuTempFile = FindCpuTempSysfsFile();
        SampleCpuLoad(); // prime delta counters
    }

    public (int LoadPercent, double TempC, bool TempAvailable, int ClockMhz, double RamUsedGb, double RamTotalGb) Poll()
    {
        int load = SampleCpuLoad();
        int mhz = ReadAvgCpuMhz();
        var (ramUsed, ramTotal) = ReadMemoryGb();
        var (tempOk, tempC) = ReadCpuTempC();
        return (load, tempC, tempOk, mhz, ramUsed, ramTotal);
    }

    private static string ReadCpuModelName()
    {
        try
        {
            if (!File.Exists("/proc/cpuinfo")) return "Linux CPU";
            foreach (string line in File.ReadLines("/proc/cpuinfo"))
            {
                if (line.StartsWith("model name", StringComparison.OrdinalIgnoreCase))
                {
                    int idx = line.IndexOf(':');
                    if (idx > 0) return line[(idx + 1)..].Trim();
                }
            }
        }
        catch { }
        return "Linux CPU";
    }

    private int SampleCpuLoad()
    {
        try
        {
            if (!File.Exists("/proc/stat")) return 0;
            string? first = File.ReadLines("/proc/stat").FirstOrDefault();
            if (string.IsNullOrWhiteSpace(first)) return 0;
            var parts = first.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 5) return 0;

            long user = ParseLong(parts[1]);
            long nice = ParseLong(parts[2]);
            long system = ParseLong(parts[3]);
            long idle = ParseLong(parts[4]);
            long iowait = parts.Length > 5 ? ParseLong(parts[5]) : 0;
            long irq = parts.Length > 6 ? ParseLong(parts[6]) : 0;
            long softirq = parts.Length > 7 ? ParseLong(parts[7]) : 0;
            long steal = parts.Length > 8 ? ParseLong(parts[8]) : 0;

            long total = user + nice + system + idle + iowait + irq + softirq + steal;
            long idleAll = idle + iowait;

            long dTotal = total - _prevTotal;
            long dIdle = idleAll - _prevIdle;
            _prevTotal = total;
            _prevIdle = idleAll;

            if (dTotal <= 0) return 0;
            return (int)Math.Clamp(Math.Round((1.0 - (double)dIdle / dTotal) * 100.0), 0, 100);
        }
        catch { return 0; }
    }

    private static int ReadAvgCpuMhz()
    {
        try
        {
            const string cpuRoot = "/sys/devices/system/cpu";
            if (Directory.Exists(cpuRoot))
            {
                long sumKhz = 0;
                int count = 0;
                foreach (string cpuDir in Directory.GetDirectories(cpuRoot, "cpu*"))
                {
                    string name = Path.GetFileName(cpuDir);
                    if (name.Length <= 3 || !name[3..].All(char.IsDigit)) continue;
                    string scaling = Path.Combine(cpuDir, "cpufreq", "scaling_cur_freq");
                    try
                    {
                        if (File.Exists(scaling) && long.TryParse(File.ReadAllText(scaling).Trim(), out long khz) && khz > 0)
                        {
                            sumKhz += khz;
                            count++;
                        }
                    }
                    catch { }
                }
                if (count > 0)
                    return (int)Math.Round(sumKhz / (count * 1000.0));
            }

            if (File.Exists("/proc/cpuinfo"))
            {
                double sumMhz = 0;
                int count = 0;
                foreach (string line in File.ReadLines("/proc/cpuinfo"))
                {
                    if (line.StartsWith("cpu MHz", StringComparison.OrdinalIgnoreCase))
                    {
                        int idx = line.IndexOf(':');
                        if (idx > 0 && double.TryParse(line[(idx + 1)..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double m) && m > 0)
                        {
                            sumMhz += m;
                            count++;
                        }
                    }
                }
                if (count > 0) return (int)Math.Round(sumMhz / count);
            }
        }
        catch { }
        return 0;
    }

    private static (double UsedGb, double TotalGb) ReadMemoryGb()
    {
        try
        {
            if (!File.Exists("/proc/meminfo")) return (0, 0);
            long totalKb = 0, availKb = 0;
            foreach (string line in File.ReadLines("/proc/meminfo"))
            {
                if (line.StartsWith("MemTotal:")) totalKb = ExtractKb(line);
                else if (line.StartsWith("MemAvailable:")) availKb = ExtractKb(line);
                if (totalKb > 0 && availKb > 0) break;
            }
            if (totalKb <= 0) return (0, 0);
            double totalGb = totalKb / (1024.0 * 1024.0);
            double usedGb = Math.Max(0, totalKb - availKb) / (1024.0 * 1024.0);
            return (Math.Round(usedGb, 1), Math.Round(totalGb, 1));
        }
        catch { return (0, 0); }
    }

    internal static string? FindCpuTempSysfsFile(string hwmonRoot = "/sys/class/hwmon")
    {
        try
        {
            if (!Directory.Exists(hwmonRoot)) return null;
            string[] preferred = { "coretemp", "k10temp", "zenpower", "fam15h_power", "cpu_thermal", "acpitz" };
            var dirs = Directory.GetDirectories(hwmonRoot).OrderBy(d => d).ToList();
            foreach (string driver in preferred)
            {
                foreach (string dir in dirs)
                {
                    try
                    {
                        string nameFile = Path.Combine(dir, "name");
                        if (!File.Exists(nameFile)) continue;
                        string name = File.ReadAllText(nameFile).Trim();
                        if (!name.Equals(driver, StringComparison.OrdinalIgnoreCase)) continue;

                        var inputs = Directory.GetFiles(dir, "temp*_input").OrderBy(f => f).ToList();
                        string? bestTdie = null, bestPkg = null, bestTctl = null, firstValid = null;
                        foreach (string inp in inputs)
                        {
                            try
                            {
                                if (!long.TryParse(File.ReadAllText(inp).Trim(), out long milli) || milli <= 0) continue;
                                firstValid ??= inp;
                                string lblFile = inp.Replace("_input", "_label");
                                if (File.Exists(lblFile))
                                {
                                    string lbl = File.ReadAllText(lblFile).Trim().ToLowerInvariant();
                                    if (lbl.Contains("tdie")) bestTdie ??= inp;
                                    else if (lbl.Contains("package")) bestPkg ??= inp;
                                    else if (lbl.Contains("tctl")) bestTctl ??= inp;
                                }
                            }
                            catch { }
                        }
                        string? chosen = bestTdie ?? bestPkg ?? bestTctl ?? firstValid;
                        if (chosen != null) return chosen;
                    }
                    catch { }
                }
            }
        }
        catch { }
        return null;
    }

    private (bool Ok, double TempC) ReadCpuTempC()
    {
        try
        {
            if (string.IsNullOrEmpty(_cpuTempFile) || !File.Exists(_cpuTempFile))
                _cpuTempFile = FindCpuTempSysfsFile();
            if (string.IsNullOrEmpty(_cpuTempFile)) return (false, 0);

            string raw = File.ReadAllText(_cpuTempFile).Trim();
            if (long.TryParse(raw, out long milli) && milli > 0)
                return (true, Math.Round(milli / 1000.0, 1));
            _cpuTempFile = null;
        }
        catch
        {
            _cpuTempFile = null;
        }
        return (false, 0);
    }

    private static long ParseLong(string s) => long.TryParse(s, out long v) ? v : 0;

    private static long ExtractKb(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && long.TryParse(parts[1], out long v) ? v : 0;
    }
}
