using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ElectronLinux.Models;

namespace ElectronLinux.Services;

/// <summary>
/// Native Linux Motherboard Super I/O &amp; AIO Fan Controller using Linux kernel /sys/class/hwmon.
/// Zero third-party kernel drivers required — works directly with nct6775/nct6798, it87, asus-ec-sensors,
/// nzxt-kraken2/3, corsaircpro, aquacomputer, dell_smm, thinkpad, and more!
/// </summary>
public sealed class LinuxHwmonFanService : IDisposable
{
    private sealed class HwmonChannel
    {
        public string Id { get; init; } = "";
        public string DefaultName { get; init; } = "";
        public string ControllerName { get; init; } = "";
        public string PwmFile { get; init; } = "";
        public string PwmEnableFile { get; init; } = "";
        public string? RpmFile { get; init; }
        public bool PossiblePump { get; init; }
        public int LastWrittenPct { get; set; } = -1;
        public bool WasEverWritten { get; set; }
        public string OriginalEnableValue { get; set; } = "2";
        public FanSmoothingState Smoother { get; } = new();
    }

    private static readonly HashSet<string> ExcludedGpuDrivers = new(StringComparer.OrdinalIgnoreCase)
    {
        "amdgpu", "nouveau", "radeon", "i915", "xe", "nvidia"
    };

    private readonly List<HwmonChannel> _channels = new();
    private readonly object _lock = new();
    private readonly FanSmoothingState _sharedSmoother = new();
    private string? _identifyingId;

    public PcFanConfig Config { get; } = new();
    public bool IsSupported => _channels.Count > 0;
    public string ControllerLabel { get; private set; } = "Scanning /sys/class/hwmon...";
    public int LastTargetPct { get; private set; }
    public int LastEffectiveTempC { get; private set; }

    private readonly string _hwmonRoot;
    private readonly bool _bypassRootCheck;

    public LinuxHwmonFanService(string? hwmonRootOverride = null)
    {
        _hwmonRoot = hwmonRootOverride ?? "/sys/class/hwmon";
        _bypassRootCheck = hwmonRootOverride != null;
        ScanHwmon();
    }

    public void ScanHwmon()
    {
        lock (_lock)
        {
            _channels.Clear();
            if (!Directory.Exists(_hwmonRoot))
            {
                ControllerLabel = "Linux /sys/class/hwmon (no controllers detected)";
                return;
            }

            var controllerNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int fanCounter = 0;

            foreach (string dir in Directory.GetDirectories(_hwmonRoot).OrderBy(x => x))
            {
                string nameFile = Path.Combine(dir, "name");
                if (!File.Exists(nameFile)) continue;
                string drv = File.ReadAllText(nameFile).Trim();
                if (ExcludedGpuDrivers.Contains(drv)) continue;

                var pwmFiles = Directory.GetFiles(dir, "pwm*")
                    .Where(f =>
                    {
                        string fn = Path.GetFileName(f);
                        return fn.Length > 3 && fn.Skip(3).All(char.IsDigit);
                    })
                    .OrderBy(f => f)
                    .ToList();

                if (pwmFiles.Count == 0) continue;
                controllerNames.Add(drv);

                foreach (string pwmFile in pwmFiles)
                {
                    string idxStr = Path.GetFileName(pwmFile)[3..];
                    string enableFile = Path.Combine(dir, $"pwm{idxStr}_enable");
                    string rpmFile = Path.Combine(dir, $"fan{idxStr}_input");
                    string labelFile = Path.Combine(dir, $"fan{idxStr}_label");

                    // Skip unconnected/empty motherboard fan headers (0 RPM tach + 0 PWM) unless it's a pump
                    bool hasRpm = File.Exists(rpmFile);
                    int initRpm = hasRpm && int.TryParse(File.ReadAllText(rpmFile).Trim(), out int r0) ? r0 : -1;
                    int initPwm = File.Exists(pwmFile) && int.TryParse(File.ReadAllText(pwmFile).Trim(), out int p0) ? p0 : 0;

                    string? hwLabel = File.Exists(labelFile) ? File.ReadAllText(labelFile).Trim() : null;
                    bool pump = (hwLabel ?? "").Contains("pump", StringComparison.OrdinalIgnoreCase) ||
                                drv.Contains("kraken", StringComparison.OrdinalIgnoreCase);

                    if (hasRpm && initRpm == 0 && initPwm == 0 && !pump)
                        continue;

                    fanCounter++;
                    string defName = !string.IsNullOrWhiteSpace(hwLabel)
                        ? hwLabel
                        : (drv.Contains("kraken", StringComparison.OrdinalIgnoreCase) && idxStr == "1"
                            ? "AIO Pump"
                            : $"PC Fan #{fanCounter}");

                    string origEn = "2";
                    try { if (File.Exists(enableFile)) origEn = File.ReadAllText(enableFile).Trim(); } catch { }

                    _channels.Add(new HwmonChannel
                    {
                        Id = $"{drv}:pwm{idxStr}",
                        DefaultName = defName,
                        ControllerName = drv,
                        PwmFile = pwmFile,
                        PwmEnableFile = enableFile,
                        RpmFile = hasRpm ? rpmFile : null,
                        PossiblePump = pump,
                        OriginalEnableValue = string.IsNullOrEmpty(origEn) ? "2" : origEn,
                    });
                }
            }

            ControllerLabel = controllerNames.Count > 0
                ? string.Join(" • ", controllerNames.Take(3))
                : "No controllable PWM motherboard fans found in /sys/class/hwmon";
        }
    }

