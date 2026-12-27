# Changelog

All notable releases of **Electron** are documented here.

## [v2.1.2] — 2026-12-26
### Fixed & Improved (`Electron.Windows`)
- **Exact On-Disk `<Path>` Canonicalization for Lossless Scaling AutoScale:** Added `LosslessScalingService.CanonicalizePathCase()` so Steam's lowercase registry paths (`c:\program files (x86)\steam\...`) are converted to exact on-disk Windows casing (`C:\Program Files (x86)\Steam\...`) in `Settings.xml`, ensuring Lossless Scaling AutoScale reliably matches every game.
- **1-Click `Capture: WGC | DXGI` Selector + Win11 24H2+ Defaults:** Added `WGC | DXGI` pills on the Windows Games tab LSFG card (syncing across `Default` and per-game profiles) and auto-defaulted newly synced AutoScale profiles on Windows 11 24H2+ (`build >= 26100`) to **`WGC` + `QueueTarget 0`** for DX12 & HDR games.
- Added a Borderless Windowed reminder in the toast when enabling per-game LSFG AutoScale.

## [v2.1.1] — 2026-12-26
### Upgraded — First-Class `LSFG 4.0` Support Across Windows, Linux & Handheld
- **Windows (`Electron.Windows`):** Auto-detects **Lossless Scaling `v3.3+`**, defaults presets & per-game AutoScale profiles to **`LSFG 4.0`** (`<FrameGeneration>LSFG4</FrameGeneration>`) with cleaner HUD detection, lower ghosting, and faster 3×/4×/Adaptive scaling, and adds a 1-click **`Model: 4.0 | 3.1`** switcher (keeping **`LSFG 3.1` + Performance Mode** one click away for lighter `2×` runs).
- **Desktop Linux (`Electron.Linux`) & Handheld (`Electron.Decky`):** Added first-class **`Model: Auto (4.0) | 4.0 | 3.1`** support (`model = "lsfg-4.0"` / `"lsfg-3.1"` / omitted for `lsfg-vk` v2.1+ automatic 4.0 default with 3.1 fallback), `liblsfg-vk.so` 4.0 capability detection, per-game model persistence in `handheld.json`, and automatic Performance Mode gating when `LSFG 4.0` is active.

## [v2.1.0] — 2026-12-26
### Added — Frictionless Lossless Scaling (LSFG) for Windows & Non-Handheld Linux
- **Windows Lossless Scaling (`LSFG 3.1`) Integration (`Electron.Windows`):**
  - Added native `LosslessScalingService` reading/writing `%LocalAppData%\Lossless Scaling\Settings.xml` atomically (with a one-time `.electron.bak` safety backup) and auto-discovering `LosslessScaling.exe` across Steam libraries.
  - Added the **Lossless Scaling Frame Generation (LSFG 3.1)** card on the **Games** tab with 1-tap presets (**`Off` · `Smooth 2×` · `Crisp 2×` · `VRR 3×` · `Adaptive`**), Flow Scale (`50% | 75% | 90% | 100%`), `Performance Mode`, `G-Sync / VRR`, `HDR Support`, `Auto-Launch Tray`, `Start/Reload Tray` + `Open App` window restore, and an automatic **8 GB GPU VRAM tip** (for cards like RTX 3070).
  - Added per-game **`LSFG AutoScale`** pills (`Keep | Off | 2× | 3× | 4× | Adaptive`) inside every game's `⚙` drawer: clones your `Default` profile into a game-specific `<Profile>` with nested `*Shipping*.exe` auto-discovery (`DiscoverPrimaryGameExe`), automatically pairs & updates VRR-safe **Base FPS Caps** via NVAPI DRS / AMD FRTC (`2× → 3× → Off` auto-recalculates/clears without touching custom caps), and silently launches Lossless Scaling minimized to tray on game launch.
- **Desktop Linux `lsfg-vk` Integration (`Electron.Linux`):**
  - Added native `LinuxLsfgService` with lossless v1/v2 `~/.config/lsfg-vk/conf.toml` hot-reload (preserving custom keys like `model = "lsfg-4.0"`), automatic primary `.exe` discovery & `active_in` registration (zero Steam launch options required on v2), live `/proc/<pid>/maps` hook detection (`● LIVE`), `EnsureWrapperReady()` + `Verify & Fix` auto-repair, and `DXVK_HDR` wrapper sync.
  - Added the matching **Lossless Scaling Frame Generation (`lsfg-vk`)** card (`Off · Smooth 2× · Crisp 2× · VRR 3×`, Flow `50–100%`, `Pacing: VSync / VRR Low-Lat`, `Perf`, `FP16`, `HDR`, `Verify & Fix`, `Copy ~/lsfg`) and per-game `LSFG` pills (`Keep | Off | 2× | 3× | 4×`) with automatic launch-time apply & exit revert in `LinuxPerGameProfileService`.

### Fixed (`Electron.Decky`)
- **Fixed `v2.0.0` CI / Linux `+x` Wrapper Auto-Repair Regression:** Fixed `_ensure_lsfg_wrapper()` skipping `os.chmod(wrapper, 0o755)` when an existing Electron-managed `~/lsfg` script had matching content but lost its executable permission bit (which blocked the `v2.0.0` Decky CI build and GitHub Release).

## [v2.0.0] — 2026-12-25
### Added — Handheld Sub-Second AutoTDP, Docked Profiles & Full Multi-Vendor Parity
- **Sub-Second Handheld Frametimes & Menu-Aware AutoTDP (`Electron.Decky`):**
  - Added Gamescope `focus=steam` vs. `focus=<appid>` tracking in `FrametimeMonitor` so AutoTDP automatically pauses while you're in Steam menus/overlays instead of chasing 60 Hz UI frames.
  - Added auto-discovered incremental MangoHud CSV tailing (`~/MangoHud`, `~/.local/share/MangoHud`) for real per-frame frametimes and true `1% Low` readings alongside Gamescope `stats.pipe`.
  - Upgraded the Decky background watcher loop to an adaptive **500ms cadence** whenever AutoTDP is active (dropping back to 1.5s when idle).
- **Smarter Handheld Profiles (`Electron.Decky` & `Electron.Linux`):**
  - **Docked vs. Handheld AC vs. Battery Auto-Switch:** Automatically detects external HDMI/DP displays via `/sys/class/drm/card*-HDMI/DP-*/status` (3s cached, excluding built-in `eDP`/`DSI`/`LVDS`) and switches cleanly across `BAT`, `AC`, and `DOCK` power/fan profiles (toggleable in `Gear → Protection & Hardware`).
  - **LSFG Base-FPS Sync for AutoTDP:** When Lossless Scaling (`2×–4×`) and `LSFG Base-FPS Sync` are enabled, AutoTDP targets the real base render FPS (`target / mult`, e.g., `30 FPS` base for `60 FPS` output at `2×` or `60 FPS` base for `120 FPS` output) instead of over-boosting TDP chasing the multiplied target.
  - **Per-Game FPS Overlay Level & LSFG Multiplier Persistence:** Per-game profiles (schema v3, shared cleanly with `Electron.Linux`) now remember your chosen FPS Overlay preset (`Off | FPS | Bar | Full`) and LSFG multiplier and restore them automatically on game launch/exit.
