<div align="center">
  <img src="Assets/electron.png" alt="Electron Logo" width="84" height="84" />
  <h1>Electron</h1>
  <p><strong>One tiny native app instead of 5 bloated gaming utilities.</strong></p>
  <p>GPU undervolting, fan curves, zero-injection FPS overlay, Lossless Scaling automation &amp; handheld TDP for <strong>Windows, Linux &amp; SteamOS</strong>.</p>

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
    <img src="https://img.shields.io/badge/platform-Windows%20%7C%20Linux%20%7C%20Decky-0E7490?style=flat-square" alt="Windows, Linux, and Decky" />
    <a href="LICENSE">
      <img src="https://img.shields.io/github/license/zach850/Electron?style=flat-square&color=A78BFA" alt="MIT License" />
    </a>
  </p>

  <p>
    <a href="#why-electron">Why Electron</a> ·
    <a href="#install">Install</a> ·
    <a href="#what-you-get">Features</a> ·
    <a href="#build-from-source">Build</a> ·
    <a href="#faq">FAQ</a>
  </p>

  <br />
  <p align="center">
    <img src="Assets/screenshot-overview.png" alt="Electron Overview: live GPU telemetry, case & AIO fan monitoring, and undervolting controls" width="840" />
  </p>
  <p align="center">
    <img src="Assets/screenshot-tuning.png" alt="Electron Tuning & Fan: side-by-side GPU and motherboard/AIO fan curve editors with hysteresis and ramp delay" width="840" />
  </p>
</div>

---

## Why Electron?

Most PC gamers end up juggling **MSI Afterburner + RTSS + FanControl + PresentMon + GPU-Z/CPU-Z** (or gigabytes of vendor bloatware like iCUE / Armoury Crate). **Electron** replaces all of them with a single **`5.6 MB`** native C# / .NET 9 app with **zero DLL injection**, **zero accounts**, **zero telemetry**, and **`0.02%` idle CPU**.

### Measured Overhead vs. Alternatives
*Simultaneous 10-second measurement on **Windows 11 (`i9-10900K · RTX 3070`)** via `TotalProcessorTime` deltas & Windows GPU counters:*

| Metric | **Electron** | **Afterburner + RTSS** | **NVIDIA App** *(typical)* | **iCUE / Armoury Crate** *(typical)* |
|---|---:|---:|---:|---:|
| **CPU (Tray / Idle)** | **`0.023%`** | `0.163%` | `0.4-1.5%` | `1.0-4.0%` |
| **CPU (In-Game, 200+ FPS)** | **`0.062%`** *(0 frames lost)* | `0.264%` | `1.0-3.0%` | `1.5-4.5%` |
| **GPU / VRAM Overhead** | **`0%` / `0 MB`** | `0%` / `0 MB` *(hooks game)* | `0.5-2%` / `80-200 MB` | `1-3%` / `100-300 MB` |
| **RAM (Tray)** | **`69.5 MB`** | `239.3 MB` | `350-650 MB` | `500-1,400 MB` |
| **Processes / OS Handles** | **`1`** / **`642`** | `4` / `1,178` | `5-8` / `2,500+` | `6-14` / `4,000+` |
| **Disk Footprint** | **`5.56 MB`** | `204.72 MB` | `~650 MB` | `1.5-4.0 GB` |

> **Real-world result (Overwatch · RTX 3070 @ 76% load):** Switching from **Stock** (`198 W · 58°C · 58% fan`) to **Quiet** (`143 W · 55.6°C · 0% fan`) dropped **55 W (-28%)** mid-match with silent zero-RPM fans.

### Feature Comparison

| Capability | **Electron** | **Afterburner + RTSS** | **NVIDIA App** | **iCUE / Armoury Crate** |
|---|:---:|:---:|:---:|:---:|
| Zero game DLL injection *(Vanguard / EAC / Javelin safe)* | **✓** | ✕ | Partial | ✕ |
| Built-in Kernel ETW FPS (`1%`, `0.1%`, `HW Flip`, Frame Gen, Frametime) | **✓** | External | Basic | ✕ |
| Crash-safe undervolting + 30s boot watchdog + Crash Guard | **✓** | Manual only | ✕ | ✕ |
| GPU, motherboard Super I/O & USB AIO fan curves | **✓** | GPU only | GPU only | Vendor-locked |
| Per-game auto profiles, LSFG 4.0/3.1 & measured A/B comparison | **✓** | ✕ | ✕ | Basic |
| Native Windows + Linux + SteamOS/Decky · MIT Open Source | **✓** | ✕ | ✕ | ✕ |

---

## Install

