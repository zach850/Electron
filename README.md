<div align="center">
  <img src="Assets/electron.png" alt="Electron Logo" width="88" height="88" />
  <h1>Electron</h1>
  <p><strong>Ultra-lightweight, native Windows &amp; Linux PC Gaming &amp; GPU Control Center.</strong></p>
  <p>Undervolting · GPU &amp; Motherboard Fan Curves · Hardware Sensors · Zero-Injection FPS Overlay<br/>Built in native C# / .NET 9 — real hardware telemetry, zero Chromium bloat, zero DLL injection.</p>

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
    <img src="https://img.shields.io/badge/platform-Windows%20%7C%20Linux-0E7490?style=flat-square" alt="Platform: Windows and Linux" />
    <img src="https://img.shields.io/badge/anti--cheat-Zero%20DLL%20Injection-34D399?style=flat-square" alt="Zero DLL Injection" />
    <a href="LICENSE">
      <img src="https://img.shields.io/github/license/zach850/Electron?style=flat-square&color=A78BFA" alt="MIT License" />
    </a>
  </p>

  <p>
    <a href="#quick-install">Quick Install</a> ·
    <a href="#updating--checking-your-version">Update</a> ·
    <a href="#why-electron">Footprint</a> ·
    <a href="#key-features">Features</a> ·
    <a href="#windows-vs-linux">Windows vs Linux</a> ·
    <a href="#build-from-source">Build</a> ·
    <a href="#faq">FAQ</a>
  </p>
</div>

---

**Electron** replaces **MSI Afterburner + RTSS + FanControl + DLSS Swapper + NVIDIA Profile Inspector** with one fast, open-source native app that runs at **`0.00%` idle CPU** and **`0%` GPU / `0 MB` VRAM**.

## Quick Install

### Windows (10 / 11 x64) — One-Line Installer *(Recommended)*
Open **PowerShell** and run:
```powershell
irm https://raw.githubusercontent.com/zach850/Electron/main/install.ps1 | iex
```
Automatically checks for the .NET 9 Desktop Runtime, downloads the latest `2.36 MB` portable release, installs to `%LocalAppData%\Electron`, adds a Start Menu shortcut (pin to Taskbar anytime), and launches **Electron**.

