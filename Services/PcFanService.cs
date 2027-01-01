using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using ElectronNative.Models;
using LibreHardwareMonitor.Hardware;

namespace ElectronNative.Services;

/// <summary>
/// Native Motherboard & PC Case Fan Controller via LibreHardwareMonitorLib + WHQL PawnIO.
/// - Zero extra dependencies (reuses existing PawnIO + LHM stack).
/// - Dynamically discovers Super I/O fan headers (Nuvoton NCT679x, ITE IT868x, ASUS/MSI/Gigabyte/ASRock)
///   and USB fan controllers, pairing each PWM control with its live RPM sensor.
/// - Supports driving case fans from Max(GPU, CPU), GPU Temp, or CPU Temp.
/// - Fail-safe: enforces a 20% minimum speed floor, throttles reads to 3s (0 reads when off & hidden),
///   and ALWAYS restores BIOS/UEFI fan control (SetDefault) on toggle off, Sleep, or app exit.
/// </summary>
public sealed class PcFanService : IDisposable
{
    private sealed class ChannelBinding
    {
        public string Id = "";
        public string Name = "";
        public IHardware Owner = null!;
        public ISensor ControlSensor = null!;
        public ISensor? RpmSensor;
        public int LastRpm;
        public int LastPct;
        public int LastWrittenPct = -1;
        public bool WasSoftwareControlled;
        public FanSmoothingState Smoother = new();
    }

    private readonly object _lock = new();
    private readonly CpuSensorService _cpuSensors;
    private readonly FanSmoothingState _sharedSmoother = new();
    private Computer? _computer;
    private readonly List<IHardware> _hardwareNodes = new();
    private readonly List<ChannelBinding> _channels = new();
    private DateTime _lastPollUtc = DateTime.MinValue;
    private string? _identifyingChannelId;
    private bool _initialized;

    public PcFanConfig Config { get; } = new();
    public bool IsSupported => _initialized && _channels.Count > 0;
    public string ControllerLabel { get; private set; } = "Scanning motherboard...";
    public int LastEffectiveTempC { get; private set; }
    public int LastTargetPct { get; private set; }

    public PcFanService(CpuSensorService cpuSensors, bool deferInit = false)
    {
        _cpuSensors = cpuSensors;
        if (!deferInit)
            TryInitialize();
    }

    public void EnsureInitialized()
    {
        lock (_lock)
        {
            if (!_initialized)
                TryInitializeInternal();
        }
    }

    public void Rescan()
    {
        lock (_lock)
        {
            RestoreAllBiosDefaultsInternal();
            CloseComputerInternal();
            TryInitializeInternal();
        }
    }

    private void TryInitialize()
    {
        lock (_lock) TryInitializeInternal();
    }

    private void TryInitializeInternal()
    {
        _initialized = false;
        _hardwareNodes.Clear();
        _channels.Clear();

        if (!_cpuSensors.IsPawnIoInstalled)
        {
            ControllerLabel = "Requires optional PawnIO (System Health tab)";
            return;
        }
        if (!NvmlService.IsAdministrator())
        {
            ControllerLabel = "Requires Administrator privileges";
            return;
        }

        try
        {
            _computer = new Computer
            {
                IsMotherboardEnabled = true,
                IsControllerEnabled = true,
            };
            _computer.Open();

            var chipNames = new List<string>();
            foreach (var hw in _computer.Hardware)
            {
                CollectHardware(hw, chipNames);
            }

            _initialized = true;
            if (_channels.Count == 0)
            {
                ControllerLabel = chipNames.Count > 0
                    ? $"{string.Join(" · ", chipNames.Distinct())} (no writable PWM headers detected)"
                    : "No controllable motherboard fan headers detected";
            }
            else
            {
                ControllerLabel = chipNames.Count > 0
                    ? string.Join(" · ", chipNames.Distinct().Take(2))
                    : "Motherboard Super I/O";
            }
        }
        catch (Exception ex)
        {
            ControllerLabel = $"Motherboard fan init error: {ex.Message}";
            CloseComputerInternal();
        }
    }