    public PcFanChannelOverride GetOrCreateOverride(string channelId)
    {
        if (!Config.ChannelOverrides.TryGetValue(channelId, out var ov))
        {
            ov = new PcFanChannelOverride
            {
                Mode = "shared",
                TempSource = Config.TempSource,
                FanLowPct = Config.FanLowPct,
                FanMidPct = Config.FanMidPct,
                FanHighPct = Config.FanHighPct,
            };
            Config.ChannelOverrides[channelId] = ov;
        }
        return ov;
    }

    public void SetChannelCustomName(string channelId, string? name)
    {
        var ov = GetOrCreateOverride(channelId);
        ov.CustomName = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
    }

    public void ToggleChannel(string channelId, bool enabled)
    {
        if (enabled)
        {
            if (!Config.EnabledChannels.Contains(channelId))
                Config.EnabledChannels.Add(channelId);
        }
        else
        {
            Config.EnabledChannels.RemoveAll(c => c.Equals(channelId, StringComparison.OrdinalIgnoreCase));
            RestoreChannelBios(channelId);
        }
    }

    public void InvalidateWriteCache(string? channelId = null)
    {
        lock (_lock)
        {
            foreach (var ch in _channels)
            {
                if (channelId == null || ch.Id.Equals(channelId, StringComparison.OrdinalIgnoreCase))
                    ch.LastWrittenPct = -1;
            }
        }
    }

    public (bool Ok, string Message) SetEnabled(bool enabled)
    {
        if (enabled && !IsSupported)
            return (false, "No controllable PWM motherboard/AIO fans found in /sys/class/hwmon.");
        if (!_bypassRootCheck && !LinuxEnvironment.IsRoot() && LinuxDaemonClient.IsAvailable())
        {
            Config.Enabled = enabled;
            if (enabled && Config.EnabledChannels.Count == 0)
            {
                foreach (var ch in _channels.Where(c => !c.PossiblePump))
                    Config.EnabledChannels.Add(ch.Id);
            }
            var r = LinuxDaemonClient.Call("pc_fans_sync_config", Config);
            if (!r.Ok) Config.Enabled = false;
            return r;
        }
        if (enabled && !_bypassRootCheck && !LinuxEnvironment.IsRoot())
            return (false, "Click 'Enable Tuning' in the top bar to control motherboard & AIO fans.");

        Config.Enabled = enabled;
        InvalidateWriteCache();
        if (!enabled)
        {
            RestoreAllBiosDefaults();
            return (true, "PC & case fans restored to motherboard BIOS Auto.");
        }

        if (Config.EnabledChannels.Count == 0)
        {
            foreach (var ch in _channels.Where(c => !c.PossiblePump))
                Config.EnabledChannels.Add(ch.Id);
        }
        return (true, "Custom PC & case fan curves active.");
    }

