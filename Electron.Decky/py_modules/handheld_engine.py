"""
Native Linux Handheld APU Control Engine for Electron.Decky.

Mirrors Electron.Linux's LinuxHandheldService and shares ~/.config/electron/handheld.json
so Desktop Mode and Steam Gaming Mode stay 100% synchronized.

Supports:
  - ROG Ally / Ally X / ROG Xbox Ally X (asus-armoury + asus-nb-wmi + asus_custom_fan_curve + joystick RGB)
  - Steam Deck (amdgpu power1_cap)
  - Legion Go / generic AMD handhelds (ryzenadj fallback)
  - CPU Boost, SMT (Hyperthreading), CPU Max Clock Cap, Scaling Governor, AMD P-State EPP
  - AMD GPU Clock Pinning / Range (pp_od_clk_voltage)
  - Per-Game AC vs. Battery auto-profiles + Per-Game AutoTDP
  - Suspend / Resume automatic re-apply guard
  - Telemetry-reactive Joystick Ring RGB (Off / Static / Thermal / Profile / Battery)
  - Live A/B FPS-per-Watt & Battery-Life Efficiency Diff
  - MangoHud handheld presets (Off / Minimal / Compact / Full)
"""

from __future__ import annotations

import copy
import json
import os
import re
import shutil
import socket
import subprocess
import threading
import time
from pathlib import Path
from typing import Any, Dict, List, Optional, Tuple

try:
    from .frametime_monitor import FrametimeMonitor
    from .handheld_tools import HandheldTools
except ImportError:
    from frametime_monitor import FrametimeMonitor
    from handheld_tools import HandheldTools


FAN_CURVE_PRESETS: Dict[str, List[Dict[str, int]]] = {
    "whisper": [
        {"tempC": 35, "pct": 5},
        {"tempC": 48, "pct": 12},
        {"tempC": 58, "pct": 22},
        {"tempC": 66, "pct": 32},
        {"tempC": 73, "pct": 44},
        {"tempC": 80, "pct": 58},
        {"tempC": 86, "pct": 74},
        {"tempC": 92, "pct": 92},
    ],
    "balanced": [
        {"tempC": 35, "pct": 10},
        {"tempC": 46, "pct": 20},
        {"tempC": 56, "pct": 32},
        {"tempC": 64, "pct": 44},
        {"tempC": 72, "pct": 58},
        {"tempC": 79, "pct": 72},
        {"tempC": 85, "pct": 86},
        {"tempC": 90, "pct": 100},
    ],
    "cool": [
        {"tempC": 35, "pct": 18},
        {"tempC": 45, "pct": 30},
        {"tempC": 55, "pct": 45},
        {"tempC": 62, "pct": 58},
        {"tempC": 70, "pct": 72},
        {"tempC": 76, "pct": 84},
        {"tempC": 82, "pct": 94},
        {"tempC": 88, "pct": 100},
    ],
    "max": [
        {"tempC": 35, "pct": 40},
        {"tempC": 45, "pct": 55},
        {"tempC": 55, "pct": 70},
        {"tempC": 62, "pct": 80},
        {"tempC": 68, "pct": 88},
        {"tempC": 74, "pct": 95},
        {"tempC": 80, "pct": 100},
        {"tempC": 86, "pct": 100},
    ],
}

PROFILE_RGB_COLORS: Dict[str, str] = {
    "silent": "#38BDF8",
    "balanced": "#34D399",
    "performance": "#A78BFA",
    "turbo": "#F59E0B",
    "custom": "#22D3EE",
}


def default_profile(ac: bool = False, docked: bool = False) -> Dict[str, Any]:
    if docked:
        return {
            "presetId": "turbo",
            "splW": 30,
            "spptW": 40,
            "fpptW": 50,
            "thermalProfile": "performance",
            "cpuBoost": True,
            "cpuSmt": True,
            "cpuMaxClockMhz": 0,
            "cpuGovernor": "",
            "cpuEpp": "performance",
            "gpuClockMinMhz": 0,
            "gpuClockMaxMhz": 0,
            "fanPreset": "cool",
        }
    if ac:
        return {
            "presetId": "performance",
            "splW": 25,
            "spptW": 35,
            "fpptW": 45,
            "thermalProfile": "performance",
            "cpuBoost": True,
            "cpuSmt": True,
            "cpuMaxClockMhz": 0,
            "cpuGovernor": "",
            "cpuEpp": "balance_performance",
            "gpuClockMinMhz": 0,
            "gpuClockMaxMhz": 0,
            "fanPreset": "auto",
        }
    return {
        "presetId": "balanced",
        "splW": 17,
        "spptW": 22,
        "fpptW": 25,
        "thermalProfile": "balanced",
        "cpuBoost": True,
        "cpuSmt": True,
        "cpuMaxClockMhz": 0,
        "cpuGovernor": "",
        "cpuEpp": "balance_power",
        "gpuClockMinMhz": 0,
        "gpuClockMaxMhz": 0,
        "fanPreset": "auto",
    }


def default_settings() -> Dict[str, Any]:
    return {
        "schemaVersion": 3,
        "acAutoSwitch": True,
        "dockedAutoSwitch": True,
        "tdpGuard": False,
        "resumeReapply": True,
        "chargeLimitPct": 80,
        "bootSound": True,
        "mcuPowersave": True,
        "mangoPreset": "minimal",
        "fpsOverlayLevel": "",
        "lsfgMultiplier": 0,
        "lsfgProfile": {},
        "autoTdp": {
            "enabled": False,
            "targetFps": 60,
            "minW": 8,
            "maxW": 25,
            "lsfgAutoSync": True,
        },
        "rgb": {
            "mode": "system",  # system | off | static | thermal | profile | battery
            "colorHex": "#22D3EE",
            "brightnessPct": 50,
            "sleepAnimation": False,
        },
        "batteryProfile": default_profile(ac=False),
        "acProfile": default_profile(ac=True),
        "dockedProfile": default_profile(ac=True, docked=True),
        "fanCurve": {
            "enabled": False,
            "preset": "auto",
            "linked": True,
            "fan1Points": copy.deepcopy(FAN_CURVE_PRESETS["balanced"]),
            "fan2Points": copy.deepcopy(FAN_CURVE_PRESETS["balanced"]),
        },
        "perGameProfiles": {},
    }


def sanitize_8pt_curve(points: Optional[List[Dict[str, int]]]) -> List[Dict[str, int]]:
    """Enforce strictly monotonic temps (30..95°C) and thermal safety floors (>=70% at >=90°C)."""
    src = points if points and len(points) >= 2 else FAN_CURVE_PRESETS["balanced"]
    pts: List[Dict[str, int]] = []
    for i in range(8):
        p = src[i] if i < len(src) else src[-1]
        pts.append({"tempC": int(p.get("tempC", 50)), "pct": int(p.get("pct", 30))})

    prev_t = 30
    prev_p = 0
    for p in pts:
        t = max(max(30, prev_t), min(95, p["tempC"]))
        pct = max(prev_p, min(100, p["pct"]))
        if t >= 90 and pct < 70:
            pct = 70
        elif t >= 80 and pct < 45:
            pct = 45
        p["tempC"] = t
        p["pct"] = pct
        prev_t = t
        prev_p = pct
    return pts


def _parse_hex_rgb(hex_str: str) -> Tuple[int, int, int]:
    s = (hex_str or "#22D3EE").strip().lstrip("#")
    if len(s) != 6:
        return (34, 211, 238)
    try:
        return (int(s[0:2], 16), int(s[2:4], 16), int(s[4:6], 16))
    except ValueError:
        return (34, 211, 238)


def _lerp_rgb(c1: Tuple[int, int, int], c2: Tuple[int, int, int], t: float) -> Tuple[int, int, int]:
    t = max(0.0, min(1.0, t))
    return (
        int(round(c1[0] + (c2[0] - c1[0]) * t)),
        int(round(c1[1] + (c2[1] - c1[1]) * t)),
        int(round(c1[2] + (c2[2] - c1[2]) * t)),
    )


def _temp_to_rgb(temp_c: int) -> Tuple[int, int, int]:
    if temp_c <= 50:
        return (56, 189, 248)  # Sky blue
    if temp_c <= 65:
        return _lerp_rgb((56, 189, 248), (52, 211, 153), (temp_c - 50) / 15.0)
    if temp_c <= 76:
        return _lerp_rgb((52, 211, 153), (245, 158, 11), (temp_c - 65) / 11.0)
    if temp_c <= 86:
        return _lerp_rgb((245, 158, 11), (239, 68, 68), (temp_c - 76) / 10.0)
    return (239, 68, 68)  # Hot crimson