    private void CollectHardware(IHardware hw, List<string> chipNames)
    {
        try
        {
            hw.Update();
            _hardwareNodes.Add(hw);

            var controls = hw.Sensors
                .Where(s => s.SensorType == SensorType.Control && s.Control != null)
                .OrderBy(s => s.Index)
                .ToList();

            if (controls.Count > 0)
            {
                if (!string.IsNullOrWhiteSpace(hw.Name))
                    chipNames.Add(hw.Name.Trim());

                var rpmSensors = hw.Sensors
                    .Where(s => s.SensorType == SensorType.Fan)
                    .OrderBy(s => s.Index)
                    .ToList();

                foreach (var ctrl in controls)
                {
                    var matchedRpm = MatchRpmSensor(ctrl, rpmSensors);
                    string id = ctrl.Identifier.ToString();
                    string niceName = BuildFriendlyFanName(ctrl.Name, matchedRpm?.Name, ctrl.Index);

                    int rpm = matchedRpm?.Value.HasValue == true ? (int)Math.Round(matchedRpm.Value.Value) : 0;
                    int pct = ctrl.Value.HasValue ? (int)Math.Round(ctrl.Value.Value) : 0;

                    _channels.Add(new ChannelBinding
                    {
                        Id = id,
                        Name = niceName,
                        Owner = hw,
                        ControlSensor = ctrl,
                        RpmSensor = matchedRpm,
                        LastRpm = rpm,
                        LastPct = pct,
                    });
                }
            }

            foreach (var sub in hw.SubHardware)
                CollectHardware(sub, chipNames);
        }
        catch { }
    }

    private static ISensor? MatchRpmSensor(ISensor ctrl, List<ISensor> rpmSensors)
    {
        // 1) Exact index match (standard on Nuvoton NCT6798D / ITE Super I/O!)
        var byIndex = rpmSensors.FirstOrDefault(r => r.Index == ctrl.Index);
        if (byIndex != null) return byIndex;

        // 2) Trailing number match (e.g. "Fan Control #2" -> "Fan #2")
        var m = Regex.Match(ctrl.Name ?? "", @"#(\d+)");
        if (m.Success)
        {
            string tag = "#" + m.Groups[1].Value;
            var byNum = rpmSensors.FirstOrDefault(r => (r.Name ?? "").Contains(tag, StringComparison.OrdinalIgnoreCase));
            if (byNum != null) return byNum;
        }

        // 3) Exact name match
        return rpmSensors.FirstOrDefault(r => string.Equals(r.Name, ctrl.Name, StringComparison.OrdinalIgnoreCase));
    }

    private static string BuildFriendlyFanName(string? ctrlName, string? rpmName, int idx)
    {
        string raw = !string.IsNullOrWhiteSpace(rpmName) ? rpmName : (ctrlName ?? $"PC Fan #{idx + 1}");
        raw = raw.Replace("Fan Control", "PC Fan", StringComparison.OrdinalIgnoreCase).Trim();
        if (raw.StartsWith("Fan #", StringComparison.OrdinalIgnoreCase))
            raw = "PC " + raw;
        return raw;
    }

    public PcFanChannelOverride GetOrCreateOverride(string channelId)
    {
        lock (_lock)
        {
            if (!Config.ChannelOverrides.TryGetValue(channelId, out var ov))
            {
                var ch = _channels.FirstOrDefault(c => c.Id == channelId);
                bool pumpLike = ch != null && (ch.LastRpm >= 2500 || ch.Name.Contains("Pump", StringComparison.OrdinalIgnoreCase));
                ov = new PcFanChannelOverride
                {
                    Mode = "shared",
                    TempSource = Config.TempSource,
                    FixedPct = pumpLike ? 75 : Math.Clamp(ch?.LastPct ?? 55, 20, 100),
                    FanLowPct = Config.FanLowPct,
                    FanMidPct = Config.FanMidPct,
                    FanHighPct = Config.FanHighPct,
                };
                Config.ChannelOverrides[channelId] = ov;
            }
            return ov;
        }
    }