- **Pro Lossless Scaling (`lsfg-vk` v1 & v2) Engine (`Electron.Decky`):**
  - **Bulletproof `~/lsfg` v2 Wrapper & Auto-Upgrade:** Automatically exports `LSFGVK_PROFILE` + `LSFGVK_CONFIG` (fixing silent v2 activation failures), syncs `DXVK_HDR` when HDR Mode is toggled, auto-discovers the real running `.exe` name for `active_in` (cleaning legacy numeric App IDs), and preserves unknown `conf.toml` keys (e.g. `model = "lsfg-4.0"`).
  - **1-Tap Handheld Presets & Full Live Controls:** Added **`Smooth 2×`** (`75% · Perf · VSync · FP16`), **`Crisp 2×`** (`90% · Quality · VSync · FP16`), and **`VRR 3×`** (`65% · Perf · Pacing None · FP16`) presets, plus collapsible **Frame Pacing (`VSync` / `None` VRR)**, **FP16 Acceleration**, **HDR Mode**, **Override Present Mode**, and **Preserve Swapchain** toggles — all hot-reloading live mid-game and persisted per-game.
  - **Live Hook Verification & 1-Tap Auto-Repair:** Reads `/proc/<pid>/maps` (2 s cached) to show real **`● LIVE`** hook status in the QAM, scans SD card / `/run/media` & `/var/mnt` Steam libraries for `Lossless.dll`, and adds a 1-tap **Auto-Repair** fix for mismatched `conf.toml` schemas, missing DLL paths, or outdated wrappers.
- **Full Windows AMD Radeon & Intel Arc Parity (`Electron.Windows`):**
  - **AMD Radeon (`ADL2` / `OverDrive 8`):** Added driver-level **FRTC FPS Cap** (`ADL2_Adapter_FrameRateTargetControl_Set`) integrated into per-game **Games** tab extras and `FocusModeService` (with automatic revert on game exit), plus live PCIe link width (`Gen 3/4/5 xN`) and thermal/power throttle telemetry.
  - **Intel Arc (`IGCL` / `ControlLib.dll`):** Wired real IGCL device enumeration, live power/thermal/voltage/clock telemetry (`ctlPowerTelemetryGet` with energy-delta watts & throttle flags), real undervolting/power/clock tuning (`ctlOverclockGpuVoltageOffsetSet`, `ctlOverclockPowerLimitSet`, `ctlOverclockGpuFrequencyOffsetSet`), and Battlemage (`B580`/`B570`) + Alchemist (`A770`/`A750`/`A580`/`A380`) tier calibration.
  - **Multi-Vendor Crash Guard v2:** Expanded the Windows Event Log TDR watcher to catch `amdkmdag`/`amdwddmg` (AMD) and `igfx`/`igdkmdn64`/`igdkmdnd64`/`xe` (Intel) driver resets alongside `Display` 4101 and `nvlddmkm`.
- **Mainstream Distribution & Checksums:**
  - Added automated **`SHA256SUMS.txt`** generation to `.github/workflows/release.yml` for every tagged release.
  - Added ready-to-submit **WinGet** (`packaging/winget/`), **Scoop** (`packaging/scoop/electron.json` with `SHA256SUMS.txt` autoupdate), **Arch AUR** (`packaging/aur/PKGBUILD` & `.SRCINFO`), and **Decky Store** submission docs (`packaging/README.md`).

## [v1.9.7] — 2026-12-25
### Fixed (`Electron.Decky`)
- **Accurate Live Gamescope FPS in Global Card:** Separated Gamescope `stats.pipe` coarse 300-frame `fps=` summaries from per-frame `frametime` deques so the Global card tracks live framerate immediately (fixing stale multi-minute averages like `73 FPS` in a `120 FPS` game), extends coarse freshness to `10s`, drains deeper pipe backlogs, and omits placeholder `1%` lows when per-frame data isn't emitted.
- **Consistent Battery Runtime Estimates:** Anchored the TDP slider's battery runtime estimate to real measured non-APU system draw (`batteryDrawW - apuPowerW`) and synced it directly with the Global card at the active TDP (eliminating discrepancies like `1h 02m` vs `1h 35m` at `8W`).
- **Calm Global Card & Steady Preset Highlighting:** Stopped instant optimistic button/toggle clicks from flashing/replacing the Global card's bottom strip, held optimistic patches cleanly until follow-up `getState()` resolves, and tolerated ASUS EC `±1W` rounding on active Power Profile tiles.
- **Reliable `Per-Game Profile` Toggle:** Added `threading.RLock` protection around `HandheldEngine` settings persistence and active-game transitions, snapshotted live TDP on first per-game enable without a redundant 180ms profile reapply, normalized `ToggleField` `onChange` inputs, filtered `"0"` app IDs, and optimistically updated the top scope badge (`Global • BAT` → `<Game> • BAT`).

## [v1.9.6] — 2026-12-24
### Fixed & Improved (`Electron.Decky`)
- **Zero-Delay In-Game FPS Overlay & Optimistic QAM Controls:** Removed the blocking `mangohudctl reload-cfg` subprocess (`timeout=1.0s`) and eliminated the 0-byte `O_TRUNC` `IN_MODIFY` race in `set_fps_overlay()` (now writes atomically in-place via `O_WRONLY | O_NOFOLLOW` with comment padding so `mangoapp` reloads on the very first `inotify` event). Added instant `0ms` optimistic UI updates with epoch-based stale-poll protection across all QAM buttons and toggles.
- **Non-Blocking Event Loop & Auto-Resume on Exit:** Offloaded sleeping/I/O-heavy engine operations (`apply_preset`, `set_active_game`, `set_per_game_enabled`, `set_smt`, `on_resume`, `toggle_pause_game`, `get_state`, and the background watcher tick) via `asyncio.to_thread`, added automatic `SIGCONT` resume for frozen games receiving queued `SIGTERM`/`SIGINT` (preventing Steam "Exit Game" hangs), cached `liblsfg-vk.so` version reads & `Lossless.dll` lookups, added a 5s `/proc` miss-cache for `mangoapp`, and added a 150ms ping timeout + 30s backoff for stale `electron-daemon` sockets.
- **Faster Power Tab Layout & Cleanup:** Moved **FPS Overlay** (`Off | FPS | Bar | Full`) to the very top of the `Power` tab right above **Power Profiles** & the TDP slider (zero scrolling needed mid-game), removed duplicate `Check Update` footers from `Power` and `Tune`, removed dead A/B Efficiency Bench & unused `get_state()` fields, and removed the redundant Audio & Bluetooth switcher (already native in Steam QAM).

## [v1.9.5] — 2026-12-23
### Fixed (Windows & Linux Parity)
- **Instant Game-Exit Detection & Live `● PLAYING` Refresh:**
  - Fixed an early return in Windows `MainWindow.OnTelemetryUpdated` that prevented the **Games** tab from clearing `● PLAYING` and active-game cards after quitting a game while staying on the Games tab.
  - Added fast (~1 µs) Win32 PID liveness checks in `GameOptimizerService`, `FpsMonitorService`, `FocusModeService`, and `App` so exited games clear within ~1s (and immediately when reopening the window), dead PIDs are dropped immediately from ETW FPS reporting, and crash reporters/overlays (`CrashReportClient`, `GameOverlayUI`, `NVIDIA App`, `wallpaper64`, etc.) never falsely keep a session active.
  - Added Linux parity in `LinuxPerGameProfileService` and `MainWindow` with `/proc/[pid]/stat` zombie/dead process filtering, crash-reporter/helper cmdline exclusion, and an `ActiveGameChanged` event for immediate Games-tab refresh.

