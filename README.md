<div align="center">
  <img src="Assets/electron.png" alt="Electron Logo" width="84" height="84" />
  <h1>Electron</h1>
  <p><strong>Ultra-lightweight GPU control, fan curves, and zero-injection FPS overlay for Windows &amp; Linux.</strong></p>

  <p>
    <a href="https://github.com/zach850/Electron/releases/latest">
      <img src="https://img.shields.io/github/v/release/zach850/Electron?style=flat-square&color=22D3EE&label=release" alt="Latest Release" />
    </a>
    <a href="https://github.com/zach850/Electron/releases">
      <img src="https://img.shields.io/github/downloads/zach850/Electron/total?style=flat-square&color=38BDF8&label=downloads" alt="Total Downloads" />
    </a>
    <a href="https://github.com/zach850/Electron/actions/workflows/release.yml">
      <img src="https://img.shields.io/github/actions/workflow/status/zach850/Electron/release.yml?style=flat-square&label=build" alt="Build Status" />
    </a>
    <img src="https://img.shields.io/badge/platform-Windows%20%7C%20Linux-0E7490?style=flat-square" alt="Windows and Linux" />
    <a href="LICENSE">
      <img src="https://img.shields.io/github/license/zach850/Electron?style=flat-square&color=A78BFA" alt="MIT License" />
    </a>
  </p>

  <p>
    <a href="#install">Install</a> ·
    <a href="#benchmarks">Benchmarks</a> ·
    <a href="#features">Features</a> ·
    <a href="#build-from-source">Build</a> ·
    <a href="#faq">FAQ</a>
  </p>
</div>

---

**Electron** replaces **MSI Afterburner + RTSS + FanControl + PresentMon + GPU-Z/CPU-Z** with a single `5.6 MB` native C# / .NET 9 app — **zero DLL injection**, **zero accounts**, **zero telemetry**, and **`0.02%` idle CPU**.

## Install