> **Manual Downloads ([Latest Release](https://github.com/zach850/Electron/releases/latest)):**
> - [`Electron-Portable-win-x64.zip`](https://github.com/zach850/Electron/releases/latest) (`~2.36 MB` — requires [.NET 9 Desktop Runtime](https://dotnet.microsoft.com/en-us/download/dotnet/9.0))
> - [`Electron-Standalone-win-x64.exe`](https://github.com/zach850/Electron/releases/latest) (zero prerequisites, single executable)

---

### Linux (x64) — One-Line Installer *(Ubuntu, Arch, Fedora, CachyOS, Bazzite, SteamOS, Pop!_OS)*
Self-contained single-file binary — **no `.NET` runtime install required**:
```bash
curl -fsSL https://raw.githubusercontent.com/zach850/Electron/main/install.sh | bash
```
Installs to `~/.local/share/electron`, links `~/.local/bin/electron`, and adds an app-menu launcher (`electron.desktop`).
- **Launch:** Open **Electron** from your desktop menu or run `electron`.
- **Unlock GPU & Fan Tuning:** Click **Unlock Tuning (Root)** inside the app (`pkexec`), or run `sudo -E electron`.
- **Uninstall:** `curl -fsSL https://raw.githubusercontent.com/zach850/Electron/main/install.sh | bash -s -- --uninstall`

---

## Updating & Checking Your Version

Re-running the 1-line installer automatically updates Electron to the latest GitHub release while **preserving all your saved profiles, fan curves, and settings**.

### Windows
- **Update to latest release:**
  ```powershell
  irm https://raw.githubusercontent.com/zach850/Electron/main/install.ps1 | iex
  ```
- **Check installed vs. latest version:**
  ```powershell
  $local = if (Test-Path "$env:LOCALAPPDATA\Electron\version.txt") { Get-Content "$env:LOCALAPPDATA\Electron\version.txt" } else { (Get-Item "$env:LOCALAPPDATA\Electron\Electron.exe").VersionInfo.ProductVersion }
  $latest = (Invoke-RestMethod "https://api.github.com/repos/zach850/Electron/releases/latest").tag_name
  "Installed: $local  |  Latest: $latest"
  ```
- *(Or compare the version shown on [Releases](https://github.com/zach850/Electron/releases/latest) against your downloaded ZIP / `Electron.exe` → Properties → Details.)*

### Linux
- **Update to latest release:**
  ```bash
  curl -fsSL https://raw.githubusercontent.com/zach850/Electron/main/install.sh | bash
  ```
- **Check if an update is available (without installing):**
  ```bash
  curl -fsSL https://raw.githubusercontent.com/zach850/Electron/main/install.sh | bash -s -- --check
  ```
- **If you built from source (`git clone`):**
  ```bash
  git pull --rebase origin main
  ```
  Then re-run the `dotnet build` / `dotnet publish` command below.

---

## Why Electron?

One lightweight `5.6 MB` native app replacing **MSI Afterburner + RTSS + FanControl + GPU-Z/CPU-Z + PresentMon + NVIDIA Profile Inspector** — with **zero accounts, zero telemetry, zero Chromium bloat, and zero DLL injection**.

### Live Head-to-Head Resource Benchmark
Measured simultaneously on **Windows 11 (`i9-10900K · RTX 3070`)** via exact 10-second `TotalProcessorTime` deltas & Windows GPU performance counters:

| Metric | **Electron (`v1.4`)** | **MSI Afterburner + RTSS** | **NVIDIA App / GFE** *(typical)* | **iCUE / Armoury Crate** *(typical)* |
|---|---:|---:|---:|---:|
| **CPU — Tray / Idle** | **`0.023%`** (`47 ms / 10s`) | `0.163%` (`328 ms / 10s`) | `0.4–1.5%` | `1.0–4.0%` |
| **CPU — Window Open** | **`0.062%`** (`125 ms / 10s`) | `0.218%` (`438 ms / 10s`) | `1.5–4.0%` | `2.0–6.0%` |
| **CPU — Live In-Game (200+ FPS)** | **`0.062%`** (`0` ETW frames lost) | `0.264%` (`531 ms / 10s`) | `1.0–3.0%` | `1.5–4.5%` |
| **GPU / Dedicated VRAM** | **`0%` / `0.0 MB`** | `0%` / `0.0 MB` *(hooks game)* | `0.5–2%` / `80–200 MB` | `1–3%` / `100–300 MB` |
| **Working Set RAM (Tray)** | **`69.5 MB`** | `239.3 MB` | `350–650 MB` | `500–1,400 MB` |
| **Background Processes** | **`1`** (`Electron.exe` only) | `4` | `5–8` | `6–14` |
| **OS Handles** | **`642`** | `1,178` | `2,500+` | `4,000+` |
| **Disk Footprint** | **`5.56 MB`** *(2.36 MB ZIP)* | `204.72 MB` | `~650 MB` | `1.5–4.0 GB` |

### Capability & Architecture Comparison

| Feature | **Electron** | **Afterburner + RTSS** | **NVIDIA App** | **iCUE / Armoury Crate** |
|---|:---:|:---:|:---:|:---:|
| **Zero Game DLL Injection** *(Vanguard / EAC / Ricochet / Javelin safe)* | **Yes (Kernel ETW + MPO)** | No (`RTSSHooksLoader64`) | Partial (Overlay hook) | No |
| **In-House Kernel ETW FPS (`1%`, `0.1%`, `HW Flip`, Frame Gen, Frametime Graph)** | **Built-in (0 downloads)** | Requires RTSS + PresentMon | Basic FPS/1% | No |
| **GPU Undervolting + 30s Boot Watchdog + Self-Healing Crash Guard** | **Yes** | Manual V/F (no crash guard) | Power/OC only | Limited |
| **Motherboard Super I/O & USB AIO Case Fan Curves** | **Yes** | GPU fan only | GPU fan only | Vendor-locked |
| **Per-Game Auto GPU Profiles (Stock Default)** | **Yes (Win & Linux)** | Manual hotkeys | Game settings only | Basic |
| **Hardware & SMBIOS Inspector + 2026 System Health Audit** | **Yes (`<1 ms`)** | No | Basic | No |
| **Kernel Drivers Required by Default** | **0** *(opt-in WHQL PawnIO)* | `RTCore64.sys` | Driver services | Multiple ring-0 drivers |
| **Native Windows + Linux Support** | **Yes (Win & Linux)** | Windows only | Windows only | Windows only |
| **100% Open Source (MIT) · No Login · No Telemetry** | **Yes** | Closed source | Closed + Telemetry | Closed + Telemetry |

> **Real-World Efficiency Example (Live Overwatch Match · RTX 3070 @ 76–77% GPU Load):**
> Switching from **Stock** (`198.2 W · 1950 MHz · 58°C · 58% fan`) to Electron's 1-click **Quiet** undervolt (`143.2 W · 1830 MHz · 55.6°C · 0% fan`) cut **`55 W` (-28% power)** mid-match with zero crashes and completely silent zero-RPM GPU fans.

---

## Key Features

### 1. Crash-Safe GPU Undervolting & Named Custom Profiles
One unified profile system across **Overview**, **`Alt+E` Overlay**, **Game Profiles**, and the **System Tray**:
- **Stock** — Factory default V/F curve, power limit, and BIOS fans.
- **Quiet** — Efficiency undervolt + lower boost ceiling for minimum heat & fan noise.
- **Balanced** — Daily-driver undervolt with **full BIOS power headroom unlocked** so heavy DX12 games never power-throttle clocks.
- **Max Power** — Full BIOS wattage limit + uncapped boost.
- **Custom Profiles** — Dial in your own V/F shift, boost cap, and wattage, name it, and pin it right to **Overview**.

**Built-in Hardware Safeguards:**
- **Crash-Safe Mid-Game Transitions:** Strictly orders Power Limit, Boost Cap, and stepped V/F ramps (`≤30 MHz` under load) and blocks VRAM retraining during 3D rendering to prevent `DXGI_ERROR_DEVICE_HUNG`.
- **Self-Healing Crash Guard (Windows):** Watches Windows Event Log for Display TDR (`4101`) & NVIDIA driver resets (`nvlddmkm 14/153`), automatically steps down `-15 MHz`, and saves your verified safe ceiling.
- **30-Second Boot Watchdog & Sleep/Wake Recovery:** Automatically reverts to Stock if Windows doesn't stay up 30s after startup apply, restores active profiles after sleep/hibernate, and hands GPU & PC fans cleanly back to BIOS Auto on exit.

### 2. Visual GPU + Motherboard & AIO Fan Control
- Side-by-side **GPU Fan** and **PC & Case Fans** visual curve editors with 1-click **`Auto · Silent · Balanced · Cool`** pills (`Auto` restores factory BIOS; clicking a preset or dragging any slider activates immediately).
- Click any detected motherboard Super I/O or AIO header (`Nuvoton NCT6798D`, `IT87`, `NZXT Kraken X3`, `Corsair`, etc.) to **Rename**, switch between **Shared Curve / Own Curve / Fixed %** (with automatic `PUMP?` protection), or run a **4-second Identify spin-up** to find which physical fan is which.
- Live fan speeds appear right on **Overview → Live Fans**.

### 3. Zero-Injection In-Game Overlay & Native Kernel ETW FPS
- **Windows:** Pure native Win32 Hardware-MPO Corner HUD (`F9` — zero WPF/XAML overhead in game, `<0.2 ms` paint) + Full Data Panel (`Alt+E`) powered by Electron's **100% in-house Native Windows Kernel ETW FPS Engine**:
  - **Kernel-Side Event-ID Filtering (`EVENT_FILTER_TYPE_EVENT_ID`)** across `DXGI`, `DxgKrnl`, and `D3D9` + **lock-free SPSC 1,024-frame ring buffers** (single process, zero external binaries, zero DLL hooks — safe with Vanguard, EAC, Ricochet, and EA Anti-Cheat).
  - Real-time **FPS, `1% Low` & `0.1% Low`**, **Hardware Flip / DLSS & FSR Frame Gen** detection (`HW Flip` vs `DWM Composed` latency badge), live hardware-backed `GPUBusy` vs `FrameTime` bottleneck detection, and post-match **Stutter Diagnosis** with CSV export.
- **Linux:** Native **MangoHud** manager supporting Wayland, X11, and SteamOS/Gamescope (1-line subtle bar or expanded card with **`1%` & `0.1% Low`**, `present_mode`, corner & opacity controls, automatic `.electron-backup` restore, and 1-click Copy for `gamemoderun mangohud %command%`).

### 4. Built-In Hardware & Sensors Inspector
- **Live GPU Deep Telemetry (polled only while the tab is open):** Real-time **PerfCap Reason** (`Power Limit`, `Thermal`, `Clock Cap`, `Voltage/Optimal`), Core & Memory clocks, GPU & Memory Controller load, **NVENC / NVDEC** video engine utilization, Core & Hotspot temps, Board Power (`% TDP`), Voltage (`mV`), VRAM, PCIe `TX/RX MB/s`, VBIOS, CUDA version, and Thermal thresholds.
- **Native SMBIOS System Specs (`<1 ms`, zero external apps):** Processor socket, cores/threads, live & base GHz, L2/L3 cache, motherboard model & BIOS version/date, detected Super I/O & AIO controllers, and physical RAM DIMM details (`GB`, `DDR4/DDR5`, `MT/s`, manufacturer & part numbers) with 1-click **Copy Specs**.

### 5. Unified Games & Profiles, Driver Overrides & Verified Upscaler Vault
- **Per-Game GPU Tuning & Match Benchmarks:** Every detected game (plus custom standalone EXEs) defaults cleanly to **Stock** — click any profile pill (`Stock · Quiet · Balanced · Max Power` + Custom Profiles) to auto-apply on launch, revert on exit, and log session FPS, `1% Low`, temps, wattage, and stutter reports with CSV export.
- **Built-In NVIDIA DRS Profile Engine (Windows):** 1-click **DLSS 4 Transformer (Preset K)**, **Auto VRR Cap (`Monitor Hz - 3`)**, and Ultra Low Latency + Max Performance via official `nvapi64.dll`.
- **Authenticode-Verified Upscaler Vault (Windows):** Harvests cryptographically signed DLSS/FSR/XeSS DLLs for 1-click upgrades on single-player titles with automatic `.electron-backup`. Anti-cheat multiplayer games are automatically locked **Read-Only**.

---

## Windows vs. Linux

| Capability | Windows (`ElectronNative`) | Linux (`Electron.Linux`) |
|---|---|---|
| **UI Stack** | .NET 9 WPF (`SoftwareOnly`, 0% GPU) | .NET 9 Avalonia (Wayland & X11) |
| **NVIDIA Tuning** | NVML + NVAPI (`mV`, Hotspot, V/F, Cap, Power, Fan) | `libnvidia-ml.so.1` (V/F, Cap, Power, Fan) |
| **AMD / Intel GPUs** | ADL2 / IGCL (`-mV`, Cap, Power, Fan) | Kernel `/sys/class/drm` + `hwmon` (`power1_cap`, `pp_od_clk_voltage`, `pwm1`) |
| **CPU Package Temp** | Driverless default + 1-click WHQL **PawnIO** opt-in | Native kernel `/sys/class/hwmon` (`coretemp`, `k10temp`, `zenpower`) |
| **PC & AIO Fans** | Motherboard Super I/O & AIO HID | Native `/sys/class/hwmon` (`nct6775`, `it87`, `asus-ec-sensors`, `nzxt-kraken3`) |
| **FPS & Overlay** | Native Win32 Hardware-MPO HUD (`F9`) + Panel (`Alt+E`) + Kernel ID-Filtered ETW (`1%`/`0.1%`, `HW Flip`, Frame Gen) | Native **MangoHud** manager (`1%`/`0.1%`, `present_mode`) |
| **Games & Profiles** | Per-Game GPU Profiles (Stock default) + Steam/Epic/Xbox/Riot + Verified Upscaler Vault | Per-Game GPU Profiles (Stock default, native + Proton) + Steam/Heroic + Hardware Inspector |
| **System Health** | Win11 Windowed Flip Model, RAM XMP/EXPO, PCIe x16, Refresh Rate, Mouse Precision, HVCI/VBS, Game DVR, Shader Cache | `vm.max_map_count`, CPU Governor, GameMode, MangoHud, AMD OverDrive, Shader Cache |

---

## Build From Source

```text
Electron/
├── ElectronNative.csproj    # Windows (.NET 9 WPF) app
├── Services/                # NVML/NVAPI, ADL2, PC Fans, Native Kernel ETW, DRS, Vault
├── Windows/                 # Corner HUD (MPO) & Full In-Game Panel
├── Electron.Linux/          # Linux (.NET 9 Avalonia) app + NVML/DRM/hwmon/MangoHud
├── install.ps1              # Windows 1-line installer
├── install.sh               # Linux 1-line installer
└── .github/workflows/       # Automated Windows + Linux CI & self-tested releases
```

### Windows
```powershell
git clone https://github.com/zach850/Electron.git
cd Electron
dotnet build ElectronNative.csproj -c Release
.\bin\Release\net9.0-windows\Electron.exe
```

### Linux
```bash
git clone https://github.com/zach850/Electron.git
cd Electron
dotnet publish Electron.Linux/Electron.Linux.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist/linux
./dist/linux/Electron --selftest   # Runs 28 automated Linux hardware/config checks
./dist/linux/Electron
```

---

## FAQ

<details>
<summary><strong>Is Electron safe with Vanguard, Easy Anti-Cheat, Ricochet, and EA Anti-Cheat?</strong></summary>

**Yes.** Electron injects **zero DLLs** into any game process, uses official vendor user-mode APIs (`nvml`, `nvapi64`, `atiadlxx`, Linux kernel `sysfs`), uses read-only in-house Windows Kernel ETW / standard MangoHud, and locks anti-cheat game directories Read-Only.
</details>

<details>
<summary><strong>Windows: Why isn't FPS showing in Battlefield / EA Anti-Cheat games?</strong></summary>

Kernel anti-cheats like **EA Javelin (EA Anti-Cheat)** lock down Windows ETW `StartTraceW()` *after* the game starts. Keep **Electron running before launching the game** (enable **Start with Windows** under **Tuning & Fan → Profiles & Watchdog** for zero-UAC silent Admin startup via Task Scheduler).
</details>

<details>
<summary><strong>Windows: Why does UAC say "Unknown publisher" when building from source?</strong></summary>

Open-source binaries aren't EV-signed by default. Run `.\sign-local.ps1` once to create a local trusted `CN=Electron` certificate on your PC so UAC displays a verified blue banner (`Verified publisher: Electron`).
</details>

<details>
<summary><strong>Linux: Why do I need Root / <code>pkexec</code> for GPU or PC fan tuning?</strong></summary>

Linux kernel `sysfs` (`/sys/class/hwmon`, `/sys/class/drm`) and `libnvidia-ml.so.1` allow any user to **read** live sensors without privileges, while **writing** power limits, clocks, or PWM fan speeds requires root. Click **Unlock Tuning (Root)** inside Electron or launch with `sudo -E electron`.
</details>

<details>
<summary><strong>Linux (AMD GPUs): How do I unlock voltage &amp; clock curve tuning?</strong></summary>

Add `amdgpu.ppfeaturemask=0xffffffff` to your bootloader kernel parameters (GRUB / systemd-boot) and reboot. Electron's **System Health** tab automatically detects when OverDrive is enabled.
</details>

<details>
<summary><strong>Linux: No motherboard fans showing up?</strong></summary>

Run `sudo sensors-detect` once and load your motherboard Super I/O module (commonly `nct6775` or `it87` via `/etc/modules-load.d/`). AIO coolers like the NZXT Kraken X3 work out of the box via the built-in `nzxt-kraken3` kernel driver.
</details>

---

## Contributing & License

Contributions, bug reports, and hardware testing (especially AMD Radeon / Intel Arc / Linux distros) are welcome — see [CONTRIBUTING.md](CONTRIBUTING.md) and [SECURITY.md](SECURITY.md).

Licensed under the [MIT License](LICENSE).
