# ⚡ Electron — Ultra-Lightweight Native PC Gaming & GPU Control Center

**Electron** is an open-source, native **Windows (C# / .NET 9 WPF)** & **Linux (C# / .NET 9 Avalonia)** GPU undervolting, fan control, telemetry, and gaming control center built to replace **MSI Afterburner + RTSS + FanControl + DLSS Swapper + NVIDIA Profile Inspector** in one clean, zero-bloat, anti-cheat-safe app — with **zero Chromium/JS overhead** and **zero game DLL injection**.

> **Measured real-world footprint (Windows):** `~2.3 MB` portable download · **`0.00%` CPU** idle · **`0%` GPU / `0 MB` VRAM** (`SoftwareOnly` WPF) · `~25 MB` RAM in system tray.

---

## Quick Download & Install

### Windows (10 / 11 x64) — One-Line PowerShell Installer *(Recommended)*
Open **PowerShell** and paste:
```powershell
irm https://raw.githubusercontent.com/zach850/Electron/main/install.ps1 | iex
```
This automatically:
1. Checks for (and installs via `winget` if needed) the **.NET 9 Windows Desktop Runtime (x64)**.
2. Downloads the latest portable release from GitHub Releases.
3. Installs to `%LocalAppData%\Electron`, adds a **Start Menu shortcut** (pin to Taskbar anytime), and launches **Electron**.

- **Manual ZIP:** Download **`Electron-Portable-win-x64.zip`** (or zero-prerequisite **`Electron-Standalone-win-x64.exe`**) from [**Latest GitHub Release**](https://github.com/zach850/Electron/releases/latest), extract, and run `Electron.exe`.
- **Uninstall:** Run `.\install.ps1 -Uninstall` or delete `%LocalAppData%\Electron`.

---

### Linux (x64) — One-Line Installer *(Ubuntu, Arch, Fedora, CachyOS, Bazzite, SteamOS, Pop!_OS)*
Self-contained binary — **no `.NET` runtime install required**:
```bash
curl -fsSL https://raw.githubusercontent.com/zach850/Electron/main/install.sh | bash
```
This automatically:
1. Downloads the self-contained **`Electron-Linux-x64.tar.gz`** single-file binary from GitHub Releases (or builds locally if `.NET 9 SDK` is installed).
2. Installs to `~/.local/share/electron`, links `~/.local/bin/electron`, and adds an app-menu launcher (`electron.desktop`) with the Electron icon.

- **Launch:** Open **Electron** from your desktop menu or run `electron` (read-only telemetry, MangoHud, Games, Health).
- **Unlock GPU & Fan Tuning:** Click **Unlock Tuning (Root)** inside the app (uses PolicyKit `pkexec`), or launch from terminal with `sudo -E electron`.
- **Uninstall:**
  ```bash
  curl -fsSL https://raw.githubusercontent.com/zach850/Electron/main/install.sh | bash -s -- --uninstall
  ```

---

## Build From Source

### Windows
Requires the [.NET 9 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/9.0):
```powershell
git clone https://github.com/zach850/Electron.git
cd Electron
dotnet build ElectronNative.csproj -c Release
.\bin\Release\net9.0-windows\Electron.exe
```
Package locally:
```powershell
.\build-release.ps1                    # Portable win-x64 ZIP (~2.3 MB)
.\build-release.ps1 -IncludeStandalone # Also builds zero-prerequisite single-file EXE
```

### Linux
Requires the [.NET 9 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/9.0):
```bash
git clone https://github.com/zach850/Electron.git
cd Electron
dotnet publish Electron.Linux/Electron.Linux.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist/linux
./dist/linux/Electron --selftest       # Verify all 23 Linux subsystem checks
./dist/linux/Electron
```

---

## Platform Comparison (Windows vs. Linux)

| Feature | Windows (`ElectronNative`) | Linux (`Electron.Linux`) |
|---|---|---|
| **UI Framework** | Native .NET 9 WPF (`SoftwareOnly`, 0% GPU) | Native .NET 9 Avalonia (Wayland & X11) |
| **NVIDIA GPU Tuning** | Direct NVML + NVAPI (`mV`, Hotspot, V/F, Cap, Power, Fan) | Direct `libnvidia-ml.so.1` (V/F, Cap, Power, Fan) |
| **AMD / Intel GPUs** | ADL2 / IGCL (`-mV`, Cap, Power, Fan) | Native kernel `/sys/class/drm` + `hwmon` (`power1_cap`, `pp_od_clk_voltage`, `pwm1`) |
| **CPU Package Temp** | Driverless default + 1-click WHQL **PawnIO** opt-in | Native kernel `/sys/class/hwmon` (`coretemp`, `k10temp`, `zenpower`) — **zero extra drivers** |
| **PC & AIO Fan Curves** | Motherboard Super I/O & AIO (`Nuvoton`, `IT87`, `NZXT Kraken`, etc.) | Native `/sys/class/hwmon` (`nct6775`, `it87`, `asus-ec-sensors`, `nzxt-kraken3`, `corsaircpro`) |
| **In-Game Overlay & FPS** | Hardware-MPO Corner HUD (`F9`) + Full Panel (`Alt+E`) + Intel PresentMon 2.6.1 ETW | Native **MangoHud** preset manager (`~/.config/MangoHud/MangoHud.conf` + 1-click Steam launch option) |
| **Games & Configs** | Steam, Epic, Xbox, Riot + Verified Upscaler Vault + UE4/UE5 `.ini` | Steam, Flatpak Steam, Heroic + Upscaler detection + Proton UE4/UE5 `.ini` |
| **System Health** | HAGS, Refresh Rate, Mouse Precision, Game DVR, Shader Cache (all reversible) | `vm.max_map_count`, CPU Governor, Feral GameMode, MangoHud, AMD OverDrive, Shader Cache |

---

## Why Electron? (Real Measured Footprint)

| Tool | Idle CPU | RAM | GPU / VRAM | Game DLL Injection |
|---|---:|---:|---:|---|
| **Electron** | **0.00%** | **~25 MB tray / ~89 MB open** | **0% / 0 MB** | **None (100% Anti-Cheat Safe)** |
| MSI Afterburner + RTSS | ~0.1–0.3% | ~35–45 MB | Low | Yes (RTSS hooks DX/Vulkan) |
| NVIDIA App / GeForce Exp. | ~0.5–2.0% | ~350–650 MB | Yes (CEF) | Yes (Overlay hook) |
| iCUE / Synapse / Armoury | ~1.0–4.0% | ~400–1,200 MB | Yes | Background services |

---

## Key Features (100% Real Hardware & Telemetry)

### 1. Unified GPU Undervolting & Named Custom Profiles
Switch profiles cleanly from **Overview**, the **`Alt+E` Overlay**, **Game Profiles**, or the **System Tray**:
- **Stock** — Factory default power, boost curve, and BIOS auto fans.
- **Quiet** — Undervolts the V/F curve and caps peak boost for lowest heat & fan noise.
- **Balanced** — Daily-driver undervolt with **full BIOS power headroom** unlocked so heavy DX12 games never power-throttle.
- **Max Power** — Full BIOS wattage limit + uncapped natural boost.
- **Custom Profiles** — Create, name, and pin your own V/F + clock cap + wattage profiles right onto the **Overview → Undervolting** card.

**Built-in Safety Engineering:**
- **Crash-Safe Mid-Game Switching:** Strictly orders Power Limit, Boost Clock Cap, and stepped V/F ramps (`≤30 MHz` under 3D load) and blocks VRAM retraining under load to prevent `DXGI_ERROR_DEVICE_HUNG`.
- **Self-Healing Crash Guard (Windows):** Watches Windows Event Log for TDR (`Event 4101`) & NVIDIA driver resets (`nvlddmkm 14 / 153`) and automatically backs off `-15 MHz`, saving your GPU's verified safe ceiling.
- **30-Second Boot Watchdog & Sleep/Wake Recovery:** Automatically reverts to Stock if a boot fails to stay up 30s, restores profiles after Sleep/Hibernate, and always hands GPU & PC fans cleanly back to BIOS Auto on exit.

### 2. Visual GPU + PC / Case & AIO Fan Control
- Side-by-side **GPU Fan** and **PC & Case Fans** visual curve editors with 1-click **`Auto · Silent · Balanced · Cool`** pills (no extra ON/OFF toggles — clicking `Auto` restores factory BIOS, and picking a preset or dragging a slider activates immediately).
- Click any detected motherboard or AIO header (`Nuvoton`, `IT87`, `NZXT Kraken`, etc.) to **Rename**, switch between **Shared Curve / Own Curve / Fixed %** (ideal for AIO pumps, automatically protected with a `PUMP?` badge), or click **Identify** to spin only that fan to 100% for 4 seconds.
- Live fan speeds appear right on **Overview → Live Fans**.

### 3. Zero-Injection Overlays & Live FPS
- **Windows:** Click-through Hardware-MPO Corner HUD (`F9`) + Full Data Panel (`Alt+E`) powered by official MIT **Intel PresentMon 2.6.1** (ETW — zero hooks, 100% anti-cheat safe), automatic in-game **Profile Benchmark Comparison**, and post-match **Stutter Diagnosis**.
- **Linux:** Native **MangoHud** manager supporting Wayland, X11, and SteamOS/Gamescope with 1-line subtle bar or expanded card presets, automatic `.electron-backup` restore, and 1-click Copy for `gamemoderun mangohud %command%`.

### 4. Driver Overrides, Verified Upscaler Vault & UE4/UE5 `.ini` Manager
- **Windows NVIDIA DRS Engine (`nvapi64.dll`):** 1-click **DLSS 4 Transformer (Preset K)**, **Auto VRR Cap (`Monitor Hz - 3`)**, and Ultra Low Latency + Max Performance.
- **Authenticode-Verified Upscaler Vault (Windows):** Harvests cryptographically signed DLSS/FSR/XeSS DLLs for 1-click single-player upgrades with automatic `.electron-backup`. Anti-cheat multiplayer games are automatically locked **Read-Only** on both Windows and Linux.
- **UE4 / UE5 Config Manager (Windows & Linux Proton):** Discovers `GameUserSettings.ini` (including inside Linux Proton `compatdata`) and applies `Max FPS / Balanced / Best Graphics` with 1-click backup restore.

---

## FAQ & Troubleshooting

### Linux: Why do I need Root / `pkexec` to tune GPUs or PC fans?
Linux kernel `sysfs` (`/sys/class/hwmon`, `/sys/class/drm`) and `libnvidia-ml.so.1` allow any user to **read** live temperatures, clocks, watts, and RPMs without privileges, while **writing** power limits, clocks, or PWM fan speeds requires root. Click **Unlock Tuning (Root)** inside Electron (PolicyKit) or launch with `sudo -E electron`.

### Linux (AMD GPUs): How do I unlock AMD voltage & clock curve tuning?
By default, the Linux `amdgpu` kernel driver locks `pp_od_clk_voltage`. Add `amdgpu.ppfeaturemask=0xffffffff` to your bootloader kernel parameters (GRUB / systemd-boot) and reboot — Electron's **System Health** tab automatically detects when OverDrive is unlocked.

### Linux: No motherboard fans showing up?
Run `sudo sensors-detect` once and load your motherboard Super I/O module (commonly `nct6775` or `it87` via `/etc/modules-load.d/`). AIO coolers like the NZXT Kraken X3 work automatically via the built-in `nzxt-kraken3` kernel driver.

### Windows: Why isn't FPS showing in Battlefield / EA Anti-Cheat games?
Kernel anti-cheats like **EA Javelin (EA Anti-Cheat)** lock down Windows ETW `StartTraceW()` *after* the game starts. Keep **Electron running before launching the game** (enable **Start with Windows** under **Tuning & Fan → Profiles & Watchdog** for zero-UAC silent Admin startup via Task Scheduler).

### Windows: Why does UAC say "Unknown publisher" when building from source?
Open-source binaries aren't EV-signed by default. Run `.\sign-local.ps1` once to create a local trusted `CN=Electron` certificate on your PC so UAC shows a verified blue banner (`Verified publisher: Electron`).

### Is Electron safe with Vanguard, Easy Anti-Cheat, Ricochet, and EA Anti-Cheat?
**Yes.** Electron injects **zero DLLs** into any game process, uses official vendor user-mode APIs (`nvml`, `nvapi64`, `atiadlxx`, Linux kernel `sysfs`), uses read-only PresentMon ETW / standard MangoHud, and locks anti-cheat game directories Read-Only.

---

## License
MIT License — see [LICENSE](LICENSE).