### Changed (Zero-Bloat UI Cleanup — Windows & Linux)
- **Measured-Only Profile Comparison:** Replaced the speculative Smart Profile Advisor (`Physics Est.`, `Whisper / Balanced / Competitive` switcher, and auto-generated `Sweet Spot` / `Max Push` cards) with a clean **Profile Comparison** card that only appears when 2+ profiles have real measured gameplay data in the active game.
- **Removed Silicon Auto-Calibrator & Hands-Free Auto-A/B:** Removed the `Platinum / Gold / Silver` Silicon Auto-Calibrator strip, V/F curve `Snap to Sweet Spot` marker, and mid-match `Auto-A/B` / `Re-run A/B` switcher (deleting ~2,400 lines across Windows & Linux) to keep Electron lean, honest, and data-only.

## [v1.9.4] — 2026-12-23
### Fixed (`Electron.Decky`)
- **In-Game FPS Overlay `Errno 13 (Permission denied)` on Bazzite/Fedora:** Switched `set_fps_overlay()` from `open(..., "w")` (which sets `O_CREAT` and is blocked for `root` by Linux `fs.protected_regular=1` on user-owned `/tmp/mangohud.*` files) to `os.open(..., O_WRONLY | O_TRUNC | O_NOFOLLOW)` with an automatic UID-dropped `_run_as_user` fallback — preserving `mangoapp`'s `inotify` inode and `0600` permissions cleanly.

## [v1.9.3] — 2026-12-23
### Added (`Electron.Decky`)
- **1-Tap In-Game FPS Overlay (`Off | FPS | Bar | Full`):** Live, 0% extra CPU, anti-cheat-safe Gamescope / `mangoapp` FPS overlay right on the `Power` tab — discovers the active `mangoapp` `MANGOHUD_CONFIGFILE` via `/proc` (with PID caching & symlink guard), writes in-place to preserve the `inotify` inode, permissions, and Steam `control`/`fsr_steam_sharpness`/`nis_steam_sharpness` settings, and stays in sync with Steam's native Performance Overlay slider.
- **4 Handheld-Tuned Overlay Presets:** `Off`, crisp corner `FPS` counter (`fps_only`), Electron 1-line horizontal handheld `Bar` (`FPS · 1% Low · Frametime · GPU% · Temp · APU W · CPU% · Bat% · Bat W`), and `Full` telemetry card + frametime graph.
- Expanded automated tests to **13 Python Decky suites** + **12 TypeScript launch-option E2E tests**.

