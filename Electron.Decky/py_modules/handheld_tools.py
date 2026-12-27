"""
Ultra-lightweight on-demand handheld system tools for Electron.Decky.

Zero background threads, zero polling loops, zero external dependencies (100% stdlib).
Replaces 5 popular Decky plugins in one clean module:
  1. PauseManager        — SIGSTOP/SIGCONT instant game freeze (replaces Pause Games)
  2. LsfgManager         — Lossless Scaling lsfg-vk v2 conf.toml control (replaces decky-lsfg-vk)
  3. StorageCleaner      — Orphaned Steam shadercache/compatdata cleaner (replaces decky-storage-cleaner)
  4. FlatpakUpdater      — On-demand Flatpak update check & apply (replaces AutoFlatpaks)
"""

from __future__ import annotations

import copy
import json
import os
import re
import shlex
import shutil
import signal
import subprocess
import tempfile
import time
import tomllib
import urllib.request
import zipfile
from pathlib import Path
from typing import Any, Callable, Dict, List, Optional, Set, Tuple


_SKIP_PAUSE_NAMES = {
    "steam",
    "steamwebhelper",
    "gamescope",
    "gamescope-wl",
    "reaper",
    "bwrap",
    "srt-bwrap",
    "pressure-vessel",
    "pv-adverb",
    "wineserver",
    "PluginLoader",
    "electron",
    "electron-daemon",
}

_PROTECTED_STEAM_APPIDS = {
    "0",
    "228980",   # Steamworks Common Redistributables
    "1070560",  # Steam Linux Runtime 1.0 (scout)
    "1391110",  # Steam Linux Runtime 2.0 (soldier)
    "1628350",  # Steam Linux Runtime 3.0 (sniper)
    "1493710",  # Proton Experimental
    "1887720",  # Proton 7.0
    "2348590",  # Proton 8.0
    "2805730",  # Proton 9.0
    "3658110",  # Proton 10.0
}


def _fmt_bytes(num_bytes: int) -> str:
    if num_bytes <= 0:
        return "0 B"
    units = ("B", "KB", "MB", "GB", "TB")
    val = float(num_bytes)
    idx = 0
    while val >= 1024.0 and idx < len(units) - 1:
        val /= 1024.0
        idx += 1
    return f"{val:.1f} {units[idx]}" if idx >= 2 else f"{val:.0f} {units[idx]}"


def _toml_val(val: Any) -> str:
    if isinstance(val, bool):
        return "true" if val else "false"
    if isinstance(val, str):
        return json.dumps(val)
    if isinstance(val, list):
        return "[ " + ", ".join(_toml_val(x) for x in val) + " ]"
    return str(val)