### Windows 10 / 11
1. Open the **[Latest Release](https://github.com/zach850/Electron/releases/latest)** and download **`Electron-Standalone-win-x64.exe`** *(single file, no prerequisites. Or grab `Electron-Portable-win-x64.zip` at `2.4 MB` if you already have .NET 9)*.
2. Double-click to launch *(if SmartScreen appears on an unsigned open-source app, click **More info → Run anyway**)*.
3. **1-Click Updates:** Click **`Update vX.Y.Z`** in the top bar (or **⚙ Settings → Check for Updates**) to update in place while keeping all profiles, fan curves, and settings.

<details>
<summary><strong>Prefer PowerShell? (1-Line Windows Installer / Updater)</strong></summary>

```powershell
irm https://raw.githubusercontent.com/zach850/Electron/main/install.ps1 | iex
```
Installs to `%LocalAppData%\Electron`, creates a Start Menu shortcut, enables startup, and updates in place whenever re-run.
</details>

### Linux (x64)
*Ubuntu, Arch, Fedora, CachyOS, Bazzite, SteamOS. Self-contained binary, no `.NET` needed.*

- **No terminal:** Download **`Electron-Linux-x64.tar.gz`** from the **[Latest Release](https://github.com/zach850/Electron/releases/latest)**, extract, and run `Electron`.
- **Or 1-line installer** *(adds app-menu shortcut & `electron` CLI)*:
  ```bash
  curl -fsSL https://raw.githubusercontent.com/zach850/Electron/main/install.sh | bash
  ```
  <sub>Re-run to update, pass <code>--check</code> / <code>--uninstall</code>, or use <strong>Update vX.Y.Z</strong> inside Electron.</sub>

### Handhelds (SteamOS / Bazzite / Decky Loader)
1. Download **`Electron-Decky-Plugin.zip`** from the **[Latest Release](https://github.com/zach850/Electron/releases/latest)**.
2. In Gaming Mode: **Decky Loader → Settings → Developer → Install Plugin from ZIP**.
3. Update anytime right inside the QAM (**Gear → Check Update**).

> **Verification & Package Managers:** Every release ships **`SHA256SUMS.txt`** alongside **WinGet**, **Scoop**, **Arch AUR (`electron-bin`)**, and **Decky Store** manifests in [`packaging/`](packaging/README.md).

---

## What You Get

- **Crash-Safe Undervolting & Interactive V/F Curves:** 1-click **Stock · Quiet · Balanced · Max Power**, drag-to-edit V/F curves, and game-only profiles across **NVIDIA**, **AMD Radeon** *(including RDNA 4 / RX 9070)*, and **Intel Arc**. Protected by a **30s Boot Watchdog** and **Crash Guard v2** (automatic TDR/crash step-back, per-game ceilings & `✓ PROVEN` stability badges).
- **Zero-Injection FPS Overlay:** Native Windows Kernel ETW + Win32 Hardware-MPO **Mini-HUD** (`F9`, `0-100%` opacity, `Bar · Stack · Card`, individual metric toggles) and Full Panel (`Alt+E`), plus Linux Floating HUD and **MangoHud** presets. Safe with Vanguard, EAC, Ricochet & EA Javelin.
- **GPU, Case & USB AIO Fan Curves:** Visual curve editors with **Hysteresis (`0-6°C`)** and **Ramp Delay (`0-8s`)** to stop fan rev-hunting, 4-second **Identify** spin-up, pump header protection, and automatic BIOS restore on exit.
- **Per-Game Automation & Lossless Scaling (LSFG 4.0 / 3.1):** Auto-detects Steam, Epic, Xbox, Riot & Heroic games (defaults to Stock) and switches GPU profile, fan preset, FPS cap & LSFG on launch/exit. Includes **Fixed `2×/3×/4×` + Adaptive Target FPS**, **Cloud / Browser Tuning** *(Amazon Luna, GeForce NOW, Xbox Cloud Gaming with auto Windows Display HDR matching & `Scale (5s)`)*, and **measured side-by-side Profile Comparison** (real FPS, `1%/0.1%` lows, watts & temps).
- **Handheld Engine & Decky QAM:** Native **ROG Ally / Ally X / Steam Deck / Legion Go** TDP (`SPL/SPPT/FPPT`), 0%-CPU EC fan curves, sub-second AutoTDP, automatic **Docked / AC / Battery** switching, and a 3-tab Decky QAM with 1-tap FPS overlay, `lsfg-vk`, Pause Games & Screen-Off Downloads.
- **4-Pillar System Health & Instant Startup:** Audits 14-day crash/TDR/WHEA logs, NVMe SMART wear & temps, GPU `Hotspot - Core Δ`, Resizable BAR, and Gaming OS settings with reversible 1-click fixes (`Revert All`). Everything runs off the UI thread so Electron opens instantly with zero freeze.

<details>
<summary><strong>Windows vs. Linux Technical Matrix</strong></summary>

| Layer | Windows (`Electron.Windows`) | Linux (`Electron.Linux`) |
|---|---|---|
| **UI & Startup** | .NET 9 WPF (`SoftwareOnly`, 0% GPU) + Win32 MPO HUD · Admin Task Scheduler autostart | .NET 9 Avalonia (`ReadyToRun`, Wayland & X11) · XDG autostart |
| **NVIDIA** | NVML + NVAPI (`mV`, Hotspot, V/F, Cap, Power, Fan, DRS) | `libnvidia-ml.so.1` (V/F, Cap, Power, Fan) |
| **AMD / Intel** | ADL2/OD8 (FRTC Cap, PCIe, `-mV`, Fan) · IGCL (`-mV`, Power, Clock) | `/sys/class/drm` + `hwmon` (`amdgpu.ids`, RDNA 4 `OD_SCLK_OFFSET`, `power1_cap`) |
| **CPU & Case Fans** | Driverless default + opt-in WHQL **PawnIO** + USB AIO HID | Native `/sys/class/hwmon` (`coretemp`, `k10temp`, `nct6775`, `nzxt-kraken3`) |
| **FPS & Frame Gen** | Kernel ETW + MPO HUD (`F9`) · Lossless Scaling **LSFG 4.0/3.1** (Fixed + Adaptive Target FPS + Cloud Tuning) | Floating Mini-HUD + **MangoHud** · `lsfg-vk` v1/v2.1+ (live hot-reload + `Scale Browser`) |
| **Daemon & Handhelds** | Per-Game Profiles, Profile Diff, Upscaler Vault, Win11 Health | Zero-password `electron-daemon`, Profile Diff, **Handheld** tab, **Decky Loader** plugin |
</details>

---

## Build From Source

<details>
<summary><strong>Windows &amp; Linux build &amp; test commands (242 automated tests)</strong></summary>

**Windows (`139` automated tests):**
```powershell
git clone https://github.com/zach850/Electron.git
cd Electron
dotnet build Electron.Windows.csproj -c Release
dotnet run --project Tests/Electron.Windows.Tests/Electron.Windows.Tests.csproj -c Debug
.\bin\Release\net9.0-windows\Electron.exe
```

**Linux (`103` automated tests):**
```bash
git clone https://github.com/zach850/Electron.git
cd Electron
dotnet publish Electron.Linux/Electron.Linux.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist/linux
./dist/linux/Electron --selftest
./dist/linux/Electron
```
</details>

## FAQ

<details>
<summary><strong>Is Electron safe with Vanguard, Easy Anti-Cheat, Ricochet, and EA Anti-Cheat?</strong></summary>

Yes. Electron injects **zero DLLs**, uses official user-mode APIs (`nvml`, `nvapi64`, `atiadlxx`, Linux `sysfs`), reads frames via read-only Kernel ETW / MangoHud, and treats anti-cheat game directories as Read-Only.
</details>

<details>
<summary><strong>Windows: FPS not showing in Battlefield / EA Anti-Cheat games?</strong></summary>

EA Javelin locks ETW `StartTraceW()` after launch. Keep Electron running before starting the game (enable **Start with Windows** in **⚙ Settings** for zero-UAC startup).
</details>

<details>
<summary><strong>Windows: Why does UAC show "Unknown publisher" when building locally?</strong></summary>

Run `.\sign-local.ps1` once to create a local trusted `CN=Electron` certificate. Subsequent local builds sign automatically for a verified UAC banner.
</details>

<details>
<summary><strong>Linux: Root tuning, AMD OverDrive, or missing motherboard fans?</strong></summary>

- **Tuning:** Reading sensors needs no privileges. Click **Enable Tuning** once inside Electron (or run `electron --install-daemon`) to install `electron-daemon` (`/run/electron/electrond.sock`) for zero-password tuning on Wayland & X11 (Secure Boot compatible).
- **AMD Voltage/Clocks:** Add `amdgpu.ppfeaturemask=0xffffffff` to your kernel parameters and reboot.
- **Motherboard Fans:** Run `sudo sensors-detect` once and load your Super I/O driver (`nct6775` / `it87`).
</details>

---

Contributions & hardware reports welcome. See [CONTRIBUTING.md](CONTRIBUTING.md), [CHANGELOG.md](CHANGELOG.md), and [SECURITY.md](SECURITY.md). Licensed under [MIT](LICENSE).
