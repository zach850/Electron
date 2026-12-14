# Security & Anti-Cheat Policy

## Anti-Cheat Safety Architecture
Electron is engineered from the ground up to remain **100% safe with modern kernel anti-cheats** (Vanguard, Easy Anti-Cheat, BattlEye, Ricochet, EA Javelin):

- **Zero DLL Injection:** Electron never injects code into, hooks, or modifies memory of any game process.
- **Official User-Mode Vendor APIs:** GPU control uses official NVIDIA NVML (`nvml.dll` / `libnvidia-ml.so.1`), NVIDIA NVAPI DRS (`nvapi64.dll`), AMD ADL2 (`atiadlxx.dll`), and Linux kernel `sysfs` (`/sys/class/drm`, `/sys/class/hwmon`).
- **Read-Only Telemetry & Overlays:** Live FPS uses official MIT **Intel PresentMon** (Windows ETW) or standard **MangoHud** (Linux Vulkan/OpenGL layer).
- **Protected Game Folders:** Anti-cheat game installations are automatically locked **Read-Only** in the Upscaler Manager.
- **Strict Driverless Default (Windows):** No kernel drivers are installed by default. Optional CPU Package Temp and motherboard Super I/O fan control use official Microsoft WHQL-signed **PawnIO** only when explicitly opted in by the user.

## Reporting a Vulnerability
If you discover a security issue (for example, privilege escalation in `install.ps1`/`install.sh`, unsafe elevation, or file handling bugs), please open a private security advisory on GitHub (**Security → Advisories → Report a vulnerability**) rather than posting exploit details publicly.
