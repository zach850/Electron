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
    public LinuxGameScannerService GameScanner { get; private set; } = null!;
    public LinuxHealthAuditService HealthAudit { get; private set; } = null!;
    public LinuxHardwareSpecsService HardwareSpecs { get; private set; } = null!;
    public LinuxPerGameProfileService PerGameProfiles { get; private set; } = null!;
    public LinuxProfileDiffService ProfileDiff { get; private set; } = null!;
    public LinuxSiliconCalibratorService Calibrator { get; private set; } = null!;
    public LinuxAutoAbTesterService AutoAb { get; private set; } = null!;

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
        GameScanner = new LinuxGameScannerService();
        HealthAudit = new LinuxHealthAuditService(Gpu, Handheld);
        HardwareSpecs = new LinuxHardwareSpecsService();
        ProfileDiff = new LinuxProfileDiffService(Store.ConfigDirectory);
        Calibrator = new LinuxSiliconCalibratorService(Gpu, Store, ProfileDiff);
        PerGameProfiles = new LinuxPerGameProfileService(Gpu, Store, appliedId =>
        {
            Store.Settings.ActiveProfileId = appliedId;
            ProfileDiff.NotifyProfileSwitched(appliedId);
        });
        AutoAb = new LinuxAutoAbTesterService(
            ProfileDiff,
            Store,
            Gpu,
            profId =>
            {
                var r = Gpu.ApplyProfile(profId, Store.Settings.CustomProfiles);
                if (r.Ok)
                {
                    Store.Settings.ActiveProfileId = profId;
                    ProfileDiff.NotifyProfileSwitched(profId);
                }
                return r;
            },
            (gameName, winId, _) =>
            {
                if (!winId.Equals("stock", StringComparison.OrdinalIgnoreCase))
                    Store.Settings.PerGameProfiles[gameName] = winId;
                Store.Save();
            });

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

        if (savedPc.Enabled && LinuxEnvironment.IsRoot())
            PcFans.SetEnabled(true);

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