    public List<PcFanChannelInfo> GetChannelsSnapshot()
    {
        lock (_lock)
        {
            var list = new List<PcFanChannelInfo>();
            foreach (var ch in _channels)
            {
                int rpm = 0;
                if (!string.IsNullOrEmpty(ch.RpmFile) && File.Exists(ch.RpmFile))
                    int.TryParse(File.ReadAllText(ch.RpmFile).Trim(), out rpm);

                int pwmPct = 0;
                if (File.Exists(ch.PwmFile) && int.TryParse(File.ReadAllText(ch.PwmFile).Trim(), out int rawPwm))
                    pwmPct = (int)Math.Clamp(Math.Round(rawPwm * 100.0 / 255.0), 0, 100);

                Config.ChannelOverrides.TryGetValue(ch.Id, out var ov);
                bool enabled = Config.EnabledChannels.Contains(ch.Id);
                list.Add(new PcFanChannelInfo
                {
                    Id = ch.Id,
                    DefaultName = ch.DefaultName,
                    Name = !string.IsNullOrWhiteSpace(ov?.CustomName) ? ov.CustomName : ch.DefaultName,
                    ControllerName = ch.ControllerName,
                    Rpm = rpm,
                    ControlPercent = pwmPct,
                    IsControlled = Config.Enabled && enabled,
                    PossiblePump = ch.PossiblePump,
                    Mode = ov?.Mode ?? "shared",
                    FixedPct = ov?.FixedPct ?? 75,
                });
            }
            return list;
        }
    }

