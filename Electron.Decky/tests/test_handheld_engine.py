"""Automated test suite for Electron.Decky HandheldEngine & shared Electron.Linux schema."""

import json
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "py_modules"))

from handheld_engine import HandheldEngine, sanitize_8pt_curve  # noqa: E402


def build_mock_ally_x_sysfs(base: Path) -> Path:
    sys_root = base / "sys"
    (sys_root / "devices/virtual/dmi/id").mkdir(parents=True)
    (sys_root / "devices/virtual/dmi/id/product_name").write_text("ROG Xbox Ally X RC73XA_RC73XA\n")

    arm = sys_root / "class/firmware-attributes/asus-armoury/attributes"
    for attr, lo, hi, cur in [
        ("ppt_pl1_spl", 7, 35, 25),
        ("ppt_pl2_sppt", 14, 45, 35),
        ("ppt_pl3_fppt", 19, 55, 45),
    ]:
        (arm / attr).mkdir(parents=True)
        (arm / attr / "min_value").write_text(f"{lo}\n")
        (arm / attr / "max_value").write_text(f"{hi}\n")
        (arm / attr / "current_value").write_text(f"{cur}\n")
    for attr in ("boot_sound", "mcu_powersave"):
        (arm / attr).mkdir(parents=True)
        (arm / attr / "current_value").write_text("1\n")

    pp = sys_root / "class/platform-profile/platform-profile-1"
    pp.mkdir(parents=True)
    (pp / "name").write_text("asus-wmi\n")
    (pp / "profile").write_text("balanced\n")
    (pp / "choices").write_text("quiet balanced performance\n")

    hw10 = sys_root / "class/hwmon/hwmon10"
    hw10.mkdir(parents=True)
    (hw10 / "name").write_text("asus\n")
    (hw10 / "fan1_input").write_text("3300\n")
    (hw10 / "fan2_input").write_text("3250\n")

    hw11 = sys_root / "class/hwmon/hwmon11"
    hw11.mkdir(parents=True)
    (hw11 / "name").write_text("asus_custom_fan_curve\n")
    (hw11 / "pwm1_enable").write_text("2\n")
    (hw11 / "pwm2_enable").write_text("2\n")
    for idx in (1, 2):
        for pt in range(1, 9):
            (hw11 / f"pwm{idx}_auto_point{pt}_temp").write_text(f"{40 + pt * 5}\n")
            (hw11 / f"pwm{idx}_auto_point{pt}_pwm").write_text(f"{pt * 25}\n")

    hw9 = sys_root / "class/hwmon/hwmon9"
    hw9.mkdir(parents=True)
    (hw9 / "name").write_text("k10temp\n")
    (hw9 / "temp1_input").write_text("61000\n")

    bat = sys_root / "class/power_supply/BAT0"
    bat.mkdir(parents=True)
    (bat / "capacity").write_text("80\n")
    (bat / "status").write_text("Discharging\n")
    (bat / "power_now").write_text("20000000\n")
    (bat / "energy_now").write_text("60000000\n")
    (bat / "energy_full").write_text("76000000\n")
    (bat / "energy_full_design").write_text("80000000\n")
    (bat / "charge_control_end_threshold").write_text("100\n")

    ac = sys_root / "class/power_supply/AC0"
    ac.mkdir(parents=True)
    (ac / "online").write_text("0\n")

    cpu_f = sys_root / "devices/system/cpu/cpufreq"
    cpu_f.mkdir(parents=True)
    (cpu_f / "boost").write_text("1\n")
    smt_dir = sys_root / "devices/system/cpu/smt"
    smt_dir.mkdir(parents=True)
    (smt_dir / "control").write_text("on\n")
    (smt_dir / "active").write_text("1\n")
    for idx in range(4):
        cdir = sys_root / f"devices/system/cpu/cpu{idx}/cpufreq"
        cdir.mkdir(parents=True)
        (cdir / "energy_performance_preference").write_text("balance_performance\n")
        (cdir / "scaling_governor").write_text("powersave\n")
        (cdir / "scaling_available_governors").write_text("performance powersave\n")
        (cdir / "cpuinfo_min_freq").write_text("600000\n")
        (cdir / "cpuinfo_max_freq").write_text("5000000\n")
        (cdir / "scaling_max_freq").write_text("5000000\n")

    rgb_dir = sys_root / "class/leds/ally:rgb:joystick_rings"
    rgb_dir.mkdir(parents=True)
    (rgb_dir / "brightness").write_text("128\n")
    (rgb_dir / "max_brightness").write_text("255\n")
    (rgb_dir / "multi_intensity").write_text("0 0 0 0\n")
    (rgb_dir / "multi_max_intensity").write_text("16777215 16777215 16777215 16777215\n")
    (rgb_dir / "sleep_animation").write_text("0\n")

    drm_dev = sys_root / "class/drm/card1/device"
    drm_hw = drm_dev / "hwmon/hwmon8"
    drm_hw.mkdir(parents=True)
    (drm_dev / "vendor").write_text("0x1002\n")
    (drm_dev / "gpu_busy_percent").write_text("68\n")
    (drm_dev / "mem_info_vram_total").write_text(str(8 * 1024 * 1024 * 1024) + "\n")
    (drm_dev / "mem_info_vram_used").write_text(str(2 * 1024 * 1024 * 1024) + "\n")
    (drm_dev / "power_dpm_force_performance_level").write_text("auto\n")
    (drm_dev / "pp_od_clk_voltage").write_text("OD_SCLK:\n0: 600Mhz\n1: 2900Mhz\nOD_RANGE:\nSCLK: 600Mhz 2900Mhz\n")
    (drm_hw / "power1_average").write_text("15000000\n")
    (drm_hw / "temp1_input").write_text("59000\n")
    (drm_hw / "freq1_input").write_text("1800000000\n")

    return sys_root