    public void SetChannelCustomName(string channelId, string? name)
    {
        lock (_lock)
        {
            var ov = GetOrCreateOverride(channelId);
            string trimmed = (name ?? "").Trim();
            ov.CustomName = string.IsNullOrWhiteSpace(trimmed) ? null : (trimmed.Length > 24 ? trimmed[..24].Trim() : trimmed);
        }
    }

    public async System.Threading.Tasks.Task<(bool Ok, string Message)> IdentifyChannelAsync(string channelId, int durationMs = 4000)
    {
        ChannelBinding? ch;
        string displayName;
        int testPct;

        lock (_lock)
        {
            if (!_initialized) return (false, "Motherboard fan controller not ready.");
            ch = _channels.FirstOrDefault(c => c.Id == channelId);
            if (ch == null || ch.ControlSensor.Control == null)
                return (false, "Fan header control unavailable.");

            Config.ChannelOverrides.TryGetValue(ch.Id, out var ov);
            displayName = !string.IsNullOrWhiteSpace(ov?.CustomName) ? ov!.CustomName! : ch.Name;
            bool pumpLike = ch.LastRpm >= 2500 || ch.Name.Contains("Pump", StringComparison.OrdinalIgnoreCase);
            testPct = pumpLike ? 90 : 100;
            _identifyingChannelId = channelId;

            try { ch.ControlSensor.Control.SetSoftware(testPct); }
            catch (Exception ex)
            {
                _identifyingChannelId = null;
                return (false, $"Could not spin up {displayName}: {ex.Message}");
            }
        }

        await System.Threading.Tasks.Task.Delay(Math.Clamp(durationMs, 1500, 6000));

        lock (_lock)
        {
            if (_identifyingChannelId == channelId)
                _identifyingChannelId = null;

            if (ch.ControlSensor.Control != null)
            {
                bool shouldBeDriven = Config.Enabled && Config.EnabledChannels.Contains(ch.Id);
                if (shouldBeDriven)
                {
                    ch.LastWrittenPct = -1; // Next tick restores exact curve/fixed speed
                }
                else
                {
                    try { ch.ControlSensor.Control.SetDefault(); } catch { }
                    ch.WasSoftwareControlled = false;
                    ch.LastWrittenPct = -1;
                }
            }
        }

        return (true, $"Finished identifying '{displayName}' (restored previous fan mode).");
    }

    public void InvalidateChannelWriteCache(string? channelId = null)
    {
        lock (_lock)
        {
            foreach (var c in _channels)
            {
                if (channelId == null || c.Id == channelId)
                    c.LastWrittenPct = -1;
            }
        }
    }

    public List<PcFanChannelInfo> GetChannelsSnapshot(bool includeInactiveZeroRpm = false)
    {
        lock (_lock)
        {
            var list = new List<PcFanChannelInfo>();
            var activeOnes = _channels.Where(c => c.LastRpm > 50 || Config.EnabledChannels.Contains(c.Id)).ToList();
            var source = (includeInactiveZeroRpm || activeOnes.Count == 0) ? _channels : activeOnes;

            foreach (var c in source)
            {
                bool controlled = Config.Enabled && Config.EnabledChannels.Contains(c.Id);
                bool pumpLike = c.LastRpm >= 2500 || c.Name.Contains("Pump", StringComparison.OrdinalIgnoreCase);
                Config.ChannelOverrides.TryGetValue(c.Id, out var ov);
                string displayName = !string.IsNullOrWhiteSpace(ov?.CustomName) ? ov!.CustomName! : c.Name;
                string mode = ov?.Mode ?? "shared";
                int fixedPct = ov?.FixedPct ?? 75;

                list.Add(new PcFanChannelInfo
                {
                    Id = c.Id,
                    Name = displayName,
                    DefaultName = c.Name,
                    Mode = mode,
                    FixedPct = fixedPct,
                    Rpm = c.LastRpm,
                    ControlPercent = c.LastPct,
                    IsControlled = controlled,
                    PossiblePump = pumpLike,
                });
            }
            return list;
        }
    }

