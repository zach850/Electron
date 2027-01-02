using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using ElectronLinux.Models;
using ElectronLinux.Services;

namespace ElectronLinux;

internal sealed class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Any(a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase)))
            return RunStressSelfTest();
        if (args.Any(a => a.Equals("--probe", StringComparison.OrdinalIgnoreCase)))
            return RunLiveHardwareProbe();
        if (args.Any(a => a.Equals("--daemon", StringComparison.OrdinalIgnoreCase)))
            return RunDaemonMode(args);
        if (args.Any(a => a.Equals("--install-daemon", StringComparison.OrdinalIgnoreCase)))
        {
            var r = LinuxDaemonClient.InstallAndStartDaemon();
            Console.WriteLine(r.Message);
            return r.Ok ? 0 : 1;
        }

        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--elevated-ready-file", StringComparison.OrdinalIgnoreCase))
                LinuxEnvironment.ElevatedReadyFile = args[i + 1];
        }

        AppDomain.CurrentDomain.UnhandledException += (_, ev) =>
        {
            try
            {
                string msg = $"[{DateTime.UtcNow:O}] Unhandled exception: {ev.ExceptionObject}\n";
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "electron-crash.log"), msg);
                Console.Error.WriteLine(msg);
            }
            catch { }
        };

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            return 0;
        }
        catch (Exception ex)
        {
            try
            {
                string msg = $"[{DateTime.UtcNow:O}] Startup error: {ex}\n";
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "electron-crash.log"), msg);
                Console.Error.WriteLine(ex.Message);
            }
            catch { }
            return 1;
        }
    }

    private static int RunDaemonMode(string[] args)
    {
        string sockPath = LinuxDaemonClient.DefaultSocketPath;
        string? sockGroup = null;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--socket", StringComparison.OrdinalIgnoreCase))
                sockPath = args[i + 1];
            else if (args[i].Equals("--socket-group", StringComparison.OrdinalIgnoreCase))
                sockGroup = args[i + 1];
            else if (args[i].Equals("--user-home", StringComparison.OrdinalIgnoreCase))
                Environment.SetEnvironmentVariable("ELECTRON_USER_HOME", args[i + 1]);
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, ev) => { ev.Cancel = true; cts.Cancel(); };
        using var sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; cts.Cancel(); });

        using var server = new LinuxDaemonServer(sockPath, sockGroup);
        server.RunAsync(cts.Token).GetAwaiter().GetResult();
        return 0;
    }

    /// <summary>
    /// Read-only live hardware diagnostic probe (zero sysfs writes) — verifies every Linux &amp; Handheld service on real hardware.
    /// </summary>
    private static int RunLiveHardwareProbe()
    {
        Console.WriteLine("=== Electron.Linux Live Hardware Probe (Read-Only) ===");
        var cpu = new LinuxCpuSensorService();
        using var hh = new LinuxHandheldService();
        using var gpu = new LinuxGpuService(cpu, handheld: hh);
        using var fans = new LinuxHwmonFanService();
        var specs = new LinuxHardwareSpecsService().GetSpecs();
        var health = new LinuxHealthAuditService(gpu, hh).RunAudit();
        var games = new LinuxGameScannerService().ScanAll();

        var g = gpu.Poll();
        var h = hh.Poll();

        Console.WriteLine($"OS / Kernel : {specs.OsDistro} | {specs.KernelVersion}");
        Console.WriteLine($"CPU / RAM   : {specs.CpuModel} ({specs.PhysicalCores}C/{specs.LogicalThreads}T) | {specs.RamTotalGb:F1} GB");
        Console.WriteLine($"GPU         : {g.GpuName} ({g.GpuVendor}) | {g.CoreClockMhz}/{g.CoreClockMaxMhz} MHz | {g.TempC}°C | {g.PowerDrawW:F1}W / {g.PowerLimitW}W ({gpu.PowerMinW}-{gpu.PowerMaxW}W) | OD={gpu.IsAmdOverdriveEnabled}");
        Console.WriteLine($"Handheld    : IsHandheld={h.IsHandheld} | {h.DeviceName} | Backend={h.Backend} | SPL={h.SplW}W ({h.SplMinW}-{h.SplMaxW}W) SPPT={h.SpptW}W FPPT={h.FpptW}W");
        Console.WriteLine($"Battery     : {h.BatteryPct}% ({h.BatteryStatus}, AC={h.OnAcPower}) | Health={h.BatteryHealthPct:F1}% ({h.EnergyFullWh:F1}/{h.EnergyDesignWh:F1} Wh) | Est={h.EstimatedMinutesRemaining}m | Limit={h.ChargeLimitPct}%");
        Console.WriteLine($"EC Fans     : {h.Fan1Label}={h.Fan1Rpm} RPM, {h.Fan2Label}={h.Fan2Rpm} RPM | 8-pt EC Supported={h.SupportsHardwareFanCurve} Enabled={h.HardwareFanCurveEnabled}");
        Console.WriteLine($"CPU Control : Driver={h.CpuDriver} | Boost={h.CpuBoostEnabled} | EPP={h.CpuEpp} | GPU Clock Range={h.GpuClockMinRangeMhz}-{h.GpuClockMaxRangeMhz} MHz ({h.GpuClockMode})");
        Console.WriteLine($"Health Score: {health.Score}/100 ({health.Items.Count} checks)");
        foreach (var it in health.Items)
            Console.WriteLine($"  [{it.Status.ToUpperInvariant(),-7}] {it.Title}: {it.CurrentValue}");
        Console.WriteLine($"Games Found : {games.Count} games | hwmon fans={fans.GetChannelsSnapshot().Count}");
        var daemonPing = LinuxDaemonClient.Call("ping", timeoutMs: 1200);
        Console.WriteLine($"Daemon IPC  : Available={LinuxDaemonClient.IsAvailable(forceCheck: true)} ({(daemonPing.Ok ? daemonPing.Message : "not running")})");
        return 0;
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new X11PlatformOptions { WmClass = "Electron" })
            .LogToTrace();

    /// <summary>
    /// End-to-end automated stress test for EVERY Linux subsystem:
    /// multi-GPU DRM scoring (iGPU vs discrete AMD), GPU fan curve math, /sys/class/hwmon fan discovery +
    /// dead-header filtering + Shared/Own/Fixed PWM writes + 4s Identify + BIOS restore,
    /// MangoHud.conf backup/write/restore, Steam/Proton game + anti-cheat + UE5 .ini preset/restore,
    /// Linux Health Audit, and Settings JSON round-trip!
    /// </summary>
    private static int RunStressSelfTest()
    {
        string tmp = Path.Combine(Path.GetTempPath(), "electron-linux-selftest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);
        int passed = 0;
        int failed = 0;

        void Assert(bool cond, string label)
        {
            if (cond)
            {
                passed++;
                Console.WriteLine($"  [PASS] {label}");
            }
            else
            {
                failed++;
                Console.Error.WriteLine($"  [FAIL] {label}");
            }
        }

        try
        {
            Console.WriteLine("=== Electron.Linux Automated Stress Test ===");

            // 1. Multi-GPU DRM sysfs test: card0 = Intel iGPU (512MB), card1 = Discrete AMD RX 7900 XT (20GB, 315W)
            string drmRoot = Path.Combine(tmp, "drm");
            string igpuDev = Path.Combine(drmRoot, "card0", "device");
            string amdDev = Path.Combine(drmRoot, "card1", "device");
            string amdHw = Path.Combine(amdDev, "hwmon", "hwmon1");
            Directory.CreateDirectory(igpuDev);
            Directory.CreateDirectory(amdHw);
            File.WriteAllText(Path.Combine(igpuDev, "vendor"), "0x8086\n");
            File.WriteAllText(Path.Combine(igpuDev, "mem_info_vram_total"), (512L * 1024 * 1024).ToString());
            File.WriteAllText(Path.Combine(amdDev, "vendor"), "0x1002\n");
            File.WriteAllText(Path.Combine(amdDev, "device"), "0x744c\n");
            File.WriteAllText(Path.Combine(amdDev, "revision"), "0xcc\n");
            File.WriteAllText(Path.Combine(amdDev, "current_link_speed"), "16.0 GT/s PCIe\n");
            File.WriteAllText(Path.Combine(amdDev, "current_link_width"), "16\n");
            File.WriteAllText(Path.Combine(amdDev, "gpu_busy_percent"), "87\n");
            File.WriteAllText(Path.Combine(amdDev, "mem_info_vram_used"), (8192L * 1024 * 1024).ToString());
            File.WriteAllText(Path.Combine(amdDev, "mem_info_vram_total"), (20480L * 1024 * 1024).ToString());
            File.WriteAllText(Path.Combine(amdDev, "pp_dpm_sclk"), "0: 500Mhz\n1: 2450Mhz *\n");
            File.WriteAllText(Path.Combine(amdDev, "pp_dpm_mclk"), "0: 96Mhz\n1: 1249Mhz *\n");
            File.WriteAllText(Path.Combine(amdDev, "pp_od_clk_voltage"), "OD_SCLK:\n0: 500Mhz\n1: 2600Mhz\n");
            File.WriteAllText(Path.Combine(amdHw, "temp1_input"), "64000\n");
            File.WriteAllText(Path.Combine(amdHw, "temp2_input"), "78000\n");
            File.WriteAllText(Path.Combine(amdHw, "power1_average"), "248500000\n");
            File.WriteAllText(Path.Combine(amdHw, "power1_cap"), "300000000\n");
            File.WriteAllText(Path.Combine(amdHw, "power1_cap_default"), "300000000\n");
            File.WriteAllText(Path.Combine(amdHw, "power1_cap_min"), "200000000\n");
            File.WriteAllText(Path.Combine(amdHw, "power1_cap_max"), "345000000\n");
            File.WriteAllText(Path.Combine(amdHw, "pwm1"), "153\n");
            File.WriteAllText(Path.Combine(amdHw, "pwm1_enable"), "2\n");
            File.WriteAllText(Path.Combine(amdHw, "in0_input"), "1025\n");

            var cpu = new LinuxCpuSensorService();
            using var gpu = new LinuxGpuService(cpu, drmRootOverride: drmRoot, amdgpuIdsPathOverride: Path.Combine(tmp, "missing-amdgpu.ids"));
            var snap = gpu.Poll();
            Assert(gpu.Vendor == "AMD" && gpu.GpuName == "AMD Radeon RX 7900 XT",
                $"Multi-GPU DRM prefers discrete AMD over Intel iGPU & resolves PCI ID (Vendor={gpu.Vendor}, Name={gpu.GpuName})");
            Assert(snap.GpuLoadPercent == 87 && snap.TempC == 64 && Math.Abs(snap.HotspotTempC - 78.0) < 0.1,
                $"DRM telemetry accurate (Load={snap.GpuLoadPercent}% Temp={snap.TempC}C HS={snap.HotspotTempC}C)");
            Assert(snap.CoreClockMhz == 2450 && snap.CoreClockMaxMhz == 2600 && snap.MemClockMhz == 1249 &&
                   snap.VramUsedMb == 8192 && snap.VramTotalMb == 20480 && snap.PcieLink == "PCIe Gen 4 x16",
                $"DRM clocks, VRAM & PCIe link accurate (Core={snap.CoreClockMhz}/{snap.CoreClockMaxMhz} MHz, Mem={snap.MemClockMhz} MHz, {snap.PcieLink})");
            Assert(Math.Abs(snap.PowerDrawW - 248.5) < 0.2 && gpu.PowerDefaultW == 300 && gpu.PowerMaxW == 345,
                $"DRM power limits accurate ({snap.PowerDrawW}W / Def {gpu.PowerDefaultW}W / Max {gpu.PowerMaxW}W)");
            Assert(gpu.IsAmdOverdriveEnabled && snap.FanPercent == 60 && Math.Abs(snap.VoltageMv - 1025) < 0.1,
                $"DRM overdrive, fan % ({snap.FanPercent}%) & voltage ({snap.VoltageMv}mV) parsed");

            // 1b. RDNA 4 (Navi 48 0x7550) RX 9070 / RX 9070 XT naming, amdgpu.ids parsing, DPM max clock & hwmon freq2 fallback
            string drm9070 = Path.Combine(tmp, "drm-9070");
            string rx9070Dev = Path.Combine(drm9070, "card1", "device");
            string rx9070Hw = Path.Combine(rx9070Dev, "hwmon", "hwmon0");
            Directory.CreateDirectory(rx9070Hw);
            File.WriteAllText(Path.Combine(rx9070Dev, "vendor"), "0x1002\n");
            File.WriteAllText(Path.Combine(rx9070Dev, "device"), "0x7550\n");
            File.WriteAllText(Path.Combine(rx9070Dev, "revision"), "0xc3\n");
            File.WriteAllText(Path.Combine(rx9070Dev, "current_link_speed"), "32.0 GT/s PCIe\n");
            File.WriteAllText(Path.Combine(rx9070Dev, "current_link_width"), "16\n");
            File.WriteAllText(Path.Combine(rx9070Dev, "mem_info_vram_total"), (16384L * 1024 * 1024).ToString());
            File.WriteAllText(Path.Combine(rx9070Dev, "pp_dpm_sclk"), "0: 43Mhz *\n1: 2520Mhz\n");
            File.WriteAllText(Path.Combine(rx9070Hw, "freq2_input"), "1250000000\n");
            File.WriteAllText(Path.Combine(rx9070Hw, "power1_cap_default"), "230000000\n");

            using var gpu9070 = new LinuxGpuService(cpu, drmRootOverride: drm9070, amdgpuIdsPathOverride: Path.Combine(tmp, "missing-amdgpu.ids"));
            var snap9070 = gpu9070.Poll();
            Assert(snap9070.GpuName == "AMD Radeon RX 9070" && !LinuxGpuService.IsGenericPciDeviceName(snap9070.GpuName),
                $"Navi 48 0x7550 rev C3 resolves to 'AMD Radeon RX 9070' instead of 'AMD Device 7550' (got '{snap9070.GpuName}')");
            Assert(snap9070.CoreClockMhz == 43 && snap9070.CoreClockMaxMhz == 2520 && snap9070.MemClockMhz == 1250 && snap9070.PcieLink == "PCIe Gen 5 x16",
                $"RX 9070 without OverDrive reads real DPM max clock ({snap9070.CoreClockMaxMhz} MHz), hwmon MCLK ({snap9070.MemClockMhz} MHz) & {snap9070.PcieLink}");

            string fakeAmdIds = Path.Combine(tmp, "amdgpu.ids");
            File.WriteAllText(fakeAmdIds, "# comment\n2.0.0\n7550,\tC0,\tAMD Radeon RX 9070 XT\n7550,\tC5,\tAMD Radeon RX 9070 GRE\n");
            Assert(LinuxGpuService.LookupAmdGpuIds(0x7550, 0xC0, fakeAmdIds) == "AMD Radeon RX 9070 XT" &&
                   LinuxGpuService.LookupAmdGpuIds(0x7550, 0xC5, fakeAmdIds) == "AMD Radeon RX 9070 GRE" &&
                   LinuxGpuService.LookupBuiltInPciGpuName("AMD", 0x7550, 0xC0).Exact == "AMD Radeon RX 9070 XT" &&
                   LinuxGpuService.LookupBuiltInPciGpuName("AMD", 0x7550, 0xC9).Family == "AMD Radeon RX 9070 Series" &&
                   LinuxGpuService.LookupBuiltInPciGpuName("Intel", 0xE20B, 0x00).Exact == "Intel Arc B580" &&
                   LinuxGpuService.IsGenericPciDeviceName(LinuxGpuService.CleanLspciGpuName("Advanced Micro Devices, Inc. [AMD/ATI] Device 7550 (rev c3)", "AMD")),
                "amdgpu.ids parser, RDNA 4 / Intel Arc PCI ID table & generic 'Device XXXX' rejection verified");

            // Stress GPU fan curve interpolation monotonically across 20C..100C
            bool monotonic = true;
            int prev = 0;
            for (int tc = 20; tc <= 100; tc++)
            {
                int p = gpu.EvaluateFanCurve(tc);
                if (p < prev || p < 0 || p > 100) monotonic = false;
                prev = p;
            }
            Assert(monotonic && gpu.EvaluateFanCurve(45) == 35 && gpu.EvaluateFanCurve(65) == 60 && gpu.EvaluateFanCurve(78) == 85,
                "GPU fan curve monotonic interpolation 20C..100C verified");

            // 2. /sys/class/hwmon Motherboard + NZXT Kraken AIO + dead header filtering + PWM write/restore stress test
            string hwRoot = Path.Combine(tmp, "hwmon");
            string mb = Path.Combine(hwRoot, "hwmon0");
            string aio = Path.Combine(hwRoot, "hwmon1");
            string gpuHw = Path.Combine(hwRoot, "hwmon2");
            Directory.CreateDirectory(mb);
            Directory.CreateDirectory(aio);
            Directory.CreateDirectory(gpuHw);

            File.WriteAllText(Path.Combine(mb, "name"), "nct6798\n");
            // Fan 1: active case fan
            File.WriteAllText(Path.Combine(mb, "pwm1"), "102\n");
            File.WriteAllText(Path.Combine(mb, "pwm1_enable"), "2\n");
            File.WriteAllText(Path.Combine(mb, "fan1_input"), "920\n");
            // Fan 2: active case fan
            File.WriteAllText(Path.Combine(mb, "pwm2"), "128\n");
            File.WriteAllText(Path.Combine(mb, "pwm2_enable"), "2\n");
            File.WriteAllText(Path.Combine(mb, "fan2_input"), "1140\n");
            // Fan 3: empty/unconnected header (0 RPM & 0 PWM -> must be filtered out!)
            File.WriteAllText(Path.Combine(mb, "pwm3"), "0\n");
            File.WriteAllText(Path.Combine(mb, "pwm3_enable"), "2\n");
            File.WriteAllText(Path.Combine(mb, "fan3_input"), "0\n");

            // AIO Kraken pump
            File.WriteAllText(Path.Combine(aio, "name"), "nzxt-kraken3\n");
            File.WriteAllText(Path.Combine(aio, "pwm1"), "191\n");
            File.WriteAllText(Path.Combine(aio, "pwm1_enable"), "2\n");
            File.WriteAllText(Path.Combine(aio, "fan1_input"), "2150\n");

            // GPU hwmon must be excluded from PC fans!
            File.WriteAllText(Path.Combine(gpuHw, "name"), "amdgpu\n");
            File.WriteAllText(Path.Combine(gpuHw, "pwm1"), "150\n");
            File.WriteAllText(Path.Combine(gpuHw, "pwm1_enable"), "2\n");

            using var pcFans = new LinuxHwmonFanService(hwmonRootOverride: hwRoot);
            var chs = pcFans.GetChannelsSnapshot();
            Assert(chs.Count == 3, $"hwmon filtered GPU + dead 0-RPM header cleanly (found {chs.Count} active headers: {string.Join(", ", chs.Select(c => c.Name))})");
            Assert(chs.Any(c => c.PossiblePump && c.Id.StartsWith("nzxt-kraken3")), "NZXT Kraken AIO pump auto-flagged with PUMP protection");

            var enRes = pcFans.SetEnabled(true);
            Assert(enRes.Ok, $"PC fan custom curve enabled ({enRes.Message})");
            // Default auto-enable must skip PUMP headers for safety!
            Assert(!pcFans.Config.EnabledChannels.Any(id => id.StartsWith("nzxt-kraken3")), "Pump header protected from auto-takeover by default");

            // Stress 100 rapid thermal ticks (40C..85C) + verify PWM writes & custom fixed pump override
            var pumpCh = chs.First(c => c.PossiblePump);
            pcFans.SetChannelCustomName(chs[0].Id, "Front Intake");
            var ov = pcFans.GetOrCreateOverride(pumpCh.Id);
            ov.Mode = "fixed";
            ov.FixedPct = 80;
            pcFans.ToggleChannel(pumpCh.Id, true);

            for (int iter = 0; iter < 100; iter++)
                pcFans.Tick(40 + (iter % 46), 45 + (iter % 40), true, forceApply: iter == 99);

            int writtenPwm1 = int.Parse(File.ReadAllText(Path.Combine(mb, "pwm1")).Trim());
            int writtenPump = int.Parse(File.ReadAllText(Path.Combine(aio, "pwm1")).Trim());
            Assert(writtenPwm1 > 0 && File.ReadAllText(Path.Combine(mb, "pwm1_enable")).Trim() == "1",
                $"hwmon case fan PWM written cleanly (pwm1={writtenPwm1}, enable=1)");
            Assert(Math.Abs(writtenPump - 204) <= 2, $"AIO Pump Fixed 80% written accurately (pwm={writtenPump}/255)");

            // Quick Identify spin-up test (150ms) -> restores normal control
            var idRes = pcFans.IdentifyChannelAsync(chs[0].Id, 150).GetAwaiter().GetResult();
            Assert(idRes.Ok, $"4s Identify spin-up test completed ({idRes.Message})");

            // Restore BIOS Auto -> pwm*_enable must return to "2"
            pcFans.SetEnabled(false);
            Assert(File.ReadAllText(Path.Combine(mb, "pwm1_enable")).Trim() == "2" &&
                   File.ReadAllText(Path.Combine(aio, "pwm1_enable")).Trim() == "2",
                "BIOS Auto restore cleanly reset all pwm*_enable files back to 2");

            // 3. MangoHud config write + backup + restore test
            string mhPath = Path.Combine(tmp, "MangoHud.conf");
            File.WriteAllText(mhPath, "# user original config\nfps\n");
            var mh = new LinuxMangoHudService(mhPath);
            var mhApply = mh.ApplyConfig(new MangoHudSettings { Position = "top-left", ExpandedCard = false, ShowBattery = true, ShowFans = true, OpacityPct = 80, ToggleKey = "F9" });
            string mhText = File.ReadAllText(mhPath);
            Assert(mhApply.Ok && mh.HasBackup && mhText.Contains("position=top-left") && mhText.Contains("horizontal") && mhText.Contains("fps_metrics=avg,0.01,0.001") && mhText.Contains("toggle_hud=F9") && mhText.Contains("battery_watt") && mhText.Contains("battery_time") && mhText.Contains("fan"),
                "MangoHud 1-line bar config (with 1%/0.1% Lows + handheld battery & fan telemetry) written with automatic backup");
            var mhExp = mh.ApplyConfig(new MangoHudSettings { Position = "top-right", ExpandedCard = true, ShowFrameGraph = true, OpacityPct = 90, ToggleKey = "F9" });
            string mhExpText = File.ReadAllText(mhPath);
            Assert(mhExp.Ok && mhExpText.Contains("present_mode") && mhExpText.Contains("frame_timing=1"),
                "MangoHud expanded card includes present_mode & frame_timing graph");
            var mhRest = mh.RestoreBackup();
            Assert(mhRest.Ok && File.ReadAllText(mhPath).Contains("# user original config"),
                "MangoHud 1-click backup restore verified");

            // 4. Steam + Anti-Cheat + Upscaler scan test
            string fakeHome = Path.Combine(tmp, "home");
            string steamApps = Path.Combine(fakeHome, ".local", "share", "Steam", "steamapps");
            string game1 = Path.Combine(steamApps, "common", "Cyberpunk 2077");
            string game2 = Path.Combine(steamApps, "common", "Apex Legends");
            Directory.CreateDirectory(game1);
            Directory.CreateDirectory(game2);

            File.WriteAllText(Path.Combine(steamApps, "appmanifest_1091500.acf"), "\"AppState\" { \"appid\" \"1091500\" \"name\" \"Cyberpunk 2077\" \"installdir\" \"Cyberpunk 2077\" }");
            File.WriteAllText(Path.Combine(steamApps, "appmanifest_1172470.acf"), "\"AppState\" { \"appid\" \"1172470\" \"name\" \"Apex Legends\" \"installdir\" \"Apex Legends\" }");
            File.WriteAllText(Path.Combine(game1, "nvngx_dlss.dll"), "stub");
            File.WriteAllText(Path.Combine(game2, "EasyAntiCheat_EOS.exe"), "stub");

            // Symlink .steam/steam -> .local/share/Steam + libraryfolders.vdf to verify zero duplicates on Bazzite/SteamOS!
            string dotSteam = Path.Combine(fakeHome, ".steam");
            Directory.CreateDirectory(dotSteam);
            string steamRootTarget = Path.Combine(fakeHome, ".local", "share", "Steam");
            string steamSymlink = Path.Combine(dotSteam, "steam");
            try { Directory.CreateSymbolicLink(steamSymlink, steamRootTarget); } catch { }
            File.WriteAllText(Path.Combine(steamApps, "libraryfolders.vdf"), $"\"libraryfolders\" {{ \"0\" {{ \"path\" \"{steamSymlink}\" }} }}");

            var scanner = new LinuxGameScannerService();
            var games = scanner.ScanAll(fakeHome);
            Assert(games.Count == 2, $"Steam scanner deduplicated symlinked libraries cleanly (found {games.Count} unique games)");
            var cp = games.FirstOrDefault(g => g.Name == "Cyberpunk 2077");
            var apex = games.FirstOrDefault(g => g.Name == "Apex Legends");
            Assert(cp != null && cp.ModSafe && cp.Upscalers.Contains("DLSS"), "Mod-safe game + DLSS detected");
            Assert(apex != null && !apex.ModSafe, "Anti-cheat game flagged Read-Only");

            // 5. Linux Health Audit test (4 pillars + plain-text report)
            var health = new LinuxHealthAuditService(gpu).RunAudit();
            string healthTxt = LinuxHealthAuditService.FormatPlainTextReport(health);
            Assert(health.Score >= 0 && health.Score <= 100 && health.Items.Count >= 6 && health.Pillars.Count == 4 && healthTxt.Contains("Overall Score:"),
                $"Linux Health Audit ran cleanly (Score={health.Score}, Pillars={health.Pillars.Count}, Items={health.Items.Count})");

            // 6. Native Linux Hardware Inspector (/proc + DMI) test
            string fakeProc = Path.Combine(tmp, "proc");
            string fakeDmi = Path.Combine(tmp, "dmi");
            Directory.CreateDirectory(Path.Combine(fakeProc, "sys", "kernel"));
            Directory.CreateDirectory(fakeDmi);
            File.WriteAllText(Path.Combine(fakeProc, "cpuinfo"), "processor\t: 0\nmodel name\t: AMD Ryzen 7 9800X3D\ncpu cores\t: 8\ncache size\t: 98304 KB\nprocessor\t: 1\n");
            File.WriteAllText(Path.Combine(fakeProc, "meminfo"), "MemTotal:       33554432 kB\n");
            File.WriteAllText(Path.Combine(fakeProc, "sys", "kernel", "osrelease"), "6.12.8-arch1-1\n");
            File.WriteAllText(Path.Combine(fakeDmi, "board_vendor"), "ASUS\n");
            File.WriteAllText(Path.Combine(fakeDmi, "board_name"), "ROG STRIX X870E\n");
            File.WriteAllText(Path.Combine(fakeDmi, "bios_version"), "1401\n");
            File.WriteAllText(Path.Combine(fakeDmi, "bios_date"), "11/10/2026\n");
            string fakeOs = Path.Combine(tmp, "os-release");
            File.WriteAllText(fakeOs, "PRETTY_NAME=\"Arch Linux\"\n");

            var hwSvc = new LinuxHardwareSpecsService(fakeDmi, fakeProc, fakeOs);
            var hwSpecs = hwSvc.GetSpecs();
            Assert(hwSpecs.CpuModel.Contains("9800X3D") && hwSpecs.BoardModel == "ROG STRIX X870E" && Math.Abs(hwSpecs.RamTotalGb - 32.0) < 0.2,
                $"Linux Hardware Inspector parsed CPU/Board/RAM ({hwSpecs.CpuModel}, {hwSpecs.BoardModel}, {hwSpecs.RamTotalGb:F0} GB)");
            Assert(hwSpecs.OsDistro == "Arch Linux" && hwSpecs.KernelVersion == "6.12.8-arch1-1",
                $"Linux Hardware Inspector parsed OS/Kernel ({hwSpecs.OsDistro}, {hwSpecs.KernelVersion})");

            // 7. Per-Game GPU Profile matching (defaults to Stock + Proton cmdline match)
            var store = new LinuxSettingsStore(Path.Combine(tmp, "cfg"));
            var pg = new LinuxPerGameProfileService(gpu, store);
            pg.UpdateGames(games);
            Assert(pg.GetAssignedProfileId(cp!) == "stock", "Linux per-game profiles default cleanly to Stock");
            pg.SetAssignedProfileId(cp!, "quiet-uv");
            var matched = pg.MatchCmdlineToCustomizedGame("Z:\\home\\user\\.local\\share\\Steam\\steamapps\\common\\Cyberpunk 2077\\bin\\x64\\Cyberpunk2077.exe");
            Assert(matched != null && matched.Name == "Cyberpunk 2077", "Linux per-game watcher matches Proton/Wine game cmdline accurately");
            var crashIgnored = pg.MatchCmdlineToCustomizedGame("/home/user/.local/share/Steam/steamapps/common/Cyberpunk 2077/Engine/Binaries/Win64/CrashReportClient.exe");
            var wineServerIgnored = pg.MatchCmdlineToCustomizedGame("/usr/bin/wineserver Cyberpunk 2077");
            Assert(crashIgnored == null && wineServerIgnored == null,
                "Linux per-game watcher ignores CrashReportClient & wineserver helpers after game exit");
            Assert(LinuxPerGameProfileService.IsZombieStat("12345 (SHProto-Win64) Z 1 12345 12345 0 -1") &&
                   LinuxPerGameProfileService.IsZombieStat("12345 (game (2)) X 1 12345") &&
                   !LinuxPerGameProfileService.IsZombieStat("12345 (SHProto-Win64) S 1 12345 12345 0 -1"),
                "Linux zombie/dead /proc/[pid]/stat detector catches Z/X states and allows active S/R processes");
            pg.SetAssignedProfileId(cp!, "custom-deleted-id");
            Assert(pg.GetAssignedProfileId(cp!) == "stock", "Orphaned deleted custom profile safely falls back to Stock");
            pg.SetAssignedProfileId(cp!, "stock"); // clean up store

            // 8. ROG Xbox Ally X Handheld Engine (asus-armoury, 8-pt EC fans, BAT0/AC0, amd-pstate-epp, amdgpu OD_RANGE, A/B diff)
            string fakeSys = Path.Combine(tmp, "sys");
            string dmiDir = Path.Combine(fakeSys, "devices", "virtual", "dmi", "id");
            string armouryDir = Path.Combine(fakeSys, "class", "firmware-attributes", "asus-armoury", "attributes");
            string ppDir = Path.Combine(fakeSys, "class", "platform-profile", "platform-profile-1");
            string hhHw10 = Path.Combine(fakeSys, "class", "hwmon", "hwmon10");
            string hhHw11 = Path.Combine(fakeSys, "class", "hwmon", "hwmon11");
            string batDir = Path.Combine(fakeSys, "class", "power_supply", "BAT0");
            string acDir = Path.Combine(fakeSys, "class", "power_supply", "AC0");
            string cpuFreqRoot = Path.Combine(fakeSys, "devices", "system", "cpu", "cpufreq");
            string cpu0Freq = Path.Combine(fakeSys, "devices", "system", "cpu", "cpu0", "cpufreq");
            string hhDrmDev = Path.Combine(fakeSys, "class", "drm", "card1", "device");
            string hhDrmHw = Path.Combine(hhDrmDev, "hwmon", "hwmon8");

            foreach (string d in new[] { dmiDir, Path.Combine(armouryDir, "ppt_pl1_spl"), Path.Combine(armouryDir, "ppt_pl2_sppt"),
                Path.Combine(armouryDir, "ppt_pl3_fppt"), Path.Combine(armouryDir, "boot_sound"), Path.Combine(armouryDir, "mcu_powersave"),
                ppDir, hhHw10, hhHw11, batDir, acDir, cpuFreqRoot, cpu0Freq, hhDrmHw })
                Directory.CreateDirectory(d);

            File.WriteAllText(Path.Combine(dmiDir, "product_name"), "ROG Xbox Ally X RC73XA_RC73XA\n");
            File.WriteAllText(Path.Combine(armouryDir, "ppt_pl1_spl", "min_value"), "7\n");
            File.WriteAllText(Path.Combine(armouryDir, "ppt_pl1_spl", "max_value"), "35\n");
            File.WriteAllText(Path.Combine(armouryDir, "ppt_pl1_spl", "current_value"), "25\n");
            File.WriteAllText(Path.Combine(armouryDir, "ppt_pl2_sppt", "min_value"), "14\n");
            File.WriteAllText(Path.Combine(armouryDir, "ppt_pl2_sppt", "max_value"), "45\n");
            File.WriteAllText(Path.Combine(armouryDir, "ppt_pl2_sppt", "current_value"), "35\n");
            File.WriteAllText(Path.Combine(armouryDir, "ppt_pl3_fppt", "min_value"), "19\n");
            File.WriteAllText(Path.Combine(armouryDir, "ppt_pl3_fppt", "max_value"), "55\n");
            File.WriteAllText(Path.Combine(armouryDir, "ppt_pl3_fppt", "current_value"), "45\n");
            File.WriteAllText(Path.Combine(armouryDir, "boot_sound", "current_value"), "1\n");
            File.WriteAllText(Path.Combine(armouryDir, "mcu_powersave", "current_value"), "1\n");

            File.WriteAllText(Path.Combine(ppDir, "name"), "asus-wmi\n");
            File.WriteAllText(Path.Combine(ppDir, "profile"), "balanced\n");
            File.WriteAllText(Path.Combine(ppDir, "choices"), "quiet balanced performance\n");

            File.WriteAllText(Path.Combine(hhHw10, "name"), "asus\n");
            File.WriteAllText(Path.Combine(hhHw10, "fan1_input"), "3200\n");
            File.WriteAllText(Path.Combine(hhHw10, "fan2_input"), "3150\n");
            File.WriteAllText(Path.Combine(hhHw10, "fan1_label"), "cpu_fan\n");
            File.WriteAllText(Path.Combine(hhHw10, "fan2_label"), "gpu_fan\n");

            File.WriteAllText(Path.Combine(hhHw11, "name"), "asus_custom_fan_curve\n");
            File.WriteAllText(Path.Combine(hhHw11, "pwm1_enable"), "2\n");
            File.WriteAllText(Path.Combine(hhHw11, "pwm2_enable"), "2\n");
            for (int pt = 1; pt <= 8; pt++)
            {
                File.WriteAllText(Path.Combine(hhHw11, $"pwm1_auto_point{pt}_temp"), $"{40 + pt * 5}\n");
                File.WriteAllText(Path.Combine(hhHw11, $"pwm1_auto_point{pt}_pwm"), $"{pt * 25}\n");
                File.WriteAllText(Path.Combine(hhHw11, $"pwm2_auto_point{pt}_temp"), $"{40 + pt * 5}\n");
                File.WriteAllText(Path.Combine(hhHw11, $"pwm2_auto_point{pt}_pwm"), $"{pt * 25}\n");
            }

            File.WriteAllText(Path.Combine(batDir, "capacity"), "80\n");
            File.WriteAllText(Path.Combine(batDir, "status"), "Discharging\n");
            File.WriteAllText(Path.Combine(batDir, "power_now"), "20000000\n"); // 20W
            File.WriteAllText(Path.Combine(batDir, "energy_now"), "60000000\n"); // 60 Wh -> 180 min
            File.WriteAllText(Path.Combine(batDir, "energy_full"), "76000000\n"); // 76 Wh
            File.WriteAllText(Path.Combine(batDir, "energy_full_design"), "80000000\n"); // 80 Wh -> 95% health
            File.WriteAllText(Path.Combine(batDir, "charge_control_end_threshold"), "100\n");
            File.WriteAllText(Path.Combine(acDir, "online"), "0\n");

            File.WriteAllText(Path.Combine(cpuFreqRoot, "boost"), "1\n");
            File.WriteAllText(Path.Combine(cpu0Freq, "scaling_driver"), "amd-pstate-epp\n");
            File.WriteAllText(Path.Combine(cpu0Freq, "energy_performance_preference"), "balance_performance\n");
            File.WriteAllText(Path.Combine(cpu0Freq, "energy_performance_available_preferences"), "default performance balance_performance balance_power power\n");

            File.WriteAllText(Path.Combine(hhDrmDev, "vendor"), "0x1002\n");
            File.WriteAllText(Path.Combine(hhDrmDev, "power_dpm_force_performance_level"), "auto\n");
            File.WriteAllText(Path.Combine(hhDrmDev, "pp_od_clk_voltage"), "OD_SCLK:\n0: 600Mhz\n1: 2900Mhz\nOD_RANGE:\nSCLK: 600Mhz 2900Mhz\n");
            File.WriteAllText(Path.Combine(hhDrmHw, "power1_average"), "14500000\n");
            File.WriteAllText(Path.Combine(hhDrmHw, "temp1_input"), "58000\n");

            string hhCfgDir = Path.Combine(tmp, "hh-cfg");
            using var hh = new LinuxHandheldService(sysRootOverride: fakeSys, configDirOverride: hhCfgDir);
            var hhSnap = hh.Poll();
            Assert(hh.IsHandheld && hh.Backend == "ASUS Armoury" && hh.SplMinW == 7 && hh.SplMaxW == 35 && hh.GpuClockMaxRangeMhz == 2900,
                $"Ally X detected cleanly ({hh.DeviceName}, {hh.Backend}, {hh.SplMinW}–{hh.SplMaxW}W, GPU {hh.GpuClockMinRangeMhz}–{hh.GpuClockMaxRangeMhz} MHz)");
            Assert(hhSnap.BatteryPct == 80 && Math.Abs(hhSnap.BatteryHealthPct - 95.0) < 0.2 && hhSnap.EstimatedMinutesRemaining == 180,
                $"Battery analytics accurate ({hhSnap.BatteryPct}%, Health {hhSnap.BatteryHealthPct}%, Est {hhSnap.EstimatedMinutesRemaining} min)");
            Assert(hhSnap.Fan1Rpm == 3200 && hhSnap.Fan2Rpm == 3150 && hhSnap.SupportsHardwareFanCurve,
                $"ASUS dual EC fans discovered ({hhSnap.Fan1Label} {hhSnap.Fan1Rpm} RPM, {hhSnap.Fan2Label} {hhSnap.Fan2Rpm} RPM)");

            // Apply Silent preset -> verifies thermal profile + SPL/SPPT/FPPT + CPU boost=0 + EPP=power + 8-pt EC fan curve
            var silentRes = hh.ApplyPreset("silent", onAcOverride: false);
            Assert(silentRes.Ok &&
                   File.ReadAllText(Path.Combine(armouryDir, "ppt_pl1_spl", "current_value")).Trim() == "10" &&
                   File.ReadAllText(Path.Combine(cpuFreqRoot, "boost")).Trim() == "0" &&
                   File.ReadAllText(Path.Combine(cpu0Freq, "energy_performance_preference")).Trim() == "power" &&
                   File.ReadAllText(Path.Combine(hhHw11, "pwm1_enable")).Trim() == "1",
                "Silent preset applied SPL=10W, CPU Boost=OFF, EPP=power & 8-point EC fan curve");

            // Verify thermal safety floor on unsafe user fan curve (0% at 92°C must be clamped >= 70%!)
            var unsafeCurve = Enumerable.Range(0, 8).Select(i => new HandheldFanPoint { TempC = 40 + i * 8, Pct = 5 }).ToList();
            var safeCurve = LinuxHandheldService.Sanitize8PointCurve(unsafeCurve);
            Assert(safeCurve.Count == 8 && safeCurve.Last().Pct >= 70 && safeCurve.Zip(safeCurve.Skip(1)).All(p => p.Second.TempC >= p.First.TempC && p.Second.Pct >= p.First.Pct),
                "8-point EC fan curve safety validator enforced monotonic temps & >=70% thermal floor at >=90°C");

            // Restore EC fans to Auto -> pwm1_enable & pwm2_enable return to "2"
            var autoFanRes = hh.RestoreHardwareFanAuto();
            Assert(autoFanRes.Ok &&
                   File.ReadAllText(Path.Combine(hhHw11, "pwm1_enable")).Trim() == "2" &&
                   File.ReadAllText(Path.Combine(hhHw11, "pwm2_enable")).Trim() == "2",
                "Hardware 8-point EC fan curve cleanly restored to ASUS Factory Auto (enable=2)");

            // GPU Clock Pin & Dynamic Auto reset
            var pinRes = hh.SetGpuClockRange(1800, 1800);
            Assert(pinRes.Ok && File.ReadAllText(Path.Combine(hhDrmDev, "power_dpm_force_performance_level")).Trim() == "manual",
                "AMD APU GPU clock pin wrote manual mode & pp_od_clk_voltage cleanly");
            var autoClkRes = hh.SetGpuClockRange(0, 0);
            Assert(autoClkRes.Ok && File.ReadAllText(Path.Combine(hhDrmDev, "power_dpm_force_performance_level")).Trim() == "auto",
                "AMD APU GPU clock restored to Dynamic Auto");

            // Battery Care 80% & AC/Battery Auto-Switch test
            var careRes = hh.SetChargeLimit(80);
            Assert(careRes.Ok && File.ReadAllText(Path.Combine(batDir, "charge_control_end_threshold")).Trim() == "80",
                "Battery Care 80% threshold written & saved to shared handheld.json");
            hh.Settings.AcProfile.SplW = 30;
            hh.Settings.AcAutoSwitch = true;
            File.WriteAllText(Path.Combine(acDir, "online"), "1\n");
            hh.Poll(); // triggers AC plug-in transition -> applies 30W AcProfile!
            Assert(File.ReadAllText(Path.Combine(armouryDir, "ppt_pl1_spl", "current_value")).Trim() == "30",
                "AC/Battery Auto-Switch automatically boosted SPL to 30W on USB-C plug-in");

            // LinuxGpuService APU sync test (reads 7–35W & 2900 MHz from handheld instead of 220W/2400 MHz)
            using var apuGpu = new LinuxGpuService(cpu, drmRootOverride: Path.Combine(fakeSys, "class", "drm"), handheld: hh);
            Assert(apuGpu.PowerMinW == 7 && apuGpu.PowerMaxW == 35 && apuGpu.MaxClockMhz == 2900,
                $"LinuxGpuService synced handheld APU bounds ({apuGpu.PowerMinW}–{apuGpu.PowerMaxW}W, {apuGpu.MaxClockMhz} MHz)");

            // A/B Efficiency Diff test
            hh.StartEfficiencyRecording("A", "10W Silent", 10);
            hh.RecordEfficiencyTick(new HandheldTelemetrySnapshot { OnAcPower = false, BatteryDrawW = 14.0, ApuPowerW = 10.0, EnergyFullWh = 80.0 }, 56, 54);
            hh.StartEfficiencyRecording("B", "25W Perf", 25);
            hh.RecordEfficiencyTick(new HandheldTelemetrySnapshot { OnAcPower = false, BatteryDrawW = 32.0, ApuPowerW = 25.0, EnergyFullWh = 80.0 }, 74, 71);
            hh.StopEfficiencyRecording();
            string diff = hh.GetEfficiencyDiffSummary();
            Assert(diff.Contains("+18.0W") && diff.Contains("-193 min"), $"A/B Efficiency Diff computed real wattage & battery delta ({diff})");

            // Shared handheld.json round-trip test
            Assert(File.Exists(hh.ConfigPath) && File.ReadAllText(hh.ConfigPath).Contains("\"chargeLimitPct\": 80"),
                "Shared ~/.config/electron/handheld.json persisted cleanly for Electron.Decky sync");

            // 9. Adversarial & Edge-Case Stress Tests (corrupted JSON, null fields, empty /sys, 200-op fuzz)
            string corruptCfgDir = Path.Combine(tmp, "corrupt-cfg");
            Directory.CreateDirectory(corruptCfgDir);
            File.WriteAllText(Path.Combine(corruptCfgDir, "handheld.json"), "{ invalid json !!!");
            using (var hhCorrupt = new LinuxHandheldService(sysRootOverride: fakeSys, configDirOverride: corruptCfgDir))
            {
                var snapC = hhCorrupt.Poll();
                Assert(snapC.IsHandheld && hhCorrupt.Settings.FanCurve.Fan1Points.Count == 8,
                    "Corrupted handheld.json recovered cleanly to safe defaults");
            }

            File.WriteAllText(Path.Combine(corruptCfgDir, "handheld.json"),
                "{\"batteryProfile\":null,\"acProfile\":null,\"fanCurve\":null,\"perGameProfiles\":null}");
            using (var hhNull = new LinuxHandheldService(sysRootOverride: fakeSys, configDirOverride: corruptCfgDir))
            {
                var snapN = hhNull.Poll();
                Assert(hhNull.Settings.BatteryProfile != null && hhNull.Settings.FanCurve != null && hhNull.Settings.FanCurve.Fan1Points.Count == 8,
                    "Null-field handheld.json sanitized cleanly without NullReferenceException");
            }

            string emptySys = Path.Combine(tmp, "empty-sys");
            Directory.CreateDirectory(emptySys);
            using (var hhEmpty = new LinuxHandheldService(sysRootOverride: emptySys, configDirOverride: Path.Combine(tmp, "empty-cfg")))
            {
                var snapE = hhEmpty.Poll();
                Assert(!snapE.IsHandheld && !snapE.HasBattery && snapE.EstimatedMinutesRemaining == 0,
                    "Empty/desktop /sys handled safely with zero exceptions");
            }

            // Extreme TDP bounds & 200-operation randomized stress fuzz
            var rng = new Random(42);
            bool fuzzOk = true;
            string[] presets = { "silent", "balanced", "performance", "turbo" };
            string[] fanPresets = { "auto", "whisper", "balanced", "cool", "max" };
            for (int step = 0; step < 200; step++)
            {
                int op = rng.Next(6);
                if (op == 0) fuzzOk &= hh.SetTdp(rng.Next(-50, 120), rng.Next(-10, 150), rng.Next(-10, 200)).Ok;
                else if (op == 1) fuzzOk &= hh.ApplyPreset(presets[rng.Next(presets.Length)]).Ok;
                else if (op == 2) fuzzOk &= hh.ApplyHardwareFanPreset(fanPresets[rng.Next(fanPresets.Length)]).Ok;
                else if (op == 3)
                {
                    int clk = rng.Next(2) == 0 ? 0 : rng.Next(400, 3500);
                    fuzzOk &= hh.SetGpuClockRange(clk, clk).Ok;
                }
                else if (op == 4)
                {
                    File.WriteAllText(Path.Combine(acDir, "online"), rng.Next(2).ToString() + "\n");
                    hh.Poll();
                }
                else
                {
                    fuzzOk &= hh.SetChargeLimit(rng.Next(20, 150)).Ok;
                }
            }
            int finalSpl = hh.ReadCurrentSplW();
            Assert(fuzzOk && finalSpl >= 7 && finalSpl <= 35,
                $"200-operation randomized handheld stress fuzz passed (final SPL={finalSpl}W, always clamped 7–35W)");

            // 10. AutoTDP Hysteresis, FPS/Watt A/B Diff & TDP Conflict Guard tests
            hh.SetTdp(15, 20, 25);
            hh.Settings.AutoTdp.Enabled = true;
            hh.Settings.AutoTdp.TargetFps = 60;
            hh.Settings.AutoTdp.MinW = 8;
            hh.Settings.AutoTdp.MaxW = 28;
            // Under-target FPS (48/60) -> fast ramp UP!
            hh.TickAutoTdp(gpuBusyPct: 95, apuPowerW: 15.0, liveFps: 48.0, liveLow1Fps: 41.0);
            int bumpedSpl = hh.ReadCurrentSplW();
            Assert(bumpedSpl > 15, $"AutoTDP ramped UP fast on FPS drop (15W → {bumpedSpl}W)");
            // Locked 60 FPS + low GPU busy (55%) for 3 ticks -> gentle ramp DOWN!
            hh.TickAutoTdp(55, 11.0, 60.0, 58.0);
            hh.TickAutoTdp(55, 11.0, 60.0, 58.0);
            hh.TickAutoTdp(55, 11.0, 60.0, 58.0);
            int cooledSpl = hh.ReadCurrentSplW();
            Assert(cooledSpl == bumpedSpl - 1, $"AutoTDP gently stepped DOWN after 3 calm ticks ({bumpedSpl}W → {cooledSpl}W)");
            hh.Settings.AutoTdp.Enabled = false;

            // External daemon conflict detection + TDP Guard re-enforcement
            hh.SetTdp(12, 16, 20);
            hh.Settings.TdpGuard = false;
            File.WriteAllText(Path.Combine(armouryDir, "ppt_pl1_spl", "current_value"), "25\n"); // simulated PowerStation overwrite
            hh.CheckTdpConflict(25);
            Assert(hh.TdpConflictDetected && hh.TdpConflictDetail.Contains("12W"),
                $"TDP Conflict Monitor detected external overwrite ({hh.TdpConflictDetail})");
            hh.Settings.TdpGuard = true;
            hh.CheckTdpConflict(25);
            Assert(hh.ReadCurrentSplW() == 12, "TDP Guard automatically restored 12W after external overwrite");

            // v2.0 Handheld schema v3 persistence check (DockedProfile, LSFG Base-FPS Sync, Overlay Level)
            hh.Settings.DockedAutoSwitch = true;
            hh.Settings.AutoTdp.LsfgAutoSync = true;
            hh.Settings.DockedProfile = new HandheldPowerProfile { PresetId = "turbo", SplW = 30, SpptW = 35, FpptW = 40, FanPreset = "cool" };
            hh.Settings.FpsOverlayLevel = "bar";
            hh.Settings.LsfgMultiplier = 2;
            hh.SaveSettings();
            using (var hhReload = new LinuxHandheldService(sysRootOverride: fakeSys, configDirOverride: hhCfgDir))
            {
                Assert(hhReload.Settings.SchemaVersion == 3 &&
                       hhReload.Settings.DockedAutoSwitch &&
                       hhReload.Settings.AutoTdp.LsfgAutoSync &&
                       hhReload.Settings.DockedProfile.SplW == 30 &&
                       hhReload.Settings.FpsOverlayLevel == "bar" &&
                       hhReload.Settings.LsfgMultiplier == 2,
                    "Handheld schema v3 round-trips DockedProfile, LSFG Base-FPS Sync & Overlay Level cleanly");
            }

            // FPS/Watt A/B Efficiency Diff
            hh.StartEfficiencyRecording("A", "15W", 15);
            hh.RecordEfficiencyTick(new HandheldTelemetrySnapshot { OnAcPower = false, BatteryDrawW = 20.0, ApuPowerW = 15.0, EnergyFullWh = 80.0 }, 62, 60, fps: 54.0, low1Fps: 48.0);
            hh.StartEfficiencyRecording("B", "25W", 25);
            hh.RecordEfficiencyTick(new HandheldTelemetrySnapshot { OnAcPower = false, BatteryDrawW = 31.0, ApuPowerW = 25.0, EnergyFullWh = 80.0 }, 74, 72, fps: 62.0, low1Fps: 56.0);
            hh.StopEfficiencyRecording();
            string fpsDiff = hh.GetEfficiencyDiffSummary();
            Assert(fpsDiff.Contains("+8.0 FPS") && fpsDiff.Contains("FPS/W"), $"FPS/W A/B Efficiency Diff accurate ({fpsDiff})");

            // 11. Linux pkexec Root Elevation Handshake & X11/Wayland Auth Auto-Discovery tests
            string fakeXdg = Path.Combine(tmp, "xdg-run");
            string fakeX11 = Path.Combine(tmp, "x11-unix");
            Directory.CreateDirectory(fakeXdg);
            Directory.CreateDirectory(fakeX11);
            string fakeXauth = Path.Combine(fakeXdg, "xauth_Test123");
            File.WriteAllText(fakeXauth, "cookie");
            File.WriteAllText(Path.Combine(fakeX11, "X1"), "");

            string? resolvedDisp = LinuxEnvironment.ResolveDisplay(envDisplay: "", x11SocketsDir: fakeX11);
            string? resolvedXa = LinuxEnvironment.ResolveXAuthority(envXauth: "", xdgRuntimeDir: fakeXdg, userHome: fakeHome);
            Assert(resolvedDisp == ":1" && resolvedXa == fakeXauth,
                $"Display & XAUTHORITY auto-discovered cleanly ({resolvedDisp}, {Path.GetFileName(resolvedXa)})");

            string readyProbe = Path.Combine(tmp, "elevated.ready");
            var sfArgs = LinuxEnvironment.BuildElevationArgs("/usr/local/bin/Electron", null, readyProbe, "/home/user", ":0", "wayland-0", fakeXauth, fakeXdg, "wayland");
            var dnArgs = LinuxEnvironment.BuildElevationArgs("/usr/bin/dotnet", "/app/Electron.dll", readyProbe, "/home/user", ":0", "wayland-0", fakeXauth, fakeXdg, "wayland");
            Assert(sfArgs.Contains("DOTNET_BUNDLE_EXTRACT_BASE_DIR=/tmp/electron-net-root") &&
                   sfArgs.Contains("ELECTRON_USER_HOME=/home/user") &&
                   sfArgs.Contains("--elevated-ready-file") &&
                   !sfArgs.Any(a => a.StartsWith("HOME=")),
                "pkexec elevation args isolate root .NET bundle extraction & preserve user config without poisoning HOME");
            Assert(dnArgs.Contains("/app/Electron.dll"), "pkexec elevation preserves managed Electron.dll argument when launched via dotnet");

            LinuxEnvironment.ElevatedReadyFile = readyProbe;
            LinuxEnvironment.SignalElevatedReady();
            LinuxEnvironment.ElevatedReadyFile = null;
            Assert(File.Exists(readyProbe), "Elevated window startup handshake wrote ready-file signal cleanly");

            // 12. Headless Background Tuning Daemon (Unix Domain Socket IPC + Security Whitelist + End-to-End Hardware Writes)
            if (OperatingSystem.IsLinux())
            {
                string testSock = Path.Combine(tmp, "electrond.sock");
                string prevSock = LinuxDaemonClient.SocketPath;
                using (var daemonCts = new CancellationTokenSource())
                using (var daemon = new LinuxDaemonServer(testSock, socketGroup: null, sysRootOverride: fakeSys, drmRootOverride: drmRoot, hwmonRootOverride: hwRoot, configDirOverride: hhCfgDir))
                {
                    var daemonTask = daemon.RunAsync(daemonCts.Token);
                    var waitEnd = DateTime.UtcNow.AddSeconds(3);
                    while (!File.Exists(testSock) && DateTime.UtcNow < waitEnd) Thread.Sleep(30);

                    LinuxDaemonClient.SocketPath = testSock;
                    LinuxDaemonClient.InvalidateCache();
                    Assert(LinuxDaemonClient.IsAvailable(forceCheck: true), "electron-daemon Unix socket started and passed ping check");

                    // Legitimate whitelisted handheld TDP & 8-pt EC fan curve over Unix socket
                    var dTdp = LinuxDaemonClient.Call("hh_set_tdp", new { splW = 14, spptW = 19, fpptW = 24 });
                    Assert(dTdp.Ok && File.ReadAllText(Path.Combine(armouryDir, "ppt_pl1_spl", "current_value")).Trim() == "14",
                        $"Daemon IPC applied handheld TDP cleanly ({dTdp.Message})");

                    var dFan = LinuxDaemonClient.Call("hh_set_fan_preset", new { preset = "whisper" });
                    Assert(dFan.Ok && File.ReadAllText(Path.Combine(hhHw11, "pwm1_enable")).Trim() == "1",
                        $"Daemon IPC applied 8-pt EC fan curve cleanly ({dFan.Message})");

                    // Security whitelist enforcement: reject arbitrary / unknown commands & non-whitelisted health IDs
                    var dReject1 = LinuxDaemonClient.Call("exec_shell", new { cmd = "id" });
                    var dReject2 = LinuxDaemonClient.Call("health_apply_fix", new { id = "rm-rf" });
                    Assert(!dReject1.Ok && !dReject2.Ok, "Daemon security whitelist rejected non-whitelisted commands cleanly");

                    // Systemd unit & udev rules generation check
                    string execStart = LinuxDaemonClient.BuildDaemonExecStart("/usr/local/bin/Electron", null, "/home/user", "user");
                    string unitText = LinuxDaemonClient.BuildSystemdUnit(execStart, "/home/user");
                    string udevText = LinuxDaemonClient.BuildUdevRules();
                    Assert(unitText.Contains("--daemon") && unitText.Contains("DOTNET_BUNDLE_EXTRACT_BASE_DIR=/tmp/electron-net-daemon") && udevText.Contains("asus-armoury"),
                        "Generated electron-daemon.service systemd unit & 99-electron-tuning.rules verified");

                    daemonCts.Cancel();
                    daemonTask.GetAwaiter().GetResult();
                }
                LinuxDaemonClient.SocketPath = prevSock;
                LinuxDaemonClient.InvalidateCache();
                Assert(!File.Exists(testSock), "electron-daemon cleaned up Unix socket cleanly on shutdown");
            }

            // 13. Linux SOTA Smart Profile Advisor (Menu Load Gate, Empirical Kneedle Knee, Welch's t-test, Multi-Tier Proposals & Pareto Convergence)
            string diffTmp = Path.Combine(tmp, "diff_sota");
            var diffSvc = new LinuxProfileDiffService(diffTmp);
            var diffRng = new Random(42);
            var nvPresets = new List<GpuProfilePreset>
            {
                new() { Id = "stock", Name = "Stock", CoreVfOffsetMhz = 0, MaxClockMhz = 0, PowerLimitPct = 100 },
                new() { Id = "quiet-uv", Name = "Quiet", CoreVfOffsetMhz = 90, MaxClockMhz = 1830, PowerLimitPct = 100 },
                new() { Id = "balanced-uv", Name = "Balanced", CoreVfOffsetMhz = 105, MaxClockMhz = 1920, PowerLimitPct = 115 },
                new() { Id = "max-power", Name = "Max Power", CoreVfOffsetMhz = 60, MaxClockMhz = 0, PowerLimitPct = 115 },
            };
            // Menu samples (< 35% GPU load) must be filtered out
            for (int i = 0; i < 20; i++)
                diffSvc.RecordSample("Battlefield 6", "stock", "Stock", new LinuxTelemetrySnapshot { GpuVendor = "NVIDIA", GpuLoadPercent = 18, PowerDrawW = 50, TempC = 42, CoreClockMhz = 1200, VoltageMv = 750, SupportsVfOffset = true }, liveFps: 60, bypassSettle: false);
            for (int i = 0; i < 55; i++)
            {
                double n = (diffRng.NextDouble() - 0.5) * 16.0;
                diffSvc.RecordSample("Battlefield 6", "quiet-uv", "Quiet", new LinuxTelemetrySnapshot { GpuVendor = "NVIDIA", GpuLoadPercent = 95, PowerDrawW = 132, TempC = 51, CoreClockMhz = 1830, VoltageMv = 875, CoreVfOffsetMhz = 90, SupportsVfOffset = true }, liveFps: 104 + n, bypassSettle: true);
                diffSvc.RecordSample("Battlefield 6", "balanced-uv", "Balanced", new LinuxTelemetrySnapshot { GpuVendor = "NVIDIA", GpuLoadPercent = 96, PowerDrawW = 156, TempC = 54, CoreClockMhz = 1920, VoltageMv = 950, CoreVfOffsetMhz = 105, SupportsVfOffset = true }, liveFps: 113 + n, bypassSettle: true);
                diffSvc.RecordSample("Battlefield 6", "max-power", "Max Power", new LinuxTelemetrySnapshot { GpuVendor = "NVIDIA", GpuLoadPercent = 97, PowerDrawW = 198, TempC = 59, CoreClockMhz = 2000, VoltageMv = 1075, CoreVfOffsetMhz = 60, SupportsVfOffset = true }, liveFps: 114.5 + n, bypassSettle: true);
            }
            var (_, bfRows) = diffSvc.GetComparison(gameName: "Battlefield 6");
            Assert(!bfRows.Any(r => r.ProfileId == "stock"), "Linux SOTA Advisor filtered out low-load menu samples (< 35% GPU)");
            var bfRec = diffSvc.EvaluateRecommendation("NVIDIA", nvPresets, 220, 264, 2100, true, Array.Empty<CustomGpuProfile>(), "Battlefield 6", advisorGoal: "balanced");
            Assert(bfRec is { IsReady: true, WinnerProfileId: "balanced-uv", ActiveGoal: "balanced" } && bfRec.MeasuredKnee != null && bfRec.CustomProposals.Count == 2 && !string.IsNullOrWhiteSpace(bfRec.CustomProposals[0].PhysicsForecast),
                $"Linux SOTA Advisor crowned Balanced, detected {bfRec?.MeasuredKnee?.KneeVoltageMv}mV empirical knee & proposed {bfRec?.CustomProposals.Count} custom profiles ({bfRec?.CustomProposals.FirstOrDefault()?.PhysicsForecast})");
            var bfComp = diffSvc.EvaluateRecommendation("NVIDIA", nvPresets, 220, 264, 2100, true, Array.Empty<CustomGpuProfile>(), "Battlefield 6");
            Assert(bfComp is { IsReady: true, ActiveGoal: "competitive" } && bfComp.CustomProposals.FirstOrDefault()?.Tier == "Comp Push",
                "Linux SOTA Advisor auto-defaults Battlefield 6 to Competitive goal with Comp Push proposal");

            // 14. v1.6–v1.8 Linux Engines (Per-Game Extras, Modular HUD, Crash Guard v2, Backup Portability, Corruption Recovery & Fuzz)
            string v17CfgDir = Path.Combine(tmp, "v17_cfg");
            var v17Store = new LinuxSettingsStore(v17CfgDir);

            Assert(LinuxProfileDiffService.CanonicalizeGameName("bf6") == "Battlefield 6" &&
                   LinuxProfileDiffService.CanonicalizeGameName("cs2") == "Counter-Strike 2",
                "LinuxProfileDiffService canonicalizes bf6 -> Battlefield 6 & cs2 -> Counter-Strike 2");
            string linuxGateTmp = Path.Combine(tmp, "diff_gate_linux");
            var linuxGateDiff = new LinuxProfileDiffService(linuxGateTmp);
            for (int g = 0; g < 10; g++)
            {
                linuxGateDiff.RecordSample("bf6", "stock", "Stock", new LinuxTelemetrySnapshot
                {
                    GpuVendor = "AMD", GpuLoadPercent = 50, CoreClockMhz = 261, PowerDrawW = 42, TempC = 45
                }, liveFps: 111, bypassSettle: false);
            }
            Assert(linuxGateDiff.GetTrackedGameNames(1, 1).Count == 0,
                "LinuxProfileDiffService rejects 261 MHz desktop-idle clocks cleanly");

            // v1.8.0 Linux parity tests: FanSmoothingState, Crash Guard v2 & Backup Portability
            var linuxSmooth = new FanSmoothingState();
            var lt0 = new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
            Assert(linuxSmooth.ResolveEffectiveTemp(58, 3, 3, lt0) == 58 &&
                   linuxSmooth.ResolveEffectiveTemp(65, 3, 3, lt0.AddSeconds(1)) == 58 &&
                   linuxSmooth.ResolveEffectiveTemp(65, 3, 3, lt0.AddSeconds(4)) == 65 &&
                   linuxSmooth.ResolveEffectiveTemp(63, 3, 3, lt0.AddSeconds(5)) == 65 &&
                   linuxSmooth.ResolveEffectiveTemp(62, 3, 3, lt0.AddSeconds(6)) == 62 &&
                   linuxSmooth.ResolveEffectiveTemp(84, 3, 5, lt0.AddSeconds(7)) == 84,
                "Linux FanSmoothingState enforces ramp delay, 3°C hysteresis & >=82°C emergency bypass");

            var pg2 = new LinuxPerGameProfileService(gpu, v17Store);
            var lxCust = new CustomGpuProfile { Id = "custom-lxbf6", Name = "BF6 UV", CoreVfOffsetMhz = -50, ScopedGame = "Battlefield 6" };
            v17Store.Settings.CustomProfiles.Add(lxCust);
            pg2.RecordSessionStability("bf6", lxCust.Id, durationSeconds: 300, abnormalExit: true);
            Assert(pg2.PendingSilentCrashPrompt != null && pg2.PendingSilentCrashPrompt.SuggestedCoreVf == -40,
                "Linux Crash Guard v2 prompts AMD +10 mV step-back on abnormal exit");
            var lxStep = pg2.ApplyManualGameStepBack();
            Assert(lxStep.Ok && lxCust.CoreVfOffsetMhz == -40 && pg2.GetEffectiveSafeVfCeiling("Battlefield 6") == -40,
                "Linux Crash Guard v2 updates custom profile & per-game ceiling cleanly");
            pg2.RecordSessionStability("Battlefield 6", lxCust.Id, durationSeconds: 1860, abnormalExit: false);
            Assert(pg2.IsProfileProven("bf6", lxCust.Id),
                "Linux Crash Guard v2 awards Proven badge after >=30m crash-free gameplay");

            string lxBackup = Path.Combine(tmp, "linux-backup.json");
            v17Store.Settings.GpuFanCurve.HysteresisC = 4;
            v17Store.Settings.GpuFanCurve.RampDelaySeconds = 5;
            v17Store.Settings.PerGameProfiles["steam:bf6"] = lxCust.Id;
            v17Store.Settings.PerGameProfiles["steam:ow"] = "quiet-uv";
            var lxExp = v17Store.ExportBackup(lxBackup, "AMD Radeon RX 7900 XT");
            var lxImpDiff = new LinuxSettingsStore(Path.Combine(tmp, "lx_imp_diff")).ImportBackup(lxBackup, "NVIDIA GeForce RTX 4080");
            var lxImpSameStore = new LinuxSettingsStore(Path.Combine(tmp, "lx_imp_same"));
            var lxImpSame = lxImpSameStore.ImportBackup(lxBackup, "AMD Radeon RX 7900 XT");
            Assert(lxExp.Ok && lxImpDiff.Ok && lxImpDiff.GpuMismatch && lxImpSame.Ok && !lxImpSame.GpuMismatch &&
                   lxImpSameStore.Settings.GpuFanCurve.HysteresisC == 4 && lxImpSameStore.Settings.CustomProfiles.Count >= 1,
                "LinuxSettingsStore backup export/import & GPU-mismatch safety guard verified");

            v17Store.Settings.PerGameExtras["steam:bf6"] = new LinuxPerGameExtraSettings { FanPreset = "balanced", FpsCap = 144 };
            v17Store.Settings.MangoHud.HudLayout = "stack";
            v17Store.Settings.MangoHud.HudFontScale = "lg";
            v17Store.Settings.MangoHud.ShowProfile = true;
            v17Store.Save();
            var v17Reload = new LinuxSettingsStore(v17CfgDir);
            Assert(v17Reload.Settings.PerGameExtras.TryGetValue("steam:bf6", out var lx) && lx.FanPreset == "balanced" && lx.FpsCap == 144,
                "LinuxSettingsStore round-trips per-game Fan Preset & FPS Cap");
            Assert(v17Reload.Settings.MangoHud.ResolvedLayout == "stack" && v17Reload.Settings.MangoHud.HudFontScale == "lg" && v17Reload.Settings.MangoHud.ShowProfile,
                "LinuxSettingsStore round-trips Modular Mini-HUD layout, font scale & toggles");
            var legacyCardHud = new MangoHudSettings { ExpandedCard = true, HudLayout = "" };
            var legacyBarHud = new MangoHudSettings { ExpandedCard = false, HudLayout = "" };
            Assert(legacyCardHud.ResolvedLayout == "card" && legacyBarHud.ResolvedLayout == "bar",
                "MangoHudSettings preserves legacy ExpandedCard -> card/bar backwards compatibility");

            // Corrupted settings.json & profile-diff.json recovery
            string corruptLinuxCfgDir = Path.Combine(tmp, "corrupt_linux_cfg");
            Directory.CreateDirectory(corruptLinuxCfgDir);
            File.WriteAllText(Path.Combine(corruptLinuxCfgDir, "settings.json"), "{ corrupted_json: [");
            var recoveredCfg = new LinuxSettingsStore(corruptLinuxCfgDir);
            Assert(recoveredCfg.Settings.MangoHud != null && recoveredCfg.Settings.PerGameExtras != null,
                "LinuxSettingsStore recovers cleanly from corrupted settings.json");
            File.WriteAllText(Path.Combine(corruptLinuxCfgDir, "profile-diff.json"), "NOT_JSON");
            var recoveredLinuxDiff = new LinuxProfileDiffService(corruptLinuxCfgDir);
            Assert(recoveredLinuxDiff.GetTrackedGameNames(1, 1).Count == 0,
                "LinuxProfileDiffService recovers cleanly from corrupted profile-diff.json");

            // 200-iteration chaotic telemetry fuzz test (Linux Advisor + Health Audit + Fan Curve)
            var fuzzRng = new Random(2026);
            bool linuxFuzzOk = true;
            var healthAuditSvc = new LinuxHealthAuditService(gpu);
            for (int f = 0; f < 200; f++)
            {
                int tc = fuzzRng.Next(-5, 115);
                var snapFuzz = new LinuxTelemetrySnapshot
                {
                    GpuVendor = "AMD", GpuLoadPercent = fuzzRng.Next(0, 101), TempC = tc,
                    HotspotTempC = fuzzRng.Next(-5, 130), PowerDrawW = fuzzRng.Next(0, 450),
                    CoreClockMhz = fuzzRng.Next(0, 3100), VoltageMv = fuzzRng.Next(0, 1400),
                    VramUsedMb = fuzzRng.Next(0, 24576), VramTotalMb = fuzzRng.Next(0, 24576),
                    SupportsVfOffset = true,
                };
                try
                {
                    recoveredLinuxDiff.RecordSample("FuzzLinux", f % 2 == 0 ? "stock" : "balanced-uv", "Prof", snapFuzz, liveFps: fuzzRng.Next(0, 500), bypassSettle: true);
                    int fan = gpu.EvaluateFanCurve(tc);
                    if (fan < 0 || fan > 100) linuxFuzzOk = false;
                    if (f % 20 == 0)
                    {
                        var hr = healthAuditSvc.RunAudit();
                        if (hr.Score < 0 || hr.Score > 100 || hr.Pillars.Count != 4) linuxFuzzOk = false;
                    }
                }
                catch { linuxFuzzOk = false; break; }
            }
            Assert(linuxFuzzOk, "200-iteration Linux chaotic telemetry fuzz test passed cleanly");

            // 15. Desktop & Handheld Linux Lossless Scaling (lsfg-vk v1 & v2) Service Tests
            string lsHome = Path.Combine(tmp, "lsfg_home");
            string lsLibDir = Path.Combine(lsHome, ".local", "lib");
            string lsConf = Path.Combine(lsHome, ".config", "lsfg-vk", "conf.toml");
            string lsDll = Path.Combine(lsHome, ".local", "share", "Steam", "steamapps", "common", "Lossless Scaling", "Lossless.dll");
            string lsProc = Path.Combine(tmp, "lsfg_proc");
            string lsGameDir = Path.Combine(tmp, "lsfg_game");
            Directory.CreateDirectory(lsLibDir);
            Directory.CreateDirectory(Path.GetDirectoryName(lsConf)!);
            Directory.CreateDirectory(Path.GetDirectoryName(lsDll)!);
            Directory.CreateDirectory(Path.Combine(lsProc, "7777"));
            Directory.CreateDirectory(lsGameDir);
            File.WriteAllBytes(Path.Combine(lsLibDir, "liblsfg-vk.so"), System.Text.Encoding.ASCII.GetBytes("ELF...expected 2...[[profile]]...lsfg-4.0..."));
            File.WriteAllBytes(lsDll, System.Text.Encoding.ASCII.GetBytes("MZ-dll"));
            File.WriteAllText(Path.Combine(lsProc, "7777", "maps"), "7f000000-7f001000 r-xp 00000000 /usr/lib/liblsfg-vk.so\n");
            File.WriteAllBytes(Path.Combine(lsGameDir, "EldenRing.exe"), new byte[1024]);
            File.WriteAllText(lsConf, "version = 1\n\n[global]\nno_fp16 = true\n\n[[game]]\nexe = \"decky-lsfg-vk\"\nmultiplier = 2\nflow_scale = 0.8\nperformance_mode = false\nmodel = \"lsfg-4.0\"\n");

            var lxLsfg = new LinuxLsfgService(userHomeOverride: lsHome, confPathOverride: lsConf, procRootOverride: lsProc, libDirsOverride: new[] { lsLibDir });
            var lxLs0 = lxLsfg.GetStatus();
            Assert(lxLs0.Installed && lxLs0.ConfVersionMismatch && lxLs0.ActiveInGame,
                "LinuxLsfgService detects v1->v2 conf mismatch & live /proc/<pid>/maps liblsfg-vk.so hook");
            var lxRep = lxLsfg.RepairAndVerify();
            string repToml = File.ReadAllText(lsConf);
            string wrapTxt = File.ReadAllText(lxLsfg.WrapperPath);
            Assert(lxRep.Ok && repToml.Contains("version = 2") && repToml.Contains("allow_fp16 = true") &&
                   repToml.Contains("model = \"lsfg-4.0\"") && wrapTxt.Contains("LSFGVK_PROFILE="),
                "LinuxLsfgService RepairAndVerify migrates v1->v2, enables FP16, writes LSFGVK_PROFILE wrapper & preserves custom model key");
            var lxSync = lxLsfg.SyncPerGameExe(lsGameDir, enable: true, multiplier: 3);
            string syncToml = File.ReadAllText(lsConf);
            Assert(lxSync.Ok && syncToml.Contains("EldenRing.exe") && syncToml.Contains("electron-game-EldenRing") &&
                   syncToml.Contains("multiplier = 3") && lxLsfg.GetStatus().Multiplier == 2,
                "LinuxLsfgService discovers EldenRing.exe and writes dedicated per-game profile without clobbering global multiplier");
            Assert(lxLsfg.ApplyPreset("vrr").Ok && lxLsfg.GetStatus().PresetId == "vrr" &&
                   lxLsfg.UpdateSettings(hdrMode: true).Ok && File.ReadAllText(lxLsfg.WrapperPath).Contains("DXVK_HDR=1") &&
                   !File.ReadAllText(lsConf).Contains("hdr_mode") &&
                   File.ReadAllText(lsConf).Contains("color_space = \"scrgb\"") &&
                   File.ReadAllText(lsConf).Contains("transfer_function = \"linear\"") &&
                   File.ReadAllText(lsConf).Contains("pacing = \"vsync\""),
                "LinuxLsfgService VRR 3x preset & lsfg-vk 2.1.0 HDR (scrgb/linear) + DXVK_HDR=1 wrapper sync verified");

            // lsfg-vk 2.1.0 filename detection (liblsfg-vk-layer.so + VkLayer_LSFGVK_frame_generation.json + lsfg-vk.dll)
            string ls21Home = Path.Combine(tmp, "lsfg_v21_home");
            string ls21Lib = Path.Combine(ls21Home, ".local", "lib");
            string ls21LayerDir = Path.Combine(ls21Home, ".local", "share", "vulkan", "implicit_layer.d");
            string ls21DllDir = Path.Combine(ls21Home, ".local", "share", "Steam", "steamapps", "common", "Lossless Scaling");
            string ls21Conf = Path.Combine(ls21Home, ".config", "lsfg-vk", "conf.toml");
            string ls21Proc = Path.Combine(tmp, "lsfg_v21_proc");
            foreach (var d in new[] { ls21Lib, ls21LayerDir, ls21DllDir, Path.GetDirectoryName(ls21Conf)!, Path.Combine(ls21Proc, "9999") })
                Directory.CreateDirectory(d);
            File.WriteAllBytes(Path.Combine(ls21Lib, "liblsfg-vk-layer.so"), System.Text.Encoding.ASCII.GetBytes("ELF-lsfg-vk-2.1.0"));
            File.WriteAllText(Path.Combine(ls21LayerDir, "VkLayer_LSFGVK_frame_generation.json"), "{\"layer\":{\"name\":\"VK_LAYER_LSFGVK_frame_generation\"}}");
            File.WriteAllBytes(Path.Combine(ls21DllDir, "lsfg-vk.dll"), System.Text.Encoding.ASCII.GetBytes("MZ-v21"));
            File.WriteAllText(Path.Combine(ls21Proc, "9999", "maps"), "7f000000-7f001000 r-xp 00000000 /home/deck/.local/lib/liblsfg-vk-layer.so\n");
            var lxLsfg21 = new LinuxLsfgService(userHomeOverride: ls21Home, confPathOverride: ls21Conf, procRootOverride: ls21Proc, libDirsOverride: new[] { ls21Lib });
            var st21 = lxLsfg21.GetStatus();
            var rep21 = lxLsfg21.RepairAndVerify();
            Assert(st21.Installed && st21.Version == 2 && st21.LibFound && st21.LayerFound && st21.DllFound && st21.ActiveInGame && st21.Issues.Count == 0 &&
                   rep21.Ok && File.ReadAllText(ls21Conf).Contains("lsfg-vk.dll") && !File.ReadAllText(ls21Conf).Contains("hdr_mode"),
                "LinuxLsfgService detects lsfg-vk 2.1.0 (liblsfg-vk-layer.so, VkLayer_LSFGVK, lsfg-vk.dll) with zero issues");
            Assert(lxLsfg.ApplyPreset("smooth").Ok && lxLsfg.GetStatus().PresetId == "smooth" &&
                   lxLsfg.ApplyPreset("crisp").Ok && lxLsfg.GetStatus().PresetId == "crisp" &&
                   lxLsfg.UpdateSettings(model: "lsfg-3.1").Ok && lxLsfg.GetStatus().Model == "lsfg-3.1" && File.ReadAllText(lsConf).Contains("model = \"lsfg-3.1\"") &&
                   lxLsfg.UpdateSettings(model: "lsfg-4.0").Ok && lxLsfg.GetStatus().Model == "lsfg-4.0" && File.ReadAllText(lsConf).Contains("model = \"lsfg-4.0\"") &&
                   lxLsfg.UpdateSettings(model: "auto").Ok && lxLsfg.GetStatus().Model == "auto" && !File.ReadAllText(lsConf).Contains("model =") &&
                   lxLsfg.UpdateSettings(flowScalePct: 50, pacingMode: "none", allowFp16: false).Ok &&
                   lxLsfg.GetStatus().FlowScalePct == 50 && lxLsfg.GetStatus().PacingMode == "none" && !lxLsfg.GetStatus().AllowFp16 &&
                   lxLsfg.ApplyPreset("off").Ok && lxLsfg.GetStatus().Multiplier == 1,
                "LinuxLsfgService LSFG 4.0/3.1/Auto model switcher, presets, Flow 50%, Pacing None & FP16 toggle verified");
            File.Delete(lxLsfg.WrapperPath);
            lxLsfg.EnsureWrapperReady();
            Assert(File.Exists(lxLsfg.WrapperPath) && File.ReadAllText(lxLsfg.WrapperPath).Contains("LSFGVK_PROFILE="),
                "LinuxLsfgService EnsureWrapperReady creates ~/lsfg before Copy ~/lsfg");
            v17Store.Settings.PerGameExtras["steam:1245620"] = new LinuxPerGameExtraSettings { FanPreset = "cool", LsfgMode = "2x" };
            v17Store.Save();
            var lsReloadStore = new LinuxSettingsStore(v17CfgDir);
            Assert(lsReloadStore.Settings.PerGameExtras.TryGetValue("steam:1245620", out var lxLsEx) && lxLsEx.LsfgMode == "2x",
                "LinuxSettingsStore round-trips LinuxPerGameExtraSettings.LsfgMode cleanly");
            Assert(ElectronLinux.Windows.LinuxMiniHudWindow.FormatLsfgBadge(true, 2, 78, 70) == "LSFG 2×" &&
                   ElectronLinux.Windows.LinuxMiniHudWindow.FormatLsfgBadge(true, 3, 98, 70) == "⚠ LSFG 3×" &&
                   ElectronLinux.Windows.LinuxMiniHudWindow.FormatLsfgBadge(true, 2, 77, 93) == "⚠ LSFG 2×" &&
                   ElectronLinux.Windows.LinuxMiniHudWindow.FormatLsfgBadge(false, 2, 98, 95) == "" &&
                   ElectronLinux.Windows.LinuxMiniHudWindow.FormatLsfgBadge(true, 1, 98, 95) == "",
                "LinuxMiniHudWindow formats live LSFG badge and >=96% GPU / >=92% VRAM spillover warnings accurately");

            // Linux VRAM Guard: 10 GB shader cache and /proc/<pid>/fdinfo VRAM+GTT spillover parsing (v2.2.0 / v2.2.7)
            string vgEnvDir = Path.Combine(tmp, "vg_env");
            string vgProc = Path.Combine(tmp, "vg_proc");
            string vgBraveFd = Path.Combine(vgProc, "4100", "fdinfo");
            string vgGameFd = Path.Combine(vgProc, "4200", "fdinfo");
            Directory.CreateDirectory(vgBraveFd);
            Directory.CreateDirectory(vgGameFd);
            File.WriteAllText(Path.Combine(vgProc, "4100", "comm"), "brave\n");
            File.WriteAllText(Path.Combine(vgBraveFd, "12"), "drm-driver:\tamdgpu\ndrm-memory-vram:\t512 MiB\ndrm-memory-gtt:\t32 MiB\n");
            File.WriteAllText(Path.Combine(vgProc, "4200", "comm"), "SHProto-Win64\n");
            File.WriteAllText(Path.Combine(vgGameFd, "18"), "drm-driver:\tamdgpu\ndrm-memory-vram:\t6400 MiB\ndrm-memory-gtt:\t950 MiB\n");
            var lxVramGuard = new LinuxVramGuardService(envDirOverride: vgEnvDir, drmRootOverride: drmRoot, procRootOverride: vgProc);
            var vgSnap = lxVramGuard.Sample();
            Assert(vgSnap.TotalBackgroundVramMb == 512 &&
                   vgSnap.TopBackgroundHogs.Count == 1 && vgSnap.TopBackgroundHogs[0].Name == "brave" &&
                   vgSnap.ActiveGameVramMb == 6400 && vgSnap.ActiveGameGttSpilloverMb == 950,
                $"LinuxVramGuardService detects desktop VRAM hogs ({vgSnap.TotalBackgroundVramMb} MB) & game GTT spillover ({vgSnap.ActiveGameGttSpilloverMb} MB)");
            Assert(lxVramGuard.EnableLargeShaderCache().Ok && lxVramGuard.IsLargeShaderCacheEnabled(),
                "LinuxVramGuardService writes 10 GB Mesa/NVIDIA shader cache drop-in cleanly");

            // Linux Browser/Cloud LSFG hooked process detection & zombie skip (v2.2.5 parity)
            string browserProcRoot = Path.Combine(tmp, "lsfg_browser_proc");
            string zombiePidDir = Path.Combine(browserProcRoot, "7100");
            string chromePidDir = Path.Combine(browserProcRoot, "7200");
            Directory.CreateDirectory(zombiePidDir);
            Directory.CreateDirectory(chromePidDir);
            File.WriteAllText(Path.Combine(zombiePidDir, "stat"), "7100 (oldgame) Z 1 7100 7100 0 -1\n");
            File.WriteAllText(Path.Combine(zombiePidDir, "maps"), "7f0000000000-7f0000010000 r-xp 00000000 /usr/lib/liblsfg-vk-layer.so\n");
            File.WriteAllText(Path.Combine(chromePidDir, "stat"), "7200 (chrome) S 1 7200 7200 0 -1\n");
            File.WriteAllText(Path.Combine(chromePidDir, "comm"), "chrome\n");
            File.WriteAllText(Path.Combine(chromePidDir, "maps"), "7f0000000000-7f0000010000 r-xp 00000000 /usr/lib/liblsfg-vk-layer.so\n");
            var lxBrowserLsfg = new LinuxLsfgService(userHomeOverride: tmp, confPathOverride: Path.Combine(tmp, "lsfg_browser_conf.toml"), procRootOverride: browserProcRoot, libDirsOverride: new[] { tmp });
            var hookedRes = lxBrowserLsfg.DetectHookedProcess();
            Assert(LinuxLsfgService.IsBrowserProcess("chrome") &&
                   LinuxLsfgService.IsBrowserProcess("chromium") &&
                   !LinuxLsfgService.IsBrowserProcess("eldenring.exe") &&
                   hookedRes.Hooked && hookedRes.ProcessName == "chrome" && hookedRes.IsBrowser,
                "LinuxLsfgService skips zombie PIDs and detects active lsfg-vk browser/cloud-gaming sessions");

            // Linux Cloud-Gaming browser detection (Amazon Luna / GeForce NOW / Xbox Cloud Gaming, v2.2.6 parity)
            File.WriteAllText(Path.Combine(chromePidDir, "cmdline"), "/usr/bin/google-chrome\0--app=https://luna.amazon.com/game/123\0");
            var cloudRes = lxBrowserLsfg.DetectActiveCloudBrowser();
            Assert(LinuxLsfgService.IsCloudGamingCmdline("chrome --app=https://luna.amazon.com/") &&
                   LinuxLsfgService.IsCloudGamingCmdline("msedge https://xbox.com/play") &&
                   !LinuxLsfgService.IsCloudGamingCmdline("chrome https://github.com") &&
                   cloudRes.Running && cloudRes.BrowserName == "chrome",
                "LinuxLsfgService detects running Amazon Luna / cloud-gaming browser sessions cleanly");

            // Linux 1-click Scale Browser helper (v2.2.8 parity)
            string fakeBinDir = Path.Combine(tmp, "fake_bins");
            Directory.CreateDirectory(fakeBinDir);
            string fakeBrave = Path.Combine(fakeBinDir, "brave-browser");
            File.WriteAllText(fakeBrave, "#!/bin/sh\n");
            string? foundBrowser = LinuxLsfgService.FindInstalledBrowserBinary(new[] { fakeBinDir });
            var braveArgs = LinuxLsfgService.BuildBrowserLaunchArgs(fakeBrave, "https://luna.amazon.com");
            var ffArgs = LinuxLsfgService.BuildBrowserLaunchArgs("/usr/bin/firefox");
            Assert(foundBrowser == fakeBrave &&
                   braveArgs.Contains("--enable-features=Vulkan") && braveArgs.Contains("https://luna.amazon.com") &&
                   ffArgs.Length == 0,
                "LinuxLsfgService discovers installed browser & builds Vulkan lsfg-vk launch args cleanly");

            // Linux browser LSFG auto-reset back to Off (1x) on exit when no other game is hooked
            string emptyProc = Path.Combine(tmp, "empty_proc_autostop");
            Directory.CreateDirectory(emptyProc);
            var lxAutoStop = new LinuxLsfgService(userHomeOverride: tmp, confPathOverride: Path.Combine(tmp, "lsfg_autostop.toml"), procRootOverride: emptyProc, libDirsOverride: new[] { tmp });
            lxAutoStop.ApplyPreset("smooth");
            Assert(lxAutoStop.GetStatus().Multiplier == 2 && lxAutoStop.HandleTrackedBrowserExited(forceForTest: true) && lxAutoStop.GetStatus().Multiplier == 1,
                "LinuxLsfgService auto-resets global lsfg-vk back to Off (1x) when cloud browser exits");
            lxAutoStop.ApplyPreset("smooth");
            Assert(lxAutoStop.GetStatus().Multiplier == 2 && lxAutoStop.EnsureDefaultOffOnStartup() && lxAutoStop.GetStatus().Multiplier == 1,
                "LinuxLsfgService.EnsureDefaultOffOnStartup resets idle global lsfg-vk back to Off (1x) on launch");

            // =========================================================================
            // 10. COMPREHENSIVE LINUX AUDIT REGRESSION TESTS (v2.3.x HARDENING)
            // =========================================================================

            // 10a. ResolveAdminGroup: Ubuntu user in 'sudo' with empty 'wheel' group must NOT get locked out as 'wheel'
            string ubuntuEtcGroup = "root:x:0:\nwheel:x:10:\nsudo:x:27:zach\nzach:x:1000:\n";
            string archEtcGroup = "root:x:0:\nwheel:x:998:zach\nzach:x:1000:\n";
            Assert(LinuxDaemonClient.ResolveAdminGroup("zach", ubuntuEtcGroup) == "sudo" &&
                   LinuxDaemonClient.ResolveAdminGroup("zach", archEtcGroup) == "wheel" &&
                   LinuxDaemonClient.ResolveAdminGroup("guest", ubuntuEtcGroup) == "guest",
                "ResolveAdminGroup checks actual group membership (Ubuntu sudo vs Arch wheel vs fallback user)");

            // 10b. RDNA 4 OD_SCLK_OFFSET & reset-before-apply (no sticky undervolt when resetting to 0 mV)
            string rdna4Od = Path.Combine(tmp, "rdna4_pp_od");
            File.WriteAllText(rdna4Od, "OD_SCLK_OFFSET:\n0Mhz\nOD_VDDGFX_OFFSET:\n0mV\nOD_RANGE:\nSCLK_OFFSET: -500Mhz 500Mhz\nVDDGFX_OFFSET: -150mV 0mV\n");
            var od4Apply = LinuxGpuService.ApplyAmdOverdrive(rdna4Od, requestedVfMv: -45, requestedMaxClockMhz: 2420, stockMaxClockMhz: 2520);
            var od4Reset = LinuxGpuService.ApplyAmdOverdrive(rdna4Od, requestedVfMv: 0, requestedMaxClockMhz: 0, stockMaxClockMhz: 2520);
            Assert(od4Apply.AppliedVfMv == -45 && od4Apply.AppliedClockCapMhz == 2420 && od4Apply.Summary.Contains("SCLK -100 MHz") &&
                   od4Reset.AppliedVfMv == 0 && od4Reset.AppliedClockCapMhz == 0,
                "AMD RDNA 4 OD_SCLK_OFFSET (-100 MHz, -45 mV) & clean reset-before-apply verified");

            // 10c. Hwmon GPU label-aware temps (ignore Intel VRAM temp2) & non-255 pwm1_max + fan RPM fallback
            string intelHwDir = Path.Combine(tmp, "intel_gpu_hwmon");
            Directory.CreateDirectory(intelHwDir);
            File.WriteAllText(Path.Combine(intelHwDir, "temp1_input"), "58000\n");
            File.WriteAllText(Path.Combine(intelHwDir, "temp1_label"), "pkg\n");
            File.WriteAllText(Path.Combine(intelHwDir, "temp2_input"), "72000\n");
            File.WriteAllText(Path.Combine(intelHwDir, "temp2_label"), "vram\n");
            File.WriteAllText(Path.Combine(intelHwDir, "fan1_input"), "1500\n");
            File.WriteAllText(Path.Combine(intelHwDir, "fan1_max"), "3000\n");
            var intelTemps = LinuxGpuService.ReadHwmonGpuTemps(intelHwDir);
            Assert(intelTemps.CoreC == 58 && intelTemps.HotspotC == 0 && LinuxGpuService.ReadHwmonGpuFanPct(intelHwDir) == 50,
                "Hwmon GPU temp labels ignore VRAM temp as hotspot & fan RPM fallback computes 50%");

            // 10d. CPU temp sensor prefers Tdie over Tctl on AMD k10temp/zenpower
            string cpuHwRoot = Path.Combine(tmp, "cpu_hwmon");
            string k10Dir = Path.Combine(cpuHwRoot, "hwmon0");
            Directory.CreateDirectory(k10Dir);
            File.WriteAllText(Path.Combine(k10Dir, "name"), "k10temp\n");
            File.WriteAllText(Path.Combine(k10Dir, "temp1_input"), "75000\n");
            File.WriteAllText(Path.Combine(k10Dir, "temp1_label"), "Tctl\n");
            File.WriteAllText(Path.Combine(k10Dir, "temp2_input"), "65000\n");
            File.WriteAllText(Path.Combine(k10Dir, "temp2_label"), "Tdie\n");
            string? pickedCpuTemp = LinuxCpuSensorService.FindCpuTempSysfsFile(cpuHwRoot);
            Assert(pickedCpuTemp != null && pickedCpuTemp.EndsWith("temp2_input"),
                "LinuxCpuSensorService prefers Tdie over Tctl on AMD k10temp/zenpower");

            // 10e. VRAM Guard: drm-resident-* keys, client-id dedup, compositor exclusion & NVIDIA Sampled=false
            string vg2Proc = Path.Combine(tmp, "vg2_proc");
            Directory.CreateDirectory(Path.Combine(vg2Proc, "5100", "fdinfo"));
            Directory.CreateDirectory(Path.Combine(vg2Proc, "5101", "fdinfo"));
            Directory.CreateDirectory(Path.Combine(vg2Proc, "5200", "fdinfo"));
            File.WriteAllText(Path.Combine(vg2Proc, "5100", "comm"), "brave\n");
            File.WriteAllText(Path.Combine(vg2Proc, "5100", "fdinfo", "5"), "drm-pdev:\t0000:03:00.0\ndrm-client-id:\t42\ndrm-resident-vram0:\t400 MiB\n");
            File.WriteAllText(Path.Combine(vg2Proc, "5101", "comm"), "brave\n");
            File.WriteAllText(Path.Combine(vg2Proc, "5101", "fdinfo", "6"), "drm-pdev:\t0000:03:00.0\ndrm-client-id:\t42\ndrm-resident-vram0:\t400 MiB\n");
            File.WriteAllText(Path.Combine(vg2Proc, "5200", "comm"), "kwin_wayland\n");
            File.WriteAllText(Path.Combine(vg2Proc, "5200", "fdinfo", "7"), "drm-pdev:\t0000:03:00.0\ndrm-client-id:\t99\ndrm-resident-vram0:\t600 MiB\n");
            var vg2 = new LinuxVramGuardService(envDirOverride: vgEnvDir, procRootOverride: vg2Proc).Sample();
            var vgEmpty = new LinuxVramGuardService(envDirOverride: vgEnvDir, procRootOverride: emptyProc).Sample();
            Assert(vg2.Sampled && vg2.TotalBackgroundVramMb == 400 && string.IsNullOrEmpty(vg2.ActiveGameName) && !vgEmpty.Sampled,
                "LinuxVramGuardService supports drm-resident-*, deduplicates drm-client-id, ignores kwin_wayland & sets Sampled=false on empty proc");

            // 10f. Raw settings.json import (no SettingsBackupEnvelope) must NOT wipe custom profiles
            string rawImportDir = Path.Combine(tmp, "raw_import_cfg");
            string rawSettingsPath = Path.Combine(tmp, "raw_settings.json");
            File.WriteAllText(rawSettingsPath, "{\"ActiveProfileId\":\"custom-rx9070\",\"CustomProfiles\":[{\"Id\":\"custom-rx9070\",\"Name\":\"RX 9070 UV\",\"CoreVfOffsetMhz\":-45,\"MaxClockMhz\":2500,\"PowerLimitW\":230}],\"PerGameProfiles\":{\"steam:123\":\"custom-rx9070\"}}");
            var rawStore = new LinuxSettingsStore(rawImportDir);
            var rawImp = rawStore.ImportBackup(rawSettingsPath, "AMD Radeon RX 9070");
            Assert(rawImp.Ok && rawStore.Settings.CustomProfiles.Count == 1 && rawStore.Settings.CustomProfiles[0].Name == "RX 9070 UV" &&
                   rawStore.Settings.PerGameProfiles.ContainsKey("STEAM:123"),
                "LinuxSettingsStore.ImportBackup preserves raw settings.json without wiping profiles");

            // 10g. Proton backslash path matching + no false positive on xdg-desktop-portal / gnome-control-center
            string pgDir = Path.Combine(tmp, "pg_match_cfg");
            var pgStore = new LinuxSettingsStore(pgDir);
            var portalGame = new LinuxGameInfo { Name = "Portal", Launcher = "Steam", AppId = "400", InstallDir = "/home/user/.local/share/Steam/steamapps/common/Portal" };
            var pgSvc = new LinuxPerGameProfileService(gpu, pgStore);
            pgSvc.UpdateGames(new List<LinuxGameInfo> { portalGame });
            pgSvc.SetAssignedProfileId(portalGame, "balanced-uv");
            Assert(pgSvc.MatchCmdlineToCustomizedGame("Z:\\home\\user\\.local\\share\\Steam\\steamapps\\common\\Portal\\hl2.exe") != null &&
                   pgSvc.MatchCmdlineToCustomizedGame("/usr/libexec/xdg-desktop-portal --replace") == null &&
                   pgSvc.MatchCmdlineToCustomizedGame("/usr/bin/gnome-control-center") == null,
                "LinuxPerGameProfileService matches Proton backslash paths and rejects xdg-desktop-portal false positives");

            // 10h. Multi-line TOML active_in preservation in LinuxLsfgService
            string mlConf = Path.Combine(tmp, "lsfg_multiline.toml");
            File.WriteAllText(mlConf, "version = 2\n\n[global]\nallow_fp16 = true\n\n[[profile]]\nname = \"decky-lsfg-vk\"\nactive_in = [\n  \"GameA.exe\",\n  \"GameB.exe\",\n]\nmultiplier = 1\nflow_scale = 0.75\n");
            var mlLsfg = new LinuxLsfgService(userHomeOverride: tmp, confPathOverride: mlConf, procRootOverride: emptyProc, libDirsOverride: new[] { tmp });
            var mlSt = mlLsfg.GetStatus();
            mlLsfg.UpdateSettings(flowScalePct: 80);
            string mlAfter = File.ReadAllText(mlConf);
            Assert(mlSt.RegisteredGameCount == 2 && mlAfter.Contains("GameA.exe") && mlAfter.Contains("GameB.exe"),
                "LinuxLsfgService preserves multi-line TOML active_in arrays across ReadConf/WriteConf");

            // 10i. Heroic installed.json JSON parser handles alphabetical keys (install_path before title)
            string heroicHome = Path.Combine(tmp, "heroic_home");
            string heroicJson = Path.Combine(heroicHome, ".config", "heroic", "legendaryConfig", "legendary", "installed.json");
            string hGame1 = Path.Combine(heroicHome, "Games", "AlanWake2");
            string hGame2 = Path.Combine(heroicHome, "Games", "Control");
            Directory.CreateDirectory(Path.GetDirectoryName(heroicJson)!);
            Directory.CreateDirectory(hGame1);
            Directory.CreateDirectory(hGame2);
            File.WriteAllText(heroicJson, $"{{\"aw2\":{{\"install_path\":\"{hGame1.Replace("\\", "\\\\")}\",\"title\":\"Alan Wake 2\"}},\"ctrl\":{{\"install_path\":\"{hGame2.Replace("\\", "\\\\")}\",\"title\":\"Control\"}}}}");
            var scannedHeroic = new LinuxGameScannerService().ScanAll(heroicHome);
            Assert(scannedHeroic.Count == 2 &&
                   scannedHeroic.Any(g => g.Name == "Alan Wake 2" && g.InstallDir.EndsWith("AlanWake2", StringComparison.OrdinalIgnoreCase)) &&
                   scannedHeroic.Any(g => g.Name == "Control" && g.InstallDir.EndsWith("Control", StringComparison.OrdinalIgnoreCase)),
                "LinuxGameScannerService parses Heroic installed.json cleanly even when install_path precedes title");

            // 10j. HealthAudit ignores read-only / squashfs / snap mounts, MangoHud respects toggles/frame_timing=0, UpdateCheck strips suffix
            string mhTogglePath = Path.Combine(tmp, "MangoHud_toggles.conf");
            var mhToggle = new LinuxMangoHudService(mhTogglePath);
            mhToggle.ApplyConfig(new MangoHudSettings { HudLayout = "stack", HudFontScale = "lg", ShowGpu = false, ShowFrameGraph = false });
            string mhToggleTxt = File.ReadAllText(mhTogglePath);
            Assert(LinuxHealthAuditService.ShouldIgnoreLinuxMount("/snap/firefox/123", "squashfs") &&
                   LinuxHealthAuditService.ShouldIgnoreLinuxMount("/sysroot", "composefs") &&
                   !LinuxHealthAuditService.ShouldIgnoreLinuxMount("/home", "ext4") &&
                   mhToggleTxt.Contains("font_size=24") && mhToggleTxt.Contains("frame_timing=0") &&
                   !mhToggleTxt.Contains("gpu_stats") && !mhToggleTxt.Contains("horizontal") &&
                   LinuxUpdateCheckService.StripVersionSuffix("v2.4.0-rc1") == "2.4.0",
                "HealthAudit mount filter, MangoHud metric/layout/frame_timing=0 & UpdateCheck semver suffix verified");

            // 10k. Handheld Steam Deck charge_now battery telemetry & strictly increasing 8-pt EC fan curve
            string deckSys = Path.Combine(tmp, "deck_sys");
            string deckDmi = Path.Combine(deckSys, "devices", "virtual", "dmi", "id");
            string deckBat = Path.Combine(deckSys, "class", "power_supply", "BAT1");
            Directory.CreateDirectory(deckDmi);
            Directory.CreateDirectory(deckBat);
            File.WriteAllText(Path.Combine(deckDmi, "product_name"), "Jupiter\n");
            File.WriteAllText(Path.Combine(deckBat, "type"), "Battery\n");
            File.WriteAllText(Path.Combine(deckBat, "capacity"), "75\n");
            File.WriteAllText(Path.Combine(deckBat, "status"), "Discharging\n");
            File.WriteAllText(Path.Combine(deckBat, "voltage_now"), "7700000\n");
            File.WriteAllText(Path.Combine(deckBat, "voltage_min_design"), "7700000\n");
            File.WriteAllText(Path.Combine(deckBat, "current_now"), "-2000000\n");
            File.WriteAllText(Path.Combine(deckBat, "charge_now"), "3900000\n");
            File.WriteAllText(Path.Combine(deckBat, "charge_full"), "5200000\n");
            File.WriteAllText(Path.Combine(deckBat, "charge_full_design"), "5313000\n");
            using var deckHh = new LinuxHandheldService(sysRootOverride: deckSys, configDirOverride: Path.Combine(tmp, "deck_cfg"));
            var deckSnap = deckHh.Poll();
            var sanCurve = LinuxHandheldService.Sanitize8PointCurve(new List<HandheldFanPoint> { new() { TempC = 50, Pct = 30 }, new() { TempC = 50, Pct = 40 } });
            bool strictlyInc = true;
            for (int ci = 1; ci < sanCurve.Count; ci++)
                if (sanCurve[ci].TempC <= sanCurve[ci - 1].TempC) strictlyInc = false;
            Assert(deckSnap.BatteryDrawW > 14.0 && deckSnap.EnergyFullWh > 38.0 && deckSnap.EstimatedMinutesRemaining > 60 && strictlyInc,
                $"Steam Deck charge_now battery ({deckSnap.BatteryDrawW}W, {deckSnap.EnergyFullWh}Wh, {deckSnap.EstimatedMinutesRemaining}m) & strictly increasing EC fan curve verified");

            // 10l. Linux XDG autostart (~/.config/autostart/electron.desktop) enable/check/disable parity
            string autoDir = Path.Combine(tmp, "xdg_autostart");
            var autoOn = LinuxAutoStartService.SetEnabled(true, "/home/user/.local/share/electron/Electron", autoDir);
            string autoDesktop = File.ReadAllText(LinuxAutoStartService.GetDesktopFilePath(autoDir));
            var autoOff = LinuxAutoStartService.SetEnabled(false, null, autoDir);
            Assert(autoOn.Ok && autoDesktop.Contains("X-GNOME-Autostart-enabled=true") && autoDesktop.Contains("StartupWMClass=Electron") &&
                   autoOff.Ok && !LinuxAutoStartService.IsEnabled(autoDir) &&
                   LinuxUpdateCheckService.ParseTagFromRedirectUrl("https://github.com/zach850/Electron/releases/tag/v2.3.2") == "v2.3.2",
                "LinuxAutoStartService & rate-limit-free LinuxUpdateCheckService redirect parser verified");

            // 10m. Linux LSFG 4.0 Perf Mode guard & Cloud / Browser Tuning parity
            lxLsfg.ApplyPreset("off");
            lxLsfg.UpdateSettings(model: "lsfg-3.1", performanceMode: true, hdrMode: true, flowScalePct: 100);
            var lxSt31 = lxLsfg.GetStatus();
            lxLsfg.UpdateSettings(model: "lsfg-4.0");
            var lxSt40 = lxLsfg.GetStatus();
            var lxCloudOff = lxLsfg.ApplyCloudBrowserTuning(enableActive: false);
            var lxStCloudOff = lxLsfg.GetStatus();
            lxLsfg.UpdateSettings(flowScalePct: 90);
            var lxCloudOn = lxLsfg.ApplyCloudBrowserTuning(enableActive: true, preserveUserTuning: true);
            var lxStCloudOn = lxLsfg.GetStatus();
            lxLsfg.ApplyPreset("off");
            v17Store.Settings.LsfgCloudBrowserTuning = true;
            v17Store.Settings.LsfgPreferredMultiplier = 3;
            v17Store.Save();
            var lxCloud3x = lxLsfg.ApplyCloudBrowserTuning(enableActive: true, preserveUserTuning: true, activeMultiplier: 3);
            int lxCloud3xMult = lxLsfg.GetStatus().Multiplier;
            lxLsfg.ApplyPreset("off");
            var lxReloadedCloud = new LinuxSettingsStore(v17CfgDir).Settings;
            Assert(lxSt31.PerformanceMode && lxSt31.Multiplier == 1 &&
                   lxSt40.Model == "lsfg-4.0" && !lxSt40.PerformanceMode && lxSt40.Multiplier == 1 &&
                   lxCloudOff.Ok && lxStCloudOff.Multiplier == 1 && lxStCloudOff.FlowScalePct == 75 &&
                   !lxStCloudOff.PerformanceMode && lxStCloudOff.HdrMode && lxStCloudOff.PacingMode == "vsync" &&
                   lxCloudOn.Ok && lxStCloudOn.Multiplier == 2 && lxStCloudOn.FlowScalePct == 90 && lxStCloudOn.HdrMode &&
                   lxCloud3x.Ok && lxCloud3xMult == 3 &&
                   lxReloadedCloud.LsfgCloudBrowserTuning && lxReloadedCloud.LsfgPreferredMultiplier == 3,
                "LinuxLsfgService clears 3.1-only Perf Mode on LSFG 4.0, applies Cloud/Browser tuning & respects preferred multiplier");

            Console.WriteLine($"\n=== RESULT: {passed} PASSED, {failed} FAILED ===");
            return failed == 0 ? 0 : 1;
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }
}