    public void Tick(int gpuTempC, double cpuTempC, bool cpuAvailable, bool forceApply = false)
    {
        if (!Config.Enabled || (!_bypassRootCheck && !LinuxEnvironment.IsRoot())) return;
        int cpuInt = cpuAvailable ? (int)Math.Round(cpuTempC) : gpuTempC;
        int rawShared = SelectTemp(Config.TempSource, gpuTempC, cpuInt);
        if (forceApply) _sharedSmoother.Reset();
        int sharedTemp = forceApply
            ? rawShared
            : _sharedSmoother.ResolveEffectiveTemp(rawShared, Config.HysteresisC, Config.RampDelaySeconds);
        int sharedPct = EvalCurve(sharedTemp, Config.TempLowC, Config.FanLowPct, Config.TempMidC, Config.FanMidPct, Config.TempHighC, Config.FanHighPct);
        LastEffectiveTempC = sharedTemp;
        LastTargetPct = sharedPct;

        lock (_lock)
        {
            foreach (var ch in _channels)
            {
                if (_identifyingId != null && ch.Id.Equals(_identifyingId, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!Config.EnabledChannels.Contains(ch.Id))
                    continue;

                int targetPct = sharedPct;
                if (Config.ChannelOverrides.TryGetValue(ch.Id, out var ov))
                {
                    if (ov.Mode == "fixed")
                        targetPct = ov.FixedPct;
                    else if (ov.Mode == "custom-curve")
                    {
                        int rawT = SelectTemp(ov.TempSource, gpuTempC, cpuInt);
                        if (forceApply) ch.Smoother.Reset();
                        int t = forceApply
                            ? rawT
                            : ch.Smoother.ResolveEffectiveTemp(rawT, Config.HysteresisC, Config.RampDelaySeconds);
                        targetPct = EvalCurve(t, Config.TempLowC, ov.FanLowPct, Config.TempMidC, ov.FanMidPct, Config.TempHighC, ov.FanHighPct);
                    }
                }

                targetPct = Math.Clamp(targetPct, ch.PossiblePump ? 40 : 20, 100);
                if (!forceApply && ch.LastWrittenPct >= 0 && Math.Abs(targetPct - ch.LastWrittenPct) < 2)
                    continue;

                WriteChannelPwm(ch, targetPct);
            }
        }
    }

    public async Task<(bool Ok, string Message)> IdentifyChannelAsync(string channelId, int durationMs = 4000)
    {
        if (!_bypassRootCheck && !LinuxEnvironment.IsRoot() && LinuxDaemonClient.IsAvailable())
            return await Task.Run(() => LinuxDaemonClient.Call("pc_fans_identify", new { channelId, durationMs }, timeoutMs: durationMs + 3000));
        if (!_bypassRootCheck && !LinuxEnvironment.IsRoot())
            return (false, "Click 'Enable Tuning' in the top bar to run the 4-second Identify spin-up test.");

        HwmonChannel? ch;
        lock (_lock) ch = _channels.FirstOrDefault(c => c.Id.Equals(channelId, StringComparison.OrdinalIgnoreCase));
        if (ch == null) return (false, "Fan channel not found.");

        _identifyingId = ch.Id;
        try
        {
            WriteChannelPwm(ch, 100);
            await Task.Delay(durationMs);
        }
        finally
        {
            _identifyingId = null;
            if (!Config.Enabled || !Config.EnabledChannels.Contains(ch.Id))
                RestoreChannelBios(ch.Id);
            else
                InvalidateWriteCache(ch.Id);
        }
        return (true, $"Finished identifying '{ch.DefaultName}' — restored normal control.");
    }

    private static void WriteChannelPwm(HwmonChannel ch, int pct)
    {
        try
        {
            if (File.Exists(ch.PwmEnableFile))
                File.WriteAllText(ch.PwmEnableFile, "1");
            int pwmVal = (int)Math.Clamp(Math.Round(pct * 255.0 / 100.0), 0, 255);
            File.WriteAllText(ch.PwmFile, pwmVal.ToString(CultureInfo.InvariantCulture));
            ch.LastWrittenPct = pct;
            ch.WasEverWritten = true;
        }
        catch { }
    }

    private void RestoreChannelBios(string channelId)
    {
        lock (_lock)
        {
            var ch = _channels.FirstOrDefault(c => c.Id.Equals(channelId, StringComparison.OrdinalIgnoreCase));
            if (ch == null || !ch.WasEverWritten) return;
            try
            {
                if (File.Exists(ch.PwmEnableFile))
                    File.WriteAllText(ch.PwmEnableFile, ch.OriginalEnableValue == "1" ? "2" : ch.OriginalEnableValue);
            }
            catch { }
            ch.LastWrittenPct = -1;
            ch.WasEverWritten = false;
        }
    }

    public void RestoreAllBiosDefaults()
    {
        lock (_lock)
        {
            foreach (var ch in _channels)
            {
                if (!ch.WasEverWritten) continue;
                try
                {
                    if (File.Exists(ch.PwmEnableFile))
                        File.WriteAllText(ch.PwmEnableFile, ch.OriginalEnableValue == "1" ? "2" : ch.OriginalEnableValue);
                }
                catch { }
                ch.LastWrittenPct = -1;
                ch.WasEverWritten = false;
            }
        }
    }

    private static int SelectTemp(string src, int gpuC, int cpuC) => src switch
    {
        "gpu" => gpuC,
        "cpu" => cpuC,
        _ => Math.Max(gpuC, cpuC),
    };

    private static int EvalCurve(int tempC, int tLo, int fLo, int tMid, int fMid, int tHi, int fHi)
    {
        if (tempC <= tLo) return fLo;
        if (tempC >= tHi) return fHi;
        if (tempC <= tMid)
            return (int)Math.Round(fLo + (tempC - tLo) / (double)Math.Max(1, tMid - tLo) * (fMid - fLo));
        return (int)Math.Round(fMid + (tempC - tMid) / (double)Math.Max(1, tHi - tMid) * (fHi - fMid));
    }

    public void Dispose() => RestoreAllBiosDefaults();
}
