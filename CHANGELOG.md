# Changelog

All notable releases of **Electron** are documented here.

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
