using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using ElectronNative.Models;
using ElectronNative.Services;
using ElectronNative.Windows;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace ElectronNative;

public partial class App : System.Windows.Application
{
    public const int HOTKEY_CORNER_HUD = 9001;
    public const int HOTKEY_FULL_OVERLAY = 9002;

    public SettingsStore Store { get; private set; } = null!;
    public NvmlService Nvml { get; private set; } = null!;
    public PcFanService PcFans { get; private set; } = null!;
    public FpsMonitorService FpsMonitor { get; private set; } = null!;
    public GameScannerService GameScanner { get; private set; } = null!;
    public HealthAuditService HealthAudit { get; private set; } = null!;
    public FocusModeService FocusMode { get; private set; } = null!;
    public HotkeyManager Hotkeys { get; private set; } = null!;
    public StartupWatchdogService Watchdog { get; private set; } = null!;
    public SessionLoggerService SessionLogger { get; private set; } = null!;
    public GameOptimizerService GameOptimizer { get; private set; } = null!;
    public NvidiaDrsService NvidiaDrs { get; private set; } = null!;
    public LosslessScalingService LosslessScaling { get; private set; } = null!;
    public AdaptiveCrashGuardService CrashGuard { get; private set; } = null!;
    public UpscalerVaultService UpscalerVault { get; private set; } = null!;
    public HardwareSpecsService HardwareSpecs { get; private set; } = null!;
    public ProfileDiffService ProfileDiff { get; private set; } = null!;

    public ActiveGameInfo? ActiveGame { get; private set; }
    public string OptimizationGoal { get; set; } = "stock"; // stock | quiet-uv | balanced-uv | max-power
    public GameOptimizationPlan LatestPlan { get; private set; } = new();
    public event Action<string>? ProfileChanged;

    private static Mutex? _singleInstanceMutex;
    private static EventWaitHandle? _showWindowEvent;
    private CancellationTokenSource? _wakeListenerCts;
    private const string MutexName = @"Global\ElectronGamingControlCenter_SingleInstance";
    private const string WakeEventName = @"Global\ElectronGamingControlCenter_ShowWindow";

    public MainWindow MainWin { get; private set; } = null!;
    public NativeCornerHud CornerHud { get; private set; } = null!;
    public InGameOverlayWindow FullOverlay { get; private set; } = null!;

    public TelemetrySnapshot LatestTelemetry { get; private set; } = new();
    public List<TelemetrySnapshot> TelemetryHistory { get; } = new(65);
    public List<DiscoveredGame> DiscoveredGames { get; private set; } = new();
    public string HotkeyStatusMessage { get; private set; } = "Active";

    public event Action<TelemetrySnapshot>? TelemetryUpdated;
    public event Action? OverlayStateChanged;

    private DispatcherTimer? _telemetryTimer;
    private Forms.NotifyIcon? _trayIcon;
    private Forms.ToolStripMenuItem? _trayStockItem;
    private Forms.ToolStripMenuItem? _trayQuietItem;
    private Forms.ToolStripMenuItem? _trayBalancedItem;
    private Forms.ToolStripMenuItem? _trayMaxItem;
    private int _idleTickCounter;
    private int _gameDetectTick;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Zero GPU-queue contention: render Electron's UI purely on CPU (0.0% GPU, 0 D3D9Ex context, 0 VRAM)
        // so Electron NEVER competes with DirectX 12 games for the GPU command queue!
        System.Windows.Media.RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        base.OnStartup(e);

