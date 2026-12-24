# Contributing to Electron

Thanks for helping make **Electron** the lightest, most honest open-source PC gaming & GPU control center on Windows!

## Core Engineering Principles
1. **Real Telemetry Only:** Every number, chart, and toggle must be backed by real hardware telemetry (`nvml.dll`, `nvapi64.dll`, `atiadlxx.dll`, `ControlLib.dll`, Intel PresentMon ETW, Linux `sysfs`/`hwmon`, or real Windows/INI state). No synthetic curves, speculative estimates, or placebo registry tweaks.
2. **Zero FPS Loss:** Keep UI rendering off the GPU (`RenderMode.SoftwareOnly`), preserve DX12 DirectFlip/MPO in overlays, minimize kernel driver IOCTLs while gaming, and never inject DLLs into game processes.
3. **100% Anti-Cheat Safe:** Never hook game processes, never modify files inside anti-cheat-protected multiplayer directories, and keep optional kernel drivers (like WHQL-signed PawnIO for CPU temp) strictly opt-in.

## Local Development Setup
### Prerequisites
- Windows 10/11 (64-bit)
- [.NET 9 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/9.0)

### Build & Run
```powershell
git clone https://github.com/zach850/Electron.git
cd Electron
dotnet build Electron.Windows.csproj -c Release
.\bin\Release\net9.0-windows\Electron.exe
```

## Project Layout
- `App.xaml.cs` — Single-instance wake IPC, tray icon, sleep/wake recovery, telemetry loop
- `MainWindow.xaml` / `.cs` — 6-tab WPF control center (SoftwareOnly rendering)
- `Windows/CornerHudWindow.*` — Hardware-MPO zero-DirectFlip-penalty corner HUD (`F9`)
- `Windows/InGameOverlayWindow.*` — Full in-game telemetry & quick profile panel (`Alt+E`)
- `Services/NvmlService.cs` — Direct NVIDIA R555+ NVML tuning, crash-safe stepped V/F transitions, fan curve
- `Services/NvApiService.cs` & `NvidiaDrsService.cs` — Live GPU mV/Hotspot + DLSS 4 Preset K & VRR cap overrides
- `Services/GpuVendorBackends.cs` — AMD Radeon (ADL2 / OverDrive 8) & Intel Arc (IGCL) backends
- `Services/GpuStressService.cs` — Native Direct3D 11 HLSL (`cs_5_0`) compute checksum verifier
- `Services/FpsMonitorService.cs` — MIT Intel PresentMon ETW FPS, 1% Low, GPUBusy/CPUBusy, & stutter classifier
- `Services/AdaptiveCrashGuardService.cs` — Real-time Windows TDR / `nvlddmkm` self-healing backoff guard
- `Services/ProfileBenchmarkService.cs` — Automatic in-game profile comparison

## Hardware Testing Welcome!
NVIDIA RTX 30-series has been extensively live-tested. PRs with real-world test reports or tuning improvements on **RTX 40/50-series**, **AMD Radeon RX 6000/7000/9000**, and **Intel Arc** GPUs are especially welcome!
