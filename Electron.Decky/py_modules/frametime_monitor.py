"""
Zero-injection real-time frametime & FPS reader for SteamOS / Bazzite / Linux.

Reads actual per-frame timings without hooking or injecting any game DLL/SO:
  1. Gamescope compositor stats FIFO ($XDG_RUNTIME_DIR/gamescope-stats/stats.pipe)
     opened strictly O_RDONLY | O_NONBLOCK so it NEVER blocks or hangs.
  2. MangoHud live CSV log tail fallback (if user has MangoHud logging active).

Computes rolling Avg FPS, 1% Low FPS (99th percentile frametime), and Avg Frametime (ms).
"""

from __future__ import annotations

import errno
import os
import re
import threading
import time
from collections import deque
from pathlib import Path
from typing import Deque, Dict, Optional, Tuple


_NUM_RE = re.compile(r"[-+]?\d+(?:\.\d+)?")


class FrametimeMonitor:
    def __init__(
        self,
        runtime_dir: Optional[str] = None,
        stats_pipe_override: Optional[str] = None,
        mangohud_log_dir: Optional[str] = None,
        window_size: int = 180,
    ) -> None:
        self._runtime_dir = Path(runtime_dir) if runtime_dir else self._resolve_runtime_dir()
        self._stats_pipe_override = Path(stats_pipe_override) if stats_pipe_override else None
        self._mangohud_log_dir = Path(mangohud_log_dir) if mangohud_log_dir else None
        self._auto_mangohud_dirs = self._default_mangohud_dirs() if mangohud_log_dir is None else []

        self._lock = threading.Lock()
        self._fd: Optional[int] = None
        self._fd_ino: Optional[int] = None
        self._buf: str = ""
        self._frametimes_ms: Deque[float] = deque(maxlen=max(30, window_size))
        self._last_frame_ts: float = 0.0
        self._source: str = "none"
        self._coarse_fps: float = 0.0
        self._coarse_fps_ts: float = 0.0
        self._coarse_source: str = "none"
        self._focus: str = "unknown"
        self._last_probe_ts: float = 0.0
        self._csv_path: Optional[Path] = None
        self._csv_offset: int = 0
        self._last_csv_scan_ts: float = 0.0

    @staticmethod
    def _default_mangohud_dirs() -> list[Path]:
        home_str = os.environ.get("DECKY_USER_HOME")
        home = Path(home_str) if (home_str and os.path.isdir(home_str)) else Path.home()
        return [
            home / "MangoHud",
            home / ".local" / "share" / "MangoHud",
        ]

    @staticmethod
    def _resolve_runtime_dir() -> Path:
        xdg = os.environ.get("XDG_RUNTIME_DIR")
        if xdg and os.path.isdir(xdg):
            return Path(xdg)
        # Decky runs as root; resolve the real Steam user's /run/user/<uid>
        home = os.environ.get("DECKY_USER_HOME")
        if home and os.path.isdir(home):
            try:
                uid = os.stat(home).st_uid
                cand = Path(f"/run/user/{uid}")
                if cand.is_dir():
                    return cand
            except Exception:
                pass
        return Path("/run/user/1000")

    def _find_stats_pipe(self) -> Optional[Path]:
        if self._stats_pipe_override is not None:
            return self._stats_pipe_override if self._stats_pipe_override.exists() else None

        # 1. Global gamescope-stats symlink created by gamescope-session-plus
        gs_link = self._runtime_dir / "gamescope-stats"
        if gs_link.exists():
            cand = gs_link / "stats.pipe" if gs_link.is_dir() else gs_link
            if cand.exists():
                return cand

        # 2. Fallback: newest gamescope.*/stats.pipe in runtime dir
        if self._runtime_dir.is_dir():
            cands = sorted(
                self._runtime_dir.glob("gamescope.*/stats.pipe"),
                key=lambda p: p.stat().st_mtime if p.exists() else 0.0,
                reverse=True,
            )
            if cands:
                return cands[0]
        return None

    def _ensure_open(self) -> None:
        if self._fd is not None:
            return
        now = time.monotonic()
        if now - self._last_probe_ts < 1.5:
            return
        self._last_probe_ts = now
        pipe = self._find_stats_pipe()
        if pipe is None:
            return
        try:
            st = pipe.stat()
            self._fd = os.open(str(pipe), os.O_RDONLY | os.O_NONBLOCK)
            self._fd_ino = st.st_ino
            self._buf = ""
        except OSError:
            self._fd = None
            self._fd_ino = None

    def _close_fd(self) -> None:
        if self._fd is not None:
            try:
                os.close(self._fd)
            except OSError:
                pass
            self._fd = None
            self._fd_ino = None
            self._buf = ""

    def ingest_line(self, line: str, source: str = "gamescope") -> Optional[float]:
        """Parse a single Gamescope stats or MangoHud line into frametime_ms."""
        s = line.strip()
        if not s:
            return None

        ft_ms: Optional[float] = None
        low = s.lower()

        # Gamescope focus lines: `focus=steam` | `focus=1091500` | `focus=0`
        if low.startswith("focus="):
            val = low.split("=", 1)[1].strip()
            self._focus = "steam" if val in ("steam", "0", "") else "game"
            return None

        # Gamescope formats:
        #   frametime_ms=16.67 | app_frametime_ms=16.67 | frametime=16670000 (ns) | fps=60.0
        #   or plain key=value CSV / colon-separated pairs
        if "frametime" in low:
            m = re.search(r"frametime(?:_ms|_ns)?\s*[=:,]\s*([0-9]+(?:\.[0-9]+)?)", low)
            if m:
                val = float(m.group(1))
                if "ns" in low or val > 10000.0:
                    ft_ms = val / 1_000_000.0
                elif val > 500.0:
                    # microseconds
                    ft_ms = val / 1_000.0
                else:
                    ft_ms = val
        elif "fps" in low:
            # Gamescope stats.pipe emits coarse `fps=<value>` once every 300 frames (~2.5-5s).
            # Track it separately from per-frame frametimes so live FPS is never dragged down
            # by averaging 180 old 300-frame summaries across 7-15 minutes of menus/loading!
            m = re.search(r"fps\s*[=:,]\s*([0-9]+(?:\.[0-9]+)?)", low)
            if m:
                fps = float(m.group(1))
                if 1.0 <= fps <= 1000.0:
                    self._coarse_fps = round(fps, 1)
                    self._coarse_fps_ts = time.monotonic()
                    self._coarse_source = source
                    return 1000.0 / fps
            return None
        elif "," in s:
            # MangoHud CSV row: fps,frametime,...
            parts = s.split(",")
            if len(parts) >= 2:
                try:
                    fps_v = float(parts[0])
                    ft_v = float(parts[1])
                    if 0.5 <= ft_v <= 500.0:
                        ft_ms = ft_v
                    elif 1.0 <= fps_v <= 1000.0:
                        ft_ms = 1000.0 / fps_v
                except ValueError:
                    pass

        if ft_ms is not None and 0.5 <= ft_ms <= 500.0:
            self._frametimes_ms.append(ft_ms)
            self._last_frame_ts = time.monotonic()
            self._source = source
            return ft_ms
        return None

    def poll(self) -> Dict[str, object]:
        """Non-blocking drain of available frametimes; returns live FPS & 1% Low metrics."""
        with self._lock:
            self._ensure_open()
            if self._fd is not None:
                for _ in range(64):
                    try:
                        chunk = os.read(self._fd, 8192)
                        if not chunk:
                            # On POSIX FIFOs, EOF (b"") happens whenever no writer is currently attached.
                            # Only reopen if Gamescope recreated the FIFO with a new inode!
                            cur_pipe = self._find_stats_pipe()
                            if cur_pipe is None:
                                self._close_fd()
                            else:
                                try:
                                    if cur_pipe.stat().st_ino != self._fd_ino:
                                        self._close_fd()
                                except OSError:
                                    self._close_fd()
                            break
                        self._buf += chunk.decode("utf-8", errors="ignore")
                        while "\n" in self._buf:
                            line, self._buf = self._buf.split("\n", 1)
                            self.ingest_line(line, source="gamescope")
                        if len(self._buf) > 16384:
                            self._buf = self._buf[-4096:]
                    except BlockingIOError:
                        break
                    except OSError as exc:
                        if exc.errno in (errno.EAGAIN, errno.EWOULDBLOCK):
                            break
                        self._close_fd()
                        break

            # If Gamescope pipe has no fresh per-frame data (or we are already tailing MangoHud CSV),
            # incrementally read new rows from MangoHud CSV on every poll tick.
            now = time.monotonic()
            if self._source == "mangohud" or (now - self._last_frame_ts) > 2.0:
                if self._mangohud_log_dir and self._mangohud_log_dir.is_dir():
                    self._poll_mangohud_csv([self._mangohud_log_dir])
                elif self._csv_path is not None and self._csv_path.is_file():
                    self._poll_mangohud_csv([self._csv_path.parent])
                elif self._auto_mangohud_dirs and (now - self._last_csv_scan_ts) >= 2.0:
                    self._last_csv_scan_ts = now
                    existing = [d for d in self._auto_mangohud_dirs if d.is_dir()]
                    if existing:
                        self._poll_mangohud_csv(existing)

            fresh_ft = (now - self._last_frame_ts) <= 3.0 and len(self._frametimes_ms) >= 3
            if fresh_ft:
                samples = list(self._frametimes_ms)
                avg_ft = sum(samples) / len(samples)
                avg_fps = round(1000.0 / avg_ft, 1) if avg_ft > 0 else 0.0

                # True 1% Low FPS = 1000 / mean of worst 1% frametimes (minimum 1 frame)
                sorted_desc = sorted(samples, reverse=True)
                worst_n = max(1, int(round(len(sorted_desc) * 0.01)))
                worst_avg_ft = sum(sorted_desc[:worst_n]) / worst_n
                low1_fps = round(1000.0 / worst_avg_ft, 1) if worst_avg_ft > 0 else 0.0

                return {
                    "available": True,
                    "source": self._source,
                    "focus": self._focus,
                    "fps": avg_fps,
                    "low1Fps": min(avg_fps, low1_fps),
                    "frametimeMs": round(avg_ft, 2),
                    "sampleCount": len(samples),
                }

            # Fallback: Gamescope 300-frame coarse `fps=` summary (up to 10s freshness for 30 FPS games)
            if self._coarse_fps >= 1.0 and (now - self._coarse_fps_ts) <= 10.0:
                return {
                    "available": True,
                    "source": self._coarse_source,
                    "focus": self._focus,
                    "fps": self._coarse_fps,
                    "low1Fps": 0.0,
                    "frametimeMs": round(1000.0 / self._coarse_fps, 2),
                    "sampleCount": 1,
                }

            return {
                "available": False,
                "source": "none",
                "focus": self._focus,
                "fps": 0.0,
                "low1Fps": 0.0,
                "frametimeMs": 0.0,
                "sampleCount": 0,
            }

    def _poll_mangohud_csv(self, dirs: list[Path]) -> None:
        try:
            csvs: list[Path] = []
            for d in dirs:
                csvs.extend(d.glob("*.csv"))
            if not csvs:
                return
            latest = max(csvs, key=lambda p: p.stat().st_mtime)
            st = latest.stat()
            if time.time() - st.st_mtime > 4.0:
                return
            with latest.open("rb") as fh:
                if self._csv_path != latest or st.st_size < self._csv_offset:
                    self._csv_path = latest
                    self._csv_offset = max(0, st.st_size - 4096)
                fh.seek(self._csv_offset)
                raw = fh.read(32768)
                self._csv_offset = fh.tell()
            if not raw:
                return
            for line in raw.decode("utf-8", errors="ignore").splitlines()[-120:]:
                if line and line[0].isdigit():
                    self.ingest_line(line, source="mangohud")
        except Exception:
            pass

    def reset(self) -> None:
        with self._lock:
            self._frametimes_ms.clear()
            self._last_frame_ts = 0.0
            self._coarse_fps = 0.0
            self._coarse_fps_ts = 0.0
            self._focus = "unknown"
            self._csv_path = None
            self._csv_offset = 0

    def close(self) -> None:
        with self._lock:
            self._close_fd()
