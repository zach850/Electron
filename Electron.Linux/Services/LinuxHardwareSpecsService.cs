using System;
using System.IO;
using System.Text;
using ElectronLinux.Models;

namespace ElectronLinux.Services;

/// <summary>
/// Ultra-fast (&lt;1 ms) native Linux hardware spec reader via /proc and /sys/devices/virtual/dmi/id.
/// Zero root required, zero external CLI dependencies.
/// </summary>
public sealed class LinuxHardwareSpecsService
{
    private readonly string _dmiRoot;
    private readonly string _procRoot;
    private readonly string _osReleasePath;
    private LinuxHardwareSpecs? _cached;

    public LinuxHardwareSpecsService(
        string dmiRootOverride = "/sys/devices/virtual/dmi/id",
        string procRootOverride = "/proc",
        string osReleaseOverride = "/etc/os-release")
    {
        _dmiRoot = dmiRootOverride;
        _procRoot = procRootOverride;
        _osReleasePath = osReleaseOverride;
    }

    public LinuxHardwareSpecs GetSpecs()
    {
        if (_cached != null) return _cached;
        _cached = ReadInternal();
        return _cached;
    }

    private LinuxHardwareSpecs ReadInternal()
    {
        string cpuModel = "Linux CPU";
        int logical = Environment.ProcessorCount;
        int cores = 0;
        string cache = "—";

        string cpuInfoPath = Path.Combine(_procRoot, "cpuinfo");
        if (File.Exists(cpuInfoPath))
        {
            try
            {
                int procCount = 0;
                int firstCpuCores = 0;
                string? curPhys = null;
                string? curCore = null;
                var uniqueCores = new System.Collections.Generic.HashSet<string>();

                void CommitCorePair()
                {
                    if (curPhys != null && curCore != null)
                        uniqueCores.Add($"{curPhys}:{curCore}");
                    curPhys = null;
                    curCore = null;
                }

                foreach (var line in File.ReadLines(cpuInfoPath))
                {
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        CommitCorePair();
                        continue;
                    }
                    if (line.StartsWith("processor", StringComparison.OrdinalIgnoreCase)) procCount++;
                    else if (cpuModel == "Linux CPU" && line.StartsWith("model name", StringComparison.OrdinalIgnoreCase))
                    {
                        int idx = line.IndexOf(':');
                        if (idx >= 0) cpuModel = line[(idx + 1)..].Trim();
                    }
                    else if (firstCpuCores == 0 && line.StartsWith("cpu cores", StringComparison.OrdinalIgnoreCase))
                    {
                        int idx = line.IndexOf(':');
                        if (idx >= 0 && int.TryParse(line[(idx + 1)..].Trim(), out int c)) firstCpuCores = c;
                    }
                    else if (line.StartsWith("physical id", StringComparison.OrdinalIgnoreCase))
                    {
                        int idx = line.IndexOf(':');
                        if (idx >= 0) curPhys = line[(idx + 1)..].Trim();
                    }
                    else if (line.StartsWith("core id", StringComparison.OrdinalIgnoreCase))
                    {
                        int idx = line.IndexOf(':');
                        if (idx >= 0) curCore = line[(idx + 1)..].Trim();
                    }
                    else if (cache == "—" && line.StartsWith("cache size", StringComparison.OrdinalIgnoreCase))
                    {
                        int idx = line.IndexOf(':');
                        if (idx >= 0) cache = line[(idx + 1)..].Trim();
                    }
                }
                CommitCorePair();
                if (procCount > 0) logical = procCount;
                cores = uniqueCores.Count > 0 ? uniqueCores.Count : firstCpuCores;
            }
            catch { }
        }
        if (cores <= 0) cores = Math.Max(1, logical);

        double ramGb = 0;
        string memInfoPath = Path.Combine(_procRoot, "meminfo");
        if (File.Exists(memInfoPath))
        {
            try
            {
                foreach (var line in File.ReadLines(memInfoPath))
                {
                    if (line.StartsWith("MemTotal:", StringComparison.OrdinalIgnoreCase))
                    {
                        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length >= 2 && double.TryParse(parts[1], out double kb))
                            ramGb = Math.Round(kb / (1024.0 * 1024.0), 1);
                        break;
                    }
                }
            }
            catch { }
        }

        string osDistro = "Linux";
        if (File.Exists(_osReleasePath))
        {
            try
            {
                foreach (var line in File.ReadLines(_osReleasePath))
                {
                    if (line.StartsWith("PRETTY_NAME=", StringComparison.OrdinalIgnoreCase))
                    {
                        osDistro = line["PRETTY_NAME=".Length..].Trim().Trim('"', '\'');
                        break;
                    }
                }
            }
            catch { }
        }

        string kernel = ReadTrim(Path.Combine(_procRoot, "sys", "kernel", "osrelease"));
        if (string.IsNullOrEmpty(kernel)) kernel = Environment.OSVersion.VersionString;

        string boardVendor = ReadTrim(Path.Combine(_dmiRoot, "board_vendor"));
        string boardModel = ReadTrim(Path.Combine(_dmiRoot, "board_name"));
        string biosVer = ReadTrim(Path.Combine(_dmiRoot, "bios_version"));
        string biosDate = ReadTrim(Path.Combine(_dmiRoot, "bios_date"));

        return new LinuxHardwareSpecs
        {
            CpuModel = cpuModel,
            PhysicalCores = cores,
            LogicalThreads = logical,
            CpuCache = cache,
            BoardVendor = string.IsNullOrEmpty(boardVendor) ? "—" : boardVendor,
            BoardModel = string.IsNullOrEmpty(boardModel) ? "—" : boardModel,
            BiosVersion = string.IsNullOrEmpty(biosVer) ? "—" : biosVer,
            BiosDate = string.IsNullOrEmpty(biosDate) ? "—" : biosDate,
            OsDistro = osDistro,
            KernelVersion = kernel,
            RamTotalGb = ramGb,
        };
    }

    public string FormatSpecsForClipboard(LinuxTelemetrySnapshot gpu, string fanControllers)
    {
        var s = GetSpecs();
        var sb = new StringBuilder();
        sb.AppendLine("=== Electron (Linux) Hardware Summary ===");
        sb.AppendLine($"OS: {s.OsDistro} (Kernel {s.KernelVersion})");
        sb.AppendLine($"GPU: {gpu.GpuName} ({gpu.GpuVendor}, Driver {gpu.DriverVersion}, {gpu.VramTotalMb / 1024.0:F0} GB VRAM, {gpu.PcieLink})");
        sb.AppendLine($"CPU: {s.CpuModel} ({s.PhysicalCores}C / {s.LogicalThreads}T, Cache {s.CpuCache})");
        sb.AppendLine($"Board: {s.BoardVendor} {s.BoardModel} (BIOS {s.BiosVersion} {s.BiosDate})");
        sb.AppendLine($"Memory: {s.RamTotalGb:F1} GB System RAM");
        if (!string.IsNullOrWhiteSpace(fanControllers))
            sb.AppendLine($"Cooling: {fanControllers}");
        return sb.ToString();
    }

    private static string ReadTrim(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path).Trim() : ""; }
        catch { return ""; }
    }
}
