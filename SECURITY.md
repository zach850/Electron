# Security & Anti-Cheat Policy

## Anti-Cheat Safety Architecture
Electron is engineered from the ground up to remain **100% safe with modern kernel anti-cheats** (Vanguard, Easy Anti-Cheat, BattlEye, Ricochet, EA Javelin):

- **Zero DLL Injection:** Electron never injects code into, hooks, or modifies memory of any game process.
- **Official User-Mode Vendor APIs:** GPU control uses official NVIDIA NVML (`nvml.dll` / `libnvidia-ml.so.1`), NVIDIA NVAPI DRS (`nvapi64.dll`), AMD ADL2 (`atiadlxx.dll`), and Linux kernel `sysfs` (`/sys/class/drm`, `/sys/class/hwmon`).
- **Read-Only Telemetry & Overlays:** Live FPS uses Electron's built-in read-only Windows Kernel ETW session or standard **MangoHud** on Linux.
- **Protected Game Folders:** Anti-cheat game installations are automatically locked **Read-Only** in the Upscaler Manager.
- **Strict Driverless Default (Windows):** No kernel drivers are installed by default. Optional CPU Package Temp and motherboard Super I/O fan control use official Microsoft WHQL-signed **PawnIO** only when explicitly opted in by the user.

## Code Signing & Privacy Policy
- **Build Provenance:** All official Windows, Linux, and Decky release binaries are built automatically from tagged commits on GitHub-hosted Actions runners (`.github/workflows/release.yml`) and published with `SHA256SUMS.txt` checksums. Local developer builds are never distributed as official releases.
- **Team Roles:** Maintained, reviewed, and approved for release by `@zach850` (GitHub 2FA enforced).
- **Privacy & Telemetry:** Electron collects **zero telemetry, analytics, or personal data**. Network calls are strictly limited to optional user-initiated or background release update checks against `github.com/zach850/Electron`.

## Reporting a Vulnerability
If you discover a security issue (for example, privilege escalation in `install.ps1`/`install.sh`, unsafe elevation, or file handling bugs), please open a private security advisory on GitHub (**Security → Advisories → Report a vulnerability**) rather than posting exploit details publicly.