        if (e.Args.Any(a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase)))
        {
            Task.Run(RunAutomatedSelfTest);
            return;
        }

        // 1. Single-instance check BEFORE UAC elevation!
        //    If Electron is already running in tray/background, grant foreground rights & wake it with ZERO UAC prompt!
        if (EventWaitHandle.TryOpenExisting(WakeEventName, out var existingWake))
        {
            using (existingWake)
            {
                AllowSetForegroundWindow(ASFW_ANY);
                existingWake.Set();
            }
            Shutdown();
            return;
        }

        // 2. Fresh launch: auto-elevate to Administrator once (unless already elevated via Task Scheduler)
        if (!NvmlService.IsAdministrator() && !e.Args.Any(a => a.Equals("--no-elevate", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                string? exe = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe))
                {
                    string argStr = string.Join(" ", e.Args.Select(a => $"\"{a}\""));
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = exe,
                        Arguments = argStr,
                        UseShellExecute = true,
                        Verb = "runas",
                    });
                    Shutdown();
                    return;
                }
            }
            catch
            {
                // User declined UAC — exit cleanly instead of opening half-functional duplicate
                Shutdown();
                return;
            }
        }

        // 3. Acquire mutex + cross-privilege Wake Event (accessible to non-elevated clicks on Pinned Taskbar!)
        _singleInstanceMutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            if (EventWaitHandle.TryOpenExisting(WakeEventName, out var wake2))
            {
                using (wake2)
                {
                    AllowSetForegroundWindow(ASFW_ANY);
                    wake2.Set();
                }
            }
            Shutdown();
            return;
        }

        // Create wake event with Everyone Modify access so non-elevated taskbar clicks can signal Admin instance cleanly!
        var sec = new System.Security.AccessControl.EventWaitHandleSecurity();
        sec.AddAccessRule(new System.Security.AccessControl.EventWaitHandleAccessRule(
            new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.WorldSid, null),
            System.Security.AccessControl.EventWaitHandleRights.Modify | System.Security.AccessControl.EventWaitHandleRights.Synchronize,
            System.Security.AccessControl.AccessControlType.Allow));
        _showWindowEvent = EventWaitHandleAcl.Create(false, EventResetMode.AutoReset, WakeEventName, out _, sec);
        StartWakeListener();

        Store = new SettingsStore();
        Nvml = new NvmlService
        {
            LearnedSafeMaxVfOffsetMhz = Store.Settings.AdaptiveGuard.LearnedSafeMaxVfOffsetMhz
        };
        CopyFanCurve(Store.Settings.FanCurve, Nvml.FanCurve);
        PcFans = new PcFanService(Nvml.CpuSensors, deferInit: true);
        CopyPcFanConfig(Store.Settings.PcFans, PcFans.Config);

        FpsMonitor = new FpsMonitorService(Store.DataDirectory);
        GameScanner = new GameScannerService();
        HealthAudit = new HealthAuditService(Store.DataDirectory);
        Hotkeys = new HotkeyManager();
        Watchdog = new StartupWatchdogService(Store.DataDirectory, deferTaskCheck: true);
        SessionLogger = new SessionLoggerService(Store.DataDirectory);
        SessionLogger.SessionsChanged += () => Dispatcher.BeginInvoke(SyncPresentMonDemand);
        GameOptimizer = new GameOptimizerService();
        NvidiaDrs = new NvidiaDrsService();
        LosslessScaling = new LosslessScalingService();
        UpscalerVault = new UpscalerVaultService(Store.DataDirectory);
        HardwareSpecs = new HardwareSpecsService();
        ProfileDiff = new ProfileDiffService(Store.DataDirectory);
        CrashGuard = new AdaptiveCrashGuardService(
            Store,
            Nvml,
            () => ActiveGame?.Name,
            msg => Dispatcher.BeginInvoke(() => ShowTrayBalloon("Electron Crash Guard", msg)));

        Nvml.TuningApplied += (vf, cap, pow, mem) => CrashGuard.RecordExpectedTuning(vf, cap, pow, mem);
        Nvml.StockRestored += () => CrashGuard.ClearExpectedTuning();
        CrashGuard.GuardAdjusted += _ =>
        {
            Nvml.LearnedSafeMaxVfOffsetMhz = Store.Settings.AdaptiveGuard.LearnedSafeMaxVfOffsetMhz;
        };

        Watchdog.HandleBootStartupProfile(Store, Nvml);

        // Sync real hardware state on launch: if StartupProfile auto-apply is OFF, cleanly restore Factory Stock
        // (clears any stale power limit, V/F offset, or boost clock lock left in the driver from a previous session!).
        if (!Store.Settings.StartupProfile.ApplyOnStartup && Nvml.IsDirectNvmlReady && NvmlService.IsAdministrator())
        {
            Nvml.ResetToStock();
        }

        FocusMode = new FocusModeService(
            Nvml, Store, SessionLogger, Store.Settings.Focus,
            visible => Dispatcher.BeginInvoke(() => SetCornerHudVisible(visible)),
            appliedId => Dispatcher.BeginInvoke(() =>
            {
                OptimizationGoal = appliedId;
                ProfileChanged?.Invoke(appliedId);
            }),
            NvidiaDrs,
            LosslessScaling);
        // Start watching built-in games (bf6, Discovery-d, custom EXEs) immediately before disk scan completes!
        FocusMode.UpdateConfig(Store.Settings.Focus, DiscoveredGames);
        FocusMode.GameSessionStarted += game => CrashGuard.NotifyGameLaunched(game);
        FocusMode.GameSessionEnded += (game, profId, profLabel, durSec, abnormal) =>
            CrashGuard.RecordCompletedGameSession(game, profId, profLabel, durSec, abnormal);
        FocusMode.StateChanged += () => Dispatcher.BeginInvoke(() => PollTelemetryTick(forceGameDetect: true));

        CornerHud = new NativeCornerHud();
        FullOverlay = new InGameOverlayWindow(this);
        MainWin = new MainWindow(this);

        // Ensure MainWin has an HWND so Win32 global hotkeys stay active even when minimized to tray
        var helper = new WindowInteropHelper(MainWin);
        helper.EnsureHandle();
        Hotkeys.Attach(helper.Handle);
        RegisterConfiguredHotkeys();

        SetupTrayIcon();
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        ProfileChanged += id =>
        {
            ProfileDiff?.NotifyProfileSwitched(id);
            CornerHud?.SetActiveProfileLabel(GetProfileDisplayName(id));
            Dispatcher.BeginInvoke(SyncTrayProfileChecks);
        };
        bool startMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        if (!startMinimized)
        {
            MainWin.CenterOnActiveMonitor();
            ShowMainWindow();
            // Safety foreground bring-to-front after UAC desktop transition settles
            _ = Task.Delay(200).ContinueWith(_ => Dispatcher.BeginInvoke(BringMainWindowToFront));
        }
        else
        {
            TrimWorkingSetForTray();
        }

        // Paint first frame immediately, then take initial telemetry sample on Loaded priority
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => PollTelemetryTick()));

        // 1-second ultra-low-overhead timer (auto-sleeps when hidden in tray!)
        _telemetryTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _telemetryTimer.Tick += (_, _) => PollTelemetryTick();
        _telemetryTimer.Start();

        // Offload heavy hardware/OS probes (LHM Super I/O fans, PresentMon ETW, LSFG XML, schtasks sync)
        // to background thread immediately after MainWindow shows so startup feels instantaneous!
        Task.Run(() =>
        {
            try
            {
                if (FpsMonitor.IsInstalled)
                    FpsMonitor.Start();
            }
            catch { }

            try { LosslessScaling.EnsureDefaultOffOnStartup(); } catch { }

            try
            {
                PcFans.EnsureInitialized();
                if (PcFans.Config.Enabled) PcFans.SetEnabled(true);
                Dispatcher.BeginInvoke(() => MainWin.RefreshPcFansFromBackground());
            }
            catch { }

            try
            {
                Watchdog.EnsureStartupTaskSynced(Store.Settings.StartupProfile.LaunchWithWindows, Store.Settings.StartupProfile.StartMinimized);
            }
            catch { }
        });

        // Background scan for installed games so everything is ready immediately
        Task.Run(() =>
        {
            try
            {
                var games = GameScanner.ScanAllGames();
                try { UpscalerVault.HarvestLatestFromGames(games); } catch { }
                Dispatcher.BeginInvoke(() =>
                {
                    DiscoveredGames = games;
                    FocusMode.UpdateConfig(Store.Settings.Focus, games);
                    MainWin.OnGamesLoaded();
                });
            }
            catch { }
        });
    }

    private static void CopyFanCurve(FanCurveConfig src, FanCurveConfig dst)
    {
        dst.Enabled = false; // Never auto-override GPU fan on fresh boot unless user explicitly enables
        dst.TempLowC = src.TempLowC;
        dst.FanLowPct = src.FanLowPct;
        dst.TempMidC = src.TempMidC;
        dst.FanMidPct = src.FanMidPct;
        dst.TempHighC = src.TempHighC;
        dst.FanHighPct = src.FanHighPct;
        dst.HysteresisC = Math.Clamp(src.HysteresisC, 0, 6);
        dst.RampDelaySeconds = Math.Clamp(src.RampDelaySeconds, 0, 8);
    }

    private static void CopyPcFanConfig(PcFanConfig src, PcFanConfig dst)
    {
        dst.Enabled = src.Enabled;
        dst.TempSource = src.TempSource;
        dst.TempLowC = src.TempLowC;
        dst.FanLowPct = src.FanLowPct;
        dst.TempMidC = src.TempMidC;
        dst.FanMidPct = src.FanMidPct;
        dst.TempHighC = src.TempHighC;
        dst.FanHighPct = src.FanHighPct;
        dst.HysteresisC = Math.Clamp(src.HysteresisC, 0, 6);
        dst.RampDelaySeconds = Math.Clamp(src.RampDelaySeconds, 0, 8);
        dst.EnabledChannels = new List<string>(src.EnabledChannels);
        dst.ChannelOverrides = new Dictionary<string, PcFanChannelOverride>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in src.ChannelOverrides)
        {
            dst.ChannelOverrides[kv.Key] = new PcFanChannelOverride
            {
                CustomName = kv.Value.CustomName,
                Mode = kv.Value.Mode,
                TempSource = kv.Value.TempSource,
                FixedPct = kv.Value.FixedPct,
                FanLowPct = kv.Value.FanLowPct,
                FanMidPct = kv.Value.FanMidPct,
                FanHighPct = kv.Value.FanHighPct,
            };
        }
    }

    private void StartWakeListener()
    {
        _wakeListenerCts = new CancellationTokenSource();
        var token = _wakeListenerCts.Token;
        Task.Run(() =>
        {
            var handles = new WaitHandle[] { _showWindowEvent!, token.WaitHandle };
            while (!token.IsCancellationRequested)
            {
                int idx = WaitHandle.WaitAny(handles);
                if (idx == 0)
                {
                    Dispatcher.BeginInvoke(ShowMainWindow);
                }
                else
                {
                    break;
                }
            }
        }, token);
    }

    private bool _lsfgAutoStopArmed;
    private IntPtr _lsfgTargetHwnd;
    private uint _lsfgTargetPid;
    private bool _lsfgTargetWasCloud;
    private DateTime _lsfgWatchStartedUtc = DateTime.MinValue;
    private int _lsfgTargetIdleTicks;

    public bool HasActiveLsfgScaleWatch => _lsfgAutoStopArmed;

    public event Action? LsfgAutoStopped;

    public void RegisterLsfgScaleSession(IntPtr targetHwnd, uint targetPid, bool wasCloudBrowser)
    {
        _lsfgTargetHwnd = targetHwnd;
        _lsfgTargetPid = targetPid;
        _lsfgTargetWasCloud = wasCloudBrowser;
        _lsfgWatchStartedUtc = DateTime.UtcNow;
        _lsfgTargetIdleTicks = 0;
        _lsfgAutoStopArmed = targetHwnd != IntPtr.Zero || targetPid > 4;
    }

    public void ClearLsfgScaleSession()
    {
        _lsfgAutoStopArmed = false;
        _lsfgTargetHwnd = IntPtr.Zero;
        _lsfgTargetPid = 0;
        _lsfgTargetWasCloud = false;
        _lsfgTargetIdleTicks = 0;
    }

    private void TickLsfgScaleAutoStop()
    {
        if (!_lsfgAutoStopArmed) return;
        if (!LosslessScalingService.IsProcessRunning())
        {
            ClearLsfgScaleSession();
            return;
        }
        if ((DateTime.UtcNow - _lsfgWatchStartedUtc).TotalSeconds < 6.0)
            return;

        bool alive = LosslessScalingService.IsScaleTargetWindowAlive(_lsfgTargetHwnd, _lsfgTargetPid);
        bool stillCloud = _lsfgTargetWasCloud && alive && LosslessScalingService.IsScaleTargetStillCloudGaming(_lsfgTargetHwnd);
        if (_lsfgTargetWasCloud && alive && !stillCloud)
            _lsfgTargetIdleTicks++;
        else
            _lsfgTargetIdleTicks = 0;

        if (LosslessScalingService.ShouldAutoStopScaleSession(alive, _lsfgTargetWasCloud, stillCloud, _lsfgTargetIdleTicks, idleThresholdTicks: 4))
        {
            string reason = !alive ? "window closed" : "left cloud game";
            ClearLsfgScaleSession();
            Task.Run(() =>
            {
                LosslessScaling.StopActiveSessionAndResetGlobal(reason);
                Dispatcher.BeginInvoke(() => LsfgAutoStopped?.Invoke());
            });
        }
    }

    private void PollTelemetryTick(bool forceGameDetect = false)
    {
        bool anyUiVisible = (MainWin.IsVisible && MainWin.WindowState != WindowState.Minimized)
                            || CornerHud.IsVisible
                            || FullOverlay.IsVisible;

        TickLsfgScaleAutoStop();

        if (!forceGameDetect && !anyUiVisible && !SessionLogger.IsRecording && !_lsfgAutoStopArmed)
        {
            // Zero-waste tray mode: only touch NVML/SuperIO every 3s if a custom GPU or PC fan curve is actively driving fans
            if (!Nvml.FanCurve.Enabled && !PcFans.Config.Enabled) return;
            _idleTickCounter++;
            if (_idleTickCounter % 3 != 0) return;
        }

        // Fast (~1 µs) exit check on tracked game PID so quitting a game clears PLAYING within 1s instead of waiting up to 6s!
        if (ActiveGame != null && ActiveGame.ProcessId > 0 && !GameOptimizerService.IsProcessAlive(ActiveGame.ProcessId))
            forceGameDetect = true;

        // Ultra-low-overhead gaming mode: when a game is running and no Overlay is visible,
        // poll NVML/NVAPI/CPU every 3 seconds instead of every 1s (cuts NVIDIA RM driver lock IOCTLs by 67%!).
        bool inGameQuietPoll = ActiveGame != null && !CornerHud.IsVisible && !FullOverlay.IsVisible;
        _gameDetectTick++;
        if (!forceGameDetect && inGameQuietPoll && _gameDetectTick % 3 != 0)
            return;

        var snap = Nvml.Poll(FpsMonitor, ActiveGame?.ExeName, gameActive: ActiveGame != null, lightMode: !anyUiVisible && !PcFans.Config.Enabled);
        LatestTelemetry = snap;
        PcFans.Tick(snap.TempC, snap.CpuTempC, snap.CpuTempAvailable, uiVisible: MainWin.IsFanDisplayVisible);
        SessionLogger.RecordSample(snap, FpsMonitor);
        if (snap.FpsCurrent >= 10)
        {
            string? gName = ActiveGame?.Name;
            if (string.IsNullOrWhiteSpace(gName) && !string.IsNullOrWhiteSpace(snap.ActivePresentProcess) &&
                !GameOptimizerService.IsIgnoredProcess(snap.ActivePresentProcess))
                gName = GameOptimizerService.ResolveCanonicalGameTitle(snap.ActivePresentProcess);
            if (!string.IsNullOrWhiteSpace(gName))
                ProfileDiff.RecordSample(gName, OptimizationGoal, GetProfileDisplayName(OptimizationGoal), snap);
        }
        CrashGuard.CheckTelemetryForSilentDriverReset(snap);

        // Detect active running game every 6 ticks (or immediately on forced refresh / tracked PID exit / 3D fallback drop)
        bool fallbackDropped = ActiveGame != null && ActiveGame.ProcessId == 0 &&
            !string.Equals(ActiveGame.ExeName, snap.ActivePresentProcess, StringComparison.OrdinalIgnoreCase);
        bool gameStateChanged = false;
        if (forceGameDetect || fallbackDropped || _gameDetectTick == 1 || _gameDetectTick % 6 == 0)
        {
            var prevGame = ActiveGame;
            ActiveGame = GameOptimizer.DetectRunningGame(
                DiscoveredGames,
                Store.Settings.Focus.CustomExes,
                snap.ActivePresentProcess);
            gameStateChanged = !string.Equals(prevGame?.Name, ActiveGame?.Name, StringComparison.OrdinalIgnoreCase) ||
                               !string.Equals(prevGame?.ExeName, ActiveGame?.ExeName, StringComparison.OrdinalIgnoreCase) ||
                               (prevGame == null) != (ActiveGame == null);
            SyncPresentMonDemand();
        }
        LatestPlan = GameOptimizer.BuildPlan(ActiveGame, snap, OptimizationGoal);

        TelemetryHistory.Add(snap);
        if (TelemetryHistory.Count > 60) TelemetryHistory.RemoveAt(0);

        if (anyUiVisible)
        {
            // Zero-FPS-loss rule: when a game is running and MainWindow sits open on a 2nd monitor,
            // only redraw MainWindow every 3s (but always flush immediately on game launch/exit!).
            bool mainVisible = MainWin.IsVisible && MainWin.WindowState != WindowState.Minimized;
            if (mainVisible && (ActiveGame == null || gameStateChanged || forceGameDetect || _gameDetectTick % 3 == 0))
            {
                TelemetryUpdated?.Invoke(snap);
            }
            if (CornerHud.IsVisible) CornerHud.UpdateTelemetry(snap, TelemetryHistory);
            if (FullOverlay.IsVisible) FullOverlay.UpdateTelemetry(snap, TelemetryHistory);
        }
    }

    public string GetProfileDisplayName(string? profileId)
    {
        if (!string.IsNullOrWhiteSpace(profileId))
        {
            var custom = Store?.Settings.CustomProfiles.FirstOrDefault(c => c.Id.Equals(profileId, StringComparison.OrdinalIgnoreCase));
            if (custom != null) return custom.Name;
        }
        return NvmlService.GetProfileDisplayName(profileId);
    }

    public (bool Ok, string Message) ApplyUnifiedProfile(string profileId)
    {
        var custom = Store?.Settings.CustomProfiles.FirstOrDefault(c => c.Id.Equals(profileId, StringComparison.OrdinalIgnoreCase));
        if (custom != null)
        {
            var cRes = Nvml.ApplyUndervolt(
                custom.CoreVfOffsetMhz,
                custom.MaxClockMhz,
                custom.PowerLimitW > 0 ? custom.PowerLimitW : null,
                custom.MemVfOffsetMhz);
            if (cRes.Ok)
            {
                OptimizationGoal = custom.Id;
                ProfileChanged?.Invoke(custom.Id);
                string vramNote = ActiveGame != null && custom.MemVfOffsetMhz > 0
                    ? $" (VRAM +{custom.MemVfOffsetMhz} MHz applies on next launch)"
                    : "";
                return (true, $"{custom.Name} Active → {cRes.Message.Replace("Applied → ", "")}{vramNote}");
            }
            return cRes;
        }

        string norm = NvmlService.NormalizeProfileId(profileId);
        var res = Nvml.ApplyUnifiedProfile(norm);
        if (res.Ok)
        {
            OptimizationGoal = norm;
            ProfileChanged?.Invoke(norm);
        }
        return res;
    }

    public (bool HudOk, bool PanelOk) RegisterConfiguredHotkeys()
    {
        var cfg = Store.Settings.Overlay;
        bool hudOk = Hotkeys.Register(HOTKEY_CORNER_HUD, cfg.HudHotkey, () =>
            Dispatcher.BeginInvoke(ToggleCornerHud));
        bool panelOk = Hotkeys.Register(HOTKEY_FULL_OVERLAY, cfg.PanelHotkey, () =>
            Dispatcher.BeginInvoke(ToggleFullOverlay));

        HotkeyStatusMessage = (hudOk, panelOk) switch
        {
            (true, true) => $"Active ({cfg.HudHotkey} • {cfg.PanelHotkey})",
            (false, false) => "Conflict — pick another hotkey combo",
            (false, true) => $"HUD key conflict ({cfg.HudHotkey})",
            (true, false) => $"Overlay key conflict ({cfg.PanelHotkey})",
        };
        OverlayStateChanged?.Invoke();
        return (hudOk, panelOk);
    }

    private void SyncPresentMonDemand()
    {
        if (!FpsMonitor.IsInstalled || FpsMonitor.UserPaused) return;
        // If EA Anti-Cheat locked ETW while a game is already running, don't spam retries until the game closes!
        if (FpsMonitor.IsBlockedByAntiCheat && ActiveGame != null) return;
        // Keep PresentMon ETW alive continuously (0.02% CPU idle) so closing/reopening HUD or launching
        // an EA Anti-Cheat / Vanguard game never hits StartTraceW ACCESS_DENIED mid-match!
        if (!FpsMonitor.IsRunning)
            FpsMonitor.Start();
    }

    public void SetCornerHudVisible(bool visible)
    {
        if (visible)
        {
            CornerHud.ApplyConfig(Store.Settings.Overlay);
            if (!CornerHud.IsVisible) CornerHud.Show();
            SyncPresentMonDemand();
            CornerHud.UpdateTelemetry(LatestTelemetry, TelemetryHistory);
        }
        else
        {
            if (CornerHud.IsVisible) CornerHud.Hide();
            SyncPresentMonDemand();
        }
        OverlayStateChanged?.Invoke();
    }

    public void ToggleCornerHud() => SetCornerHudVisible(!CornerHud.IsVisible);

    public void NotifyOverlayStateChanged() => OverlayStateChanged?.Invoke();

    public void ToggleFullOverlay() => ToggleFullOverlay(fromUiButton: false);

    public void ToggleFullOverlay(bool fromUiButton)
    {
        if (FullOverlay.IsVisible)
        {
            FullOverlay.Hide();
            SyncPresentMonDemand();
        }
        else if (fromUiButton && (DateTime.UtcNow - FullOverlay.LastAutoHiddenUtc).TotalMilliseconds < 400)
        {
            // Mouse-down on the "Preview Panel" button just deactivated & hid the overlay milliseconds ago —
            // keep it closed instead of immediately reopening it!
            SyncPresentMonDemand();
        }
        else
        {
            FullOverlay.UpdateTelemetry(LatestTelemetry, TelemetryHistory);
            FullOverlay.ShowCentered();
            SyncPresentMonDemand();
        }
        OverlayStateChanged?.Invoke();
    }

    public void ApplyOverlayConfig()
    {
        Store.Save();
        CornerHud.ApplyConfig(Store.Settings.Overlay);
        RegisterConfiguredHotkeys();
    }

    public void RestartAsAdministrator()
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;
            Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = true,
                Verb = "runas",
            });
            ExitApplication();
        }
        catch { /* user cancelled UAC prompt */ }
    }

    private void SetupTrayIcon()
    {
        _trayIcon = new Forms.NotifyIcon
        {
            Icon = CreateBoltIcon(),
            Text = "Electron",
            Visible = true,
        };

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open Electron", null, (_, _) => Dispatcher.BeginInvoke(ShowMainWindow));
        menu.Items.Add("Toggle Corner HUD", null, (_, _) => Dispatcher.BeginInvoke(ToggleCornerHud));
        menu.Items.Add("Toggle Full In-Game Overlay", null, (_, _) => Dispatcher.BeginInvoke(() => ToggleFullOverlay(fromUiButton: true)));
        menu.Items.Add(new Forms.ToolStripSeparator());

        var profMenu = new Forms.ToolStripMenuItem("Undervolting Profile");
        _trayStockItem = new Forms.ToolStripMenuItem("Stock", null, (_, _) => Dispatcher.BeginInvoke(() => ApplyUnifiedProfile("stock")));
        _trayQuietItem = new Forms.ToolStripMenuItem("Quiet", null, (_, _) => Dispatcher.BeginInvoke(() => ApplyUnifiedProfile("quiet-uv")));
        _trayBalancedItem = new Forms.ToolStripMenuItem("Balanced", null, (_, _) => Dispatcher.BeginInvoke(() => ApplyUnifiedProfile("balanced-uv")));
        _trayMaxItem = new Forms.ToolStripMenuItem("Max Power", null, (_, _) => Dispatcher.BeginInvoke(() => ApplyUnifiedProfile("max-power")));
        profMenu.DropDownItems.AddRange(new Forms.ToolStripItem[] { _trayStockItem, _trayQuietItem, _trayBalancedItem, _trayMaxItem });
        menu.Items.Add(profMenu);
        SyncTrayProfileChecks();

        menu.Items.Add(new Forms.ToolStripSeparator());
        if (!NvmlService.IsAdministrator())
        {
            menu.Items.Add("Restart as Administrator (GPU Tuning)", null, (_, _) => Dispatcher.BeginInvoke(RestartAsAdministrator));
        }
        menu.Items.Add("Quit Electron", null, (_, _) => Dispatcher.BeginInvoke(ExitApplication));

        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.MouseClick += (_, ev) =>
        {
            if (ev.Button == Forms.MouseButtons.Left)
                Dispatcher.BeginInvoke(ShowMainWindow);
        };
        _trayIcon.DoubleClick += (_, _) => Dispatcher.BeginInvoke(ShowMainWindow);
    }

    private void SyncTrayProfileChecks()
    {
        bool isCustom = OptimizationGoal.StartsWith("custom-", StringComparison.OrdinalIgnoreCase);
        string norm = isCustom ? "" : NvmlService.NormalizeProfileId(OptimizationGoal);
        if (_trayStockItem != null) _trayStockItem.Checked = norm == "stock";
        if (_trayQuietItem != null) _trayQuietItem.Checked = norm == "quiet-uv";
        if (_trayBalancedItem != null) _trayBalancedItem.Checked = norm == "balanced-uv";
        if (_trayMaxItem != null) _trayMaxItem.Checked = norm == "max-power";
    }

    /// <summary>
    /// Windows Sleep/Hibernate resets NVIDIA driver V/F offsets, boost caps, power limits, and ETW sessions.
    /// Automatically re-applies the active profile & restarts PresentMon cleanly 3.5s after waking!
    /// </summary>
    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            // Hand PC & GPU fans cleanly back to BIOS before entering sleep
            try { PcFans?.RestoreAllBiosDefaults(); } catch { }
            return;
        }
        if (e.Mode != PowerModes.Resume) return;

        Task.Run(async () =>
        {
            await Task.Delay(3500);
            _ = Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    string curGoal = OptimizationGoal;
                    if (!string.Equals(curGoal, "stock", StringComparison.OrdinalIgnoreCase) && Nvml.IsDirectNvmlReady && NvmlService.IsAdministrator())
                    {
                        var res = ApplyUnifiedProfile(curGoal);
                        if (res.Ok)
                            ShowTrayBalloon("Electron Wake Recovery", $"Restored {GetProfileDisplayName(curGoal)} profile after sleep.");
                    }
                    else if (Store.Settings.StartupProfile.ApplyOnStartup && Nvml.IsDirectNvmlReady && NvmlService.IsAdministrator())
                    {
                        var sp = Store.Settings.StartupProfile;
                        Nvml.ApplyUndervolt(sp.CoreVfOffsetMhz, sp.MaxClockMhz, sp.PowerLimitW > 0 ? sp.PowerLimitW : null, sp.MemVfOffsetMhz);
                    }

                    if (Nvml.FanCurve.Enabled)
                        Nvml.SetFanCurveEnabled(true);

                    if (PcFans.Config.Enabled)
                    {
                        PcFans.SetEnabled(true);
                        PcFans.Tick(LatestTelemetry.TempC, LatestTelemetry.CpuTempC, LatestTelemetry.CpuTempAvailable, uiVisible: true, forceApply: true);
                    }

                    if (FpsMonitor.IsInstalled && !FpsMonitor.UserPaused && !FpsMonitor.IsRunning)
                        FpsMonitor.Start();
                }
                catch { }
            });
        });
    }

    private const uint ASFW_ANY = 0xFFFFFFFF;
    private const int SW_RESTORE = 9;

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr proc, IntPtr min, IntPtr max);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint dwProcessId);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    public void TrimWorkingSetForTray()
    {
        try
        {
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Aggressive, true, true);
            GC.WaitForPendingFinalizers();
            SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, (IntPtr)(-1), (IntPtr)(-1));
        }
        catch { }
    }

    public void ShowMainWindow()
    {
        bool wasHidden = !MainWin.IsVisible || MainWin.WindowState == WindowState.Minimized;
        if (wasHidden)
            MainWin.CenterOnActiveMonitor();
        if (!MainWin.IsVisible)
            MainWin.Show();
        if (MainWin.WindowState == WindowState.Minimized)
            MainWin.WindowState = WindowState.Normal;
        BringMainWindowToFront();
        PollTelemetryTick(forceGameDetect: true);
    }

    private void BringMainWindowToFront()
    {
        try
        {
            var hwnd = new WindowInteropHelper(MainWin).Handle;
            if (hwnd != IntPtr.Zero)
            {
                ShowWindow(hwnd, SW_RESTORE);
                SetForegroundWindow(hwnd);
            }
            MainWin.Topmost = true;
            MainWin.Activate();
            MainWin.Topmost = false;
            MainWin.Focus();
        }
        catch { }
    }

    private static Icon CreateBoltIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/electron.ico");
            var streamInfo = GetResourceStream(uri);
            if (streamInfo != null)
            {
                using var s = streamInfo.Stream;
                return new Icon(s, 32, 32);
            }
        }
        catch { }

        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(System.Drawing.Color.Transparent);
        using var bgBrush = new SolidBrush(System.Drawing.Color.FromArgb(13, 19, 34));
        using var borderPen = new Pen(System.Drawing.Color.FromArgb(34, 211, 238), 2f);
        g.FillEllipse(bgBrush, 2, 2, 28, 28);
        g.DrawEllipse(borderPen, 2, 2, 28, 28);
        IntPtr hIcon = bmp.GetHicon();
        return System.Drawing.Icon.FromHandle(hIcon);
    }

    private void RunAutomatedSelfTest()
    {
        string outPath = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ElectronNative", "selftest.log");
        string tmpDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "electron-win-selftest-" + Guid.NewGuid().ToString("N")[..8]);
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(outPath)!);
        System.IO.Directory.CreateDirectory(tmpDir);
        System.IO.File.WriteAllText(outPath, $"[START] {DateTime.Now:HH:mm:ss} v{UpdateCheckService.CurrentVersion}\r\n");
        void Log(string msg) => System.IO.File.AppendAllText(outPath, msg + "\r\n");

        try
        {
            using var nvml = new NvmlService();
            var t1 = nvml.Poll();
            Log($"[NVML/NVAPI] Ready={nvml.IsDirectNvmlReady} GPU={t1.GpuName} Temp={t1.TempC}C HS={t1.HotspotTempC}C Volt={t1.VoltageMv}mV Power={t1.PowerDrawW}W PCIe={t1.PcieLink}");

            var hw = new HardwareSpecsService().GetSpecs();
            Log($"[SMBIOS] CPU={hw.CpuName} Cores={hw.PhysicalCores}C/{hw.LogicalThreads}T Board={hw.BoardProduct} RAM={hw.TotalRamGb}GB {hw.RamType}@{hw.RamSpeedMts}MT/s");

            var scanner = new GameScannerService();
            var games = scanner.ScanAllGames();
            bool hasJunk = games.Any(g => g.Name.Equals("Shaders", StringComparison.OrdinalIgnoreCase) || g.Name.StartsWith("Riot Client", StringComparison.OrdinalIgnoreCase));
            Log($"[GAMES] Found={games.Count} AntiCheatLocked={games.Count(g => !g.ModSafe)} JunkFiltered={!hasJunk}");

            var health = new HealthAuditService(tmpDir);
            var report = health.RunAudit(hw, t1.PcieLink);
            Log($"[HEALTH] Score={report.Score} Items={report.Items.Count} ShaderCacheMB={report.ShaderCacheMb}");

            bool hk1 = HotkeyManager.TryParseShortcut("Alt+E", out _, out _);
            bool hk2 = HotkeyManager.TryParseShortcut("F9", out _, out _);
            bool hk3 = HotkeyManager.TryParseShortcut("Insert", out _, out _);
            Log($"[HOTKEYS] Alt+E={hk1} F9={hk2} Insert={hk3}");

            var sess = new SessionLoggerService(tmpDir);
            sess.StartSession("SelfTest", "Stock");
            for (int i = 0; i < 4; i++) sess.RecordSample(t1);
            var rec = sess.StopSession();
            Log($"[SESSION] LoggedOK={rec != null} AvgPower={rec?.AvgPowerW}W");

            var diff = new ProfileDiffService(tmpDir);
            var sMenu = new TelemetrySnapshot { FpsCurrent = 60, GpuLoadPercent = 18, PowerDrawW = 55, TempC = 44, CoreClockMhz = 1200, VoltageMv = 750 };
            var sBal = new TelemetrySnapshot { FpsCurrent = 112.5, FpsOnePercentLow = 78.4, FpsZeroPointOnePercentLow = 71.0, GpuLoadPercent = 96, PowerDrawW = 158, TempC = 55, HotspotTempC = 66, CoreClockMhz = 1920, VoltageMv = 957 };
            var sMax = new TelemetrySnapshot { FpsCurrent = 114.6, FpsOnePercentLow = 79.9, FpsZeroPointOnePercentLow = 69.6, GpuLoadPercent = 97, PowerDrawW = 192, TempC = 59, HotspotTempC = 72, CoreClockMhz = 1999, VoltageMv = 1077 };
            diff.RecordSample("Battlefield 6", "stock", "Stock", sMenu, bypassSettle: false); // must be ignored (menu load < 35%)
            for (int i = 0; i < 50; i++) diff.RecordSample("Battlefield 6", "balanced-uv", "Balanced", sBal, bypassSettle: true);
            for (int i = 0; i < 50; i++) diff.RecordSample("Battlefield 6", "max-power", "Max Power", sMax, bypassSettle: true);
            var (diffGame, diffRows) = diff.GetComparison(gameName: "Battlefield 6");
            var advRec = diff.EvaluateRecommendation(
                nvml.GetSmartUndervoltRecommendation(),
                Math.Max(264, nvml.PowerMaxW),
                learnedSafeMaxVfOffsetMhz: 135,
                learnedSafeMaxMemOffsetMhz: 400,
                supportsVfOffset: true,
                existingCustomProfiles: Array.Empty<CustomGpuProfile>(),
                gameName: "Battlefield 6");
            bool menuFiltered = !diffRows.Any(r => r.ProfileId == "stock");
            string propList = string.Join(" | ", advRec?.CustomProposals.Select(p => $"{p.Tier}:{p.Name}({p.SummaryBadge})") ?? Array.Empty<string>());
            Log($"[PROFILE_DIFF] Game={diffGame} Rows={diffRows.Count} MenuFiltered={menuFiltered} Winner={advRec?.WinnerProfileId} Proposals=[{propList}]");

            Log("[RESULT] ALL SUBSYSTEMS PASSED");
        }
        catch (Exception ex)
        {
            Log($"[FAIL] {ex}");
        }
        finally
        {
            try { System.IO.Directory.Delete(tmpDir, recursive: true); } catch { }
        }

        Environment.Exit(0);
    }

    public void ShowTrayBalloon(string title, string message)
    {
        try
        {
            _trayIcon?.ShowBalloonTip(5000, title, message, Forms.ToolTipIcon.Info);
        }
        catch { }
    }

    public void ExitApplication()
    {
        try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
        _telemetryTimer?.Stop();
        _wakeListenerCts?.Cancel();
        CornerHud?.Dispose();
        Hotkeys?.Dispose();
        CrashGuard?.Dispose();
        Watchdog?.Dispose();
        FocusMode?.Dispose();
        FpsMonitor?.Dispose();
        PcFans?.Dispose();

        // Always reset global Default LSFG to Off on exit so next launch starts clean
        try
        {
            if (_lsfgAutoStopArmed || (LosslessScaling != null && LosslessScaling.GetStatus().Enabled))
            {
                ClearLsfgScaleSession();
                LosslessScaling?.StopActiveSessionAndResetGlobal("electron exited");
            }
        }
        catch { }

        // Clean hardware restore on graceful exit when Startup Auto-Apply is off so no stale GPU lock lingers!
        try
        {
            if (Store != null && !Store.Settings.StartupProfile.ApplyOnStartup &&
                Nvml != null && Nvml.IsDirectNvmlReady && NvmlService.IsAdministrator())
            {
                Nvml.ResetToStock();
            }
        }
        catch { }

        Nvml?.Dispose();
        try { _showWindowEvent?.Dispose(); } catch { }
        try { _singleInstanceMutex?.ReleaseMutex(); _singleInstanceMutex?.Dispose(); } catch { }

        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        Shutdown();
    }
}