class HandheldTools:
    def __init__(
        self,
        user_home: Path,
        chown_fn: Optional[Callable[[Path], None]] = None,
        proc_root: str = "/proc",
        lsfg_conf_override: Optional[str] = None,
        sys_root: str = "/sys",
        plugin_dir_override: Optional[str] = None,
        lsfg_lib_dirs: Optional[List[Path]] = None,
        mangoapp_config_override: Optional[str] = None,
    ) -> None:
        self.user_home = user_home
        self._chown = chown_fn or (lambda _p: None)
        self.proc_root = Path(proc_root)
        self.sys_root = Path(sys_root)
        self.plugin_dir = (
            Path(plugin_dir_override)
            if plugin_dir_override
            else Path(__file__).resolve().parent.parent
        )
        self.lsfg_conf = (
            Path(lsfg_conf_override)
            if lsfg_conf_override
            else (self.user_home / ".config" / "lsfg-vk" / "conf.toml")
        )
        self._lsfg_lib_dirs: List[Path] = (
            list(lsfg_lib_dirs)
            if lsfg_lib_dirs is not None
            else [
                self.user_home / ".local" / "lib",
                Path("/usr/lib64"),
                Path("/usr/lib"),
            ]
        )
        self._paused_by_app: Dict[str, List[int]] = {}
        self._saved_brightness: Optional[int] = None
        self._screen_off: bool = False
        self._cached_update: Optional[Dict[str, Any]] = None
        self._mangoapp_config_override: Optional[Path] = (
            Path(mangoapp_config_override) if mangoapp_config_override else None
        )
        self._cached_mangoapp_pid: Optional[int] = None
        self._cached_mangoapp_cfg: Optional[Path] = None
        self._mangoapp_miss_until: float = 0.0
        self._cached_lsfg_lib_ver: Optional[Tuple[str, int, int, int, bool]] = None
        self._cached_lossless_dll: str = ""
        self._lsfg_hook_cache: Tuple[str, bool, float] = ("", False, 0.0)

    def _user_uid_gid(self) -> Tuple[int, int]:
        try:
            st = self.user_home.stat()
            return (st.st_uid, st.st_gid)
        except OSError:
            return (os.getuid(), os.getgid())

    def _clean_env(self, for_user: bool = True) -> Dict[str, str]:
        # Strip Decky PyInstaller's LD_LIBRARY_PATH / LD_PRELOAD so system binaries (flatpak/curl/iw)
        # never load mismatched bundled libssl/libcurl/libglib libraries!
        env = {k: v for k, v in os.environ.items() if k not in ("LD_LIBRARY_PATH", "LD_PRELOAD", "PYTHONHOME", "PYTHONPATH")}
        env.setdefault("PATH", "/usr/local/bin:/usr/bin:/bin")
        if for_user:
            uid, _ = self._user_uid_gid()
            env["HOME"] = str(self.user_home)
            runtime_dir = f"/run/user/{uid}"
            if os.path.isdir(runtime_dir):
                env["XDG_RUNTIME_DIR"] = runtime_dir
                env["DBUS_SESSION_BUS_ADDRESS"] = f"unix:path={runtime_dir}/bus"
        return env

    def _run_as_user(self, cmd: List[str], timeout: float = 8.0, input_text: Optional[str] = None) -> subprocess.CompletedProcess:
        uid, gid = self._user_uid_gid()
        env = self._clean_env(for_user=True)
        is_root = hasattr(os, "geteuid") and os.geteuid() == 0 and uid != 0
        kwargs: Dict[str, Any] = {
            "capture_output": True,
            "text": True,
            "timeout": timeout,
            "env": env,
        }
        if input_text is not None:
            kwargs["input"] = input_text
        if is_root:
            kwargs["user"] = uid
            kwargs["group"] = gid
        return subprocess.run(cmd, **kwargs)

    def _run_as_root(self, cmd: List[str], timeout: float = 15.0) -> subprocess.CompletedProcess:
        return subprocess.run(
            cmd,
            capture_output=True,
            text=True,
            timeout=timeout,
            env=self._clean_env(for_user=False),
        )

    # ==================== 1. PAUSE GAMES (SIGSTOP / SIGCONT) ====================

    def _find_game_pids(self, app_id: str) -> List[int]:
        if not app_id or not self.proc_root.is_dir():
            return []
        needle = f"SteamAppId={app_id}".encode("utf-8")
        needle2 = f"STEAM_COMPAT_APP_ID={app_id}".encode("utf-8")
        my_pid = os.getpid()
        found: List[int] = []
        for entry in self.proc_root.iterdir():
            if not entry.name.isdigit():
                continue
            pid = int(entry.name)
            if pid <= 1 or pid == my_pid:
                continue
            try:
                comm = (entry / "comm").read_text(encoding="utf-8", errors="ignore").strip()
                if comm in _SKIP_PAUSE_NAMES or comm.startswith("pv-") or comm.startswith("srt-"):
                    continue
                env_bytes = (entry / "environ").read_bytes()
                if needle in env_bytes or needle2 in env_bytes:
                    found.append(pid)
            except OSError:
                continue
        return found

    def is_game_paused(self, app_id: Optional[str]) -> bool:
        if not app_id:
            return False
        pids = self._paused_by_app.get(str(app_id))
        if not pids:
            return False
        alive = [p for p in pids if (self.proc_root / str(p)).exists()]
        if not alive:
            self._paused_by_app.pop(str(app_id), None)
            return False
        self._paused_by_app[str(app_id)] = alive
        return True

    def toggle_pause_game(self, app_id: str, pause: Optional[bool] = None) -> Dict[str, Any]:
        aid = str(app_id or "").strip()
        if not aid:
            return {"ok": False, "message": "No running game detected."}
        currently_paused = self.is_game_paused(aid)
        want_pause = (not currently_paused) if pause is None else bool(pause)

        if want_pause:
            pids = self._find_game_pids(aid)
            if not pids:
                return {"ok": False, "message": "No pausable game processes found."}
            stopped: List[int] = []
            for pid in pids:
                try:
                    os.kill(pid, signal.SIGSTOP)
                    stopped.append(pid)
                except OSError:
                    pass
            if not stopped:
                return {"ok": False, "message": "Failed to freeze game process."}
            self._paused_by_app[aid] = stopped
            return {"ok": True, "paused": True, "message": f"Game frozen ({len(stopped)} proc)"}
        else:
            pids = self._paused_by_app.pop(aid, None) or self._find_game_pids(aid)
            resumed = 0
            for pid in pids:
                try:
                    os.kill(pid, signal.SIGCONT)
                    resumed += 1
                except OSError:
                    pass
            return {"ok": True, "paused": False, "message": f"Game resumed ({resumed} proc)"}

    def resume_if_paused(self, app_id: Optional[str]) -> bool:
        aid = str(app_id or "").strip()
        if not aid or aid not in self._paused_by_app:
            return False
        self.toggle_pause_game(aid, pause=False)
        return True

    def _pid_has_pending_exit_signal(self, pid: int) -> bool:
        """Detect queued SIGTERM/SIGINT on a SIGSTOP-frozen process via /proc/<pid>/status."""
        status_p = self.proc_root / str(pid) / "status"
        try:
            txt = status_p.read_text(encoding="utf-8", errors="ignore")
        except OSError:
            return False
        term_bit = 1 << (getattr(signal, "SIGTERM", 15) - 1)
        int_bit = 1 << (getattr(signal, "SIGINT", 2) - 1)
        exit_mask = term_bit | int_bit
        for line in txt.splitlines():
            if line.startswith(("ShdPnd:", "SigPnd:")):
                parts = line.split(":", 1)
                if len(parts) == 2:
                    try:
                        if int(parts[1].strip(), 16) & exit_mask:
                            return True
                    except ValueError:
                        pass
        return False

    def auto_resume_terminating_paused(self) -> List[str]:
        """Auto-SIGCONT any frozen game receiving SIGTERM/SIGINT so Steam 'Exit Game' never hangs."""
        if not self._paused_by_app:
            return []
        resumed_apps: List[str] = []
        for aid, pids in list(self._paused_by_app.items()):
            alive = [p for p in pids if (self.proc_root / str(p)).exists()]
            if not alive:
                self._paused_by_app.pop(aid, None)
                continue
            self._paused_by_app[aid] = alive
            if any(self._pid_has_pending_exit_signal(p) for p in alive):
                self.toggle_pause_game(aid, pause=False)
                resumed_apps.append(aid)
        return resumed_apps

    def resume_all_paused(self) -> None:
        for aid in list(self._paused_by_app.keys()):
            self.toggle_pause_game(aid, pause=False)

    # ==================== 2. LOSSLESS SCALING (LSFG-VK V1 & V2 PRO ENGINE) ====================

    _LSFG_PRESETS: Dict[str, Dict[str, Any]] = {
        "smooth": {
            "label": "Smooth 2×",
            "multiplier": 2,
            "flow_scale": 0.75,
            "performance_mode": True,
            "pacing_mode": "vsync",
            "allow_fp16": True,
        },
        "crisp": {
            "label": "Crisp 2×",
            "multiplier": 2,
            "flow_scale": 0.90,
            "performance_mode": False,
            "pacing_mode": "vsync",
            "allow_fp16": True,
        },
        "vrr": {
            "label": "VRR 3×",
            "multiplier": 3,
            "flow_scale": 0.65,
            "performance_mode": True,
            "pacing_mode": "none",
            "allow_fp16": True,
        },
        "off": {
            "label": "Off (1×)",
            "multiplier": 1,
        },
    }

    _IGNORED_EXE_NAMES = {
        "reaper", "pressure-vessel-wrap", "pressure-vessel-adverb", "srt-bwrap",
        "bwrap", "wine", "wine64", "wine-preloader", "wine64-preloader",
        "wineserver", "proton", "python", "python3", "sh", "bash", "dash", "lsfg",
        "steam.exe", "explorer.exe", "services.exe", "svchost.exe", "plugplay.exe",
        "rpcss.exe", "winedevice.exe", "tabtip.exe", "conhost.exe", "start.exe",
        "crashreporter.exe", "crashreportclient.exe", "steamwebhelper",
    }

    def _find_lsfg_lib(self) -> Optional[Path]:
        for lib_name in ("liblsfg-vk-layer.so", "liblsfg-vk.so"):
            for d in self._lsfg_lib_dirs:
                p = d / lib_name
                if p.exists():
                    return p
        return None

    def _find_lsfg_layer(self) -> Optional[Path]:
        layer_names = (
            "VkLayer_LSFGVK_frame_generation.json",
            "VkLayer_LS_frame_generation.json",
        )
        layer_dirs = (
            Path("/usr/share/vulkan/implicit_layer.d"),
            self.user_home / ".local" / "share" / "vulkan" / "implicit_layer.d",
            Path("/etc/vulkan/implicit_layer.d"),
        )
        for name in layer_names:
            for d in layer_dirs:
                p = d / name
                if p.exists():
                    return p
        return None

    @staticmethod
    def _normalize_lsfg_model(model: Optional[str]) -> str:
        m = str(model or "").strip().lower()
        if m in ("lsfg-4.0", "4.0", "lsfg4"):
            return "lsfg-4.0"
        if m in ("lsfg-3.1", "3.1", "lsfg3"):
            return "lsfg-3.1"
        return "auto"

    def _detect_lsfg_runtime(self) -> Tuple[int, bool]:
        supports_40 = False
        # 1. Check user_home's lsfg-vk-cli and installed runtime library first (ground truth!)
        lib = self._find_lsfg_lib()
        if lib is not None:
            if lib.name == "liblsfg-vk-layer.so":
                return (2, True)
            try:
                st = lib.stat()
                key = (str(lib), st.st_mtime_ns, st.st_size)
                if self._cached_lsfg_lib_ver is not None and self._cached_lsfg_lib_ver[:3] == key:
                    return (self._cached_lsfg_lib_ver[3], self._cached_lsfg_lib_ver[4])
                blob = lib.read_bytes()
                supports_40 = b"lsfg-4.0" in blob
                if b"expected 1" in blob:
                    self._cached_lsfg_lib_ver = (*key, 1, False)
                    return (1, False)
                if b"expected 2" in blob or b"[[profile]]" in blob:
                    self._cached_lsfg_lib_ver = (*key, 2, supports_40)
                    return (2, supports_40)
            except OSError:
                pass
        if (self.user_home / ".local" / "bin" / "lsfg-vk-cli").exists():
            return (2, supports_40)
        # 2. Check existing conf.toml version before system PATH fallback
        if self.lsfg_conf.exists():
            try:
                v = tomllib.loads(self.lsfg_conf.read_text(encoding="utf-8")).get("version")
                if v in (1, 2):
                    return (int(v), supports_40)
            except Exception:
                pass
        if shutil.which("lsfg-vk-cli"):
            return (2, supports_40)
        return (2, supports_40)

    def _detect_lsfg_version(self) -> int:
        return self._detect_lsfg_runtime()[0]

    def _inspect_lsfg_wrapper(self) -> Dict[str, Any]:
        wrapper = self.user_home / "lsfg"
        info = {
            "exists": False,
            "executable": False,
            "managed": False,
            "hasExec": False,
            "hasProfileVar": False,
            "profileName": "",
        }
        if not wrapper.is_file():
            return info
        info["exists"] = True
        info["executable"] = os.access(wrapper, os.X_OK)
        try:
            txt = wrapper.read_text(encoding="utf-8", errors="ignore")
        except OSError:
            return info
        info["managed"] = "# Managed by Electron" in txt
        info["hasExec"] = "exec" in txt
        # Match LSFGVK_PROFILE="${LSFGVK_PROFILE:-name}" or LSFGVK_PROFILE=name or LSFG_PROCESS=name
        m_v2 = re.search(r'LSFGVK_PROFILE=["\']?(?:\$\{LSFGVK_PROFILE:-)?([^"\'\s}]+)', txt)
        m_v1 = re.search(r'LSFG_PROCESS=["\']?(?:\$\{LSFG_PROCESS:-)?([^"\'\s}]+)', txt)
        if m_v2:
            info["hasProfileVar"] = True
            info["profileName"] = m_v2.group(1).strip()
        elif m_v1:
            info["hasProfileVar"] = True
            info["profileName"] = m_v1.group(1).strip()
        return info

    def _read_lsfg_process_name(self) -> str:
        info = self._inspect_lsfg_wrapper()
        if info["profileName"]:
            return str(info["profileName"])
        return "decky-lsfg-vk"

    def _find_lossless_dll(self, ver: Optional[int] = None) -> str:
        target_ver = int(ver) if ver in (1, 2) else self._detect_lsfg_version()
        dll_names = ("lsfg-vk.dll", "Lossless.dll") if target_ver == 2 else ("Lossless.dll", "lsfg-vk.dll")
        if self._cached_lossless_dll and Path(self._cached_lossless_dll).is_file():
            cached_name = Path(self._cached_lossless_dll).name
            if cached_name == dll_names[0]:
                return self._cached_lossless_dll
        sa_dirs = list(self._discover_steamapps_dirs())
        # Also probe removable SD cards & secondary mounts on SteamOS / Bazzite
        for mount_base in (Path("/run/media"), Path("/var/mnt")):
            if not mount_base.is_dir():
                continue
            try:
                for p in mount_base.glob("*/*/steamapps"):
                    if p.is_dir():
                        sa_dirs.append(p)
                for p in mount_base.glob("*/steamapps"):
                    if p.is_dir():
                        sa_dirs.append(p)
            except OSError:
                pass
        for dll_name in dll_names:
            for sa in sa_dirs:
                cand = sa / "common" / "Lossless Scaling" / dll_name
                if cand.exists():
                    self._cached_lossless_dll = str(cand)
                    return self._cached_lossless_dll
        self._cached_lossless_dll = ""
        return ""

    def _find_game_exe_name(self, app_id: Optional[str]) -> str:
        """Extract the real game executable basename (e.g. Cyberpunk2077.exe) from running game PIDs."""
        aid = str(app_id or "").strip()
        if not aid:
            return ""
        pids = self._find_game_pids(aid)
        fallback = ""
        for pid in pids:
            try:
                raw = (self.proc_root / str(pid) / "cmdline").read_bytes()
                args = [a.decode("utf-8", errors="ignore") for a in raw.split(b"\x00") if a]
            except OSError:
                continue
            for arg in args:
                cleaned = arg.strip().strip('"').strip("'")
                if not cleaned or cleaned.startswith("-"):
                    continue
                base = cleaned.replace("\\", "/").rsplit("/", 1)[-1]
                low = base.lower()
                if not base or low in self._IGNORED_EXE_NAMES:
                    continue
                if low.endswith(".exe"):
                    return base
                if not fallback and "." not in base and "/" not in base:
                    fallback = base
        return fallback

    def is_lsfg_hooked_in_game(self, app_id: Optional[str]) -> bool:
        """Lightweight 2s-cached check whether liblsfg-vk.so is actually loaded in the running game."""
        aid = str(app_id or "").strip()
        if not aid or aid == "0":
            return False
        now = time.monotonic()
        c_aid, c_val, c_ts = self._lsfg_hook_cache
        if c_aid == aid and (now - c_ts) < 2.0:
            return c_val
        hooked = False
        for pid in self._find_game_pids(aid):
            try:
                maps_txt = (self.proc_root / str(pid) / "maps").read_text(encoding="utf-8", errors="ignore")
                if "liblsfg-vk-layer.so" in maps_txt or "liblsfg-vk.so" in maps_txt:
                    hooked = True
                    break
            except OSError:
                continue
        self._lsfg_hook_cache = (aid, hooked, now)
        return hooked

    def is_lsfg_installed(self) -> bool:
        if self.lsfg_conf.exists() or (self.user_home / "lsfg").exists() or self._find_lsfg_lib() is not None:
            return True
        return self._find_lsfg_layer() is not None

    @staticmethod
    def _match_lsfg_preset(prof: Dict[str, Any], allow_fp16: bool) -> str:
        mult = int(prof.get("multiplier", 1))
        if mult <= 1:
            return "off"
        flow = int(round(float(prof.get("flow_scale", 0.8)) * 100))
        perf = bool(prof.get("performance_mode", False))
        pacing = str(prof.get("pacing_mode", "vsync")).lower()
        if mult == 2 and flow == 75 and perf and pacing == "vsync" and allow_fp16:
            return "smooth"
        if mult == 2 and flow == 90 and not perf and pacing == "vsync" and allow_fp16:
            return "crisp"
        if mult == 3 and flow == 65 and perf and pacing == "none" and allow_fp16:
            return "vrr"
        return "custom"

    def _read_lsfg_data(self) -> Dict[str, Any]:
        ver = self._detect_lsfg_version()
        target_name = self._read_lsfg_process_name()
        default_entry: Dict[str, Any] = {
            "model": "auto",
            "active_in": [],
            "pacing_mode": "vsync",
            "multiplier": 2,
            "flow_scale": 0.75,
            "performance_mode": True,
            "hdr_mode": False,
            "color_space": "srgb",
            "transfer_function": "srgb",
            "experimental_present_mode": "",
            "override_present_mode": True,
            "preserve_swapchain_image_count": False,
            "_extra": {},
        }

        def make_default(file_ver: int = 0) -> Dict[str, Any]:
            return {
                "version": ver,
                "file_version": file_ver or ver,
                "global": {"dll": self._find_lossless_dll(ver), "allow_fp16": True, "_extra": {}},
                "profiles": {target_name: copy.deepcopy(default_entry)},
            }

        if not self.lsfg_conf.exists():
            return make_default(ver)
        try:
            raw = tomllib.loads(self.lsfg_conf.read_text(encoding="utf-8"))
            file_ver = raw.get("version")
            if file_ver not in (1, 2):
                return make_default(0)
            g = raw.get("global", {}) if isinstance(raw.get("global"), dict) else {}
            dll = str(g.get("dll", "") or "") or self._find_lossless_dll(ver)
            allow_fp16 = (not bool(g.get("no_fp16", False))) if file_ver == 1 else bool(g.get("allow_fp16", True))
            extra_global = {k: v for k, v in g.items() if k not in ("dll", "allow_fp16", "no_fp16")}

            known_prof_keys = {
                "exe", "name", "model", "active_in", "pacing_mode", "pacing",
                "multiplier", "flow_scale", "performance_mode", "hdr_mode",
                "color_space", "transfer_function",
                "experimental_present_mode", "override_present_mode",
                "preserve_swapchain_image_count",
            }
            profiles: Dict[str, Dict[str, Any]] = {}
            entries = raw.get("game", []) if file_ver == 1 else raw.get("profile", [])
            key_field = "exe" if file_ver == 1 else "name"
            for p in entries:
                if not isinstance(p, dict):
                    continue
                name = str(p.get(key_field, ""))
                if not name:
                    continue
                exp_pm = str(p.get("experimental_present_mode", "") or "").strip().lower()
                override_pm = bool(p.get("override_present_mode", True))
                raw_pacing = str(p.get("pacing_mode", p.get("pacing", "")) or "").strip().lower()
                if not raw_pacing:
                    raw_pacing = "none" if exp_pm == "immediate" else "vsync"
                pacing_norm = "none" if (raw_pacing in ("none", "immediate", "off") or (file_ver == 2 and not override_pm)) else "vsync"
                color_space = str(p.get("color_space", "") or "").strip().lower() or "srgb"
                transfer_fn = str(p.get("transfer_function", "") or "").strip().lower() or "srgb"
                hdr_enabled = bool(p.get("hdr_mode", False)) or color_space in ("scrgb", "hdr10") or transfer_fn in ("linear", "pq", "hlg")
                profiles[name] = {
                    "model": self._normalize_lsfg_model(p.get("model")),
                    "active_in": list(p.get("active_in", [])) if isinstance(p.get("active_in"), list) else ([str(p["active_in"])] if p.get("active_in") else []),
                    "pacing_mode": pacing_norm,
                    "multiplier": max(1, min(4, int(p.get("multiplier", 2)))),
                    "flow_scale": max(0.25, min(1.0, float(p.get("flow_scale", 0.75)))),
                    "performance_mode": bool(p.get("performance_mode", False)),
                    "hdr_mode": hdr_enabled,
                    "color_space": color_space,
                    "transfer_function": transfer_fn,
                    "experimental_present_mode": exp_pm,
                    "override_present_mode": override_pm,
                    "preserve_swapchain_image_count": bool(p.get("preserve_swapchain_image_count", False)),
                    "_extra": {k: v for k, v in p.items() if k not in known_prof_keys},
                }
            if target_name not in profiles:
                profiles[target_name] = copy.deepcopy(default_entry)
            return {
                "version": ver,
                "file_version": int(file_ver),
                "global": {"dll": dll, "allow_fp16": allow_fp16, "_extra": extra_global},
                "profiles": profiles,
            }
        except Exception:
            return make_default(0)

    def _active_lsfg_profile_name(self, profiles: Dict[str, Dict[str, Any]]) -> str:
        target = self._read_lsfg_process_name()
        if target in profiles:
            return target
        return next(iter(profiles.keys()), target)

    def get_lsfg_state(self, active_app_id: Optional[str] = None) -> Dict[str, Any]:
        installed = self.is_lsfg_installed()
        wrap_info = self._inspect_lsfg_wrapper()
        wrapper_ready = bool(wrap_info["exists"] and wrap_info["executable"] and wrap_info["hasExec"])
        if not installed:
            return {
                "installed": False,
                "version": 0,
                "supportsLsfg4": False,
                "model": "auto",
                "libFound": False,
                "layerFound": False,
                "dllFound": False,
                "wrapperReady": wrapper_ready,
                "wrapperManaged": bool(wrap_info["managed"]),
                "wrapperHasProfile": bool(wrap_info["hasProfileVar"]),
                "confVersionMismatch": False,
                "wrapperToken": "~/lsfg",
                "profileName": "",
                "multiplier": 1,
                "flowScalePct": 75,
                "performanceMode": True,
                "allowFp16": True,
                "pacingMode": "vsync",
                "hdrMode": False,
                "overridePresentMode": True,
                "preserveSwapchain": False,
                "presetId": "off",
                "activeInGame": False,
                "issues": [],
            }
        data = self._read_lsfg_data()
        pname = self._active_lsfg_profile_name(data["profiles"])
        prof = data["profiles"][pname]
        dll_path = str(data["global"].get("dll", "") or "")
        lib_found = self._find_lsfg_lib() is not None
        layer_found = self._find_lsfg_layer() is not None
        dll_found = bool(dll_path and Path(dll_path).is_file())
        ver, supports_40 = self._detect_lsfg_runtime()
        file_ver = int(data.get("file_version", ver))
        conf_mismatch = self.lsfg_conf.exists() and (file_ver != ver)
        allow_fp16 = bool(data["global"].get("allow_fp16", True))
        active_in_game = self.is_lsfg_hooked_in_game(active_app_id) if active_app_id else False
        prof_model = self._normalize_lsfg_model(prof.get("model"))

        issues: List[str] = []
        if not lib_found:
            issues.append("lsfg-vk layer library missing")
        if not layer_found and lib_found:
            issues.append("Vulkan implicit layer JSON missing")
        if not dll_found:
            issues.append("lsfg-vk.dll missing (select 'lsfg-vk' beta in Steam)" if ver == 2 else "Lossless.dll missing")
        if conf_mismatch:
            issues.append(f"conf.toml v{file_ver} ≠ runtime v{ver}")
        if wrap_info["exists"] and not wrap_info["executable"]:
            issues.append("~/lsfg not executable")
        if wrap_info["managed"] and ver == 2 and not wrap_info["hasProfileVar"]:
            issues.append("~/lsfg missing LSFGVK_PROFILE")

        return {
            "installed": True,
            "version": ver,
            "supportsLsfg4": bool(supports_40 or prof_model == "lsfg-4.0"),
            "model": prof_model,
            "libFound": lib_found,
            "layerFound": layer_found,
            "dllFound": dll_found,
            "wrapperReady": wrapper_ready,
            "wrapperManaged": bool(wrap_info["managed"]),
            "wrapperHasProfile": bool(wrap_info["hasProfileVar"]),
            "confVersionMismatch": conf_mismatch,
            "wrapperToken": "~/lsfg",
            "profileName": pname,
            "multiplier": int(prof["multiplier"]),
            "flowScalePct": int(round(float(prof["flow_scale"]) * 100)),
            "performanceMode": bool(prof["performance_mode"]),
            "allowFp16": allow_fp16,
            "pacingMode": str(prof.get("pacing_mode", "vsync")),
            "hdrMode": bool(prof.get("hdr_mode", False)),
            "overridePresentMode": bool(prof.get("override_present_mode", True)),
            "preserveSwapchain": bool(prof.get("preserve_swapchain_image_count", False)),
            "presetId": self._match_lsfg_preset(prof, allow_fp16),
            "activeInGame": active_in_game,
            "issues": issues,
        }

    def _write_lsfg_data(self, data: Dict[str, Any]) -> None:
        ver = int(data["version"])
        extra_global = data["global"].get("_extra", {})
        if ver == 1:
            lines = ["version = 1", "", "[global]"]
            if data["global"]["dll"]:
                lines.append(f"dll = {_toml_val(data['global']['dll'])}")
            if not data["global"]["allow_fp16"]:
                lines.append("no_fp16 = true")
            for k, v in sorted(extra_global.items()):
                lines.append(f"{k} = {_toml_val(v)}")
            for exe_name, cfg in sorted(data["profiles"].items()):
                lines.extend([
                    "",
                    "[[game]]",
                    f"exe = {_toml_val(exe_name)}",
                    f"multiplier = {int(cfg['multiplier'])}",
                    f"flow_scale = {float(cfg['flow_scale'])}",
                    f"performance_mode = {_toml_val(bool(cfg['performance_mode']))}",
                    f"hdr_mode = {_toml_val(bool(cfg.get('hdr_mode', False)))}",
                ])
                exp_pm = str(cfg.get("experimental_present_mode", "") or "").strip()
                if not exp_pm and cfg.get("pacing_mode") == "none":
                    exp_pm = "immediate"
                if exp_pm:
                    lines.append(f"experimental_present_mode = {_toml_val(exp_pm)}")
                for k, v in sorted(cfg.get("_extra", {}).items()):
                    lines.append(f"{k} = {_toml_val(v)}")
        else:
            lines = ["version = 2", "", "[global]"]
            if data["global"]["dll"]:
                lines.append(f"dll = {_toml_val(data['global']['dll'])}")
            lines.append(f"allow_fp16 = {_toml_val(bool(data['global']['allow_fp16']))}")
            for k, v in sorted(extra_global.items()):
                lines.append(f"{k} = {_toml_val(v)}")
            for name, cfg in sorted(data["profiles"].items()):
                lines.extend(["", "[[profile]]", f"name = {_toml_val(name)}"])
                prof_model = self._normalize_lsfg_model(cfg.get("model"))
                if prof_model in ("lsfg-4.0", "lsfg-3.1"):
                    lines.append(f"model = {_toml_val(prof_model)}")
                # Filter out legacy purely-numeric Steam App IDs (lsfg-vk v2 matches exe names, not appids)
                clean_active_in = [x for x in cfg.get("active_in", []) if isinstance(x, str) and x.strip() and not x.strip().isdigit()]
                if clean_active_in:
                    lines.append(f"active_in = {_toml_val(clean_active_in)}")
                # lsfg-vk 2.1.0 only accepts pacing = "vsync"; low-latency/VRR disables override_present_mode
                is_low_lat = str(cfg.get("pacing_mode", "vsync")).lower() == "none"
                override_pm = False if is_low_lat else bool(cfg.get("override_present_mode", True))
                # lsfg-vk 2.1.0 replaces legacy hdr_mode with color_space + transfer_function
                hdr_on = bool(cfg.get("hdr_mode", False))
                cs = str(cfg.get("color_space", "srgb") or "srgb").lower()
                tf = str(cfg.get("transfer_function", "srgb") or "srgb").lower()
                if hdr_on:
                    if cs not in ("scrgb", "hdr10"):
                        cs = "scrgb"
                    if tf not in ("linear", "pq", "hlg"):
                        tf = "linear"
                else:
                    cs = "srgb"
                    tf = "srgb"
                lines.extend([
                    f"pacing = {_toml_val('vsync')}",
                    f"multiplier = {int(cfg['multiplier'])}",
                    f"flow_scale = {float(cfg['flow_scale'])}",
                    f"performance_mode = {_toml_val(bool(cfg['performance_mode']))}",
                    f"color_space = {_toml_val(cs)}",
                    f"transfer_function = {_toml_val(tf)}",
                    f"override_present_mode = {_toml_val(override_pm)}",
                    f"preserve_swapchain_image_count = {_toml_val(bool(cfg.get('preserve_swapchain_image_count', False)))}",
                ])
                for k, v in sorted(cfg.get("_extra", {}).items()):
                    lines.append(f"{k} = {_toml_val(v)}")

        self.lsfg_conf.parent.mkdir(parents=True, exist_ok=True)
        self._chown(self.lsfg_conf.parent)
        tmp = self.lsfg_conf.with_suffix(".toml.tmp")
        tmp.write_text("\n".join(lines) + "\n", encoding="utf-8")
        os.chmod(tmp, 0o644)
        self._chown(tmp)
        os.replace(tmp, self.lsfg_conf)
        self._chown(self.lsfg_conf)

    def _build_lsfg_wrapper_script(self, ver: int, profile_name: str, hdr_mode: bool = False) -> str:
        dxvk_hdr = "1" if hdr_mode else "0"
        if ver == 1:
            return "\n".join([
                "#!/bin/sh",
                "# Managed by Electron Handheld (lsfg-vk v1)",
                "export ENABLE_GAMESCOPE_WSI=0",
                f"export DXVK_HDR={dxvk_hdr}",
                f"export LSFG_PROCESS={shlex.quote(profile_name)}",
                'exec "$@"',
                "",
            ])
        return "\n".join([
            "#!/bin/sh",
            "# Managed by Electron Handheld (lsfg-vk v2)",
            "export ENABLE_GAMESCOPE_WSI=0",
            f"export DXVK_HDR={dxvk_hdr}",
            f"export LSFGVK_CONFIG={shlex.quote(str(self.lsfg_conf))}",
            f'export LSFGVK_PROFILE="${{LSFGVK_PROFILE:-{profile_name}}}"',
            'exec "$@"',
            "",
        ])

    def _ensure_lsfg_wrapper(self, ver: int, profile_name: str, hdr_mode: bool = False) -> Tuple[bool, str]:
        wrapper = self.user_home / "lsfg"
        need_write = False
        if wrapper.exists() or wrapper.is_symlink():
            if wrapper.is_dir() or not wrapper.is_file():
                return False, "~/lsfg exists but is not a regular file."
            try:
                content = wrapper.read_text(encoding="utf-8", errors="ignore")
            except OSError as exc:
                return False, f"Cannot read ~/lsfg: {exc}"
            if "# Managed by Electron" in content:
                # Safely upgrade/sync Electron-managed wrapper (adds LSFGVK_PROFILE, syncs DXVK_HDR & ver)
                desired = self._build_lsfg_wrapper_script(ver, profile_name, hdr_mode=hdr_mode)
                if content != desired:
                    need_write = True
                elif not os.access(wrapper, os.X_OK):
                    try:
                        os.chmod(wrapper, 0o755)
                    except OSError as exc:
                        return False, f"Cannot chmod +x ~/lsfg: {exc}"
            else:
                if "exec" not in content:
                    return False, '~/lsfg is missing exec "$@" — refusing to risk game launch.'
                if not os.access(wrapper, os.X_OK):
                    try:
                        os.chmod(wrapper, 0o755)
                    except OSError as exc:
                        return False, f"Cannot chmod +x ~/lsfg: {exc}"
        else:
            need_write = True

        if need_write:
            script = self._build_lsfg_wrapper_script(ver, profile_name, hdr_mode=hdr_mode)
            try:
                tmp = self.user_home / ".lsfg.electron.tmp"
                tmp.write_text(script, encoding="utf-8")
                os.chmod(tmp, 0o755)
                self._chown(tmp)
                os.replace(tmp, wrapper)
                self._chown(wrapper)
            except OSError as exc:
                return False, f"Failed to create ~/lsfg wrapper: {exc}"

        try:
            chk = subprocess.run(
                ["sh", "-n", str(wrapper)],
                capture_output=True,
                text=True,
                timeout=3,
                env=self._clean_env(for_user=False),
            )
            if chk.returncode != 0:
                err = (chk.stderr or chk.stdout or "syntax error").strip()
                return False, f"~/lsfg shell syntax error: {err}"
        except (OSError, subprocess.SubprocessError):
            pass

        if not os.access(wrapper, os.X_OK):
            return False, "~/lsfg is not executable."
        return True, "~/lsfg"

    def prepare_lsfg_game(self, app_id: str, game_name: str = "", enable: bool = True) -> Dict[str, Any]:
        """Preflight & configure lsfg-vk (v1 & v2) before updating Steam launch options."""
        aid = str(app_id or "").strip()
        if not enable:
            # Disabling must ALWAYS succeed even if lsfg-vk/Lossless.dll was uninstalled
            try:
                if self.lsfg_conf.exists() and aid:
                    data = self._read_lsfg_data()
                    if int(data["version"]) == 2:
                        exe_name = self._find_game_exe_name(aid)
                        changed = False
                        for cfg in data["profiles"].values():
                            active_in = cfg.get("active_in", [])
                            next_in = [x for x in active_in if x != aid and (not exe_name or x != exe_name)]
                            if len(next_in) != len(active_in):
                                cfg["active_in"] = next_in
                                changed = True
                        if changed:
                            self._write_lsfg_data(data)
            except Exception:
                pass
            return {
                "ok": True,
                "wrapperToken": "~/lsfg",
                "version": int(self._detect_lsfg_version()) if self.is_lsfg_installed() else 0,
                "profileName": "",
                "multiplier": 1,
                "bumpedMultiplier": False,
                "message": "LSFG disabled for game",
            }

        if self._find_lsfg_lib() is None:
            return {"ok": False, "message": "lsfg-vk runtime (liblsfg-vk-layer.so / liblsfg-vk.so) not found — install lsfg-vk first."}

        data = self._read_lsfg_data()
        ver = int(data["version"])
        dll_path = str(data["global"].get("dll", "") or "") or self._find_lossless_dll(ver)
        if not dll_path or not Path(dll_path).is_file():
            hint = "lsfg-vk.dll not found — switch Lossless Scaling to the 'lsfg-vk' branch on Steam." if ver == 2 else "Lossless.dll not found — install Lossless Scaling on Steam."
            return {"ok": False, "message": hint}
        data["global"]["dll"] = dll_path

        pname = self._active_lsfg_profile_name(data["profiles"])
        target_prof = data["profiles"][pname]

        ok_wrap, wrap_res = self._ensure_lsfg_wrapper(ver, pname, hdr_mode=bool(target_prof.get("hdr_mode", False)))
        if not ok_wrap:
            return {"ok": False, "message": wrap_res}

        # Re-read profile name in case an existing custom ~/lsfg specifies LSFGVK_PROFILE / LSFG_PROCESS
        pname = self._active_lsfg_profile_name(data["profiles"])
        target_prof = data["profiles"][pname]

        if ver == 2 and aid:
            # Auto-register real executable name (e.g. Cyberpunk2077.exe) when game is running;
            # LSFGVK_PROFILE in ~/lsfg guarantees activation even before launch or on launchers.
            exe_name = self._find_game_exe_name(aid)
            if exe_name:
                active_in = [x for x in target_prof.get("active_in", []) if not str(x).isdigit()]
                if exe_name not in active_in:
                    active_in.append(exe_name)
                target_prof["active_in"] = active_in

        bumped = False
        if int(target_prof["multiplier"]) < 2:
            target_prof["multiplier"] = 2
            bumped = True

        try:
            self._write_lsfg_data(data)
        except Exception as exc:
            return {"ok": False, "message": f"Failed to write lsfg-vk conf.toml: {exc}"}

        mult = int(target_prof["multiplier"])
        label = game_name.strip() or (f"App {aid}" if aid else "game")
        return {
            "ok": True,
            "wrapperToken": wrap_res,
            "version": ver,
            "profileName": pname,
            "multiplier": mult,
            "bumpedMultiplier": bumped,
            "message": f"LSFG {mult}× ready for {label}",
        }

    def set_lsfg(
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
        if not self.is_lsfg_installed():
            return {"ok": False, "message": "lsfg-vk not installed."}
        try:
            data = self._read_lsfg_data()
            ver = int(data["version"])
            pname = self._active_lsfg_profile_name(data["profiles"])
            prof = data["profiles"][pname]
            if multiplier is not None:
                prof["multiplier"] = max(1, min(4, int(multiplier)))
            if flow_scale_pct is not None:
                prof["flow_scale"] = round(max(25, min(100, int(flow_scale_pct))) / 100.0, 2)
            if performance_mode is not None:
                prof["performance_mode"] = bool(performance_mode)
            if model is not None:
                prof["model"] = self._normalize_lsfg_model(model)
            if allow_fp16 is not None:
                data["global"]["allow_fp16"] = bool(allow_fp16)
            if pacing_mode is not None:
                pm = str(pacing_mode).strip().lower()
                if pm in ("vsync", "none"):
                    prof["pacing_mode"] = pm
                    if ver == 1:
                        prof["experimental_present_mode"] = "immediate" if pm == "none" else "fifo"
                    elif override_present_mode is None:
                        prof["override_present_mode"] = (pm == "vsync")
            if hdr_mode is not None:
                prof["hdr_mode"] = bool(hdr_mode)
                if bool(hdr_mode):
                    if prof.get("color_space") not in ("scrgb", "hdr10"):
                        prof["color_space"] = "scrgb"
                    if prof.get("transfer_function") not in ("linear", "pq", "hlg"):
                        prof["transfer_function"] = "linear"
                else:
                    prof["color_space"] = "srgb"
                    prof["transfer_function"] = "srgb"
                wrap_info = self._inspect_lsfg_wrapper()
                if wrap_info["managed"]:
                    self._ensure_lsfg_wrapper(ver, pname, hdr_mode=bool(hdr_mode))
            if override_present_mode is not None:
                prof["override_present_mode"] = bool(override_present_mode)
                if ver == 2 and pacing_mode is None:
                    prof["pacing_mode"] = "vsync" if bool(override_present_mode) else "none"
            if preserve_swapchain is not None:
                prof["preserve_swapchain_image_count"] = bool(preserve_swapchain)

            self._write_lsfg_data(data)
            m = prof["multiplier"]
            return {
                "ok": True,
                "message": f"LSFG v{ver} {'OFF (1×)' if m <= 1 else f'{m}×'} • Flow {int(round(prof['flow_scale'] * 100))}%",
            }
        except Exception as exc:
            return {"ok": False, "message": f"lsfg-vk update failed: {exc}"}

    def apply_lsfg_preset(self, preset_id: str) -> Dict[str, Any]:
        if not self.is_lsfg_installed():
            return {"ok": False, "message": "lsfg-vk not installed."}
        pid = str(preset_id or "").strip().lower()
        spec = self._LSFG_PRESETS.get(pid)
        if not spec:
            return {"ok": False, "message": f"Unknown LSFG preset: {preset_id}"}
        flow_pct = int(round(float(spec["flow_scale"]) * 100)) if "flow_scale" in spec else None
        res = self.set_lsfg(
            multiplier=spec.get("multiplier"),
            flow_scale_pct=flow_pct,
            performance_mode=spec.get("performance_mode"),
            allow_fp16=spec.get("allow_fp16"),
            pacing_mode=spec.get("pacing_mode"),
        )
        if res.get("ok"):
            res["message"] = f"LSFG → {spec['label']}"
        return res

    def repair_lsfg(self) -> Dict[str, Any]:
        """Auto-repair lsfg-vk conf.toml schema, DLL path, FP16 flag & ~/lsfg wrapper."""
        if self._find_lsfg_lib() is None:
            return {"ok": False, "message": "lsfg-vk runtime (liblsfg-vk-layer.so / liblsfg-vk.so) not found — install lsfg-vk runtime first."}
        try:
            self._cached_lossless_dll = ""
            data = self._read_lsfg_data()
            ver = int(data["version"])
            fixes: List[str] = []

            if int(data.get("file_version", ver)) != ver:
                fixes.append(f"migrated conf.toml → v{ver}")

            dll_path = self._find_lossless_dll(ver)
            if dll_path and data["global"].get("dll") != dll_path:
                data["global"]["dll"] = dll_path
                fixes.append(f"linked {Path(dll_path).name}")

            if not data["global"].get("allow_fp16", True):
                data["global"]["allow_fp16"] = True
                fixes.append("enabled FP16")

            pname = self._active_lsfg_profile_name(data["profiles"])
            prof = data["profiles"][pname]
            ok_wrap, wrap_msg = self._ensure_lsfg_wrapper(ver, pname, hdr_mode=bool(prof.get("hdr_mode", False)))
            if not ok_wrap:
                return {"ok": False, "message": wrap_msg}
            fixes.append("verified ~/lsfg")

            self._write_lsfg_data(data)
            summary = ", ".join(fixes) if fixes else "already healthy"
            return {"ok": True, "message": f"LSFG v{ver} repaired ({summary})"}
        except Exception as exc:
            return {"ok": False, "message": f"LSFG repair failed: {exc}"}

    # ==================== 3. ORPHANED SHADER & COMPATDATA STORAGE CLEANER ====================

    def _discover_steamapps_dirs(self) -> List[Path]:
        roots = [
            self.user_home / ".local" / "share" / "Steam",
            self.user_home / ".steam" / "steam",
            self.user_home / ".var" / "app" / "com.valvesoftware.Steam" / ".local" / "share" / "Steam",
        ]
        seen: Set[str] = set()
        dirs: List[Path] = []

        def add_sa(p: Path) -> None:
            if not p.is_dir():
                return
            real = os.path.realpath(str(p))
            if real not in seen:
                seen.add(real)
                dirs.append(Path(real))

        for r in roots:
            if not r.is_dir():
                continue
            sa = r / "steamapps"
            add_sa(sa)
            vdf = sa / "libraryfolders.vdf"
            if vdf.exists():
                try:
                    txt = vdf.read_text(encoding="utf-8", errors="ignore")
                    for m in re.finditer(r'"path"\s+"([^"]+)"', txt):
                        add_sa(Path(m.group(1).replace("\\\\", "/")) / "steamapps")
                except OSError:
                    pass
        return dirs

    @staticmethod
    def _dir_size_bytes(path: Path) -> int:
        total = 0
        try:
            for root, _dirs, files in os.walk(path):
                for fn in files:
                    fp = os.path.join(root, fn)
                    try:
                        if not os.path.islink(fp):
                            total += os.path.getsize(fp)
                    except OSError:
                        pass
        except OSError:
            pass
        return total

    def scan_storage(self) -> Dict[str, Any]:
        sa_dirs = self._discover_steamapps_dirs()
        installed: Set[str] = set(_PROTECTED_STEAM_APPIDS)
        for sa in sa_dirs:
            for acf in sa.glob("appmanifest_*.acf"):
                m = re.match(r"appmanifest_(\d+)\.acf$", acf.name)
                if m:
                    installed.add(m.group(1))

        orphan_shader_bytes = 0
        orphan_shader_count = 0
        orphan_compat_bytes = 0
        orphan_compat_count = 0
        active_shader_bytes = 0

        for sa in sa_dirs:
            for kind in ("shadercache", "compatdata"):
                kdir = sa / kind
                if not kdir.is_dir():
                    continue
                for child in kdir.iterdir():
                    if not child.is_dir() or not child.name.isdigit():
                        continue
                    aid_int = int(child.name)
                    # Never touch non-Steam shortcuts (>= 2_000_000_000) or Steam runtimes
                    if aid_int >= 2_000_000_000 or child.name in installed:
                        if kind == "shadercache":
                            active_shader_bytes += self._dir_size_bytes(child)
                        continue
                    sz = self._dir_size_bytes(child)
                    if kind == "shadercache":
                        orphan_shader_bytes += sz
                        orphan_shader_count += 1
                    else:
                        orphan_compat_bytes += sz
                        orphan_compat_count += 1

        total_orphan = orphan_shader_bytes + orphan_compat_bytes
        return {
            "ok": True,
            "orphanCount": orphan_shader_count + orphan_compat_count,
            "orphanShaderCount": orphan_shader_count,
            "orphanCompatCount": orphan_compat_count,
            "orphanBytes": total_orphan,
            "orphanReadable": _fmt_bytes(total_orphan),
            "orphanShaderReadable": _fmt_bytes(orphan_shader_bytes),
            "orphanCompatReadable": _fmt_bytes(orphan_compat_bytes),
            "activeShaderBytes": active_shader_bytes,
            "activeShaderReadable": _fmt_bytes(active_shader_bytes),
        }

    def clean_storage(self, mode: str = "orphans") -> Dict[str, Any]:
        """mode='orphans' removes uninstalled shadercache+compatdata; mode='shaders' clears all shadercache only (never touches saves)."""
        sa_dirs = self._discover_steamapps_dirs()
        installed: Set[str] = set(_PROTECTED_STEAM_APPIDS)
        for sa in sa_dirs:
            for acf in sa.glob("appmanifest_*.acf"):
                m = re.match(r"appmanifest_(\d+)\.acf$", acf.name)
                if m:
                    installed.add(m.group(1))

        freed = 0
        removed = 0
        kinds = ("shadercache",) if mode == "shaders" else ("shadercache", "compatdata")

        for sa in sa_dirs:
            for kind in kinds:
                kdir = sa / kind
                if not kdir.is_dir():
                    continue
                for child in list(kdir.iterdir()):
                    if not child.is_dir() or not child.name.isdigit():
                        continue
                    aid_int = int(child.name)
                    if mode == "orphans" and (aid_int >= 2_000_000_000 or child.name in installed):
                        continue
                    sz = self._dir_size_bytes(child)
                    try:
                        shutil.rmtree(child)
                        freed += sz
                        removed += 1
                    except OSError:
                        pass

        return {
            "ok": True,
            "freedBytes": freed,
            "freedReadable": _fmt_bytes(freed),
            "removedCount": removed,
            "message": f"Freed {_fmt_bytes(freed)} ({removed} folders)" if removed > 0 else "Nothing to clean",
        }

    # ==================== 4. ON-DEMAND FLATPAK UPDATER ====================

    def check_flatpak_updates(self) -> Dict[str, Any]:
        if not shutil.which("flatpak"):
            return {"ok": False, "supported": False, "count": 0, "apps": [], "message": "Flatpak not installed."}
        seen: Set[str] = set()
        apps: List[str] = []
        errors: List[str] = []
        try:
            # Check both --system (as root) and --user (as real user)
            r_sys = self._run_as_root(["flatpak", "remote-ls", "--system", "--updates", "--columns=application,name"], timeout=20.0)
            if r_sys.returncode == 0:
                for ln in r_sys.stdout.splitlines():
                    parts = [p.strip() for p in ln.split("\t") if p.strip()]
                    if parts and parts[0] not in seen:
                        seen.add(parts[0])
                        apps.append(parts[1] if len(parts) > 1 else parts[0])
            elif r_sys.stderr.strip():
                errors.append(r_sys.stderr.strip().splitlines()[-1])

            r_usr = self._run_as_user(["flatpak", "remote-ls", "--user", "--updates", "--columns=application,name"], timeout=20.0)
            if r_usr.returncode == 0:
                for ln in r_usr.stdout.splitlines():
                    parts = [p.strip() for p in ln.split("\t") if p.strip()]
                    if parts and parts[0] not in seen:
                        seen.add(parts[0])
                        apps.append(parts[1] if len(parts) > 1 else parts[0])
            elif r_usr.stderr.strip() and "No remote" not in r_usr.stderr:
                errors.append(r_usr.stderr.strip().splitlines()[-1])

            if not apps and errors and r_sys.returncode != 0 and r_usr.returncode != 0:
                return {"ok": False, "supported": True, "count": 0, "apps": [], "message": errors[0][:80]}
            return {
                "ok": True,
                "supported": True,
                "count": len(apps),
                "apps": apps[:8],
                "message": f"{len(apps)} Flatpak updates ready" if apps else "All Flatpaks up to date",
            }
        except Exception as exc:
            return {"ok": False, "supported": True, "count": 0, "apps": [], "message": str(exc)[:80]}

    def run_flatpak_updates(self) -> Dict[str, Any]:
        if not shutil.which("flatpak"):
            return {"ok": False, "message": "Flatpak not installed."}
        try:
            errs: List[str] = []
            ok_any = False

            # Run --system update directly as root (avoids headless polkit denial on Bazzite/SteamOS!)
            r_sys = self._run_as_root(["flatpak", "update", "--system", "-y", "--noninteractive"], timeout=240.0)
            if r_sys.returncode == 0:
                ok_any = True
            elif r_sys.stderr.strip():
                errs.append(r_sys.stderr.strip().splitlines()[-1])

            # Run --user update as the real desktop/Steam user
            r_usr = self._run_as_user(["flatpak", "update", "--user", "-y", "--noninteractive"], timeout=240.0)
            if r_usr.returncode == 0:
                ok_any = True
            elif r_usr.stderr.strip() and "No remote" not in r_usr.stderr:
                errs.append(r_usr.stderr.strip().splitlines()[-1])

            if ok_any and not errs:
                return {"ok": True, "message": "Flatpaks updated"}
            if ok_any and errs:
                return {"ok": True, "message": f"Updated (note: {errs[0][:60]})"}
            return {"ok": False, "message": f"Update failed: {errs[0][:70]}" if errs else "Flatpak update failed"}
        except Exception as exc:
            return {"ok": False, "message": str(exc)[:80]}

    # ==================== 6. SCREEN-OFF DOWNLOAD MODE (MAGICBLACK) ====================

    def _find_backlight_dir(self) -> Optional[Path]:
        bl_root = self.sys_root / "class" / "backlight"
        if not bl_root.is_dir():
            return None
        dirs = sorted(bl_root.iterdir())
        for d in dirs:
            if (d / "brightness").exists():
                return d
        return None

    def get_screen_off(self) -> Tuple[bool, bool]:
        bl = self._find_backlight_dir()
        if bl is None:
            return (False, False)
        try:
            cur = int((bl / "brightness").read_text(encoding="utf-8").strip())
            if cur > 0:
                self._screen_off = False
            return (True, cur == 0 and self._screen_off)
        except Exception:
            return (True, self._screen_off)

    def set_screen_off(self, off: bool) -> Dict[str, Any]:
        bl = self._find_backlight_dir()
        if bl is None:
            return {"ok": False, "message": "Backlight control unavailable."}
        bf = bl / "brightness"
        mf = bl / "max_brightness"
        try:
            cur = int(bf.read_text(encoding="utf-8").strip())
            max_b = int(mf.read_text(encoding="utf-8").strip()) if mf.exists() else 65535
            if off:
                if cur > 0:
                    self._saved_brightness = cur
                bf.write_text("0", encoding="utf-8")
                self._screen_off = True
                return {"ok": True, "screenOff": True, "message": "Screen off (tap to wake)"}
            else:
                restore = self._saved_brightness if (self._saved_brightness and self._saved_brightness > 0) else max(1, max_b // 2)
                restore = max(1, min(max_b, restore))
                bf.write_text(str(restore), encoding="utf-8")
                self._screen_off = False
                return {"ok": True, "screenOff": False, "message": "Screen restored"}
        except Exception as exc:
            return {"ok": False, "message": f"Backlight failed: {exc}"}

    def restore_screen_if_off(self) -> None:
        if self._screen_off:
            self.set_screen_off(False)

    # ==================== 7. WI-FI POWER SAVE TOGGLE ====================

    def _find_wifi_iface(self) -> Optional[str]:
        net_root = self.sys_root / "class" / "net"
        if not net_root.is_dir():
            return None
        for d in sorted(net_root.iterdir()):
            if (d / "wireless").is_dir():
                return d.name
        return None

    def get_wifi_powersave(self) -> Dict[str, Any]:
        iface = self._find_wifi_iface()
        if not iface or not shutil.which("iw"):
            return {"supported": False, "iface": "", "enabled": True}
        try:
            r = self._run_as_root(["iw", "dev", iface, "get", "power_save"], timeout=2.0)
            low = r.stdout.lower()
            enabled = "off" not in low
            return {"supported": True, "iface": iface, "enabled": enabled}
        except Exception:
            return {"supported": False, "iface": iface, "enabled": True}

    def set_wifi_powersave(self, enabled: bool) -> Dict[str, Any]:
        iface = self._find_wifi_iface()
        if not iface or not shutil.which("iw"):
            return {"ok": False, "message": "Wi-Fi power save control unavailable."}
        mode = "on" if enabled else "off"
        try:
            r = self._run_as_root(["iw", "dev", iface, "set", "power_save", mode], timeout=3.0)
            if r.returncode != 0:
                return {"ok": False, "message": r.stderr.strip()[:70] or "iw failed"}
            return {"ok": True, "message": f"Wi-Fi Power Save {'ON (battery)' if enabled else 'OFF (low ping)'}"}
        except Exception as exc:
            return {"ok": False, "message": str(exc)[:70]}

    # ==================== 8. 1-CLICK GITHUB SELF-UPDATER ====================

    def get_current_version(self) -> str:
        pkg = self.plugin_dir / "package.json"
        try:
            if pkg.exists():
                return str(json.loads(pkg.read_text(encoding="utf-8")).get("version", "0.0.0")).lstrip("v")
        except Exception:
            pass
        return "0.0.0"

    @staticmethod
    def parse_semver(ver: str) -> Tuple[int, int, int]:
        m = re.match(r"^\s*v?(\d+)(?:\.(\d+))?(?:\.(\d+))?", ver or "")
        if not m:
            return (0, 0, 0)
        return (int(m.group(1)), int(m.group(2) or 0), int(m.group(3) or 0))

    def _http_get_bytes(self, url: str, timeout: float = 20.0) -> bytes:
        # Prefer system curl with clean env so PyInstaller OpenSSL CA paths never fail on Bazzite/SteamOS
        if shutil.which("curl"):
            r = subprocess.run(
                ["curl", "-fsSL", "--max-time", str(int(timeout)), "-H", "User-Agent: Electron-Decky", url],
                capture_output=True,
                timeout=timeout + 3.0,
                env=self._clean_env(for_user=False),
            )
            if r.returncode == 0 and r.stdout:
                return r.stdout
            err = r.stderr.decode("utf-8", errors="ignore").strip()
            raise RuntimeError(err.splitlines()[-1] if err else f"curl exit {r.returncode}")
        req = urllib.request.Request(url, headers={"User-Agent": "Electron-Decky"})
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            return resp.read()

    def check_plugin_update(self, repo: str = "zach850/Electron") -> Dict[str, Any]:
        cur = self.get_current_version()
        try:
            raw = self._http_get_bytes(f"https://api.github.com/repos/{repo}/releases/latest", timeout=10.0)
            rel = json.loads(raw.decode("utf-8"))
            tag = str(rel.get("tag_name", "")).strip()
            latest = tag.lstrip("v")
            asset_url = ""
            for a in rel.get("assets", []):
                if str(a.get("name", "")) == "Electron-Decky-Plugin.zip":
                    asset_url = str(a.get("browser_download_url", ""))
                    break
            has_update = self.parse_semver(latest) > self.parse_semver(cur) and bool(asset_url)
            res = {
                "ok": True,
                "currentVersion": cur,
                "latestVersion": latest or cur,
                "hasUpdate": has_update,
                "downloadUrl": asset_url,
                "message": f"Update v{latest} available!" if has_update else f"Up to date (v{cur})",
            }
            self._cached_update = res
            return res
        except Exception as exc:
            return {
                "ok": False,
                "currentVersion": cur,
                "latestVersion": cur,
                "hasUpdate": False,
                "downloadUrl": "",
                "message": f"Update check failed: {str(exc)[:60]}",
            }

    def get_cached_update(self) -> Dict[str, Any]:
        if self._cached_update is not None:
            return self._cached_update
        cur = self.get_current_version()
        return {"ok": True, "currentVersion": cur, "latestVersion": cur, "hasUpdate": False, "downloadUrl": ""}

    def install_plugin_update(self, download_url: Optional[str] = None, restart_decky: bool = True) -> Dict[str, Any]:
        url = (download_url or "").strip()
        if not url:
            chk = self.check_plugin_update()
            if not chk.get("ok"):
                return chk
            if not chk.get("hasUpdate"):
                return {"ok": True, "message": chk.get("message", "Already up to date")}
            url = str(chk.get("downloadUrl", ""))
        if not url.startswith("https://github.com/") and not url.startswith("file://"):
            return {"ok": False, "message": "Refused non-GitHub update URL."}

        with tempfile.TemporaryDirectory(prefix="electron-decky-upd-") as tmp:
            tmp_p = Path(tmp)
            zip_path = tmp_p / "plugin.zip"
            try:
                if url.startswith("file://"):
                    shutil.copy2(url[7:], zip_path)
                else:
                    zip_path.write_bytes(self._http_get_bytes(url, timeout=45.0))
                extract_dir = tmp_p / "extracted"
                with zipfile.ZipFile(zip_path, "r") as zf:
                    for member in zf.namelist():
                        if member.startswith("/") or ".." in Path(member).parts:
                            return {"ok": False, "message": "Rejected unsafe zip entry."}
                    zf.extractall(extract_dir)

                src_root = extract_dir / "Electron" if (extract_dir / "Electron" / "plugin.json").exists() else extract_dir
                if not (src_root / "plugin.json").exists() or not (src_root / "dist" / "index.js").exists():
                    return {"ok": False, "message": "Invalid Electron-Decky-Plugin.zip package."}

                # Atomic swap with backup rollback
                backup_dir = tmp_p / "backup"
                if self.plugin_dir.exists():
                    shutil.copytree(self.plugin_dir, backup_dir)
                try:
                    self.plugin_dir.mkdir(parents=True, exist_ok=True)
                    (self.plugin_dir / "dist").mkdir(parents=True, exist_ok=True)
                    (self.plugin_dir / "py_modules").mkdir(parents=True, exist_ok=True)
                    for rel_f in ("plugin.json", "package.json", "main.py", "dist/index.js"):
                        sf = src_root / rel_f
                        if sf.exists():
                            shutil.copy2(sf, self.plugin_dir / rel_f)
                    if (src_root / "py_modules").is_dir():
                        for pyf in (src_root / "py_modules").glob("*.py"):
                            shutil.copy2(pyf, self.plugin_dir / "py_modules" / pyf.name)
                except Exception as copy_exc:
                    if backup_dir.exists():
                        shutil.copytree(backup_dir, self.plugin_dir, dirs_exist_ok=True)
                    return {"ok": False, "message": f"Install rolled back: {copy_exc}"}
            except Exception as exc:
                return {"ok": False, "message": f"Update failed: {str(exc)[:70]}"}

        new_ver = self.get_current_version()
        self._cached_update = {"ok": True, "currentVersion": new_ver, "latestVersion": new_ver, "hasUpdate": False, "downloadUrl": ""}

        if restart_decky and shutil.which("systemctl"):
            # Restart Decky cleanly 1.2s after returning this response so the UI shows confirmation first
            subprocess.Popen(
                ["/bin/sh", "-c", "sleep 1.2 && systemctl restart plugin_loader"],
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                start_new_session=True,
                env=self._clean_env(for_user=False),
            )
        return {"ok": True, "restarting": restart_decky, "message": f"Updated to v{new_ver} — reloading Decky..."}

    # ==================== 9. 1-TAP IN-GAME FPS OVERLAY (GAMESCOPE / MANGOAPP) ====================

    _FPS_OVERLAY_PRESETS: Dict[str, List[str]] = {
        "off": [
            "# electron_overlay=off",
            "no_display",
        ],
        "fps": [
            "# electron_overlay=fps",
            "legacy_layout=0",
            "fps_only",
            "position=top-left",
            "font_size=22",
            "background_alpha=0.35",
            "round_corners=6",
            "text_outline",
            "hud_compact",
        ],
        "bar": [
            "# electron_overlay=bar",
            "legacy_layout=0",
            "horizontal",
            "horizontal_stretch=0",
            "hud_no_margin",
            "hud_compact",
            "position=top-left",
            "font_size=18",
            "background_alpha=0.45",
            "round_corners=6",
            "fps",
            "fps_metrics=avg,0.01",
            "frametime",
            "gpu_stats",
            "gpu_temp",
            "gpu_power",
            "cpu_stats",
            "cpu_temp",
            "battery",
            "battery_watt",
        ],
        "full": [
            "# electron_overlay=full",
            "legacy_layout=0",
            "hud_compact",
            "position=top-left",
            "font_size=19",
            "background_alpha=0.50",
            "round_corners=8",
            "fps",
            "fps_metrics=avg,0.01",
            "frametime",
            "frame_timing",
            "gpu_stats",
            "gpu_temp",
            "gpu_power",
            "gpu_core_clock",
            "vram",
            "cpu_stats",
            "cpu_temp",
            "cpu_power",
            "ram",
            "fan",
            "battery",
            "battery_watt",
            "battery_time",
        ],
    }

    def _find_mangoapp_config(self, force: bool = False) -> Optional[Path]:
        if self._mangoapp_config_override is not None:
            p = self._mangoapp_config_override
            return p if (p.is_file() and not p.is_symlink()) else None

        # Fast-path cached PID check (avoids scanning /proc every get_state() tick!)
        if self._cached_mangoapp_pid is not None and self._cached_mangoapp_cfg is not None:
            comm_p = self.proc_root / str(self._cached_mangoapp_pid) / "comm"
            try:
                if (
                    comm_p.exists()
                    and comm_p.read_text(encoding="utf-8", errors="ignore").strip() == "mangoapp"
                    and self._cached_mangoapp_cfg.is_file()
                    and not self._cached_mangoapp_cfg.is_symlink()
                ):
                    return self._cached_mangoapp_cfg
            except OSError:
                pass
            self._cached_mangoapp_pid = None
            self._cached_mangoapp_cfg = None

        now = time.monotonic()
        if not force and now < self._mangoapp_miss_until:
            return None

        if not self.proc_root.is_dir():
            self._mangoapp_miss_until = now + 5.0
            return None

        try:
            for entry in self.proc_root.iterdir():
                if not entry.name.isdigit():
                    continue
                try:
                    comm = (entry / "comm").read_text(encoding="utf-8", errors="ignore").strip()
                    if comm != "mangoapp":
                        continue
                    env_raw = (entry / "environ").read_bytes()
                    for item in env_raw.split(b"\x00"):
                        if item.startswith(b"MANGOHUD_CONFIGFILE="):
                            cfg_str = item.split(b"=", 1)[1].decode("utf-8", errors="ignore").strip()
                            if cfg_str:
                                cfg_p = Path(cfg_str)
                                if cfg_p.is_file() and not cfg_p.is_symlink():
                                    self._cached_mangoapp_pid = int(entry.name)
                                    self._cached_mangoapp_cfg = cfg_p
                                    self._mangoapp_miss_until = 0.0
                                    return cfg_p
                except OSError:
                    continue
        except OSError:
            self._mangoapp_miss_until = now + 5.0
            return None
        self._mangoapp_miss_until = now + 5.0
        return None

    def get_fps_overlay_state(self) -> Dict[str, Any]:
        cfg = self._find_mangoapp_config()
        if cfg is None:
            return {"supported": False, "level": "off"}
        try:
            txt = cfg.read_text(encoding="utf-8", errors="ignore")
        except OSError:
            return {"supported": True, "level": "off"}

        lines = [ln.strip() for ln in txt.splitlines() if ln.strip()]
        if any(ln == "no_display" or ln == "no_display=1" for ln in lines):
            return {"supported": True, "level": "off"}
        for ln in lines:
            if ln.startswith("# electron_overlay="):
                lv = ln.split("=", 1)[1].strip().lower()
                if lv in self._FPS_OVERLAY_PRESETS:
                    return {"supported": True, "level": lv}
        # Fallback detection if user toggled Steam's native Performance Overlay slider
        if any(ln == "fps_only" or ln == "fps_only=1" for ln in lines):
            return {"supported": True, "level": "fps"}
        if any(ln == "horizontal" or ln == "horizontal=1" for ln in lines):
            return {"supported": True, "level": "bar"}
        return {"supported": True, "level": "full"}

    def set_fps_overlay(self, level: str) -> Dict[str, Any]:
        lv = str(level or "off").strip().lower()
        if lv not in self._FPS_OVERLAY_PRESETS:
            return {"ok": False, "message": f"Unknown FPS overlay level: {lv}"}
        cfg = self._find_mangoapp_config(force=True)
        if cfg is None:
            return {"ok": False, "message": "Gamescope mangoapp overlay not running."}

        # Preserve Steam's control/FSR/NIS lines from existing MANGOHUD_CONFIGFILE
        preserved: List[str] = []
        has_control = False
        try:
            existing = cfg.read_text(encoding="utf-8", errors="ignore")
            for raw in existing.splitlines():
                ln = raw.strip()
                if ln.startswith(("control=", "fsr_steam_sharpness=", "nis_steam_sharpness=")):
                    preserved.append(ln)
                    if ln.startswith("control="):
                        has_control = True
        except OSError:
            pass
        if not has_control:
            preserved.insert(0, "control=mangohud")

        payload = "\n".join(preserved + self._FPS_OVERLAY_PRESETS[lv]) + "\n"
        try:
            # IMPORTANT:
            # 1. Open WITHOUT O_CREAT or O_TRUNC (O_WRONLY | O_NOFOLLOW) so:
            #    - Linux fs.protected_regular=1/2 in sticky /tmp never rejects root with Errno 13
            #    - No 0-byte IN_MODIFY event fires before data is written (preventing mangoapp's
            #      inotify thread from waking on an empty file and delaying reload until a later tick)
            # 2. Pad shorter payloads with a trailing `# ...` comment up to old_size (<= 4096 B)
            #    so the update lands in ONE atomic os.write() syscall with zero stale keys while
            #    preserving mangoapp's inotify inode, owner, and 0600 permissions!
            flags = os.O_WRONLY | getattr(os, "O_BINARY", 0) | getattr(os, "O_NOFOLLOW", 0)
            fd = os.open(str(cfg), flags)
            try:
                old_size = os.fstat(fd).st_size
                data = payload.encode("utf-8")
                if len(data) < old_size <= 4096:
                    pad_len = old_size - len(data)
                    if pad_len >= 2:
                        data = data + b"#" + (b" " * (pad_len - 2)) + b"\n"
                    else:
                        data = data + b"\n"
                view = memoryview(data)
                written = 0
                while written < len(data):
                    n = os.write(fd, view[written:])
                    if n <= 0:
                        raise OSError("short write to mangoapp config")
                    written += n
                if old_size > len(data):
                    os.ftruncate(fd, len(data))
            finally:
                os.close(fd)
        except PermissionError:
            # Belt-and-suspenders fallback: write directly as the file's real user (UID 1000)
            try:
                r = self._run_as_user(["sh", "-c", 'cat > "$1"', "_", str(cfg)], timeout=2.0, input_text=payload)
                if r.returncode != 0:
                    err = (r.stderr or "permission denied").strip()
                    return {"ok": False, "message": f"Failed to update FPS overlay: {err[:70]}"}
            except Exception as exc:
                return {"ok": False, "message": f"Failed to update FPS overlay: {exc}"}
        except OSError as exc:
            return {"ok": False, "message": f"Failed to update FPS overlay: {exc}"}

        # mangoapp watches MANGOHUD_CONFIGFILE directly via inotify (same path as Steam's QAM slider);
        # avoid spawning blocking external reload subprocesses (e.g. mangohudctl) on the click path.
        labels = {"off": "FPS Overlay OFF", "fps": "FPS Counter ON", "bar": "FPS Bar ON", "full": "Full HUD ON"}
        return {"ok": True, "level": lv, "message": labels[lv]}
