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

    public StartupWatchdogService(string dataDir, bool deferTaskCheck = false)
    {
        _watchdogPath = Path.Combine(dataDir, "watchdog-pending.flag");
        if (!deferTaskCheck)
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

    public (bool Ok, string Message) SetWindowsStartup(bool enable, bool startMinimized = false)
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

            string args = startMinimized ? "--minimized" : "";
            string runCmd = startMinimized ? $"\"{exe}\" --minimized" : $"\"{exe}\"";

            // Best method (same as MSI Afterburner / FanControl):
            // Register an ONLOGON Scheduled Task via XML with HighestAvailable, unlimited runtime (PT0S),
            // and battery-safe settings so Electron starts cleanly WITH Admin rights (zero UAC popup!)
            // and never gets killed after 72 hours or skipped on laptops running on battery!
            if (NvmlService.IsAdministrator())
            {
                string workDir = Path.GetDirectoryName(exe!) ?? "";
                string xml = BuildScheduledTaskXml(exe!, workDir, startMinimized);
                string tmpXml = Path.Combine(Path.GetTempPath(), $"electron-task-{Guid.NewGuid():N}.xml");
                try
                {
                    File.WriteAllText(tmpXml, xml, System.Text.Encoding.Unicode);
                    int rc = RunSchTasks($"/Create /TN \"{TaskName}\" /XML \"{tmpXml}\" /F");
                    if (rc == 0)
                    {
                        IsElevatedTaskInstalled = true;
                        return (true, startMinimized
                            ? "Enabled Windows Startup (Admin, starts minimized in tray — zero UAC prompt)."
                            : "Enabled Windows Startup (Admin, opens automatically on boot — zero UAC prompt).");
                    }
                }
                finally
                {
                    try { if (File.Exists(tmpXml)) File.Delete(tmpXml); } catch { }
                }
            }

            // Standard non-admin fallback via HKCU Run key
            using (var key = Registry.CurrentUser.CreateSubKey(RunKeyPath))
                key.SetValue(RunValueName, runCmd, RegistryValueKind.String);
            return (true, startMinimized
                ? "Enabled Windows Startup (starts minimized in tray)."
                : "Enabled Windows Startup (opens automatically on boot).");
        }
        catch (Exception ex)
        {
            return (false, $"Startup update failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Builds a Task Scheduler 1.2 XML definition for ONLOGON Admin startup with:
    /// - RunLevel=HighestAvailable (zero UAC prompt on boot)
    /// - DisallowStartIfOnBatteries=false &amp; StopIfGoingOnBatteries=false (laptop-safe)
    /// - ExecutionTimeLimit=PT0S (never killed after 72h default timeout)
    /// - Explicit WorkingDirectory so relative assets/DLLs always resolve cleanly.
    /// </summary>
    public static string BuildScheduledTaskXml(string exePath, string workingDir, bool startMinimized)
    {
        static string Esc(string s) => System.Security.SecurityElement.Escape(s) ?? "";
        string argsXml = startMinimized ? "\r\n      <Arguments>--minimized</Arguments>" : "";
        string wdXml = !string.IsNullOrWhiteSpace(workingDir) ? $"\r\n      <WorkingDirectory>{Esc(workingDir)}</WorkingDirectory>" : "";
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>Electron PC Gaming &amp; GPU Control Center (Admin auto-start)</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>false</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings>
                  <StopOnIdleEnd>false</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{Esc(exePath)}</Command>{argsXml}{wdXml}
                </Exec>
              </Actions>
            </Task>
            """;
    }

    /// <summary>
    /// Ensures an already-enabled startup task stays pointed at the current Electron.exe path
    /// with updated XML settings (unlimited uptime, battery-safe, correct minimized flag).
    /// </summary>
    public void EnsureStartupTaskSynced(bool wantLaunchWithWindows, bool startMinimized)
    {
        if (!wantLaunchWithWindows && !IsWindowsStartupEnabled()) return;
        if (NvmlService.IsAdministrator())
            SetWindowsStartup(true, startMinimized);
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