### Windows 10 / 11 (No Terminal Required)
1. Open the **[Latest Release](https://github.com/zach850/Electron/releases/latest)** page.
2. Under **Assets**, download **`Electron-Standalone-win-x64.exe`** *(single file, zero prerequisites — or `Electron-Portable-win-x64.zip` at `2.4 MB` if you already have .NET 9)*.
3. Double-click to launch *(if Windows SmartScreen appears on an unsigned open-source app, click **More info → Run anyway**)*.
4. **Updating:** Click **`Update vX.Y.Z`** in the top bar (or **⚙ Settings → Check for Updates**) — Electron downloads, verifies, installs the update in-place, and restarts automatically with all profiles, fan curves & settings preserved.

<details>
<summary><strong>Prefer PowerShell? (1-Line Windows Installer / Updater)</strong></summary>

```powershell
irm https://raw.githubusercontent.com/zach850/Electron/main/install.ps1 | iex
```
Installs to `%LocalAppData%\Electron`, adds a Start Menu shortcut, and updates in place whenever re-run.
</details>

### Linux (x64)
*(Ubuntu, Arch, Fedora, CachyOS, Bazzite, SteamOS — self-contained single binary, no `.NET` needed)*

- **No terminal:** Download **`Electron-Linux-x64.tar.gz`** from the **[Latest Release](https://github.com/zach850/Electron/releases/latest)**, extract it, and run `Electron`.
- **Or 1-line installer** *(adds app-menu shortcut & `electron` command)*:
  ```bash
  curl -fsSL https://raw.githubusercontent.com/zach850/Electron/main/install.sh | bash
  ```
  <sub>Re-run to update, pass <code>--check</code> / <code>--uninstall</code>, or click <strong>Update vX.Y.Z</strong> inside Electron for 1-click in-app updates with confirmation.</sub>

### Handhelds — SteamOS / Bazzite (Decky Loader)
1. Download **`Electron-Decky-Plugin.zip`** from the **[Latest Release](https://github.com/zach850/Electron/releases/latest)**.
2. In Gaming Mode, open **Decky Loader → Settings → Developer → Install Plugin from ZIP** and select the downloaded file.
3. **Updating:** Open **Electron QAM → Gear → Check Update → Install vX.Y.Z** for 1-click in-QAM self-updates (auto-restarts Decky cleanly with rollback protection).

> **Package Managers & Verification:** Every tagged release publishes **`SHA256SUMS.txt`** alongside ready-to-submit **WinGet**, **Scoop**, **Arch AUR (`electron-bin`)**, and **Decky Store** manifests in [`packaging/`](packaging/README.md).

---

## Benchmarks

Live 10-second simultaneous measurement on **Windows 11 (`i9-10900K · RTX 3070`)** via `TotalProcessorTime` deltas & Windows GPU counters:

| Metric | **Electron `v1.8`** | **Afterburner + RTSS** | **NVIDIA App** *(typical)* | **iCUE / Armoury Crate** *(typical)* |
|---|---:|---:|---:|---:|
| **CPU — Tray / Idle** | **`0.023%`** | `0.163%` | `0.4–1.5%` | `1.0–4.0%` |
| **CPU — Window Open** | **`0.062%`** | `0.218%` | `1.5–4.0%` | `2.0–6.0%` |
| **CPU — In-Game (200+ FPS)** | **`0.062%`** *(0 frames lost)* | `0.264%` | `1.0–3.0%` | `1.5–4.5%` |
| **GPU / VRAM Overhead** | **`0%` / `0 MB`** | `0%` / `0 MB` *(hooks game)* | `0.5–2%` / `80–200 MB` | `1–3%` / `100–300 MB` |
| **Working Set RAM (Tray)** | **`69.5 MB`** | `239.3 MB` | `350–650 MB` | `500–1,400 MB` |
| **Processes / OS Handles** | **`1`** / **`642`** | `4` / `1,178` | `5–8` / `2,500+` | `6–14` / `4,000+` |
| **Disk Footprint** | **`5.56 MB`** | `204.72 MB` | `~650 MB` | `1.5–4.0 GB` |

| Capability | **Electron** | **Afterburner + RTSS** | **NVIDIA App** | **iCUE / Armoury Crate** |
|---|:---:|:---:|:---:|:---:|
| Zero game DLL injection *(Vanguard / EAC / Javelin safe)* | **✓** | ✕ | Partial | ✕ |
| Built-in Kernel ETW FPS (`1%`, `0.1%`, `HW Flip`, Frame Gen, Frametime) | **✓** | External | Basic | ✕ |
| GPU undervolting + 30s boot watchdog + crash guard | **✓** | Manual only | ✕ | ✕ |
| Motherboard Super I/O & USB AIO case fan curves | **✓** | GPU only | GPU only | Vendor-locked |
| Per-game auto GPU profiles + measured side-by-side profile comparison | **✓** | ✕ | ✕ | Basic |
| Native Windows + Linux · MIT Open Source · No telemetry | **✓** | ✕ | ✕ | ✕ |

> **Measured in-game (Overwatch · RTX 3070 @ 76% load):** Switching from **Stock** (`198 W · 58°C · 58% fan`) to **Quiet** (`143 W · 55.6°C · 0% fan`) cut **55 W (-28%)** mid-match with silent zero-RPM GPU fans.

---

## Features

- **Crash-Safe Undervolting, Interactive V/F Curve & Crash Guard v2:** 1-click **Stock · Quiet · Balanced · Max Power**, **Interactive V/F Curve Editor** (drag directly on the curve with live operating point), Global or **Game-Only Custom Profiles**, and **GPU-Model-Safe Backup/Restore** with full multi-vendor parity across **NVIDIA (`NVML`/`NVAPI`)**, **AMD Radeon (`ADL2`/`OD8` + FRTC FPS Cap + live PCIe/throttle telemetry)**, and **Intel Arc (`IGCL` live power/thermal telemetry + voltage/power/clock tuning)** — protected by stepped transitions, **30s Boot Watchdog**, and **Multi-Vendor Crash Guard v2** (`nvlddmkm`, `amdkmdag`/`amdwddmg`, `igfx`/`igdkmdn64`/`xe` TDR + silent crash step-back, per-game safe ceilings & **`✓ PROVEN`** stability badges).
- **GPU & Case Fan Curves (with Hysteresis & Ramp Delay):** Side-by-side visual curve editors with `Auto · Silent · Balanced · Cool` pills, configurable **Hysteresis (`0–6°C`)** & **Ramp-Up Delay (`0–8s`, ≥82°C safety bypass)** to eliminate rev-hunting, per-header rename/override (`PUMP?` protection), 4-second **Identify** spin-up, and automatic BIOS restore on exit.
- **Handheld Gaming & Decky Loader (`Electron.Linux` + `Electron.Decky`):** Native ROG Ally / Ally X / Steam Deck / Legion Go APU engine (`asus-armoury` SPL/SPPT/FPPT TDP, 0%-CPU 8-point EC dual fan curves, **sub-second AutoTDP** with Gamescope `focus=steam` menu guard + incremental MangoHud CSV per-frame frametimes + **LSFG Base-FPS Sync**, **Docked vs. Handheld AC vs. Battery** automatic profile switching via external DRM HDMI/DP detection, per-game **FPS Overlay level & LSFG multiplier** persistence, **TDP Guard** against `powerstation`/`hhd`), plus a zero-bleed 3-tab Decky QAM with **1-Tap In-Game FPS Overlay (`Off | FPS | Bar | Full`)** at the top of `Power`, **1-Tap Lossless Scaling (`lsfg-vk` v1/v2)** for Steam & Non-Steam games, **Pause Games (`⏸ Freeze` with exit auto-resume)**, **Screen-Off Download Mode**, **Wi-Fi Power-Save**, **Storage Cleaner**, **Flatpak Updater**, and **1-Click In-QAM Self-Updater**.
- **Modular In-House Overlays (0–100% Opacity):** Zero-injection Windows Kernel ETW + Win32 Hardware-MPO **Modular Mini-HUD** (`F9` — **`0–100%` background opacity** from transparent floating text with adaptive shadow up to pure Hardware MPO, **`Bar · Stack · Card`**, **`S · M · L`** scale, and individual metric toggles `FPS · 1%/0.1% · Graph · GPU · Power · CPU · VRAM · Profile`) & Full Panel (`Alt+E`), plus Linux **Modular Floating Desktop Mini-HUD** and native **MangoHud** preset manager.
- **Unified Games Tab, Frictionless Lossless Scaling (LSFG) & Measured Profile Comparison:** Auto-detects Steam, Epic, Xbox, Riot & Heroic titles (all default to **Stock**, active game pinned to top with `● PLAYING`), auto-switches **GPU profile + Fan Preset + Driver FPS Cap + Lossless Scaling** on launch/exit, includes a native **Lossless Scaling Frame Generation** panel on both **Windows** (`Settings.xml` **LSFG 4.0 / 3.1** `Smooth 2× / Crisp 2× / VRR 3× / Adaptive`, per-game AutoScale sync, automatic VRR-safe Base FPS Cap pairing & silent tray auto-launch) and **Desktop Linux** (`lsfg-vk` v1/v2.1+ **LSFG 4.0 / 3.1** live hot-reload, automatic `.exe` `active_in` registration, live `/proc` hook detection & 1-click Auto-Repair), logs **Post-Match Telemetry Cards** with **24-bucket FPS sparklines**, amber hitch markers & `vs last` deltas, and shows a clean measured **Profile Comparison** card whenever 2+ profiles are recorded in the active game (real FPS, 1%/0.1% lows, watts, temps, clocks, voltage, `✓ PROVEN` pills & CSV export — zero speculative guesses) — plus **NVIDIA Driver Engine** (`DLSS 4 Preset K · Auto VRR Cap · Low Latency Mode`) and GPU-vendor-aware Authenticode-verified Upscaler Vault.
- **System Health & Hardware Inspector:** Data-backed 4-pillar PC health snapshot (**Hardware · Storage · Stability (14d) · Gaming OS**) with 1-click **Copy Report** — queries real 14-day crash/TDR/WHEA logs (`wevtapi.dll` / `journalctl -k`), SSD/NVMe SMART wear, temp & `<15%` SLC free-space cliff (`MSFT_StorageReliabilityCounter` / `nvme` hwmon), load-aware GPU `Hotspot − Core Δ` thermal-interface health, hardware-exact NVML `BAR1` Resizable BAR detection, SMBIOS DIMM topology & live RAM pressure, plus Win11 Flip Model, Display Hz, PCIe `x16`, Linux `vm.max_map_count` & CPU governor with 1-click reversible fixes (`Revert All`) and `<1 ms` Hardware Inspector (**Copy Specs**).

<details>
<summary><strong>Windows vs. Linux Technical Matrix</strong></summary>

| Layer | Windows (`Electron.Windows`) | Linux (`Electron.Linux`) |
|---|---|---|
| **UI** | .NET 9 WPF (`SoftwareOnly`, 0% GPU) + Native Win32 HUD | .NET 9 Avalonia (Wayland & X11) |
| **NVIDIA** | NVML + NVAPI (`mV`, Hotspot, V/F, Cap, Power, Fan) | `libnvidia-ml.so.1` (V/F, Cap, Power, Fan) |
| **AMD / Intel** | ADL2/OD8 (FRTC FPS Cap, PCIe, `-mV`, Fan) · IGCL (`-mV`, Power, Clock, Telemetry) | `/sys/class/drm` + `hwmon` (`power1_cap`, `pp_od_clk_voltage`) |
| **CPU & Case Fans** | Driverless default + opt-in WHQL **PawnIO** + USB AIO HID | Native `/sys/class/hwmon` (`coretemp`, `k10temp`, `nct6775`, `nzxt-kraken3`) |
| **FPS & Overlay** | Built-in Kernel ETW + Win32 MPO HUD (`F9`) & Panel (`Alt+E`) | Floating Desktop Mini-HUD + **MangoHud** + Gamescope `stats.pipe` |
| **Handheld & Daemon** | Per-Game Profiles, Measured Profile Diff, NVAPI DRS, Upscaler Vault, 11-point Win11 Health | Headless `electron-daemon` (zero-password), Measured Profile Diff, **Handheld** tab, **Decky Loader** plugin |
</details>

---

## Build From Source

<details>
<summary><strong>Windows &amp; Linux build commands</strong></summary>

**Windows:**
```powershell
git clone https://github.com/zach850/Electron.git
cd Electron
dotnet build Electron.Windows.csproj -c Release
.\bin\Release\net9.0-windows\Electron.exe
```

**Linux:**
```bash
git clone https://github.com/zach850/Electron.git
cd Electron
dotnet publish Electron.Linux/Electron.Linux.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist/linux
./dist/linux/Electron --selftest   # 70 automated hardware, handheld, profile, fan & guard checks
./dist/linux/Electron
```
</details>

## FAQ

<details>
<summary><strong>Is Electron safe with Vanguard, Easy Anti-Cheat, Ricochet, and EA Anti-Cheat?</strong></summary>

Yes. Electron injects **zero DLLs**, uses official user-mode APIs (`nvml`, `nvapi64`, `atiadlxx`, Linux `sysfs`), reads frames strictly via read-only Kernel ETW / MangoHud, and locks anti-cheat game directories Read-Only.
</details>

<details>
<summary><strong>Windows: FPS not showing in Battlefield / EA Anti-Cheat games?</strong></summary>

EA Javelin locks ETW `StartTraceW()` after launch. Keep Electron running before starting the game (enable **Start with Windows** under **⚙ Settings** for silent zero-UAC tray startup).
</details>

<details>
<summary><strong>Windows: Why does UAC show "Unknown publisher" when building locally?</strong></summary>

Run `.\sign-local.ps1` once to create a local trusted `CN=Electron` certificate on your PC for a verified UAC banner.
</details>

<details>
<summary><strong>Linux: Root tuning, AMD OverDrive, or missing motherboard fans?</strong></summary>

- **Tuning:** Reading sensors needs no privileges; click **Enable Tuning** once inside Electron (or run `electron --install-daemon`) to install the lightweight `electron-daemon` background service (`/run/electron/electrond.sock`) for zero-password tuning on every launch across Wayland & X11 (compatible with Secure Boot ON).
- **AMD Voltage/Clocks:** Add `amdgpu.ppfeaturemask=0xffffffff` to your bootloader kernel parameters and reboot.
- **Motherboard Fans:** Run `sudo sensors-detect` once and load your Super I/O driver (`nct6775` / `it87`).
</details>

---

Contributions & hardware reports welcome — see [CONTRIBUTING.md](CONTRIBUTING.md), [CHANGELOG.md](CHANGELOG.md), and [SECURITY.md](SECURITY.md). Licensed under [MIT](LICENSE).
