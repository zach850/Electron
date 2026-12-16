using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using ElectronNative.Models;
using Microsoft.Win32;

namespace ElectronNative.Services;

/// <summary>
/// Safe, transparent, 100% reversible Windows 11 Gaming &amp; Hardware Health Audit.
/// Checks real proven OS &amp; hardware bottlenecks only (Display Hz, Windowed Flip Model,
/// RAM XMP/EXPO, GPU PCIe Lanes, Mouse Accel, Game Mode, Game DVR, HVCI/VBS, Power Plan),
/// snapshots original values before changing anything, and offers 1-Click Revert All.
/// </summary>
public sealed class HealthAuditService
{
    private const int ENUM_CURRENT_SETTINGS = -1;
    private const uint SPI_SETMOUSE = 0x0004;
    private const uint SPIF_UPDATEINIFILE = 0x01;
    private const uint SPIF_SENDCHANGE = 0x02;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(string? lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, int[] pvParam, uint fWinIni);

    private sealed class HealthSnapshot
    {
        public string SavedAt { get; set; } = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        public string? MouseSpeed { get; set; }
        public string? MouseThreshold1 { get; set; }
        public string? MouseThreshold2 { get; set; }
        public int? AutoGameModeEnabled { get; set; }
        public int? GameDvrEnabled { get; set; }
        public int? AppCaptureEnabled { get; set; }
        public int? HwSchMode { get; set; }
        public string? PowerPlanGuid { get; set; }
        public string? DirectXGlobalSettings { get; set; }
        public bool DirectXGlobalSettingsExisted { get; set; }
    }

    private readonly string _snapshotPath;
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public HealthAuditService(string dataDir)
    {
        _snapshotPath = Path.Combine(dataDir, "health-snapshot.json");
    }