    public (bool Ok, string Message) SetEnabled(bool enabled)
    {
        lock (_lock)
        {
            if (enabled && !_initialized)
                TryInitializeInternal();

            if (enabled && _channels.Count == 0)
            {
                Config.Enabled = false;
                return (false, ControllerLabel);
            }

            Config.Enabled = enabled;

            if (enabled)
            {
                // Auto-select connected non-pump fans the first time user turns PC Fan Curve ON
                if (Config.EnabledChannels.Count == 0)
                {
                    foreach (var c in _channels)
                    {
                        bool pumpLike = c.LastRpm >= 2500 || c.Name.Contains("Pump", StringComparison.OrdinalIgnoreCase);
                        if (c.LastRpm > 50 && !pumpLike)
                            Config.EnabledChannels.Add(c.Id);
                    }
                    // Fallback if RPM readback wasn't populated yet
                    if (Config.EnabledChannels.Count == 0 && _channels.Count > 0)
                        Config.EnabledChannels.Add(_channels[0].Id);
                }
                foreach (var c in _channels) c.LastWrittenPct = -1;
                return (true, $"PC Fan Curve active ({Config.EnabledChannels.Count} header{(Config.EnabledChannels.Count == 1 ? "" : "s")} via {ControllerLabel}).");
            }
            else
            {
                RestoreAllBiosDefaultsInternal();
                return (true, "Restored all PC & case fans to automatic BIOS curve.");
            }
        }
    }

    public void ToggleChannel(string channelId, bool controlWithCurve)
    {
        lock (_lock)
        {
            var ch = _channels.FirstOrDefault(c => c.Id == channelId);
            if (controlWithCurve)
            {
                if (!Config.EnabledChannels.Contains(channelId))
                    Config.EnabledChannels.Add(channelId);
                if (ch != null) ch.LastWrittenPct = -1;
            }
            else
            {
                Config.EnabledChannels.Remove(channelId);
                if (ch != null && ch.WasSoftwareControlled)
                {
                    try { ch.ControlSensor.Control?.SetDefault(); } catch { }
                    ch.WasSoftwareControlled = false;
                    ch.LastWrittenPct = -1;
                }
            }
        }
    }

    public int EvaluateCurve(int tempC) => EvaluateCurvePoints(tempC, Config.FanLowPct, Config.FanMidPct, Config.FanHighPct);

    private int EvaluateCurvePoints(int tempC, int rawLow, int rawMid, int rawHigh)
    {
        int lowP = Math.Clamp(rawLow, 20, 100);
        int midP = Math.Clamp(rawMid, lowP, 100);
        int highP = Math.Clamp(rawHigh, midP, 100);

        if (tempC <= Config.TempLowC) return lowP;
        if (tempC >= Config.TempHighC) return highP;
        if (tempC <= Config.TempMidC)
        {
            double f = (double)(tempC - Config.TempLowC) / Math.Max(1, Config.TempMidC - Config.TempLowC);
            return Math.Clamp((int)Math.Round(lowP + f * (midP - lowP)), 20, 100);
        }
        else
        {
            double f = (double)(tempC - Config.TempMidC) / Math.Max(1, Config.TempHighC - Config.TempMidC);
            return Math.Clamp((int)Math.Round(midP + f * (highP - midP)), 20, 100);
        }
    }

    private static int ResolveTemp(string source, int gpuTempC, int cpuInt) => source switch
    {
        "gpu" => gpuTempC,
        "cpu" => cpuInt,
        _ => Math.Max(gpuTempC, cpuInt),
    };

