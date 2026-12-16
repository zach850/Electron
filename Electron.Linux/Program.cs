using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        return 0;
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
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
            File.WriteAllText(Path.Combine(amdDev, "gpu_busy_percent"), "87\n");
            File.WriteAllText(Path.Combine(amdDev, "mem_info_vram_used"), (8192L * 1024 * 1024).ToString());
            File.WriteAllText(Path.Combine(amdDev, "mem_info_vram_total"), (20480L * 1024 * 1024).ToString());
            File.WriteAllText(Path.Combine(amdDev, "pp_dpm_sclk"), "0: 500Mhz\n1: 2450Mhz *\n");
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
            using var gpu = new LinuxGpuService(cpu, drmRootOverride: drmRoot);
            var snap = gpu.Poll();
            Assert(gpu.Vendor == "AMD", $"Multi-GPU DRM prefers discrete AMD over Intel iGPU (Vendor={gpu.Vendor})");
            Assert(snap.GpuLoadPercent == 87 && snap.TempC == 64 && Math.Abs(snap.HotspotTempC - 78.0) < 0.1,
                $"DRM telemetry accurate (Load={snap.GpuLoadPercent}% Temp={snap.TempC}C HS={snap.HotspotTempC}C)");
            Assert(snap.CoreClockMhz == 2450 && snap.VramUsedMb == 8192 && snap.VramTotalMb == 20480,
                $"DRM clocks & VRAM accurate ({snap.CoreClockMhz} MHz, {snap.VramUsedMb}/{snap.VramTotalMb} MB)");
            Assert(Math.Abs(snap.PowerDrawW - 248.5) < 0.2 && gpu.PowerDefaultW == 300 && gpu.PowerMaxW == 345,
                $"DRM power limits accurate ({snap.PowerDrawW}W / Def {gpu.PowerDefaultW}W / Max {gpu.PowerMaxW}W)");
            Assert(gpu.IsAmdOverdriveEnabled && snap.FanPercent == 60 && Math.Abs(snap.VoltageMv - 1025) < 0.1,
                $"DRM overdrive, fan % ({snap.FanPercent}%) & voltage ({snap.VoltageMv}mV) parsed");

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
            var mhApply = mh.ApplyConfig(new MangoHudSettings { Position = "top-left", ExpandedCard = false, OpacityPct = 80, ToggleKey = "F9" });
            string mhText = File.ReadAllText(mhPath);
            Assert(mhApply.Ok && mh.HasBackup && mhText.Contains("position=top-left") && mhText.Contains("horizontal") && mhText.Contains("fps_metrics=avg,0.01,0.001") && mhText.Contains("toggle_hud=F9"),
                "MangoHud 1-line bar config (with 1% & 0.1% Lows) written with automatic backup");
            var mhExp = mh.ApplyConfig(new MangoHudSettings { Position = "top-right", ExpandedCard = true, ShowFrameGraph = true, OpacityPct = 90, ToggleKey = "F9" });
            string mhExpText = File.ReadAllText(mhPath);
            Assert(mhExp.Ok && mhExpText.Contains("present_mode") && mhExpText.Contains("frame_timing=1"),
                "MangoHud expanded card includes present_mode & frame_timing graph");
            var mhRest = mh.RestoreBackup();
            Assert(mhRest.Ok && File.ReadAllText(mhPath).Contains("# user original config"),
                "MangoHud 1-click backup restore verified");

            // 4. Steam + Anti-Cheat + Upscaler + Proton UE5 GameUserSettings.ini test
            string fakeHome = Path.Combine(tmp, "home");
            string steamApps = Path.Combine(fakeHome, ".local", "share", "Steam", "steamapps");
            string game1 = Path.Combine(steamApps, "common", "Cyberpunk 2077");
            string game2 = Path.Combine(steamApps, "common", "Apex Legends");
            string ueIniDir = Path.Combine(steamApps, "compatdata", "1091500", "pfx", "drive_c", "users", "steamuser", "AppData", "Local", "CPGame", "Saved", "Config", "WindowsNoEditor");
            Directory.CreateDirectory(game1);
            Directory.CreateDirectory(game2);
            Directory.CreateDirectory(ueIniDir);

            File.WriteAllText(Path.Combine(steamApps, "appmanifest_1091500.acf"), "\"AppState\" { \"appid\" \"1091500\" \"name\" \"Cyberpunk 2077\" \"installdir\" \"Cyberpunk 2077\" }");
            File.WriteAllText(Path.Combine(steamApps, "appmanifest_1172470.acf"), "\"AppState\" { \"appid\" \"1172470\" \"name\" \"Apex Legends\" \"installdir\" \"Apex Legends\" }");
            File.WriteAllText(Path.Combine(game1, "nvngx_dlss.dll"), "stub");
            File.WriteAllText(Path.Combine(game2, "EasyAntiCheat_EOS.exe"), "stub");
            string ueIni = Path.Combine(ueIniDir, "GameUserSettings.ini");
            File.WriteAllText(ueIni, "[ScalabilityGroups]\nsg.ShadowQuality=3\nsg.FoliageQuality=3\n");

            var scanner = new LinuxGameScannerService();
            var (games, ues) = scanner.ScanAll(fakeHome);
            Assert(games.Count == 2, $"Steam scanner found {games.Count} games");
            var cp = games.FirstOrDefault(g => g.Name == "Cyberpunk 2077");
            var apex = games.FirstOrDefault(g => g.Name == "Apex Legends");
            Assert(cp != null && cp.ModSafe && cp.Upscalers.Contains("DLSS"), "Mod-safe game + DLSS detected");
            Assert(apex != null && !apex.ModSafe, "Anti-cheat game flagged Read-Only");
            Assert(ues.Count == 1, "Proton UE GameUserSettings.ini discovered inside compatdata");
            var ueApply = scanner.ApplyUePreset(ues[0], "max-fps");
            Assert(ueApply.Ok && File.ReadAllText(ueIni).Contains("sg.ShadowQuality=0"), "Proton UE Max FPS preset applied with backup");
            var ueRest = scanner.RestoreUeBackup(ues[0]);
            Assert(ueRest.Ok && File.ReadAllText(ueIni).Contains("sg.ShadowQuality=3"), "Proton UE backup restored cleanly");

            // 5. Linux Health Audit test
            var health = new LinuxHealthAuditService(gpu).RunAudit();
            Assert(health.Score >= 0 && health.Score <= 100 && health.Items.Count >= 4,
                $"Linux Health Audit ran cleanly (Score={health.Score}, Items={health.Items.Count})");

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
            pg.SetAssignedProfileId(cp!, "custom-deleted-id");
            Assert(pg.GetAssignedProfileId(cp!) == "stock", "Orphaned deleted custom profile safely falls back to Stock");
            pg.SetAssignedProfileId(cp!, "stock"); // clean up store

            Console.WriteLine($"\n=== RESULT: {passed} PASSED, {failed} FAILED ===");
            return failed == 0 ? 0 : 1;
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }
}
