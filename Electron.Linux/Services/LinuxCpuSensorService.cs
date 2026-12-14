using System;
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

    public static string GetUserHome()
    {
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

    public static (bool Ok, string Message) RelaunchAsRoot()
    {
        if (!OperatingSystem.IsLinux())
            return (false, "Root elevation is only supported on Linux.");
        if (IsRoot())
            return (true, "Already running with root tuning privileges.");

        string? exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe))
            return (false, "Could not determine Electron executable path.");

        try
        {
            // Allow local root X11/XWayland access best-effort so pkexec GUI opens cleanly on Wayland/X11
            if (CommandInPath("xhost"))
            {
                try
                {
                    var xh = Process.Start(new ProcessStartInfo("xhost") { ArgumentList = { "+SI:localuser:root" }, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true });
                    xh?.WaitForExit(500);
                }
                catch { }
            }

            string? display = Environment.GetEnvironmentVariable("DISPLAY");
            string? wayland = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY");
            string? xauth = Environment.GetEnvironmentVariable("XAUTHORITY");
            string? xdg = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            string? sessionType = Environment.GetEnvironmentVariable("XDG_SESSION_TYPE");
            string home = GetUserHome();

            var psi = new ProcessStartInfo("pkexec") { UseShellExecute = false };
            psi.ArgumentList.Add("env");
            if (!string.IsNullOrEmpty(display)) psi.ArgumentList.Add($"DISPLAY={display}");
            if (!string.IsNullOrEmpty(wayland)) psi.ArgumentList.Add($"WAYLAND_DISPLAY={wayland}");
            if (!string.IsNullOrEmpty(xauth)) psi.ArgumentList.Add($"XAUTHORITY={xauth}");
            if (!string.IsNullOrEmpty(xdg)) psi.ArgumentList.Add($"XDG_RUNTIME_DIR={xdg}");
            if (!string.IsNullOrEmpty(sessionType)) psi.ArgumentList.Add($"XDG_SESSION_TYPE={sessionType}");
            psi.ArgumentList.Add($"XDG_CONFIG_HOME={Path.Combine(home, ".config")}");
            psi.ArgumentList.Add($"HOME={home}");
            psi.ArgumentList.Add(exe);

            var proc = Process.Start(psi);
            if (proc == null)
                return (false, "Could not launch pkexec. Run 'sudo -E electron' in terminal.");

            // If pkexec exits immediately with non-zero, user cancelled or polkit failed — keep window open!
            if (proc.WaitForExit(1200) && proc.ExitCode != 0)
                return (false, "Root elevation cancelled or declined. You can also run 'sudo -E electron'.");

            return (true, "Elevating Electron via PolicyKit (pkexec)...");
        }
        catch (Exception ex)
        {
            return (false, $"pkexec failed ({ex.Message}). Run 'sudo -E electron' in terminal to unlock tuning.");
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
            string scaling = "/sys/devices/system/cpu/cpu0/cpufreq/scaling_cur_freq";
            if (File.Exists(scaling) && long.TryParse(File.ReadAllText(scaling).Trim(), out long khz) && khz > 0)
                return (int)(khz / 1000);

            if (File.Exists("/proc/cpuinfo"))
            {
                foreach (string line in File.ReadLines("/proc/cpuinfo"))
                {
                    if (line.StartsWith("cpu MHz", StringComparison.OrdinalIgnoreCase))
                    {
                        int idx = line.IndexOf(':');
                        if (idx > 0 && double.TryParse(line[(idx + 1)..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double m))
                            return (int)Math.Round(m);
                    }
                }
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

    private static string? FindCpuTempSysfsFile()
    {
        try
        {
            if (!Directory.Exists("/sys/class/hwmon")) return null;
            string[] preferred = { "coretemp", "k10temp", "zenpower", "fam15h_power", "cpu_thermal", "acpitz" };
            foreach (string driver in preferred)
            {
                foreach (string dir in Directory.GetDirectories("/sys/class/hwmon"))
                {
                    string nameFile = Path.Combine(dir, "name");
                    if (!File.Exists(nameFile)) continue;
                    string name = File.ReadAllText(nameFile).Trim();
                    if (!name.Equals(driver, StringComparison.OrdinalIgnoreCase)) continue;

                    // Prefer Package / Tctl / Tdie label if present
                    var inputs = Directory.GetFiles(dir, "temp*_input").OrderBy(f => f).ToList();
                    foreach (string inp in inputs)
                    {
                        string lblFile = inp.Replace("_input", "_label");
                        if (File.Exists(lblFile))
                        {
                            string lbl = File.ReadAllText(lblFile).Trim().ToLowerInvariant();
                            if (lbl.Contains("package") || lbl.Contains("tctl") || lbl.Contains("tdie"))
                                return inp;
                        }
                    }
                    if (inputs.Count > 0) return inputs[0];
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
        }
        catch { }
        return (false, 0);
    }

    private static long ParseLong(string s) => long.TryParse(s, out long v) ? v : 0;

    private static long ExtractKb(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && long.TryParse(parts[1], out long v) ? v : 0;
    }
}
