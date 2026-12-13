using System;
using System.IO;
using System.Threading;
using ElectronNative.Models;
using Microsoft.Win32;

namespace ElectronNative.Services;

/// <summary>
/// Manages safe Windows Startup launch and a 30-second Crash Watchdog.
/// If Windows crashes or reboots within 30 seconds of applying a saved undervolt,
/// the next boot detects the pending flag, skips the undervolt, and restores Factory Stock.
/// </summary>
public sealed class StartupWatchdogService : IDisposable
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "ElectronGaming";
    private const string TaskName = "ElectronGamingAutoStart";

    private readonly string _watchdogPath;
    private Timer? _clearTimer;

    public bool CrashWatchdogTriggered { get; private set; }
    public bool IsElevatedTaskInstalled { get; private set; }
    public string StatusMessage { get; private set; } = "Watchdog idle";

    public StartupWatchdogService(string dataDir)
    {
        _watchdogPath = Path.Combine(dataDir, "watchdog-pending.flag");
        IsElevatedTaskInstalled = CheckScheduledTaskExists();
    }

    private static bool CheckScheduledTaskExists()
    {
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Query /TN \"{TaskName}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            p?.WaitForExit(3000);
            return p != null && p.ExitCode == 0;
        }
        catch { return false; }
    }

    public bool IsWindowsStartupEnabled()
    {
        IsElevatedTaskInstalled = CheckScheduledTaskExists();
        if (IsElevatedTaskInstalled) return true;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            return key?.GetValue(RunValueName) != null;
        }
        catch { return false; }
    }

    public (bool Ok, string Message) SetWindowsStartup(bool enable)
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (enable && string.IsNullOrEmpty(exe))
                return (false, "Could not determine Electron.exe path.");

            // Always clean up old Run key first to prevent double-launching
            using (var key = Registry.CurrentUser.CreateSubKey(RunKeyPath))
                key.DeleteValue(RunValueName, throwOnMissingValue: false);

            // Always remove existing Scheduled Task cleanly
            RunSchTasks($"/Delete /TN \"{TaskName}\" /F");
            IsElevatedTaskInstalled = false;

            if (!enable)
                return (true, "Removed Electron from Windows Startup.");

            // Best method (same as MSI Afterburner / FanControl):
            // If running as Admin, register an ONLOGON Scheduled Task with /RL HIGHEST
            // so Electron starts silently in tray WITH Admin rights (zero UAC popup!)
            // and can automatically apply your saved Smart Undervolt on every boot!
            if (NvmlService.IsAdministrator())
            {
                string tr = $"\\\"{exe}\\\" --minimized";
                int rc = RunSchTasks($"/Create /TN \"{TaskName}\" /SC ONLOGON /RL HIGHEST /TR \"{tr}\" /F");
                if (rc == 0)
                {
                    IsElevatedTaskInstalled = true;
                    return (true, "Enabled silent Admin Windows Startup (Task Scheduler — zero UAC prompt, auto-undervolt ready!).");
                }
            }

            // Standard non-admin fallback via HKCU Run key
            using (var key = Registry.CurrentUser.CreateSubKey(RunKeyPath))
                key.SetValue(RunValueName, $"\"{exe}\" --minimized", RegistryValueKind.String);
            return (true, "Enabled Windows Startup (standard mode). Tip: Click 'Unlock Tuning (Admin)' and re-toggle for silent Admin auto-undervolt on boot.");
        }
        catch (Exception ex)
        {
            return (false, $"Startup update failed: {ex.Message}");
        }
    }

    private static int RunSchTasks(string args)
    {
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            p?.WaitForExit(5000);
            return p?.ExitCode ?? -1;
        }
        catch { return -1; }
    }

    /// <summary>
    /// Called once on app launch. If a previous crash left the watchdog flag behind,
    /// cancels startup undervolt and forces Factory Stock!
    /// </summary>
    public (bool Applied, string Message) HandleBootStartupProfile(SettingsStore store, NvmlService nvml)
    {
        var cfg = store.Settings.StartupProfile;

        if (File.Exists(_watchdogPath))
        {
            // Previous session crashed or lost power within 30 seconds of applying a GPU profile!
            CrashWatchdogTriggered = true;
            try { File.Delete(_watchdogPath); } catch { }
            cfg.ApplyOnStartup = false;
            store.Save();
            nvml.ResetToStock();
            StatusMessage = "Crash Watchdog triggered — booted safely in Factory Stock.";
            return (false, StatusMessage);
        }

        if (!cfg.ApplyOnStartup || (cfg.CoreVfOffsetMhz == 0 && cfg.MaxClockMhz == 0 && cfg.PowerLimitW == 0))
        {
            StatusMessage = "Ready (30s crash protection armed when startup profile is enabled)";
            return (false, StatusMessage);
        }

        if (!NvmlService.IsAdministrator())
        {
            StatusMessage = "Saved startup undervolt waiting for Administrator privileges.";
            return (false, StatusMessage);
        }

        ArmWatchdogAndApply(cfg.SavedLabel);
        var res = nvml.ApplyUndervolt(cfg.CoreVfOffsetMhz, cfg.MaxClockMhz, cfg.PowerLimitW > 0 ? cfg.PowerLimitW : null, cfg.MemVfOffsetMhz);
        if (!res.Ok)
        {
            DisarmWatchdog();
            StatusMessage = res.Message;
            return (false, res.Message);
        }

        StatusMessage = $"Applied '{cfg.SavedLabel}' — 30s stability watchdog verifying...";
        return (true, StatusMessage);
    }

    public void ArmWatchdogAndApply(string label)
    {
        try
        {
            File.WriteAllText(_watchdogPath, $"armed:{label}:{DateTime.Now:O}");
        }
        catch { }

        _clearTimer?.Dispose();
        _clearTimer = new Timer(_ =>
        {
            DisarmWatchdog();
            StatusMessage = $"Verified stable — '{label}' cleared 30s Crash Watchdog.";
        }, null, TimeSpan.FromSeconds(30), Timeout.InfiniteTimeSpan);
    }

    public void DisarmWatchdog()
    {
        _clearTimer?.Dispose();
        _clearTimer = null;
        try
        {
            if (File.Exists(_watchdogPath))
                File.Delete(_watchdogPath);
        }
        catch { }
    }

    public void Dispose()
    {
        DisarmWatchdog();
    }
}
