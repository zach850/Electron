# ⚡ Electron — Ultra-Lightweight Native PC Gaming & GPU Control Center

**Electron** is an open-source, native **Windows (C# / .NET 9 WPF)** & **Linux (C# / .NET 9 Avalonia)** GPU tuning, fan control, telemetry, and gaming utility built to replace **MSI Afterburner + RTSS + FanControl + DLSS Swapper + NVIDIA Profile Inspector** in one fast, clean, anti-cheat-safe app — with **zero Chromium bloat** and **zero DLL injection**.

> **Measured real-world footprint:** `~2.3 MB` portable download · **`0.00%` CPU** idle · **`0%` GPU / `0 MB` VRAM** (`SoftwareOnly` WPF) · `~25 MB` RAM in system tray.

---

## Quick Download & Install

### Windows — One-Line PowerShell Installer (Recommended)
Open **PowerShell** and paste:
```powershell
irm https://raw.githubusercontent.com/zach850/Electron/main/install.ps1 | iex
```
This automatically:
1. Checks for (and installs via `winget` if needed) the **.NET 9 Windows Desktop Runtime (x64)**.
2. Downloads the latest signed portable release from GitHub Releases.
3. Installs to `%LocalAppData%\Electron`, adds a **Start Menu shortcut** (pin to Taskbar anytime), and launches **Electron**.

*(To uninstall anytime, download [install.ps1](install.ps1) and run `.\install.ps1 -Uninstall`, or delete `%LocalAppData%\Electron`.)*

---

### Linux (x64) — One-Line Installer (Ubuntu, Arch, Fedora, Bazzite, SteamOS, Pop!_OS)
Self-contained binary — **no `.NET` runtime install required**:
```bash
curl -fsSL https://raw.githubusercontent.com/zach850/Electron/main/install.sh | bash
```
- **GPU Support:** Native `libnvidia-ml.so.1` (NVIDIA undervolt/power/clock/fan) AND native `/sys/class/drm` + `hwmon` (AMD Radeon & Intel Arc).
- **PC & AIO Fans:** Native Linux `/sys/class/hwmon` (`nct6775`, `it87`, `asus-ec-sensors`, `nzxt-kraken3`, `corsaircpro`, etc.) — **zero extra kernel drivers required**, auto-restores BIOS Auto on exit.
- **In-Game Overlay:** Built-in **MangoHud** preset manager (`~/.config/MangoHud/MangoHud.conf` with 1-click backup/restore + Steam launch option copy).
- **Games & Health:** Scans Steam, Flatpak Steam, Heroic, and Proton Unreal Engine `.ini` configs, plus real Linux gaming checks (`vm.max_map_count`, CPU governor, GameMode, MangoHud, AMD overdrive).
- **Unlock Tuning:** Launch normally for read-only telemetry, then click **Unlock Tuning (Root)** inside the app (PolicyKit `pkexec`), or run `sudo -E electron`.
- **Uninstall:** `curl -fsSL https://raw.githubusercontent.com/zach850/Electron/main/install.sh | bash -s -- --uninstall`

To build the Linux version from source:
```bash
git clone https://github.com/zach850/Electron.git
cd Electron
dotnet publish Electron.Linux/Electron.Linux.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -o dist/linux
./dist/linux/Electron
```

---

### Windows — Manual Portable ZIP Download
1. Go to the [**Latest GitHub Release**](https://github.com/zach850/Electron/releases/latest).
2. Download **`Electron-v1.0.0-Portable-win-x64.zip`** (~2.3 MB).
   - *Requires [.NET 9 Windows Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/9.0) — most Windows 11 dev/gaming PCs already have it; or grab the Standalone `.exe` when available.*
3. Right-click the ZIP → **Extract All...** to a folder like `C:\Tools\Electron\`.
4. Double-click **`Electron.exe`** and accept the one-time Administrator (UAC) prompt (required by NVIDIA/AMD drivers to adjust GPU clocks, power limits, fans, and ETW FPS capture).
5. *(Optional)* Right-click **Electron** in the Start Menu or Taskbar → **Pin to taskbar**. Re-opening Electron from a pinned taskbar icon wakes the tray instance with **zero extra UAC prompts**.

---

### Option 3: Build From Source
Requires the [.NET 9 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/9.0) on Windows 10/11 (x64):
```powershell
git clone https://github.com/zach850/Electron.git
cd Electron
dotnet build ElectronNative.csproj -c Release
.\bin\Release\net9.0-windows\Electron.exe
```
To build release packages locally:
```powershell
.\build-release.ps1                    # Portable win-x64 ZIP (~2.3 MB)
.\build-release.ps1 -IncludeStandalone # Also builds zero-prerequisite single-file EXE
```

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

### 1. Unified 4-Profile GPU Undervolting & Power Control
Every screen in Electron (**Overview**, **Undervolt & Fan**, **`Alt+E` Overlay**, **Game Profiles**, and **System Tray**) shares one clean, honest set of 4 hardware profiles:
- **Stock** — Factory default power, boost curve, and auto fans.
- **Quiet** — Undervolts the V/F curve and caps peak boost for lowest heat & fan noise without power-limit stutter.
- **Balanced** — Daily-driver undervolt with **full BIOS power headroom** unlocked so heavy DX12 games never power-throttle clocks.
- **Max Power** — Full BIOS wattage limit + uncapped natural boost + High Performance Windows power plan.

**Built-in Safety Engineering:**
- **Crash-Safe Mid-Game Switching:** Strictly orders Power Limit, Boost Clock Cap, and stepped V/F transitions (`≤30 MHz` ramps under 3D load) and blocks GDDR6 VRAM retraining while a game is active — preventing `DXGI_ERROR_DEVICE_HUNG` crashes when changing profiles mid-match.
- **D3D11 Compute Stability Verification:** Built-in zero-dependency Direct3D 11 HLSL (`cs_5_0`) compute shader stress verifier with deterministic checksum validation + Before/After proof card (Watts, mV, °C, Hotspot, Sustained MHz).
- **Self-Healing Crash Guard:** Real-time Windows Event Log watcher for Display TDR (`Event 4101`) & NVIDIA driver faults (`nvlddmkm 14 / 153`) that automatically backs off by `-15 MHz` and saves your GPU's verified safe ceiling.
- **30-Second Boot Watchdog & Sleep/Wake Recovery:** Automatically reverts to Stock if Windows fails to stay up 30s after startup apply, restores active profiles cleanly after Sleep/Hibernate, and resets Stock cleanly on exit when Startup Auto-Apply is off.

### 2. Hardware-MPO Corner HUD (`F9`) & Full In-Game Overlay (`Alt+E`)
- **Zero-DirectFlip-Penalty Corner HUD (`F9`):** Uses a native Win11 DWM-rounded non-layered window (`WM_NCHITTEST` click-through, no WPF `AllowsTransparency` software alpha blitting) so Windows 11 Hardware **Multi-Plane Overlay (MPO)** composites it without breaking DX12 Independent Flip.
- **Clean Desktop Behavior:** Excludes desktop browsers/chat/IDEs (`Code.exe`, `Discord.exe`, Chrome/Brave/Edge, Steam) so FPS only appears when a real 3D game is rendering.
- **Live FPS, 1% Low & Bottleneck Math:** Powered by official MIT **Intel PresentMon 2.6.1** (1-click in-app install, zero DLL injection). Compares live `GPUBusy` vs `FrameTime` (`ms`) to diagnose **GPU-Bound**, **CPU-Bound**, or **VRAM-Capped** states and project realistic per-profile FPS.

### 3. Automatic In-Game Profile Comparison & Post-Match Stutter Report
- Automatically accumulates live Avg FPS, 1% Low, Watts, Temp, Clock MHz, and Voltage (mV) per profile while you play (`≥45%` GPU load to ignore menus/loading screens) and compares them side-by-side (`vs Stock`) — plus a manual **15s Snapshot** button for controlled Firing Range tests.
- Automatically classifies every frametime hitch (`≥25 ms` & `≥2.2×` rolling average) as **CPU/Shader**, **GPU Load**, or **VRAM Pressure** in your post-match session history (with CSV export).

### 4. Driver Overrides, Authenticode Upscaler Vault & UE4/UE5 `.ini` Manager
- **Built-In NVIDIA Profile Inspector (`nvapi64.dll` DRS):** 1-click **DLSS 4 Transformer (Preset K)** override, **Auto VRR Cap (`Monitor Hz - 3`)**, Ultra Low Latency, and Prefer Maximum Performance.
- **Authenticode-Verified Upscaler Vault:** Automatically harvests cryptographically signed NVIDIA/AMD/Intel DLSS, FSR, and XeSS DLLs from your library (rejecting unsigned binaries) for 1-click upgrades on single-player titles with automatic `.electron-backup`. Anti-cheat multiplayer games are automatically locked **Read-Only**.
- **UE4 / UE5 Config Manager:** Discovers `GameUserSettings.ini` files and applies tuned presets with 1-click backup/restore.

### 5. Optional CPU Package Temperature (Strictly Driverless by Default)
- **Default:** 0 kernel drivers (reads live CPU load & Win32 `CallNtPowerInformation` GHz natively).
- **Opt-In:** 1-click install of official Microsoft WHQL-signed [**PawnIO**](https://pawnio.eu/) (`winget install namazso.PawnIO`) for real Intel & AMD CPU Package Temperature (throttled to 10s while gaming and 0 reads in tray so game threads aren't interrupted).

---

## Hardware Support

| Vendor | Telemetry | Undervolt / Power / Fan | Driver Overrides | Status |
|---|---|---|---|---|
| **NVIDIA RTX 20 / 30 / 40 / 50** | NVML + NVAPI (`mV`, Hotspot) | Direct R555+ NVML V/F, Cap, Power, Fan | DRS (DLSS 4, VRR Cap) | **Battle-Tested** |
| **AMD Radeon RX 6000 / 7000+** | ADL2 + PMLog | OverDrive 8 (`-mV`, Cap, Power, Fan) | — | Implemented (testers welcome!) |
| **Intel Arc** | IGCL (`ControlLib.dll`) | Detection & Telemetry | — | Early support |

---

## Default Hotkeys
- **`F9`** — Toggle click-through Hardware-MPO Corner HUD
- **`Alt + E`** — Toggle Full In-Game Overlay (live charts, quick profile switcher, 15s snapshot)
- *(Customizable on the **Overlay & FPS** tab, with presets for `F9/F10` and `Alt+R/Alt+Z`.)*

---

## FAQ & Troubleshooting

### Why isn't FPS showing in Battlefield / EA Anti-Cheat games?
Kernel anti-cheats like **EA Javelin (EA Anti-Cheat)** lock down Windows ETW `StartTraceW()` *after* the game starts.
- **Fix:** Keep **Electron running before launching the game** (enable **Launch with Windows** on the **Undervolt & Fan** tab for zero-UAC silent Admin startup via Windows Task Scheduler). PresentMon establishes its `0.02% CPU` ETW session at boot before any anti-cheat loads.

### Why does Windows UAC say "Unknown publisher" when I build from source?
Open-source binaries aren't EV-signed by default. If you want Windows UAC to show a verified blue banner (`Verified publisher: Electron`) on your own PC, run the included helper once:
```powershell
.\sign-local.ps1
```
This creates a local self-signed `CN=Electron` certificate on your machine and signs your local `Electron.exe`.

### Is Electron safe with Vanguard, Easy Anti-Cheat, Ricochet, and EA Anti-Cheat?
**Yes.** Electron injects **zero DLLs** into any game process, uses official vendor user-mode APIs (`nvml.dll`, `nvapi64.dll`, `atiadlxx.dll`), uses MIT Intel PresentMon ETW (read-only Windows trace), and automatically locks anti-cheat game folders as Read-Only in the Upscaler Manager.

---

## License
MIT License — see [LICENSE](LICENSE).