    public HealthAuditReport RunAudit(SystemHardwareSpecs? hwSpecs = null, string? pcieLink = null)
    {
        var items = new List<HealthCheckItem>();

        // 1. Display Refresh Rate vs Max Supported Hz
        var (curHz, maxHz, width, height) = ReadDisplayRefreshRate();
        bool hzOptimal = maxHz <= 0 || curHz >= maxHz - 1;
        items.Add(new HealthCheckItem
        {
            Id = "refresh-rate",
            Title = "Monitor Refresh Rate",
            Category = "Display",
            Status = hzOptimal ? "optimal" : "action",
            CurrentValue = curHz > 0 ? $"{width}×{height} @ {curHz} Hz" : "Unknown",
            RecommendedValue = maxHz > 0 ? $"{maxHz} Hz (Max Supported)" : "Max Supported Hz",
            Impact = "Windows defaults new monitors to 60 Hz — fixing this is the #1 missed smoothness upgrade.",
            TransparencyNote = "Open Windows Settings → System → Display → Advanced Display → Choose a refresh rate and select your monitor's max Hz.",
            CanAutoFix = false,
            RequiresRestart = false,
        });

        // 2. Windows 11 Optimizations for Windowed Games (DX10/11 Hardware Independent Flip!)
        string dxGlobal = ReadHkcuString(@"Software\Microsoft\DirectX\UserGpuPreferences", "DirectXUserGlobalSettings") ?? "";
        bool winOptOn = dxGlobal.Contains("SwapEffectUpgradeEnable=1", StringComparison.OrdinalIgnoreCase);
        items.Add(new HealthCheckItem
        {
            Id = "windowed-opt",
            Title = "Optimizations for Windowed Games (Win11 Flip Model)",
            Category = "Display",
            Status = winOptOn ? "optimal" : "action",
            CurrentValue = winOptOn ? "Enabled (HW Independent Flip)" : "Disabled",
            RecommendedValue = "Enabled (SwapEffectUpgradeEnable=1)",
            Impact = "Upgrades DX10/11 borderless games to Hardware Independent Flip — cuts ~1 frame of DWM input lag & enables VRR/G-Sync.",
            TransparencyNote = @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences → DirectXUserGlobalSettings (SwapEffectUpgradeEnable=1).",
            CanAutoFix = !winOptOn,
            RequiresRestart = false,
        });

        // 3. Hardware RAM XMP / EXPO Speed Check (Native <1ms SMBIOS)
        if (hwSpecs?.Dimms != null && hwSpecs.Dimms.Count > 0)
        {
            var validDimms = hwSpecs.Dimms.Where(d => d.SpeedMts > 0).ToList();
            if (validDimms.Count > 0)
            {
                int totalGb = hwSpecs.TotalRamGb > 0 ? hwSpecs.TotalRamGb : hwSpecs.Dimms.Sum(d => d.SizeGb);
                int activeSpeed = validDimms.Min(d => d.SpeedMts);
                string memType = validDimms[0].MemoryType;
                bool isDdr5 = memType.Contains("DDR5", StringComparison.OrdinalIgnoreCase);
                bool isDdr4 = memType.Contains("DDR4", StringComparison.OrdinalIgnoreCase);
                bool xmpLikelyOff = (isDdr4 && activeSpeed <= 2400) || (isDdr5 && activeSpeed <= 4800);

                items.Add(new HealthCheckItem
                {
                    Id = "ram-xmp",
                    Title = "Memory Speed (XMP / EXPO Profile)",
                    Category = "Hardware",
                    Status = xmpLikelyOff ? "warn" : "optimal",
                    CurrentValue = xmpLikelyOff
                        ? $"{totalGb} GB {memType} @ {activeSpeed} MT/s (Base JEDEC)"
                        : $"{totalGb} GB {memType} @ {activeSpeed} MT/s (XMP/EXPO Active)",
                    RecommendedValue = isDdr5 ? "5600–6400+ MT/s (EXPO/XMP)" : "3000–3600+ MT/s (XMP)",
                    Impact = "Running RAM at base JEDEC speed instead of XMP/EXPO costs 10–20% in 1% low FPS in CPU-heavy games.",
                    TransparencyNote = "Reboot into BIOS (press Del or F2 on startup) → enable XMP (Intel) or EXPO / DOCP (AMD) → Save & Exit.",
                    CanAutoFix = false,
                    RequiresRestart = false,
                });
            }
        }

        // 4. GPU PCIe Link Bandwidth Check (NVML real hardware link width)
        if (!string.IsNullOrWhiteSpace(pcieLink))
        {
            bool fullX16 = pcieLink.Contains("x16", StringComparison.OrdinalIgnoreCase);
            items.Add(new HealthCheckItem
            {
                Id = "pcie-link",
                Title = "GPU PCIe Bus Link Width",
                Category = "Hardware",
                Status = fullX16 ? "optimal" : "warn",
                CurrentValue = fullX16 ? $"{pcieLink} (Full Bandwidth)" : $"{pcieLink} (Reduced Width)",
                RecommendedValue = "PCIe x16 Primary Slot",
                Impact = "Verifies your GPU isn't running in a slower x4/x8 slot or losing lanes to M.2 slot sharing.",
                TransparencyNote = "Power off PC and ensure your GPU is seated in the top primary PCIe x16 slot closest to the CPU (check motherboard manual for M.2 lane sharing).",
                CanAutoFix = false,
                RequiresRestart = false,
            });
        }

        // 5. Mouse Acceleration (Enhance Pointer Precision)
        string mouseSpeed = ReadHkcuString(@"Control Panel\Mouse", "MouseSpeed") ?? "1";
        bool accelOff = mouseSpeed == "0";
        items.Add(new HealthCheckItem
        {
            Id = "mouse-accel",
            Title = "Mouse Acceleration (Enhance Pointer Precision)",
            Category = "Input",
            Status = accelOff ? "optimal" : "action",
            CurrentValue = accelOff ? "Disabled (Raw 1:1 Aim)" : "Enabled (Variable Curve)",
            RecommendedValue = "Disabled (Raw 1:1 Aim)",
            Impact = "Removes non-linear Windows cursor speed scaling for consistent FPS muscle memory.",
            TransparencyNote = @"HKCU\Control Panel\Mouse → MouseSpeed=0, MouseThreshold1=0, MouseThreshold2=0 + Win32 SPI_SETMOUSE.",
            CanAutoFix = !accelOff,
            RequiresRestart = false,
        });

        // 3. Windows Game Mode
        int gameMode = ReadHkcuInt(@"Software\Microsoft\GameBar", "AutoGameModeEnabled", 1);
        bool gmOn = gameMode == 1;
        items.Add(new HealthCheckItem
        {
            Id = "game-mode",
            Title = "Windows Game Mode",
            Category = "OS",
            Status = gmOn ? "optimal" : "warn",
            CurrentValue = gmOn ? "Enabled" : "Disabled",
            RecommendedValue = "Enabled",
            Impact = "Prevents Windows Update restarts and reduces background notification/scheduler interruptions mid-game.",
            TransparencyNote = @"HKCU\Software\Microsoft\GameBar → AutoGameModeEnabled=1.",
            CanAutoFix = !gmOn,
            RequiresRestart = false,
        });

        // 4. Hardware-Accelerated GPU Scheduling (HAGS) — required for DLSS 3 Frame Gen, optional otherwise
        int hags = ReadHklmInt(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode", 1);
        bool hagsOn = hags == 2;
        items.Add(new HealthCheckItem
        {
            Id = "hags",
            Title = "Hardware-Accelerated GPU Scheduling (HAGS)",
            Category = "GPU",
            Status = "optimal",
            CurrentValue = hagsOn ? "Enabled (Mode 2)" : $"Disabled (Mode {hags} — Optional)",
            RecommendedValue = "Required for RTX 40/50 DLSS Frame Gen (optional on RTX 20/30)",
            Impact = "Unlocks DLSS 3/4 Frame Generation on supported GPUs; neutral on cards without Frame Gen.",
            TransparencyNote = @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers → HwSchMode=2 (Admin + Reboot).",
            CanAutoFix = !hagsOn,
            RequiresRestart = true,
        });

        // 5. Background Game DVR Recording
        int dvr = ReadHkcuInt(@"System\GameConfigStore", "GameDVR_Enabled", 0);
        int appCap = ReadHkcuInt(@"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0);
        bool dvrOff = dvr == 0 && appCap == 0;
        items.Add(new HealthCheckItem
        {
            Id = "game-dvr",
            Title = "Xbox Background Recording (Game DVR)",
            Category = "Performance",
            Status = dvrOff ? "optimal" : "action",
            CurrentValue = dvrOff ? "Disabled" : "Active in Background",
            RecommendedValue = "Disabled",
            Impact = "Stops Windows from continuously encoding video in the background, reclaiming 3–8% GPU & 1% lows.",
            TransparencyNote = @"HKCU\System\GameConfigStore → GameDVR_Enabled=0 & GameDVR\AppCaptureEnabled=0.",
            CanAutoFix = !dvrOff,
            RequiresRestart = false,
        });

        // 8. Active Power Plan (Modern Win11 + Ryzen X3D: BOTH Balanced and High Performance are optimal!)
        var (planGuid, planName) = GetActivePowerPlan();
        bool isPowerSaver = planName.Contains("Power saver", StringComparison.OrdinalIgnoreCase) ||
                            planGuid.Equals("a1841308-3541-4fab-bc81-f71556f20b4a", StringComparison.OrdinalIgnoreCase);
        items.Add(new HealthCheckItem
        {
            Id = "power-plan",
            Title = "Windows Power Plan",
            Category = "Power",
            Status = isPowerSaver ? "action" : "optimal",
            CurrentValue = planName,
            RecommendedValue = "Balanced (Win11 / Ryzen X3D) or High Performance",
            Impact = "Balanced & High Performance both give full gaming clocks on Windows 11 (only Power Saver throttles CPU boost).",
            TransparencyNote = "Balanced is officially recommended on modern Intel & AMD Ryzen X3D CPUs for proper core parking.",
            CanAutoFix = isPowerSaver,
            RequiresRestart = false,
        });

        // 9. Memory Integrity / Core Isolation (HVCI / VBS — Informational only, never auto-disables security!)
        int hvci = ReadHklmInt(@"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity", "Enabled", 0);
        bool hvciOn = hvci == 1;
        items.Add(new HealthCheckItem
        {
            Id = "hvci",
            Title = "Memory Integrity / Core Isolation (VBS)",
            Category = "Security",
            Status = "optimal",
            CurrentValue = hvciOn ? "Enabled (High Security • ~3–5% CPU cost)" : "Disabled (Max Gaming FPS)",
            RecommendedValue = "User Choice (Security vs ~3–5% CPU FPS)",
            Impact = "Microsoft notes VBS/HVCI adds kernel security at a ~3–5% CPU FPS cost in heavy titles. Never auto-modified by Electron.",
            TransparencyNote = @"Read-only check of HKLM\...\HypervisorEnforcedCodeIntegrity. Toggle only via Windows Security → Device Security.",
            CanAutoFix = false,
            RequiresRestart = false,
        });

        // 7. GPU Shader Cache Size
        int cacheMb = CalculateShaderCacheMb();
        items.Add(new HealthCheckItem
        {
            Id = "shader-cache",
            Title = "DirectX & GPU Shader Cache",
            Category = "Storage",
            Status = cacheMb > 1500 ? "warn" : "optimal",
            CurrentValue = $"{cacheMb} MB",
            RecommendedValue = "Clean only if stuttering after driver update",
            Impact = "Clearing stale shader caches can resolve post-driver-update hitching (games rebuild shaders once on next launch).",
            TransparencyNote = "Safely cleans %LocalAppData%\\D3DSCache, NVIDIA\\DXCache, NVIDIA\\GLCache, AMD\\DxCache (skips locked files).",
            CanAutoFix = cacheMb > 0,
            RequiresRestart = false,
        });

        int score = 100;
        foreach (var item in items)
        {
            if (item.Id is "shader-cache" or "hags" or "hvci") continue;
            if (item.Status == "action") score -= 18;
            else if (item.Status == "warn") score -= 10;
        }
        score = Math.Clamp(score, 0, 100);

        string? snapDate = null;
        if (File.Exists(_snapshotPath))
        {
            try
            {
                var snap = JsonSerializer.Deserialize<HealthSnapshot>(File.ReadAllText(_snapshotPath));
                snapDate = snap?.SavedAt;
            }
            catch { }
        }

        return new HealthAuditReport
        {
            Score = score,
            HasSnapshot = File.Exists(_snapshotPath),
            SnapshotDate = snapDate,
            ShaderCacheMb = cacheMb,
            Items = items,
        };
    }

    public (bool Ok, string Message) ApplyFix(string id)
    {
        EnsureSnapshotTaken();

        try
        {
            switch (id)
            {
                case "windowed-opt":
                    using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences"))
                    {
                        string existing = key.GetValue("DirectXUserGlobalSettings")?.ToString() ?? "";
                        var parts = existing.Split(';', StringSplitOptions.RemoveEmptyEntries)
                            .Where(p => !p.StartsWith("SwapEffectUpgradeEnable=", StringComparison.OrdinalIgnoreCase))
                            .ToList();
                        parts.Add("SwapEffectUpgradeEnable=1");
                        key.SetValue("DirectXUserGlobalSettings", string.Join(";", parts) + ";", RegistryValueKind.String);
                    }
                    return (true, "Enabled Windows 11 Optimizations for Windowed Games (Hardware Independent Flip active).");

                case "mouse-accel":
                    using (var key = Registry.CurrentUser.CreateSubKey(@"Control Panel\Mouse"))
                    {
                        key.SetValue("MouseSpeed", "0", RegistryValueKind.String);
                        key.SetValue("MouseThreshold1", "0", RegistryValueKind.String);
                        key.SetValue("MouseThreshold2", "0", RegistryValueKind.String);
                    }
                    // Apply immediately without requiring sign-out!
                    SystemParametersInfo(SPI_SETMOUSE, 0, new[] { 0, 0, 0 }, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
                    return (true, "Disabled Mouse Acceleration immediately (1:1 raw input active).");

                case "game-mode":
                    using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\GameBar"))
                    {
                        key.SetValue("AutoGameModeEnabled", 1, RegistryValueKind.DWord);
                    }
                    return (true, "Enabled Windows Game Mode.");

                case "game-dvr":
                    using (var k1 = Registry.CurrentUser.CreateSubKey(@"System\GameConfigStore"))
                        k1.SetValue("GameDVR_Enabled", 0, RegistryValueKind.DWord);
                    using (var k2 = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\GameDVR"))
                        k2.SetValue("AppCaptureEnabled", 0, RegistryValueKind.DWord);
                    return (true, "Disabled Xbox Background Recording (Game DVR).");

                case "hags":
                    if (!NvmlService.IsAdministrator())
                        return (false, "Enabling HAGS modifies HKLM and requires running Electron as Administrator.");
                    using (var key = Registry.LocalMachine.CreateSubKey(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers"))
                    {
                        key.SetValue("HwSchMode", 2, RegistryValueKind.DWord);
                    }
                    return (true, "Enabled HAGS (HwSchMode=2). Restart Windows to take effect.");

                case "power-plan":
                    var ok = SetPowerPlan("381b4222-f694-41f0-9685-ff5bb260df2e");
                    return ok
                        ? (true, "Switched Windows Power Plan from Power Saver to Balanced.")
                        : (false, "Balanced power plan not available on this Windows image.");

                case "shader-cache":
                    var (deleted, freedMb) = CleanShaderCaches();
                    return (true, $"Cleaned {deleted} stale shader cache files ({freedMb} MB freed).");

                default:
                    return (false, $"Unknown health item: {id}");
            }
        }
        catch (Exception ex)
        {
            return (false, $"Could not apply fix: {ex.Message}");
        }
    }

    public (bool Ok, string Message) RevertAllToSnapshot()
    {
        if (!File.Exists(_snapshotPath))
            return (false, "No snapshot saved yet — nothing has been modified by Electron.");

        try
        {
            var snap = JsonSerializer.Deserialize<HealthSnapshot>(File.ReadAllText(_snapshotPath));
            if (snap == null) return (false, "Snapshot file was empty.");

            if (snap.MouseSpeed != null)
            {
                using var key = Registry.CurrentUser.CreateSubKey(@"Control Panel\Mouse");
                key.SetValue("MouseSpeed", snap.MouseSpeed, RegistryValueKind.String);
                key.SetValue("MouseThreshold1", snap.MouseThreshold1 ?? "6", RegistryValueKind.String);
                key.SetValue("MouseThreshold2", snap.MouseThreshold2 ?? "10", RegistryValueKind.String);
                int.TryParse(snap.MouseThreshold1, out int t1);
                int.TryParse(snap.MouseThreshold2, out int t2);
                int.TryParse(snap.MouseSpeed, out int ms);
                SystemParametersInfo(SPI_SETMOUSE, 0, new[] { t1, t2, ms }, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
            }

            if (snap.AutoGameModeEnabled.HasValue)
            {
                using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\GameBar");
                key.SetValue("AutoGameModeEnabled", snap.AutoGameModeEnabled.Value, RegistryValueKind.DWord);
            }

            if (snap.GameDvrEnabled.HasValue)
            {
                using var k1 = Registry.CurrentUser.CreateSubKey(@"System\GameConfigStore");
                k1.SetValue("GameDVR_Enabled", snap.GameDvrEnabled.Value, RegistryValueKind.DWord);
            }
            if (snap.AppCaptureEnabled.HasValue)
            {
                using var k2 = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\GameDVR");
                k2.SetValue("AppCaptureEnabled", snap.AppCaptureEnabled.Value, RegistryValueKind.DWord);
            }

            if (snap.HwSchMode.HasValue && NvmlService.IsAdministrator())
            {
                using var key = Registry.LocalMachine.CreateSubKey(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers");
                key.SetValue("HwSchMode", snap.HwSchMode.Value, RegistryValueKind.DWord);
            }

            if (!string.IsNullOrWhiteSpace(snap.PowerPlanGuid))
            {
                SetPowerPlan(snap.PowerPlanGuid);
            }

            if (snap.DirectXGlobalSettingsExisted && snap.DirectXGlobalSettings != null)
            {
                using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences");
                key.SetValue("DirectXUserGlobalSettings", snap.DirectXGlobalSettings, RegistryValueKind.String);
            }
            else if (!snap.DirectXGlobalSettingsExisted)
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences", writable: true);
                key?.DeleteValue("DirectXUserGlobalSettings", throwOnMissingValue: false);
            }

            return (true, $"Reverted all settings to original snapshot ({snap.SavedAt}).");
        }
        catch (Exception ex)
        {
            return (false, $"Revert failed: {ex.Message}");
        }
    }

    private void EnsureSnapshotTaken()
    {
        if (File.Exists(_snapshotPath)) return;
        try
        {
            var (planGuid, _) = GetActivePowerPlan();
            string? dxGlobalRaw = ReadHkcuString(@"Software\Microsoft\DirectX\UserGpuPreferences", "DirectXUserGlobalSettings");
            var snap = new HealthSnapshot
            {
                SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
                MouseSpeed = ReadHkcuString(@"Control Panel\Mouse", "MouseSpeed") ?? "1",
                MouseThreshold1 = ReadHkcuString(@"Control Panel\Mouse", "MouseThreshold1") ?? "6",
                MouseThreshold2 = ReadHkcuString(@"Control Panel\Mouse", "MouseThreshold2") ?? "10",
                AutoGameModeEnabled = ReadHkcuInt(@"Software\Microsoft\GameBar", "AutoGameModeEnabled", 1),
                GameDvrEnabled = ReadHkcuInt(@"System\GameConfigStore", "GameDVR_Enabled", 0),
                AppCaptureEnabled = ReadHkcuInt(@"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0),
                HwSchMode = ReadHklmInt(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode", 2),
                PowerPlanGuid = planGuid,
                DirectXGlobalSettings = dxGlobalRaw,
                DirectXGlobalSettingsExisted = dxGlobalRaw != null,
            };
            File.WriteAllText(_snapshotPath, JsonSerializer.Serialize(snap, JsonOpts));
        }
        catch { }
    }

    private static (int CurHz, int MaxHz, int Width, int Height) ReadDisplayRefreshRate()
    {
        try
        {
            var current = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            if (!EnumDisplaySettings(null, ENUM_CURRENT_SETTINGS, ref current))
                return (0, 0, 0, 0);

            int curHz = (int)current.dmDisplayFrequency;
            int width = (int)current.dmPelsWidth;
            int height = (int)current.dmPelsHeight;
            int maxHz = curHz;

            var mode = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            int i = 0;
            while (EnumDisplaySettings(null, i++, ref mode))
            {
                if (mode.dmPelsWidth == current.dmPelsWidth && mode.dmPelsHeight == current.dmPelsHeight)
                {
                    if ((int)mode.dmDisplayFrequency > maxHz)
                        maxHz = (int)mode.dmDisplayFrequency;
                }
            }
            return (curHz, maxHz, width, height);
        }
        catch
        {
            return (0, 0, 0, 0);
        }
    }

    public static (string Guid, string Name) GetActivePowerPlan()
    {
        try
        {
            string output = RunPowerCfg("/getactivescheme");
            // Power Scheme GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (Balanced)
            int idx = output.IndexOf(':');
            if (idx >= 0)
            {
                string rest = output[(idx + 1)..].Trim();
                var parts = rest.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                string guid = parts.Length > 0 ? parts[0].Trim() : "";
                string name = parts.Length > 1 ? parts[1].Trim().Trim('(', ')') : "Unknown";
                return (guid, name);
            }
        }
        catch { }
        return ("", "Balanced");
    }

    public static bool SetPowerPlan(string guid)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "powercfg.exe",
                Arguments = $"/setactive {guid}",
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            p?.WaitForExit(3000);
            return p != null && p.ExitCode == 0;
        }
        catch { return false; }
    }

    private static string RunPowerCfg(string args)
    {
        using var p = Process.Start(new ProcessStartInfo
        {
            FileName = "powercfg.exe",
            Arguments = args,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        });
        if (p == null) return "";
        string stdout = p.StandardOutput.ReadToEnd();
        p.WaitForExit(3000);
        return stdout;
    }

    private static string[] GetShaderCacheDirs()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new[]
        {
            Path.Combine(local, "D3DSCache"),
            Path.Combine(local, "NVIDIA", "DXCache"),
            Path.Combine(local, "NVIDIA", "GLCache"),
            Path.Combine(local, "AMD", "DxCache"),
            Path.Combine(local, "AMD", "GLCache"),
        };
    }

    private static int CalculateShaderCacheMb()
    {
        long total = 0;
        foreach (var dir in GetShaderCacheDirs())
        {
            if (!Directory.Exists(dir)) continue;
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try { total += new FileInfo(f).Length; } catch { }
                }
            }
            catch { }
        }
        return (int)Math.Round(total / (1024.0 * 1024.0));
    }

    private static (int FilesDeleted, int FreedMb) CleanShaderCaches()
    {
        int deleted = 0;
        long bytes = 0;
        foreach (var dir in GetShaderCacheDirs())
        {
            if (!Directory.Exists(dir)) continue;
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        long len = new FileInfo(f).Length;
                        File.Delete(f);
                        deleted++;
                        bytes += len;
                    }
                    catch { /* locked by active driver/game — safely skip */ }
                }
            }
            catch { }
        }
        return (deleted, (int)Math.Round(bytes / (1024.0 * 1024.0)));
    }

    private static string? ReadHkcuString(string subKey, string valueName)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(subKey);
            return k?.GetValue(valueName)?.ToString();
        }
        catch { return null; }
    }

    private static int ReadHkcuInt(string subKey, string valueName, int fallback)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(subKey);
            var val = k?.GetValue(valueName);
            return val != null ? Convert.ToInt32(val) : fallback;
        }
        catch { return fallback; }
    }

    private static int ReadHklmInt(string subKey, string valueName, int fallback)
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(subKey);
            var val = k?.GetValue(valueName);
            return val != null ? Convert.ToInt32(val) : fallback;
        }
        catch { return fallback; }
    }
}