    /// <summary>
    /// Polls motherboard Super I/O sensors at most every 3 seconds (0 reads when disabled & UI closed),
    /// and smoothly applies shared OR per-fan override target PWM % to enabled PC fan headers.
    /// </summary>
    public void Tick(int gpuTempC, double cpuTempC, bool cpuTempValid, bool uiVisible, bool forceApply = false)
    {
        lock (_lock)
        {
            if (!_initialized || _channels.Count == 0) return;
            if (!Config.Enabled && !uiVisible) return;

            if (!forceApply && (DateTime.UtcNow - _lastPollUtc).TotalSeconds < 3.0)
                return;
            _lastPollUtc = DateTime.UtcNow;

            // Zero-waste rule:
            // - When Tuning & Fan tab is visible, update all fan owners so live RPMs stay fresh.
            // - Otherwise (Overview / Tray / Gaming), ONLY poll controllers that have an actively enabled channel
            //   (skips NZXT Kraken USB HID packets completely when Pump is left on BIOS Auto!).
            var owners = uiVisible
                ? _channels.Select(c => c.Owner).Distinct().ToList()
                : _channels.Where(c => Config.EnabledChannels.Contains(c.Id)).Select(c => c.Owner).Distinct().ToList();
            if (owners.Count == 0 && !uiVisible) return;

            foreach (var hw in owners)
            {
                try { hw.Update(); } catch { }
            }

            if (uiVisible)
            {
                foreach (var c in _channels)
                {
                    if (c.RpmSensor?.Value.HasValue == true)
                        c.LastRpm = (int)Math.Round(c.RpmSensor.Value.Value);
                    if (c.ControlSensor.Value.HasValue)
                        c.LastPct = (int)Math.Round(c.ControlSensor.Value.Value);
                }
            }

            int cpuInt = cpuTempValid ? (int)Math.Round(cpuTempC) : gpuTempC;
            int rawSharedTemp = ResolveTemp(Config.TempSource, gpuTempC, cpuInt);
            if (forceApply) _sharedSmoother.Reset();
            int sharedEffTemp = forceApply
                ? rawSharedTemp
                : _sharedSmoother.ResolveEffectiveTemp(rawSharedTemp, Config.HysteresisC, Config.RampDelaySeconds);
            LastEffectiveTempC = sharedEffTemp;
            int sharedTargetPct = EvaluateCurve(sharedEffTemp);
            LastTargetPct = sharedTargetPct;

            if (!Config.Enabled) return;

            foreach (var c in _channels)
            {
                if (c.Id == _identifyingChannelId) continue; // Don't overwrite active 4-second Identify test!
                bool wantControl = Config.EnabledChannels.Contains(c.Id);
                if (wantControl)
                {
                    int targetPct = sharedTargetPct;
                    if (Config.ChannelOverrides.TryGetValue(c.Id, out var ov))
                    {
                        if (ov.Mode == "fixed")
                        {
                            targetPct = Math.Clamp(ov.FixedPct, 20, 100);
                        }
                        else if (ov.Mode == "custom-curve")
                        {
                            int rawChTemp = ResolveTemp(ov.TempSource, gpuTempC, cpuInt);
                            if (forceApply) c.Smoother.Reset();
                            int chTemp = forceApply
                                ? rawChTemp
                                : c.Smoother.ResolveEffectiveTemp(rawChTemp, Config.HysteresisC, Config.RampDelaySeconds);
                            targetPct = EvaluateCurvePoints(chTemp, ov.FanLowPct, ov.FanMidPct, ov.FanHighPct);
                        }
                    }

                    if (forceApply || c.LastWrittenPct < 0 || Math.Abs(targetPct - c.LastWrittenPct) >= 2)
                    {
                        try
                        {
                            c.ControlSensor.Control?.SetSoftware(targetPct);
                            c.LastWrittenPct = targetPct;
                            c.LastPct = targetPct;
                            c.WasSoftwareControlled = true;
                        }
                        catch { }
                    }
                }
                else if (c.WasSoftwareControlled)
                {
                    try { c.ControlSensor.Control?.SetDefault(); } catch { }
                    c.WasSoftwareControlled = false;
                    c.LastWrittenPct = -1;
                }
            }
        }
    }

    public void RestoreAllBiosDefaults()
    {
        lock (_lock) RestoreAllBiosDefaultsInternal();
    }

    private void RestoreAllBiosDefaultsInternal()
    {
        foreach (var c in _channels)
        {
            if (c.WasSoftwareControlled)
            {
                try { c.ControlSensor.Control?.SetDefault(); } catch { }
                c.WasSoftwareControlled = false;
                c.LastWrittenPct = -1;
            }
        }
    }

    private void CloseComputerInternal()
    {
        try { _computer?.Close(); } catch { }
        _computer = null;
        _hardwareNodes.Clear();
        _channels.Clear();
        _initialized = false;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            RestoreAllBiosDefaultsInternal();
            CloseComputerInternal();
        }
    }
}
