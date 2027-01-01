using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using ElectronLinux.Models;

namespace ElectronLinux.Services;

/// <summary>
/// First-class Linux Handheld APU Control Engine targeting ROG Ally / Ally X / ROG Xbox Ally X
/// (kernel asus-armoury + asus_custom_fan_curve + amd-pstate-epp + amdgpu pp_od_clk_voltage),
/// with clean fallbacks for Steam Deck, Legion Go, and generic AMD/ryzenadj handhelds.
/// Shares ~/.config/electron/handheld.json seamlessly with the Electron.Decky Gaming Mode plugin.
/// </summary>
public sealed class LinuxHandheldService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _sysRoot;
    private readonly bool _bypassRootCheck;
    private readonly string _configPath;
    private DateTime _lastConfigWriteUtc = DateTime.MinValue;

    private string? _armouryDir;
    private string? _asusWmiDir;
    private string? _asusFanHwmonDir;
    private string? _asusCurveHwmonDir;
    private string? _batteryDir;
    private string? _acDir;
    private string? _drmDeviceDir;
    private string? _drmHwmonDir;
    private string? _platformProfileFile;
    private string? _platformProfileChoicesFile;

    private bool? _lastAcState;
    private string _activePresetId = "balanced";
    private int _gpuLockedMinMhz;
    private int _gpuLockedMaxMhz;
    private string _gpuClockMode = "auto";
    private int? _expectedSplW;
    private int? _expectedSpptW;
    private int? _expectedFpptW;
    private DateTime _lastGuardUtc = DateTime.MinValue;
    private int _autoTdpLowStreak;

    public List<string> DetectedPowerDaemons { get; private set; } = new();
    public bool TdpConflictDetected { get; private set; }
    public string TdpConflictDetail { get; private set; } = "";
    public string AutoTdpStatus { get; private set; } = "Off";

    public bool IsHandheld { get; private set; }
    public string DeviceName { get; private set; } = "";
    public string Backend { get; private set; } = "None";
    public bool SupportsTdpControl { get; private set; }
    public bool SupportsHardwareFanCurve => !string.IsNullOrEmpty(_asusCurveHwmonDir);
    public bool HasBattery => !string.IsNullOrEmpty(_batteryDir);

    public int SplMinW { get; private set; } = 7;
    public int SplMaxW { get; private set; } = 35;
    public int SpptMinW { get; private set; } = 14;
    public int SpptMaxW { get; private set; } = 45;
    public int FpptMinW { get; private set; } = 19;
    public int FpptMaxW { get; private set; } = 55;
    public int GpuClockMinRangeMhz { get; private set; } = 600;
    public int GpuClockMaxRangeMhz { get; private set; } = 2900;

    public string ConfigPath => _configPath;
    public HandheldSettings Settings { get; private set; }

    // A/B Efficiency Diff slots (Slot A vs Slot B live comparison)
    public HandheldEfficiencySlot? SlotA { get; private set; }
    public HandheldEfficiencySlot? SlotB { get; private set; }
    private string? _recordingSlot; // "A" | "B" | null

    public event Action<string>? ProfileAutoSwitched;

    public LinuxHandheldService(string? sysRootOverride = null, string? configDirOverride = null)
    {
        _sysRoot = sysRootOverride ?? "/sys";
        _bypassRootCheck = sysRootOverride != null;

        string cfgDir = !string.IsNullOrWhiteSpace(configDirOverride)
            ? configDirOverride
            : ResolveConfigDir();
        try { Directory.CreateDirectory(cfgDir); } catch { }
        _configPath = Path.Combine(cfgDir, "handheld.json");

        DiscoverHardware();
        DetectedPowerDaemons = DetectPowerDaemons();
        Settings = LoadSettings();
        EnsureDefaultFanPoints();
        _activePresetId = Settings.BatteryProfile.PresetId;
    }

    private static string ResolveConfigDir()
    {
        string home = LinuxEnvironment.GetUserHome();
        string xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") ?? "";
        return !string.IsNullOrWhiteSpace(xdg) && Directory.Exists(xdg)
            ? Path.Combine(xdg, "electron")
            : Path.Combine(home, ".config", "electron");
    }

    private bool HasWritePrivilege() => _bypassRootCheck || LinuxEnvironment.IsRoot();
    private bool ShouldUseDaemon() => !_bypassRootCheck && !LinuxEnvironment.IsRoot() && LinuxDaemonClient.IsAvailable();

    // ==================== HARDWARE DISCOVERY ====================

    private void DiscoverHardware()
    {
        string productName = ReadTrim(Path.Combine(_sysRoot, "devices", "virtual", "dmi", "id", "product_name"));
        string sysVendor = ReadTrim(Path.Combine(_sysRoot, "devices", "virtual", "dmi", "id", "sys_vendor"));
        DeviceName = !string.IsNullOrWhiteSpace(productName) ? productName : sysVendor;

        string armoury = Path.Combine(_sysRoot, "class", "firmware-attributes", "asus-armoury", "attributes");
        if (Directory.Exists(armoury) && Directory.Exists(Path.Combine(armoury, "ppt_pl1_spl")))
            _armouryDir = armoury;

        string asusWmi = Path.Combine(_sysRoot, "devices", "platform", "asus-nb-wmi");
        if (Directory.Exists(asusWmi))
            _asusWmiDir = asusWmi;

        DiscoverHwmon();
        DiscoverPowerSupplies();
        DiscoverPlatformProfile();
        DiscoverAmdDrm();

        // Read dynamic hardware TDP bounds from asus-armoury
        if (!string.IsNullOrEmpty(_armouryDir))
        {
            Backend = "ASUS Armoury";
            SupportsTdpControl = true;
            ReadArmouryBounds("ppt_pl1_spl", 7, 35, out int splMin, out int splMax);
            ReadArmouryBounds("ppt_pl2_sppt", 14, 45, out int spptMin, out int spptMax);
            ReadArmouryBounds("ppt_pl3_fppt", 19, 55, out int fpptMin, out int fpptMax);
            SplMinW = splMin; SplMaxW = splMax;
            SpptMinW = spptMin; SpptMaxW = spptMax;
            FpptMinW = fpptMin; FpptMaxW = fpptMax;
        }
        else if (!string.IsNullOrEmpty(_asusWmiDir) && File.Exists(Path.Combine(_asusWmiDir, "ppt_pl1_spl")))
        {
            Backend = "ASUS WMI";
            SupportsTdpControl = true;
            SplMinW = 7; SplMaxW = 30;
            SpptMinW = 10; SpptMaxW = 43;
            FpptMinW = 15; FpptMaxW = 53;
        }
        else if (!string.IsNullOrEmpty(_drmHwmonDir) && File.Exists(Path.Combine(_drmHwmonDir, "power1_cap")) &&
                 (DeviceName.Contains("Jupiter", StringComparison.OrdinalIgnoreCase) ||
                  DeviceName.Contains("Galileo", StringComparison.OrdinalIgnoreCase)))
        {
            Backend = "Steam Deck";
            SupportsTdpControl = true;
            SplMinW = 3; SplMaxW = 15;
            SpptMinW = 3; SpptMaxW = 15;
            FpptMinW = 3; FpptMaxW = 15;
        }
        else if (LinuxMangoHudService.CommandExists("ryzenadj") && HasBattery)
        {
            Backend = "RyzenAdj";
            SupportsTdpControl = true;
            SplMinW = 5; SplMaxW = 35;
            SpptMinW = 8; SpptMaxW = 45;
            FpptMinW = 10; FpptMaxW = 54;
        }

        string lower = DeviceName.ToLowerInvariant();
        bool knownHandheldName = lower.Contains("ally") || lower.Contains("rc71") || lower.Contains("rc72") || lower.Contains("rc73") ||
                                 lower.Contains("jupiter") || lower.Contains("galileo") || lower.Contains("steam deck") ||
                                 lower.Contains("legion go") || lower.Contains("ayaneo") || lower.Contains("gpd win") ||
                                 lower.Contains("claw") || lower.Contains("onexplayer");

        IsHandheld = knownHandheldName || !string.IsNullOrEmpty(_armouryDir) || !string.IsNullOrEmpty(_asusCurveHwmonDir);
    }

    private void DiscoverHwmon()
    {
        string hwRoot = Path.Combine(_sysRoot, "class", "hwmon");
        if (!Directory.Exists(hwRoot)) return;
        foreach (string dir in Directory.GetDirectories(hwRoot).OrderBy(x => x))
        {
            string name = ReadTrim(Path.Combine(dir, "name"));
            if (name.Equals("asus", StringComparison.OrdinalIgnoreCase) &&
                (File.Exists(Path.Combine(dir, "fan1_input")) || File.Exists(Path.Combine(dir, "fan2_input"))))
            {
                _asusFanHwmonDir = dir;
            }
            else if (name.Equals("asus_custom_fan_curve", StringComparison.OrdinalIgnoreCase) &&
                     File.Exists(Path.Combine(dir, "pwm1_auto_point1_temp")))
            {
                _asusCurveHwmonDir = dir;
            }
        }
    }

    private void DiscoverPowerSupplies()
    {
        string psyRoot = Path.Combine(_sysRoot, "class", "power_supply");
        if (!Directory.Exists(psyRoot)) return;
        foreach (string dir in Directory.GetDirectories(psyRoot).OrderBy(x => x))
        {
            string bn = Path.GetFileName(dir);
            string type = ReadTrim(Path.Combine(dir, "type"));
            if (_batteryDir == null && (bn.StartsWith("BAT", StringComparison.OrdinalIgnoreCase) || type.Equals("Battery", StringComparison.OrdinalIgnoreCase)))
                _batteryDir = dir;
            else if (_acDir == null && (bn.StartsWith("AC", StringComparison.OrdinalIgnoreCase) || bn.StartsWith("ADP", StringComparison.OrdinalIgnoreCase) || type.Equals("Mains", StringComparison.OrdinalIgnoreCase)))
                _acDir = dir;
        }
    }

    private void DiscoverPlatformProfile()
    {
        string ppClass = Path.Combine(_sysRoot, "class", "platform-profile");
        if (Directory.Exists(ppClass))
        {
            var dirs = Directory.GetDirectories(ppClass).OrderBy(x => x).ToList();
            string? preferred = dirs.FirstOrDefault(d => ReadTrim(Path.Combine(d, "name")).Contains("asus", StringComparison.OrdinalIgnoreCase))
                                ?? dirs.FirstOrDefault();
            if (preferred != null && File.Exists(Path.Combine(preferred, "profile")))
            {
                _platformProfileFile = Path.Combine(preferred, "profile");
                string ch = Path.Combine(preferred, "choices");
                if (File.Exists(ch)) _platformProfileChoicesFile = ch;
                return;
            }
        }

        string legacy = Path.Combine(_sysRoot, "firmware", "acpi", "platform_profile");
        if (File.Exists(legacy))
        {
            _platformProfileFile = legacy;
            string ch = Path.Combine(_sysRoot, "firmware", "acpi", "platform_profile_choices");
            if (File.Exists(ch)) _platformProfileChoicesFile = ch;
        }
    }

    private void DiscoverAmdDrm()
    {
        string drmRoot = Path.Combine(_sysRoot, "class", "drm");
        if (!Directory.Exists(drmRoot)) return;
        foreach (string card in Directory.GetDirectories(drmRoot, "card*").OrderBy(x => x))
        {
            if (Path.GetFileName(card).Contains('-')) continue;
            string dev = Path.Combine(card, "device");
            string ven = ReadTrim(Path.Combine(dev, "vendor")).ToLowerInvariant();
            if (ven != "0x1002") continue;
            _drmDeviceDir = dev;
            string hwRoot = Path.Combine(dev, "hwmon");
            if (Directory.Exists(hwRoot))
                _drmHwmonDir = Directory.GetDirectories(hwRoot).FirstOrDefault();
            ParseGpuClockRange(dev);
            break;
        }
    }

    private void ParseGpuClockRange(string devDir)
    {
        string odPath = Path.Combine(devDir, "pp_od_clk_voltage");
        if (!File.Exists(odPath)) return;
        try
        {
            string text = File.ReadAllText(odPath);
            var m = Regex.Match(text, @"SCLK:\s*(\d+)\s*Mhz\s+(\d+)\s*Mhz", RegexOptions.IgnoreCase);
            if (m.Success &&
                int.TryParse(m.Groups[1].Value, out int minClk) &&
                int.TryParse(m.Groups[2].Value, out int maxClk) &&
                maxClk > minClk)
            {
                GpuClockMinRangeMhz = minClk;
                GpuClockMaxRangeMhz = maxClk;
            }
        }
        catch { }
    }

    private void ReadArmouryBounds(string attr, int fallbackMin, int fallbackMax, out int minV, out int maxV)
    {
        minV = fallbackMin;
        maxV = fallbackMax;
        if (string.IsNullOrEmpty(_armouryDir)) return;
        int rMin = ReadInt(Path.Combine(_armouryDir, attr, "min_value"), fallbackMin);
        int rMax = ReadInt(Path.Combine(_armouryDir, attr, "max_value"), fallbackMax);
        if (rMin > 0 && rMax >= rMin)
        {
            minV = rMin;
            maxV = rMax;
        }
    }

    // ==================== PRESETS ====================

    public List<HandheldPresetDefinition> GetPresets()
    {
        int sMin = SplMinW, sMax = SplMaxW;
        int pMin = SpptMinW, pMax = SpptMaxW;
        int fMin = FpptMinW, fMax = FpptMaxW;

        int ClampSpl(int w) => Math.Clamp(w, sMin, sMax);
        int ClampSppt(int w) => Math.Clamp(w, pMin, pMax);
        int ClampFppt(int w) => Math.Clamp(w, fMin, fMax);

        return new List<HandheldPresetDefinition>
        {
            new()
            {
                Id = "silent",
                Name = "Silent",
                Tagline = $"Max Battery • {ClampSpl(10)}W • Whisper",
                SplW = ClampSpl(10),
                SpptW = ClampSppt(14),
                FpptW = ClampFppt(19),
                ThermalProfile = "quiet",
                CpuBoost = false,
                CpuEpp = "power",
                FanPreset = "whisper",
                AccentHex = "#38BDF8"
            },
            new()
            {
                Id = "balanced",
                Name = "Balanced",
                Tagline = $"Daily Driver • {ClampSpl(17)}W • Sweet Spot",
                SplW = ClampSpl(17),
                SpptW = ClampSppt(22),
                FpptW = ClampFppt(25),
                ThermalProfile = "balanced",
                CpuBoost = true,
                CpuEpp = "balance_power",
                FanPreset = "balanced",
                AccentHex = "#34D399"
            },
            new()
            {
                Id = "performance",
                Name = "Performance",
                Tagline = $"AAA Gaming • {ClampSpl(25)}W • High FPS",
                SplW = ClampSpl(25),
                SpptW = ClampSppt(35),
                FpptW = ClampFppt(45),
                ThermalProfile = "performance",
                CpuBoost = true,
                CpuEpp = "balance_performance",
                FanPreset = "cool",
                AccentHex = "#A78BFA"
            },
            new()
            {
                Id = "turbo",
                Name = "Turbo",
                Tagline = $"Plugged In • {ClampSpl(sMax)}W • Unchained",
                SplW = ClampSpl(sMax),
                SpptW = ClampSppt(pMax),
                FpptW = ClampFppt(fMax),
                ThermalProfile = "performance",
                CpuBoost = true,
                CpuEpp = "performance",
                FanPreset = "cool",
                AccentHex = "#F59E0B"
            }
        };
    }

    public static List<HandheldFanPoint> GetBuiltInFanCurvePoints(string preset) => preset.ToLowerInvariant() switch
    {
        "whisper" => new()
        {
            new() { TempC = 35, Pct = 5 },
            new() { TempC = 48, Pct = 12 },
            new() { TempC = 58, Pct = 22 },
            new() { TempC = 66, Pct = 32 },
            new() { TempC = 73, Pct = 44 },
            new() { TempC = 80, Pct = 58 },
            new() { TempC = 86, Pct = 74 },
            new() { TempC = 92, Pct = 92 },
        },
        "balanced" => new()
        {
            new() { TempC = 35, Pct = 10 },
            new() { TempC = 46, Pct = 20 },
            new() { TempC = 56, Pct = 32 },
            new() { TempC = 64, Pct = 44 },
            new() { TempC = 72, Pct = 58 },
            new() { TempC = 79, Pct = 72 },
            new() { TempC = 85, Pct = 86 },
            new() { TempC = 90, Pct = 100 },
        },
        "cool" => new()
        {
            new() { TempC = 35, Pct = 18 },
            new() { TempC = 45, Pct = 30 },
            new() { TempC = 55, Pct = 45 },
            new() { TempC = 62, Pct = 58 },
            new() { TempC = 70, Pct = 72 },
            new() { TempC = 76, Pct = 84 },
            new() { TempC = 82, Pct = 94 },
            new() { TempC = 88, Pct = 100 },
        },
        "max" => new()
        {
            new() { TempC = 35, Pct = 40 },
            new() { TempC = 45, Pct = 55 },
            new() { TempC = 55, Pct = 70 },
            new() { TempC = 62, Pct = 80 },
            new() { TempC = 68, Pct = 88 },
            new() { TempC = 74, Pct = 95 },
            new() { TempC = 80, Pct = 100 },
            new() { TempC = 86, Pct = 100 },
        },
        _ => GetBuiltInFanCurvePoints("balanced")
    };

    // ==================== LIVE POLLING ====================

    public HandheldTelemetrySnapshot Poll()
    {
        ReloadIfChangedOnDisk();

        int spl = SplMaxW, sppt = SpptMaxW, fppt = FpptMaxW;
        if (!string.IsNullOrEmpty(_armouryDir))
        {
            spl = ReadInt(Path.Combine(_armouryDir, "ppt_pl1_spl", "current_value"), SplMaxW);
            sppt = ReadInt(Path.Combine(_armouryDir, "ppt_pl2_sppt", "current_value"), SpptMaxW);
            fppt = ReadInt(Path.Combine(_armouryDir, "ppt_pl3_fppt", "current_value"), FpptMaxW);
        }
        else if (!string.IsNullOrEmpty(_asusWmiDir))
        {
            spl = ReadInt(Path.Combine(_asusWmiDir, "ppt_pl1_spl"), SplMaxW);
            sppt = ReadInt(Path.Combine(_asusWmiDir, "ppt_pl2_sppt"), SpptMaxW);
            fppt = ReadInt(Path.Combine(_asusWmiDir, "ppt_fppt"), FpptMaxW);
        }
        else if (!string.IsNullOrEmpty(_drmHwmonDir))
        {
            long capUw = ReadLong(Path.Combine(_drmHwmonDir, "power1_cap"));
            if (capUw > 0)
            {
                spl = sppt = fppt = (int)Math.Round(capUw / 1_000_000.0);
            }
        }
        else if (Backend == "RyzenAdj" && _expectedSplW.HasValue)
        {
            spl = _expectedSplW.Value;
            sppt = _expectedSpptW ?? spl;
            fppt = _expectedFpptW ?? sppt;
        }

        string thermalProf = !string.IsNullOrEmpty(_platformProfileFile)
            ? ReadTrim(_platformProfileFile)
            : "balanced";
        var availThermal = !string.IsNullOrEmpty(_platformProfileChoicesFile)
            ? ReadTrim(_platformProfileChoicesFile).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList()
            : new List<string> { "quiet", "balanced", "performance" };

        // Battery & AC
        bool onAc = !string.IsNullOrEmpty(_acDir) && ReadInt(Path.Combine(_acDir, "online"), 0) == 1;
        int batPct = 0;
        string batStatus = "Unknown";
        double batDrawW = 0, energyNowWh = 0, energyFullWh = 0, energyDesignWh = 0, batHealthPct = 100;
        int chargeLim = 100;
        bool supportsChargeLim = false;

        if (!string.IsNullOrEmpty(_batteryDir))
        {
            batPct = ReadInt(Path.Combine(_batteryDir, "capacity"), 0);
            batStatus = ReadTrim(Path.Combine(_batteryDir, "status"));
            long pNowUw = ReadLong(Path.Combine(_batteryDir, "power_now"));
            long vNowUv = ReadLong(Path.Combine(_batteryDir, "voltage_now"));
            long vDesUv = ReadLong(Path.Combine(_batteryDir, "voltage_min_design"));
            if (pNowUw != 0)
            {
                batDrawW = Math.Round(Math.Abs(pNowUw) / 1_000_000.0, 1);
            }
            else if (vNowUv > 0)
            {
                long iNowUa = ReadLong(Path.Combine(_batteryDir, "current_now"));
                if (iNowUa != 0)
                    batDrawW = Math.Round(Math.Abs(iNowUa) * (double)vNowUv / 1_000_000_000_000.0, 1);
            }

            long eNowUwh = ReadLong(Path.Combine(_batteryDir, "energy_now"));
            long eFullUwh = ReadLong(Path.Combine(_batteryDir, "energy_full"));
            long eDesUwh = ReadLong(Path.Combine(_batteryDir, "energy_full_design"));
            if (eNowUwh > 0) energyNowWh = Math.Round(eNowUwh / 1_000_000.0, 2);
            if (eFullUwh > 0) energyFullWh = Math.Round(eFullUwh / 1_000_000.0, 2);
            if (eDesUwh > 0) energyDesignWh = Math.Round(eDesUwh / 1_000_000.0, 2);

            // Steam Deck (Jupiter/Galileo) and charge_now-based batteries expose uAh + uV instead of uWh
            double nomV = vDesUv > 0 ? vDesUv : vNowUv;
            if (nomV > 0)
            {
                if (energyNowWh <= 0)
                {
                    long cNowUah = ReadLong(Path.Combine(_batteryDir, "charge_now"));
                    if (cNowUah > 0) energyNowWh = Math.Round(cNowUah * nomV / 1_000_000_000_000.0, 2);
                }
                if (energyFullWh <= 0)
                {
                    long cFullUah = ReadLong(Path.Combine(_batteryDir, "charge_full"));
                    if (cFullUah > 0) energyFullWh = Math.Round(cFullUah * nomV / 1_000_000_000_000.0, 2);
                }
                if (energyDesignWh <= 0)
                {
                    long cDesUah = ReadLong(Path.Combine(_batteryDir, "charge_full_design"));
                    if (cDesUah > 0) energyDesignWh = Math.Round(cDesUah * nomV / 1_000_000_000_000.0, 2);
                }
            }
            if (energyFullWh > 0 && energyDesignWh > 0)
                batHealthPct = Math.Round(Math.Clamp(energyFullWh * 100.0 / energyDesignWh, 0, 100), 1);

            string threshFile = Path.Combine(_batteryDir, "charge_control_end_threshold");
            if (File.Exists(threshFile))
            {
                supportsChargeLim = true;
                chargeLim = ReadInt(threshFile, 100);
            }
        }

        // APU wattage from amdgpu hwmon
        double apuW = 0;
        if (!string.IsNullOrEmpty(_drmHwmonDir))
        {
            long pAvg = ReadLong(Path.Combine(_drmHwmonDir, "power1_average"));
            long pInp = pAvg > 0 ? pAvg : ReadLong(Path.Combine(_drmHwmonDir, "power1_input"));
            if (pInp > 0) apuW = Math.Round(pInp / 1_000_000.0, 1);
        }

        // Estimated remaining battery runtime: real when discharging, projected when plugged in
        int estMinutes = 0;
        if (energyNowWh > 0)
        {
            double effectiveDrawW = (!onAc && batDrawW >= 1.5)
                ? batDrawW
                : Math.Max(6.0, apuW + 5.5); // screen + WiFi + SSD + speakers baseline
            estMinutes = (int)Math.Clamp(Math.Round((energyNowWh / effectiveDrawW) * 60.0), 0, 999);
        }

        // ASUS extras
        bool supportsBootSound = !string.IsNullOrEmpty(_armouryDir) && File.Exists(Path.Combine(_armouryDir, "boot_sound", "current_value"));
        bool bootSound = !supportsBootSound || ReadInt(Path.Combine(_armouryDir!, "boot_sound", "current_value"), 1) == 1;
        bool supportsMcu = !string.IsNullOrEmpty(_armouryDir) && File.Exists(Path.Combine(_armouryDir, "mcu_powersave", "current_value"));
        bool mcuSave = !supportsMcu || ReadInt(Path.Combine(_armouryDir!, "mcu_powersave", "current_value"), 1) == 1;

        // CPU boost, SMT & EPP
        string cpuRoot = Path.Combine(_sysRoot, "devices", "system", "cpu");
        string cpuDriver = ReadTrim(Path.Combine(cpuRoot, "cpu0", "cpufreq", "scaling_driver"));
        bool cpuBoost = ReadInt(Path.Combine(cpuRoot, "cpufreq", "boost"), 1) == 1;
        string smtCtrl = Path.Combine(cpuRoot, "smt", "control");
        bool smtSupported = File.Exists(smtCtrl);
        bool smtEnabled = !smtSupported || !ReadTrim(smtCtrl).Equals("off", StringComparison.OrdinalIgnoreCase);
        int curMaxKhz = ReadInt(Path.Combine(cpuRoot, "cpu0", "cpufreq", "scaling_max_freq"), 0);
        int hwMaxKhz = ReadInt(Path.Combine(cpuRoot, "cpu0", "cpufreq", "cpuinfo_max_freq"), 0);
        int cpuMaxCapMhz = (curMaxKhz > 0 && hwMaxKhz > 0 && curMaxKhz < hwMaxKhz - 50000)
            ? (int)(Math.Round(curMaxKhz / 100000.0) * 100)
            : 0;
        string cpuEpp = ReadTrim(Path.Combine(cpuRoot, "cpu0", "cpufreq", "energy_performance_preference"));
        var availEpps = ReadTrim(Path.Combine(cpuRoot, "cpu0", "cpufreq", "energy_performance_available_preferences"))
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(x => x is "power" or "balance_power" or "balance_performance" or "performance" or "default")
            .Distinct()
            .ToList();

        // GPU clock mode
        string gpuMode = !string.IsNullOrEmpty(_drmDeviceDir)
            ? ReadTrim(Path.Combine(_drmDeviceDir, "power_dpm_force_performance_level"))
            : _gpuClockMode;
        if (string.IsNullOrWhiteSpace(gpuMode)) gpuMode = "auto";
        _gpuClockMode = gpuMode;

        // Dual ASUS fans & 8-point curves
        int f1Rpm = 0, f2Rpm = 0;
        string f1Lbl = "CPU Fan", f2Lbl = "GPU Fan";
        if (!string.IsNullOrEmpty(_asusFanHwmonDir))
        {
            f1Rpm = ReadInt(Path.Combine(_asusFanHwmonDir, "fan1_input"), 0);
            f2Rpm = ReadInt(Path.Combine(_asusFanHwmonDir, "fan2_input"), 0);
            string l1 = ReadTrim(Path.Combine(_asusFanHwmonDir, "fan1_label"));
            string l2 = ReadTrim(Path.Combine(_asusFanHwmonDir, "fan2_label"));
            if (!string.IsNullOrWhiteSpace(l1)) f1Lbl = FormatFanLabel(l1);
            if (!string.IsNullOrWhiteSpace(l2)) f2Lbl = FormatFanLabel(l2);
        }

        bool hwCurveEn = false;
        var curve1 = new List<HandheldFanPoint>();
        var curve2 = new List<HandheldFanPoint>();
        if (!string.IsNullOrEmpty(_asusCurveHwmonDir))
        {
            hwCurveEn = ReadInt(Path.Combine(_asusCurveHwmonDir, "pwm1_enable"), 2) == 1;
            curve1 = ReadHardwareCurve(_asusCurveHwmonDir, 1);
            curve2 = ReadHardwareCurve(_asusCurveHwmonDir, 2);
        }

        // AC/Battery auto-switch + TDP conflict check
        CheckAcAutoSwitch(onAc);
        CheckTdpConflict(spl);

        return new HandheldTelemetrySnapshot
        {
            IsHandheld = IsHandheld,
            DeviceName = DeviceName,
            Backend = Backend,
            SupportsTdpControl = SupportsTdpControl,
            SplW = spl,
            SpptW = sppt,
            FpptW = fppt,
            SplMinW = SplMinW,
            SplMaxW = SplMaxW,
            SpptMinW = SpptMinW,
            SpptMaxW = SpptMaxW,
            FpptMinW = FpptMinW,
            FpptMaxW = FpptMaxW,
            ThermalProfile = string.IsNullOrEmpty(thermalProf) ? "balanced" : thermalProf,
            AvailableThermalProfiles = availThermal,
            HasBattery = HasBattery,
            OnAcPower = onAc,
            BatteryPct = batPct,
            BatteryStatus = batStatus,
            BatteryDrawW = batDrawW,
            ApuPowerW = apuW,
            BatteryHealthPct = batHealthPct,
            EnergyNowWh = energyNowWh,
            EnergyFullWh = energyFullWh,
            EnergyDesignWh = energyDesignWh,
            EstimatedMinutesRemaining = estMinutes,
            SupportsChargeLimit = supportsChargeLim,
            ChargeLimitPct = chargeLim,
            SupportsBootSound = supportsBootSound,
            BootSound = bootSound,
            SupportsMcuPowersave = supportsMcu,
            McuPowersave = mcuSave,
            CpuDriver = cpuDriver,
            CpuBoostEnabled = cpuBoost,
            SmtSupported = smtSupported,
            SmtEnabled = smtEnabled,
            CpuMaxClockMhz = cpuMaxCapMhz,
            CpuEpp = cpuEpp,
            AvailableCpuEpps = availEpps,
            GpuClockMinRangeMhz = GpuClockMinRangeMhz,
            GpuClockMaxRangeMhz = GpuClockMaxRangeMhz,
            GpuClockLockedMinMhz = _gpuLockedMinMhz,
            GpuClockLockedMaxMhz = _gpuLockedMaxMhz,
            GpuClockMode = gpuMode,
            Fan1Rpm = f1Rpm,
            Fan2Rpm = f2Rpm,
            Fan1Label = f1Lbl,
            Fan2Label = f2Lbl,
            SupportsHardwareFanCurve = SupportsHardwareFanCurve,
            HardwareFanCurveEnabled = hwCurveEn,
            ActiveFan1Curve = curve1,
            ActiveFan2Curve = curve2,
            DetectedPowerDaemons = DetectedPowerDaemons,
            TdpConflictDetected = TdpConflictDetected,
            TdpConflictDetail = TdpConflictDetail,
            AutoTdpStatus = AutoTdpStatus,
        };
    }

    private void CheckAcAutoSwitch(bool onAc)
    {
        if (!HasBattery) return;
        if (_lastAcState == null)
        {
            _lastAcState = onAc;
            return;
        }
        if (_lastAcState.Value == onAc) return;
        _lastAcState = onAc;

        if (!Settings.AcAutoSwitch || !HasWritePrivilege()) return;

        var target = onAc ? Settings.AcProfile : Settings.BatteryProfile;
        var res = ApplyPowerProfile(target, saveToSettings: false);
        if (res.Ok)
            ProfileAutoSwitched?.Invoke(onAc ? $"AC Plugged In → {target.SplW}W ({target.PresetId})" : $"On Battery → {target.SplW}W ({target.PresetId})");
    }

    // ==================== HARDWARE WRITE CONTROLS ====================

    public (bool Ok, string Message) ApplyPreset(string presetId, bool? onAcOverride = null)
    {
        if (ShouldUseDaemon())
        {
            var r = LinuxDaemonClient.Call("hh_apply_preset", new { presetId });
            if (r.Ok) _activePresetId = presetId;
            return r;
        }
        var preset = GetPresets().FirstOrDefault(p => p.Id.Equals(presetId, StringComparison.OrdinalIgnoreCase));
        if (preset == null) return (false, $"Unknown handheld preset '{presetId}'.");

        var profile = new HandheldPowerProfile
        {
            PresetId = preset.Id,
            SplW = preset.SplW,
            SpptW = preset.SpptW,
            FpptW = preset.FpptW,
            ThermalProfile = preset.ThermalProfile,
            CpuBoost = preset.CpuBoost,
            CpuEpp = preset.CpuEpp,
            GpuClockMinMhz = 0,
            GpuClockMaxMhz = 0,
            FanPreset = preset.FanPreset,
        };

        var res = ApplyPowerProfile(profile, saveToSettings: true, onAcOverride: onAcOverride);
        if (res.Ok) _activePresetId = preset.Id;
        return res.Ok ? (true, $"{preset.Name} active • {preset.SplW}W SPL / {preset.SpptW}W SPPT / {preset.FpptW}W FPPT") : res;
    }

    public (bool Ok, string Message) ApplyPowerProfile(HandheldPowerProfile profile, bool saveToSettings = true, bool? onAcOverride = null)
    {
        if (!HasWritePrivilege())
            return (false, "Click 'Unlock Tuning (Root)' (or use Electron.Decky in Gaming Mode) to apply handheld tuning.");

        var notes = new List<string>();

        // 1. Set thermal platform profile FIRST (ASUS firmware resets PPT if thermal profile changes after PPT!)
        if (!string.IsNullOrWhiteSpace(profile.ThermalProfile))
        {
            var tp = SetThermalProfile(profile.ThermalProfile);
            if (!tp.Ok) notes.Add(tp.Message);
        }

        // 2. Apply TDP (SPL / SPPT / FPPT)
        var tdp = SetTdp(profile.SplW, profile.SpptW, profile.FpptW);
        if (!tdp.Ok) return tdp;

        // 3. Apply CPU boost & EPP
        SetCpuBoost(profile.CpuBoost);
        if (!string.IsNullOrWhiteSpace(profile.CpuEpp))
            SetCpuEpp(profile.CpuEpp);

        // 4. Apply GPU clock pin (or reset to auto if 0)
        SetGpuClockRange(profile.GpuClockMinMhz, profile.GpuClockMaxMhz);

        // 5. Apply Fan curve preset if supported & sync settings state so UI stays consistent
        if (SupportsHardwareFanCurve && !string.IsNullOrWhiteSpace(profile.FanPreset))
        {
            var fanRes = ApplyHardwareFanPreset(profile.FanPreset, saveToSettings: false);
            if (fanRes.Ok)
            {
                string fk = profile.FanPreset.Trim().ToLowerInvariant();
                Settings.FanCurve.Enabled = fk != "auto";
                Settings.FanCurve.Preset = fk;
            }
        }

        if (saveToSettings)
        {
            bool onAc = onAcOverride ?? (!string.IsNullOrEmpty(_acDir) && ReadInt(Path.Combine(_acDir, "online"), 0) == 1);
            if (onAc) Settings.AcProfile = CloneProfile(profile);
            else Settings.BatteryProfile = CloneProfile(profile);
            SaveSettings();
        }

        _activePresetId = profile.PresetId;
        string suffix = notes.Count > 0 ? $" ({string.Join("; ", notes)})" : "";
        return (true, $"{profile.SplW}W SPL • {profile.SpptW}W SPPT • {profile.FpptW}W FPPT{suffix}");
    }

    /// <summary>Fast single-file read of current SPL wattage for LinuxGpuService polling.</summary>
    public int ReadCurrentSplW()
    {
        if (!string.IsNullOrEmpty(_armouryDir))
            return ReadInt(Path.Combine(_armouryDir, "ppt_pl1_spl", "current_value"), SplMaxW);
        if (!string.IsNullOrEmpty(_asusWmiDir))
            return ReadInt(Path.Combine(_asusWmiDir, "ppt_pl1_spl"), SplMaxW);
        if (!string.IsNullOrEmpty(_drmHwmonDir))
        {
            long capUw = ReadLong(Path.Combine(_drmHwmonDir, "power1_cap"));
            if (capUw > 0) return (int)Math.Round(capUw / 1_000_000.0);
        }
        if (Backend == "RyzenAdj" && _expectedSplW.HasValue)
            return _expectedSplW.Value;
        return SplMaxW;
    }

    private static int SafeClamp(int value, int min, int max)
    {
        int lo = Math.Min(min, max);
        int hi = Math.Max(min, max);
        return Math.Clamp(value, lo, hi);
    }

    public (bool Ok, string Message) SetTdp(int splW, int? spptW = null, int? fpptW = null)
    {
        if (ShouldUseDaemon())
            return LinuxDaemonClient.Call("hh_set_tdp", new { splW, spptW, fpptW });
        if (!HasWritePrivilege())
            return (false, "Click 'Enable Tuning' in the top bar to start the background tuning daemon.");

        int curSpl = ReadCurrentSplW();
        int clampedSpl = SafeClamp(splW, SplMinW, SplMaxW);
        int clampedSppt = SafeClamp(spptW ?? Math.Max(clampedSpl, clampedSpl + 5), Math.Min(Math.Max(SpptMinW, clampedSpl), SpptMaxW), SpptMaxW);
        int clampedFppt = SafeClamp(fpptW ?? Math.Max(clampedSppt, clampedSpl + 10), Math.Min(Math.Max(FpptMinW, clampedSppt), FpptMaxW), FpptMaxW);
        bool raising = clampedSpl >= curSpl;

        try
        {
            if (!string.IsNullOrEmpty(_armouryDir))
            {
                string fSpl = Path.Combine(_armouryDir, "ppt_pl1_spl", "current_value");
                string fSppt = Path.Combine(_armouryDir, "ppt_pl2_sppt", "current_value");
                string fFppt = Path.Combine(_armouryDir, "ppt_pl3_fppt", "current_value");
                // Direction-aware order: raise ceiling first (FPPT->SPPT->SPL), lower floor first (SPL->SPPT->FPPT)
                if (raising)
                {
                    WriteText(fFppt, clampedFppt.ToString(CultureInfo.InvariantCulture));
                    WriteText(fSppt, clampedSppt.ToString(CultureInfo.InvariantCulture));
                    WriteText(fSpl, clampedSpl.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    WriteText(fSpl, clampedSpl.ToString(CultureInfo.InvariantCulture));
                    WriteText(fSppt, clampedSppt.ToString(CultureInfo.InvariantCulture));
                    WriteText(fFppt, clampedFppt.ToString(CultureInfo.InvariantCulture));
                }
                RecordExpectedTdp(clampedSpl, clampedSppt, clampedFppt);
                return (true, $"ASUS Armoury TDP set: {clampedSpl}W / {clampedSppt}W / {clampedFppt}W");
            }

            if (!string.IsNullOrEmpty(_asusWmiDir) && File.Exists(Path.Combine(_asusWmiDir, "ppt_pl1_spl")))
            {
                string fSpl = Path.Combine(_asusWmiDir, "ppt_pl1_spl");
                string fSppt = Path.Combine(_asusWmiDir, "ppt_pl2_sppt");
                string fFppt = Path.Combine(_asusWmiDir, "ppt_fppt");
                if (raising)
                {
                    if (File.Exists(fFppt)) WriteText(fFppt, clampedFppt.ToString(CultureInfo.InvariantCulture));
                    if (File.Exists(fSppt)) WriteText(fSppt, clampedSppt.ToString(CultureInfo.InvariantCulture));
                    WriteText(fSpl, clampedSpl.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    WriteText(fSpl, clampedSpl.ToString(CultureInfo.InvariantCulture));
                    if (File.Exists(fSppt)) WriteText(fSppt, clampedSppt.ToString(CultureInfo.InvariantCulture));
                    if (File.Exists(fFppt)) WriteText(fFppt, clampedFppt.ToString(CultureInfo.InvariantCulture));
                }
                RecordExpectedTdp(clampedSpl, clampedSppt, clampedFppt);
                return (true, $"ASUS WMI TDP set: {clampedSpl}W / {clampedSppt}W / {clampedFppt}W");
            }

            if (!string.IsNullOrEmpty(_drmHwmonDir) && File.Exists(Path.Combine(_drmHwmonDir, "power1_cap")))
            {
                WriteText(Path.Combine(_drmHwmonDir, "power1_cap"), ((long)clampedSpl * 1_000_000L).ToString(CultureInfo.InvariantCulture));
                RecordExpectedTdp(clampedSpl, clampedSpl, clampedSpl);
                return (true, $"APU power cap set: {clampedSpl}W");
            }

            if (LinuxMangoHudService.CommandExists("ryzenadj"))
            {
                var psi = new ProcessStartInfo("ryzenadj") { UseShellExecute = false, RedirectStandardError = true };
                psi.ArgumentList.Add($"--stapm-limit={clampedSpl * 1000}");
                psi.ArgumentList.Add($"--slow-limit={clampedSppt * 1000}");
                psi.ArgumentList.Add($"--fast-limit={clampedFppt * 1000}");
                using var p = Process.Start(psi);
                if (p != null && p.WaitForExit(3000) && p.ExitCode == 0)
                {
                    RecordExpectedTdp(clampedSpl, clampedSppt, clampedFppt);
                    return (true, $"RyzenAdj TDP set: {clampedSpl}W / {clampedSppt}W / {clampedFppt}W");
                }
                return (false, "ryzenadj exited with an error.");
            }

            return (false, "No supported handheld TDP interface detected.");
        }
        catch (Exception ex)
        {
            return (false, $"TDP write failed: {ex.Message}");
        }
    }

    public (bool Ok, string Message) SetThermalProfile(string profile)
    {
        if (ShouldUseDaemon())
            return LinuxDaemonClient.Call("hh_set_thermal", new { profile });
        if (!HasWritePrivilege()) return (false, "Click 'Enable Tuning' to change thermal profile.");
        if (string.IsNullOrEmpty(_platformProfileFile)) return (false, "Platform profile not available.");
        try
        {
            var choices = !string.IsNullOrEmpty(_platformProfileChoicesFile)
                ? ReadTrim(_platformProfileChoicesFile).Split(' ', StringSplitOptions.RemoveEmptyEntries)
                : Array.Empty<string>();
            string target = profile.Trim().ToLowerInvariant();
            if (choices.Length > 0 && !choices.Contains(target))
            {
                if (target == "quiet" && choices.Contains("low-power")) target = "low-power";
                else if (!choices.Contains(target)) target = choices.Contains("balanced") ? "balanced" : choices[0];
            }
            WriteText(_platformProfileFile, target);
            return (true, $"Thermal profile → {target}");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    public (bool Ok, string Message) ApplyHardwareFanPreset(string preset, bool saveToSettings = true)
    {
        if (ShouldUseDaemon())
            return LinuxDaemonClient.Call("hh_set_fan_preset", new { preset });
        if (!SupportsHardwareFanCurve)
            return (false, "Hardware 8-point fan curve interface (asus_custom_fan_curve) not detected.");
        if (!HasWritePrivilege())
            return (false, "Click 'Enable Tuning' to write hardware fan curves.");

        string key = preset.Trim().ToLowerInvariant();
        if (key == "auto")
        {
            var r = RestoreHardwareFanAuto();
            if (r.Ok && saveToSettings)
            {
                Settings.FanCurve.Enabled = false;
                Settings.FanCurve.Preset = "auto";
                SaveSettings();
            }
            return r;
        }

        var pts = GetBuiltInFanCurvePoints(key);
        var res = ApplyHardwareFanCurve(pts, pts, key, saveToSettings);
        return res;
    }

    public (bool Ok, string Message) ApplyHardwareFanCurve(
        List<HandheldFanPoint> fan1Points,
        List<HandheldFanPoint>? fan2Points = null,
        string presetName = "custom",
        bool saveToSettings = true)
    {
        var safe1 = Sanitize8PointCurve(fan1Points);
        var safe2 = Sanitize8PointCurve(fan2Points ?? fan1Points);

        if (ShouldUseDaemon())
        {
            var r = LinuxDaemonClient.Call("hh_set_fan_curve", new { fan1 = safe1, fan2 = safe2, presetName });
            if (r.Ok && saveToSettings)
            {
                Settings.FanCurve.Enabled = true;
                Settings.FanCurve.Preset = presetName;
                Settings.FanCurve.Fan1Points = safe1;
                Settings.FanCurve.Fan2Points = safe2;
                SaveSettings();
            }
            return r;
        }
        if (!SupportsHardwareFanCurve || string.IsNullOrEmpty(_asusCurveHwmonDir))
            return (false, "Hardware 8-point fan curve interface not available.");
        if (!HasWritePrivilege())
            return (false, "Root privileges required to apply hardware fan curves.");

        try
        {
            Write8PointCurve(_asusCurveHwmonDir, 1, safe1);
            if (File.Exists(Path.Combine(_asusCurveHwmonDir, "pwm2_enable")))
                Write8PointCurve(_asusCurveHwmonDir, 2, safe2);

            if (saveToSettings)
            {
                Settings.FanCurve.Enabled = true;
                Settings.FanCurve.Preset = presetName;
                Settings.FanCurve.Fan1Points = safe1;
                Settings.FanCurve.Fan2Points = safe2;
                SaveSettings();
            }
            return (true, $"Hardware 8-point EC fan curve active ({presetName}, 0% CPU overhead)");
        }
        catch (Exception ex)
        {
            return (false, $"Hardware fan curve write failed: {ex.Message}");
        }
    }

    public (bool Ok, string Message) RestoreHardwareFanAuto()
    {
        if (ShouldUseDaemon())
            return LinuxDaemonClient.Call("hh_set_fan_preset", new { preset = "auto" });
        if (!SupportsHardwareFanCurve || string.IsNullOrEmpty(_asusCurveHwmonDir))
            return (true, "No hardware fan curve active.");
        if (!HasWritePrivilege())
            return (false, "Root privileges required.");

        try
        {
            string e1 = Path.Combine(_asusCurveHwmonDir, "pwm1_enable");
            string e2 = Path.Combine(_asusCurveHwmonDir, "pwm2_enable");
            if (File.Exists(e1)) WriteText(e1, "2");
            if (File.Exists(e2)) WriteText(e2, "2");
            return (true, "Dual fans restored to ASUS Factory EC Auto.");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    /// <summary>
    /// Enforces strictly monotonic temperatures (30..95°C) and thermal safety floors
    /// (>= 45% at >= 80°C, >= 70% at >= 90°C) across all 8 hardware EC points.
    /// </summary>
    public static List<HandheldFanPoint> Sanitize8PointCurve(List<HandheldFanPoint> input)
    {
        var src = input != null && input.Count >= 2 ? input : GetBuiltInFanCurvePoints("balanced");
        var pts = new List<HandheldFanPoint>(8);

        for (int i = 0; i < 8; i++)
        {
            HandheldFanPoint p;
            if (i < src.Count)
                p = new HandheldFanPoint { TempC = src[i].TempC, Pct = src[i].Pct };
            else
                p = new HandheldFanPoint { TempC = src[^1].TempC, Pct = src[^1].Pct };
            pts.Add(p);
        }

        int prevTemp = 29;
        int prevPct = 0;
        for (int i = 0; i < 8; i++)
        {
            int minT = Math.Max(30, prevTemp + 1);
            int maxT = 95 - (7 - i);
            int t = Math.Clamp(pts[i].TempC, minT, Math.Max(minT, maxT));
            int pct = Math.Clamp(pts[i].Pct, prevPct, 100);
            if (t >= 90 && pct < 70) pct = 70;
            else if (t >= 80 && pct < 45) pct = 45;
            pts[i].TempC = t;
            pts[i].Pct = pct;
            prevTemp = t;
            prevPct = pct;
        }
        return pts;
    }

    private static void Write8PointCurve(string hwmonDir, int fanIndex, List<HandheldFanPoint> points)
    {
        for (int i = 0; i < 8; i++)
        {
            int ptNum = i + 1;
            int pwm255 = (int)Math.Clamp(Math.Round(points[i].Pct * 255.0 / 100.0), 0, 255);
            WriteText(Path.Combine(hwmonDir, $"pwm{fanIndex}_auto_point{ptNum}_temp"), points[i].TempC.ToString(CultureInfo.InvariantCulture));
            WriteText(Path.Combine(hwmonDir, $"pwm{fanIndex}_auto_point{ptNum}_pwm"), pwm255.ToString(CultureInfo.InvariantCulture));
        }
        WriteText(Path.Combine(hwmonDir, $"pwm{fanIndex}_enable"), "1");
    }

    private static List<HandheldFanPoint> ReadHardwareCurve(string hwmonDir, int fanIndex)
    {
        var pts = new List<HandheldFanPoint>(8);
        for (int i = 1; i <= 8; i++)
        {
            string tf = Path.Combine(hwmonDir, $"pwm{fanIndex}_auto_point{i}_temp");
            string pf = Path.Combine(hwmonDir, $"pwm{fanIndex}_auto_point{i}_pwm");
            if (!File.Exists(tf) || !File.Exists(pf)) break;
            int temp = ReadInt(tf, 50);
            int pwm = ReadInt(pf, 0);
            int pct = (int)Math.Clamp(Math.Round(pwm * 100.0 / 255.0), 0, 100);
            pts.Add(new HandheldFanPoint { TempC = temp, Pct = pct });
        }
        return pts;
    }

    public (bool Ok, string Message) SetCpuBoost(bool enabled)
    {
        if (ShouldUseDaemon())
            return LinuxDaemonClient.Call("hh_set_cpu_boost", new { enabled });
        if (!HasWritePrivilege()) return (false, "Click 'Enable Tuning' to toggle CPU boost.");
        string val = enabled ? "1" : "0";
        string globalBoost = Path.Combine(_sysRoot, "devices", "system", "cpu", "cpufreq", "boost");
        try
        {
            if (File.Exists(globalBoost))
            {
                WriteText(globalBoost, val);
                return (true, enabled ? "CPU Turbo Boost enabled" : "CPU Turbo Boost disabled (cooler & quieter)");
            }
            string cpuRoot = Path.Combine(_sysRoot, "devices", "system", "cpu");
            int updated = 0;
            if (Directory.Exists(cpuRoot))
            {
                foreach (string cpuDir in Directory.GetDirectories(cpuRoot, "cpu*"))
                {
                    string bn = Path.GetFileName(cpuDir);
                    if (bn.Length <= 3 || !bn[3..].All(char.IsDigit)) continue;
                    string onFile = Path.Combine(cpuDir, "online");
                    if (File.Exists(onFile) && ReadInt(onFile, 1) == 0) continue;
                    string bf = Path.Combine(cpuDir, "cpufreq", "boost");
                    if (File.Exists(bf))
                    {
                        try { WriteText(bf, val); updated++; } catch { }
                    }
                }
            }
            return updated > 0
                ? (true, enabled ? $"CPU Turbo Boost enabled ({updated} threads)" : $"CPU Turbo Boost disabled ({updated} threads)")
                : (false, "CPU boost sysfs control unavailable.");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    public (bool Ok, string Message) SetCpuSmt(bool enabled)
    {
        if (ShouldUseDaemon())
            return LinuxDaemonClient.Call("hh_set_smt", new { enabled });
        if (!HasWritePrivilege()) return (false, "Click 'Enable Tuning' to toggle SMT.");
        string smtCtrl = Path.Combine(_sysRoot, "devices", "system", "cpu", "smt", "control");
        if (!File.Exists(smtCtrl)) return (false, "SMT control not available on this kernel.");
        try
        {
            WriteText(smtCtrl, enabled ? "on" : "off");
            return (true, enabled ? "SMT ON (all logical threads)" : "SMT OFF (physical cores only)");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    public (bool Ok, string Message) SetCpuMaxClock(int maxMhz)
    {
        if (ShouldUseDaemon())
            return LinuxDaemonClient.Call("hh_set_cpu_max_clock", new { maxMhz });
        if (!HasWritePrivilege()) return (false, "Click 'Enable Tuning' to cap CPU clock.");
        string cpuRoot = Path.Combine(_sysRoot, "devices", "system", "cpu");
        if (!Directory.Exists(cpuRoot)) return (false, "CPU sysfs unavailable.");
        int updated = 0;
        int appliedMhz = 0;
        try
        {
            foreach (string cpuDir in Directory.GetDirectories(cpuRoot, "cpu*"))
            {
                string bn = Path.GetFileName(cpuDir);
                if (bn.Length <= 3 || !bn[3..].All(char.IsDigit)) continue;
                string onFile = Path.Combine(cpuDir, "online");
                if (File.Exists(onFile) && ReadInt(onFile, 1) == 0) continue;
                string cf = Path.Combine(cpuDir, "cpufreq");
                string sf = Path.Combine(cf, "scaling_max_freq");
                if (!File.Exists(sf)) continue;
                int hwMin = ReadInt(Path.Combine(cf, "cpuinfo_min_freq"), 600_000);
                int hwMax = ReadInt(Path.Combine(cf, "cpuinfo_max_freq"), 5_100_000);
                int targetKhz = maxMhz <= 0 ? hwMax : Math.Clamp(maxMhz * 1000, hwMin, hwMax);
                appliedMhz = maxMhz <= 0 ? 0 : (int)Math.Round(targetKhz / 1000.0);
                try { WriteText(sf, targetKhz.ToString(CultureInfo.InvariantCulture)); updated++; } catch { }
            }
            return updated > 0
                ? (true, appliedMhz > 0 ? $"CPU Max Clock → {appliedMhz} MHz" : "CPU Max Clock → Uncapped")
                : (false, "CPU scaling_max_freq unavailable.");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    public (bool Ok, string Message) SetCpuEpp(string epp)
    {
        if (ShouldUseDaemon())
            return LinuxDaemonClient.Call("hh_set_cpu_epp", new { epp });
        if (!HasWritePrivilege()) return (false, "Click 'Enable Tuning' to change AMD EPP.");
        string cpuRoot = Path.Combine(_sysRoot, "devices", "system", "cpu");
        if (!Directory.Exists(cpuRoot)) return (false, "CPU sysfs unavailable.");
        string cleanEpp = epp.Trim();
        int updated = 0;
        try
        {
            foreach (string cpuDir in Directory.GetDirectories(cpuRoot, "cpu*"))
            {
                string bn = Path.GetFileName(cpuDir);
                if (bn.Length <= 3 || !bn[3..].All(char.IsDigit)) continue;
                string onFile = Path.Combine(cpuDir, "online");
                if (File.Exists(onFile) && ReadInt(onFile, 1) == 0) continue;
                string cf = Path.Combine(cpuDir, "cpufreq");
                string eppFile = Path.Combine(cf, "energy_performance_preference");
                if (!File.Exists(eppFile)) continue;
                try
                {
                    // On amd-pstate-epp / intel_pstate, writing any non-performance EPP while governor is 'performance' fails with EBUSY/EINVAL.
                    if (!cleanEpp.Equals("performance", StringComparison.OrdinalIgnoreCase))
                    {
                        string govFile = Path.Combine(cf, "scaling_governor");
                        if (File.Exists(govFile) && ReadTrim(govFile).Equals("performance", StringComparison.OrdinalIgnoreCase))
                            WriteText(govFile, "powersave");
                    }
                    WriteText(eppFile, cleanEpp);
                    updated++;
                }
                catch { }
            }
            return updated > 0 ? (true, $"AMD EPP → {cleanEpp} ({updated} threads)") : (false, "No EPP-capable CPU threads found.");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    public (bool Ok, string Message) SetGpuClockRange(int minMhz, int maxMhz)
    {
        if (ShouldUseDaemon())
        {
            var r = LinuxDaemonClient.Call("hh_set_gpu_clock", new { minMhz, maxMhz });
            if (r.Ok)
            {
                _gpuLockedMinMhz = minMhz > 0 ? minMhz : 0;
                _gpuLockedMaxMhz = maxMhz > 0 ? maxMhz : 0;
                _gpuClockMode = (minMhz <= 0 && maxMhz <= 0) ? "auto" : "manual";
            }
            return r;
        }
        if (!HasWritePrivilege()) return (false, "Click 'Enable Tuning' to pin GPU clocks.");
        if (string.IsNullOrEmpty(_drmDeviceDir)) return (false, "No AMD DRM GPU detected.");

        string perfFile = Path.Combine(_drmDeviceDir, "power_dpm_force_performance_level");
        string odFile = Path.Combine(_drmDeviceDir, "pp_od_clk_voltage");
        if (!File.Exists(perfFile) || !File.Exists(odFile))
            return (false, "AMD pp_od_clk_voltage not exposed by kernel.");

        try
        {
            if (minMhz <= 0 && maxMhz <= 0)
            {
                // Ignore EINVAL on r/c if kernel is already in auto mode; always force auto
                try { WriteText(odFile, "r\n"); WriteText(odFile, "c\n"); } catch { }
                WriteText(perfFile, "auto");
                _gpuLockedMinMhz = 0;
                _gpuLockedMaxMhz = 0;
                _gpuClockMode = "auto";
                return (true, "GPU clock restored to Dynamic Auto");
            }

            int cMin = SafeClamp(minMhz > 0 ? minMhz : GpuClockMinRangeMhz, GpuClockMinRangeMhz, GpuClockMaxRangeMhz);
            int cMax = SafeClamp(maxMhz > 0 ? maxMhz : cMin, cMin, GpuClockMaxRangeMhz);

            WriteText(perfFile, "manual");
            WriteText(odFile, $"s 0 {cMin}\n");
            WriteText(odFile, $"s 1 {cMax}\n");
            WriteText(odFile, "c\n");
            _gpuLockedMinMhz = cMin;
            _gpuLockedMaxMhz = cMax;
            _gpuClockMode = "manual";
            return (true, cMin == cMax ? $"GPU clock pinned at {cMax} MHz" : $"GPU clock range {cMin}–{cMax} MHz");
        }
        catch (Exception ex) { return (false, $"GPU clock write failed: {ex.Message}"); }
    }

    public (bool Ok, string Message) SetChargeLimit(int limitPct)
    {
        if (ShouldUseDaemon())
            return LinuxDaemonClient.Call("hh_set_charge_limit", new { limitPct });
        if (!HasWritePrivilege()) return (false, "Click 'Enable Tuning' to change battery charge limit.");
        int clamped = Math.Clamp(limitPct, 60, 100);
        try
        {
            if (!string.IsNullOrEmpty(_batteryDir))
            {
                string f = Path.Combine(_batteryDir, "charge_control_end_threshold");
                if (File.Exists(f))
                {
                    WriteText(f, clamped.ToString(CultureInfo.InvariantCulture));
                    Settings.ChargeLimitPct = clamped;
                    SaveSettings();
                    return (true, clamped <= 80 ? $"Battery Care active ({clamped}% max charge)" : $"Full Charge mode ({clamped}%)");
                }
            }
            return (false, "Battery charge threshold sysfs not supported on this device.");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    public (bool Ok, string Message) SetBootSound(bool enabled)
    {
        if (ShouldUseDaemon())
            return LinuxDaemonClient.Call("hh_set_boot_sound", new { enabled });
        if (!HasWritePrivilege()) return (false, "Click 'Enable Tuning' to change boot sound.");
        if (string.IsNullOrEmpty(_armouryDir)) return (false, "ASUS Armoury not present.");
        string f = Path.Combine(_armouryDir, "boot_sound", "current_value");
        if (!File.Exists(f)) return (false, "boot_sound unavailable.");
        try
        {
            WriteText(f, enabled ? "1" : "0");
            Settings.BootSound = enabled;
            SaveSettings();
            return (true, enabled ? "Boot POST sound ON" : "Boot POST sound OFF");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    public (bool Ok, string Message) SetMcuPowersave(bool enabled)
    {
        if (ShouldUseDaemon())
            return LinuxDaemonClient.Call("hh_set_mcu_powersave", new { enabled });
        if (!HasWritePrivilege()) return (false, "Click 'Enable Tuning' to toggle MCU power save.");
        if (string.IsNullOrEmpty(_armouryDir)) return (false, "ASUS Armoury not present.");
        string f = Path.Combine(_armouryDir, "mcu_powersave", "current_value");
        if (!File.Exists(f)) return (false, "mcu_powersave unavailable.");
        try
        {
            WriteText(f, enabled ? "1" : "0");
            Settings.McuPowersave = enabled;
            SaveSettings();
            return (true, enabled ? "MCU Power Save ON (better sleep battery)" : "MCU Power Save OFF");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    // ==================== AUTOTDP & CONFLICT GUARD ====================

    private void RecordExpectedTdp(int spl, int sppt, int fppt)
    {
        _expectedSplW = spl;
        _expectedSpptW = sppt;
        _expectedFpptW = fppt;
        TdpConflictDetected = false;
        TdpConflictDetail = "";
    }

    private static List<string> DetectPowerDaemons()
    {
        var found = new List<string>();
        string wants = "/etc/systemd/system/multi-user.target.wants";
        var map = new (string Unit, string Label)[]
        {
            ("powerstation.service", "PowerStation (Bazzite/Steam TDP)"),
            ("hhd.service", "Handheld Daemon (HHD)"),
            ("tuned.service", "TuneD"),
            ("power-profiles-daemon.service", "power-profiles-daemon"),
            ("asusd.service", "asusd"),
        };
        if (Directory.Exists(wants))
        {
            foreach (var (unit, label) in map)
            {
                if (File.Exists(Path.Combine(wants, unit)))
                    found.Add(label);
            }
        }
        return found;
    }

    public void CheckTdpConflict(int actualSplW)
    {
        if (_expectedSplW == null || !SupportsTdpControl) return;
        // Allow ±2W tolerance for ASUS EC/Armoury firmware rounding (e.g. 25W read back as 24W)
        if (Math.Abs(actualSplW - _expectedSplW.Value) <= 2)
        {
            TdpConflictDetected = false;
            TdpConflictDetail = "";
            return;
        }

        string culprit = DetectedPowerDaemons.Count > 0 ? DetectedPowerDaemons[0] : "Steam TDP / External Daemon";
        TdpConflictDetected = !Settings.TdpGuard;
        TdpConflictDetail = $"{culprit} overwrote {_expectedSplW.Value}W → {actualSplW}W";

        if (Settings.TdpGuard && HasWritePrivilege() && (DateTime.UtcNow - _lastGuardUtc).TotalSeconds >= 2.0)
        {
            _lastGuardUtc = DateTime.UtcNow;
            int target = _expectedSplW.Value;
            var r = SetTdp(target, _expectedSpptW, _expectedFpptW);
            if (r.Ok) TdpConflictDetail = $"TDP Guard blocked {culprit} (restored {target}W)";
        }
    }

    public void TickAutoTdp(int gpuBusyPct, double apuPowerW, double liveFps = 0, double liveLow1Fps = 0)
    {
        var cfg = Settings.AutoTdp;
        if (!cfg.Enabled || !SupportsTdpControl || !HasWritePrivilege())
        {
            AutoTdpStatus = "Off";
            return;
        }

        int minW = SafeClamp(cfg.MinW, SplMinW, SplMaxW);
        int maxW = SafeClamp(cfg.MaxW, minW, SplMaxW);
        int targetFps = SafeClamp(cfg.TargetFps, 24, 144);
        int curSpl = ReadCurrentSplW();
        int nextSpl = curSpl;

        if (liveFps > 0.5)
        {
            double deficit = targetFps - liveFps;
            bool lowStutter = liveLow1Fps > 0 && liveLow1Fps < targetFps * 0.85;
            if (deficit > 1.5 || lowStutter)
            {
                _autoTdpLowStreak = 0;
                int stepUp = deficit >= 10 ? 4 : (deficit >= 5 ? 3 : 2);
                nextSpl = Math.Min(maxW, curSpl + stepUp);
                AutoTdpStatus = $"{liveFps:F0}/{targetFps} FPS → {nextSpl}W";
            }
            else if (liveFps >= targetFps - 0.5 && (liveLow1Fps <= 0 || liveLow1Fps >= targetFps * 0.92) && gpuBusyPct < 82)
            {
                if (++_autoTdpLowStreak >= 3 && curSpl > minW)
                {
                    _autoTdpLowStreak = 0;
                    nextSpl = Math.Max(minW, curSpl - 1);
                }
                AutoTdpStatus = $"Locked {liveFps:F0} FPS • {nextSpl}W";
            }
            else
            {
                _autoTdpLowStreak = 0;
                AutoTdpStatus = $"Steady {liveFps:F0}/{targetFps} FPS • {curSpl}W";
            }
        }
        else
        {
            bool powerLimited = gpuBusyPct >= 93 && (apuPowerW <= 0.1 || apuPowerW >= curSpl - 1.8);
            if (powerLimited && curSpl < maxW)
            {
                _autoTdpLowStreak = 0;
                nextSpl = Math.Min(maxW, curSpl + 2);
                AutoTdpStatus = $"GPU {gpuBusyPct}% → {nextSpl}W";
            }
            else if (gpuBusyPct <= 72 && curSpl > minW)
            {
                if (++_autoTdpLowStreak >= 3)
                {
                    _autoTdpLowStreak = 0;
                    nextSpl = Math.Max(minW, curSpl - 1);
                }
                AutoTdpStatus = $"GPU {gpuBusyPct}% • {nextSpl}W";
            }
            else
            {
                _autoTdpLowStreak = 0;
                AutoTdpStatus = $"GPU {gpuBusyPct}% • {curSpl}W";
            }
        }

        nextSpl = SafeClamp(nextSpl, minW, maxW);
        if (nextSpl != curSpl)
            SetTdp(nextSpl, Math.Min(SpptMaxW, Math.Max(SpptMinW, nextSpl + 4)), Math.Min(FpptMaxW, Math.Max(FpptMinW, nextSpl + 8)));
    }

    // ==================== A/B EFFICIENCY DIFF ENGINE ====================

    public void StartEfficiencyRecording(string slot, string label, int targetSplW)
    {
        var target = new HandheldEfficiencySlot { Label = label, TargetSplW = targetSplW };
        if (slot.Equals("A", StringComparison.OrdinalIgnoreCase)) SlotA = target;
        else SlotB = target;
        _recordingSlot = slot.ToUpperInvariant();
    }

    public void StopEfficiencyRecording() => _recordingSlot = null;
    public string? ActiveRecordingSlot => _recordingSlot;

    public void RecordEfficiencyTick(HandheldTelemetrySnapshot h, double cpuTempC, double gpuTempC, double fps = 0, double low1Fps = 0)
    {
        if (_recordingSlot == null) return;
        var slot = _recordingSlot == "A" ? SlotA : SlotB;
        if (slot == null) return;

        double sysW = (!h.OnAcPower && h.BatteryDrawW >= 1.5) ? h.BatteryDrawW : Math.Max(6.0, h.ApuPowerW + 5.5);
        int n = slot.Samples;
        slot.AvgApuW = Math.Round((slot.AvgApuW * n + h.ApuPowerW) / (n + 1), 1);
        slot.AvgSystemW = Math.Round((slot.AvgSystemW * n + sysW) / (n + 1), 1);
        slot.AvgCpuTempC = Math.Round((slot.AvgCpuTempC * n + cpuTempC) / (n + 1), 1);
        slot.AvgGpuTempC = Math.Round((slot.AvgGpuTempC * n + gpuTempC) / (n + 1), 1);
        double wh = h.EnergyFullWh > 0 ? h.EnergyFullWh : 80.0;
        slot.EstBatteryMinutes = (int)Math.Round((wh / Math.Max(5.0, slot.AvgSystemW)) * 60.0);
        slot.Samples = n + 1;
        if (fps > 0.5)
        {
            int fn = slot.FpsSamples;
            slot.AvgFps = Math.Round((slot.AvgFps * fn + fps) / (fn + 1), 1);
            slot.Low1Fps = Math.Round((slot.Low1Fps * fn + (low1Fps > 0 ? low1Fps : fps)) / (fn + 1), 1);
            slot.FpsSamples = fn + 1;
            slot.FpsPerWatt = Math.Round(slot.AvgFps / Math.Max(5.0, slot.AvgSystemW), 2);
        }
    }

    public string GetEfficiencyDiffSummary()
    {
        if (SlotA == null || SlotB == null || SlotA.Samples == 0 || SlotB.Samples == 0)
            return "Capture Profile A and Profile B to compare real FPS/W, wattage, temps & battery runtime.";

        double dW = Math.Round(SlotB.AvgSystemW - SlotA.AvgSystemW, 1);
        double dTemp = Math.Round(SlotB.AvgCpuTempC - SlotA.AvgCpuTempC, 1);
        int dMin = SlotB.EstBatteryMinutes - SlotA.EstBatteryMinutes;
        if (SlotA.FpsSamples > 0 && SlotB.FpsSamples > 0)
        {
            double dFps = Math.Round(SlotB.AvgFps - SlotA.AvgFps, 1);
            double dLow = Math.Round(SlotB.Low1Fps - SlotA.Low1Fps, 1);
            int pct = (int)Math.Round(dFps / Math.Max(1.0, SlotA.AvgFps) * 100.0);
            return $"{SlotB.Label} vs {SlotA.Label}: {(dFps >= 0 ? "+" : "")}{dFps:F1} FPS ({(pct >= 0 ? "+" : "")}{pct}%, 1% {(dLow >= 0 ? "+" : "")}{dLow:F1}) · {(dW >= 0 ? "+" : "")}{dW:F1}W · {(dMin >= 0 ? "+" : "")}{dMin}m bat · {SlotB.FpsPerWatt:F2} vs {SlotA.FpsPerWatt:F2} FPS/W";
        }
        return $"{SlotB.Label} vs {SlotA.Label}: {(dW >= 0 ? "+" : "")}{dW:F1}W total · {(dTemp >= 0 ? "+" : "")}{dTemp:F1}°C · {(dMin >= 0 ? "+" : "")}{dMin} min full-charge battery";
    }

    // ==================== SHARED PERSISTENCE ====================

    private static HandheldSettings SanitizeLoadedSettings(HandheldSettings? loaded)
    {
        var s = loaded ?? new HandheldSettings();
        s.AutoTdp ??= new HandheldAutoTdpConfig();
        s.Rgb ??= new HandheldRgbConfig();
        s.BatteryProfile ??= new HandheldPowerProfile();
        s.AcProfile ??= new HandheldPowerProfile { PresetId = "performance", SplW = 25, SpptW = 35, FpptW = 45, ThermalProfile = "performance" };
        s.DockedProfile ??= new HandheldPowerProfile { PresetId = "turbo", SplW = 30, SpptW = 40, FpptW = 50, ThermalProfile = "performance", CpuEpp = "performance", FanPreset = "cool" };
        s.FanCurve ??= new HandheldFanCurveConfig();
        s.FanCurve.Preset = string.IsNullOrWhiteSpace(s.FanCurve.Preset) ? "auto" : s.FanCurve.Preset;
        if (s.FanCurve.Fan1Points == null || s.FanCurve.Fan1Points.Count != 8)
            s.FanCurve.Fan1Points = GetBuiltInFanCurvePoints("balanced");
        if (s.FanCurve.Fan2Points == null || s.FanCurve.Fan2Points.Count != 8)
            s.FanCurve.Fan2Points = GetBuiltInFanCurvePoints("balanced");
        s.PerGameProfiles ??= new Dictionary<string, HandheldGameProfile>(StringComparer.OrdinalIgnoreCase);
        return s;
    }

    private HandheldSettings LoadSettings()
    {
        try
        {
            if (File.Exists(_configPath))
            {
                _lastConfigWriteUtc = File.GetLastWriteTimeUtc(_configPath);
                var loaded = JsonSerializer.Deserialize<HandheldSettings>(File.ReadAllText(_configPath), JsonOpts);
                return SanitizeLoadedSettings(loaded);
            }
        }
        catch { }
        return SanitizeLoadedSettings(null);
    }

    private void ReloadIfChangedOnDisk()
    {
        try
        {
            if (!File.Exists(_configPath)) return;
            var wt = File.GetLastWriteTimeUtc(_configPath);
            if (wt <= _lastConfigWriteUtc) return;
            _lastConfigWriteUtc = wt;
            var loaded = JsonSerializer.Deserialize<HandheldSettings>(File.ReadAllText(_configPath), JsonOpts);
            if (loaded != null) Settings = SanitizeLoadedSettings(loaded);
        }
        catch { }
    }

    public void SaveSettings()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_configPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = _configPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Settings, JsonOpts));
            File.Move(tmp, _configPath, overwrite: true);
            _lastConfigWriteUtc = File.GetLastWriteTimeUtc(_configPath);
        }
        catch { }
    }

    private void EnsureDefaultFanPoints()
    {
        if (Settings.FanCurve.Fan1Points == null || Settings.FanCurve.Fan1Points.Count != 8)
            Settings.FanCurve.Fan1Points = GetBuiltInFanCurvePoints("balanced");
        if (Settings.FanCurve.Fan2Points == null || Settings.FanCurve.Fan2Points.Count != 8)
            Settings.FanCurve.Fan2Points = GetBuiltInFanCurvePoints("balanced");
    }

    private static HandheldPowerProfile CloneProfile(HandheldPowerProfile p) => new()
    {
        PresetId = p.PresetId,
        SplW = p.SplW,
        SpptW = p.SpptW,
        FpptW = p.FpptW,
        ThermalProfile = p.ThermalProfile,
        CpuBoost = p.CpuBoost,
        CpuSmt = p.CpuSmt,
        CpuMaxClockMhz = p.CpuMaxClockMhz,
        CpuGovernor = p.CpuGovernor,
        CpuEpp = p.CpuEpp,
        GpuClockMinMhz = p.GpuClockMinMhz,
        GpuClockMaxMhz = p.GpuClockMaxMhz,
        FanPreset = p.FanPreset,
    };

    private static string FormatFanLabel(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "cpu_fan" => "CPU Fan",
        "gpu_fan" => "GPU Fan",
        "mid_fan" => "Mid Fan",
        _ => raw.Trim()
    };

    private static void WriteText(string path, string val) => File.WriteAllText(path, val);
    private static string ReadTrim(string path) { try { return File.Exists(path) ? File.ReadAllText(path).Trim() : ""; } catch { return ""; } }
    private static int ReadInt(string path, int fallback) => int.TryParse(ReadTrim(path), out int v) ? v : fallback;
    private static long ReadLong(string path) => long.TryParse(ReadTrim(path), out long v) ? v : 0;

    public void Dispose()
    {
        // Note: intentionally do NOT clobber hardware EC fan curves or TDP on Desktop app close
        // when user chose a handheld profile — it stays persistent across Desktop & Gaming Mode!
    }
}
