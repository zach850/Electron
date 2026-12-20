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
    cpu0 = sys_root / "devices/system/cpu/cpu0/cpufreq"
    cpu0.mkdir(parents=True)
    (cpu0 / "energy_performance_preference").write_text("balance_performance\n")

    drm_dev = sys_root / "class/drm/card1/device"
    drm_hw = drm_dev / "hwmon/hwmon8"
    drm_hw.mkdir(parents=True)
    (drm_dev / "vendor").write_text("0x1002\n")
    (drm_dev / "gpu_busy_percent").write_text("68\n")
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

        # Shared handheld.json schema verification
        saved = json.loads((self.cfg_dir / "handheld.json").read_text())
        self.assertEqual(saved["schemaVersion"], 1)
        self.assertEqual(saved["chargeLimitPct"], 80)

        # A/B Efficiency Diff
        self.eng.start_efficiency_slot("A", "10W")
        self.eng.get_state()
        (self.sys_root / "class/power_supply/BAT0/power_now").write_text("32000000\n")
        self.eng.start_efficiency_slot("B", "25W")
        self.eng.get_state()
        self.eng.stop_efficiency_slot()
        diff = self.eng.get_efficiency_diff()
        self.assertIn("+12.0W", diff)

        # MangoHud handheld preset
        mh = self.eng.apply_mangohud_preset("minimal")
        self.assertTrue(mh["ok"])
        self.assertIn("battery_watt", self.mh_conf.read_text())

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
            eng.set_auto_tdp(True, target_fps=60, min_w=8, max_w=28)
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

            # 3. Real FPS/Watt A/B Efficiency Diff
            eng.set_auto_tdp(False)
            eng.frametimes.reset()
            os.write(wfd, ("frametime_ms=18.52\n" * 20).encode())  # 54.0 FPS at 20W total = 2.70 FPS/W
            eng.start_efficiency_slot("A", "15W")
            eng.get_state()

            (self.sys_root / "class/power_supply/BAT0/power_now").write_text("31000000\n")
            eng.frametimes.reset()
            os.write(wfd, ("frametime_ms=16.13\n" * 20).encode())  # 62.0 FPS at 31W total = 2.00 FPS/W
            eng.start_efficiency_slot("B", "25W")
            eng.get_state()
            eng.stop_efficiency_slot()
            diff = eng.get_efficiency_diff()
            self.assertIn("+8.0 FPS", diff)
            self.assertIn("FPS/W", diff)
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


if __name__ == "__main__":
    unittest.main()
