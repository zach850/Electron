"""Decky Loader entry point for Electron Handheld Control Center."""

from __future__ import annotations

import asyncio
import logging
import sys
import time
from pathlib import Path
from typing import Any, Dict, Optional

# Ensure py_modules is importable both under Decky PluginLoader and standalone tests
_PLUGIN_DIR = Path(__file__).resolve().parent
_PY_MODS = _PLUGIN_DIR / "py_modules"
if str(_PY_MODS) not in sys.path:
    sys.path.insert(0, str(_PY_MODS))

from handheld_engine import HandheldEngine  # noqa: E402

try:
    import decky  # type: ignore

    logger = decky.logger
except Exception:
    logger = logging.getLogger("electron-decky")


class Plugin:
    engine: HandheldEngine
    _watcher_task: Optional[asyncio.Task] = None

    async def _main(self) -> None:
        self.engine = HandheldEngine()
        logger.info(
            "Electron Handheld loaded: device=%s backend=%s tdp=%s ec_fans=%s rgb=%s",
            self.engine.device_name,
            self.engine.backend,
            self.engine.supports_tdp,
            self.engine.asus_curve_hwmon is not None,
            self.engine.rgb_led_dir is not None,
        )
        self._watcher_task = asyncio.create_task(self._watcher_loop())
        # One-shot quiet GitHub update check 4s after load (zero polling)
        asyncio.create_task(self._oneshot_update_check())

    async def _oneshot_update_check(self) -> None:
        try:
            await asyncio.sleep(4.0)
            res = await asyncio.to_thread(self.engine.tools.check_plugin_update)
            if res.get("hasUpdate"):
                logger.info("Electron Decky update available: v%s -> v%s", res.get("currentVersion"), res.get("latestVersion"))
        except Exception:
            pass

    async def _unload(self) -> None:
        if self._watcher_task:
            self._watcher_task.cancel()
            self._watcher_task = None
        if hasattr(self, "engine") and self.engine is not None:
            self.engine.tools.resume_all_paused()
            self.engine.tools.restore_screen_if_off()
            self.engine.frametimes.close()
        logger.info("Electron Handheld unloaded cleanly.")

    def _watcher_tick(self, woke_from_sleep: bool) -> None:
        if woke_from_sleep:
            res = self.engine.on_resume()
            logger.info("Electron Wake Resume Guard: %s", res.get("message", ""))

        resumed = self.engine.tools.auto_resume_terminating_paused()
        if resumed:
            logger.info("Electron Auto-Resume exiting game: %s", ", ".join(resumed))

        msg = self.engine.tick_ac_watcher()
        if msg:
            logger.info("Electron AC Auto-Switch: %s", msg)
        at_msg = self.engine.tick_auto_tdp()
        if at_msg:
            logger.info("%s", at_msg)
        cf_msg = self.engine.check_tdp_conflict()
        if cf_msg and self.engine.settings.get("tdpGuard"):
            logger.warning("Electron Conflict Guard: %s", cf_msg)
        self.engine.tick_rgb()

    async def _watcher_loop(self) -> None:
        last_wall = time.time()
        last_mono = time.monotonic()
        while True:
            try:
                now_wall = time.time()
                now_mono = time.monotonic()
                wall_dt = now_wall - last_wall
                mono_dt = now_mono - last_mono
                last_wall, last_mono = now_wall, now_mono

                # Detect sleep/wake (S0ix or S3): wall clock jumps >10s past monotonic OR tick >12s
                woke = (wall_dt - mono_dt) > 10.0 or mono_dt > 12.0
                if woke:
                    await asyncio.sleep(1.5)

                await asyncio.to_thread(self._watcher_tick, woke)
            except asyncio.CancelledError:
                break
            except Exception as exc:
                logger.debug("Background governor error: %s", exc)
            # Sub-second 500ms reaction when AutoTDP is active; calm 1.5s when idle
            autotdp_on = False
            try:
                autotdp_on = bool(self.engine._get_active_autotdp_cfg().get("enabled", False))
            except Exception:
                pass
            await asyncio.sleep(0.5 if autotdp_on else 1.5)

    def _ensure_engine(self) -> HandheldEngine:
        if not hasattr(self, "engine") or self.engine is None:
            self.engine = HandheldEngine()
        return self.engine

    async def get_state(self) -> Dict[str, Any]:
        return await asyncio.to_thread(self._ensure_engine().get_state)

    async def apply_preset(self, preset_id: str) -> Dict[str, Any]:
        return await asyncio.to_thread(self._ensure_engine().apply_preset, preset_id)

    async def set_tdp(self, spl: int, sppt: Optional[int] = None, fppt: Optional[int] = None) -> Dict[str, Any]:
        return await asyncio.to_thread(self._ensure_engine().set_tdp, spl, sppt, fppt)

    async def set_fan_preset(self, preset: str) -> Dict[str, Any]:
        return await asyncio.to_thread(self._ensure_engine().set_fan_preset, preset)

    async def set_cpu_boost(self, enabled: bool) -> Dict[str, Any]:
        return await asyncio.to_thread(self._ensure_engine().set_cpu_boost, enabled)

    async def set_smt(self, enabled: bool) -> Dict[str, Any]:
        return await asyncio.to_thread(self._ensure_engine().set_smt, enabled)

    async def set_cpu_max_clock(self, max_mhz: int) -> Dict[str, Any]:
        return await asyncio.to_thread(self._ensure_engine().set_cpu_max_clock, max_mhz)

    async def set_cpu_epp(self, epp: str) -> Dict[str, Any]:
        return await asyncio.to_thread(self._ensure_engine().set_cpu_epp, epp)

    async def set_gpu_clock(self, min_mhz: int, max_mhz: int) -> Dict[str, Any]:
        return await asyncio.to_thread(self._ensure_engine().set_gpu_clock, min_mhz, max_mhz)

    async def set_charge_limit(self, pct: int) -> Dict[str, Any]:
        return await asyncio.to_thread(self._ensure_engine().set_charge_limit, pct)

    async def set_asus_toggle(self, attr: str, enabled: bool) -> Dict[str, Any]:
        return await asyncio.to_thread(self._ensure_engine().set_asus_toggle, attr, enabled)

    async def set_ac_auto_switch(self, enabled: bool) -> Dict[str, Any]:
        return self._ensure_engine().set_ac_auto_switch(enabled)

    async def set_docked_auto_switch(self, enabled: bool) -> Dict[str, Any]:
        return self._ensure_engine().set_docked_auto_switch(enabled)

    async def set_resume_reapply(self, enabled: bool) -> Dict[str, Any]:
        return self._ensure_engine().set_resume_reapply(enabled)

    async def on_resume(self) -> Dict[str, Any]:
        await asyncio.sleep(1.2)
        return await asyncio.to_thread(self._ensure_engine().on_resume)

    async def set_rgb(
        self,
        mode: Optional[str] = None,
        color_hex: Optional[str] = None,
        brightness_pct: Optional[int] = None,
        sleep_animation: Optional[bool] = None,
    ) -> Dict[str, Any]:
        return await asyncio.to_thread(self._ensure_engine().set_rgb, mode, color_hex, brightness_pct, sleep_animation)

    async def set_active_game(self, app_id: Optional[str], name: str = "") -> Dict[str, Any]:
        return await asyncio.to_thread(self._ensure_engine().set_active_game, app_id, name)

    async def set_per_game_enabled(self, app_id: str, name: str, enabled: bool) -> Dict[str, Any]:
        return await asyncio.to_thread(self._ensure_engine().set_per_game_enabled, app_id, name, enabled)

    async def copy_slot_profile(self, direction: str) -> Dict[str, Any]:
        return self._ensure_engine().copy_slot_profile(direction)

    async def delete_per_game_profile(self, app_id: str) -> Dict[str, Any]:
        return await asyncio.to_thread(self._ensure_engine().delete_per_game_profile, app_id)

    async def set_auto_tdp(
        self,
        enabled: bool,
        target_fps: Optional[int] = None,
        min_w: Optional[int] = None,
        max_w: Optional[int] = None,
        lsfg_auto_sync: Optional[bool] = None,
    ) -> Dict[str, Any]:
        return self._ensure_engine().set_auto_tdp(enabled, target_fps, min_w, max_w, lsfg_auto_sync)

    async def set_tdp_guard(self, enabled: bool) -> Dict[str, Any]:
        return self._ensure_engine().set_tdp_guard(enabled)

    async def dismiss_tdp_conflict(self) -> Dict[str, Any]:
        return self._ensure_engine().dismiss_tdp_conflict()

    async def toggle_pause_game(self, app_id: str, pause: Optional[bool] = None) -> Dict[str, Any]:
        return await asyncio.to_thread(self._ensure_engine().tools.toggle_pause_game, app_id, pause)

    async def set_lsfg(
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
        return await asyncio.to_thread(
            self._ensure_engine().set_lsfg_for_scope,
            multiplier,
            flow_scale_pct,
            performance_mode,
            allow_fp16,
            pacing_mode,
            hdr_mode,
            override_present_mode,
            preserve_swapchain,
            model,
        )

    async def apply_lsfg_preset(self, preset_id: str) -> Dict[str, Any]:
        return await asyncio.to_thread(self._ensure_engine().apply_lsfg_preset_for_scope, preset_id)

    async def repair_lsfg(self) -> Dict[str, Any]:
        return await asyncio.to_thread(self._ensure_engine().repair_lsfg)

    async def prepare_lsfg_game(
        self,
        app_id: str,
        game_name: str = "",
        enable: bool = True,
    ) -> Dict[str, Any]:
        return await asyncio.to_thread(self._ensure_engine().tools.prepare_lsfg_game, app_id, game_name, enable)

    async def scan_storage(self) -> Dict[str, Any]:
        return await asyncio.to_thread(self._ensure_engine().tools.scan_storage)

    async def clean_storage(self, mode: str = "orphans") -> Dict[str, Any]:
        return await asyncio.to_thread(self._ensure_engine().tools.clean_storage, mode)

    async def check_flatpak_updates(self) -> Dict[str, Any]:
        return await asyncio.to_thread(self._ensure_engine().tools.check_flatpak_updates)

    async def run_flatpak_updates(self) -> Dict[str, Any]:
        return await asyncio.to_thread(self._ensure_engine().tools.run_flatpak_updates)

    async def set_screen_off(self, off: bool) -> Dict[str, Any]:
        return self._ensure_engine().tools.set_screen_off(off)

    async def get_wifi_powersave(self) -> Dict[str, Any]:
        return await asyncio.to_thread(self._ensure_engine().tools.get_wifi_powersave)

    async def set_wifi_powersave(self, enabled: bool) -> Dict[str, Any]:
        return await asyncio.to_thread(self._ensure_engine().tools.set_wifi_powersave, enabled)

    async def check_plugin_update(self) -> Dict[str, Any]:
        return await asyncio.to_thread(self._ensure_engine().tools.check_plugin_update)

    async def install_plugin_update(self) -> Dict[str, Any]:
        return await asyncio.to_thread(self._ensure_engine().tools.install_plugin_update)

    async def set_fps_overlay(self, level: str) -> Dict[str, Any]:
        return await asyncio.to_thread(self._ensure_engine().set_fps_overlay_for_scope, level)