class HandheldEngine:
    def __init__(
        self,
        sys_root: str = "/sys",
        config_dir: Optional[str] = None,
        mangohud_conf: Optional[str] = None,
        runtime_dir: Optional[str] = None,
        stats_pipe_override: Optional[str] = None,
        mangohud_log_dir: Optional[str] = None,
        etc_systemd_wants_dir: Optional[str] = None,
        decky_plugins_dir: Optional[str] = None,
        daemon_socket_override: Optional[str] = None,
        proc_root: str = "/proc",
        lsfg_conf_override: Optional[str] = None,
    ) -> None:
        self._lock = threading.RLock()
        self.sys_root = Path(sys_root)
        self.user_home = self._resolve_user_home()
        self.config_dir = Path(config_dir) if config_dir else (self.user_home / ".config" / "electron")
        self.config_path = self.config_dir / "handheld.json"
        self.tools = HandheldTools(
            user_home=self.user_home,
            chown_fn=self._chown_to_user,
            proc_root=proc_root,
            lsfg_conf_override=lsfg_conf_override,
            sys_root=sys_root,
        )
        self._daemon_socket = (
            daemon_socket_override
            if daemon_socket_override is not None
            else ("/run/electron/electrond.sock" if str(sys_root) == "/sys" else "")
        )
        self._daemon_retry_after: float = 0.0
        self._daemon_available: bool = False
        self._etc_wants_dir = Path(etc_systemd_wants_dir) if etc_systemd_wants_dir else Path("/etc/systemd/system/multi-user.target.wants")
        self._decky_plugins_dir = Path(decky_plugins_dir) if decky_plugins_dir else (self.user_home / "homebrew" / "plugins")
        self._last_mtime: float = 0.0

        self.frametimes = FrametimeMonitor(
            runtime_dir=runtime_dir,
            stats_pipe_override=stats_pipe_override,
            mangohud_log_dir=mangohud_log_dir,
        )

        self.armoury_dir: Optional[Path] = None
        self.asus_wmi_dir: Optional[Path] = None
        self.asus_fan_hwmon: Optional[Path] = None
        self.asus_curve_hwmon: Optional[Path] = None
        self.k10temp_hwmon: Optional[Path] = None
        self.battery_dir: Optional[Path] = None
        self.ac_dir: Optional[Path] = None
        self.drm_dev: Optional[Path] = None
        self.drm_hwmon: Optional[Path] = None
        self.platform_profile_file: Optional[Path] = None
        self.platform_profile_choices: Optional[Path] = None
        self.rgb_led_dir: Optional[Path] = None
        self._rgb_packed_24bit: bool = False
        self._rgb_zone_count: int = 4
        self._rgb_max_brightness: int = 255
        self._last_rgb_state: Optional[Tuple[int, str]] = None

        self.device_name: str = ""
        self.backend: str = "None"
        self.is_handheld: bool = False
        self.supports_tdp: bool = False

        self.spl_min, self.spl_max = 7, 35
        self.sppt_min, self.sppt_max = 14, 45
        self.fppt_min, self.fppt_max = 19, 55
        self.gpu_min_mhz, self.gpu_max_mhz = 600, 2900
        self._gpu_locked_min = 0
        self._gpu_locked_max = 0
        self.cpu_min_mhz, self.cpu_max_mhz = 600, 5100
        self.cpu_threads_total: int = 0

        self.active_game_id: Optional[str] = None
        self.active_game_name: str = ""
        self._applied_per_game_profile: bool = False
        self._last_power_mode: Optional[str] = None  # "bat" | "ac" | "dock"
        self._ext_display_cache: Tuple[bool, float] = (False, 0.0)
        self._last_resume_ts: float = 0.0
        self.resume_count: int = 0

        # Conflict monitor & TDP Guard state
        self._expected_spl: Optional[int] = None
        self._expected_sppt: Optional[int] = None
        self._expected_fppt: Optional[int] = None
        self.detected_power_daemons: List[str] = []
        self.conflict_detected: bool = False
        self.conflict_detail: str = ""
        self.conflict_count: int = 0
        self.guard_enforcements: int = 0
        self._last_guard_ts: float = 0.0
        self._conflict_dismissed: bool = False

        # AutoTDP hysteresis state
        self._autotdp_low_streak: int = 0
        self._autotdp_mode: str = "off"
        self._autotdp_status: str = "Off"

        self._discover_hardware()
        self.detected_power_daemons = self._detect_power_daemons()
        self.settings = self._load_settings()

    @staticmethod
    def _resolve_user_home() -> Path:
        for env_key in ("DECKY_USER_HOME",):
            val = os.environ.get(env_key)
            if val and os.path.isdir(val):
                return Path(val)
        sudo_user = os.environ.get("SUDO_USER") or os.environ.get("DECKY_USER")
        if sudo_user and sudo_user != "root":
            cand = Path("/home") / sudo_user
            if cand.is_dir():
                return cand
        return Path.home()

    # ==================== ELECTRON-DAEMON SINGLE-WRITER BRIDGE ====================

    def _is_daemon_available(self, force: bool = False) -> bool:
        if not self._daemon_socket or not os.path.exists(self._daemon_socket):
            self._daemon_available = False
            self._daemon_retry_after = 0.0
            return False
        now = time.monotonic()
        if not force and now < self._daemon_retry_after:
            return self._daemon_available
        res = self._try_daemon_call("ping", None, timeout_s=0.15)
        self._daemon_available = bool(res and res.get("ok"))
        # Back off 30s on stale/unresponsive socket so get_state() never stalls repeatedly
        self._daemon_retry_after = now + (15.0 if self._daemon_available else 30.0)
        return self._daemon_available

    def _try_daemon_call(self, cmd: str, args: Optional[Dict[str, Any]] = None, timeout_s: float = 2.0) -> Optional[Dict[str, Any]]:
        if not self._daemon_socket or not os.path.exists(self._daemon_socket):
            return None
        try:
            with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as sock:
                sock.settimeout(timeout_s)
                sock.connect(self._daemon_socket)
                payload = json.dumps({"Cmd": cmd, "Args": args}) + "\n"
                sock.sendall(payload.encode("utf-8"))
                chunks: List[bytes] = []
                total = 0
                while total < 16384:
                    data = sock.recv(4096)
                    if not data:
                        break
                    chunks.append(data)
                    total += len(data)
                    if b"\n" in data:
                        break
            raw = b"".join(chunks).decode("utf-8", errors="ignore").strip()
            if not raw:
                return None
            parsed = json.loads(raw)
            return {"ok": bool(parsed.get("Ok", parsed.get("ok", False))), "message": str(parsed.get("Message", parsed.get("message", "")))}
        except Exception:
            self._daemon_available = False
            self._daemon_retry_after = time.monotonic() + 30.0
            return None

    # ==================== HARDWARE DISCOVERY ====================

    def _discover_hardware(self) -> None:
        dmi = self.sys_root / "devices" / "virtual" / "dmi" / "id"
        self.device_name = self._read_str(dmi / "product_name") or self._read_str(dmi / "sys_vendor")

        armoury = self.sys_root / "class" / "firmware-attributes" / "asus-armoury" / "attributes"
        if (armoury / "ppt_pl1_spl").is_dir():
            self.armoury_dir = armoury

        asus_wmi = self.sys_root / "devices" / "platform" / "asus-nb-wmi"
        if asus_wmi.is_dir():
            self.asus_wmi_dir = asus_wmi

        # hwmon scan
        hw_root = self.sys_root / "class" / "hwmon"
        if hw_root.is_dir():
            for d in sorted(hw_root.iterdir()):
                name = self._read_str(d / "name").lower()
                if name == "asus" and ((d / "fan1_input").exists() or (d / "fan2_input").exists()):
                    self.asus_fan_hwmon = d
                elif name == "asus_custom_fan_curve" and (d / "pwm1_auto_point1_temp").exists():
                    self.asus_curve_hwmon = d
                elif name in ("k10temp", "coretemp", "zenpower"):
                    self.k10temp_hwmon = d

        # power_supply scan
        psy_root = self.sys_root / "class" / "power_supply"
        if psy_root.is_dir():
            for d in sorted(psy_root.iterdir()):
                bn = d.name.upper()
                ptype = self._read_str(d / "type").lower()
                if self.battery_dir is None and (bn.startswith("BAT") or ptype == "battery"):
                    self.battery_dir = d
                elif self.ac_dir is None and (bn.startswith("AC") or bn.startswith("ADP") or ptype == "mains"):
                    self.ac_dir = d

        # platform-profile scan
        pp_root = self.sys_root / "class" / "platform-profile"
        if pp_root.is_dir():
            dirs = sorted(pp_root.iterdir())
            pref = next((d for d in dirs if "asus" in self._read_str(d / "name").lower()), dirs[0] if dirs else None)
            if pref and (pref / "profile").exists():
                self.platform_profile_file = pref / "profile"
                if (pref / "choices").exists():
                    self.platform_profile_choices = pref / "choices"
        if self.platform_profile_file is None:
            legacy = self.sys_root / "firmware" / "acpi" / "platform_profile"
            if legacy.exists():
                self.platform_profile_file = legacy
                ch = self.sys_root / "firmware" / "acpi" / "platform_profile_choices"
                if ch.exists():
                    self.platform_profile_choices = ch

        # CPU frequency bounds, thread count, governors
        cpu_root = self.sys_root / "devices" / "system" / "cpu"
        if cpu_root.is_dir():
            cpu_dirs = [d for d in cpu_root.glob("cpu*") if d.name[3:].isdigit()]
            self.cpu_threads_total = len(cpu_dirs)
            c0 = cpu_root / "cpu0" / "cpufreq"
            lo_khz = self._read_int(c0 / "cpuinfo_min_freq", 0)
            hi_khz = self._read_int(c0 / "cpuinfo_max_freq", 0)
            if lo_khz > 0 and hi_khz > lo_khz:
                self.cpu_min_mhz = max(400, (lo_khz // 100000) * 100)
                # Keep slider max strictly below hw_max (minus 50MHz margin) so every cap value is a real cap
                self.cpu_max_mhz = max(self.cpu_min_mhz + 200, ((hi_khz - 50000) // 100000) * 100)

        # Joystick / handheld RGB LED scan
        leds_root = self.sys_root / "class" / "leds"
        if leds_root.is_dir():
            preferred = leds_root / "ally:rgb:joystick_rings"
            if preferred.is_dir():
                self.rgb_led_dir = preferred
            else:
                for d in sorted(leds_root.iterdir()):
                    low_n = d.name.lower()
                    if ("rgb" in low_n and ("joystick" in low_n or "ally" in low_n or "legion" in low_n)) and (d / "multi_intensity").exists():
                        self.rgb_led_dir = d
                        break
            if self.rgb_led_dir is not None:
                self._rgb_max_brightness = max(1, self._read_int(self.rgb_led_dir / "max_brightness", 255))
                max_int_tokens = self._read_str(self.rgb_led_dir / "multi_max_intensity").split()
                if max_int_tokens:
                    try:
                        vals = [int(t) for t in max_int_tokens]
                        self._rgb_packed_24bit = any(v > 255 for v in vals)
                        self._rgb_zone_count = len(vals)
                    except ValueError:
                        self._rgb_packed_24bit = False
                        self._rgb_zone_count = 3

        # AMD DRM scan
        drm_root = self.sys_root / "class" / "drm"
        if drm_root.is_dir():
            for card in sorted(drm_root.glob("card*")):
                if "-" in card.name:
                    continue
                dev = card / "device"
                if self._read_str(dev / "vendor").lower() != "0x1002":
                    continue
                self.drm_dev = dev
                hw_dir = dev / "hwmon"
                if hw_dir.is_dir():
                    subs = sorted(hw_dir.iterdir())
                    if subs:
                        self.drm_hwmon = subs[0]
                self._parse_od_range(dev / "pp_od_clk_voltage")
                break

        # Determine TDP backend and bounds
        if self.armoury_dir:
            self.backend = "ASUS Armoury"
            self.supports_tdp = True
            self.spl_min, self.spl_max = self._read_armoury_bounds("ppt_pl1_spl", 7, 35)
            self.sppt_min, self.sppt_max = self._read_armoury_bounds("ppt_pl2_sppt", 14, 45)
            self.fppt_min, self.fppt_max = self._read_armoury_bounds("ppt_pl3_fppt", 19, 55)
        elif self.asus_wmi_dir and (self.asus_wmi_dir / "ppt_pl1_spl").exists():
            self.backend = "ASUS WMI"
            self.supports_tdp = True
            self.spl_min, self.spl_max = 7, 30
            self.sppt_min, self.sppt_max = 10, 43
            self.fppt_min, self.fppt_max = 15, 53
        elif self.drm_hwmon and (self.drm_hwmon / "power1_cap").exists():
            self.backend = "Steam Deck"
            self.supports_tdp = True
            self.spl_min, self.spl_max = 3, 15
            self.sppt_min, self.sppt_max = 3, 15
            self.fppt_min, self.fppt_max = 3, 15
        elif shutil.which("ryzenadj"):
            self.backend = "RyzenAdj"
            self.supports_tdp = True
            self.spl_min, self.spl_max = 5, 35
            self.sppt_min, self.sppt_max = 8, 45
            self.fppt_min, self.fppt_max = 10, 54

        low = self.device_name.lower()
        self.is_handheld = any(
            k in low for k in ("ally", "rc71", "rc72", "rc73", "jupiter", "galileo", "steam deck", "legion go", "ayaneo", "gpd", "claw")
        ) or self.armoury_dir is not None or self.asus_curve_hwmon is not None

    def _read_armoury_bounds(self, attr: str, fb_min: int, fb_max: int) -> Tuple[int, int]:
        assert self.armoury_dir is not None
        lo = self._read_int(self.armoury_dir / attr / "min_value", fb_min)
        hi = self._read_int(self.armoury_dir / attr / "max_value", fb_max)
        return (lo, hi) if lo > 0 and hi >= lo else (fb_min, fb_max)

    def _parse_od_range(self, od_file: Path) -> None:
        text = self._read_str(od_file)
        m = re.search(r"SCLK:\s*(\d+)\s*Mhz\s+(\d+)\s*Mhz", text, re.IGNORECASE)
        if m:
            lo, hi = int(m.group(1)), int(m.group(2))
            if hi > lo:
                self.gpu_min_mhz, self.gpu_max_mhz = lo, hi

    def _parse_od_current_sclk(self) -> Tuple[int, int]:
        if not self.drm_dev:
            return (0, 0)
        text = self._read_str(self.drm_dev / "pp_od_clk_voltage")
        m0 = re.search(r"^\s*0:\s*(\d+)\s*Mhz", text, re.IGNORECASE | re.MULTILINE)
        m1 = re.search(r"^\s*1:\s*(\d+)\s*Mhz", text, re.IGNORECASE | re.MULTILINE)
        if m0 and m1:
            return (int(m0.group(1)), int(m1.group(1)))
        return (0, 0)

    def _read_hw_fan_curve(self, idx: int = 1) -> List[Dict[str, int]]:
        if not self.asus_curve_hwmon:
            return copy.deepcopy(FAN_CURVE_PRESETS["balanced"])
        pts: List[Dict[str, int]] = []
        for pt_i in range(1, 9):
            tf = self.asus_curve_hwmon / f"pwm{idx}_auto_point{pt_i}_temp"
            pf = self.asus_curve_hwmon / f"pwm{idx}_auto_point{pt_i}_pwm"
            if not tf.exists() or not pf.exists():
                break
            temp_c = self._read_int(tf, 50)
            pwm = self._read_int(pf, 0)
            pct = max(0, min(100, round(pwm * 100 / 255)))
            pts.append({"tempC": temp_c, "pct": pct})
        return pts if len(pts) == 8 else copy.deepcopy(FAN_CURVE_PRESETS["balanced"])

    # ==================== TELEMETRY & STATE ====================

    def get_presets(self) -> List[Dict[str, Any]]:
        def cl(v: int, lo: int, hi: int) -> int:
            return max(lo, min(hi, v))

        return [
            {
                "id": "silent",
                "name": "Silent",
                "splW": cl(10, self.spl_min, self.spl_max),
                "spptW": cl(14, self.sppt_min, self.sppt_max),
                "fpptW": cl(19, self.fppt_min, self.fppt_max),
                "thermalProfile": "quiet",
                "cpuBoost": False,
                "cpuEpp": "power",
                "fanPreset": "whisper",
            },
            {
                "id": "balanced",
                "name": "Balanced",
                "splW": cl(17, self.spl_min, self.spl_max),
                "spptW": cl(22, self.sppt_min, self.sppt_max),
                "fpptW": cl(25, self.fppt_min, self.fppt_max),
                "thermalProfile": "balanced",
                "cpuBoost": True,
                "cpuEpp": "balance_power",
                "fanPreset": "balanced",
            },
            {
                "id": "performance",
                "name": "Perf",
                "splW": cl(25, self.spl_min, self.spl_max),
                "spptW": cl(35, self.sppt_min, self.sppt_max),
                "fpptW": cl(45, self.fppt_min, self.fppt_max),
                "thermalProfile": "performance",
                "cpuBoost": True,
                "cpuEpp": "balance_performance",
                "fanPreset": "cool",
            },
            {
                "id": "turbo",
                "name": "Turbo",
                "splW": self.spl_max,
                "spptW": self.sppt_max,
                "fpptW": self.fppt_max,
                "thermalProfile": "performance",
                "cpuBoost": True,
                "cpuEpp": "performance",
                "fanPreset": "cool",
            },
        ]

    def get_state(self) -> Dict[str, Any]:
        self._reload_if_changed()

        spl, sppt, fppt = self.spl_max, self.sppt_max, self.fppt_max
        if self.armoury_dir:
            spl = self._read_int(self.armoury_dir / "ppt_pl1_spl" / "current_value", self.spl_max)
            sppt = self._read_int(self.armoury_dir / "ppt_pl2_sppt" / "current_value", self.sppt_max)
            fppt = self._read_int(self.armoury_dir / "ppt_pl3_fppt" / "current_value", self.fppt_max)
        elif self.asus_wmi_dir:
            spl = self._read_int(self.asus_wmi_dir / "ppt_pl1_spl", self.spl_max)
            sppt = self._read_int(self.asus_wmi_dir / "ppt_pl2_sppt", self.sppt_max)
            fppt = self._read_int(self.asus_wmi_dir / "ppt_fppt", self.fppt_max)
        elif self.drm_hwmon and (self.drm_hwmon / "power1_cap").exists():
            cap = self._read_int(self.drm_hwmon / "power1_cap", 15_000_000)
            spl = sppt = fppt = round(cap / 1_000_000)

        on_ac = bool(self.ac_dir and self._read_int(self.ac_dir / "online", 0) == 1)
        is_docked = self.is_docked(on_ac_override=on_ac)

        bat_pct, bat_status, bat_draw_w, bat_cycles = 0, "Unknown", 0.0, 0
        e_now_wh, e_full_wh, e_des_wh, bat_health = 0.0, 0.0, 0.0, 100.0
        charge_lim, supports_charge_lim = 100, False
        if self.battery_dir:
            bat_pct = self._read_int(self.battery_dir / "capacity", 0)
            bat_status = self._read_str(self.battery_dir / "status") or "Unknown"
            p_now = self._read_int(self.battery_dir / "power_now", 0)
            if p_now > 0:
                bat_draw_w = round(p_now / 1_000_000.0, 1)
            bat_cycles = self._read_int(self.battery_dir / "cycle_count", 0)
            e_now_wh = round(self._read_int(self.battery_dir / "energy_now", 0) / 1_000_000.0, 2)
            e_full_wh = round(self._read_int(self.battery_dir / "energy_full", 0) / 1_000_000.0, 2)
            e_des_wh = round(self._read_int(self.battery_dir / "energy_full_design", 0) / 1_000_000.0, 2)
            if e_full_wh > 0 and e_des_wh > 0:
                bat_health = round(min(100.0, e_full_wh * 100.0 / e_des_wh), 1)
            t_file = self.battery_dir / "charge_control_end_threshold"
            if t_file.exists():
                supports_charge_lim = True
                charge_lim = self._read_int(t_file, 100)

        battery_bypass = on_ac and bat_status.lower() in ("not charging", "full")

        apu_w, gpu_temp, gpu_busy, gpu_clk = 0.0, 0, 0, 0
        vram_used_mb, vram_total_mb = 0, 0
        if self.drm_hwmon:
            p_avg = self._read_int(self.drm_hwmon / "power1_average", 0) or self._read_int(self.drm_hwmon / "power1_input", 0)
            if p_avg > 0:
                apu_w = round(p_avg / 1_000_000.0, 1)
            t_raw = self._read_int(self.drm_hwmon / "temp1_input", 0)
            if t_raw > 0:
                gpu_temp = round(t_raw / 1000.0)
            f_raw = self._read_int(self.drm_hwmon / "freq1_input", 0)
            if f_raw > 0:
                gpu_clk = round(f_raw / 1_000_000.0)
        if self.drm_dev:
            gpu_busy = self._read_int(self.drm_dev / "gpu_busy_percent", 0)
            vu = self._read_int(self.drm_dev / "mem_info_vram_used", 0)
            vt = self._read_int(self.drm_dev / "mem_info_vram_total", 0)
            if vt > 0:
                vram_used_mb = round(vu / (1024 * 1024))
                vram_total_mb = round(vt / (1024 * 1024))

        cpu_temp = 0
        if self.k10temp_hwmon:
            ct = self._read_int(self.k10temp_hwmon / "temp1_input", 0)
            if ct > 0:
                cpu_temp = round(ct / 1000.0)

        est_minutes = 0
        if e_now_wh > 0:
            eff_draw = bat_draw_w if (not on_ac and bat_draw_w >= 1.5) else max(6.0, apu_w + 5.5)
            est_minutes = max(0, min(999, round((e_now_wh / eff_draw) * 60.0)))

        cpu_root = self.sys_root / "devices" / "system" / "cpu"
        cpu_boost = self._read_int(cpu_root / "cpufreq" / "boost", 1) == 1
        cpu_epp = self._read_str(cpu_root / "cpu0" / "cpufreq" / "energy_performance_preference") or "balance_performance"
        smt_ctrl = cpu_root / "smt" / "control"
        smt_supported = smt_ctrl.exists()
        smt_enabled = (self._read_str(smt_ctrl).lower() != "off") if smt_supported else True
        threads_online = self._count_online_cpus()

        cur_max_khz = self._read_int(cpu_root / "cpu0" / "cpufreq" / "scaling_max_freq", 0)
        hw_max_khz = self._read_int(cpu_root / "cpu0" / "cpufreq" / "cpuinfo_max_freq", 0)
        if cur_max_khz > 0 and hw_max_khz > 0 and cur_max_khz < (hw_max_khz - 50000):
            cpu_max_cap_mhz = int(round(cur_max_khz / 1000.0 / 100.0) * 100)
        else:
            cpu_max_cap_mhz = 0

        gpu_mode = self._read_str(self.drm_dev / "power_dpm_force_performance_level") if self.drm_dev else "auto"
        if gpu_mode == "manual" and self._gpu_locked_max == 0:
            od_lo, od_hi = self._parse_od_current_sclk()
            if od_hi > 0:
                self._gpu_locked_min = od_lo
                self._gpu_locked_max = od_hi
        elif gpu_mode == "auto":
            self._gpu_locked_min = 0
            self._gpu_locked_max = 0

        f1_rpm = self._read_int(self.asus_fan_hwmon / "fan1_input", 0) if self.asus_fan_hwmon else 0
        f2_rpm = self._read_int(self.asus_fan_hwmon / "fan2_input", 0) if self.asus_fan_hwmon else 0
        ec_curve_on = bool(self.asus_curve_hwmon and self._read_int(self.asus_curve_hwmon / "pwm1_enable", 2) == 1)
        fan_preset_name = self.settings["fanCurve"]["preset"] if ec_curve_on else "auto"
        fan_curve_pts = (
            self._read_hw_fan_curve(1)
            if ec_curve_on
            else copy.deepcopy(FAN_CURVE_PRESETS.get(fan_preset_name, FAN_CURVE_PRESETS["balanced"]))
        )

        supports_boot = bool(self.armoury_dir and (self.armoury_dir / "boot_sound" / "current_value").exists())
        boot_sound = self._read_int(self.armoury_dir / "boot_sound" / "current_value", 1) == 1 if supports_boot and self.armoury_dir else True
        supports_mcu = bool(self.armoury_dir and (self.armoury_dir / "mcu_powersave" / "current_value").exists())
        mcu_save = self._read_int(self.armoury_dir / "mcu_powersave" / "current_value", 1) == 1 if supports_mcu and self.armoury_dir else True

        with self._lock:
            per_game_enabled = False
            if self.active_game_id:
                gp = self.settings.get("perGameProfiles", {}).get(self.active_game_id)
                per_game_enabled = bool(gp and gp.get("enabled"))

            power_src_tag = "DOCK" if (is_docked and self.settings.get("dockedAutoSwitch", True)) else ("AC" if on_ac else "BAT")
            scope_label = f"{self.active_game_name or 'Game'} • {power_src_tag}" if per_game_enabled else f"Global • {power_src_tag}"
            active_preset_id = str(self._get_active_profile_slot(on_ac_override=on_ac, docked_override=is_docked).get("presetId", "custom"))

        # Poll real frametimes (zero-injection Gamescope stats.pipe / MangoHud CSV)
        ft = self.frametimes.poll()
        eff_sys_w = bat_draw_w if (not on_ac and bat_draw_w >= 1.5) else max(6.0, apu_w + 5.5)
        live_fps_per_w = round(float(ft["fps"]) / eff_sys_w, 2) if ft["available"] and eff_sys_w > 0 else 0.0

        # Check for external power daemon TDP overwrites
        self.check_tdp_conflict(current_spl_override=spl)

        auto_cfg = self._get_active_autotdp_cfg()
        auto_en = bool(auto_cfg.get("enabled", False))
        auto_max = int(auto_cfg.get("maxW", self.spl_max))
        saved_w = max(0, auto_max - spl) if auto_en else 0
        lsfg_st = self.tools.get_lsfg_state(self.active_game_id)
        lsfg_sync = bool(auto_cfg.get("lsfgAutoSync", True))
        raw_target_fps = max(24, min(144, int(auto_cfg.get("targetFps", 60))))
        eff_target_fps = self._compute_effective_target_fps(raw_target_fps, lsfg_sync, lsfg_st)

        saved_games: List[Dict[str, Any]] = []
        for gid, gdata in sorted(self.settings.get("perGameProfiles", {}).items(), key=lambda kv: str(kv[1].get("name", kv[0])).lower()):
            if not isinstance(gdata, dict):
                continue
            saved_games.append({
                "appId": str(gid),
                "name": str(gdata.get("name") or f"App {gid}"),
                "enabled": bool(gdata.get("enabled", False)),
                "batSplW": int(gdata.get("batteryProfile", {}).get("splW", 17)),
                "acSplW": int(gdata.get("acProfile", {}).get("splW", 25)),
            })

        rgb_cfg = self.settings.get("rgb", {"mode": "system", "colorHex": "#22D3EE", "brightnessPct": 50, "sleepAnimation": False})
        supports_sleep_anim = bool(self.rgb_led_dir and (self.rgb_led_dir / "sleep_animation").exists())
        live_sleep_anim = (
            self._read_int(self.rgb_led_dir / "sleep_animation", 0) == 1
            if supports_sleep_anim and self.rgb_led_dir
            else bool(rgb_cfg.get("sleepAnimation", False))
        )

        bl_supported, screen_off = self.tools.get_screen_off()
        upd_info = self.tools.get_cached_update()

        return {
            "isHandheld": self.is_handheld,
            "deviceName": self.device_name or "Linux Handheld",
            "backend": self.backend,
            "daemonConnected": self._is_daemon_available(),
            "pluginVersion": upd_info.get("currentVersion", "0.0.0"),
            "updateAvailable": bool(upd_info.get("hasUpdate", False)),
            "latestVersion": upd_info.get("latestVersion", ""),
            "supportsScreenOff": bl_supported,
            "screenOff": screen_off,
            "supportsTdp": self.supports_tdp,
            "splW": spl,
            "spptW": sppt,
            "fpptW": fppt,
            "splMinW": self.spl_min,
            "splMaxW": self.spl_max,
            "spptMinW": self.sppt_min,
            "spptMaxW": self.sppt_max,
            "fpptMinW": self.fppt_min,
            "fpptMaxW": self.fppt_max,
            "thermalProfile": self._read_str(self.platform_profile_file) if self.platform_profile_file else "balanced",
            "onAcPower": on_ac,
            "isDocked": is_docked,
            "batteryPct": bat_pct,
            "batteryStatus": bat_status,
            "batteryDrawW": bat_draw_w,
            "batteryHealthPct": bat_health,
            "batteryCycles": bat_cycles,
            "batteryBypass": battery_bypass,
            "energyNowWh": e_now_wh,
            "energyFullWh": e_full_wh,
            "estimatedMinutes": est_minutes,
            "apuPowerW": apu_w,
            "cpuTempC": cpu_temp,
            "gpuTempC": gpu_temp,
            "gpuBusyPct": gpu_busy,
            "gpuClockMhz": gpu_clk,
            "gpuMinRangeMhz": self.gpu_min_mhz,
            "gpuMaxRangeMhz": self.gpu_max_mhz,
            "gpuClockMode": gpu_mode or "auto",
            "gpuLockedMinMhz": self._gpu_locked_min,
            "gpuLockedMaxMhz": self._gpu_locked_max,
            "vramUsedMb": vram_used_mb,
            "vramTotalMb": vram_total_mb,
            "cpuBoost": cpu_boost,
            "cpuEpp": cpu_epp,
            "smtSupported": smt_supported,
            "smtEnabled": smt_enabled,
            "cpuThreadsTotal": self.cpu_threads_total,
            "cpuThreadsOnline": threads_online,
            "cpuMinRangeMhz": self.cpu_min_mhz,
            "cpuMaxRangeMhz": self.cpu_max_mhz,
            "cpuMaxClockMhz": cpu_max_cap_mhz,
            "fan1Rpm": f1_rpm,
            "fan2Rpm": f2_rpm,
            "supportsEcFans": self.asus_curve_hwmon is not None,
            "ecFansEnabled": ec_curve_on,
            "fanPreset": fan_preset_name,
            "fanCurvePoints": fan_curve_pts,
            "supportsChargeLimit": supports_charge_lim,
            "chargeLimitPct": charge_lim,
            "supportsBootSound": supports_boot,
            "bootSound": boot_sound,
            "supportsMcuPowersave": supports_mcu,
            "mcuPowersave": mcu_save,
            "supportsRgb": self.rgb_led_dir is not None,
            "supportsRgbSleepAnim": supports_sleep_anim,
            "rgb": {
                "mode": str(rgb_cfg.get("mode", "system")),
                "colorHex": str(rgb_cfg.get("colorHex", "#22D3EE")),
                "brightnessPct": int(rgb_cfg.get("brightnessPct", 50)),
                "sleepAnimation": live_sleep_anim,
            },
            "acAutoSwitch": bool(self.settings.get("acAutoSwitch", True)),
            "dockedAutoSwitch": bool(self.settings.get("dockedAutoSwitch", True)),
            "tdpGuard": bool(self.settings.get("tdpGuard", False)),
            "resumeReapply": bool(self.settings.get("resumeReapply", True)),
            "resumeCount": self.resume_count,
            "activeGameId": self.active_game_id,
            "activeGameName": self.active_game_name,
            "gamePaused": self.tools.is_game_paused(self.active_game_id),
            "lsfg": lsfg_st,
            "fpsOverlay": self.tools.get_fps_overlay_state(),
            "perGameEnabled": per_game_enabled,
            "activeScopeLabel": scope_label,
            "activePresetId": active_preset_id,
            "savedPerGameProfiles": saved_games,
            "presets": self.get_presets(),
            "frametime": {
                "available": bool(ft["available"]),
                "source": str(ft["source"]),
                "fps": float(ft["fps"]),
                "low1Fps": float(ft["low1Fps"]),
                "frametimeMs": float(ft["frametimeMs"]),
                "fpsPerWatt": live_fps_per_w,
            },
            "autoTdp": {
                "enabled": auto_en,
                "targetFps": raw_target_fps,
                "effectiveTargetFps": eff_target_fps,
                "lsfgAutoSync": lsfg_sync,
                "minW": int(auto_cfg.get("minW", 8)),
                "maxW": auto_max,
                "perGame": per_game_enabled,
                "mode": self._autotdp_mode if auto_en else "off",
                "status": self._autotdp_status if auto_en else "Off",
                "savedWatts": saved_w,
            },
            "conflicts": {
                "detectedDaemons": list(self.detected_power_daemons),
                "conflictDetected": self.conflict_detected,
                "conflictDetail": self.conflict_detail,
                "conflictCount": self.conflict_count,
                "guardEnforcements": self.guard_enforcements,
            },
        }

    def _count_online_cpus(self) -> int:
        cpu_root = self.sys_root / "devices" / "system" / "cpu"
        if not cpu_root.is_dir():
            return 0
        online = 0
        for d in cpu_root.glob("cpu*"):
            if not d.name[3:].isdigit():
                continue
            on_f = d / "online"
            if not on_f.exists() or self._read_int(on_f, 1) == 1:
                online += 1
        return online

    # ==================== WRITE CONTROLS ====================

    def apply_preset(self, preset_id: str) -> Dict[str, Any]:
        preset = next((p for p in self.get_presets() if p["id"] == preset_id), None)
        if not preset:
            return {"ok": False, "message": f"Unknown preset '{preset_id}'"}
        cur = self._get_active_profile_slot()
        prof = {
            "presetId": preset["id"],
            "splW": preset["splW"],
            "spptW": preset["spptW"],
            "fpptW": preset["fpptW"],
            "thermalProfile": preset["thermalProfile"],
            "cpuBoost": preset["cpuBoost"],
            "cpuSmt": bool(cur.get("cpuSmt", True)),
            "cpuMaxClockMhz": int(cur.get("cpuMaxClockMhz", 0)),
            "cpuGovernor": str(cur.get("cpuGovernor", "")),
            "cpuEpp": preset["cpuEpp"],
            "gpuClockMinMhz": 0,
            "gpuClockMaxMhz": 0,
            "fanPreset": preset["fanPreset"],
        }
        # Manual preset explicitly overrides AutoTDP so AutoTDP does not clobber it 1.5s later
        auto_cfg = self._get_active_autotdp_cfg()
        if auto_cfg.get("enabled"):
            auto_cfg["enabled"] = False
            self._autotdp_mode = "off"
            self._autotdp_status = "Off"
        res = self.apply_profile(prof, save=True)
        self.tick_rgb(force=True)
        return res

    def apply_profile(self, prof: Dict[str, Any], save: bool = True) -> Dict[str, Any]:
        if prof.get("thermalProfile"):
            prev_tp = self._read_str(self.platform_profile_file) if self.platform_profile_file else ""
            tp_res = self.set_thermal_profile(str(prof["thermalProfile"]))
            # ASUS EC firmware resets PPT ~100-150ms asynchronously after platform_profile changes
            if tp_res.get("ok") and str(self.sys_root) == "/sys" and prev_tp != str(prof["thermalProfile"]).strip().lower():
                time.sleep(0.18)
        tdp_res = self.set_tdp(
            int(prof["splW"]),
            int(prof.get("spptW", prof["splW"] + 5)),
            int(prof.get("fpptW", prof["splW"] + 10)),
            save=False,
        )
        if not tdp_res["ok"]:
            return tdp_res
        if "cpuSmt" in prof:
            self.set_smt(bool(prof["cpuSmt"]), save=False)
        self.set_cpu_boost(bool(prof.get("cpuBoost", True)), save=False)
        if "cpuMaxClockMhz" in prof:
            self.set_cpu_max_clock(int(prof.get("cpuMaxClockMhz", 0)), save=False)
        if prof.get("cpuEpp"):
            self.set_cpu_epp(str(prof["cpuEpp"]), save=False)
        self.set_gpu_clock(int(prof.get("gpuClockMinMhz", 0)), int(prof.get("gpuClockMaxMhz", 0)), save=False)
        if self.asus_curve_hwmon and prof.get("fanPreset"):
            self.set_fan_preset(str(prof["fanPreset"]), save=False)

        if save:
            self._save_active_slot(prof)
        return {"ok": True, "message": f"{prof.get('presetId', 'Custom').title()} active • {prof['splW']}W SPL"}

    def _read_current_spl(self) -> int:
        if self.armoury_dir:
            return self._read_int(self.armoury_dir / "ppt_pl1_spl" / "current_value", self.spl_max)
        if self.asus_wmi_dir:
            return self._read_int(self.asus_wmi_dir / "ppt_pl1_spl", self.spl_max)
        if self.drm_hwmon and (self.drm_hwmon / "power1_cap").exists():
            return round(self._read_int(self.drm_hwmon / "power1_cap", self.spl_max * 1_000_000) / 1_000_000)
        return self.spl_max

    def set_tdp(self, spl: int, sppt: Optional[int] = None, fppt: Optional[int] = None, save: bool = True) -> Dict[str, Any]:
        cur_spl = self._read_current_spl()
        c_spl = max(self.spl_min, min(self.spl_max, int(spl)))
        sppt_lo = min(max(self.sppt_min, c_spl), self.sppt_max)
        c_sppt = max(sppt_lo, min(self.sppt_max, int(sppt if sppt is not None else c_spl + 5)))
        fppt_lo = min(max(self.fppt_min, c_sppt), self.fppt_max)
        c_fppt = max(fppt_lo, min(self.fppt_max, int(fppt if fppt is not None else c_spl + 10)))
        raising = c_spl >= cur_spl

        try:
            d_res = self._try_daemon_call("hh_set_tdp", {"splW": c_spl, "spptW": c_sppt, "fpptW": c_fppt}) if self._is_daemon_available() else None
            if d_res is not None and d_res["ok"]:
                pass
            elif self.armoury_dir:
                f_spl = self.armoury_dir / "ppt_pl1_spl" / "current_value"
                f_sppt = self.armoury_dir / "ppt_pl2_sppt" / "current_value"
                f_fppt = self.armoury_dir / "ppt_pl3_fppt" / "current_value"
                if raising:
                    self._write_str(f_fppt, str(c_fppt))
                    self._write_str(f_sppt, str(c_sppt))
                    self._write_str(f_spl, str(c_spl))
                else:
                    self._write_str(f_spl, str(c_spl))
                    self._write_str(f_sppt, str(c_sppt))
                    self._write_str(f_fppt, str(c_fppt))
            elif self.asus_wmi_dir and (self.asus_wmi_dir / "ppt_pl1_spl").exists():
                f_spl = self.asus_wmi_dir / "ppt_pl1_spl"
                f_sppt = self.asus_wmi_dir / "ppt_pl2_sppt"
                f_fppt = self.asus_wmi_dir / "ppt_fppt"
                if raising:
                    if f_fppt.exists():
                        self._write_str(f_fppt, str(c_fppt))
                    if f_sppt.exists():
                        self._write_str(f_sppt, str(c_sppt))
                    self._write_str(f_spl, str(c_spl))
                else:
                    self._write_str(f_spl, str(c_spl))
                    if f_sppt.exists():
                        self._write_str(f_sppt, str(c_sppt))
                    if f_fppt.exists():
                        self._write_str(f_fppt, str(c_fppt))
            elif self.drm_hwmon and (self.drm_hwmon / "power1_cap").exists():
                self._write_str(self.drm_hwmon / "power1_cap", str(c_spl * 1_000_000))
            elif shutil.which("ryzenadj"):
                subprocess.run(
                    ["ryzenadj", f"--stapm-limit={c_spl * 1000}", f"--slow-limit={c_sppt * 1000}", f"--fast-limit={c_fppt * 1000}"],
                    check=True,
                    capture_output=True,
                    timeout=3,
                )
            else:
                return {"ok": False, "message": "No supported handheld TDP interface detected."}

            self._expected_spl = c_spl
            self._expected_sppt = c_sppt
            self._expected_fppt = c_fppt
            self.conflict_detected = False
            self.conflict_detail = ""

            if save:
                # User manual TDP drag disables AutoTDP so AutoTDP does not fight the slider
                auto_cfg = self._get_active_autotdp_cfg()
                if auto_cfg.get("enabled"):
                    auto_cfg["enabled"] = False
                    self._autotdp_mode = "off"
                    self._autotdp_status = "Off"
                slot = self._get_active_profile_slot()
                slot["presetId"] = "custom"
                slot["splW"] = c_spl
                slot["spptW"] = c_sppt
                slot["fpptW"] = c_fppt
                self._save_settings()
            return {"ok": True, "message": f"TDP {c_spl}W / {c_sppt}W / {c_fppt}W"}
        except Exception as exc:
            return {"ok": False, "message": f"TDP write failed: {exc}"}

    def set_thermal_profile(self, profile: str) -> Dict[str, Any]:
        if not self.platform_profile_file:
            return {"ok": False, "message": "Platform profile unsupported."}
        target = profile.strip().lower()
        choices = self._read_str(self.platform_profile_choices).split() if self.platform_profile_choices else []
        if choices and target not in choices:
            if target == "quiet" and "low-power" in choices:
                target = "low-power"
            else:
                target = "balanced" if "balanced" in choices else choices[0]
        try:
            d_res = self._try_daemon_call("hh_set_thermal", {"profile": target}) if self._is_daemon_available() else None
            if d_res is not None and d_res["ok"]:
                return d_res
            self._write_str(self.platform_profile_file, target)
            return {"ok": True, "message": f"Thermal profile → {target}"}
        except Exception as exc:
            return {"ok": False, "message": str(exc)}

    def set_fan_preset(self, preset: str, save: bool = True) -> Dict[str, Any]:
        if not self.asus_curve_hwmon:
            return {"ok": False, "message": "asus_custom_fan_curve not available."}
        key = preset.strip().lower()
        try:
            d_res = self._try_daemon_call("hh_set_fan_preset", {"preset": key}) if self._is_daemon_available() else None
            if d_res is not None and d_res["ok"]:
                if save:
                    self.settings["fanCurve"]["enabled"] = key != "auto"
                    self.settings["fanCurve"]["preset"] = key
                    self._get_active_profile_slot()["fanPreset"] = key
                    self._save_settings()
                return d_res
            if key == "auto":
                for idx in (1, 2):
                    ef = self.asus_curve_hwmon / f"pwm{idx}_enable"
                    if ef.exists():
                        self._write_str(ef, "2")
                if save:
                    self.settings["fanCurve"]["enabled"] = False
                    self.settings["fanCurve"]["preset"] = "auto"
                    self._get_active_profile_slot()["fanPreset"] = "auto"
                    self._save_settings()
                return {"ok": True, "message": "Dual fans restored to Factory EC Auto"}

            pts = sanitize_8pt_curve(FAN_CURVE_PRESETS.get(key, FAN_CURVE_PRESETS["balanced"]))
            for idx in (1, 2):
                ef = self.asus_curve_hwmon / f"pwm{idx}_enable"
                if not ef.exists():
                    continue
                for pt_i, pt in enumerate(pts, start=1):
                    pwm255 = max(0, min(255, round(pt["pct"] * 255 / 100)))
                    self._write_str(self.asus_curve_hwmon / f"pwm{idx}_auto_point{pt_i}_temp", str(pt["tempC"]))
                    self._write_str(self.asus_curve_hwmon / f"pwm{idx}_auto_point{pt_i}_pwm", str(pwm255))
                self._write_str(ef, "1")
            if save:
                self.settings["fanCurve"]["enabled"] = True
                self.settings["fanCurve"]["preset"] = key
                self.settings["fanCurve"]["fan1Points"] = pts
                self.settings["fanCurve"]["fan2Points"] = copy.deepcopy(pts)
                self._get_active_profile_slot()["fanPreset"] = key
                self._save_settings()
            return {"ok": True, "message": f"8-pt EC fan curve active ({key}, 0% CPU)"}
        except Exception as exc:
            return {"ok": False, "message": str(exc)}

    def set_cpu_boost(self, enabled: bool, save: bool = True) -> Dict[str, Any]:
        val = "1" if enabled else "0"
        f = self.sys_root / "devices" / "system" / "cpu" / "cpufreq" / "boost"
        try:
            d_res = self._try_daemon_call("hh_set_cpu_boost", {"enabled": bool(enabled)}) if self._is_daemon_available() else None
            if d_res is not None and d_res["ok"]:
                if save:
                    self._get_active_profile_slot()["cpuBoost"] = bool(enabled)
                    self._save_settings()
                return d_res
            if f.exists():
                self._write_str(f, val)
            else:
                cpu_root = self.sys_root / "devices" / "system" / "cpu"
                updated = 0
                for d in cpu_root.glob("cpu*"):
                    if not d.name[3:].isdigit():
                        continue
                    bf = d / "cpufreq" / "boost"
                    if bf.exists():
                        try:
                            self._write_str(bf, val)
                            updated += 1
                        except OSError:
                            pass
                if updated == 0:
                    return {"ok": False, "message": "CPU boost control unavailable."}
            if save:
                self._get_active_profile_slot()["cpuBoost"] = bool(enabled)
                self._save_settings()
            return {"ok": True, "message": f"CPU Boost {'ON' if enabled else 'OFF'}"}
        except Exception as exc:
            return {"ok": False, "message": str(exc)}

    def set_smt(self, enabled: bool, save: bool = True) -> Dict[str, Any]:
        smt_ctrl = self.sys_root / "devices" / "system" / "cpu" / "smt" / "control"
        if not smt_ctrl.exists():
            return {"ok": False, "message": "SMT control unavailable on this kernel."}
        was_off = self._read_str(smt_ctrl).lower() == "off"
        val = "on" if enabled else "off"
        try:
            d_res = self._try_daemon_call("hh_set_smt", {"enabled": bool(enabled)}) if self._is_daemon_available() else None
            if d_res is not None and d_res["ok"]:
                if save:
                    self._get_active_profile_slot()["cpuSmt"] = bool(enabled)
                    self._save_settings()
                return d_res
            self._write_str(smt_ctrl, val)
            if was_off and enabled and str(self.sys_root) == "/sys":
                time.sleep(0.05)
            if save:
                self._get_active_profile_slot()["cpuSmt"] = bool(enabled)
                self._save_settings()
            return {"ok": True, "message": f"SMT {'ON (all threads)' if enabled else 'OFF (physical cores only)'}"}
        except Exception as exc:
            return {"ok": False, "message": f"SMT change failed: {exc}"}

    def set_cpu_max_clock(self, max_mhz: int, save: bool = True) -> Dict[str, Any]:
        cpu_root = self.sys_root / "devices" / "system" / "cpu"
        if not cpu_root.is_dir():
            return {"ok": False, "message": "CPU sysfs unavailable."}
        updated = 0
        applied_mhz = 0
        try:
            d_res = self._try_daemon_call("hh_set_cpu_max_clock", {"maxMhz": int(max_mhz)}) if self._is_daemon_available() else None
            if d_res is not None and d_res["ok"]:
                if save:
                    self._get_active_profile_slot()["cpuMaxClockMhz"] = max(0, int(max_mhz))
                    self._save_settings()
                return d_res
            for d in sorted(cpu_root.glob("cpu*")):
                if not d.name[3:].isdigit():
                    continue
                on_f = d / "online"
                if on_f.exists() and self._read_int(on_f, 1) == 0:
                    continue
                cf = d / "cpufreq"
                sf = cf / "scaling_max_freq"
                if not sf.exists():
                    continue
                hw_min = self._read_int(cf / "cpuinfo_min_freq", self.cpu_min_mhz * 1000)
                hw_max = self._read_int(cf / "cpuinfo_max_freq", self.cpu_max_mhz * 1000)
                if max_mhz <= 0:
                    target_khz = hw_max
                    applied_mhz = 0
                else:
                    target_khz = max(hw_min, min(hw_max, int(max_mhz) * 1000))
                    applied_mhz = int(round(target_khz / 1000.0))
                try:
                    self._write_str(sf, str(target_khz))
                    updated += 1
                except OSError:
                    pass
            if updated == 0:
                return {"ok": False, "message": "CPU scaling_max_freq unavailable."}
            if save:
                self._get_active_profile_slot()["cpuMaxClockMhz"] = applied_mhz
                self._save_settings()
            msg = f"CPU Max Clock → {applied_mhz} MHz" if applied_mhz > 0 else "CPU Max Clock → Uncapped"
            return {"ok": True, "message": msg}
        except Exception as exc:
            return {"ok": False, "message": str(exc)}

    def set_cpu_epp(self, epp: str, save: bool = True) -> Dict[str, Any]:
        cpu_root = self.sys_root / "devices" / "system" / "cpu"
        updated = 0
        try:
            d_res = self._try_daemon_call("hh_set_cpu_epp", {"epp": epp.strip()}) if self._is_daemon_available() else None
            if d_res is not None and d_res["ok"]:
                if save:
                    self._get_active_profile_slot()["cpuEpp"] = epp.strip()
                    self._save_settings()
                return d_res
            for d in cpu_root.glob("cpu*"):
                if not d.name[3:].isdigit():
                    continue
                on_f = d / "online"
                if on_f.exists() and self._read_int(on_f, 1) == 0:
                    continue
                ef = d / "cpufreq" / "energy_performance_preference"
                if ef.exists():
                    try:
                        self._write_str(ef, epp.strip())
                        updated += 1
                    except OSError:
                        pass
            if save and updated > 0:
                self._get_active_profile_slot()["cpuEpp"] = epp.strip()
                self._save_settings()
            return {"ok": updated > 0, "message": f"AMD EPP → {epp} ({updated} threads)"}
        except Exception as exc:
            return {"ok": False, "message": str(exc)}

    def set_gpu_clock(self, min_mhz: int, max_mhz: int, save: bool = True) -> Dict[str, Any]:
        if not self.drm_dev:
            return {"ok": False, "message": "No AMD DRM GPU found."}
        perf = self.drm_dev / "power_dpm_force_performance_level"
        od = self.drm_dev / "pp_od_clk_voltage"
        if not perf.exists() or not od.exists():
            return {"ok": False, "message": "AMD pp_od_clk_voltage unavailable."}
        try:
            lo = 0 if (min_mhz <= 0 and max_mhz <= 0) else max(self.gpu_min_mhz, min(self.gpu_max_mhz, int(min_mhz or self.gpu_min_mhz)))
            hi = 0 if (min_mhz <= 0 and max_mhz <= 0) else max(lo, min(self.gpu_max_mhz, int(max_mhz or lo)))
            d_res = self._try_daemon_call("hh_set_gpu_clock", {"minMhz": lo, "maxMhz": hi}) if self._is_daemon_available() else None
            if d_res is not None and d_res["ok"]:
                self._gpu_locked_min = lo
                self._gpu_locked_max = hi
                if save:
                    slot = self._get_active_profile_slot()
                    slot["gpuClockMinMhz"] = lo
                    slot["gpuClockMaxMhz"] = hi
                    self._save_settings()
                return d_res
            if min_mhz <= 0 and max_mhz <= 0:
                try:
                    self._write_str(od, "r\n")
                    self._write_str(od, "c\n")
                except Exception:
                    pass
                self._write_str(perf, "auto")
                self._gpu_locked_min = 0
                self._gpu_locked_max = 0
                msg = "GPU Clock → Dynamic Auto"
            else:
                lo = max(self.gpu_min_mhz, min(self.gpu_max_mhz, int(min_mhz or self.gpu_min_mhz)))
                hi = max(lo, min(self.gpu_max_mhz, int(max_mhz or lo)))
                self._write_str(perf, "manual")
                self._write_str(od, f"s 0 {lo}\n")
                self._write_str(od, f"s 1 {hi}\n")
                self._write_str(od, "c\n")
                self._gpu_locked_min = lo
                self._gpu_locked_max = hi
                msg = f"GPU Clock pinned → {hi} MHz" if lo == hi else f"GPU Clock → {lo}-{hi} MHz"

            if save:
                slot = self._get_active_profile_slot()
                slot["gpuClockMinMhz"] = self._gpu_locked_min
                slot["gpuClockMaxMhz"] = self._gpu_locked_max
                self._save_settings()
            return {"ok": True, "message": msg}
        except Exception as exc:
            return {"ok": False, "message": str(exc)}

    def set_charge_limit(self, pct: int) -> Dict[str, Any]:
        if not self.battery_dir:
            return {"ok": False, "message": "No battery detected."}
        f = self.battery_dir / "charge_control_end_threshold"
        if not f.exists():
            return {"ok": False, "message": "Charge threshold unsupported."}
        clamped = max(60, min(100, int(pct)))
        try:
            d_res = self._try_daemon_call("hh_set_charge_limit", {"limitPct": clamped}) if self._is_daemon_available() else None
            if d_res is not None and d_res["ok"]:
                self.settings["chargeLimitPct"] = clamped
                self._save_settings()
                return d_res
            self._write_str(f, str(clamped))
            self.settings["chargeLimitPct"] = clamped
            self._save_settings()
            return {"ok": True, "message": f"Charge limit → {clamped}%"}
        except Exception as exc:
            return {"ok": False, "message": str(exc)}

    def set_asus_toggle(self, attr: str, enabled: bool) -> Dict[str, Any]:
        if not self.armoury_dir or attr not in ("boot_sound", "mcu_powersave"):
            return {"ok": False, "message": f"{attr} unavailable."}
        f = self.armoury_dir / attr / "current_value"
        if not f.exists():
            return {"ok": False, "message": f"{attr} unavailable."}
        try:
            d_cmd = "hh_set_boot_sound" if attr == "boot_sound" else "hh_set_mcu_powersave"
            d_res = self._try_daemon_call(d_cmd, {"enabled": bool(enabled)}) if self._is_daemon_available() else None
            if d_res is not None and d_res["ok"]:
                key = "bootSound" if attr == "boot_sound" else "mcuPowersave"
                self.settings[key] = bool(enabled)
                self._save_settings()
                return d_res
            self._write_str(f, "1" if enabled else "0")
            key = "bootSound" if attr == "boot_sound" else "mcuPowersave"
            self.settings[key] = bool(enabled)
            self._save_settings()
            return {"ok": True, "message": f"{attr} → {'ON' if enabled else 'OFF'}"}
        except Exception as exc:
            return {"ok": False, "message": str(exc)}

    def is_external_display_connected(self, force: bool = False) -> bool:
        """Detect connected external HDMI/DP display via /sys/class/drm (excludes internal eDP/DSI)."""
        now = time.monotonic()
        cached_val, cached_ts = self._ext_display_cache
        if not force and (now - cached_ts) < 3.0:
            return cached_val
        drm_root = self.sys_root / "class" / "drm"
        connected = False
        if drm_root.is_dir():
            try:
                for entry in drm_root.iterdir():
                    name = entry.name
                    if "-" not in name:
                        continue
                    conn = name.split("-", 1)[1].upper()
                    if conn.startswith(("EDP", "DSI", "LVDS", "VIRTUAL")):
                        continue
                    if conn.startswith(("HDMI", "DP", "DVI", "VGA")):
                        st_f = entry / "status"
                        if st_f.exists() and self._read_str(st_f).lower() == "connected":
                            connected = True
                            break
            except OSError:
                pass
        self._ext_display_cache = (connected, now)
        return connected

    def is_docked(self, on_ac_override: Optional[bool] = None, force: bool = False) -> bool:
        on_ac = on_ac_override if on_ac_override is not None else bool(self.ac_dir and self._read_int(self.ac_dir / "online", 0) == 1)
        return bool(on_ac and self.is_external_display_connected(force=force))

    def set_ac_auto_switch(self, enabled: bool) -> Dict[str, Any]:
        with self._lock:
            self.settings["acAutoSwitch"] = bool(enabled)
            self._save_settings()
        return {"ok": True, "message": f"AC/Battery Auto-Switch {'ON' if enabled else 'OFF'}"}

    def set_docked_auto_switch(self, enabled: bool) -> Dict[str, Any]:
        with self._lock:
            self.settings["dockedAutoSwitch"] = bool(enabled)
            self._save_settings()
        return {"ok": True, "message": f"Docked Auto-Switch {'ON' if enabled else 'OFF'}"}

    def set_fps_overlay_for_scope(self, level: str) -> Dict[str, Any]:
        res = self.tools.set_fps_overlay(level)
        if res.get("ok"):
            lv = str(res.get("level", level)).strip().lower()
            with self._lock:
                gp = self.settings.get("perGameProfiles", {}).get(self.active_game_id or "") if self.active_game_id else None
                if isinstance(gp, dict) and gp.get("enabled"):
                    gp["fpsOverlayLevel"] = lv
                else:
                    self.settings["fpsOverlayLevel"] = lv
                self._save_settings()
        return res

    def _persist_lsfg_snapshot_to_scope(self) -> None:
        st = self.tools.get_lsfg_state()
        if not st.get("installed"):
            return
        snap = {
            "model": str(st.get("model", "auto")),
            "multiplier": int(st["multiplier"]),
            "flowScalePct": int(st["flowScalePct"]),
            "performanceMode": bool(st["performanceMode"]),
            "pacingMode": str(st.get("pacingMode", "vsync")),
            "hdrMode": bool(st.get("hdrMode", False)),
            "overridePresentMode": bool(st.get("overridePresentMode", True)),
            "preserveSwapchain": bool(st.get("preserveSwapchain", False)),
        }
        with self._lock:
            gp = self.settings.get("perGameProfiles", {}).get(self.active_game_id or "") if self.active_game_id else None
            target = gp if (isinstance(gp, dict) and gp.get("enabled")) else self.settings
            target["lsfgMultiplier"] = snap["multiplier"]
            target["lsfgProfile"] = snap
            self._save_settings()

    def set_lsfg_for_scope(
        self,
        multiplier: Optional[int] = None,
        flow_scale_pct: Optional[int] = None,
        performance_mode: Optional[bool] = None,
        allow_fp16: Optional[bool] = None,
        pacing_mode: Optional[str] = None,
        hdr_mode: Optional[bool] = None,
        override_present_mode: Optional[bool] = None,
        preserve_swapchain: Optional[bool] = None,
        model: Optional[str] = None,
    ) -> Dict[str, Any]:
        res = self.tools.set_lsfg(
            multiplier=multiplier,
            flow_scale_pct=flow_scale_pct,
            performance_mode=performance_mode,
            allow_fp16=allow_fp16,
            pacing_mode=pacing_mode,
            hdr_mode=hdr_mode,
            override_present_mode=override_present_mode,
            preserve_swapchain=preserve_swapchain,
            model=model,
        )
        if res.get("ok"):
            self._persist_lsfg_snapshot_to_scope()
        return res

    def apply_lsfg_preset_for_scope(self, preset_id: str) -> Dict[str, Any]:
        res = self.tools.apply_lsfg_preset(preset_id)
        if res.get("ok"):
            self._persist_lsfg_snapshot_to_scope()
        return res

    def repair_lsfg(self) -> Dict[str, Any]:
        return self.tools.repair_lsfg()

    def set_resume_reapply(self, enabled: bool) -> Dict[str, Any]:
        self.settings["resumeReapply"] = bool(enabled)
        self._save_settings()
        return {"ok": True, "message": f"Resume Re-Apply Guard {'ON' if enabled else 'OFF'}"}

    # ==================== TELEMETRY-REACTIVE JOYSTICK RGB ====================

    def set_rgb(
        self,
        mode: Optional[str] = None,
        color_hex: Optional[str] = None,
        brightness_pct: Optional[int] = None,
        sleep_animation: Optional[bool] = None,
    ) -> Dict[str, Any]:
        if self.rgb_led_dir is None:
            return {"ok": False, "message": "Joystick RGB LED interface not detected."}
        cfg = self.settings.setdefault("rgb", {"mode": "system", "colorHex": "#22D3EE", "brightnessPct": 50, "sleepAnimation": False})
        if mode is not None:
            m = mode.strip().lower()
            if m in ("system", "off", "static", "thermal", "profile", "battery"):
                cfg["mode"] = m
        if color_hex is not None and re.match(r"^#?[0-9a-fA-F]{6}$", color_hex.strip()):
            hx = color_hex.strip()
            cfg["colorHex"] = hx if hx.startswith("#") else f"#{hx}"
        if brightness_pct is not None:
            cfg["brightnessPct"] = max(0, min(100, int(brightness_pct)))
        if sleep_animation is not None:
            cfg["sleepAnimation"] = bool(sleep_animation)
            sa = self.rgb_led_dir / "sleep_animation"
            if sa.exists():
                try:
                    self._write_str(sa, "1" if cfg["sleepAnimation"] else "0")
                except Exception:
                    pass
        self._save_settings()
        if cfg["mode"] == "system":
            self._last_rgb_state = None
            return {"ok": True, "message": "RGB → System (untouched by Electron)"}
        self.tick_rgb(force=True)
        return {"ok": True, "message": f"RGB → {cfg['mode'].title()} ({cfg['brightnessPct']}%)"}

    def tick_rgb(self, force: bool = False) -> None:
        if self.rgb_led_dir is None:
            return
        cfg = self.settings.get("rgb", {})
        mode = str(cfg.get("mode", "system")).lower()
        if mode == "system":
            return
        bright_pct = max(0, min(100, int(cfg.get("brightnessPct", 50))))

        if mode == "off" or bright_pct <= 0:
            payload = (0, "")
            if force or payload != self._last_rgb_state:
                try:
                    self._write_str(self.rgb_led_dir / "brightness", "0")
                    self._last_rgb_state = payload
                except Exception:
                    pass
            return

        if mode == "thermal":
            ct = self._read_int(self.k10temp_hwmon / "temp1_input", 0) // 1000 if self.k10temp_hwmon else 0
            gt = self._read_int(self.drm_hwmon / "temp1_input", 0) // 1000 if self.drm_hwmon else 0
            r, g, b = _temp_to_rgb(max(ct, gt, 45))
        elif mode == "profile":
            slot = self._get_active_profile_slot()
            pid = str(slot.get("presetId", "custom")).lower()
            r, g, b = _parse_hex_rgb(PROFILE_RGB_COLORS.get(pid, "#22D3EE"))
        elif mode == "battery":
            pct = self._read_int(self.battery_dir / "capacity", 80) if self.battery_dir else 80
            if pct > 60:
                r, g, b = (52, 211, 153)
            elif pct >= 30:
                r, g, b = (245, 158, 11)
            else:
                r, g, b = (239, 68, 68)
        else:
            r, g, b = _parse_hex_rgb(str(cfg.get("colorHex", "#22D3EE")))

        b_val = max(1, min(self._rgb_max_brightness, int(round(bright_pct * self._rgb_max_brightness / 100.0))))
        if self._rgb_packed_24bit:
            packed = (r << 16) | (g << 8) | b
            multi_str = " ".join(str(packed) for _ in range(max(1, self._rgb_zone_count)))
        else:
            multi_str = f"{r} {g} {b}"

        payload = (b_val, multi_str)
        if not force and payload == self._last_rgb_state:
            return
        try:
            mi = self.rgb_led_dir / "multi_intensity"
            if mi.exists():
                self._write_str(mi, multi_str)
            self._write_str(self.rgb_led_dir / "brightness", str(b_val))
            self._last_rgb_state = payload
        except Exception:
            pass

    # ==================== SUSPEND / RESUME RE-APPLY ====================

    def on_resume(self) -> Dict[str, Any]:
        if not self.settings.get("resumeReapply", True):
            return {"ok": True, "message": "Resume re-apply disabled."}
        now = time.monotonic()
        if self._last_resume_ts > 0 and (now - self._last_resume_ts) < 4.0:
            return {"ok": True, "message": "Resume already applied."}
        self._last_resume_ts = now

        slot = self._get_active_profile_slot()
        res = self.apply_profile(slot, save=False)

        if self.battery_dir and (self.battery_dir / "charge_control_end_threshold").exists():
            try:
                self._write_str(self.battery_dir / "charge_control_end_threshold", str(int(self.settings.get("chargeLimitPct", 80))))
            except Exception:
                pass
        if self.armoury_dir:
            for attr, key in (("mcu_powersave", "mcuPowersave"), ("boot_sound", "bootSound")):
                f = self.armoury_dir / attr / "current_value"
                if f.exists():
                    try:
                        self._write_str(f, "1" if self.settings.get(key, True) else "0")
                    except Exception:
                        pass
        self.tick_rgb(force=True)
        self.resume_count += 1
        return {"ok": res["ok"], "message": f"Restored {slot['splW']}W & curves after wake"}

    # ==================== AUTOTDP (PER-GAME & GLOBAL TARGET-FPS GOVERNOR) ====================

    def _get_active_autotdp_cfg(self) -> Dict[str, Any]:
        if self.active_game_id:
            gp = self.settings.get("perGameProfiles", {}).get(self.active_game_id)
            if isinstance(gp, dict) and gp.get("enabled"):
                if not isinstance(gp.get("autoTdp"), dict):
                    gp["autoTdp"] = copy.deepcopy(self.settings.get("autoTdp", {"enabled": False, "targetFps": 60, "minW": 8, "maxW": 25}))
                return gp["autoTdp"]
        return self.settings.setdefault("autoTdp", {"enabled": False, "targetFps": 60, "minW": 8, "maxW": 25})

    @staticmethod
    def _compute_effective_target_fps(target_fps: int, lsfg_auto_sync: bool, lsfg_st: Optional[Dict[str, Any]]) -> int:
        if not lsfg_auto_sync or not lsfg_st or not lsfg_st.get("installed"):
            return target_fps
        mult = int(lsfg_st.get("multiplier", 1) or 1)
        if mult >= 2 and target_fps >= 60:
            return max(24, min(target_fps, int(round(target_fps / float(mult)))))
        return target_fps

    def set_auto_tdp(
        self,
        enabled: bool,
        target_fps: Optional[int] = None,
        min_w: Optional[int] = None,
        max_w: Optional[int] = None,
        lsfg_auto_sync: Optional[bool] = None,
    ) -> Dict[str, Any]:
        with self._lock:
            cfg = self._get_active_autotdp_cfg()
            cfg["enabled"] = bool(enabled)
            if target_fps is not None:
                cfg["targetFps"] = max(24, min(144, int(target_fps)))
            if min_w is not None:
                cfg["minW"] = max(self.spl_min, min(self.spl_max, int(min_w)))
            if max_w is not None:
                cfg["maxW"] = max(cfg["minW"], min(self.spl_max, int(max_w)))
            if cfg["maxW"] < cfg["minW"]:
                cfg["maxW"] = cfg["minW"]
            if lsfg_auto_sync is not None:
                cfg["lsfgAutoSync"] = bool(lsfg_auto_sync)
            self._autotdp_low_streak = 0
            if not cfg["enabled"]:
                self._autotdp_mode = "off"
                self._autotdp_status = "Off"
            else:
                eff_fps = self._compute_effective_target_fps(
                    int(cfg["targetFps"]),
                    bool(cfg.get("lsfgAutoSync", True)),
                    self.tools.get_lsfg_state(),
                )
                self._autotdp_status = (
                    f"Base {eff_fps}→{cfg['targetFps']} FPS ({cfg['minW']}–{cfg['maxW']}W)"
                    if eff_fps < int(cfg["targetFps"])
                    else f"Targeting {cfg['targetFps']} FPS ({cfg['minW']}–{cfg['maxW']}W)"
                )
            self._save_settings()
        return {
            "ok": True,
            "message": (
                f"AutoTDP ON → {cfg['targetFps']} FPS ({cfg['minW']}–{cfg['maxW']}W)"
                if cfg["enabled"]
                else "AutoTDP OFF (Manual TDP)"
            ),
        }

    def tick_auto_tdp(self) -> Optional[str]:
        """
        Asymmetric anti-stutter hysteresis TDP governor:
          - Prefers real Gamescope / MangoHud FPS + 1% Low frametimes when available
          - LSFG-aware: targets base FPS = targetFps / lsfg_multiplier when lsfgAutoSync is on
          - Falls back cleanly to amdgpu GPU-busy + APU-headroom governor when no FPS pipe is active
          - Ramps UP rapidly (+2..4W) on drops, ramps DOWN gently (-1W after 3 calm ticks) for battery life
        """
        cfg = self._get_active_autotdp_cfg()
        if not cfg.get("enabled") or not self.supports_tdp:
            self._autotdp_mode = "off"
            self._autotdp_status = "Off"
            return None

        raw_target_fps = max(24, min(144, int(cfg.get("targetFps", 60))))
        target_fps = self._compute_effective_target_fps(
            raw_target_fps,
            bool(cfg.get("lsfgAutoSync", True)),
            self.tools.get_lsfg_state(),
        )
        min_w = max(self.spl_min, min(self.spl_max, int(cfg.get("minW", 8))))
        max_w = max(min_w, min(self.spl_max, int(cfg.get("maxW", 25))))
        cur_spl = self._read_current_spl()
        gpu_busy = self._read_int(self.drm_dev / "gpu_busy_percent", 0) if self.drm_dev else 0
        apu_w = 0.0
        if self.drm_hwmon:
            raw_p = self._read_int(self.drm_hwmon / "power1_average", 0) or self._read_int(self.drm_hwmon / "power1_input", 0)
            apu_w = raw_p / 1_000_000.0

        ft = self.frametimes.poll()
        new_spl = cur_spl

        if ft["available"]:
            fps = float(ft["fps"])
            low1 = float(ft["low1Fps"])
            src = str(ft["source"])
            focus = str(ft.get("focus", "unknown"))
            self._autotdp_mode = f"{src}-fps"

            deficit = target_fps - fps
            # Never ramp up in idle/Steam UI menus (gpu_busy < 25% or focus=steam)
            gpu_active = gpu_busy >= 25 and focus != "steam"
            low_stutter = gpu_active and low1 > 0 and low1 < (target_fps * 0.85) and fps < (target_fps * 1.1)
            if (deficit > 1.5 and gpu_active) or low_stutter:
                self._autotdp_low_streak = 0
                step_up = 4 if deficit >= 10.0 else (3 if deficit >= 5.0 else 2)
                new_spl = min(max_w, cur_spl + step_up)
                self._autotdp_status = f"{fps:.0f}/{target_fps} FPS (1% {low1:.0f}) → +{new_spl - cur_spl}W"
            elif (not gpu_active) or (fps >= (target_fps - 0.5) and (low1 == 0 or low1 >= target_fps * 0.92 or fps >= target_fps * 1.1) and gpu_busy < 82):
                self._autotdp_low_streak += 1
                if self._autotdp_low_streak >= 3 and cur_spl > min_w:
                    self._autotdp_low_streak = 0
                    new_spl = max(min_w, cur_spl - 1)
                    self._autotdp_status = f"{'Idle' if not gpu_active else f'Locked {fps:.0f} FPS'} • Saving → {new_spl}W"
                else:
                    self._autotdp_status = f"{'Idle' if not gpu_active else f'Locked {fps:.0f} FPS'} • Holding {cur_spl}W"
            else:
                self._autotdp_low_streak = 0
                self._autotdp_status = f"Steady {fps:.0f}/{target_fps} FPS • {cur_spl}W"
        else:
            self._autotdp_mode = "gpu-load"
            power_limited = gpu_busy >= 93 and (apu_w <= 0.1 or apu_w >= cur_spl - 1.8)
            if power_limited and cur_spl < max_w:
                self._autotdp_low_streak = 0
                new_spl = min(max_w, cur_spl + 2)
                self._autotdp_status = f"GPU {gpu_busy}% (throttled) → {new_spl}W"
            elif gpu_busy <= 72 and cur_spl > min_w:
                self._autotdp_low_streak += 1
                if self._autotdp_low_streak >= 3:
                    self._autotdp_low_streak = 0
                    new_spl = max(min_w, cur_spl - 1)
                    self._autotdp_status = f"GPU {gpu_busy}% (headroom) → {new_spl}W"
                else:
                    self._autotdp_status = f"GPU {gpu_busy}% • Holding {cur_spl}W"
            else:
                self._autotdp_low_streak = 0
                self._autotdp_status = f"GPU {gpu_busy}% • Steady {cur_spl}W"

        new_spl = max(min_w, min(max_w, new_spl))
        if new_spl != cur_spl:
            sppt = min(self.sppt_max, max(self.sppt_min, new_spl + 4))
            fppt = min(self.fppt_max, max(self.fppt_min, new_spl + 8))
            res = self.set_tdp(new_spl, sppt, fppt, save=False)
            if res["ok"]:
                return f"AutoTDP: {cur_spl}W → {new_spl}W ({self._autotdp_status})"
        return None

    # ==================== POWER DAEMON CONFLICT MONITOR & TDP GUARD ====================

    def _detect_power_daemons(self) -> List[str]:
        found: List[str] = []
        service_map = {
            "powerstation.service": "PowerStation (Bazzite/Steam TDP)",
            "hhd.service": "Handheld Daemon (HHD)",
            "tuned.service": "TuneD",
            "power-profiles-daemon.service": "power-profiles-daemon",
            "asusd.service": "asusd",
        }
        if self._etc_wants_dir.is_dir():
            for unit, label in service_map.items():
                if (self._etc_wants_dir / unit).exists():
                    found.append(label)

        if self._decky_plugins_dir.is_dir():
            for p_name, label in [
                ("SimpleDeckyTDP", "SimpleDeckyTDP plugin"),
                ("PowerTools", "PowerTools plugin"),
            ]:
                if (self._decky_plugins_dir / p_name).is_dir():
                    found.append(label)
        return found

    def set_tdp_guard(self, enabled: bool) -> Dict[str, Any]:
        self.settings["tdpGuard"] = bool(enabled)
        self._conflict_dismissed = False
        if enabled:
            self.conflict_detected = False
            self.conflict_detail = ""
        self._save_settings()
        return {
            "ok": True,
            "message": "TDP Guard ON (auto-enforces Electron wattage)" if enabled else "TDP Guard OFF (warn-only mode)",
        }

    def dismiss_tdp_conflict(self) -> Dict[str, Any]:
        self.conflict_detected = False
        self.conflict_detail = ""
        self._conflict_dismissed = True
        self._expected_spl = self._read_current_spl()
        return {"ok": True, "message": "Conflict warning dismissed"}

    def check_tdp_conflict(self, current_spl_override: Optional[int] = None) -> Optional[str]:
        if self._expected_spl is None or not self.supports_tdp:
            return None
        actual = current_spl_override if current_spl_override is not None else self._read_current_spl()
        # Allow ±2W tolerance for ASUS EC/Armoury firmware rounding (e.g. 25W read back as 24W)
        if abs(actual - self._expected_spl) <= 2:
            if self.conflict_detected:
                self.conflict_detected = False
                self.conflict_detail = ""
            return None

        culprit = self.detected_power_daemons[0] if self.detected_power_daemons else "Steam TDP / External Daemon"
        self.conflict_count += 1
        detail = f"{culprit} overwrote {self._expected_spl}W → {actual}W"

        if self.settings.get("tdpGuard", False):
            # Enforce quietly in the background — never flash the yellow banner when Guard is handling it!
            self.conflict_detected = False
            self.conflict_detail = ""
            now = time.monotonic()
            if (now - self._last_guard_ts) >= 2.0:
                self._last_guard_ts = now
                target_spl = self._expected_spl
                res = self.set_tdp(target_spl, self._expected_sppt, self._expected_fppt, save=False)
                if res["ok"]:
                    self.guard_enforcements += 1
                    return f"TDP Guard blocked {culprit} ({actual}W → restored {target_spl}W)"
            return detail

        if not self._conflict_dismissed:
            self.conflict_detected = True
            self.conflict_detail = detail
        return detail

    # ==================== PER-GAME & AC AUTO-SWITCH ====================

    def _apply_scope_extras(self, container: Dict[str, Any]) -> None:
        """Apply optional per-game / global FPS overlay preset and LSFG multiplier."""
        ov = str(container.get("fpsOverlayLevel", "") or "").strip().lower()
        if ov in ("off", "fps", "bar", "full"):
            try:
                self.tools.set_fps_overlay(ov)
            except Exception:
                pass
        lsfg_prof = container.get("lsfgProfile")
        if isinstance(lsfg_prof, dict) and lsfg_prof and self.tools.is_lsfg_installed():
            try:
                self.tools.set_lsfg(
                    multiplier=lsfg_prof.get("multiplier"),
                    flow_scale_pct=lsfg_prof.get("flowScalePct"),
                    performance_mode=lsfg_prof.get("performanceMode"),
                    pacing_mode=lsfg_prof.get("pacingMode"),
                    hdr_mode=lsfg_prof.get("hdrMode"),
                    override_present_mode=lsfg_prof.get("overridePresentMode"),
                    preserve_swapchain=lsfg_prof.get("preserveSwapchain"),
                    model=lsfg_prof.get("model"),
                )
            except Exception:
                pass
        else:
            lsfg_m = int(container.get("lsfgMultiplier", 0) or 0)
            if 1 <= lsfg_m <= 4 and self.tools.is_lsfg_installed():
                try:
                    self.tools.set_lsfg(multiplier=lsfg_m)
                except Exception:
                    pass

    def set_active_game(self, app_id: Optional[str], name: str = "") -> Dict[str, Any]:
        with self._lock:
            norm_id = str(app_id).strip() if app_id else None
            if norm_id == "0":
                norm_id = None
            if norm_id == self.active_game_id:
                return {"ok": True, "switched": False}
            prev_id = self.active_game_id
            if prev_id:
                self.tools.resume_if_paused(prev_id)
            self.active_game_id = norm_id
            self.active_game_name = name.strip()

            on_ac = bool(self.ac_dir and self._read_int(self.ac_dir / "online", 0) == 1)
            docked = self.is_docked(on_ac_override=on_ac)
            if norm_id:
                gp = self.settings.get("perGameProfiles", {}).get(norm_id)
                if isinstance(gp, dict) and gp.get("enabled"):
                    prof = self._pick_slot(gp, on_ac, docked)
                    r = self.apply_profile(prof, save=False)
                    self._apply_scope_extras(gp)
                    self._applied_per_game_profile = True
                    self.tick_rgb(force=True)
                    return {"ok": r["ok"], "switched": True, "message": f"{self.active_game_name}: {r['message']}"}
            if self._applied_per_game_profile:
                self._applied_per_game_profile = False
                global_prof = self._pick_slot(self.settings, on_ac, docked)
                r = self.apply_profile(global_prof, save=False)
                self._apply_scope_extras(self.settings)
                self.tick_rgb(force=True)
                return {"ok": r["ok"], "switched": True, "message": f"Default profile: {r['message']}"}
            return {"ok": True, "switched": False}

    def set_per_game_enabled(self, app_id: str, name: str, enabled: bool) -> Dict[str, Any]:
        with self._lock:
            aid = str(app_id or "").strip()
            if not aid or aid == "0":
                return {"ok": False, "message": "No running game detected."}
            on_ac = bool(self.ac_dir and self._read_int(self.ac_dir / "online", 0) == 1)
            docked = self.is_docked(on_ac_override=on_ac)
            pg = self.settings.setdefault("perGameProfiles", {})
            created_new = aid not in pg
            if created_new:
                bat_prof = copy.deepcopy(self.settings["batteryProfile"])
                ac_prof = copy.deepcopy(self.settings["acProfile"])
                dock_prof = copy.deepcopy(self.settings.get("dockedProfile", default_profile(ac=True, docked=True)))
                # Snapshot the live sustained TDP so enabling Per-Game never jolts the user's current wattage
                live_spl = self._read_current_spl()
                target_slot = dock_prof if (docked and self.settings.get("dockedAutoSwitch", True)) else (ac_prof if on_ac else bat_prof)
                if self.spl_min <= live_spl <= self.spl_max:
                    target_slot["splW"] = live_spl
                    target_slot["spptW"] = max(target_slot.get("spptW", live_spl), live_spl)
                    target_slot["fpptW"] = max(target_slot.get("fpptW", live_spl), target_slot["spptW"])
                pg[aid] = {
                    "appId": aid,
                    "name": name.strip() or f"App {aid}",
                    "enabled": bool(enabled),
                    "batteryProfile": bat_prof,
                    "acProfile": ac_prof,
                    "dockedProfile": dock_prof,
                    "autoTdp": copy.deepcopy(self.settings["autoTdp"]),
                    "fpsOverlayLevel": "",
                    "lsfgMultiplier": 0,
                    "lsfgProfile": copy.deepcopy(self.settings.get("lsfgProfile", {})),
                }
            else:
                pg[aid]["enabled"] = bool(enabled)
                if name and name.strip():
                    pg[aid]["name"] = name.strip()

            self.active_game_id = aid
            self.active_game_name = pg[aid]["name"]
            self._save_settings()
            power_src_tag = "DOCK" if (docked and self.settings.get("dockedAutoSwitch", True)) else ("AC" if on_ac else "BAT")

            if enabled:
                self._applied_per_game_profile = True
                if not created_new:
                    prof = self._pick_slot(pg[aid], on_ac, docked)
                    self.apply_profile(prof, save=False)
                    self._apply_scope_extras(pg[aid])
                self.tick_rgb(force=True)
                return {
                    "ok": True,
                    "perGameEnabled": True,
                    "activeScopeLabel": f"{self.active_game_name} • {power_src_tag}",
                    "message": f"Per-game profile ON for {self.active_game_name}",
                }
            else:
                self._applied_per_game_profile = False
                self.apply_profile(self._pick_slot(self.settings, on_ac, docked), save=False)
                self._apply_scope_extras(self.settings)
                self.tick_rgb(force=True)
                return {
                    "ok": True,
                    "perGameEnabled": False,
                    "activeScopeLabel": f"Global • {power_src_tag}",
                    "message": f"Using global profile for {self.active_game_name}",
                }

    def copy_slot_profile(self, direction: str) -> Dict[str, Any]:
        """Copy active Battery profile to AC profile or vice-versa (for active game or global)."""
        target_container: Dict[str, Any] = self.settings
        scope = "Global"
        if self.active_game_id:
            gp = self.settings.get("perGameProfiles", {}).get(self.active_game_id)
            if isinstance(gp, dict) and gp.get("enabled"):
                target_container = gp
                scope = gp.get("name", "Game")
        if direction == "bat_to_ac":
            target_container["acProfile"] = copy.deepcopy(target_container["batteryProfile"])
            self._save_settings()
            return {"ok": True, "message": f"{scope}: Copied Battery → AC"}
        elif direction == "ac_to_bat":
            target_container["batteryProfile"] = copy.deepcopy(target_container["acProfile"])
            self._save_settings()
            return {"ok": True, "message": f"{scope}: Copied AC → Battery"}
        return {"ok": False, "message": "Invalid copy direction."}

    def delete_per_game_profile(self, app_id: str) -> Dict[str, Any]:
        aid = str(app_id).strip()
        pg = self.settings.get("perGameProfiles", {})
        if aid not in pg:
            return {"ok": False, "message": "Profile not found."}
        removed_name = pg[aid].get("name", aid)
        del pg[aid]
        self._save_settings()
        if self.active_game_id == aid and self._applied_per_game_profile:
            self._applied_per_game_profile = False
            on_ac = bool(self.ac_dir and self._read_int(self.ac_dir / "online", 0) == 1)
            docked = self.is_docked(on_ac_override=on_ac)
            self.apply_profile(self._pick_slot(self.settings, on_ac, docked), save=False)
        return {"ok": True, "message": f"Deleted profile for {removed_name}"}

    def tick_ac_watcher(self) -> Optional[str]:
        if not self.ac_dir:
            return None
        on_ac = self._read_int(self.ac_dir / "online", 0) == 1
        docked = self.is_docked(on_ac_override=on_ac, force=True)
        mode = "dock" if (docked and self.settings.get("dockedAutoSwitch", True)) else ("ac" if on_ac else "bat")
        if self._last_power_mode is None:
            self._last_power_mode = mode
            return None
        if mode == self._last_power_mode:
            return None
        prev_mode = self._last_power_mode
        self._last_power_mode = mode
        if mode == "dock" or prev_mode == "dock":
            if not self.settings.get("dockedAutoSwitch", True):
                return None
        elif not self.settings.get("acAutoSwitch", True):
            return None

        prof = self._get_active_profile_slot(on_ac_override=on_ac, docked_override=docked)
        res = self.apply_profile(prof, save=False)
        self.tick_rgb(force=True)
        if res["ok"]:
            label = "Docked (External Display)" if mode == "dock" else ("AC Plugged In" if mode == "ac" else "On Battery")
            return f"{label} → {prof['splW']}W"
        return None

    # ==================== SHARED PERSISTENCE ====================

    def _pick_slot(self, container: Dict[str, Any], on_ac: bool, docked: bool) -> Dict[str, Any]:
        if docked and self.settings.get("dockedAutoSwitch", True):
            return container.setdefault("dockedProfile", copy.deepcopy(default_profile(ac=True, docked=True)))
        return container["acProfile"] if on_ac else container["batteryProfile"]

    def _get_active_profile_slot(
        self,
        on_ac_override: Optional[bool] = None,
        docked_override: Optional[bool] = None,
    ) -> Dict[str, Any]:
        on_ac = on_ac_override if on_ac_override is not None else bool(self.ac_dir and self._read_int(self.ac_dir / "online", 0) == 1)
        docked = docked_override if docked_override is not None else self.is_docked(on_ac_override=on_ac)
        if self.active_game_id:
            gp = self.settings.get("perGameProfiles", {}).get(self.active_game_id)
            if gp and gp.get("enabled"):
                return self._pick_slot(gp, on_ac, docked)
        return self._pick_slot(self.settings, on_ac, docked)

    def _save_active_slot(self, prof: Dict[str, Any]) -> None:
        slot = self._get_active_profile_slot()
        slot.update(prof)
        self._save_settings()

    @staticmethod
    def _merge_settings(raw: Any) -> Dict[str, Any]:
        base = default_settings()
        if not isinstance(raw, dict):
            return base
        for k in (
            "schemaVersion",
            "acAutoSwitch",
            "dockedAutoSwitch",
            "tdpGuard",
            "resumeReapply",
            "chargeLimitPct",
            "bootSound",
            "mcuPowersave",
            "mangoPreset",
            "fpsOverlayLevel",
            "lsfgMultiplier",
            "lsfgProfile",
        ):
            if k in raw and raw[k] is not None:
                base[k] = raw[k]
        if isinstance(raw.get("autoTdp"), dict):
            at = copy.deepcopy(base["autoTdp"])
            for ak, av in raw["autoTdp"].items():
                if av is not None:
                    at[ak] = av
            base["autoTdp"] = at
        if isinstance(raw.get("rgb"), dict):
            rc = copy.deepcopy(base["rgb"])
            for rk, rv in raw["rgb"].items():
                if rv is not None:
                    rc[rk] = rv
            base["rgb"] = rc
        for pk in ("batteryProfile", "acProfile", "dockedProfile"):
            if isinstance(raw.get(pk), dict):
                merged = copy.deepcopy(base[pk])
                for fk, fv in raw[pk].items():
                    if fv is not None:
                        merged[fk] = fv
                base[pk] = merged
        if isinstance(raw.get("fanCurve"), dict):
            fc = copy.deepcopy(base["fanCurve"])
            for fk, fv in raw["fanCurve"].items():
                if fv is not None:
                    fc[fk] = fv
            fc["fan1Points"] = sanitize_8pt_curve(fc.get("fan1Points"))
            fc["fan2Points"] = sanitize_8pt_curve(fc.get("fan2Points"))
            base["fanCurve"] = fc
        if isinstance(raw.get("perGameProfiles"), dict):
            pg: Dict[str, Any] = {}
            for gid, gval in raw["perGameProfiles"].items():
                if not isinstance(gval, dict):
                    continue
                bp = copy.deepcopy(base["batteryProfile"])
                ap = copy.deepcopy(base["acProfile"])
                dp = copy.deepcopy(base["dockedProfile"])
                gat = copy.deepcopy(base["autoTdp"])
                if isinstance(gval.get("batteryProfile"), dict):
                    bp.update({k: v for k, v in gval["batteryProfile"].items() if v is not None})
                if isinstance(gval.get("acProfile"), dict):
                    ap.update({k: v for k, v in gval["acProfile"].items() if v is not None})
                if isinstance(gval.get("dockedProfile"), dict):
                    dp.update({k: v for k, v in gval["dockedProfile"].items() if v is not None})
                if isinstance(gval.get("autoTdp"), dict):
                    gat.update({k: v for k, v in gval["autoTdp"].items() if v is not None})
                pg[str(gid)] = {
                    "appId": str(gval.get("appId") or gid),
                    "name": str(gval.get("name") or f"App {gid}"),
                    "enabled": bool(gval.get("enabled", False)),
                    "batteryProfile": bp,
                    "acProfile": ap,
                    "dockedProfile": dp,
                    "autoTdp": gat,
                    "fpsOverlayLevel": str(gval.get("fpsOverlayLevel") or ""),
                    "lsfgMultiplier": int(gval.get("lsfgMultiplier") or 0),
                    "lsfgProfile": dict(gval["lsfgProfile"]) if isinstance(gval.get("lsfgProfile"), dict) else {},
                }
            base["perGameProfiles"] = pg
        return base

    def _chown_to_user(self, path: Path) -> None:
        try:
            if hasattr(os, "geteuid") and os.geteuid() == 0 and self.user_home.exists():
                st = self.user_home.stat()
                if st.st_uid != 0:
                    os.chown(path, st.st_uid, st.st_gid)
        except Exception:
            pass

    def _load_settings(self) -> Dict[str, Any]:
        try:
            if self.config_path.exists():
                self._last_mtime = self.config_path.stat().st_mtime
                data = json.loads(self.config_path.read_text(encoding="utf-8"))
                return self._merge_settings(data)
        except Exception:
            pass
        return default_settings()

    def _reload_if_changed(self) -> None:
        with self._lock:
            try:
                if not self.config_path.exists():
                    return
                mt = self.config_path.stat().st_mtime
                if mt > self._last_mtime:
                    self._last_mtime = mt
                    data = json.loads(self.config_path.read_text(encoding="utf-8"))
                    self.settings = self._merge_settings(data)
                    # External Electron Desktop update: resync expected TDP so TDP Guard doesn't false-alarm
                    self._expected_spl = self._read_current_spl()
                    self.conflict_detected = False
                    self.conflict_detail = ""
            except Exception:
                pass

    def _save_settings(self) -> None:
        with self._lock:
            try:
                self.config_dir.mkdir(parents=True, exist_ok=True)
                self._chown_to_user(self.config_dir)
                tmp = self.config_path.with_suffix(".json.tmp")
                tmp.write_text(json.dumps(self.settings, indent=2), encoding="utf-8")
                self._chown_to_user(tmp)
                os.replace(tmp, self.config_path)
                self._chown_to_user(self.config_path)
                self._last_mtime = self.config_path.stat().st_mtime
            except Exception:
                pass

    @staticmethod
    def _read_str(path: Path) -> str:
        try:
            return path.read_text(encoding="utf-8").strip() if path.exists() else ""
        except Exception:
            return ""

    @classmethod
    def _read_int(cls, path: Path, default: int = 0) -> int:
        s = cls._read_str(path)
        try:
            return int(s)
        except Exception:
            return default

    @staticmethod
    def _write_str(path: Path, value: str) -> None:
        path.write_text(value, encoding="utf-8")