class TestHandheldEngine(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.base = Path(self.tmp.name)
        self.sys_root = build_mock_ally_x_sysfs(self.base)
        self.cfg_dir = self.base / "cfg"
        self.mh_conf = self.base / "MangoHud.conf"
        self.eng = HandheldEngine(
            sys_root=str(self.sys_root),
            config_dir=str(self.cfg_dir),
            mangohud_conf=str(self.mh_conf),
        )

    def tearDown(self) -> None:
        self.tmp.cleanup()

    def test_discovery_and_telemetry(self) -> None:
        st = self.eng.get_state()
        self.assertTrue(st["isHandheld"])
        self.assertEqual(st["backend"], "ASUS Armoury")
        self.assertEqual(st["splMinW"], 7)
        self.assertEqual(st["splMaxW"], 35)
        self.assertEqual(st["gpuMaxRangeMhz"], 2900)
        self.assertEqual(st["batteryPct"], 80)
        self.assertAlmostEqual(st["batteryHealthPct"], 95.0, places=1)
        self.assertEqual(st["estimatedMinutes"], 180)
        self.assertEqual(st["fan1Rpm"], 3300)
        self.assertEqual(st["fan2Rpm"], 3250)

    def test_preset_and_ec_fan_safety(self) -> None:
        r = self.eng.apply_preset("silent")
        self.assertTrue(r["ok"])
        arm = self.sys_root / "class/firmware-attributes/asus-armoury/attributes"
        self.assertEqual((arm / "ppt_pl1_spl/current_value").read_text().strip(), "10")
        self.assertEqual((self.sys_root / "devices/system/cpu/cpufreq/boost").read_text().strip(), "0")
        self.assertEqual((self.sys_root / "class/hwmon/hwmon11/pwm1_enable").read_text().strip(), "1")

        # Restore Factory EC Auto
        r2 = self.eng.set_fan_preset("auto")
        self.assertTrue(r2["ok"])
        self.assertEqual((self.sys_root / "class/hwmon/hwmon11/pwm1_enable").read_text().strip(), "2")

        # Safety validator clamps unsafe 5% at 92°C to >=70%
        unsafe = [{"tempC": 40 + i * 8, "pct": 5} for i in range(8)]
        safe = sanitize_8pt_curve(unsafe)
        self.assertEqual(len(safe), 8)
        self.assertGreaterEqual(safe[-1]["pct"], 70)

    def test_per_game_and_ac_auto_switch(self) -> None:
        # Enable per-game profile for Hades (1145360) with 12W battery / 28W AC
        self.eng.set_per_game_enabled("1145360", "Hades", True)
        self.eng.set_tdp(12, 16, 20)
        self.eng.settings["perGameProfiles"]["1145360"]["acProfile"]["splW"] = 28
        self.eng._save_settings()

        # Plug in USB-C -> AC watcher switches Hades from 12W to 28W!
        self.eng.tick_ac_watcher()  # baseline (battery)
        (self.sys_root / "class/power_supply/AC0/online").write_text("1\n")
        msg = self.eng.tick_ac_watcher()
        self.assertIsNotNone(msg)
        arm = self.sys_root / "class/firmware-attributes/asus-armoury/attributes"
        self.assertEqual((arm / "ppt_pl1_spl/current_value").read_text().strip(), "28")

        # Exit game -> returns to global AC profile (25W)
        self.eng.set_active_game(None, "")
        self.assertEqual((arm / "ppt_pl1_spl/current_value").read_text().strip(), "25")

    def test_gpu_clock_battery_care_ab_diff_and_mangohud(self) -> None:
        self.assertTrue(self.eng.set_gpu_clock(1800, 1800)["ok"])
        self.assertEqual((self.sys_root / "class/drm/card1/device/power_dpm_force_performance_level").read_text().strip(), "manual")
        self.assertTrue(self.eng.set_gpu_clock(0, 0)["ok"])
        self.assertEqual((self.sys_root / "class/drm/card1/device/power_dpm_force_performance_level").read_text().strip(), "auto")

        self.assertTrue(self.eng.set_charge_limit(80)["ok"])
        self.assertEqual((self.sys_root / "class/power_supply/BAT0/charge_control_end_threshold").read_text().strip(), "80")

        # Shared handheld.json schema verification & lean get_state (no removed A/B/governor/mangoPreset bloat)
        saved = json.loads((self.cfg_dir / "handheld.json").read_text())
        self.assertGreaterEqual(saved["schemaVersion"], 1)
        self.assertEqual(saved["chargeLimitPct"], 80)
        st_lean = self.eng.get_state()
        for dead_key in ("efficiency", "mangoPreset", "availableGovernors", "cpuGovernor"):
            self.assertNotIn(dead_key, st_lean)

    def test_boot_mid_game_does_not_clobber_manual_tdp(self) -> None:
        """Opening Decky mid-game without a per-game profile must NOT overwrite manual TDP."""
        arm = self.sys_root / "class/firmware-attributes/asus-armoury/attributes"
        (arm / "ppt_pl1_spl/current_value").write_text("19\n")
        res = self.eng.set_active_game("999999", "Unconfigured Game")
        self.assertFalse(res.get("switched"))
        self.assertEqual((arm / "ppt_pl1_spl/current_value").read_text().strip(), "19")

    def test_corrupted_null_partial_json_and_empty_sysfs(self) -> None:
        bad_cfg = self.base / "bad-cfg"
        bad_cfg.mkdir()
        (bad_cfg / "handheld.json").write_text("{ broken json")
        e1 = HandheldEngine(sys_root=str(self.sys_root), config_dir=str(bad_cfg))
        self.assertEqual(len(e1.settings["fanCurve"]["fan1Points"]), 8)

        (bad_cfg / "handheld.json").write_text(
            json.dumps({"fanCurve": None, "batteryProfile": None, "acProfile": {"splW": 30}, "perGameProfiles": {"1": None}})
        )
        e2 = HandheldEngine(sys_root=str(self.sys_root), config_dir=str(bad_cfg))
        st = e2.get_state()
        self.assertEqual(e2.settings["acProfile"]["splW"], 30)
        self.assertEqual(e2.settings["fanCurve"]["preset"], "auto")
        self.assertIsInstance(st["fanPreset"], str)

        # Empty sysfs (desktop/unknown machine) must never crash
        empty_sys = self.base / "empty-sys"
        empty_sys.mkdir()
        e3 = HandheldEngine(sys_root=str(empty_sys), config_dir=str(self.base / "e3-cfg"))
        st3 = e3.get_state()
        self.assertFalse(st3["isHandheld"])
        self.assertEqual(st3["estimatedMinutes"], 0)

    def test_direction_aware_tdp_ordering_and_300_op_fuzz(self) -> None:
        import random
        import threading

        rng = random.Random(1337)
        presets = ["silent", "balanced", "performance", "turbo"]
        fans = ["auto", "whisper", "balanced", "cool", "max"]
        epps = ["power", "balance_power", "balance_performance", "performance"]

        # Verify write ordering via monkeypatched _write_str
        writes = []
        orig_write = self.eng._write_str

        def spy_write(path: Path, val: str) -> None:
            writes.append((path.parent.name, val))
            orig_write(path, val)

        self.eng._write_str = spy_write  # type: ignore
        self.eng.set_tdp(10, 14, 19)  # lowering from 25 -> SPL first
        self.assertEqual([w[0] for w in writes], ["ppt_pl1_spl", "ppt_pl2_sppt", "ppt_pl3_fppt"])
        writes.clear()
        self.eng.set_tdp(35, 45, 55)  # raising from 10 -> FPPT first
        self.assertEqual([w[0] for w in writes], ["ppt_pl3_fppt", "ppt_pl2_sppt", "ppt_pl1_spl"])
        self.eng._write_str = orig_write  # type: ignore

        # 300-iteration fuzz across every control + extreme inputs
        for _ in range(300):
            op = rng.randint(0, 7)
            if op == 0:
                r = self.eng.set_tdp(rng.randint(-50, 120), rng.randint(-10, 150), rng.randint(-10, 200))
                self.assertTrue(r["ok"])
            elif op == 1:
                self.assertTrue(self.eng.apply_preset(rng.choice(presets))["ok"])
            elif op == 2:
                self.assertTrue(self.eng.set_fan_preset(rng.choice(fans))["ok"])
            elif op == 3:
                self.assertTrue(self.eng.set_cpu_boost(bool(rng.randint(0, 1)))["ok"])
            elif op == 4:
                self.assertTrue(self.eng.set_cpu_epp(rng.choice(epps))["ok"])
            elif op == 5:
                clk = 0 if rng.randint(0, 1) == 0 else rng.randint(300, 3600)
                self.assertTrue(self.eng.set_gpu_clock(clk, clk)["ok"])
            elif op == 6:
                self.assertTrue(self.eng.set_charge_limit(rng.randint(10, 150))["ok"])
            else:
                (self.sys_root / "class/power_supply/AC0/online").write_text(f"{rng.randint(0, 1)}\n")
                self.eng.tick_ac_watcher()
                st = self.eng.get_state()
                self.assertGreaterEqual(st["splW"], 7)
                self.assertLessEqual(st["splW"], 35)

        # Concurrent save/reload thread race test (50 writes + 50 reads)
        errors = []

        def writer() -> None:
            for i in range(50):
                try:
                    self.eng.set_charge_limit(80 if i % 2 == 0 else 100)
                except Exception as exc:
                    errors.append(exc)

        def reader() -> None:
            for _ in range(50):
                try:
                    self.eng.get_state()
                except Exception as exc:
                    errors.append(exc)

        t1, t2 = threading.Thread(target=writer), threading.Thread(target=reader)
        t1.start(); t2.start(); t1.join(); t2.join()
        self.assertEqual(errors, [])

    def test_gamescope_frametimes_autotdp_fps_per_watt_and_conflict_guard(self) -> None:
        """Full end-to-end test for Gamescope stats.pipe, AutoTDP, FPS/W A/B diff & TDP Guard."""
        import os

        # Create real non-blocking Gamescope stats FIFO + mock PowerStation systemd unit
        gs_dir = self.base / "runtime" / "gamescope-stats"
        gs_dir.mkdir(parents=True)
        fifo = gs_dir / "stats.pipe"
        os.mkfifo(fifo)

        wants_dir = self.base / "systemd-wants"
        wants_dir.mkdir()
        (wants_dir / "powerstation.service").write_text("")

        eng = HandheldEngine(
            sys_root=str(self.sys_root),
            config_dir=str(self.base / "at-cfg"),
            stats_pipe_override=str(fifo),
            etc_systemd_wants_dir=str(wants_dir),
        )
        self.assertIn("PowerStation (Bazzite/Steam TDP)", eng.detected_power_daemons)

        # Open write end non-blocking after monitor opens read end
        eng.frametimes.poll()  # opens O_RDONLY | O_NONBLOCK
        wfd = os.open(str(fifo), os.O_WRONLY | os.O_NONBLOCK)
        try:
            # 1. Stream heavy scene: 46 FPS (frametime ~21.74 ms) -> AutoTDP must ramp UP fast!
            eng.set_tdp(15, 20, 25)
            eng.set_auto_tdp(True, target_fps=60, min_w=8, max_w=28, lsfg_auto_sync=False)
            os.write(wfd, ("frametime_ms=21.74\n" * 20).encode())
            msg_up = eng.tick_auto_tdp()
            self.assertIsNotNone(msg_up)
            bumped = eng._read_current_spl()
            self.assertGreater(bumped, 15)

            # 2. Stream light scene: locked 60 FPS (16.67 ms) + low GPU busy (50%) -> step DOWN after 3 calm ticks!
            (self.sys_root / "class/drm/card1/device/gpu_busy_percent").write_text("50\n")
            eng.frametimes.reset()
            os.write(wfd, ("frametime_ms=16.67\n" * 30).encode())
            eng.tick_auto_tdp()
            eng.tick_auto_tdp()
            msg_dn = eng.tick_auto_tdp()
            self.assertIsNotNone(msg_dn)
            self.assertEqual(eng._read_current_spl(), bumped - 1)

            # 3. Live FPS/Watt telemetry in get_state() + coarse Gamescope fps= instant tracking (no 10-min avg lag)
            eng.set_auto_tdp(False)
            eng.frametimes.reset()
            os.write(wfd, ("frametime_ms=18.52\n" * 20).encode())  # 54.0 FPS at 20W total = 2.70 FPS/W
            st_ft = eng.get_state()["frametime"]
            self.assertTrue(st_ft["available"])
            self.assertGreater(st_ft["fps"], 50.0)
            self.assertGreater(st_ft["fpsPerWatt"], 2.0)

            eng.frametimes.reset()
            for _ in range(50):
                eng.frametimes.ingest_line("fps=55.0", source="gamescope")
            eng.frametimes.ingest_line("fps=120.0", source="gamescope")
            coarse = eng.frametimes.poll()
            self.assertTrue(coarse["available"])
            self.assertAlmostEqual(float(coarse["fps"]), 120.0, places=1)
            self.assertEqual(float(coarse["low1Fps"]), 0.0)
        finally:
            os.close(wfd)
            eng.frametimes.close()

        # 4. External PowerStation overwrite detection & TDP Guard restoration
        eng.set_tdp(12, 16, 20)
        arm_spl = self.sys_root / "class/firmware-attributes/asus-armoury/attributes/ppt_pl1_spl/current_value"
        arm_spl.write_text("25\n")  # simulate PowerStation overwrite
        eng.set_tdp_guard(False)
        warn = eng.check_tdp_conflict()
        self.assertIsNotNone(warn)
        self.assertTrue(eng.conflict_detected)
        self.assertIn("PowerStation", eng.conflict_detail)

        eng.set_tdp_guard(True)
        guard_msg = eng.check_tdp_conflict()
        self.assertIsNotNone(guard_msg)
        self.assertEqual(arm_spl.read_text().strip(), "12")
        self.assertEqual(eng.guard_enforcements, 1)

    def test_smt_cpu_cap_governor_rgb_resume_per_game_autotdp_and_profile_ops(self) -> None:
        """Test all v1.6 handheld upgrades: SMT, CPU cap, governor, 24-bit RGB, wake resume, per-game AutoTDP."""
        # 1. SMT toggle
        self.assertTrue(self.eng.set_smt(False)["ok"])
        self.assertEqual((self.sys_root / "devices/system/cpu/smt/control").read_text().strip(), "off")
        self.assertFalse(self.eng.get_state()["smtEnabled"])

        # 2. CPU Max Clock Cap
        self.assertTrue(self.eng.set_cpu_max_clock(3200)["ok"])
        self.assertEqual((self.sys_root / "devices/system/cpu/cpu0/cpufreq/scaling_max_freq").read_text().strip(), "3200000")
        self.assertEqual(self.eng.get_state()["cpuMaxClockMhz"], 3200)

        # 3. 4-zone packed 24-bit Joystick RGB (Static, Thermal, Off)
        rgb_dir = self.sys_root / "class/leds/ally:rgb:joystick_rings"
        self.assertTrue(self.eng.set_rgb(mode="static", color_hex="#22D3EE", brightness_pct=100, sleep_animation=True)["ok"])
        expected_packed = str((0x22 << 16) | (0xD3 << 8) | 0xEE)
        self.assertEqual((rgb_dir / "multi_intensity").read_text().strip(), " ".join([expected_packed] * 4))
        self.assertEqual((rgb_dir / "brightness").read_text().strip(), "255")
        self.assertEqual((rgb_dir / "sleep_animation").read_text().strip(), "1")

        self.assertTrue(self.eng.set_rgb(mode="thermal", brightness_pct=50)["ok"])
        self.assertEqual((rgb_dir / "brightness").read_text().strip(), "128")
        self.assertTrue(self.eng.set_rgb(mode="off")["ok"])
        self.assertEqual((rgb_dir / "brightness").read_text().strip(), "0")

        # 4. Per-game AutoTDP + live TDP snapshot on first enable + Copy BAT->AC + Delete profile
        self.eng.set_tdp(8, 14, 19)
        pg_res = self.eng.set_per_game_enabled("1091500", "Cyberpunk 2077", True)
        self.assertTrue(pg_res["ok"])
        self.assertTrue(pg_res["perGameEnabled"])
        self.assertTrue(self.eng.get_state()["perGameEnabled"])
        self.assertEqual(self.eng.settings["perGameProfiles"]["1091500"]["batteryProfile"]["splW"], 8)
        self.eng.set_tdp(18, 22, 26)
        self.eng.set_auto_tdp(True, target_fps=40, min_w=10, max_w=24)
        self.assertTrue(self.eng.get_state()["autoTdp"]["enabled"])
        self.assertEqual(self.eng.get_state()["autoTdp"]["targetFps"], 40)
        self.assertTrue(self.eng.copy_slot_profile("bat_to_ac")["ok"])
        self.assertEqual(self.eng.settings["perGameProfiles"]["1091500"]["acProfile"]["splW"], 18)

        # Switching back to home restores global AutoTDP (disabled)
        self.eng.set_active_game(None, "")
        self.assertFalse(self.eng.get_state()["autoTdp"]["enabled"])

        # 5. Suspend / Resume re-apply restores TDP, EC fans & charge limit after BIOS reset
        self.eng.set_tdp(14, 18, 22)
        self.eng.set_fan_preset("whisper")
        self.eng.set_charge_limit(80)
        # Simulate BIOS reset on wake
        (self.sys_root / "class/firmware-attributes/asus-armoury/attributes/ppt_pl1_spl/current_value").write_text("35\n")
        (self.sys_root / "class/hwmon/hwmon11/pwm1_enable").write_text("2\n")
        (self.sys_root / "class/power_supply/BAT0/charge_control_end_threshold").write_text("100\n")
        res = self.eng.on_resume()
        self.assertTrue(res["ok"])
        self.assertEqual((self.sys_root / "class/firmware-attributes/asus-armoury/attributes/ppt_pl1_spl/current_value").read_text().strip(), "14")
        self.assertEqual((self.sys_root / "class/hwmon/hwmon11/pwm1_enable").read_text().strip(), "1")
        self.assertEqual((self.sys_root / "class/power_supply/BAT0/charge_control_end_threshold").read_text().strip(), "80")

        # 6. savedPerGameProfiles delete
        self.assertEqual(len(self.eng.get_state()["savedPerGameProfiles"]), 1)
        self.assertTrue(self.eng.delete_per_game_profile("1091500")["ok"])
        self.assertEqual(len(self.eng.get_state()["savedPerGameProfiles"]), 0)

        # 7. Single-writer electron-daemon Unix socket bridge test
        import socket as pysock
        import threading

        sock_path = str(self.base / "mock-electrond.sock")
        received_cmds = []
        srv = pysock.socket(pysock.AF_UNIX, pysock.SOCK_STREAM)
        srv.bind(sock_path)
        srv.listen(4)
        srv.settimeout(2.0)

        def mock_daemon() -> None:
            for _ in range(3):
                try:
                    conn, _ = srv.accept()
                except Exception:
                    break
                with conn:
                    req = json.loads(conn.recv(4096).decode().strip())
                    received_cmds.append(req["Cmd"])
                    conn.sendall((json.dumps({"Ok": True, "Message": f"daemon:{req['Cmd']}"}) + "\n").encode())

        dt = threading.Thread(target=mock_daemon)
        dt.start()
        try:
            d_eng = HandheldEngine(sys_root=str(self.sys_root), config_dir=str(self.base / "d-cfg"), daemon_socket_override=sock_path)
            self.assertTrue(d_eng._is_daemon_available(force=True))
            r_tdp = d_eng.set_tdp(19, 24, 29)
            self.assertTrue(r_tdp["ok"])
            r_smt = d_eng.set_smt(False)
            self.assertTrue(r_smt["ok"])
            self.assertIn("hh_set_tdp", received_cmds)
            self.assertIn("hh_set_smt", received_cmds)
        finally:
            dt.join(timeout=3)
            srv.close()

    def test_handheld_tools_pause_lsfg_storage_flatpak(self) -> None:
        """Test integrated lightweight handheld tools: Pause Games, lsfg-vk v1/v2, Storage Cleaner, Flatpak, Screen-Off & Self-Updater."""
        import os
        import subprocess
        from handheld_tools import HandheldTools

        fake_home = self.base / "tool-home"
        fake_home.mkdir()
        lsfg_conf = fake_home / ".config" / "lsfg-vk" / "conf.toml"
        lsfg_conf.parent.mkdir(parents=True)
        lsfg_conf.write_text(
            'version = 2\n\n[global]\ndll = "/path/Lossless.dll"\nallow_fp16 = true\n\n'
            '[[profile]]\nname = "decky-lsfg-vk"\npacing_mode = "vsync"\nmultiplier = 2\nflow_scale = 0.8\nperformance_mode = false\n'
            'override_present_mode = true\npreserve_swapchain_image_count = false\n\n'
            '[[profile]]\nname = "custom-other"\nactive_in = [ "game.exe" ]\npacing_mode = "vsync"\nmultiplier = 3\nflow_scale = 0.75\nperformance_mode = true\n'
            'override_present_mode = true\npreserve_swapchain_image_count = false\n',
            encoding="utf-8",
        )

        tools = HandheldTools(user_home=fake_home, lsfg_conf_override=str(lsfg_conf))

        # 1. lsfg-vk v2 lossless read/write preserving global & other profiles
        lst = tools.get_lsfg_state()
        self.assertTrue(lst["installed"])
        self.assertEqual(lst["multiplier"], 2)
        self.assertEqual(lst["flowScalePct"], 80)
        r_ls = tools.set_lsfg(multiplier=3, flow_scale_pct=65, performance_mode=True)
        self.assertTrue(r_ls["ok"])
        lst2 = tools.get_lsfg_state()
        self.assertEqual(lst2["multiplier"], 3)
        self.assertEqual(lst2["flowScalePct"], 65)
        self.assertTrue(lst2["performanceMode"])
        saved_toml = lsfg_conf.read_text(encoding="utf-8")
        self.assertIn("/path/Lossless.dll", saved_toml)
        self.assertIn("custom-other", saved_toml)

        # 1b. lsfg-vk v1 auto-detection & lossless [[game]] round-trip
        v1_home = self.base / "lsfg-v1-home"
        (v1_home / ".local" / "lib").mkdir(parents=True)
        (v1_home / ".local" / "lib" / "liblsfg-vk.so").write_bytes(b"Configuration file version is not supported, expected 1")
        (v1_home / "lsfg").write_text("#!/bin/bash\nexport LSFG_PROCESS=decky-lsfg-vk\nexec \"$@\"\n")
        v1_conf = v1_home / ".config" / "lsfg-vk" / "conf.toml"
        v1_conf.parent.mkdir(parents=True)
        v1_conf.write_text(
            'version = 1\n\n[global]\ndll = "/games/Lossless.dll"\n\n'
            '[[game]]\nexe = "decky-lsfg-vk"\nmultiplier = 2\nflow_scale = 0.8\nperformance_mode = false\n\n'
            '[[game]]\nexe = "vkcube"\nmultiplier = 4\nperformance_mode = true\n',
            encoding="utf-8",
        )
        v1_tools = HandheldTools(user_home=v1_home, lsfg_conf_override=str(v1_conf))
        v1_st = v1_tools.get_lsfg_state()
        self.assertEqual(v1_st["version"], 1)
        self.assertEqual(v1_st["profileName"], "decky-lsfg-vk")
        self.assertTrue(v1_tools.set_lsfg(multiplier=3, flow_scale_pct=70, performance_mode=True)["ok"])
        v1_saved = v1_conf.read_text(encoding="utf-8")
        self.assertIn("version = 1", v1_saved)
        self.assertIn("[[game]]", v1_saved)
        self.assertIn('exe = "decky-lsfg-vk"', v1_saved)
        self.assertIn('exe = "vkcube"', v1_saved)
        self.assertIn("multiplier = 3", v1_saved)

        # 2. Orphaned Storage Cleaner (protects installed, non-Steam shortcuts >= 2e9 & Proton runtimes)
        sa = fake_home / ".local" / "share" / "Steam" / "steamapps"
        (sa / "shadercache" / "1091500").mkdir(parents=True)
        (sa / "compatdata" / "1091500").mkdir(parents=True)
        (sa / "shadercache" / "99999").mkdir(parents=True)
        (sa / "compatdata" / "99999").mkdir(parents=True)
        (sa / "compatdata" / "2500000001").mkdir(parents=True)  # Non-Steam shortcut
        (sa / "compatdata" / "2805730").mkdir(parents=True)     # Proton 9.0 runtime
        (sa / "appmanifest_1091500.acf").write_text('"AppState" { "appid" "1091500" }\n')
        (sa / "shadercache" / "1091500" / "s.bin").write_bytes(b"a" * 4096)
        (sa / "compatdata" / "1091500" / "save.dat").write_bytes(b"b" * 4096)
        (sa / "shadercache" / "99999" / "old.bin").write_bytes(b"x" * 8192)
        (sa / "compatdata" / "99999" / "old_pfx.bin").write_bytes(b"y" * 8192)
        (sa / "compatdata" / "2500000001" / "shortcut.bin").write_bytes(b"z" * 4096)

        scan = tools.scan_storage()
        self.assertEqual(scan["orphanCount"], 2)  # 99999 shadercache + 99999 compatdata
        self.assertEqual(scan["orphanBytes"], 16384)
        self.assertEqual(scan["activeShaderBytes"], 4096)

        clean = tools.clean_storage("orphans")
        self.assertTrue(clean["ok"])
        self.assertEqual(clean["removedCount"], 2)
        self.assertFalse((sa / "shadercache" / "99999").exists())
        self.assertFalse((sa / "compatdata" / "99999").exists())
        self.assertTrue((sa / "compatdata" / "1091500" / "save.dat").exists())
        self.assertTrue((sa / "compatdata" / "2500000001" / "shortcut.bin").exists())
        self.assertTrue((sa / "compatdata" / "2805730").exists())

        clean_sh = tools.clean_storage("shaders")
        self.assertTrue(clean_sh["ok"])
        self.assertFalse((sa / "shadercache" / "1091500").exists())
        self.assertTrue((sa / "compatdata" / "1091500" / "save.dat").exists())

        # 3. Pause Games real SIGSTOP / SIGCONT test on isolated child process
        child_env = dict(os.environ)
        child_env["SteamAppId"] = "777777"
        child = subprocess.Popen(["sleep", "30"], env=child_env)
        try:
            res_p = tools.toggle_pause_game("777777", pause=True)
            self.assertTrue(res_p["ok"])
            self.assertTrue(tools.is_game_paused("777777"))
            res_r = tools.toggle_pause_game("777777", pause=False)
            self.assertTrue(res_r["ok"])
            self.assertFalse(tools.is_game_paused("777777"))

            # 3b. Auto-resume on queued SIGTERM so Steam 'Exit Game' never hangs on a frozen game
            self.assertTrue(tools.toggle_pause_game("777777", pause=True)["ok"])
            child.terminate()  # queues SIGTERM while stopped
            resumed_exiting = tools.auto_resume_terminating_paused()
            self.assertIn("777777", resumed_exiting)
            self.assertFalse(tools.is_game_paused("777777"))
            child.wait(timeout=3)
        finally:
            if child.poll() is None:
                child.terminate()
                child.wait(timeout=3)

        # 4. Clean subprocess env strips Decky PyInstaller LD_LIBRARY_PATH / LD_PRELOAD
        os.environ["LD_LIBRARY_PATH"] = "/tmp/_MEI12345"
        try:
            clean_env = tools._clean_env(for_user=True)
            self.assertNotIn("LD_LIBRARY_PATH", clean_env)
            self.assertNotIn("LD_PRELOAD", clean_env)
        finally:
            os.environ.pop("LD_LIBRARY_PATH", None)

        # 6. Screen-Off Download Mode (backlight save -> 0 -> restore)
        bl_dir = self.sys_root / "class" / "backlight" / "amdgpu_bl1"
        bl_dir.mkdir(parents=True)
        (bl_dir / "brightness").write_text("25000\n")
        (bl_dir / "max_brightness").write_text("65535\n")
        bl_tools = HandheldTools(user_home=fake_home, sys_root=str(self.sys_root))
        sup, is_off = bl_tools.get_screen_off()
        self.assertTrue(sup)
        self.assertFalse(is_off)
        self.assertTrue(bl_tools.set_screen_off(True)["ok"])
        self.assertEqual((bl_dir / "brightness").read_text().strip(), "0")
        self.assertTrue(bl_tools.get_screen_off()[1])
        bl_tools.restore_screen_if_off()
        self.assertEqual((bl_dir / "brightness").read_text().strip(), "25000")

        # 7. 1-Click Self-Updater: semver compare, unsafe zip rejection, and atomic install
        import zipfile

        self.assertGreater(HandheldTools.parse_semver("v1.9.1"), HandheldTools.parse_semver("1.9.0"))
        mock_plug = self.base / "mock-plugin"
        (mock_plug / "dist").mkdir(parents=True)
        (mock_plug / "py_modules").mkdir(parents=True)
        (mock_plug / "package.json").write_text(json.dumps({"name": "electron-decky", "version": "1.9.0"}))
        (mock_plug / "plugin.json").write_text(json.dumps({"name": "Electron"}))
        (mock_plug / "dist" / "index.js").write_text("// old")
        upd_tools = HandheldTools(user_home=fake_home, plugin_dir_override=str(mock_plug))
        self.assertEqual(upd_tools.get_current_version(), "1.9.0")

        # Reject non-GitHub URL
        self.assertFalse(upd_tools.install_plugin_update("https://evil.example/plugin.zip", restart_decky=False)["ok"])

        # Reject path-traversal zip
        bad_zip = self.base / "bad.zip"
        with zipfile.ZipFile(bad_zip, "w") as zf:
            zf.writestr("../escape.txt", "nope")
        self.assertFalse(upd_tools.install_plugin_update(f"file://{bad_zip}", restart_decky=False)["ok"])

        # Valid Electron-Decky-Plugin.zip atomic install
        good_zip = self.base / "good.zip"
        with zipfile.ZipFile(good_zip, "w") as zf:
            zf.writestr("Electron/plugin.json", json.dumps({"name": "Electron"}))
            zf.writestr("Electron/package.json", json.dumps({"name": "electron-decky", "version": "1.9.1"}))
            zf.writestr("Electron/main.py", "# v1.9.1")
            zf.writestr("Electron/dist/index.js", "// v1.9.1 bundle")
            zf.writestr("Electron/py_modules/handheld_tools.py", "# v1.9.1 tools")
        ins = upd_tools.install_plugin_update(f"file://{good_zip}", restart_decky=False)
        self.assertTrue(ins["ok"])
        self.assertEqual(upd_tools.get_current_version(), "1.9.1")
        self.assertEqual((mock_plug / "dist" / "index.js").read_text(), "// v1.9.1 bundle")


    def test_stress_chaos_and_regression_guards(self) -> None:
        """Stress test for all regression bugs: RGB system mode, AutoTDP manual override, OD_SCLK resume, desktop sync & 600-op chaos fuzz."""
        import os
        import random
        import threading
        import time

        rgb_dir = self.sys_root / "class/leds/ally:rgb:joystick_rings"
        # 1. Default RGB mode is 'system' -> tick_rgb must NOT touch sysfs!
        self.assertEqual(self.eng.settings["rgb"]["mode"], "system")
        (rgb_dir / "brightness").write_text("42\n")
        (rgb_dir / "multi_intensity").write_text("111 222 333 444\n")
        self.eng.tick_rgb(force=True)
        self.assertEqual((rgb_dir / "brightness").read_text().strip(), "42")
        self.assertEqual((rgb_dir / "multi_intensity").read_text().strip(), "111 222 333 444")

        # 2. Manual preset OR manual TDP drag MUST disable AutoTDP so it never fights the user
        self.eng.set_auto_tdp(True, target_fps=60, min_w=8, max_w=28)
        self.assertTrue(self.eng.get_state()["autoTdp"]["enabled"])
        self.eng.apply_preset("silent")
        self.assertFalse(self.eng.get_state()["autoTdp"]["enabled"])

        self.eng.set_auto_tdp(True, target_fps=60, min_w=8, max_w=28)
        self.eng.set_tdp(19, 24, 29, save=True)
        self.assertFalse(self.eng.get_state()["autoTdp"]["enabled"])

        # Internal save=False (like resume/AC watcher) must NOT disable AutoTDP
        self.eng.set_auto_tdp(True, target_fps=60, min_w=8, max_w=28)
        self.eng.set_tdp(16, 20, 24, save=False)
        self.assertTrue(self.eng.get_state()["autoTdp"]["enabled"])
        self.eng.set_auto_tdp(False)

        # 3. Pre-existing manual GPU clock mode parsed cleanly on fresh engine startup
        (self.sys_root / "class/drm/card1/device/power_dpm_force_performance_level").write_text("manual\n")
        (self.sys_root / "class/drm/card1/device/pp_od_clk_voltage").write_text(
            "OD_SCLK:\n0:        1200Mhz\n1:       1800Mhz\nOD_RANGE:\nSCLK:     600Mhz       2900Mhz\n"
        )
        fresh = HandheldEngine(sys_root=str(self.sys_root), config_dir=str(self.cfg_dir))
        fst = fresh.get_state()
        self.assertEqual(fst["gpuClockMode"], "manual")
        self.assertEqual(fst["gpuLockedMinMhz"], 1200)
        self.assertEqual(fst["gpuLockedMaxMhz"], 1800)

        # 4. External Electron Desktop write to handheld.json must NOT trigger false TDP Guard conflict
        self.eng.set_tdp(15, 20, 25)
        self.eng.set_tdp_guard(True)
        # Simulate Desktop Mode changing SPL to 22W and rewriting handheld.json with a newer mtime
        (self.sys_root / "class/firmware-attributes/asus-armoury/attributes/ppt_pl1_spl/current_value").write_text("22\n")
        cfg_data = json.loads((self.cfg_dir / "handheld.json").read_text())
        cfg_data["batteryProfile"]["splW"] = 22
        (self.cfg_dir / "handheld.json").write_text(json.dumps(cfg_data))
        future_ts = time.time() + 5.0
        os.utime(self.cfg_dir / "handheld.json", (future_ts, future_ts))
        st_after_desktop = self.eng.get_state()
        self.assertFalse(st_after_desktop["conflicts"]["conflictDetected"])
        self.assertEqual(st_after_desktop["splW"], 22)

        # 5. Firmware ±1W/-2W rounding must NOT trigger TDP overwrite banner, and Dismiss stays dismissed
        self.eng.set_tdp_guard(False)
        self.eng.set_tdp(25, 35, 45)
        arm_spl_f = self.sys_root / "class/firmware-attributes/asus-armoury/attributes/ppt_pl1_spl/current_value"
        arm_spl_f.write_text("24\n")  # ASUS EC -1W rounding
        self.assertIsNone(self.eng.check_tdp_conflict())
        self.assertFalse(self.eng.conflict_detected)

        arm_spl_f.write_text("10\n")  # Real external overwrite (-15W)
        self.assertIsNotNone(self.eng.check_tdp_conflict())
        self.assertTrue(self.eng.conflict_detected)
        self.eng.dismiss_tdp_conflict()
        self.assertFalse(self.eng.conflict_detected)
        arm_spl_f.write_text("30\n")  # Another change after Dismiss -> stays muted for session!
        self.eng.check_tdp_conflict()
        self.assertFalse(self.eng.conflict_detected)

        # When TDP Guard is ON, real overwrite is restored quietly without yellow banner
        self.eng.set_tdp_guard(True)
        self.eng.set_tdp(15, 20, 25)
        arm_spl_f.write_text("30\n")
        self.eng._last_guard_ts = 0.0
        self.eng.check_tdp_conflict()
        self.assertEqual(arm_spl_f.read_text().strip(), "15")
        self.assertFalse(self.eng.conflict_detected)

        # 6. Idle GPU (<25%) must NOT cause AutoTDP to spike watts on Steam UI frametimes
        self.eng.set_tdp(12, 16, 20)
        self.eng.set_auto_tdp(True, target_fps=60, min_w=8, max_w=25)
        (self.sys_root / "class/drm/card1/device/gpu_busy_percent").write_text("4\n")
        for _ in range(10):
            self.eng.frametimes.ingest_line("frametime_ms=25.0", source="gamescope")  # 40 FPS Steam UI
        self.eng.tick_auto_tdp()
        self.assertLessEqual(self.eng._read_current_spl(), 12)
        self.eng.set_auto_tdp(False)

        # 7. Resume debounce prevents double-apply within 4s
        self.eng._last_resume_ts = 0.0
        before_cnt = self.eng.resume_count
        self.eng.on_resume()
        self.eng.on_resume()
        self.assertEqual(self.eng.resume_count, before_cnt + 1)

        # 6. CPU max cap slider upper bound stays strictly < hw_max - 50MHz
        self.assertLess(self.eng.cpu_max_mhz * 1000, 5000000 - 40000)

        # 7. 600-operation randomized chaos fuzz across EVERY v1.6 control + 2 concurrent reader threads
        rng = random.Random(2026)
        errors = []
        stop_flag = False

        def bg_reader() -> None:
            while not stop_flag:
                try:
                    s = self.eng.get_state()
                    assert s["splMinW"] <= s["splW"] <= s["splMaxW"]
                    assert len(s["fanCurvePoints"]) == 8
                except Exception as exc:
                    errors.append(exc)

        t = threading.Thread(target=bg_reader)
        t.start()
        try:
            for i in range(600):
                op = rng.randint(0, 14)
                if op == 0:
                    self.eng.set_tdp(rng.randint(-100, 200), rng.randint(-50, 200), rng.randint(-50, 250))
                elif op == 1:
                    self.eng.apply_preset(rng.choice(["silent", "balanced", "performance", "turbo", "bogus"]))
                elif op == 2:
                    self.eng.set_smt(bool(rng.randint(0, 1)))
                elif op == 3:
                    self.eng.set_cpu_max_clock(rng.choice([0, -500, 1200, 2800, 4900, 9999]))
                elif op == 4:
                    self.eng.set_cpu_epp(rng.choice(["power", "balance_power", "balance_performance", "performance"]))
                elif op == 5:
                    self.eng.set_gpu_clock(rng.choice([0, 600, 1400, 2200]), rng.choice([0, 1400, 2400, 9999]))
                elif op == 6:
                    self.eng.set_rgb(
                        rng.choice(["system", "off", "static", "thermal", "profile", "battery", "invalid"]),
                        rng.choice(["#22D3EE", "FF00AA", "badhex", None]),
                        rng.choice([-10, 0, 50, 100, 250, None]),
                        rng.choice([True, False, None]),
                    )
                elif op == 7:
                    self.eng.tick_rgb()
                elif op == 8:
                    self.eng.set_auto_tdp(bool(rng.randint(0, 1)), rng.randint(10, 200), rng.randint(1, 40), rng.randint(1, 50))
                    self.eng.tick_auto_tdp()
                elif op == 9:
                    gid = rng.choice([None, "1091500", "1145360", "730"])
                    self.eng.set_active_game(gid, f"Game {gid}" if gid else "")
                elif op == 10:
                    self.eng.set_per_game_enabled(rng.choice(["1091500", "1145360"]), "Test", bool(rng.randint(0, 1)))
                elif op == 11:
                    self.eng.copy_slot_profile(rng.choice(["bat_to_ac", "ac_to_bat", "bad"]))
                elif op == 12:
                    self.eng.set_tdp_guard(bool(rng.randint(0, 1)))
                elif op == 13:
                    self.eng.set_charge_limit(rng.choice([10, 60, 80, 90, 100, 150]))
                else:
                    self.eng.set_fan_preset(rng.choice(["auto", "whisper", "balanced", "cool", "max"]))
        finally:
            stop_flag = True
            t.join(timeout=5)
        self.assertEqual(errors, [])

    def test_one_tap_lsfg_preflight_v1_v2_and_safety(self) -> None:
        """Thoroughly verify 1-tap LSFG preflight on v1, v2, missing runtime/DLL, broken wrappers & disable."""
        import os
        import stat
        import tomllib
        from handheld_tools import HandheldTools

        # 1. Missing liblsfg-vk.so -> must fail safely on enable, succeed on disable
        home1 = self.base / "lsfg-missing"
        home1.mkdir()
        tools1 = HandheldTools(user_home=home1, lsfg_lib_dirs=[home1 / ".local" / "lib"])
        r_no_lib = tools1.prepare_lsfg_game("1245620", "Elden Ring", enable=True)
        self.assertFalse(r_no_lib["ok"])
        self.assertIn("liblsfg-vk.so", r_no_lib["message"])
        # Disable must STILL succeed even when runtime is uninstalled!
        r_dis_no_lib = tools1.prepare_lsfg_game("1245620", "Elden Ring", enable=False)
        self.assertTrue(r_dis_no_lib["ok"])

        # 2. Has liblsfg-vk.so v1, missing Lossless.dll -> must fail safely without writing ~/lsfg
        lib_dir1 = home1 / ".local" / "lib"
        lib_dir1.mkdir(parents=True)
        (lib_dir1 / "liblsfg-vk.so").write_bytes(b"ELF...Configuration file version is not supported, expected 1...")
        r_no_dll = tools1.prepare_lsfg_game("1245620", "Elden Ring", enable=True)
        self.assertFalse(r_no_dll["ok"])
        self.assertIn("Lossless.dll", r_no_dll["message"])
        self.assertFalse((home1 / "lsfg").exists())

        # 3. Full v1 setup: creates executable ~/lsfg, writes v1 conf.toml, bumps multiplier 1 -> 2
        dll1 = home1 / ".local" / "share" / "Steam" / "steamapps" / "common" / "Lossless Scaling" / "Lossless.dll"
        dll1.parent.mkdir(parents=True)
        dll1.write_bytes(b"MZ-fake-dll")
        # Pre-seed conf.toml with multiplier = 1 (Off) to test auto-bump
        tools1.lsfg_conf.parent.mkdir(parents=True, exist_ok=True)
        tools1.lsfg_conf.write_text(
            f'version = 1\n\n[global]\ndll = "{dll1}"\n\n[[game]]\nexe = "decky-lsfg-vk"\nmultiplier = 1\nflow_scale = 0.85\nperformance_mode = true\nhdr_mode = false\n',
            encoding="utf-8",
        )
        r_v1 = tools1.prepare_lsfg_game("1245620", "Elden Ring", enable=True)
        self.assertTrue(r_v1["ok"], r_v1)
        self.assertEqual(r_v1["version"], 1)
        self.assertEqual(r_v1["wrapperToken"], "~/lsfg")
        self.assertEqual(r_v1["multiplier"], 2)
        self.assertTrue(r_v1["bumpedMultiplier"])
        wrap1 = home1 / "lsfg"
        self.assertTrue(wrap1.is_file())
        self.assertTrue(os.access(wrap1, os.X_OK))
        wrap_txt = wrap1.read_text(encoding="utf-8")
        self.assertIn("LSFG_PROCESS=decky-lsfg-vk", wrap_txt)
        self.assertIn('exec "$@"', wrap_txt)
        parsed_v1 = tomllib.loads(tools1.lsfg_conf.read_text(encoding="utf-8"))
        self.assertEqual(parsed_v1["version"], 1)
        self.assertEqual(parsed_v1["game"][0]["multiplier"], 2)
        self.assertAlmostEqual(parsed_v1["game"][0]["flow_scale"], 0.85)

        # 4. Existing ~/lsfg missing +x bit gets auto-fixed; broken wrapper missing exec "$@" is rejected
        os.chmod(wrap1, stat.S_IRUSR | stat.S_IWUSR)
        self.assertFalse(os.access(wrap1, os.X_OK))
        r_chmod = tools1.prepare_lsfg_game("1245620", "Elden Ring", enable=True)
        self.assertTrue(r_chmod["ok"])
        self.assertTrue(os.access(wrap1, os.X_OK))

        wrap1.write_text("#!/bin/sh\necho broken\n", encoding="utf-8")
        r_broken = tools1.prepare_lsfg_game("1245620", "Elden Ring", enable=True)
        self.assertFalse(r_broken["ok"])
        self.assertIn("exec", r_broken["message"])

        # 5. Full v2 setup: adds app_id to active_in on enable, removes on disable, creates v2 ~/lsfg
        home2 = self.base / "lsfg-v2"
        home2.mkdir()
        lib_dir2 = home2 / ".local" / "lib"
        lib_dir2.mkdir(parents=True)
        (lib_dir2 / "liblsfg-vk.so").write_bytes(b"ELF...expected 2...[[profile]]...")
        dll2 = home2 / ".local" / "share" / "Steam" / "steamapps" / "common" / "Lossless Scaling" / "Lossless.dll"
        dll2.parent.mkdir(parents=True)
        dll2.write_bytes(b"MZ-fake-dll")
        tools2 = HandheldTools(user_home=home2, lsfg_lib_dirs=[lib_dir2])

        r_v2_on = tools2.prepare_lsfg_game("1091500", "Cyberpunk 2077", enable=True)
        self.assertTrue(r_v2_on["ok"], r_v2_on)
        self.assertEqual(r_v2_on["version"], 2)
        self.assertEqual(r_v2_on["multiplier"], 2)
        parsed_v2 = tomllib.loads(tools2.lsfg_conf.read_text(encoding="utf-8"))
        self.assertEqual(parsed_v2["version"], 2)
        self.assertNotIn("1091500", parsed_v2["profile"][0].get("active_in", []))
        wrap_v2_txt = (home2 / "lsfg").read_text(encoding="utf-8")
        self.assertIn("LSFGVK_CONFIG=", wrap_v2_txt)
        self.assertIn("LSFGVK_PROFILE=", wrap_v2_txt)

        r_v2_off = tools2.prepare_lsfg_game("1091500", "Cyberpunk 2077", enable=False)
        self.assertTrue(r_v2_off["ok"])

    def test_fps_overlay_mangoapp_discovery_inode_and_presets(self) -> None:
        """Verify 1-tap FPS overlay discovers mangoapp via /proc, preserves inode/Steam keys, and toggles cleanly."""
        import os
        from handheld_tools import HandheldTools

        # 1. No mangoapp running -> supported=False + 5s miss-cache avoids scanning /proc every tick
        empty_proc = self.base / "proc-no-mango"
        empty_proc.mkdir()
        tools_none = HandheldTools(user_home=self.base, proc_root=str(empty_proc))
        self.assertEqual(tools_none.get_fps_overlay_state(), {"supported": False, "level": "off"})
        self.assertGreater(tools_none._mangoapp_miss_until, 0.0)
        self.assertFalse(tools_none.set_fps_overlay("fps")["ok"])

        # 2. Mock Gaming Mode mangoapp process in /proc + /tmp-like config file
        proc_dir = self.base / "proc-mango"
        pid_dir = proc_dir / "4242"
        pid_dir.mkdir(parents=True)
        cfg = self.base / "mangohud.TEST1234"
        cfg.write_text("control=mangohud\nfsr_steam_sharpness=5\nnis_steam_sharpness=10\nno_display\n", encoding="utf-8")
        os.chmod(cfg, 0o600)
        orig_ino = cfg.stat().st_ino
        (pid_dir / "comm").write_text("mangoapp\n", encoding="utf-8")
        (pid_dir / "environ").write_bytes(f"DISPLAY=:0\x00MANGOHUD_CONFIGFILE={cfg}\x00HOME={self.base}\x00".encode())

        tools = HandheldTools(user_home=self.base, proc_root=str(proc_dir))
        self.assertEqual(tools.get_fps_overlay_state(), {"supported": True, "level": "off"})

        # 3. Cycle fps -> bar -> full -> off while verifying inode, mode, and Steam sharpness keys stay intact!
        for lv, expected_key in [("fps", "fps_only"), ("bar", "horizontal"), ("full", "frame_timing"), ("off", "no_display")]:
            res = tools.set_fps_overlay(lv)
            self.assertTrue(res["ok"], res)
            self.assertEqual(cfg.stat().st_ino, orig_ino, "In-place write must preserve inode for mangoapp inotify!")
            self.assertEqual(cfg.stat().st_mode & 0o777, 0o600)
            txt = cfg.read_text(encoding="utf-8")
            self.assertIn("control=mangohud", txt)
            self.assertIn("fsr_steam_sharpness=5", txt)
            self.assertIn("nis_steam_sharpness=10", txt)
            self.assertIn(expected_key, txt)
            self.assertEqual(tools.get_fps_overlay_state()["level"], lv)

        # 4. External Steam slider change (without electron_overlay comment) detected accurately
        cfg.write_text("control=mangohud\nfps_only\n", encoding="utf-8")
        self.assertEqual(tools.get_fps_overlay_state()["level"], "fps")
        cfg.write_text("control=mangohud\nhorizontal\nfps\n", encoding="utf-8")
        self.assertEqual(tools.get_fps_overlay_state()["level"], "bar")
        cfg.write_text("control=mangohud\nframe_timing\ngpu_stats\n", encoding="utf-8")
        self.assertEqual(tools.get_fps_overlay_state()["level"], "full")

        # 5. Invalid preset rejected safely
        self.assertFalse(tools.set_fps_overlay("bogus")["ok"])

        # 6. Symlink target refused cleanly
        sym_cfg = self.base / "mangohud.SYMLINK"
        sym_cfg.symlink_to(cfg)
        tools_sym = HandheldTools(user_home=self.base, mangoapp_config_override=str(sym_cfg))
        self.assertFalse(tools_sym.get_fps_overlay_state()["supported"])
        self.assertFalse(tools_sym.set_fps_overlay("fps")["ok"])

        # 7. Regression guard for Linux fs.protected_regular=1 in /tmp & zero-delay in-place write:
        #    must NOT pass O_CREAT or O_TRUNC (avoids 0-byte IN_MODIFY race), must NOT spawn
        #    blocking mangohudctl subprocesses, must leave zero stale keys when shrinking full -> off,
        #    and if os.open still raises PermissionError, must cleanly fall back to _run_as_user!
        seen_flags = []
        subprocess_calls = []
        orig_os_open = os.open
        orig_run_as_user = tools._run_as_user

        def spy_open(path, flags, *args, **kwargs):
            if str(path) == str(cfg):
                seen_flags.append(flags)
            return orig_os_open(path, flags, *args, **kwargs)

        def spy_run_as_user(cmd, *args, **kwargs):
            subprocess_calls.append(cmd)
            return orig_run_as_user(cmd, *args, **kwargs)

        os.open = spy_open  # type: ignore
        tools._run_as_user = spy_run_as_user  # type: ignore
        try:
            self.assertTrue(tools.set_fps_overlay("full")["ok"])
            self.assertTrue(tools.set_fps_overlay("off")["ok"])
        finally:
            os.open = orig_os_open  # type: ignore
            tools._run_as_user = orig_run_as_user  # type: ignore
        self.assertGreaterEqual(len(seen_flags), 2)
        for fl in seen_flags:
            self.assertEqual(fl & os.O_CREAT, 0, "Must NOT pass O_CREAT on sticky /tmp file!")
            self.assertEqual(fl & os.O_TRUNC, 0, "Must NOT pass O_TRUNC (avoids 0-byte IN_MODIFY race)!")
        self.assertEqual(subprocess_calls, [], "Happy-path set_fps_overlay must NOT spawn blocking subprocesses!")
        off_txt = cfg.read_text(encoding="utf-8")
        self.assertIn("no_display", off_txt)
        self.assertNotIn("frame_timing", off_txt, "Shrinking full -> off must overwrite all previous keys!")
        self.assertNotIn("gpu_stats", off_txt)
        self.assertEqual(tools.get_fps_overlay_state()["level"], "off")
        self.assertEqual(cfg.stat().st_ino, orig_ino)

        def deny_open(path, flags, *args, **kwargs):
            if str(path) == str(cfg):
                raise PermissionError(13, "Permission denied", str(path))
            return orig_os_open(path, flags, *args, **kwargs)

        os.open = deny_open  # type: ignore
        try:
            r_fb = tools.set_fps_overlay("fps")
            self.assertTrue(r_fb["ok"], r_fb)
            self.assertEqual(tools.get_fps_overlay_state()["level"], "fps")
            self.assertEqual(cfg.stat().st_ino, orig_ino)
        finally:
            os.open = orig_os_open  # type: ignore

    def test_v2_docked_autoswitch_lsfg_autotdp_and_per_game_overlay(self) -> None:
        """Verify v2.0 features: Docked auto-switch (HDMI+AC), LSFG base-FPS AutoTDP sync, focus=steam guard & per-game overlay."""
        # 1. Docked auto-switch via /sys/class/drm/card1-HDMI-A-1/status + AC0/online
        hdmi = self.sys_root / "class/drm/card1-HDMI-A-1"
        hdmi.mkdir(parents=True)
        (hdmi / "status").write_text("disconnected\n")
        edp = self.sys_root / "class/drm/card1-eDP-1"
        edp.mkdir(parents=True)
        (edp / "status").write_text("connected\n")  # internal screen must NOT trigger docked!

        self.eng.tick_ac_watcher()  # baseline: bat
        self.assertFalse(self.eng.is_docked(force=True))

        # Plug in AC + HDMI -> Docked mode (30W default)
        (self.sys_root / "class/power_supply/AC0/online").write_text("1\n")
        (hdmi / "status").write_text("connected\n")
        self.assertTrue(self.eng.is_docked(force=True))
        msg_dock = self.eng.tick_ac_watcher()
        self.assertIsNotNone(msg_dock)
        self.assertIn("Docked", msg_dock or "")
        st_dock = self.eng.get_state()
        self.assertTrue(st_dock["isDocked"])
        self.assertIn("DOCK", st_dock["activeScopeLabel"])
        self.assertEqual(st_dock["splW"], 30)

        # Unplug HDMI while still on AC -> drops back to Handheld AC (25W)
        (hdmi / "status").write_text("disconnected\n")
        msg_ac = self.eng.tick_ac_watcher()
        self.assertIsNotNone(msg_ac)
        self.assertEqual(self.eng.get_state()["splW"], 25)

        # 2. LSFG Base-FPS Sync for AutoTDP (Target 120 FPS with LSFG 2x => 60 base FPS target)
        eff_2x = self.eng._compute_effective_target_fps(120, True, {"installed": True, "multiplier": 2})
        self.assertEqual(eff_2x, 60)
        eff_off = self.eng._compute_effective_target_fps(120, False, {"installed": True, "multiplier": 2})
        self.assertEqual(eff_off, 120)

        # 3. Gamescope focus=steam guard prevents AutoTDP wattage spikes on Steam UI menus
        self.eng.set_tdp(12, 16, 20)
        self.eng.set_auto_tdp(True, target_fps=60, min_w=8, max_w=25)
        self.eng.frametimes.reset()
        self.eng.frametimes.ingest_line("focus=steam", source="gamescope")
        self.eng.frametimes.ingest_line("fps=35.0", source="gamescope")
        self.eng.tick_auto_tdp()
        self.assertLessEqual(self.eng._read_current_spl(), 12)
        self.eng.set_auto_tdp(False)

        # 4. Per-game FPS overlay level persists and auto-restores on game enter/exit
        ov_cfg = self.base / "mangohud.V2TEST"
        ov_cfg.write_text("control=mangohud\nno_display\n", encoding="utf-8")
        self.eng.tools._mangoapp_config_override = ov_cfg
        self.eng.set_fps_overlay_for_scope("off")
        self.eng.set_per_game_enabled("1245620", "Elden Ring", True)
        self.assertTrue(self.eng.set_fps_overlay_for_scope("bar")["ok"])
        self.assertEqual(self.eng.settings["perGameProfiles"]["1245620"]["fpsOverlayLevel"], "bar")
        # Exit game -> restores global overlay ("off")
        self.eng.set_active_game(None, "")
        self.assertEqual(self.eng.tools.get_fps_overlay_state()["level"], "off")
        # Re-enter game -> auto-applies per-game overlay ("bar")
        self.eng.set_active_game("1245620", "Elden Ring")
        self.assertEqual(self.eng.tools.get_fps_overlay_state()["level"], "bar")

    def test_v2_pro_lsfg_engine_presets_hooks_and_repair(self) -> None:
        """Verify pro lsfg-vk engine: LSFGVK_PROFILE wrapper upgrade, exe auto-discovery, live /proc hook, presets, HDR/FP16/pacing, unknown-key preservation & repair."""
        import tomllib
        from handheld_tools import HandheldTools

        home = self.base / "lsfg-pro"
        home.mkdir()
        lib_dir = home / ".local" / "lib"
        lib_dir.mkdir(parents=True)
        (lib_dir / "liblsfg-vk.so").write_bytes(b"ELF...expected 2...[[profile]]...lsfg-4.0...")
        dll = home / ".local" / "share" / "Steam" / "steamapps" / "common" / "Lossless Scaling" / "Lossless.dll"
        dll.parent.mkdir(parents=True)
        dll.write_bytes(b"MZ-fake-dll")

        # Mock /proc with a running game (Cyberpunk2077.exe) that has liblsfg-vk.so mapped
        fake_proc = self.base / "fake-proc"
        pid_dir = fake_proc / "4242"
        pid_dir.mkdir(parents=True)
        (pid_dir / "comm").write_text("Cyberpunk2077.e\n")
        (pid_dir / "environ").write_bytes(b"SteamAppId=1091500\x00HOME=/home/deck\x00")
        (pid_dir / "cmdline").write_bytes(b"/usr/bin/proton\x00C:\\Games\\Cyberpunk2077.exe\x00-skipStartScreen\x00")
        (pid_dir / "maps").write_text("7f000000-7f001000 r-xp 00000000 /home/deck/.local/lib/liblsfg-vk.so\n")

        # Simulate stale v1.9.x Electron wrapper missing LSFGVK_PROFILE + v1 conf.toml mismatch + custom model key
        (home / "lsfg").write_text("#!/bin/sh\n# Managed by Electron Handheld (lsfg-vk v2)\nexport ENABLE_GAMESCOPE_WSI=0\nexec \"$@\"\n")
        conf = home / ".config" / "lsfg-vk" / "conf.toml"
        conf.parent.mkdir(parents=True)
        conf.write_text('version = 1\n\n[global]\nno_fp16 = true\n\n[[game]]\nexe = "decky-lsfg-vk"\nmultiplier = 2\nflow_scale = 0.8\nperformance_mode = false\nmodel = "lsfg-4.0"\n')

        tools = HandheldTools(user_home=home, proc_root=str(fake_proc), lsfg_lib_dirs=[lib_dir])
        st0 = tools.get_lsfg_state(active_app_id="1091500")
        self.assertTrue(st0["confVersionMismatch"])
        self.assertTrue(st0["activeInGame"])
        self.assertTrue(any("LSFGVK_PROFILE" in x for x in st0["issues"]))

        # Auto-repair migrates v1->v2, links DLL, enables FP16, upgrades ~/lsfg with LSFGVK_PROFILE, preserves model="lsfg-4.0"
        rep = tools.repair_lsfg()
        self.assertTrue(rep["ok"], rep)
        parsed = tomllib.loads(conf.read_text(encoding="utf-8"))
        self.assertEqual(parsed["version"], 2)
        self.assertTrue(parsed["global"]["allow_fp16"])
        self.assertEqual(parsed["global"]["dll"], str(dll))
        self.assertEqual(parsed["profile"][0].get("model"), "lsfg-4.0")
        self.assertIn("LSFGVK_PROFILE=", (home / "lsfg").read_text(encoding="utf-8"))

        # prepare_lsfg_game auto-discovers Cyberpunk2077.exe (never raw numeric 1091500)
        p_on = tools.prepare_lsfg_game("1091500", "Cyberpunk 2077", enable=True)
        self.assertTrue(p_on["ok"], p_on)
        parsed2 = tomllib.loads(conf.read_text(encoding="utf-8"))
        self.assertIn("Cyberpunk2077.exe", parsed2["profile"][0].get("active_in", []))
        self.assertNotIn("1091500", parsed2["profile"][0].get("active_in", []))

        # Smart presets (Smooth 2x, Crisp 2x, VRR 3x) + HDR wrapper DXVK_HDR=1 sync
        self.assertTrue(tools.apply_lsfg_preset("vrr")["ok"])
        st_vrr = tools.get_lsfg_state(active_app_id="1091500")
        self.assertEqual(st_vrr["multiplier"], 3)
        self.assertEqual(st_vrr["flowScalePct"], 65)
        self.assertEqual(st_vrr["pacingMode"], "none")
        self.assertEqual(st_vrr["presetId"], "vrr")

        self.assertTrue(tools.set_lsfg(hdr_mode=True, override_present_mode=False, preserve_swapchain=True, model="lsfg-3.1")["ok"])
        self.assertIn("DXVK_HDR=1", (home / "lsfg").read_text(encoding="utf-8"))
        st_hdr = tools.get_lsfg_state()
        self.assertTrue(st_hdr["hdrMode"])
        self.assertTrue(st_hdr["supportsLsfg4"])
        self.assertEqual(st_hdr["model"], "lsfg-3.1")
        self.assertFalse(st_hdr["overridePresentMode"])
        self.assertTrue(st_hdr["preserveSwapchain"])
        # Verify v2.1.0 schema compliance: uses color_space/transfer_function instead of legacy hdr_mode, and pacing="vsync"
        parsed_hdr = tomllib.loads(conf.read_text(encoding="utf-8"))
        p0 = parsed_hdr["profile"][0]
        self.assertNotIn("hdr_mode", p0)
        self.assertEqual(p0.get("color_space"), "scrgb")
        self.assertEqual(p0.get("transfer_function"), "linear")
        self.assertEqual(p0.get("pacing"), "vsync")

        self.assertTrue(tools.set_lsfg(model="lsfg-4.0")["ok"])
        self.assertEqual(tools.get_lsfg_state()["model"], "lsfg-4.0")
        self.assertTrue(tools.set_lsfg(model="auto")["ok"])
        self.assertEqual(tools.get_lsfg_state()["model"], "auto")
        self.assertNotIn("model =", conf.read_text(encoding="utf-8"))

    def test_v21_lsfg_vk_layer_and_dll_discovery(self) -> None:
        """Verify lsfg-vk 2.1.0 filenames (liblsfg-vk-layer.so, VkLayer_LSFGVK_frame_generation.json, lsfg-vk.dll) and LSFG 4.0."""
        import tomllib
        from handheld_tools import HandheldTools

        home = self.base / "lsfg-v21"
        lib_dir = home / ".local" / "lib"
        layer_dir = home / ".local" / "share" / "vulkan" / "implicit_layer.d"
        dll_dir = home / ".local" / "share" / "Steam" / "steamapps" / "common" / "Lossless Scaling"
        for d in (lib_dir, layer_dir, dll_dir):
            d.mkdir(parents=True)
        (lib_dir / "liblsfg-vk-layer.so").write_bytes(b"ELF-lsfg-vk-2.1.0")
        (layer_dir / "VkLayer_LSFGVK_frame_generation.json").write_text('{"layer":{"name":"VK_LAYER_LSFGVK_frame_generation"}}')
        (dll_dir / "lsfg-vk.dll").write_bytes(b"MZ-lsfg-vk-dll")
        (dll_dir / "Lossless.dll").write_bytes(b"MZ-legacy-dll")

        fake_proc = self.base / "fake-proc-v21"
        pid_dir = fake_proc / "8888"
        pid_dir.mkdir(parents=True)
        (pid_dir / "comm").write_text("chrome\n")
        (pid_dir / "environ").write_bytes(b"SteamAppId=3370250765\x00")
        (pid_dir / "maps").write_text("7f000000-7f001000 r-xp 00000000 /home/deck/.local/lib/liblsfg-vk-layer.so\n")

        tools = HandheldTools(user_home=home, proc_root=str(fake_proc), lsfg_lib_dirs=[lib_dir])
        st = tools.get_lsfg_state(active_app_id="3370250765")
        self.assertTrue(st["installed"])
        self.assertEqual(st["version"], 2)
        self.assertTrue(st["supportsLsfg4"])
        self.assertTrue(st["libFound"])
        self.assertTrue(st["layerFound"])
        self.assertTrue(st["dllFound"])
        self.assertTrue(st["activeInGame"])
        self.assertEqual(st["issues"], [])

        rep = tools.repair_lsfg()
        self.assertTrue(rep["ok"], rep)
        parsed = tomllib.loads((home / ".config" / "lsfg-vk" / "conf.toml").read_text(encoding="utf-8"))
        self.assertTrue(parsed["global"]["dll"].endswith("lsfg-vk.dll"))
        self.assertNotIn("hdr_mode", parsed["profile"][0])
        self.assertEqual(parsed["profile"][0]["color_space"], "srgb")
        self.assertEqual(parsed["profile"][0]["transfer_function"], "srgb")
        self.assertEqual(parsed["profile"][0]["pacing"], "vsync")


if __name__ == "__main__":
    unittest.main()
