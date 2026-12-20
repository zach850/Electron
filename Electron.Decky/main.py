"""Decky Loader entry point for Electron Handheld Control Center."""

from __future__ import annotations

import asyncio
import logging
import os
import sys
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
            "Electron Handheld loaded: device=%s backend=%s tdp=%s ec_fans=%s",
            self.engine.device_name,
            self.engine.backend,
            self.engine.supports_tdp,
            self.engine.asus_curve_hwmon is not None,
        )
        self._watcher_task = asyncio.create_task(self._ac_watcher_loop())

    async def _unload(self) -> None:
        if self._watcher_task:
            self._watcher_task.cancel()
            self._watcher_task = None
        if hasattr(self, "engine") and self.engine is not None:
            self.engine.frametimes.close()
        logger.info("Electron Handheld unloaded cleanly.")

    async def _ac_watcher_loop(self) -> None:
        while True:
            try:
                msg = self.engine.tick_ac_watcher()
                if msg:
                    logger.info("Electron AC Auto-Switch: %s", msg)
                at_msg = self.engine.tick_auto_tdp()
                if at_msg:
                    logger.info("%s", at_msg)
                cf_msg = self.engine.check_tdp_conflict()
                if cf_msg and self.engine.settings.get("tdpGuard"):
                    logger.warning("Electron Conflict Guard: %s", cf_msg)
            except asyncio.CancelledError:
                break
            except Exception as exc:
                logger.debug("Background governor error: %s", exc)
            await asyncio.sleep(1.5)

    def _ensure_engine(self) -> HandheldEngine:
        if not hasattr(self, "engine") or self.engine is None:
            self.engine = HandheldEngine()
        return self.engine

    async def get_state(self) -> Dict[str, Any]:
        return self._ensure_engine().get_state()

    async def apply_preset(self, preset_id: str) -> Dict[str, Any]:
        return self._ensure_engine().apply_preset(preset_id)

    async def set_tdp(self, spl: int, sppt: Optional[int] = None, fppt: Optional[int] = None) -> Dict[str, Any]:
        return self._ensure_engine().set_tdp(spl, sppt, fppt)

    async def set_fan_preset(self, preset: str) -> Dict[str, Any]:
        return self._ensure_engine().set_fan_preset(preset)

    async def set_cpu_boost(self, enabled: bool) -> Dict[str, Any]:
        return self._ensure_engine().set_cpu_boost(enabled)

    async def set_cpu_epp(self, epp: str) -> Dict[str, Any]:
        return self._ensure_engine().set_cpu_epp(epp)

    async def set_gpu_clock(self, min_mhz: int, max_mhz: int) -> Dict[str, Any]:
        return self._ensure_engine().set_gpu_clock(min_mhz, max_mhz)

    async def set_charge_limit(self, pct: int) -> Dict[str, Any]:
        return self._ensure_engine().set_charge_limit(pct)

    async def set_asus_toggle(self, attr: str, enabled: bool) -> Dict[str, Any]:
        return self._ensure_engine().set_asus_toggle(attr, enabled)

    async def set_ac_auto_switch(self, enabled: bool) -> Dict[str, Any]:
        return self._ensure_engine().set_ac_auto_switch(enabled)

    async def set_active_game(self, app_id: Optional[str], name: str = "") -> Dict[str, Any]:
        return self._ensure_engine().set_active_game(app_id, name)

    async def set_per_game_enabled(self, app_id: str, name: str, enabled: bool) -> Dict[str, Any]:
        return self._ensure_engine().set_per_game_enabled(app_id, name, enabled)

    async def start_efficiency_slot(self, slot: str, label: str = "") -> Dict[str, Any]:
        return self._ensure_engine().start_efficiency_slot(slot, label)

    async def stop_efficiency_slot(self) -> Dict[str, Any]:
        return self._ensure_engine().stop_efficiency_slot()

    async def apply_mangohud_preset(self, preset: str) -> Dict[str, Any]:
        return self._ensure_engine().apply_mangohud_preset(preset)

    async def set_auto_tdp(
        self,
        enabled: bool,
        target_fps: Optional[int] = None,
        min_w: Optional[int] = None,
        max_w: Optional[int] = None,
    ) -> Dict[str, Any]:
        return self._ensure_engine().set_auto_tdp(enabled, target_fps, min_w, max_w)

    async def set_tdp_guard(self, enabled: bool) -> Dict[str, Any]:
        return self._ensure_engine().set_tdp_guard(enabled)

    async def dismiss_tdp_conflict(self) -> Dict[str, Any]:
        return self._ensure_engine().dismiss_tdp_conflict()