### Changed (`Electron.Windows`)
- Renamed `ElectronNative.csproj` → `Electron.Windows.csproj` (preserving `Electron.exe` output, `ElectronNative` root namespace, and `%LocalAppData%\ElectronNative\` user config compatibility).

## [v1.9.2] — 2026-12-23
### Upgraded & Bug-Tested — 1-Tap Lossless Scaling (`Electron.Decky`)
- **Non-Destructive Steam Launch-Option Merger (`src/lsfgLaunch.ts`):** Quote-aware tokenizer preserves all existing env vars (`MANGOHUD=1`, `PROTON_*`), outer wrappers (`gamemoderun`), and game flags (`-dx12`) when enabling or disabling `~/lsfg %command%`, eliminates duplicate/legacy wrappers (`~/.lsfg`, absolute paths), and restores the exact original options on disable.
- **Full Non-Steam Shortcut Support:** Automatically detects non-Steam shortcuts (`EAppType.Shortcut`, `strShortcutExe`, or `appId >= 2147483648`) and uses `SetShortcutLaunchOptions` + `strShortcutLaunchOptions` with live `RegisterForAppDetails` subscription and write-readback verification.
- **Works Before Launching a Game:** 1-Tap LSFG targets either the currently running game **or** the game page currently open in your Steam Library (`/library/app/<id>`), with a live `✓ LSFG ON` / `⚡ 1-Tap LSFG` toggle directly on both the `Power` and `Tune` tabs.
- **Backend Preflight Safety Guard (`prepare_lsfg_game`):** Validates `liblsfg-vk.so` and `Lossless.dll` before modifying launch options (while ensuring disable always works even if Lossless Scaling was uninstalled), verifies/auto-creates executable `~/lsfg` (`0755` + `sh -n` syntax check + `exec` guard), auto-bumps `1× → 2×` on enable, and syncs `active_in` on `lsfg-vk` v2.
- Expanded automated tests to **12 Python Decky suites** + **12 TypeScript launch-option E2E tests** (`tests/test_lsfg_launch.mjs`).

## [v1.9.1] — 2026-12-23
### Added (`Electron.Decky`)
- **1-Click In-QAM Self-Updater:** Quiet one-shot GitHub release check on load + manual `Check Update` & `Install vX.Y.Z` in `Gear` (and top HUD pill when an update is available) — downloads `Electron-Decky-Plugin.zip` via clean-env `curl`, validates zip paths & structure, atomically installs with rollback protection, and restarts Decky Loader automatically without Desktop Mode or terminal.
- **1-Tap `~/lsfg %command%` Launch Option Toggle:** Set or clear Lossless Scaling launch options on the active game via `SteamClient.Apps.SetAppLaunchOptions` without opening the on-screen keyboard.
- **Screen-Off Download Mode (`MagicBlack` replacement):** Turns backlight to `0` while keeping downloads awake and auto-restores brightness on toggle or plugin unload.
- **Wi-Fi Power-Save Toggle:** 1-tap `iw dev <iface> set power_save off/on` to eliminate MediaTek MT7922 ping spikes.

### Fixed & Simplified
- **Lossless Scaling `lsfg-vk` v1 & v2 Auto-Detection:** Inspects installed `liblsfg-vk.so` / `lsfg-vk-cli` and writes the exact matching TOML schema (`version = 1` `[[game]]` vs `version = 2` `[[profile]]`), reads `LSFG_PROCESS` from `~/lsfg`, and auto-locates `Lossless.dll`.
- **Flatpak Updater Fix:** Strips Decky PyInstaller's `LD_LIBRARY_PATH` / `LD_PRELOAD` so system `flatpak`/`wpctl`/`bluetoothctl` load clean system libraries, and updates `--system` Flatpaks as root + `--user` Flatpaks as the real user.
- **Removed A/B Efficiency Bench from Decky QAM** for a cleaner, lighter `80 KB` zero-bleed UI.

## [v1.9.0] — 2026-12-23
### Added — One-Stop Handheld Gaming & System Hub (`Electron.Decky`)
All 5 new integrations live in a single zero-dependency stdlib Python module ([handheld_tools.py](Electron.Decky/py_modules/handheld_tools.py)) with **0 extra background threads**, **0% idle CPU**, and a **77 KB** zero-bleed 3-tab QAM bundle:
- **Instant Game Freeze / Pause (`SIGSTOP` / `SIGCONT`):** 1-tap `⏸ Freeze` / `▶ Resume` on running games in `Power` — drops APU draw to ~0W while keeping the game in RAM and auto-resumes cleanly on plugin unload.
- **Lossless Scaling (`lsfg-vk` v2) + AutoTDP Sync:** Auto-detects `lsfg-vk`, reads/writes `~/.config/lsfg-vk/conf.toml` losslessly via stdlib `tomllib`, exposes `Off | 2× | 3× | 4×` multiplier pills, Flow Scale (`25–100%`), Performance Mode, and live `AutoTDP × LSFG` output FPS readout.
- **Orphaned Storage Cleaner (`Gear → System Tools`):** On-demand Steam library scan (`shadercache` + `compatdata`) that safely protects installed games, non-Steam shortcuts (`AppId >= 2,000,000,000`), and Proton runtimes, with 1-tap `Orphans` or `Shaders` cleanup.
- **Quick Audio Output & Bluetooth Switcher (`Gear → System Tools`):** On-demand PipeWire `wpctl` volume/output switcher and `bluetoothctl` paired device Connect/Disconnect with zero-bleed row truncation.
- **On-Demand Flatpak Updater (`Gear → System Tools`):** Check & apply Flatpak updates asynchronously (`asyncio.to_thread`) without leaving Gaming Mode, with busy-state double-tap protection.
- Updated `deploy-decky.sh`, `.github/workflows/release.yml`, and expanded automated tests to **11 Python Decky suites** + **76 Linux C# `--selftest` checks**.

## [v1.8.2] — 2026-12-23
### Simplified & Streamlined (Handheld, Linux & Shared Core)
- **Lean 3-Tab Decky Loader QAM (`Power | Tune | Gear`):** Removed the separate `Lab` tab and redundant Gaming-Mode MangoHud preset switcher (Gamescope's native overlay covers Gaming Mode), folded A/B FPS/Watt Diff into a collapsed-by-default toggle in `Gear`, dropped redundant CPU Governor pills (AMD P-State EPP covers all tiers), and simplified GPU Clock control to `Dynamic Auto | Fixed MHz`.
- **Single-Writer `electron-daemon` Bridge (`Electron.Decky` ↔ `Electron.Linux`):** Decky now delegates hardware tuning writes (including `hh_set_cpu_max_clock`) through `/run/electron/electrond.sock` whenever `electron-daemon` is active, with automatic direct-sysfs fallback on standalone SteamOS installs.
- **Shared Cross-Platform ProfileDiff Math (`Shared/ProfileDiffMath.cs`):** Extracted the duplicated Kneedle empirical V/F knee solver, block/AR(1) Welch's t-test, critical-t table, game alias canonicalizer, and goal defaults into one shared module compiled by both Windows and Linux.
- **Removed Legacy Linux UE `.ini` Optimizer:** Matches Windows `v1.3.0+` cleanliness across `Electron.Linux`.

## [v1.8.1] — 2026-12-23
### Added & Overhauled (Handheld & Decky Loader)
- **Zero-Bleed 4-Tab Decky Loader QAM UI (`Electron.Decky`):** Replaced overflowing multi-column `<ButtonItem>` grids with inline-guarded `<DialogButton>` tiles inside `minmax(0, 1fr)` grids, a pinned 4-KPI telemetry header (`APU | SYS | TEMP | FAN` + charging/bypass/runtime badge + active scope pill), and 4 controller-first tabs (**Power · Tune · Lab · Gear**).
- **SMT Toggle, CPU Max Clock Cap, CPU Governor & GPU Range Mode (`Electron.Decky` + `Electron.Linux`):** Toggle SMT (`/sys/devices/system/cpu/smt/control`), cap CPU max boost frequency (`scaling_max_freq`) to preserve shared APU TDP headroom for the iGPU, switch CPU scaling governors, and pick `Auto | Fixed | Range` GPU clocks with live VRAM readout.
- **Suspend / Resume Re-Apply Guard:** Hooks both `SteamClient.System.RegisterForOnResumeFromSuspend` and a backend sleep/wake clock-jump detector to automatically restore TDP, 8-point EC fan curves, clocks, charge limit & RGB after wake.
- **Live 8-Point EC Fan Curve SVG Visualizer & Per-Game AutoTDP:** Inline SVG fan curve with a live pulsing temperature dot in QAM, per-game AutoTDP targets (`30–120 FPS` pills) with `Copy BAT ↔ AC` and Saved Game Profiles management.
- **Telemetry-Reactive Joystick Ring RGB (Opt-In `System` Default):** Native 4-zone packed 24-bit `/sys/class/leds/ally:rgb:joystick_rings` support (`System | Off | Static | Thermal | Profile | Battery` + brightness + sleep animation), leaving RGB untouched unless explicitly selected.
- **4-Level Battery Care (`60% | 80% | 90% | 100%`) & MangoHud `Off | Mini | Card | Full` Pills.**

### Fixed
- Fixed repeated yellow `External TDP Overwrite` warnings on ASUS Ally X caused by normal `±1W` EC/Armoury firmware rounding (`±2W` tolerance + 180ms `platform_profile` settle + silent background TDP Guard + session-persistent Dismiss).
- Eliminated Steam notification toast spam on normal setting changes (silent inline HUD confirmation; error-only rate-limited toasts + strict no-op guards on all toggles/sliders).
- Fixed AutoTDP ramping up wattage during idle/Steam UI frames (`gpu_busy < 25%`) or when already well above target FPS, and ensured manual presets/TDP edits automatically disable AutoTDP.
- Expanded automated tests to **10 Python Decky suites** (including 600-op concurrent chaos fuzzing) + **79 Linux C# `--selftest` checks**.

## [v1.8.0] — 2026-12-21
### Added (Windows & Linux Parity)
- **Crash Guard v2 — Non-TDR Silent Crash Detection, Per-Game V/F Ceilings & `✓ PROVEN` Badges:**
  - Detects non-zero crash exits and quick crash-relaunches (<3 min after short exits on unproven undervolts) that happen before a Windows TDR triggers, surfacing a non-intrusive 1-click **`Step Back (-15 MHz / +10 mV)`** banner in **Games & Profiles** (never auto-penalizes intentional Alt+F4).
  - Learns independent **per-game safe V/F ceilings** (e.g., tighter ceiling for sensitive DX12 Frostbite titles without lowering Overwatch/DX11 ceilings), automatically enforced by Smart Profile Advisor & Auto-A/B.
  - Credits crash-free match minutes and awards green **`✓ PROVEN`** pills once a profile survives ≥30 minutes cleanly in a game.
  - Clarifies deferred mid-game VRAM offsets (`VRAM +X MHz applies on next launch`) when switching custom profiles in-game.
- **Fan Control Pro — Hysteresis (`0–6°C`) & Ramp-Up Delay (`0–8s`):** Shared `FanSmoothingState` for both GPU and PC/Case fan curves stops fan rev-hunting during brief CPU/GPU temperature spikes while bypassing ramp delay immediately at ≥82°C for hardware safety.
- **Profile & Settings Backup / Restore (GPU-Model Safe):** 1-click **`Export Backup`** / **`Import Backup`** (`.json`) in Settings (Windows) and Custom Undervolt (Linux) with an automatic GPU-model mismatch guard that safely preserves fan curves, overlay settings & preset assignments while skipping raw hardware V/F offsets if restored on a different GPU.
- **`Re-run A/B` UI Button:** Force a fresh interleaved 2×30s A/B test directly from the Profile Diff header while playing.

### Verification
- Expanded automated test coverage to **84 Windows assertions** (`Tests/Electron.Windows.Tests`) and **73 Linux assertions** (`--selftest`).

## [v1.7.5] — 2026-12-20
### Improved (Windows & Linux Parity)
- **Plain-English Smart Profile Advisor Labels:** Replaced technical `PARETO` / `PARETO OPTIMAL` / `V/F Knee` badges and proposal wording with clear **`EFFICIENT`**, **`OPTIMAL`**, **`Optimal Tune`**, and **`Sweet Spot`** labels with hover tooltips explaining the exact speed-per-watt meaning.

## [v1.7.4] — 2026-12-20
### Added & Improved (Windows & Linux Parity)
- **0–100% Mini-HUD Background Opacity (`NativeCornerHud` + `LinuxMiniHudWindow` / MangoHud):** Lowered the HUD background opacity floor from `45%` (Windows) / `25%` (Linux) all the way down to **`0%` (transparent floating text)** — Windows uses per-pixel alpha (`UpdateLayeredWindow`) with an adaptive 1px dark drop-shadow below 55% for bright-scene legibility while preserving the pure non-layered **`100% · Hardware MPO`** fast path.
- **SOTA Interleaved Auto-A/B & Statistical Hardening (`AutoAbTesterService` + `ProfileDiffService`, Windows & Linux):**
  - **Interleaved 2-Pass Schedule (`A → B → C → A → B → C`, 2×30s):** Cancels live match/map drift, waits out the 2s settle guard after every switch, and pauses on desktop-idle clocks (`<800 MHz`).
  - **Auto Silicon-Calibrated Candidate:** Automatically synthesizes & benchmarks a game-scoped Crash-Guard-bounded calibrated profile whenever Silicon Calibration is complete.
  - **10-Second Block-Level Welch's t-Test:** Replaces raw 1 Hz IID variance with non-overlapping 10s block means + Welch–Satterthwaite degrees of freedom (and `AR(1)` effective-sample fallback) so gameplay autocorrelation no longer inflates `|t|`.
  - **Splash-Screen, Idle-Clock & Stale-FPS Rejection + Canonical Game Merging:** Rejects `<800 MHz` idle clocks, uncapped loading/splash FPS spikes, and frozen PresentMon frames; normalizes/merges aliases (`bf6`/`bf6.exe` → `Battlefield 6`, `cs2` → `Counter-Strike 2`, etc.); auto-sanitizes legacy polluted entries on load; and scopes `loadMatched` & A/B verdicts strictly to clean active candidates.
- **4-Point Resizable BAR Checklist & GPU PCI/VBIOS Lookup (Windows):** Enriched System Health ReBAR guidance with board-partner/PCI ID/VBIOS detection and pre-ReBAR GPU guard.

### Verification
- Expanded automated test coverage to **74 Windows assertions** (`Tests/Electron.Windows.Tests`) and **68 Linux assertions** (`--selftest`).

## [v1.7.3] — 2026-12-20
### Improved
- **Motherboard-Aware Step-by-Step System Health Fix Guides (Windows):** Replaced technical API notes on manual System Health checks with clear numbered steps tailored to your detected motherboard (**ASUS**, **MSI**, **Gigabyte**, **ASRock**) for **Resizable BAR** (including RTX 30-series VBIOS note) and **XMP / EXPO**, plus actionable guides for **14-Day Stability**, **SSD/NVMe**, **Thermal Paste**, **RAM Channels**, and **PCIe Link Width**.
- **Cleaner Storage Health Pillar (Windows & Linux):** Normal shader cache sizes no longer turn the **Storage** SSD health pillar amber when drives are healthy (`Clean Cache` button remains available; advisory threshold raised to 6 GB).

### Fixed
- **Crash Guard Ceiling Enforcement in Smart Profile Advisor (Windows):** Strictly clamps all proposed custom profiles to the learned Crash Guard V/F ceiling even if that ceiling is below the built-in Balanced preset.
- **Automated CI & Test Suite:** Added permanent **61-assertion** Windows automated test suite (`Tests/Electron.Windows.Tests`), expanded Linux `--selftest` to **72 assertions** (including 200-iteration fuzz & corruption recovery), and hardened GitHub Actions CI with job/test timeouts and branch concurrency guards.

## [v1.7.2] — 2026-12-20
### Added (Windows & Linux)
- **Data-Backed 4-Pillar System Health Snapshot & 1-Click `Copy Report`:** Compact **Hardware · Storage · Stability (14d) · Gaming OS** summary cards at the top of System Health with plain-text clipboard export.
- **5 Real Hardware & Stability Diagnostics:**
  - **14-Day Stability & Crash Monitor:** Native `wevtapi.dll` Event Log query on Windows (BugCheck `1001`, Display `4101` TDR, `WHEA-Logger 18–20`, `Kernel-Power 41`) and `journalctl -k` MCE / GPU reset monitor on Linux (honestly reports `Log N/A` if access is denied).
  - **SSD / NVMe SMART Health, Temp & Free-Space Headroom:** Queries `MSFT_PhysicalDisk` & `MSFT_StorageReliabilityCounter` (wear %, temp, uncorrected read/write errors) + Linux `nvme` hwmon thermals and `<15%` dynamic SLC cache free-space cliff (`SMART N/A` if WMI unavailable).
  - **Load-Aware Thermal Paste & Cooling Health (`ΔT = P × R_th`):** Evaluates GPU `Hotspot − Core Δ` separately under active load (`≥50%` GPU / `≥80W`) vs desktop idle (`62°C` floor above VBIOS 0-RPM fan-stop thresholds).
  - **Hardware-Exact Resizable BAR Check:** Direct NVML `nvmlDeviceGetBAR1MemoryInfo` aperture check (`256 MB` legacy window vs full addressable VRAM).
  - **SMBIOS DIMM Topology & Live RAM Pressure:** Reports exact SMBIOS Type 17 DIMM configuration (`1 DIMM Single-Channel`, `Symmetric`, or `Mixed/Asymmetric`) alongside live physical memory utilization.

## [v1.7.1] — 2026-12-20
### Improved
- **Expandable V/F Curve & Plain-English Labels (Windows & Linux):** Added an inline **`Expand` / `Compact`** toggle to the Interactive V/F Curve (`164 px` ↔ `290 px`) for finer dragging precision, renamed jargon `Knee` labels to **`Sweet Spot`** (`◆ Sweet Spot`, **`Snap to Sweet Spot`**) with a plain-English hover tooltip, and simplified the Overlay subtitle to *"Zero DLL injection — safe for all anti-cheat games."*

## [v1.7.0] — 2026-12-19
### Added (Windows & Linux)
- **Hands-Free Live Auto-A/B Match Tester (`AutoAbTesterService` / `LinuxAutoAbTesterService`):** 1-click **`Auto-A/B`** button appears on the live Games banner whenever a game is running — safely cycles through 2–3 profiles (60s of active combat each, pausing cleanly in menus and automatically skipping profiles with ≥60s already logged), runs Welch's t-test + Kneedle V/F knee, and **automatically assigns the verified winner** to that game.
- **Modular Mini-HUD Builder (`NativeCornerHud` + `LinuxMiniHudWindow`):** Full customization in the Overlay tab while staying 100% zero-injection (`0%` GPU / Win32 Hardware MPO): choose **Layout (`Bar` · `Stack` · `Card`)**, **Size (`S` · `M` · `L`)**, and toggle individual metrics live (`FPS`, `1% / 0.1%`, `Graph`, `GPU`, `Power`, `CPU`, `VRAM`, `Profile`, plus `Battery` & `Fans` on Linux).

### Improved
- **Interactive V/F Curve Overhaul (Windows & Linux):** Always renders the dashed **Stock V/F Curve** alongside your live **Flat-Top Tuned Undervolt Curve** (even at desktop idle), zooms the Y-axis to the real gaming range (`1400–2240 MHz`) with subtle gridlines, clamps drag bounds to realistic undervolt targets (`+0` to Crash Guard ceiling, `≥1500 MHz`), live-bends the curve when moving sliders, and adds a 1-click **`Snap to Knee`** button.

## [v1.6.2] — 2026-12-19
### Improved
- **In-Game-Only Smart Profile Advisor (Windows & Linux):** Hides the Smart Profile Advisor card when no game is running so **`Your Games`** sits cleanly at the top in Standby, and auto-shows it strictly for the active game while playing.
- **Cleaner Top Bar (Windows):** Removed the redundant top-bar **`HUD Off / HUD On`** button (`Preview HUD` remains in the Overlay tab and `F9` toggles anytime).

## [v1.6.1] — 2026-12-19
### Improved
- **Pin Currently Playing Game to Top of `Your Games` (Windows & Linux):** Whenever a game is running (Steam, Epic, Xbox, Riot, Battle.net, or custom EXE), it automatically floats to the very top of `Your Games` with a green **`● PLAYING`** pill and highlighted border, refreshing automatically on launch/exit.

## [v1.6.0] — 2026-12-19
### Added (Windows & Linux)
- **1-Click Silicon Auto-Calibrator (`SiliconCalibratorService` / `LinuxSiliconCalibratorService`):** Zero-bloat, crash-safe live-gameplay calibration (arms on desktop, steps `+15 MHz` NVIDIA / `-10 mV` AMD every 15s during active ≥65% GPU load, aborts before thermal/clock-stretch walls, backs off 1 safety step, grades silicon **Platinum / Gold / Silver / Standard**, and syncs your safe V/F ceiling straight into Crash Guard & Smart Profile Advisor) — plus instant **From Data** calibration if empirical V/F knee telemetry is already logged.
- **Interactive V/F Curve Editor + Measured Kneedle Knee Marker:** Click or drag directly on the live V/F curve in **Tuning & Fan → Custom Undervolt** to set your flat boost clock cap & V/F offset live (synced to sliders & exact numeric boxes), with your measured **Pareto V/F Knee (`◆ Knee`)** and live green operating point plotted in real time.
- **Post-Match Telemetry Cards & Sparklines:** Every completed match logs a compact **24-bucket FPS timeline sparkline** (~96 bytes) with amber stutter ticks, `1%`/`0.1%` lows, avg watts/clocks, and an automatic **`vs last` match delta pill** (`+14 FPS · -24W`) on the Games tab.
- **Per-Game Complete Profiles (Fans + Driver FPS Cap):** Each game row now includes a compact **`⚙`** drawer to assign a per-game **GPU Fan Preset** (`Auto · Silent · Balanced · Cool`) and **Driver FPS Cap** (`60 · 120 · 144 · 240 · VRR`) alongside its GPU undervolt profile — all auto-applied on launch and cleanly reverted on exit.

## [v1.5.9] — 2026-12-19
### Improved
- **Compact Glanceable Smart Profile Advisor UI (Windows & Linux):** Cut ~75% of text clutter — replaced multi-paragraph prose and duplicated button labels with a crisp 1-line summary, compact header (`Use <Preset>` + `Whisper · Balanced · Competitive` pills), 1-line diagnostic alerts, and **2 side-by-side Proposal Tiles** (`Name + Create`, specs, and CMOS physics forecast, with full Kneedle / Welch / Crash Guard explanations on hover tooltip).

## [v1.5.8] — 2026-12-19
### Added
- **Advisor Goal Mode Presets (`Whisper` · `Balanced` · `Competitive`) (Windows & Linux):** 1-click goal pills right inside the Smart Profile Advisor header that recalculate recommendations and custom proposals in `<1 ms`, auto-defaulting to **Competitive** for esports/FPS titles (Overwatch, Battlefield, CS2, VALORANT, Call of Duty, Apex, Fortnite, R6, THE FINALS, Marvel Rivals, Rocket League, PUBG) and **Balanced** for single-player/AAA titles.
- **Calibrated CMOS Dynamic Power & Thermal Physics Forecast (`P ∝ V²·f`):** Every proposed custom profile (**Whisper UV**, **Sweet Spot**, **Comp Push / Max Push**) now displays an inline `Est. ~XXX mV · ~XXXW · ~XX°C` prediction anchored directly to your GPU's live observed `(mV, MHz, V/F offset, W, °C)` telemetry (with Watt-only fallback on Linux sysfs GPUs without `mV`).
- **Frame-Pacing Consistency Index (`0.1% Low / Avg FPS`):** Weighted into **Competitive** and **Balanced** A/B scoring so smoother firefights (`0.1%` lows) beat spiky averages at equal wattage/FPS.

## [v1.5.7] — 2026-12-19
### Added
- **Instant Single-Profile Advisor (Windows & Linux):** Generates actionable hardware recommendations and game-scoped **Sweet Spot / Max Push / Ultra Cool** proposals after 45s on just 1 profile (zero manual switching required), upgrading seamlessly to full A/B Kneedle + Welch's t-test once a 2nd profile is tested.
- **Live Stutter Root-Cause Classifier (O(1), 0% Extra Overhead):** Correlates ETW frametime spikes with `GpuBusyMs`, VRAM pressure (`≥ 90%`), and NVML throttle/clock dips to attribute stutters to **CPU/Shader-Compile**, **VRAM Spillover**, **Power/Thermal Clock-Drop**, or **GPU Burst** with targeted fix advice.
- **Render-Queue Input-Latency Guard (Windows & Linux):** Detects sustained 96–100% GPU render-queue saturation without Low Latency Mode / FPS cap, calculates a monitor-VRR-aware smooth FPS ceiling, and offers a 1-click **`Enable Low Latency Mode`** button on NVIDIA GPUs.

### Improved
- **Prominent Games Tab Layout:** Moved the **Smart Profile Advisor & A/B Diff** card above `Your Games` so recommendations are immediately visible without scrolling past your game library.

## [v1.5.6] — 2026-12-19
### Added
- **Game-Scoped Custom Profiles (Windows & Linux):** Added `ScopedGame` + **`Apply To: All Games ▾`** picker in Custom Profile Builder. Custom profiles created from the Smart Profile Advisor (e.g. `BF6 Sweet Spot` / `BF6 Max Push`) are automatically scoped and assigned to that single game only — appearing exclusively on that game's row (and on Overview while that game is active) with zero pill clutter on other titles.

### Fixed
- **In-Game `Alt+E` Live Diff Game Scoping (Windows & Linux):** Scoped the `Alt+E` live A/B diff strictly to the currently running game so switching into a newly played game (with only 1 profile recorded so far) never falls back to showing a previous game's diff.

## [v1.5.5] — 2026-12-19
### Added (Full Linux Parity)
- **Linux 1-Click In-App Self-Updater & Confirmation Dialog (`Electron.Linux`):** Clicking **`Update vX.Y.Z`** opens a dark Avalonia confirmation modal (`Not Now` / `Update to vX.Y.Z`), downloads `Electron-Linux-x64.tar.gz` with live progress, validates the ELF header, atomically swaps the binary (elevating via `pkexec` only when needed), and relaunches automatically.
- **Linux SOTA Smart Profile Advisor (`LinuxProfileDiffService`):** Full parity with Windows — active-load gating (`≥ 35%` GPU), dedicated `≥ 70%` buckets, 24-bin empirical V/F (and Watt-binned Power-vs-Clock fallback when sysfs mV is absent) Satopaa Kneedle Pareto-knee solver, Welford + Welch's t-test, 2D Pareto frontier convergence, and vendor-aware NVIDIA (`+MHz`) / AMD (`-mV`) **Sweet Spot**, **Max Push**, and **Ultra Cool** 1-click proposals.
- **Linux Exact Numeric Slider Inputs & Instant Pill Sync:** Replaced static Custom Profile slider labels with two-way synced inline numeric `TextBox` inputs (`Enter` / `Esc` / `↑` / `↓` / `Shift + ↑/↓`), disabled forced tick snapping, synced sliders across all profile switchers, and refreshed Games tab amber pills immediately on save/create/delete.
- **Expanded Linux `--selftest`:** Added automated SOTA Profile Advisor assertions (now **63 checks**).

## [v1.5.4] — 2026-12-19
### Improved
- **Update Confirmation Dialog:** Clicking **Check for Updates** or the top-bar **`Update vX.Y.Z`** button now opens a dark confirmation dialog (`Not Now` / `Update to vX.Y.Z`) showing your current vs. latest version before downloading or restarting.
- **Instant Games Tab Custom Profile Sync:** Creating, editing, or deleting a custom profile (including 1-click proposals from the Smart Profile Advisor) immediately refreshes the amber profile pills across all game rows without switching tabs.

## [v1.5.3] — 2026-12-19
### Added
- **SOTA Hardware-Grounded Smart Profile Advisor (`ProfileDiffService`):**
  - **Active-Gameplay Load Gate & High-Load Buckets:** Filters out menus/lobbies/alt-tabs (`GpuLoad < 35%`, `FPS < 20`) and tracks dedicated `≥ 70% GPU` accumulators + per-game persistent history (up to 12 games, atomic `.tmp` + rename writes, seamless migration from legacy single-game files).
  - **24-Bin Empirical V/F Curve + Satopaa Kneedle Pareto-Knee Solver:** Maps each GPU's real measured `(Voltage → BaseClock, Watts)` curve in O(1) on existing telemetry ticks to locate the exact marginal `W / +15 MHz` voltage wall.
  - **Welford Online Variance + Welch's t-Test:** Distinguishes statistically verified FPS gains (`|t| ≥ 1.96`, 95% confidence) from normal match variance so noisy scenes never skew profile rankings.
  - **NVML Throttle-Reason Profiling, GDDR6 ECC Regression Guard & 2D Pareto Convergence:** Tracks `% Power Limit` and `% Thermal` throttling with zero extra IOCTLs, detects `+VRAM` ECC FPS regressions, and marks **Pareto-Optimal** convergence once a custom profile wins on the empirical frontier.
  - **Multi-Tier Preset-Beating Custom Proposals:** Synthesizes up to 2 tailored 1-click custom profiles (**Sweet Spot** & **Max Push** for GPU-bound games; **Ultra Cool** for CPU-bound games) bounded by Crash Guard's learned silicon ceilings and thermal headroom, plus 1-click **Assign Winner to Game** (auto-resolving game EXEs for Focus Mode).

### Improved
- **Zero-Overhead Diff UI Rendering:** `ProfileDiff.DiffUpdated` now skips WPF redraws while minimized, hidden in tray, or off the Games tab (and throttles live redraws to 1x/3s when open).

## [v1.5.2] — 2026-12-19
### Added
- **Exact Numeric Inputs for Custom Undervolt Sliders:** Replaced static value readouts on **Core V/F Offset**, **Max Boost Clock Cap**, **Power Limit**, and **VRAM Offset** with two-way synced inline numeric input boxes (click to select all, type any exact integer, `Enter` to commit, `↑`/`↓` to nudge by `1`, `Shift + ↑`/`↓` for coarse steps, `Esc` to revert) and disabled forced tick snapping.

### Fixed
- **Custom Profile Slider Sync Across All Profile Switchers:** Synced the Tuning & Fan sliders + numeric inputs whenever the active profile changes from **Alt+E Overlay**, **System Tray**, **Focus Mode**, or startup telemetry (not just Overview card clicks), and enabled text wrapping on the *Create Custom Profile* subtitle to prevent right-edge clipping.

## [v1.5.1] — 2026-12-19
### Added
- **1-Click In-App Self-Updater (Windows):** Clicking **`Update vX.Y.Z`** or **`Check for Updates`** now downloads the matching Windows release package (`Portable-win-x64.zip` or `Standalone-win-x64.exe`), validates it in `%TEMP%`, swaps the binaries in-place after exit, and automatically relaunches Electron instead of redirecting to GitHub Releases.

### Improved
- **GPU-Vendor Upscaler Filtering:** Games tab upscaler upgrade rows now filter by detected GPU vendor — NVIDIA RTX shows DLSS only (hiding AMD FSR / Intel XeSS clutter), non-RTX GTX hides unsupported DLSS, AMD prefers FSR, and Intel prefers XeSS, while always keeping any existing `.electron-backup` visible to restore.

## [v1.5.0] — 2026-12-19
### Added
- **Linux Handheld APU Engine (`Electron.Linux`):** Native ROG Ally / Ally X / ROG Xbox Ally X (`asus-armoury` SPL/SPPT/FPPT TDP + `asus_custom_fan_curve` 0%-CPU 8-point EC dual fan curves + `BAT0` battery health & runtime + 80% Battery Care + `amd-pstate-epp` + `amdgpu` dynamic `pp_od_clk_voltage` clock pin), with fallbacks for Steam Deck, Legion Go, and `ryzenadj`.
- **Steam Gaming Mode Decky Loader Plugin (`Electron.Decky`):** Controller-first Quick Access Menu (`...`) plugin synced via `~/.config/electron/handheld.json` with Desktop Mode — featuring 1-click presets, debounced TDP sliders, 8-point EC fan curves, per-game separate Battery & AC profiles, and MangoHud handheld presets.
- **AutoTDP Target-FPS Governor & Real `FPS / Watt` A/B Efficiency Diff:** Zero-injection Gamescope `stats.pipe` frametime reader (plus GPU-load fallback) driving an asymmetric anti-stutter AutoTDP governor (`30–120 FPS`) and side-by-side `FPS / 1% Low / FPS-per-Watt / Battery Runtime` A/B comparisons.
- **Zero-Conflict Power Daemon Monitor & TDP Guard:** Detects competing Linux TDP daemons (`powerstation.service`, `hhd`, `tuned`, `SimpleDeckyTDP`, `PowerTools`), warns on external overwrites, and optionally enforces Electron's wattage with rate-limited TDP Guard.
- **Headless `electron-daemon` Background Tuning Service (Linux):** Replaces root GUI relaunch with a `0660` group-protected Unix socket daemon (`/run/electron/electrond.sock`) + 1-click **`Enable Tuning`** setup (`/usr/local/bin/electron-daemon` with SELinux `bin_t` + `udev` rules) — zero Wayland root-GUI crashes, zero password prompts after 1-time setup, works with Secure Boot ON.
- **In-House Linux Floating Mini-HUD & Handheld MangoHud Toggles:** Borderless, draggable, always-on-top Desktop Mini-HUD (`1-Line Bar` or `Expanded Card`, 0% extra sensor reads) plus `Battery %, Watts & Runtime` and `Fan RPM` MangoHud toggles.

### Fixed & Improved
- Fixed Linux Games tab duplicate entries on symlinked Steam libraries (`/home` → `/var/home`, `~/.steam/steam`) using native `realpath` canonicalization and `AppId` deduplication.
- Fixed Avalonia 11 `ScrollViewer` bottom clipping on scaled/handheld screens, cleaned verbose `lspci` AMD GPU names (`AMD Radeon 880M / 890M`), fixed Linux app menu & taskbar icon (`WM_CLASS` + absolute icon path), fixed `amd-pstate-epp` false warning in Health Audit, and switched `MangoHud.conf` & `settings.json` to atomic writes.
- Expanded automated tests to **61 Linux C# `--selftest` checks** + **8 Python Decky unit/fuzz/FIFO suites**.

## [v1.4.0] — 2026-12-15
### Added
- **Live Per-Frame Frametime Stability Graph (`Alt+E` Overlay):** Plots real per-frame 100 ns frametimes straight from the lock-free ETW ring buffer with a live 16.67 ms reference line and peak frame spike readout at 0% extra CPU when closed.
- **Linux Hardware Inspector Tab (`Electron.Linux`):** Native `<1 ms` `/proc` & DMI hardware inspector (CPU cores/threads/cache, Motherboard & BIOS, OS Distro & Kernel, System RAM, Fan Controllers, and live GPU sensors) with 1-click **Copy Specs**.
- **Linux Per-Game GPU Profiles (`Electron.Linux`):** 1-click `Stock · Quiet · Balanced · Max Power` (+ Custom Profiles) directly on every Steam/Proton/Heroic game row — defaults to `Stock` and auto-applies on launch (both native Linux & Proton/Wine games) via `/proc` matching, reverting cleanly on exit. Expanded `--selftest` to **28 automated checks**.
- **Top-of-the-Line Windows 11 System Health Audit:** Added **Win11 Optimizations for Windowed Games (`SwapEffectUpgradeEnable=1`)**, **RAM XMP/EXPO Speed Check** (SMBIOS), **GPU PCIe `x16` Link Check** (NVML), **HVCI/VBS** informational check, modern Win11/Ryzen X3D Power Plan logic, inline **How to fix** guidance, and 1-click **Display Settings** shortcut.
- **Top-Bar `⚙` Settings View:** Moved Startup, 30s Boot Watchdog (now auto-saving active GPU profile without a separate Save button), Self-Healing Crash Guard, and **Check for Updates** into a dedicated Settings cog, keeping **Tuning & Fan → Custom Undervolt** clean.

### Improved & Simplified
- Renamed `Overlay & FPS` → **`Overlay`**, removed redundant `Live FPS Engine` card, `Re-Check`, `Auto-Switch`, and `Rescan` buttons (all automated), matched `Preview HUD` / `Preview Panel` styles, switched NVIDIA DRS toggle to pure **Low Latency Mode** (keeping desktop idle power Normal), and filtered out Xbox `Shaders` cache / `Riot Client.old` / desktop Steam utilities from **Games**.

## [v1.3.0] — 2026-12-14
### Added
- **100% In-House Native Windows Kernel ETW FPS Engine (Replaces PresentMon):** Single-process in-memory Win32 ETW consumer (`DXGI`, `DxgKrnl`, `D3D9`) with **kernel-side Event-ID filtering (`EVENT_FILTER_TYPE_EVENT_ID`)**, **lock-free SPSC 1,024-frame ring buffers**, **`1%` & `0.1% Low`**, **Hardware Flip / DLSS & FSR Frame Gen** detection (`HW Flip` vs `DWM Composed`), and hardware-backed `GPUBusy` bottleneck detection — zero external downloads, zero DLL injection (`0.023–0.062%` CPU).
- **Pure Native Win32 Hardware-MPO Corner HUD:** Replaced the WPF overlay window with a native Win32 HWND + ClearType GDI+ renderer (`<0.2 ms` paint, full smooth Win11 `DWMWCP_ROUND` rounded corners, zero WPF/XAML overhead while gaming).
- **Built-In Hardware & Sensors Tab:** Live GPU deep telemetry (PerfCap Reason, NVENC/NVDEC, Mem Controller, PCIe TX/RX, VBIOS, CUDA) + `<1 ms` native SMBIOS system specs with 1-click Copy Specs.
- **Built-In One-Shot Update Check (Windows & Linux):** Quietly checks GitHub Releases once on startup (zero polling) and displays a clickable `Update vX.Y.Z` pill only when a newer version is available, plus version indicator in the sidebar footer.
- **Linux MangoHud Parity:** Added `0.1% Low` (`fps_metrics=avg,0.01,0.001`) + `present_mode` to Linux MangoHud presets and expanded `--selftest` to **24 automated checks**.

### Improved & Simplified
- **Unified `Games` Tab:** Merged `Games` and `Game Profiles` into one clean tab (6 sidebar tabs total), defaulted every game cleanly to **`Stock`**, removed the `On Game Launch` card, UE `.ini` optimizer, and `Read-Only` upscaler DLL walls so every game is a crisp 1-line row.
- **6× Lower Open-Window CPU & Tray Trim:** Eliminated per-second WPF visual tree rebuilds, froze hot brushes, and added compacting working-set trim on tray hide/minimize (`4–7×` lower CPU than MSI Afterburner + RTSS).
- **Fixed Global Hotkey Recorder:** Unregisters active hotkeys while recording and supports standalone `F1–F24`, `Insert`, `Home`, `End`, `PgUp/PgDn`, `Pause`, `~`, and Numpad keys.

## [v1.2.0] — 2026-12-14
### Added
- **Native Linux Edition (`Electron.Linux`):** Full C# / .NET 9 Avalonia desktop app with native NVIDIA `libnvidia-ml.so.1`, AMD/Intel `/sys/class/drm` + `hwmon` (with discrete multi-GPU scoring), `/sys/class/hwmon` motherboard & AIO fan curves, MangoHud preset manager, Steam/Flatpak/Heroic + Proton UE `.ini` scanner, Linux gaming health audit, 1-line `install.sh`, and 23-check `--selftest` CI verification.
- **Named Custom GPU Profiles:** Create, name, and pin custom V/F + clock cap + wattage profiles directly to the Overview **Undervolting** card.
- **Motherboard & AIO PC Fan Control:** Side-by-side GPU Fan and PC/Case Fans curve editors with `Auto · Silent · Balanced · Cool` pills, per-fan Rename / Shared Curve / Own Curve / Fixed % (with `PUMP?` protection), 4-second `Identify` spin-up, and **Overview → Live Fans**.

### Improved & Simplified
- Replaced speculative FPS guesses on Undervolting cards with real live electrical telemetry (`Watts · mV` + exact hardware specs).
- Removed redundant UI controls across every tab (unlabeled fan ON/OFF toggles, manual Rescan, synthetic D3D11 stability button, `Write .ini` on Overview, and redundant Profile Benchmark Comparison card) so **Overview** fits cleanly on one screen with zero scroll.
- Fixed multi-monitor activation & centering after UAC elevation and tray wake, Preview Panel toggle race, and right-aligned `DockPanel` page headers.
- Shortened window title and system tray tooltip to **`Electron`**.

## [v1.0.0] — 2026-12-13
- Initial open-source Windows (.NET 9 WPF) release with Hardware-MPO Corner HUD (`F9`), Full In-Game Panel (`Alt+E`), Intel PresentMon 2.6.1 ETW integration, NVML/NVAPI undervolting, Self-Healing Crash Guard, NVAPI DRS overrides, Authenticode-Verified Upscaler Vault, and `install.ps1`.
