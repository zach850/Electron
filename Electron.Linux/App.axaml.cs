using System;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using ElectronLinux.Services;

namespace ElectronLinux;

public partial class App : Application
{
    public LinuxSettingsStore Store { get; private set; } = null!;
    public LinuxCpuSensorService CpuSensors { get; private set; } = null!;
    public LinuxHandheldService Handheld { get; private set; } = null!;
    public LinuxGpuService Gpu { get; private set; } = null!;
    public LinuxHwmonFanService PcFans { get; private set; } = null!;
    public LinuxMangoHudService MangoHud { get; private set; } = null!;
    public LinuxLsfgService Lsfg { get; private set; } = null!;
    public LinuxGameScannerService GameScanner { get; private set; } = null!;
    public LinuxHealthAuditService HealthAudit { get; private set; } = null!;
    public LinuxHardwareSpecsService HardwareSpecs { get; private set; } = null!;
    public LinuxPerGameProfileService PerGameProfiles { get; private set; } = null!;
    public LinuxProfileDiffService ProfileDiff { get; private set; } = null!;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        Store = new LinuxSettingsStore();
        CpuSensors = new LinuxCpuSensorService();
        Handheld = new LinuxHandheldService();
        Gpu = new LinuxGpuService(CpuSensors, handheld: Handheld);
        PcFans = new LinuxHwmonFanService();
        MangoHud = new LinuxMangoHudService();
        Lsfg = new LinuxLsfgService();
        GameScanner = new LinuxGameScannerService();
        HealthAudit = new LinuxHealthAuditService(Gpu, Handheld);
        HardwareSpecs = new LinuxHardwareSpecsService();
        ProfileDiff = new LinuxProfileDiffService(Store.ConfigDirectory);
        PerGameProfiles = new LinuxPerGameProfileService(Gpu, Store, appliedId =>
        {
            Store.Settings.ActiveProfileId = appliedId;
            ProfileDiff.NotifyProfileSwitched(appliedId);
        }, Lsfg);

        // Sync saved fan curve points (never force fan takeover until user picks a preset or already enabled)
        var savedGpuFan = Store.Settings.GpuFanCurve;
        Gpu.FanCurve.FanLowPct = savedGpuFan.FanLowPct;
        Gpu.FanCurve.FanMidPct = savedGpuFan.FanMidPct;
        Gpu.FanCurve.FanHighPct = savedGpuFan.FanHighPct;
        Gpu.FanCurve.HysteresisC = savedGpuFan.HysteresisC;
        Gpu.FanCurve.RampDelaySeconds = savedGpuFan.RampDelaySeconds;

        var savedPc = Store.Settings.PcFans;
        PcFans.Config.TempSource = savedPc.TempSource;
        PcFans.Config.FanLowPct = savedPc.FanLowPct;
        PcFans.Config.FanMidPct = savedPc.FanMidPct;
        PcFans.Config.FanHighPct = savedPc.FanHighPct;
        PcFans.Config.HysteresisC = savedPc.HysteresisC;
        PcFans.Config.RampDelaySeconds = savedPc.RampDelaySeconds;
        PcFans.Config.EnabledChannels.Clear();
        PcFans.Config.EnabledChannels.AddRange(savedPc.EnabledChannels);
        foreach (var kv in savedPc.ChannelOverrides)
            PcFans.Config.ChannelOverrides[kv.Key] = kv.Value;

        // Defer daemon socket ping, saved fan-curve push, and global lsfg-vk Off check to background
        // so the Linux Avalonia window paints immediately (never stalls on daemon socket startup at login!)
        bool restoreGpuFan = savedGpuFan.Enabled;
        bool restorePcFan = savedPc.Enabled;
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                bool canControlHw = LinuxEnvironment.IsRoot() || LinuxDaemonClient.IsAvailable();
                if (restoreGpuFan && canControlHw)
                    Gpu.SetFanCurveEnabled(true);
                if (restorePcFan && canControlHw)
                    PcFans.SetEnabled(true);
            }
            catch { }
            try { Lsfg?.EnsureDefaultOffOnStartup(); } catch { }
        });

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var win = new MainWindow(this);
            desktop.MainWindow = win;
            desktop.Exit += (_, _) => CleanupHardware();
        }

        AppDomain.CurrentDomain.ProcessExit += (_, _) => CleanupHardware();
        base.OnFrameworkInitializationCompleted();
    }

    private bool _cleanedUp;

    public void CleanupHardware()
    {
        if (_cleanedUp) return;
        _cleanedUp = true;
        try { PcFans?.RestoreAllBiosDefaults(); } catch { }
        try { Gpu?.RestoreGpuBiosFan(); } catch { }
        try { Gpu?.Dispose(); } catch { }
        try { PcFans?.Dispose(); } catch { }
        try { Handheld?.Dispose(); } catch { }
    }
}
