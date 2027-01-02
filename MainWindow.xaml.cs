using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ElectronNative.Models;
using ElectronNative.Services;
using Microsoft.Win32;

namespace ElectronNative;

public partial class MainWindow : Window
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private static SolidColorBrush FreezeBrush(byte r, byte g, byte b, byte a = 255)
    {
        var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        br.Freeze();
        return br;
    }

    // Frozen zero-allocation brushes for hot 1-second telemetry ticks
    private static readonly SolidColorBrush BrCyan = FreezeBrush(34, 211, 238);
    private static readonly SolidColorBrush BrGreen = FreezeBrush(52, 211, 153);
    private static readonly SolidColorBrush BrAmber = FreezeBrush(245, 158, 11);
    private static readonly SolidColorBrush BrRose = FreezeBrush(251, 113, 133);
    private static readonly SolidColorBrush BrPurple = FreezeBrush(167, 139, 250);
    private static readonly SolidColorBrush BrSky = FreezeBrush(56, 189, 248);
    private static readonly SolidColorBrush BrWhite = FreezeBrush(248, 250, 252);
    private static readonly SolidColorBrush BrLight = FreezeBrush(226, 232, 240);
    private static readonly SolidColorBrush BrSlate = FreezeBrush(148, 163, 184);
    private static readonly SolidColorBrush BrMuted = FreezeBrush(100, 116, 139);
    private static readonly SolidColorBrush BrDotIdle = FreezeBrush(71, 85, 105);
    private static readonly SolidColorBrush BrCardBg = FreezeBrush(10, 15, 26);
    private static readonly SolidColorBrush BrCardActiveBg = FreezeBrush(15, 31, 49);
    private static readonly SolidColorBrush BrCardBorder = FreezeBrush(28, 38, 57);
    private static readonly SolidColorBrush BrFanActiveBg = FreezeBrush(12, 33, 44);
    private static readonly SolidColorBrush BrOkPillBg = FreezeBrush(11, 34, 29);
    private static readonly SolidColorBrush BrOkPillBorder = FreezeBrush(21, 94, 75);
    private static readonly SolidColorBrush BrWarnPillBg = FreezeBrush(42, 28, 10);
    private static readonly SolidColorBrush BrWarnPillBorder = FreezeBrush(120, 68, 15);
    private static readonly SolidColorBrush BrCritPillBg = FreezeBrush(46, 13, 22);
    private static readonly SolidColorBrush BrCritPillBorder = FreezeBrush(136, 19, 55);
    private static readonly SolidColorBrush BrBadgeOkBorder = FreezeBrush(52, 211, 153, 100);
    private static readonly SolidColorBrush BrBadgeWarnBorder = FreezeBrush(245, 158, 11, 100);
    private static readonly SolidColorBrush BrBadgeCritBorder = FreezeBrush(251, 113, 133, 100);
    private static readonly SolidColorBrush BrBadgeIdleBorder = FreezeBrush(148, 163, 184, 100);

    private static void SetText(TextBlock tb, string text)
    {
        if (!string.Equals(tb.Text, text, StringComparison.Ordinal))
            tb.Text = text;
    }

    private readonly App _app;
    private readonly DispatcherTimer _toastTimer;
    private bool _initializing = true;
    private bool _slidersInitialized;
    private bool _syncingTuningInputs;
    private string? _recordingHotkeyTarget;
    private string _chartMode = "gpu"; // "gpu" | "temp" | "cpu-temp"
    private string _lastOptimizerSig = "";
    private string _lastDiagSeverity = "";
    private int _chartTickCounter;
    private readonly List<TextBlock> _overviewFanValueBoxes = new();
    private readonly Dictionary<string, (TextBlock Primary, TextBlock Sub)> _optimizerTileRefs = new(StringComparer.OrdinalIgnoreCase);
    private UpdateInfo? _latestUpdate;
    private bool _isUpdating;
    private DateTime _lastGamesScanUtc = DateTime.UtcNow;
    private string? _selectedDiffGame;
    private DateTime _lastDiffRenderUtc = DateTime.MinValue;
    private string? _selectedCustomProfileScope;
    private string? _expandedGameExtrasKey;
    private string _lastActiveGameKey = "";
    private bool _draggingVfCurve;
    private bool _vfCurveExpanded;

    public MainWindow(App app)
    {
        _app = app;
        InitializeComponent();

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };
        _toastTimer.Tick += (_, _) =>
        {
            ToastBanner.Visibility = Visibility.Collapsed;
            _toastTimer.Stop();
        };

        _app.TelemetryUpdated += OnTelemetryUpdated;
        _app.OverlayStateChanged += RefreshOverlayUi;
        _app.ProfileChanged += profId => Dispatcher.BeginInvoke(() =>
        {
            HighlightOptimizationGoal();
            UpdateNowPlayingOptimizerUi();
            SyncTuningSlidersToProfile(profId);
            if (_app.Store.Settings.StartupProfile.ApplyOnStartup)
                SyncStartupProfileFromCurrent(armWatchdog: false);
        });
        _app.FocusMode.StateChanged += () => Dispatcher.BeginInvoke(() =>
        {
            RefreshFocusLiveStatus();
            if (TabGames.Visibility == Visibility.Visible)
            {
                _lastActiveGameKey = BuildActiveGameKey();
                RenderGamesList();
                RenderProfileDiffCard(force: true);
                RefreshWinLsfgUi();
            }
        });
        _app.LsfgAutoStopped += () =>
        {
            RefreshWinLsfgUi();
            ShowToast("LSFG auto-closed after leaving the game.");
        };
        _app.SessionLogger.SessionsChanged += () => Dispatcher.BeginInvoke(RenderSessionHistory);
        _app.ProfileDiff.DiffUpdated += () =>
        {
            // Zero-overhead while gaming or minimized: only redraw when Games tab is actually open (max 1x / 3s).
            if ((DateTime.UtcNow - _lastDiffRenderUtc).TotalSeconds < 3.0) return;
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (IsVisible && WindowState != WindowState.Minimized && TabGames.Visibility == Visibility.Visible)
                    RenderProfileDiffCard(force: false);
            });
        };
        _app.CrashGuard.GuardAdjusted += msg => Dispatcher.BeginInvoke(() =>
        {
            PopulateSmartUndervoltCards();
            RefreshWatchdogStatusLabel();
            RenderProfileDiffCard(force: true);
            ShowToast(msg, isError: false);
        });
        _app.CrashGuard.SilentCrashPromptChanged += prompt => Dispatcher.BeginInvoke(() =>
        {
            RefreshSilentCrashBanner();
            if (prompt != null)
                ShowToast($"⚠ {prompt.GameName} exited on {prompt.ProfileLabel} (+{prompt.OldCoreVf} MHz) — open Games tab to step back -15 MHz.", isError: true);
        });
        PreviewKeyDown += MainWindow_PreviewKeyDown;
        Deactivated += (_, _) => CancelHotkeyRecordingIfActive();
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
                _app.TrimWorkingSetForTray();
        };

        SourceInitialized += (_, _) =>
        {
            ApplyWin11DwmPolish();
            CenterOnActiveMonitor();
        };

        // Hide the Admin elevation button when already elevated — keeps titlebar calm
        if (NvmlService.IsAdministrator())
        {
            BtnAdminElevate.Visibility = Visibility.Collapsed;
        }

        LoadSettingsIntoUi();
        PopulateSmartUndervoltCards();
        RenderSavedCustomProfiles();
        SelectTuningSubTab("fans");
        SelectGamesSubTab("library");
        HighlightOptimizationGoal();
        HighlightChartMode();
        SelectTab("overview");
        _initializing = false;
        // Run disk/WMI/EventLog health audit on a real worker thread so the UI never freezes on first open!
        RefreshHealthAuditAsync();

        // One-shot startup update check (4s delay, zero polling, invisible if already latest!)
        _ = Task.Run(async () =>
        {
            await Task.Delay(4000);
            var upd = await UpdateCheckService.CheckOnceAsync();
            if (upd.HasUpdate)
            {
                _latestUpdate = upd;
                _ = Dispatcher.BeginInvoke(() =>
                {
                    BtnUpdateAvailable.Content = $"Update {upd.LatestTag}";
                    BtnUpdateAvailable.Visibility = Visibility.Visible;
                });
            }
        });

        if (_app.Watchdog.CrashWatchdogTriggered)
        {
            ShowToast("Crash Watchdog protected your PC — booted safely in Factory Stock.", isError: false);
        }
    }

    public void CenterOnActiveMonitor()
    {
        try
        {
            var screen = System.Windows.Forms.Screen.FromPoint(System.Windows.Forms.Cursor.Position);
            var area = screen.WorkingArea;
            var dpi = VisualTreeHelper.GetDpi(this);
            double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
            double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

            double leftDip = area.Left / scaleX;
            double topDip = area.Top / scaleY;
            double widthDip = area.Width / scaleX;
            double heightDip = area.Height / scaleY;

            Left = leftDip + Math.Max(0, (widthDip - Width) / 2);
            Top = topDip + Math.Max(0, (heightDip - Height) / 2);
        }
        catch
        {
            var work = SystemParameters.WorkArea;
            Left = work.Left + Math.Max(0, (work.Width - Width) / 2);
            Top = work.Top + Math.Max(0, (work.Height - Height) / 2);
        }
    }

    private void ApplyWin11DwmPolish()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int dark = 1;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE
            int round = 2;
            DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int)); // DWMWA_WINDOW_CORNER_PREFERENCE = Round
        }
        catch { }
    }

    private void ShowToast(string message, bool isError = false)
    {
        TxtToast.Text = message;
        ToastBanner.BorderBrush = isError
            ? new SolidColorBrush(Color.FromRgb(251, 113, 133))
            : new SolidColorBrush(Color.FromRgb(34, 211, 238));
        ToastBanner.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void PopulateSmartUndervoltCards()
    {
        var rec = _app.Nvml.GetSmartUndervoltRecommendation();
        TxtUvArchBadge.Text = _app.Nvml.IsDirectNvmlReady
            ? $"{rec.Architecture} • Direct NVML Ready"
            : "NVIDIA GPU Required";
    }

    private void LoadSettingsIntoUi()
    {
        var ov = _app.Store.Settings.Overlay;
        BtnRecordHudKey.Content = ov.HudHotkey;
        BtnRecordPanelKey.Content = ov.PanelHotkey;
        SideHudKey.Text = ov.HudHotkey;
        SidePanelKey.Text = ov.PanelHotkey;
        double opacityPct = Math.Clamp(Math.Round(ov.Opacity * 100), 0, 100);
        SliderHudOpacity.Value = opacityPct;
        LblHudOpacity.Text = FormatHudOpacityLabel(opacityPct);
        HighlightPositionButton(ov.Position);
        RefreshModularHudPills();

        var fc = _app.Nvml.FanCurve;
        SliderFanLow.Value = fc.FanLowPct;
        SliderFanMid.Value = fc.FanMidPct;
        SliderFanHigh.Value = fc.FanHighPct;
        if (SliderGpuHyst != null) SliderGpuHyst.Value = Math.Clamp(fc.HysteresisC, 0, 6);
        if (SliderGpuRamp != null) SliderGpuRamp.Value = Math.Clamp(fc.RampDelaySeconds, 0, 8);
        UpdateFanLabels();
        var pcCfg = _app.PcFans.Config;
        if (SliderPcHyst != null) SliderPcHyst.Value = Math.Clamp(pcCfg.HysteresisC, 0, 6);
        if (SliderPcRamp != null) SliderPcRamp.Value = Math.Clamp(pcCfg.RampDelaySeconds, 0, 8);
        UpdatePcFanLabels();
        RefreshSilentCrashBanner();
        HighlightGpuFanPreset();

        var pc = _app.PcFans.Config;
        SliderPcFanLow.Value = Math.Clamp(pc.FanLowPct, SliderPcFanLow.Minimum, SliderPcFanLow.Maximum);
        SliderPcFanMid.Value = Math.Clamp(pc.FanMidPct, SliderPcFanMid.Minimum, SliderPcFanMid.Maximum);
        SliderPcFanHigh.Value = Math.Clamp(pc.FanHighPct, SliderPcFanHigh.Minimum, SliderPcFanHigh.Maximum);
        UpdatePcFanLabels();
        HighlightPcFanSourceButton(pc.TempSource);
        HighlightPcFanPreset();
        RefreshPcFansUi();

        // Per-game auto-switching & session logging are always active automatically (all games default to Stock)
        if (!_app.Store.Settings.Focus.Enabled)
        {
            _app.Store.Settings.Focus.Enabled = true;
            _app.Store.Save();
            _app.FocusMode.UpdateConfig(_app.Store.Settings.Focus, _app.DiscoveredGames);
        }

        var sp = _app.Store.Settings.StartupProfile;
        ChkLaunchWithWindows.IsChecked = sp.LaunchWithWindows;
        ChkStartMinimized.IsChecked = sp.StartMinimized;
        ChkStartMinimized.IsEnabled = sp.LaunchWithWindows;
        ChkApplyStartupProfile.IsChecked = sp.ApplyOnStartup;
        ChkAdaptiveGuard.IsChecked = _app.Store.Settings.AdaptiveGuard.Enabled;
        RefreshWatchdogStatusLabel();

        RenderCustomExes();
        RenderProfileDiffCard(force: true);
        RenderSessionHistory();
        RefreshFocusLiveStatus();
        RefreshOverlayUi();
        RefreshPawnIoUi();

        // Offload slow NVAPI DRS (240ms), LSFG XML (35ms), and schtasks query (30ms) off the UI constructor
        Task.Run(() =>
        {
            bool winStartup = _app.Watchdog.IsWindowsStartupEnabled();
            var drsStatus = _app.NvidiaDrs.ReadStatus();
            var lsStatus = _app.LosslessScaling.GetStatus();
            Dispatcher.BeginInvoke(() =>
            {
                bool prev = _initializing;
                _initializing = true;
                ChkLaunchWithWindows.IsChecked = winStartup;
                ChkStartMinimized.IsEnabled = winStartup;
                _initializing = prev;
                ApplyNvidiaDrsStatusToUi(drsStatus);
                ApplyWinLsfgStatusToUi(lsStatus);
            });
        });
    }

    public void RefreshPcFansFromBackground()
    {
        RefreshPcFansUi();
    }

    private void RefreshNvidiaDrsUi()
    {
        Task.Run(() =>
        {
            var st = _app.NvidiaDrs.ReadStatus();
            Dispatcher.BeginInvoke(() => ApplyNvidiaDrsStatusToUi(st));
        });
    }

    private void ApplyNvidiaDrsStatusToUi(NvidiaDrsStatus st)
    {
        NvidiaDrsCard.Visibility = st.Available ? Visibility.Visible : Visibility.Collapsed;
        if (!st.Available) return;

        bool prev = _initializing;
        _initializing = true;
        ChkDrsDlss.IsChecked = st.DlssTransformerEnabled;
        ChkDrsVrrCap.IsChecked = st.FrameRateLimitFps > 0;
        ChkDrsVrrCap.Content = st.FrameRateLimitFps > 0
            ? $"VRR Cap: {st.FrameRateLimitFps} FPS"
            : $"Auto VRR Cap ({st.RecommendedVrrCapFps} FPS)";
        ChkDrsLowLat.IsChecked = st.LowLatencyEnabled;
        ChkDrsShaderCache.IsChecked = st.LargeShaderCacheEnabled;
        ChkDrsShaderCache.Content = st.LargeShaderCacheEnabled
            ? $"Shader Cache: {st.ShaderCacheLabel}"
            : "10 GB Shader Cache";
        TxtDrsSummary.Text = $"{st.MonitorMaxHz} Hz Display • NVAPI DRS Live";
        _initializing = prev;
        UpdateGamesBoostSummary();
    }

    private void ChkDrsDlss_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        var res = _app.NvidiaDrs.SetDlssTransformerOverride(ChkDrsDlss.IsChecked == true);
        ShowToast(res.Message, !res.Ok);
        RefreshNvidiaDrsUi();
    }

    private void ChkDrsVrrCap_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        var res = _app.NvidiaDrs.SetAutoVrrFpsCap(ChkDrsVrrCap.IsChecked == true);
        ShowToast(res.Message, !res.Ok);
        RefreshNvidiaDrsUi();
    }

    private void ChkDrsLowLat_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        var res = _app.NvidiaDrs.SetLowLatencyDriverMode(ChkDrsLowLat.IsChecked == true);
        ShowToast(res.Message, !res.Ok);
        RefreshNvidiaDrsUi();
    }

    private void ChkDrsShaderCache_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        var res = _app.NvidiaDrs.SetLargeShaderCache(ChkDrsShaderCache.IsChecked == true);
        ShowToast(res.Message, !res.Ok);
        RefreshNvidiaDrsUi();
    }

    private void RefreshWinLsfgUi()
    {
        if (WinLsfgCard == null) return;
        Task.Run(() =>
        {
            var st = _app.LosslessScaling.GetStatus();
            Dispatcher.BeginInvoke(() => ApplyWinLsfgStatusToUi(st));
        });
    }

    private void ApplyWinLsfgStatusToUi(WindowsLsfgStatus st)
    {
        if (WinLsfgCard == null) return;
        bool prev = _initializing;
        _initializing = true;

        if (!st.Installed)
        {
            TxtWinLsfgStatus.Text = "Not Installed";
            TxtWinLsfgStatus.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));
            BadgeWinLsfgStatus.Background = new SolidColorBrush(Color.FromRgb(18, 30, 51));
            BadgeWinLsfgStatus.BorderBrush = new SolidColorBrush(Color.FromRgb(35, 48, 71));
            TxtWinLsfgSub.Text = "Install Lossless Scaling on Steam to enable 1-click per-game 2×/3× Frame Generation.";
            ChkWinLsfgEnabled.Visibility = Visibility.Collapsed;
            BtnWinLsfgModel40.Visibility = Visibility.Collapsed;
            BtnWinLsfgModel31.Visibility = Visibility.Collapsed;
            BtnWinLsfgScale.Visibility = Visibility.Collapsed;
            BtnWinLsfgAdvanced.Visibility = Visibility.Collapsed;
            BtnWinLsfgOpen.Visibility = Visibility.Collapsed;
            WinLsfgAdvancedPanel.Visibility = Visibility.Collapsed;
            _initializing = prev;
            return;
        }

        ChkWinLsfgEnabled.Visibility = Visibility.Visible;
        ChkWinLsfgEnabled.IsChecked = st.Enabled;
        BtnWinLsfgModel31.Visibility = Visibility.Visible;
        BtnWinLsfgScale.Visibility = Visibility.Visible;
        BtnWinLsfgAdvanced.Visibility = Visibility.Visible;
        BtnWinLsfgOpen.Visibility = Visibility.Visible;
        BtnWinLsfgTray.Content = st.IsRunning ? "Reload Tray" : "Start Tray";
        bool is40 = string.Equals(st.PreferredModel, "LSFG4", StringComparison.OrdinalIgnoreCase);
        TxtWinLsfgTitle.Text = "Lossless Scaling";
        BtnWinLsfgModel40.Visibility = st.SupportsLsfg4 ? Visibility.Visible : Visibility.Collapsed;

        var liveT = _app.LatestTelemetry;
        bool lsfgLive = liveT.IsLsfgActive && liveT.FpsCurrent > 0;
        string lsfgFpsTxt = liveT.FpsBaseCurrent > 0
            ? $"{liveT.FpsBaseCurrent:F0}→{liveT.FpsCurrent:F0} FPS"
            : $"{liveT.FpsCurrent:F0} FPS";
        string lsfgSrcTag = FpsMonitorService.IsBrowserExe(liveT.ActivePresentProcess) ? " · Browser" : "";
        double liveVramPct = liveT.VramTotalMb > 0 ? (liveT.VramUsedMb * 100.0 / liveT.VramTotalMb) : 0;
        bool lsfgGpuStarved = lsfgLive && liveT.GpuLoadPercent >= 96;
        bool lsfgVramStarved = lsfgLive && liveVramPct >= 92;

        if (lsfgGpuStarved || lsfgVramStarved)
        {
            string warnMetric = lsfgVramStarved ? $"VRAM {Math.Round(liveVramPct)}%" : $"GPU {liveT.GpuLoadPercent}%";
            TxtWinLsfgStatus.Text = $"⚠ {lsfgFpsTxt}{lsfgSrcTag} · {warnMetric}";
            TxtWinLsfgStatus.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36));
            BadgeWinLsfgStatus.Background = new SolidColorBrush(Color.FromRgb(39, 27, 9));
            BadgeWinLsfgStatus.BorderBrush = new SolidColorBrush(Color.FromRgb(217, 119, 6));
        }
        else if (lsfgLive)
        {
            TxtWinLsfgStatus.Text = $"● {lsfgFpsTxt}{lsfgSrcTag}";
            TxtWinLsfgStatus.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
            BadgeWinLsfgStatus.Background = new SolidColorBrush(Color.FromRgb(11, 34, 29));
            BadgeWinLsfgStatus.BorderBrush = new SolidColorBrush(Color.FromRgb(21, 94, 75));
        }
        else if (st.Enabled)
        {
            TxtWinLsfgStatus.Text = st.IsRunning ? "● Ready" : "On";
            TxtWinLsfgStatus.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
            BadgeWinLsfgStatus.Background = new SolidColorBrush(Color.FromRgb(11, 34, 29));
            BadgeWinLsfgStatus.BorderBrush = new SolidColorBrush(Color.FromRgb(21, 94, 75));
        }
        else
        {
            TxtWinLsfgStatus.Text = "Off";
            TxtWinLsfgStatus.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));
            BadgeWinLsfgStatus.Background = new SolidColorBrush(Color.FromRgb(18, 30, 51));
            BadgeWinLsfgStatus.BorderBrush = new SolidColorBrush(Color.FromRgb(35, 48, 71));
        }

        bool isAdaptive = string.Equals(st.Mode, "ADAPTIVE", StringComparison.OrdinalIgnoreCase);
        string modeShort = isAdaptive ? $"Adaptive {st.AdaptiveTargetFps} FPS" : $"Fixed {st.Multiplier}×";
        string profNote = st.GameProfileCount > 0 ? $"{st.GameProfileCount} game{(st.GameProfileCount == 1 ? "" : "s")} configured" : "Pick LSFG 2× or 3× on any game in My Games";
        TxtWinLsfgSub.Text = lsfgVramStarved
            ? $"⚠ VRAM at {liveT.VramUsedMb / 1024.0:F1}/{liveT.VramTotalMb / 1024.0:F0} GB — drop Textures 1 notch or switch to 3.1."
            : (lsfgGpuStarved
                ? $"⚠ GPU at {liveT.GpuLoadPercent}% — cap base FPS (45–60) or switch to 3.1."
                : (!st.Enabled
                    ? $"Off · {modeShort} ready · {profNote}"
                    : $"{(is40 ? "LSFG 4.0" : "LSFG 3.1")} · {modeShort} · {(st.PacingMode == "smooth" ? "Smooth Pacing" : "Low-Lat")}"));

        void StylePill(Button b, bool active, Color accent)
        {
            b.BorderBrush = new SolidColorBrush(active ? accent : Color.FromRgb(35, 48, 71));
            b.Background = new SolidColorBrush(active ? Color.FromArgb(34, accent.R, accent.G, accent.B) : Color.FromRgb(18, 26, 43));
            b.Foreground = new SolidColorBrush(active ? Color.FromRgb(248, 250, 252) : Color.FromRgb(148, 163, 184));
        }

        var cyan = Color.FromRgb(34, 211, 238);
        var violet = Color.FromRgb(167, 139, 250);

        StylePill(BtnWinLsfgModel40, is40, violet);
        StylePill(BtnWinLsfgModel31, !is40, violet);

        StylePill(BtnWinLsfgMode2x, !isAdaptive && st.Multiplier == 2, cyan);
        StylePill(BtnWinLsfgMode3x, !isAdaptive && st.Multiplier == 3, cyan);
        StylePill(BtnWinLsfgMode4x, !isAdaptive && st.Multiplier == 4, cyan);
        StylePill(BtnWinLsfgModeAdaptive, isAdaptive, violet);

        WinLsfgAdaptiveTargetRow.Visibility = isAdaptive ? Visibility.Visible : Visibility.Collapsed;
        StylePill(BtnWinLsfgTarget120, isAdaptive && st.AdaptiveTargetFps == 120, cyan);
        StylePill(BtnWinLsfgTarget144, isAdaptive && st.AdaptiveTargetFps == 144, cyan);
        StylePill(BtnWinLsfgTarget180, isAdaptive && st.AdaptiveTargetFps == 180, cyan);
        StylePill(BtnWinLsfgTarget240, isAdaptive && st.AdaptiveTargetFps == 240, cyan);
        if (!TxtWinLsfgTargetFps.IsKeyboardFocused)
            TxtWinLsfgTargetFps.Text = st.AdaptiveTargetFps.ToString();

        StylePill(BtnWinLsfgFlow50, st.FlowScale == 50, cyan);
        StylePill(BtnWinLsfgFlow75, st.FlowScale == 75, cyan);
        StylePill(BtnWinLsfgFlow90, st.FlowScale == 90, cyan);
        StylePill(BtnWinLsfgFlow100, st.FlowScale == 100, cyan);

        bool isSmoothPace = st.PacingMode == "smooth";
        StylePill(BtnWinLsfgPaceSmooth, isSmoothPace, cyan);
        StylePill(BtnWinLsfgPaceLowLat, !isSmoothPace, cyan);

        bool isWgc = string.Equals(st.CaptureApi, "WGC", StringComparison.OrdinalIgnoreCase);
        StylePill(BtnWinLsfgCapWgc, isWgc, cyan);
        StylePill(BtnWinLsfgCapDxgi, !isWgc, cyan);

        ChkWinLsfgPerf.IsChecked = !is40 && st.PerformanceMode;
        ChkWinLsfgPerf.IsEnabled = !is40;
        ChkWinLsfgPerf.Opacity = is40 ? 0.45 : 1.0;
        ChkWinLsfgPerf.Content = is40 ? "Perf Mode (3.1 only)" : "Perf Mode";
        ChkWinLsfgPerf.ToolTip = is40
            ? "Performance Mode only applies to LSFG 3.1 — LSFG 4.0 does not have a Performance Mode."
            : "Lighter optical-flow model for LSFG 3.1 (saves GPU & VRAM)";
        ChkWinLsfgGsync.IsChecked = st.GsyncSupport;
        ChkWinLsfgHdr.IsChecked = st.HdrSupport;
        ChkWinLsfgAutoTray.IsChecked = _app.Store.Settings.Focus.AutoLaunchLosslessScaling;

        bool cloudTune = _app.Store.Settings.Focus.LsfgCloudBrowserTuning;
        ChkWinLsfgCloudTune.IsChecked = cloudTune;
        TxtWinLsfgCloudHint.Visibility = cloudTune ? Visibility.Visible : Visibility.Collapsed;
        TxtWinLsfgCloudPill.Text = cloudTune
            ? $"{st.CaptureApi} · {(isAdaptive ? $"Adaptive {st.AdaptiveTargetFps}" : $"{st.Multiplier}×")} · {st.FlowScale}% Flow · {(st.HdrSupport ? "HDR On" : "HDR Off")} · Lat 1"
            : "Luna · GeForce NOW · Browser";
        TxtWinLsfgCloudPill.Foreground = new SolidColorBrush(cloudTune ? cyan : Color.FromRgb(100, 116, 139));

        _initializing = prev;
        UpdateGamesBoostSummary();
    }

    private void UpdateGamesBoostSummary()
    {
        if (TxtGamesBoostSummary == null) return;
        var chips = new List<string>();
        var drs = _app.NvidiaDrs.ReadStatus();
        if (drs.Available)
        {
            if (drs.DlssTransformerEnabled) chips.Add("DLSS Latest");
            if (drs.FrameRateLimitFps > 0) chips.Add($"{drs.FrameRateLimitFps} FPS Cap");
            if (drs.LowLatencyEnabled) chips.Add("Low Latency");
            if (drs.LargeShaderCacheEnabled) chips.Add($"{drs.ShaderCacheLabel} Cache");
        }
        var ls = _app.LosslessScaling.GetStatus();
        if (ls.Installed && ls.Enabled)
            chips.Add(string.Equals(ls.PreferredModel, "LSFG4", StringComparison.OrdinalIgnoreCase) ? "LSFG 4.0" : "LSFG 3.1");

        TxtGamesBoostSummary.Text = chips.Count > 0 ? string.Join(" · ", chips) : "All Global Overrides Off";
        TxtGamesBoostSummary.Foreground = new SolidColorBrush(chips.Count > 0 ? Color.FromRgb(52, 211, 153) : Color.FromRgb(148, 163, 184));
    }

    private void BtnWinLsfgAdvanced_Click(object sender, RoutedEventArgs e)
    {
        bool show = WinLsfgAdvancedPanel.Visibility != Visibility.Visible;
        WinLsfgAdvancedPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        BtnWinLsfgAdvanced.Content = show ? "Advanced ▴" : "Advanced ▾";
    }

    private void ShowWinLsfgToast((bool Ok, string Message) res, bool safeReload)
    {
        string msg = res.Message;
        if (res.Ok && !safeReload && LosslessScalingService.IsProcessRunning())
            msg += " — open Advanced → Reload Tray to apply mid-game";
        ShowToast(msg, !res.Ok);
    }

    private async void ChkWinLsfgEnabled_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        bool wantOn = ChkWinLsfgEnabled.IsChecked == true;
        bool cloudTune = _app.Store.Settings.Focus.LsfgCloudBrowserTuning;
        if (!wantOn) _app.ClearLsfgScaleSession();
        bool safeReload = !_app.FocusMode.IsSessionActive;
        int hz = NvidiaDrsService.GetMonitorMaxHz();
        var res = await Task.Run(() =>
        {
            var r = !wantOn
                ? _app.LosslessScaling.ApplyPreset("off", hz, reloadIfRunning: safeReload)
                : (cloudTune
                    ? _app.LosslessScaling.ApplyCloudBrowserTuning(enableActive: true, reloadIfRunning: safeReload, preserveUserTuning: true)
                    : _app.LosslessScaling.EnableDefaultWithCurrentTuning(reloadIfRunning: safeReload));
            if (r.Ok && wantOn && !LosslessScalingService.IsProcessRunning())
                _app.LosslessScaling.EnsureRunningMinimized();
            return r;
        });
        ShowWinLsfgToast(res, safeReload);
        RefreshWinLsfgUi();
    }

    private async void BtnWinLsfgMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        bool safeReload = !_app.FocusMode.IsSessionActive;
        string mode = "FIXED";
        int? mult = null;
        int? targetFps = null;
        if (tag.Equals("ADAPTIVE", StringComparison.OrdinalIgnoreCase))
        {
            mode = "ADAPTIVE";
            // If current target looks unconfigured or pegged at raw 360Hz, suggest a clean cloud/gaming target (180 on 360Hz, else min(hz-3, 180))
            var cur = _app.LosslessScaling.GetStatus();
            if (cur.AdaptiveTargetFps >= 300 || cur.AdaptiveTargetFps < 60)
            {
                int hz = NvidiaDrsService.GetMonitorMaxHz();
                targetFps = hz >= 300 ? 180 : Math.Clamp(hz - 3, 60, 240);
            }
        }
        else if (tag.StartsWith("FIXED:", StringComparison.OrdinalIgnoreCase) && int.TryParse(tag[6..], out int m))
        {
            mode = "FIXED";
            mult = m;
        }
        var res = await Task.Run(() => _app.LosslessScaling.SetFrameGenMode(mode, mult, targetFps, reloadIfRunning: safeReload));
        ShowWinLsfgToast(res, safeReload);
        RefreshWinLsfgUi();
    }

    private async void BtnWinLsfgTargetPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string raw } || !int.TryParse(raw, out int target)) return;
        await ApplyWinLsfgAdaptiveTargetAsync(target);
    }

    private async void BtnWinLsfgTargetApply_Click(object sender, RoutedEventArgs e)
    {
        await ApplyWinLsfgCustomTargetFromTextBoxAsync();
    }

    private async void TxtWinLsfgTargetFps_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
        {
            e.Handled = true;
            await ApplyWinLsfgCustomTargetFromTextBoxAsync();
        }
    }

    private async Task ApplyWinLsfgCustomTargetFromTextBoxAsync()
    {
        if (!int.TryParse(TxtWinLsfgTargetFps.Text?.Trim(), out int target) || target < 30 || target > 500)
        {
            ShowToast("Enter a Target FPS between 30 and 500.", isError: true);
            RefreshWinLsfgUi();
            return;
        }
        await ApplyWinLsfgAdaptiveTargetAsync(target);
    }

    private async Task ApplyWinLsfgAdaptiveTargetAsync(int targetFps)
    {
        bool safeReload = !_app.FocusMode.IsSessionActive;
        var res = await Task.Run(() => _app.LosslessScaling.SetFrameGenMode("ADAPTIVE", adaptiveTargetFps: targetFps, reloadIfRunning: safeReload));
        ShowWinLsfgToast(res, safeReload);
        RefreshWinLsfgUi();
    }

    private async void BtnWinLsfgPacing_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string pm }) return;
        bool safeReload = !_app.FocusMode.IsSessionActive;
        var res = await Task.Run(() => _app.LosslessScaling.SetPacingMode(pm, reloadIfRunning: safeReload));
        ShowWinLsfgToast(res, safeReload);
        RefreshWinLsfgUi();
    }

    private async void BtnWinLsfgCapture_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string api }) return;
        bool safeReload = !_app.FocusMode.IsSessionActive;
        var res = await Task.Run(() => _app.LosslessScaling.SetCaptureApi(api, reloadIfRunning: safeReload));
        ShowWinLsfgToast(res, safeReload);
        RefreshWinLsfgUi();
    }

    private async void BtnWinLsfgModel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string model }) return;
        bool safeReload = !_app.FocusMode.IsSessionActive;
        var res = await Task.Run(() => _app.LosslessScaling.SetModel(model, reloadIfRunning: safeReload));
        ShowWinLsfgToast(res, safeReload);
        RefreshWinLsfgUi();
    }

    private async void BtnWinLsfgFlow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string raw } || !int.TryParse(raw, out int flow)) return;
        bool safeReload = !_app.FocusMode.IsSessionActive;
        var res = await Task.Run(() => _app.LosslessScaling.UpdateDefaultProfile(flowScale: flow, reloadIfRunning: safeReload, label: $"LSFG Flow Scale → {flow}%"));
        ShowWinLsfgToast(res, safeReload);
        RefreshWinLsfgUi();
    }

    private async void ChkWinLsfgOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        bool safeReload = !_app.FocusMode.IsSessionActive;
        bool? perf = ChkWinLsfgPerf.IsEnabled ? (ChkWinLsfgPerf.IsChecked == true) : null;
        bool gsync = ChkWinLsfgGsync.IsChecked == true;
        bool hdr = ChkWinLsfgHdr.IsChecked == true;
        var res = await Task.Run(() => _app.LosslessScaling.UpdateDefaultProfile(
            performanceMode: perf,
            gsyncSupport: gsync,
            hdrSupport: hdr,
            reloadIfRunning: safeReload,
            label: "LSFG global options saved"));
        ShowWinLsfgToast(res, safeReload);
        RefreshWinLsfgUi();
    }

    private async void ChkWinLsfgCloudTune_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        bool wantCloud = ChkWinLsfgCloudTune.IsChecked == true;
        _app.Store.Settings.Focus.LsfgCloudBrowserTuning = wantCloud;
        _app.Store.Save();

        if (wantCloud)
        {
            bool safeReload = !_app.FocusMode.IsSessionActive;
            var res = await Task.Run(() => _app.LosslessScaling.ApplyCloudBrowserTuning(enableActive: false, reloadIfRunning: safeReload));
            ShowWinLsfgToast(res, safeReload);
        }
        else
        {
            ShowToast("Cloud / Browser Tuning off — Scale (5s) will use standard LSFG settings.");
        }
        RefreshWinLsfgUi();
    }

    private void ChkWinLsfgAutoTray_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        _app.Store.Settings.Focus.AutoLaunchLosslessScaling = ChkWinLsfgAutoTray.IsChecked == true;
        _app.Store.Save();
        _app.FocusMode.UpdateConfig(_app.Store.Settings.Focus, _app.DiscoveredGames);
        ShowToast(_app.Store.Settings.Focus.AutoLaunchLosslessScaling
            ? "Lossless Scaling will auto-start in tray for LSFG games."
            : "Auto-Launch Tray disabled.");
    }

    private async void BtnWinLsfgTray_Click(object sender, RoutedEventArgs e)
    {
        BtnWinLsfgTray.IsEnabled = false;
        try
        {
            var res = await Task.Run(() =>
            {
                var st = _app.LosslessScaling.GetStatus();
                return st.IsRunning ? _app.LosslessScaling.ReloadMinimized() : _app.LosslessScaling.LaunchApp(minimized: true);
            });
            ShowToast(res.Message, !res.Ok);
            RefreshWinLsfgUi();
        }
        finally { BtnWinLsfgTray.IsEnabled = true; }
    }

    private System.Threading.CancellationTokenSource? _lsfgScaleCts;

    private async void BtnWinLsfgScale_Click(object sender, RoutedEventArgs e)
    {
        if (_lsfgScaleCts != null)
        {
            _lsfgScaleCts.Cancel();
            _lsfgScaleCts.Dispose();
            _lsfgScaleCts = null;
            BtnWinLsfgScale.Content = "Scale (5s)";
            ShowToast("Scale countdown cancelled.");
            return;
        }

        var cts = new System.Threading.CancellationTokenSource();
        _lsfgScaleCts = cts;
        BtnWinLsfgScale.Content = "Arming…";
        try
        {
            int hz = NvidiaDrsService.GetMonitorMaxHz();
            bool cloudTune = _app.Store.Settings.Focus.LsfgCloudBrowserTuning;
            var armRes = await Task.Run(() =>
            {
                var st = _app.LosslessScaling.GetStatus();
                if (!st.Installed)
                    return (false, "Lossless Scaling is not installed.");
                if (cloudTune)
                {
                    var cloudRes = _app.LosslessScaling.ApplyCloudBrowserTuning(enableActive: true, reloadIfRunning: st.IsRunning, preserveUserTuning: true);
                    if (!cloudRes.Ok) return cloudRes;
                }
                else if (!st.Enabled)
                {
                    var enRes = _app.LosslessScaling.EnableDefaultWithCurrentTuning(reloadIfRunning: st.IsRunning);
                    if (!enRes.Ok) return enRes;
                }
                if (!LosslessScalingService.IsProcessRunning())
                    return _app.LosslessScaling.EnsureRunningMinimized();
                return (true, "Lossless Scaling ready.");
            });

            if (!armRes.Item1)
            {
                ShowToast(armRes.Item2, isError: true);
                return;
            }

            RefreshWinLsfgUi();
            ShowToast("Click your browser or game window (e.g. Amazon Luna) — scaling in 5s…");
            for (int sec = 5; sec >= 1; sec--)
            {
                BtnWinLsfgScale.Content = $"{sec}s…";
                await Task.Delay(1000, cts.Token);
            }

            BtnWinLsfgScale.Content = "Scaling…";
            var trig = await Task.Run(() => _app.LosslessScaling.TriggerScaleHotkey());
            if (trig.Ok)
                _app.RegisterLsfgScaleSession(trig.TargetHwnd, trig.TargetPid, trig.TargetIsCloudBrowser);
            ShowToast(trig.Message, !trig.Ok);
            RefreshWinLsfgUi();
        }
        catch (OperationCanceledException)
        {
            // Cancelled cleanly by user clicking the button again
        }
        finally
        {
            if (ReferenceEquals(_lsfgScaleCts, cts))
            {
                _lsfgScaleCts.Dispose();
                _lsfgScaleCts = null;
            }
            BtnWinLsfgScale.Content = "Scale (5s)";
        }
    }

    private async void BtnWinLsfgOpen_Click(object sender, RoutedEventArgs e)
    {
        BtnWinLsfgOpen.IsEnabled = false;
        try
        {
            var res = await Task.Run(() => _app.LosslessScaling.LaunchApp(minimized: false));
            ShowToast(res.Message, !res.Ok);
            RefreshWinLsfgUi();
        }
        finally { BtnWinLsfgOpen.IsEnabled = true; }
    }

    private void RefreshPawnIoUi()
    {
        _app.Nvml.CpuSensors.RefreshPawnIoStatus();
        TxtPawnIoStatus.Text = _app.Nvml.CpuSensors.SensorStatus;
        bool installed = _app.Nvml.CpuSensors.IsPawnIoInstalled;
        BtnInstallPawnIo.Visibility = installed ? Visibility.Collapsed : Visibility.Visible;
        BtnInstallPawnIo.IsEnabled = !installed;
        BtnInstallPawnIo.Content = "Install PawnIO (Optional)";
        PawnIoActiveBadge.Visibility = installed ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void BtnInstallPawnIo_Click(object sender, RoutedEventArgs e)
    {
        BtnInstallPawnIo.IsEnabled = false;
        BtnInstallPawnIo.Content = "Installing...";
        var res = await _app.Nvml.CpuSensors.InstallPawnIoAsync();
        RefreshPawnIoUi();
        if (res.Ok)
        {
            _app.PcFans.Rescan();
            _lastPcFanSig = "";
            RefreshPcFansUi();
        }
        ShowToast(res.Message, !res.Ok);
    }

    private void BtnExportSessions_Click(object sender, RoutedEventArgs e)
    {
        if (_app.SessionLogger.History.Count == 0)
        {
            ShowToast("No completed sessions recorded yet.", isError: true);
            return;
        }
        var dlg = new SaveFileDialog
        {
            Title = "Export Electron Gaming Sessions CSV",
            FileName = $"electron-sessions-{DateTime.Now:yyyy-MM-dd}.csv",
            Filter = "CSV files (*.csv)|*.csv",
        };
        if (dlg.ShowDialog() == true)
        {
            var res = _app.SessionLogger.ExportCsv(dlg.FileName);
            ShowToast(res.Message, !res.Ok);
        }
    }

    private string FormatSessionGameName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "Game";
        string trimmed = raw.Trim();
        // Match against discovered Steam/Epic games by executable name first
        var match = _app.DiscoveredGames.FirstOrDefault(g =>
            !string.IsNullOrWhiteSpace(g.ExeName) &&
            (g.ExeName.Equals(trimmed, StringComparison.OrdinalIgnoreCase) ||
             g.ExeName.Equals(trimmed + ".exe", StringComparison.OrdinalIgnoreCase)));
        if (match != null) return match.Name;

        string clean = trimmed
            .Replace("-Win64-Shipping", "", StringComparison.OrdinalIgnoreCase)
            .Replace("-WinGDK-Shipping", "", StringComparison.OrdinalIgnoreCase)
            .Replace(".exe", "", StringComparison.OrdinalIgnoreCase);

        return clean.ToLowerInvariant() switch
        {
            "bf6" or "bf2042" => "Battlefield 6",
            "discovery-d" or "discovery" => "THE FINALS",
            "ride" => "RV There Yet?",
            _ => clean,
        };
    }

    private string FormatSessionProfileName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "Stock";
        var custom = _app.Store.Settings.CustomProfiles.FirstOrDefault(c =>
            c.Id.Equals(raw, StringComparison.OrdinalIgnoreCase) || c.Name.Equals(raw, StringComparison.OrdinalIgnoreCase));
        if (custom != null) return custom.Name;
        return raw.Trim().ToLowerInvariant() switch
        {
            "stock" or "quiet-uv" or "uv-cool" or "silent-cool" or "balanced-uv" or "uv-sweet" or "balanced"
                or "max-power" or "uv-perf" or "max-perf" or "max-fps" or "best-graphics" => NvmlService.GetProfileDisplayName(raw),
            _ => raw,
        };
    }

    private void BtnExportProfileDiff_Click(object sender, RoutedEventArgs e)
    {
        var (game, rows) = _app.ProfileDiff.GetComparison(gameName: _selectedDiffGame, minProfiles: 1);
        if (rows.Count == 0)
        {
            ShowToast("Play a game for a few seconds first to record telemetry.", isError: true);
            return;
        }
        var dlg = new SaveFileDialog
        {
            Title = "Export Profile Diff CSV",
            FileName = $"electron-diff-{DateTime.Now:yyyyMMdd-HHmm}.csv",
            Filter = "CSV File (*.csv)|*.csv",
        };
        if (dlg.ShowDialog() == true)
        {
            _app.ProfileDiff.ExportCsv(dlg.FileName, game);
            ShowToast($"Exported {rows.Count}-profile diff for {game} to CSV.");
        }
    }

    private void BtnClearProfileDiff_Click(object sender, RoutedEventArgs e)
    {
        string? targetGame = _selectedDiffGame;
        if (string.IsNullOrWhiteSpace(targetGame))
            targetGame = _app.ProfileDiff.GetComparison().GameName;

        _app.ProfileDiff.Clear(string.IsNullOrWhiteSpace(targetGame) ? null : targetGame);
        _selectedDiffGame = null;
        RenderProfileDiffCard(force: true);
        ShowToast(string.IsNullOrWhiteSpace(targetGame)
            ? "Cleared recorded profile comparisons."
            : $"Cleared profile comparison for {targetGame}.");
    }

    private void RenderProfileDiffCard(bool force = false)
    {
        if (ProfileDiffCard == null || ProfileDiffRowsPanel == null) return;
        if (!force && (DateTime.UtcNow - _lastDiffRenderUtc).TotalSeconds < 2.5) return;
        _lastDiffRenderUtc = DateTime.UtcNow;

        // Only show measured A/B comparison while actively playing AND once 2+ profiles have real data!
        string? liveGame = !string.IsNullOrWhiteSpace(_app.ActiveGame?.Name)
            ? _app.ActiveGame!.Name
            : _app.FocusMode.ActiveGameName;
        if (string.IsNullOrWhiteSpace(liveGame))
        {
            ProfileDiffCard.Visibility = Visibility.Collapsed;
            return;
        }

        var trackedGames = _app.ProfileDiff.GetTrackedGameNames(minSecondsPerProfile: 3, minProfiles: 2);
        string normLive = CustomGpuProfile.NormalizeGameToken(liveGame);
        string? matchedGame = trackedGames.FirstOrDefault(g =>
            CustomGpuProfile.NormalizeGameToken(g).Equals(normLive, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(matchedGame))
        {
            ProfileDiffCard.Visibility = Visibility.Collapsed;
            return;
        }

        _selectedDiffGame = matchedGame;

        var (game, rows) = _app.ProfileDiff.GetComparison(minSecondsPerProfile: 3, gameName: matchedGame, minProfiles: 2);
        if (rows.Count < 2)
        {
            ProfileDiffCard.Visibility = Visibility.Collapsed;
            return;
        }

        var gpuRec = _app.Nvml.GetSmartUndervoltRecommendation();
        var rec = _app.ProfileDiff.EvaluateRecommendation(
            gpuRec,
            _app.Nvml.PowerMaxW,
            _app.CrashGuard.GetEffectiveSafeVfCeiling(game),
            _app.Store.Settings.AdaptiveGuard.LearnedSafeMaxMemOffsetMhz,
            _app.LatestTelemetry.SupportsVfOffset || _app.Nvml.IsNvidia,
            _app.Store.Settings.CustomProfiles,
            game);

        ProfileDiffCard.Visibility = Visibility.Visible;
        TxtProfileDiffTitle.Text = $"Profile Comparison — {game}";
        ProfileDiffRowsPanel.Children.Clear();

        string targetGameName = game;
        foreach (var r in rows)
        {
            bool isWinner = rec is { IsReady: true } &&
                            r.ProfileId.Equals(rec.WinnerProfileId, StringComparison.OrdinalIgnoreCase);

            var row = new Border
            {
                Background = new SolidColorBrush(isWinner
                    ? Color.FromRgb(11, 28, 34)
                    : (r.IsBaseline ? Color.FromRgb(10, 15, 26) : Color.FromRgb(13, 25, 40))),
                BorderBrush = new SolidColorBrush(isWinner
                    ? Color.FromRgb(34, 128, 102)
                    : (r.IsBaseline ? Color.FromRgb(28, 38, 57) : Color.FromRgb(27, 65, 92))),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(14, 9, 14, 9),
                Margin = new Thickness(0, 0, 0, 7),
            };
            var dp = new DockPanel();

            var rightPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(12, 0, 0, 0),
            };
            var deltaColor = r.IsBaseline
                ? Color.FromRgb(148, 163, 184)
                : (r.WattsDelta <= -10 || r.FpsDeltaPct >= 1.0 ? Color.FromRgb(52, 211, 153) : Color.FromRgb(34, 211, 238));
            rightPanel.Children.Add(new TextBlock
            {
                Text = r.DeltaSummary,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(deltaColor),
                VerticalAlignment = VerticalAlignment.Center,
            });
            if (isWinner)
            {
                string winId = r.ProfileId;
                string winLabel = r.ProfileLabel;
                var useBtn = new Button
                {
                    Content = $"Use {winLabel}",
                    Style = (Style)FindResource("PrimaryButton"),
                    Padding = new Thickness(9, 2, 9, 2),
                    FontSize = 10.5,
                    Margin = new Thickness(10, 0, 0, 0),
                    ToolTip = $"Assign {winLabel} to {game} (auto-applies on launch)",
                };
                useBtn.Click += (_, _) => AssignProfileToGameByTitle(targetGameName, winId, winLabel);
                rightPanel.Children.Add(useBtn);
            }
            DockPanel.SetDock(rightPanel, Dock.Right);
            dp.Children.Add(rightPanel);

            var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var titleLine = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            string secLabel = r.HighLoadSeconds >= 20 ? $"{r.HighLoadSeconds}s load" : $"{r.SampleSeconds}s";
            titleLine.Children.Add(new TextBlock
            {
                Text = $"{r.ProfileLabel}   ({secLabel})",
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 8, 0),
            });
            if (isWinner)
            {
                var pill = MakePill("BEST", Color.FromRgb(52, 211, 153), Color.FromRgb(14, 46, 39));
                if (!string.IsNullOrWhiteSpace(rec?.StatisticalNote))
                    pill.ToolTip = rec.StatisticalNote;
                titleLine.Children.Add(pill);
            }
            int provenMins = _app.CrashGuard.GetProvenMinutes(game, r.ProfileId);
            if (provenMins >= AdaptiveCrashGuardService.ProvenThresholdMinutes)
            {
                var pPill = MakePill($"✓ PROVEN {provenMins}m", Color.FromRgb(52, 211, 153), Color.FromRgb(11, 38, 32));
                pPill.ToolTip = $"Survived {provenMins} minutes of crash-free active gameplay in {game}.";
                titleLine.Children.Add(pPill);
            }
            if (r.ThermalThrottlePct >= 10)
                titleLine.Children.Add(MakePill($"THERMAL {r.ThermalThrottlePct}%", Color.FromRgb(251, 113, 133), Color.FromRgb(54, 15, 25)));
            else if (r.PowerThrottlePct >= 25)
                titleLine.Children.Add(MakePill($"PWR LIMIT {r.PowerThrottlePct}%", Color.FromRgb(245, 158, 11), Color.FromRgb(51, 35, 12)));
            left.Children.Add(titleLine);

            string lowPart = r.AvgZeroPointOnePct > 0
                ? $"1% {r.AvgOnePct:F0} • 0.1% {r.AvgZeroPointOnePct:F0}"
                : $"1% {r.AvgOnePct:F0}";
            string voltPart = r.AvgVoltageMv > 0 ? $" • {r.AvgVoltageMv} mV" : "";
            string loadPart = r.AvgGpuLoadPct > 0 ? $" • {r.AvgGpuLoadPct}% GPU" : "";
            left.Children.Add(new TextBlock
            {
                Text = $"{r.AvgFps:F1} FPS ({lowPart})  •  {r.AvgWatts:F0}W  •  {r.AvgTempC:F1}°C  •  {r.AvgClockMhz} MHz{voltPart}{loadPart}",
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                Margin = new Thickness(0, 2, 0, 0),
            });
            dp.Children.Add(left);
            row.Child = dp;
            ProfileDiffRowsPanel.Children.Add(row);
        }
    }

    private void AssignProfileToGameByTitle(string gameName, string profileId, string profileLabel)
    {
        string? exeKey = GameOptimizerService.ResolveExeForGameTitle(gameName, _app.DiscoveredGames, _app.ActiveGame);
        string key = !string.IsNullOrWhiteSpace(exeKey) ? exeKey : gameName;

        // Ensure standalone/EA/non-Steam EXEs (like bf6.exe) are watched by Focus Mode too
        if (!string.IsNullOrWhiteSpace(exeKey))
        {
            bool inLibrary = _app.DiscoveredGames.Any(g =>
                !string.IsNullOrWhiteSpace(g.ExeName) && g.ExeName.Equals(exeKey, StringComparison.OrdinalIgnoreCase));
            bool inCustom = _app.Store.Settings.Focus.CustomExes.Any(x =>
                x.Equals(exeKey, StringComparison.OrdinalIgnoreCase));
            if (!inLibrary && !inCustom)
            {
                _app.Store.Settings.Focus.CustomExes.Add(exeKey);
                _app.FocusMode.UpdateConfig(_app.Store.Settings.Focus, _app.DiscoveredGames);
            }
        }

        var oldKeys = _app.Store.Settings.PerGameProfiles.Keys
            .Where(k => k.Equals(key, StringComparison.OrdinalIgnoreCase) ||
                        k.Equals(gameName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var k in oldKeys) _app.Store.Settings.PerGameProfiles.Remove(k);

        if (!profileId.Equals("stock", StringComparison.OrdinalIgnoreCase))
            _app.Store.Settings.PerGameProfiles[key] = profileId;

        _app.Store.Save();
        RenderCustomExes();
        RenderGamesList();

        // If this game is currently running, apply the assigned profile right away
        if (_app.ActiveGame != null &&
            (_app.ActiveGame.Name.Equals(gameName, StringComparison.OrdinalIgnoreCase) ||
             _app.ActiveGame.ExeName.Equals(key, StringComparison.OrdinalIgnoreCase)))
        {
            ApplyOverviewProfile(profileId);
        }
        else
        {
            ShowToast($"{gameName} → {profileLabel} (auto-applies on launch).");
        }
    }

    private void RenderSessionHistory()
    {
        if (BtnExportSessions != null)
            BtnExportSessions.Visibility = _app.SessionLogger.History.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        SessionsHistoryPanel.Children.Clear();
        if (_app.SessionLogger.History.Count == 0)
        {
            SessionsHistoryPanel.Children.Add(new TextBlock
            {
                Text = "No sessions logged yet — launch any game with Auto-Switch active to record match stats automatically.",
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)),
            });
            return;
        }

        var history = _app.SessionLogger.History;
        for (int idx = 0; idx < Math.Min(8, history.Count); idx++)
        {
            var s = history[idx];
            var prevSameGame = history.Skip(idx + 1).FirstOrDefault(p =>
                FormatSessionGameName(p.GameName).Equals(FormatSessionGameName(s.GameName), StringComparison.OrdinalIgnoreCase) &&
                p.AvgFps > 0);

            var row = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(10, 15, 26)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(28, 38, 57)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(14, 9, 14, 9),
                Margin = new Thickness(0, 0, 0, 7),
            };
            var dp = new DockPanel();

            // Right: vs. Last Match delta pill + duration/date
            var rightStack = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(12, 0, 0, 0),
            };
            if (prevSameGame != null && s.AvgFps > 0)
            {
                double fpsD = Math.Round(s.AvgFps - prevSameGame.AvgFps, 0);
                double wD = Math.Round(s.AvgPowerW - prevSameGame.AvgPowerW, 0);
                var deltaParts = new List<string>();
                if (Math.Abs(fpsD) >= 1) deltaParts.Add($"{fpsD:+0;-0} FPS");
                if (Math.Abs(wD) >= 3) deltaParts.Add($"{wD:+0;-0}W");
                if (deltaParts.Count > 0)
                {
                    bool good = fpsD >= 0 && wD <= 5;
                    var col = good ? Color.FromRgb(52, 211, 153) : Color.FromRgb(251, 113, 133);
                    var pill = MakePill($"vs last: {string.Join(" · ", deltaParts)}", col, good ? Color.FromRgb(14, 46, 39) : Color.FromRgb(54, 15, 25));
                    pill.HorizontalAlignment = HorizontalAlignment.Right;
                    pill.Margin = new Thickness(0, 0, 0, 3);
                    rightStack.Children.Add(pill);
                }
            }
            rightStack.Children.Add(new TextBlock
            {
                Text = $"{s.DurationSeconds / 60}m {s.DurationSeconds % 60}s  •  {s.StartedAt:MMM d, h:mm tt}",
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)),
                HorizontalAlignment = HorizontalAlignment.Right,
            });
            DockPanel.SetDock(rightStack, Dock.Right);
            dp.Children.Add(rightStack);

            // Middle-right: Compact 24-bucket FPS sparkline + amber hitch ticks
            if (s.FpsSparkline != null && s.FpsSparkline.Count >= 3)
            {
                const double sw = 116, sh = 28;
                var sparkCanvas = new Canvas
                {
                    Width = sw,
                    Height = sh,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(12, 0, 4, 0),
                    ToolTip = $"Match FPS Timeline ({s.FpsSparkline.Min()}–{s.FpsSparkline.Max()} FPS · amber dots = hitches)",
                };
                int minV = Math.Max(0, s.FpsSparkline.Min() - 5);
                int maxV = Math.Max(minV + 10, s.FpsSparkline.Max() + 5);
                var pts = new PointCollection();
                for (int i = 0; i < s.FpsSparkline.Count; i++)
                {
                    double x = (i / (double)(s.FpsSparkline.Count - 1)) * sw;
                    double y = sh - ((s.FpsSparkline[i] - minV) / (double)(maxV - minV)) * (sh - 6) - 3;
                    pts.Add(new Point(x, y));
                }
                sparkCanvas.Children.Add(new System.Windows.Shapes.Polyline
                {
                    Points = pts,
                    Stroke = new SolidColorBrush(Color.FromRgb(34, 211, 238)),
                    StrokeThickness = 1.6,
                    StrokeLineJoin = PenLineJoin.Round,
                });
                if (s.HitchBuckets != null)
                {
                    foreach (int bi in s.HitchBuckets)
                    {
                        if (bi < 0 || bi >= pts.Count) continue;
                        var dot = new System.Windows.Shapes.Ellipse
                        {
                            Width = 5,
                            Height = 5,
                            Fill = new SolidColorBrush(Color.FromRgb(251, 191, 36)),
                        };
                        Canvas.SetLeft(dot, pts[bi].X - 2.5);
                        Canvas.SetTop(dot, pts[bi].Y - 2.5);
                        sparkCanvas.Children.Add(dot);
                    }
                }
                var sparkWrap = new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(9, 13, 22)),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(24, 34, 52)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(5, 3, 5, 3),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = sparkCanvas,
                };
                DockPanel.SetDock(sparkWrap, Dock.Right);
                dp.Children.Add(sparkWrap);
            }

            // Left: Game, Profile, Metrics & compact Stutter tag
            var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var head = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            head.Children.Add(new TextBlock
            {
                Text = FormatSessionGameName(s.GameName),
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 8, 0),
            });
            head.Children.Add(MakePill(FormatSessionProfileName(s.GpuProfile), Color.FromRgb(56, 189, 248), Color.FromRgb(14, 38, 56)));
            left.Children.Add(head);

            string low01 = s.ZeroPointOnePctLowFps > 0 ? $" · 0.1% {s.ZeroPointOnePctLowFps:F0}" : "";
            string fpsPart = s.AvgFps > 0 ? $"{s.AvgFps:F0} FPS (1% {s.OnePercentLowFps:F0}{low01}) · " : "";
            string voltPart = s.AvgVoltageMv > 0 ? $" · {s.AvgVoltageMv:F0} mV" : "";
            left.Children.Add(new TextBlock
            {
                Text = $"{fpsPart}{s.AvgPowerW:F0}W · Max {s.MaxGpuTempC}°C{voltPart}",
                FontSize = 11.2,
                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                Margin = new Thickness(0, 2, 0, 0),
            });
            if (!string.IsNullOrWhiteSpace(s.StutterDiagnosis))
            {
                left.Children.Add(new TextBlock
                {
                    Text = s.StutterDiagnosis,
                    FontSize = 10.8,
                    Foreground = s.StutterCount == 0
                        ? new SolidColorBrush(Color.FromRgb(52, 211, 153))
                        : new SolidColorBrush(Color.FromRgb(251, 191, 36)),
                    Margin = new Thickness(0, 2, 0, 0),
                });
            }
            dp.Children.Add(left);
            row.Child = dp;
            SessionsHistoryPanel.Children.Add(row);
        }
    }

    private void RefreshOverlayUi()
    {
        Dispatcher.BeginInvoke(() =>
        {
            bool hudOn = _app.CornerHud.IsVisible;
            bool panelOn = _app.FullOverlay.IsVisible;
            BtnPreviewHud.BorderBrush = hudOn ? BrCyan : BrCardBorder;
            BtnPreviewHud.Foreground = hudOn ? BrCyan : BrLight;
            BtnPreviewPanel.BorderBrush = panelOn ? BrCyan : BrCardBorder;
            BtnPreviewPanel.Foreground = panelOn ? BrCyan : BrLight;

            TxtHotkeyStatus.Text = _app.HotkeyStatusMessage;
            if (_app.FpsMonitor.IsBlockedByAntiCheat)
            {
                TxtFpsEngineBadge.Text = "● Anti-Cheat Locked ETW (Restart Game)";
                TxtFpsEngineBadge.Foreground = BrAmber;
            }
            else
            {
                TxtFpsEngineBadge.Text = _app.FpsMonitor.IsRunning ? "● Native FPS Active" : "● Native FPS Standby";
                TxtFpsEngineBadge.Foreground = _app.FpsMonitor.IsRunning ? BrGreen : BrSlate;
            }

            var ov = _app.Store.Settings.Overlay;
            BtnRecordHudKey.Content = _recordingHotkeyTarget == "hud" ? "Press keys..." : ov.HudHotkey;
            BtnRecordPanelKey.Content = _recordingHotkeyTarget == "panel" ? "Press keys..." : ov.PanelHotkey;
            SideHudKey.Text = ov.HudHotkey;
            SidePanelKey.Text = ov.PanelHotkey;
        });
    }

    private void OnTelemetryUpdated(TelemetrySnapshot t)
    {
        string shortGpu = t.GpuName.Replace("NVIDIA GeForce ", "", StringComparison.OrdinalIgnoreCase);
        string fpsPillText = t.IsLsfgActive && t.FpsBaseCurrent > 0
            ? $"{t.FpsBaseCurrent:F0}→{t.FpsCurrent:F0} FPS (LSFG)"
            : (t.IsLsfgActive ? $"{t.FpsCurrent:F0} FPS (LSFG)" : $"{t.FpsCurrent:F0} FPS");
        SetText(TopGpuPill, t.FpsCurrent > 0
            ? $"{fpsPillText} • {shortGpu} • {t.TempC}°C"
            : $"{shortGpu} • {t.TempC}°C");
        SetText(SideFooterMeta, $"v{UpdateCheckService.CurrentVersion} • Driver {t.DriverVersion} • {t.SelfRamMb:F0} MB");

        if (!_slidersInitialized && t.PowerMaxW > 0)
        {
            _slidersInitialized = true;
            SliderPower.Minimum = Math.Max(50, t.PowerMinW);
            SliderPower.Maximum = Math.Max(t.PowerDefaultW, t.PowerMaxW);
            SliderPower.Value = Math.Clamp(t.PowerLimitW > 0 ? t.PowerLimitW : t.PowerDefaultW, SliderPower.Minimum, SliderPower.Maximum);
            SliderClock.Maximum = Math.Max(2200, t.CoreClockMaxMhz);
            if (t.SupportsVfOffset)
            {
                SliderVfOffset.Value = Math.Clamp(t.CoreVfOffsetMhz, SliderVfOffset.Minimum, SliderVfOffset.Maximum);
                SliderMemOffset.Value = Math.Clamp(t.MemVfOffsetMhz, SliderMemOffset.Minimum, SliderMemOffset.Maximum);
            }
            UpdateTuningBoxFromSlider(SliderPower);
            UpdateTuningBoxFromSlider(SliderVfOffset);
            UpdateTuningBoxFromSlider(SliderMemOffset);
            UpdateTuningBoxFromSlider(SliderClock);
        }

        // Update Undervolt live V/F readout & Visual V/F Curve whenever Undervolt tab is open
        if (TabUndervolt.Visibility == Visibility.Visible)
        {
            string voltStr = t.VoltageMv > 0 ? $" • {t.VoltageMv:F0} mV" : "";
            string hotStr = t.HotspotTempC > 0 ? $" • Hotspot {t.HotspotTempC:F0}°C" : "";
            SetText(TxtLiveVfReadout, t.SupportsVfOffset
                ? $"V/F {(t.CoreVfOffsetMhz >= 0 ? "+" : "")}{t.CoreVfOffsetMhz} MHz{voltStr}{hotStr}"
                : $"{t.CoreClockMhz} MHz{voltStr}{hotStr}");
            SetText(TxtVfCurvePoint, t.VoltageMv > 0
                ? $"  •  Live: {t.VoltageMv:F0} mV @ {t.CoreClockMhz} MHz"
                : $"  •  Live: {t.CoreClockMhz} MHz");
            RenderVfCurveGraph(t);

            string gpuMode = _app.Nvml.FanCurve.Enabled ? "Custom Curve" : "Auto BIOS";
            SetText(TxtGpuFanLive, $"{shortGpu} • {gpuMode} • {t.FanPercent}% • {t.TempC}°C");
            RenderGpuFanCurveGraph(t);
            RenderPcFanCurveGraph(t);
            RefreshPcFansUi();
        }

        if (TabHardware.Visibility == Visibility.Visible)
        {
            RefreshHardwareTab(t);
        }

        // Refresh Games tab PLAYING badge, Focus banner & Smart Profile Advisor whenever active game changes
        // (must run BEFORE the TabOverview early-return so staying on the Games tab always updates on exit/launch!)
        if (TabGames.Visibility == Visibility.Visible)
        {
            string activeKey = BuildActiveGameKey(t);
            if (!string.Equals(activeKey, _lastActiveGameKey, StringComparison.OrdinalIgnoreCase))
            {
                _lastActiveGameKey = activeKey;
                RenderGamesList();
                RenderProfileDiffCard(force: true);
                RefreshFocusLiveStatus();
                RefreshWinLsfgUi();
            }
            else if (t.IsLsfgActive)
            {
                RefreshWinLsfgUi();
            }
        }

        if (TabOverview.Visibility != Visibility.Visible) return;

        SetText(GpuHeaderName, t.GpuName);
        SetText(GpuHeaderSub, $"{t.CpuName}  •  Driver {t.DriverVersion}" + (string.IsNullOrEmpty(t.PcieLink) ? "" : $"  •  {t.PcieLink}"));

        SetText(KpiGpuLoad, $"{t.GpuLoadPercent}%");
        SetText(KpiGpuClock, $"{t.CoreClockMhz} MHz • {t.PState}" + (t.CoreVfOffsetMhz != 0 ? $" ({t.CoreVfOffsetMhz:+#;-#;0})" : ""));
        SetText(KpiTemp, $"{t.TempC}°C");
        var tempBrush = t.TempC >= 82 ? BrRose : (t.TempC >= 74 ? BrAmber : BrGreen);
        if (!ReferenceEquals(KpiTemp.Foreground, tempBrush)) KpiTemp.Foreground = tempBrush;

        SetText(KpiFan, t.HotspotTempC > 0
            ? $"Hotspot {t.HotspotTempC:F0}°C • Fan {t.FanPercent}%"
            : $"Fan {t.FanPercent}% • {(_app.Nvml.FanCurve.Enabled ? "Custom" : "Auto")}");
        SetText(KpiPower, $"{t.PowerDrawW:F0} W");
        SetText(KpiPowerLim, t.VoltageMv > 0
            ? $"{t.VoltageMv:F0} mV • Limit {t.PowerLimitW} W"
            : $"Limit {t.PowerLimitW} W");
        SetText(KpiVram, $"{t.VramUsedMb / 1024.0:F1} GB");
        string cpuTempStr = t.CpuTempAvailable ? $" • {t.CpuTempC:F0}°C" : (t.CpuClockMhz > 0 ? $" @ {t.CpuClockMhz / 1000.0:F2} GHz" : "");
        SetText(KpiCpuRam, $"of {t.VramTotalMb / 1024.0:F0} GB • CPU {t.CpuLoadPercent}%{cpuTempStr}");

        // Calm top status pill — only mutate brushes when severity changes!
        string sev = t.TempC >= 88 ? "critical" : (t.TempC >= 80 || (t.VramTotalMb > 0 && t.VramUsedMb * 100.0 / t.VramTotalMb >= 92) ? "warn" : "ok");
        if (sev != _lastDiagSeverity)
        {
            _lastDiagSeverity = sev;
            if (sev == "critical")
            {
                TxtOverviewStatus.Text = "● Attention Needed";
                TxtOverviewStatus.Foreground = BrRose;
                OverviewStatusPill.Background = BrCritPillBg;
                OverviewStatusPill.BorderBrush = BrCritPillBorder;
            }
            else if (sev == "warn")
            {
                TxtOverviewStatus.Text = "● Advisory";
                TxtOverviewStatus.Foreground = BrAmber;
                OverviewStatusPill.Background = BrWarnPillBg;
                OverviewStatusPill.BorderBrush = BrWarnPillBorder;
            }
            else
            {
                TxtOverviewStatus.Text = "● All Systems Optimal";
                TxtOverviewStatus.Foreground = BrGreen;
                OverviewStatusPill.Background = BrOkPillBg;
                OverviewStatusPill.BorderBrush = BrOkPillBorder;
            }
        }

        _chartTickCounter++;
        UpdateUnifiedChart(t, redrawLine: _chartTickCounter % 2 == 1);
        UpdateOverviewFansStrip(t);
        UpdateNowPlayingOptimizerUi();
    }

    private string BuildActiveGameKey(TelemetrySnapshot? snap = null)
    {
        var t = snap ?? _app.LatestTelemetry;
        return $"{_app.ActiveGame?.Name}|{_app.ActiveGame?.ExeName}|{_app.FocusMode.ActiveGameName}|{t.ActivePresentProcess}";
    }

    private string _lastOverviewFansSig = "";

    private void OverviewFansCard_Click(object sender, MouseButtonEventArgs e)
    {
        SelectTuningSubTab("fans");
        SelectGamesSubTab("library");
        SelectTab("undervolt");
    }

    private void SelectTuningSubTab(string sub)
    {
        bool fans = sub != "profiles";
        if (SubTabFans != null) SubTabFans.Visibility = fans ? Visibility.Visible : Visibility.Collapsed;
        if (SubTabProfiles != null) SubTabProfiles.Visibility = fans ? Visibility.Collapsed : Visibility.Visible;

        if (BtnSubFans != null)
        {
            BtnSubFans.BorderBrush = new SolidColorBrush(fans ? Color.FromRgb(52, 211, 153) : Color.FromRgb(35, 48, 71));
            BtnSubFans.Background = new SolidColorBrush(fans ? Color.FromRgb(11, 38, 34) : Color.FromRgb(18, 26, 43));
            BtnSubFans.Foreground = new SolidColorBrush(fans ? Color.FromRgb(248, 250, 252) : Color.FromRgb(148, 163, 184));
        }
        if (BtnSubProfiles != null)
        {
            BtnSubProfiles.BorderBrush = new SolidColorBrush(!fans ? Color.FromRgb(34, 211, 238) : Color.FromRgb(35, 48, 71));
            BtnSubProfiles.Background = new SolidColorBrush(!fans ? Color.FromRgb(16, 39, 58) : Color.FromRgb(18, 26, 43));
            BtnSubProfiles.Foreground = new SolidColorBrush(!fans ? Color.FromRgb(248, 250, 252) : Color.FromRgb(148, 163, 184));
        }

        if (fans)
        {
            RenderGpuFanCurveGraph(_app.LatestTelemetry);
            RenderPcFanCurveGraph(_app.LatestTelemetry);
        }
    }

    private void BtnSubFans_Click(object sender, RoutedEventArgs e) => SelectTuningSubTab("fans");
    private void BtnSubProfiles_Click(object sender, RoutedEventArgs e) => SelectTuningSubTab("profiles");

    private void SelectGamesSubTab(string sub)
    {
        bool library = sub != "boost";
        if (SubTabGamesList != null) SubTabGamesList.Visibility = library ? Visibility.Visible : Visibility.Collapsed;
        if (SubTabGamesBoost != null) SubTabGamesBoost.Visibility = library ? Visibility.Collapsed : Visibility.Visible;

        if (BtnSubGamesList != null)
        {
            BtnSubGamesList.BorderBrush = new SolidColorBrush(library ? Color.FromRgb(52, 211, 153) : Color.FromRgb(35, 48, 71));
            BtnSubGamesList.Background = new SolidColorBrush(library ? Color.FromRgb(11, 38, 34) : Color.FromRgb(18, 26, 43));
            BtnSubGamesList.Foreground = new SolidColorBrush(library ? Color.FromRgb(248, 250, 252) : Color.FromRgb(148, 163, 184));
        }
        if (BtnSubGamesBoost != null)
        {
            BtnSubGamesBoost.BorderBrush = new SolidColorBrush(!library ? Color.FromRgb(34, 211, 238) : Color.FromRgb(35, 48, 71));
            BtnSubGamesBoost.Background = new SolidColorBrush(!library ? Color.FromRgb(16, 39, 58) : Color.FromRgb(18, 26, 43));
            BtnSubGamesBoost.Foreground = new SolidColorBrush(!library ? Color.FromRgb(248, 250, 252) : Color.FromRgb(148, 163, 184));
        }
        if (!library)
        {
            RefreshNvidiaDrsUi();
            RefreshWinLsfgUi();
        }
    }

    private void BtnSubGamesList_Click(object sender, RoutedEventArgs e) => SelectGamesSubTab("library");
    private void BtnSubGamesBoost_Click(object sender, RoutedEventArgs e) => SelectGamesSubTab("boost");

    private void UpdateOverviewFansStrip(TelemetrySnapshot t)
    {
        if (OverviewFansPanel == null) return;
        var pcChannels = _app.PcFans.GetChannelsSnapshot();
        // Structural signature only (never includes live RPM!) — prevents tearing down WPF elements every second!
        string structSig = $"{_app.Nvml.FanCurve.Enabled}|{string.Join(";", pcChannels.Select(c => $"{c.Name}:{c.IsControlled}:{c.PossiblePump}"))}";
        if (structSig != _lastOverviewFansSig || _overviewFanValueBoxes.Count != pcChannels.Count + 1)
        {
            _lastOverviewFansSig = structSig;
            OverviewFansPanel.Children.Clear();
            _overviewFanValueBoxes.Clear();

            void AddFanChip(string name, string valueText, SolidColorBrush accentBrush, bool activeCustom)
            {
                var chip = new Border
                {
                    Background = activeCustom ? BrFanActiveBg : BrCardBg,
                    BorderBrush = activeCustom ? accentBrush : BrCardBorder,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(7),
                    Padding = new Thickness(9, 4, 9, 4),
                    Margin = new Thickness(0, 2, 6, 2),
                };
                var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                sp.Children.Add(new TextBlock
                {
                    Text = name,
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = accentBrush,
                    Margin = new Thickness(0, 0, 6, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                });
                var valTb = new TextBlock
                {
                    Text = valueText,
                    FontSize = 11,
                    FontWeight = FontWeights.Medium,
                    Foreground = BrLight,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                sp.Children.Add(valTb);
                chip.Child = sp;
                OverviewFansPanel.Children.Add(chip);
                _overviewFanValueBoxes.Add(valTb);
            }

            AddFanChip("GPU", $"{t.FanPercent}%", BrCyan, _app.Nvml.FanCurve.Enabled);
            foreach (var ch in pcChannels)
            {
                string val = ch.Rpm > 0 ? $"{ch.Rpm:N0} RPM" : $"{ch.ControlPercent}%";
                AddFanChip(ch.Name, val, ch.PossiblePump ? BrAmber : BrGreen, ch.IsControlled);
            }
            return;
        }

        // Fast zero-allocation in-place text update!
        SetText(_overviewFanValueBoxes[0], $"{t.FanPercent}%");
        for (int i = 0; i < pcChannels.Count; i++)
        {
            var ch = pcChannels[i];
            SetText(_overviewFanValueBoxes[i + 1], ch.Rpm > 0 ? $"{ch.Rpm:N0} RPM" : $"{ch.ControlPercent}%");
        }
    }

    private void HighlightOptimizationGoal()
    {
        // Active highlight is rendered directly on the 4 clickable Undervolting profile tiles
        _lastOptimizerSig = "";
        UpdateNowPlayingOptimizerUi();
    }

    private void SyncTuningSlidersToProfile(string profileId)
    {
        var custom = _app.Store.Settings.CustomProfiles.FirstOrDefault(c => c.Id.Equals(profileId, StringComparison.OrdinalIgnoreCase));
        string targetId = custom != null ? custom.Id : NvmlService.NormalizeProfileId(profileId);

        if (custom != null)
        {
            SliderVfOffset.Value = Math.Clamp(custom.CoreVfOffsetMhz, SliderVfOffset.Minimum, SliderVfOffset.Maximum);
            SliderClock.Value = Math.Clamp(custom.MaxClockMhz, SliderClock.Minimum, SliderClock.Maximum);
            int w = custom.PowerLimitW > 0 ? custom.PowerLimitW : _app.Nvml.PowerDefaultW;
            SliderPower.Value = Math.Clamp(w, SliderPower.Minimum, SliderPower.Maximum);
            SliderMemOffset.Value = Math.Clamp(custom.MemVfOffsetMhz, SliderMemOffset.Minimum, SliderMemOffset.Maximum);
        }
        else if (targetId == "stock")
        {
            HighlightGpuFanPreset();
            SliderVfOffset.Value = 0;
            SliderClock.Value = 0;
            SliderMemOffset.Value = 0;
            if (_app.LatestTelemetry.PowerDefaultW > 0)
                SliderPower.Value = Math.Clamp(_app.LatestTelemetry.PowerDefaultW, SliderPower.Minimum, SliderPower.Maximum);
        }
        else
        {
            var rec = _app.Nvml.GetSmartUndervoltRecommendation();
            var p = rec.Presets.FirstOrDefault(x => x.Id == targetId);
            if (p != null)
            {
                int targetW = p.PowerLimitPct > 100
                    ? _app.Nvml.PowerMaxW
                    : (int)Math.Round(_app.Nvml.PowerDefaultW * (p.PowerLimitPct / 100.0));
                SliderVfOffset.Value = Math.Clamp(p.CoreVfOffsetMhz, SliderVfOffset.Minimum, SliderVfOffset.Maximum);
                SliderClock.Value = Math.Clamp(p.MaxClockMhz, SliderClock.Minimum, SliderClock.Maximum);
                SliderPower.Value = Math.Clamp(targetW, SliderPower.Minimum, SliderPower.Maximum);
                SliderMemOffset.Value = 0;
            }
        }
    }

    private void ApplyOverviewProfile(string profileId)
    {
        var custom = _app.Store.Settings.CustomProfiles.FirstOrDefault(c => c.Id.Equals(profileId, StringComparison.OrdinalIgnoreCase));
        string targetId = custom != null ? custom.Id : NvmlService.NormalizeProfileId(profileId);
        _lastOptimizerSig = "";
        var res = _app.ApplyUnifiedProfile(targetId);
        if (res.Ok)
            SyncTuningSlidersToProfile(targetId);
        ShowToast(res.Message, !res.Ok);
    }

    private void UpdateNowPlayingOptimizerUi()
    {
        var game = _app.ActiveGame;
        var plan = _app.GameOptimizer.BuildPlan(game, _app.LatestTelemetry, _app.OptimizationGoal);

        if (game != null)
        {
            SetText(TxtNowPlayingTitle, $"Undervolting · {game.Name}");
            if (!ReferenceEquals(DotNowPlaying.Fill, BrGreen)) DotNowPlaying.Fill = BrGreen;
            if (!ReferenceEquals(NowPlayingCard.BorderBrush, BrCyan)) NowPlayingCard.BorderBrush = BrCyan;
        }
        else
        {
            SetText(TxtNowPlayingTitle, "Undervolting");
            if (!ReferenceEquals(DotNowPlaying.Fill, BrDotIdle)) DotNowPlaying.Fill = BrDotIdle;
            if (!ReferenceEquals(NowPlayingCard.BorderBrush, BrCardBorder)) NowPlayingCard.BorderBrush = BrCardBorder;
        }

        var (badgeBrush, badgeBorder) = plan.BottleneckSeverity switch
        {
            "critical" => (BrRose, BrBadgeCritBorder),
            "warn" => (BrAmber, BrBadgeWarnBorder),
            _ => game != null ? (BrGreen, BrBadgeOkBorder) : (BrSlate, BrBadgeIdleBorder),
        };
        SetText(TxtBottleneckBadge, plan.BottleneckBadge);
        if (!ReferenceEquals(TxtBottleneckBadge.Foreground, badgeBrush)) TxtBottleneckBadge.Foreground = badgeBrush;
        if (!ReferenceEquals(BadgeBottleneck.BorderBrush, badgeBorder)) BadgeBottleneck.BorderBrush = badgeBorder;

        var t = _app.LatestTelemetry;
        string vfStr = t.CoreVfOffsetMhz != 0 ? $"Core {t.CoreVfOffsetMhz:+#;-#;0}" : "Stock";
        string memStr = t.MemVfOffsetMhz != 0 ? $" · VRAM {t.MemVfOffsetMhz:+#;-#;0}" : "";
        string voltStr = t.VoltageMv > 0 ? $" · {t.VoltageMv:F0} mV" : "";
        SetText(TxtOptimizerDiagnosis, $"{plan.LiveDiagnosis}   ({vfStr}{memStr}{voltStr})");

        var allCustomProfiles = _app.Store.Settings.CustomProfiles;
        // Show all global custom profiles + any game-only custom profile when that game is running (or currently active)
        var visibleCustomProfiles = allCustomProfiles.Where(cp =>
            !cp.IsGameScoped ||
            cp.Id.Equals(_app.OptimizationGoal, StringComparison.OrdinalIgnoreCase) ||
            (game != null && cp.MatchesGame(game.Name, game.ExeName))).ToList();
        var forecasts = _app.GameOptimizer.EstimateAllProfiles(t, _app.Nvml, _app.OptimizationGoal, visibleCustomProfiles);
        bool isCustomActive = allCustomProfiles.Any(c => c.Id.Equals(_app.OptimizationGoal, StringComparison.OrdinalIgnoreCase));
        string activeProf = isCustomActive ? _app.OptimizationGoal : NvmlService.NormalizeProfileId(_app.OptimizationGoal);

        // Structural signature only — live Watts/mV update in-place without rebuilding WPF cards!
        string structSig = $"{activeProf}|{string.Join(";", forecasts.Select(f => f.ProfileId + ":" + f.Label + ":" + f.DeltaText))}";
        if (structSig != _lastOptimizerSig || _optimizerTileRefs.Count != forecasts.Count)
        {
            _lastOptimizerSig = structSig;
            OptimizerTipsGrid.Children.Clear();
            _optimizerTileRefs.Clear();

            for (int i = 0; i < forecasts.Count; i++)
            {
                var f = forecasts[i];
                bool isActive = f.ProfileId.Equals(activeProf, StringComparison.OrdinalIgnoreCase);
                bool isCustom = f.ProfileId.StartsWith("custom-", StringComparison.OrdinalIgnoreCase);
                var accentBrush = isCustom
                    ? BrAmber
                    : f.ProfileId switch
                    {
                        "quiet-uv" => BrSky,
                        "balanced-uv" => BrGreen,
                        "max-power" => BrPurple,
                        _ => BrLight,
                    };

                int col = i % 4;
                var box = new Border
                {
                    Background = isActive ? BrCardActiveBg : BrCardBg,
                    BorderBrush = isActive ? accentBrush : BrCardBorder,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(9),
                    Padding = new Thickness(11, 9, 11, 9),
                    Margin = new Thickness(col == 0 ? 0 : 4, i >= 4 ? 8 : 0, col == 3 ? 0 : 4, 0),
                    Cursor = Cursors.Hand,
                    ToolTip = $"Click to apply {f.Label}",
                };
                string clickId = f.ProfileId;
                box.MouseLeftButtonUp += (_, _) => ApplyOverviewProfile(clickId);

                var sp = new StackPanel();
                var top = new DockPanel();
                if (isCustom)
                {
                    var delBtn = new Button
                    {
                        Content = "✕",
                        Background = Brushes.Transparent,
                        BorderThickness = new Thickness(0),
                        Foreground = BrMuted,
                        Cursor = Cursors.Hand,
                        FontSize = 10,
                        Padding = new Thickness(4, 0, 0, 0),
                        Margin = new Thickness(4, 0, 0, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                        ToolTip = $"Remove custom profile '{f.Label}'",
                    };
                    string delId = f.ProfileId;
                    delBtn.Click += (_, ev) =>
                    {
                        ev.Handled = true;
                        DeleteCustomProfile(delId);
                    };
                    DockPanel.SetDock(delBtn, Dock.Right);
                    top.Children.Add(delBtn);
                }
                if (!string.IsNullOrEmpty(f.DeltaText))
                {
                    var d = new TextBlock
                    {
                        Text = f.DeltaText,
                        FontSize = 9.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = f.IsMeasured ? BrGreen : BrMuted,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    DockPanel.SetDock(d, Dock.Right);
                    top.Children.Add(d);
                }
                top.Children.Add(new TextBlock
                {
                    Text = f.Label,
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = accentBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
                sp.Children.Add(top);

                var primaryTb = new TextBlock
                {
                    Text = f.PrimaryFpsText,
                    FontSize = 15,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = f.IsMeasured ? BrGreen : BrWhite,
                    Margin = new Thickness(0, 4, 0, 2),
                };
                var subTb = new TextBlock
                {
                    Text = f.SubText,
                    FontSize = 10.5,
                    Foreground = BrSlate,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                sp.Children.Add(primaryTb);
                sp.Children.Add(subTb);
                box.Child = sp;
                OptimizerTipsGrid.Children.Add(box);
                _optimizerTileRefs[f.ProfileId] = (primaryTb, subTb);
            }
            return;
        }

        // Fast zero-allocation in-place update of live Watts · mV on active profile card!
        foreach (var f in forecasts)
        {
            if (_optimizerTileRefs.TryGetValue(f.ProfileId, out var refs))
            {
                SetText(refs.Primary, f.PrimaryFpsText);
                SetText(refs.Sub, f.SubText);
            }
        }
    }

    private void UpdateUnifiedChart(TelemetrySnapshot t, bool redrawLine = true)
    {
        if (_chartMode == "gpu")
        {
            SetText(TxtChartTitle, "Live GPU Utilization");
            SetText(TxtChartCurrent, $"{t.GpuLoadPercent}%");
            if (!ReferenceEquals(TxtChartCurrent.Foreground, BrCyan)) TxtChartCurrent.Foreground = BrCyan;
            if (!ReferenceEquals(MainChartLine.Stroke, BrCyan)) MainChartLine.Stroke = BrCyan;
            if (redrawLine) RenderChart(MainChartCanvas, MainChartLine, _app.TelemetryHistory, static x => x.GpuLoadPercent, 0, 100);
        }
        else if (_chartMode == "cpu-temp")
        {
            SetText(TxtChartTitle, "Live CPU Package Temperature");
            SetText(TxtChartCurrent, t.CpuTempAvailable ? $"{t.CpuTempC:F0}°C" : "Install PawnIO");
            if (!ReferenceEquals(TxtChartCurrent.Foreground, BrAmber)) TxtChartCurrent.Foreground = BrAmber;
            if (!ReferenceEquals(MainChartLine.Stroke, BrAmber)) MainChartLine.Stroke = BrAmber;
            if (redrawLine) RenderChart(MainChartCanvas, MainChartLine, _app.TelemetryHistory, static x => x.CpuTempC, 25, 100);
        }
        else
        {
            SetText(TxtChartTitle, "Live GPU Temperature");
            SetText(TxtChartCurrent, $"{t.TempC}°C");
            if (!ReferenceEquals(TxtChartCurrent.Foreground, BrGreen)) TxtChartCurrent.Foreground = BrGreen;
            if (!ReferenceEquals(MainChartLine.Stroke, BrGreen)) MainChartLine.Stroke = BrGreen;
            if (redrawLine) RenderChart(MainChartCanvas, MainChartLine, _app.TelemetryHistory, static x => x.TempC, 25, 95);
        }
    }

    private static void RenderChart(Canvas canvas, System.Windows.Shapes.Polyline line,
        IReadOnlyList<TelemetrySnapshot> history, Func<TelemetrySnapshot, double> selector, double minVal, double maxVal)
    {
        int count = history.Count;
        if (count < 2) return;
        double w = canvas.ActualWidth > 10 ? canvas.ActualWidth : 780;
        double h = canvas.ActualHeight > 10 ? canvas.ActualHeight : 120;
        double span = Math.Max(1, maxVal - minVal);
        double invCount = 1.0 / (count - 1);
        var pts = new PointCollection(count);
        for (int i = 0; i < count; i++)
        {
            double x = i * invCount * w;
            double norm = Math.Clamp((selector(history[i]) - minVal) / span, 0, 1);
            double y = h - norm * (h - 8) - 4;
            pts.Add(new Point(x, y));
        }
        pts.Freeze();
        line.Points = pts;
    }

    private void BtnChartGpu_Click(object sender, RoutedEventArgs e)
    {
        _chartMode = "gpu";
        HighlightChartMode();
        UpdateUnifiedChart(_app.LatestTelemetry);
    }

    private void BtnChartTemp_Click(object sender, RoutedEventArgs e)
    {
        _chartMode = "temp";
        HighlightChartMode();
        UpdateUnifiedChart(_app.LatestTelemetry);
    }

    private void BtnChartCpuTemp_Click(object sender, RoutedEventArgs e)
    {
        _chartMode = "cpu-temp";
        HighlightChartMode();
        UpdateUnifiedChart(_app.LatestTelemetry);
    }

    private void HighlightChartMode()
    {
        BtnChartGpu.BorderBrush = new SolidColorBrush(_chartMode == "gpu" ? Color.FromRgb(34, 211, 238) : Color.FromRgb(35, 48, 71));
        BtnChartTemp.BorderBrush = new SolidColorBrush(_chartMode == "temp" ? Color.FromRgb(52, 211, 153) : Color.FromRgb(35, 48, 71));
        BtnChartCpuTemp.BorderBrush = new SolidColorBrush(_chartMode == "cpu-temp" ? Color.FromRgb(245, 158, 11) : Color.FromRgb(35, 48, 71));
    }

    // ==================== NAVIGATION ====================
    public bool IsFanDisplayVisible => IsVisible && WindowState != WindowState.Minimized && (TabUndervolt.Visibility == Visibility.Visible || TabOverview.Visibility == Visibility.Visible);

    private void SelectTab(string tab)
    {
        TabOverview.Visibility = tab == "overview" ? Visibility.Visible : Visibility.Collapsed;
        TabUndervolt.Visibility = tab == "undervolt" ? Visibility.Visible : Visibility.Collapsed;
        TabOverlay.Visibility = tab == "overlay" ? Visibility.Visible : Visibility.Collapsed;
        TabGames.Visibility = tab == "games" ? Visibility.Visible : Visibility.Collapsed;
        TabHealth.Visibility = tab == "health" ? Visibility.Visible : Visibility.Collapsed;
        TabHardware.Visibility = tab == "hardware" ? Visibility.Visible : Visibility.Collapsed;
        TabSettings.Visibility = tab == "settings" ? Visibility.Visible : Visibility.Collapsed;

        SetNavHighlight(NavOverview, tab == "overview");
        SetNavHighlight(NavUndervolt, tab == "undervolt");
        SetNavHighlight(NavOverlay, tab == "overlay");
        SetNavHighlight(NavGames, tab == "games");
        SetNavHighlight(NavHealth, tab == "health");
        SetNavHighlight(NavHardware, tab == "hardware");

        bool isSettings = tab == "settings";
        BtnTopSettings.BorderBrush = isSettings ? BrCyan : BrCardBorder;
        BtnTopSettings.Foreground = isSettings ? BrCyan : BrLight;

        if (tab == "games")
        {
            RefreshNvidiaDrsUi();
            RefreshWinLsfgUi();
            _lastActiveGameKey = BuildActiveGameKey();
            RenderGamesList();
            RenderProfileDiffCard(force: true);
            RefreshFocusLiveStatus();
            if ((DateTime.UtcNow - _lastGamesScanUtc).TotalMinutes >= 2.0)
                RescanGamesQuiet();
        }
        if (tab == "health") RefreshHealthAudit();
        if (tab == "hardware") RefreshHardwareTab(_app.LatestTelemetry);
        if (tab == "settings")
        {
            TxtSettingsVersion.Text = $"Electron v{UpdateCheckService.CurrentVersion}";
            RefreshWatchdogStatusLabel();
        }
        if (tab == "undervolt")
        {
            RenderVfCurveGraph(_app.LatestTelemetry);
        }
    }

    // ==================== INTERACTIVE V/F CURVE ====================
    private void VfCurveCanvas_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _draggingVfCurve = true;
        VfCurveCanvas.CaptureMouse();
        ApplyVfCurveDrag(e.GetPosition(VfCurveCanvas));
    }

    private void VfCurveCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_draggingVfCurve) return;
        ApplyVfCurveDrag(e.GetPosition(VfCurveCanvas));
    }

    private double StockCurveClockAtMv(double mv, int stockPeak)
    {
        // Realistic convex GPU V/F curve (steep at low mV, flattens into high-mV voltage wall)
        double dist = Math.Clamp((1085.0 - mv) / 335.0, 0, 1.1);
        return stockPeak - (Math.Pow(dist, 1.32) * 620.0);
    }

    private (double MinV, double MaxV, double MinF, double MaxF, int StockPeak) GetVfAxisBounds(TelemetrySnapshot t)
    {
        int stockPeak = _app.Nvml.GetSmartUndervoltRecommendation().StockMaxBoostMhz;
        if (stockPeak <= 0) stockPeak = t.CoreClockMaxMhz > 0 ? t.CoreClockMaxMhz : 2050;
        double minF = Math.Max(1200, stockPeak - 720);
        double maxF = stockPeak + 140;
        return (750, 1100, minF, maxF, stockPeak);
    }

    private void BtnExpandVfCurve_Click(object sender, RoutedEventArgs e)
    {
        _vfCurveExpanded = !_vfCurveExpanded;
        if (VfCurveBox != null) VfCurveBox.Height = _vfCurveExpanded ? 290 : 164;
        if (BtnExpandVfCurve != null) BtnExpandVfCurve.Content = _vfCurveExpanded ? "Compact" : "Expand";
        Dispatcher.BeginInvoke(() => RenderVfCurveGraph(_app.LatestTelemetry), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void VfCurveCanvas_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_draggingVfCurve) return;
        _draggingVfCurve = false;
        VfCurveCanvas.ReleaseMouseCapture();
        ApplyVfCurveDrag(e.GetPosition(VfCurveCanvas));
        ShowToast($"Curve target set: {(int)SliderVfOffset.Value:+#;-#;0} MHz V/F · {(int)SliderClock.Value} MHz Cap — click Apply Only or Save.");
    }

    private void ApplyVfCurveDrag(Point pos)
    {
        double w = VfCurveCanvas.ActualWidth > 20 ? VfCurveCanvas.ActualWidth : 820;
        double h = VfCurveCanvas.ActualHeight > 20 ? VfCurveCanvas.ActualHeight : 146;
        var t = _app.LatestTelemetry;
        var (minV, maxV, minF, maxF, stockPeak) = GetVfAxisBounds(t);

        double xNorm = Math.Clamp(pos.X / w, 0, 1);
        double yNorm = Math.Clamp((h - 14 - pos.Y) / (h - 26), 0, 1);

        int targetMv = (int)Math.Clamp(Math.Round(minV + xNorm * (maxV - minV)), 780, 1085);
        int rawClock = (int)(Math.Round((minF + yNorm * (maxF - minF)) / 15.0) * 15);
        int targetClock = (int)Math.Clamp(rawClock, 1500, Math.Min(SliderClock.Maximum, stockPeak));

        double stockAtTargetMv = StockCurveClockAtMv(targetMv, stockPeak);
        int rawVf = (int)(Math.Round((targetClock - stockAtTargetMv) / 15.0) * 15);
        int safeMaxVf = _app.Store.Settings.AdaptiveGuard.LearnedSafeMaxVfOffsetMhz > 0
            ? Math.Min(210, _app.Store.Settings.AdaptiveGuard.LearnedSafeMaxVfOffsetMhz + 15)
            : 195;
        int targetVf = (int)Math.Clamp(rawVf, 0, Math.Min(safeMaxVf, SliderVfOffset.Maximum));

        _syncingTuningInputs = true;
        try
        {
            SliderClock.Value = targetClock;
            SliderVfOffset.Value = targetVf;
            UpdateTuningBoxFromSlider(SliderClock);
            UpdateTuningBoxFromSlider(SliderVfOffset);
        }
        finally
        {
            _syncingTuningInputs = false;
        }

        RenderVfCurveGraph(t);
    }

    private void RenderVfCurveGraph(TelemetrySnapshot t)
    {
        double w = VfCurveCanvas.ActualWidth > 20 ? VfCurveCanvas.ActualWidth : 820;
        double h = VfCurveCanvas.ActualHeight > 20 ? VfCurveCanvas.ActualHeight : 146;
        var (minV, maxV, minF, maxF, stockPeak) = GetVfAxisBounds(t);

        double ToX(double mv) => Math.Clamp((mv - minV) / (maxV - minV), 0, 1) * w;
        double ToY(double mhz) => h - 14 - Math.Clamp((mhz - minF) / (maxF - minF), 0, 1) * (h - 26);

        if (TxtVfMaxMhz != null) TxtVfMaxMhz.Text = $"{maxF:F0} MHz";
        if (TxtVfMinMhz != null) TxtVfMinMhz.Text = $"{minF:F0} MHz";

        int clockCap = (int)Math.Round(SliderClock.Value);
        int vfOff = (int)Math.Round(SliderVfOffset.Value);

        // 1) Dashed Stock V/F Reference Curve + Glowing Flat-Top Tuned Curve (always visible, even at desktop idle!)
        var stockPts = new PointCollection();
        var tunedPts = new PointCollection();
        double elbowMv = 1085;
        bool foundElbow = false;

        for (int mv = (int)minV; mv <= (int)maxV; mv += 10)
        {
            double sClk = StockCurveClockAtMv(mv, stockPeak);
            double tClk = sClk + vfOff;
            if (clockCap > 0 && tClk >= clockCap)
            {
                if (!foundElbow)
                {
                    elbowMv = mv;
                    foundElbow = true;
                }
                tClk = clockCap;
            }
            stockPts.Add(new Point(ToX(mv), ToY(sClk)));
            tunedPts.Add(new Point(ToX(mv), ToY(tClk)));
        }
        VfStockLine.Points = stockPts;
        VfActiveLine.Points = tunedPts;

        // 2) Draggable Target Handle Dot right at the curve's flat-top elbow!
        if (clockCap > 0)
        {
            double dotX = ToX(elbowMv);
            double dotY = ToY(clockCap);
            VfTargetDot.Visibility = Visibility.Visible;
            Canvas.SetLeft(VfTargetDot, dotX - 6.5);
            Canvas.SetTop(VfTargetDot, dotY - 6.5);
            if (TxtVfDragHint != null)
                TxtVfDragHint.Text = $"Flat-Top Undervolt: {clockCap} MHz @ ~{elbowMv:F0} mV ({vfOff:+#;-#;0} V/F)  •  Drag to adjust";
        }
        else
        {
            double dotX = ToX(950);
            double dotY = ToY(StockCurveClockAtMv(950, stockPeak) + vfOff);
            VfTargetDot.Visibility = Visibility.Visible;
            Canvas.SetLeft(VfTargetDot, dotX - 6.5);
            Canvas.SetTop(VfTargetDot, dotY - 6.5);
            if (TxtVfDragHint != null)
                TxtVfDragHint.Text = vfOff == 0
                    ? "Factory Stock Curve  •  Drag anywhere to set flat undervolt cap & V/F offset"
                    : $"Uncapped +{vfOff} MHz V/F Shift  •  Drag to add a flat voltage/clock cap";
        }

        // 3) Live operating dot (only plotted inside gaming range >= minF; idle shown cleanly in header)
        if (t.VoltageMv >= minV && t.CoreClockMhz >= minF)
        {
            VfLiveDot.Visibility = Visibility.Visible;
            Canvas.SetLeft(VfLiveDot, ToX(t.VoltageMv) - 4.5);
            Canvas.SetTop(VfLiveDot, ToY(t.CoreClockMhz) - 4.5);
        }
        else
        {
            VfLiveDot.Visibility = Visibility.Collapsed;
        }
    }

    private static void SetNavHighlight(Button btn, bool active)
    {
        btn.Background = active ? new SolidColorBrush(Color.FromRgb(16, 33, 52)) : Brushes.Transparent;
        btn.BorderBrush = active ? new SolidColorBrush(Color.FromRgb(34, 211, 238)) : Brushes.Transparent;
        btn.Foreground = active ? new SolidColorBrush(Color.FromRgb(248, 250, 252)) : new SolidColorBrush(Color.FromRgb(148, 163, 184));
    }

    private void NavOverview_Click(object sender, RoutedEventArgs e) => SelectTab("overview");
    private void NavUndervolt_Click(object sender, RoutedEventArgs e) => SelectTab("undervolt");
    private void NavOverlay_Click(object sender, RoutedEventArgs e) => SelectTab("overlay");
    private void NavGames_Click(object sender, RoutedEventArgs e) => SelectTab("games");
    private void NavHealth_Click(object sender, RoutedEventArgs e) => SelectTab("health");
    private void NavHardware_Click(object sender, RoutedEventArgs e) => SelectTab("hardware");

    // ==================== HARDWARE & SENSORS (GPU-Z + CPU-Z STYLE) ====================
    private void RefreshHardwareTab(TelemetrySnapshot t)
    {
        if (HwGpuLivePanel == null) return;
        var deep = _app.Nvml.PollDeepGpuTelemetry(t);
        var sys = _app.HardwareSpecs.GetSpecs();

        HwGpuName.Text = deep.GpuName;
        HwGpuArch.Text = string.IsNullOrWhiteSpace(deep.Architecture) ? "GPU Hardware" : deep.Architecture;

        Color capColor = deep.PerfCapSeverity switch
        {
            "critical" => Color.FromRgb(251, 113, 133),
            "warn" => Color.FromRgb(245, 158, 11),
            "ok" => Color.FromRgb(52, 211, 153),
            _ => Color.FromRgb(148, 163, 184),
        };
        TxtPerfCap.Text = $"PerfCap: {deep.PerfCapReason}";
        TxtPerfCap.Foreground = new SolidColorBrush(capColor);
        BadgePerfCap.BorderBrush = new SolidColorBrush(Color.FromArgb(110, capColor.R, capColor.G, capColor.B));

        void AddRow(StackPanel panel, string label, string value, Color? valColor = null)
        {
            var dp = new DockPanel { Margin = new Thickness(0, 0, 0, 7) };
            var valTb = new TextBlock
            {
                Text = value,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(valColor ?? Color.FromRgb(241, 245, 249)),
                HorizontalAlignment = HorizontalAlignment.Right,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            DockPanel.SetDock(valTb, Dock.Right);
            dp.Children.Add(valTb);
            dp.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                Margin = new Thickness(0, 0, 12, 0),
            });
            panel.Children.Add(dp);
        }

        HwGpuLivePanel.Children.Clear();
        AddRow(HwGpuLivePanel, "Core Clock", t.CoreClockMaxMhz > 0 ? $"{t.CoreClockMhz} MHz  (Max {t.CoreClockMaxMhz})" : $"{t.CoreClockMhz} MHz", Color.FromRgb(34, 211, 238));
        AddRow(HwGpuLivePanel, "Memory Clock", deep.MemClockMaxMhz > 0 ? $"{t.MemClockMhz} MHz  (Max {deep.MemClockMaxMhz})" : $"{t.MemClockMhz} MHz");
        AddRow(HwGpuLivePanel, "GPU / Mem Controller", $"{t.GpuLoadPercent}%  /  {deep.MemControllerLoadPct}%");
        AddRow(HwGpuLivePanel, "Video Engine (Enc / Dec)", $"{deep.EncoderLoadPct}%  /  {deep.DecoderLoadPct}%");
        AddRow(HwGpuLivePanel, "Core / Hotspot Temp", t.HotspotTempC > 0 ? $"{t.TempC}°C  /  {t.HotspotTempC:F0}°C" : $"{t.TempC}°C",
            t.TempC >= 80 ? Color.FromRgb(251, 113, 133) : Color.FromRgb(52, 211, 153));
        AddRow(HwGpuLivePanel, "Board Power", $"{t.PowerDrawW:F1} W  ({deep.PowerTdpPct:F0}% TDP)");
        AddRow(HwGpuLivePanel, "Core Voltage / P-State", t.VoltageMv > 0 ? $"{t.VoltageMv:F0} mV  •  {t.PState}" : t.PState);
        AddRow(HwGpuLivePanel, "VRAM Usage", $"{t.VramUsedMb:N0} / {t.VramTotalMb:N0} MB");
        AddRow(HwGpuLivePanel, "PCIe Throughput", $"TX {deep.PcieTxMbPerSec:F1}  •  RX {deep.PcieRxMbPerSec:F1} MB/s");

        HwGpuSpecsPanel.Children.Clear();
        if (deep.BoardPartner != "—")
            AddRow(HwGpuSpecsPanel, "Board Partner", deep.BoardPartner);
        if (deep.PciIds != "—")
            AddRow(HwGpuSpecsPanel, "PCI Device / Subsys", deep.PciIds);
        AddRow(HwGpuSpecsPanel, "VBIOS Version", deep.VbiosVersion);
        AddRow(HwGpuSpecsPanel, "Driver / CUDA", $"{deep.DriverVersion}  •  {deep.CudaVersion}");
        AddRow(HwGpuSpecsPanel, "Bus Interface", deep.PcieMax != "—" ? $"{deep.PcieCurrent}  (Max {deep.PcieMax})" : deep.PcieCurrent);
        AddRow(HwGpuSpecsPanel, "Power Limit Range", $"{t.PowerMinW}W min  •  {t.PowerDefaultW}W def  •  {t.PowerMaxW}W max");
        if (deep.SlowdownTempC > 0)
            AddRow(HwGpuSpecsPanel, "Thermal Thresholds", $"Slowdown {deep.SlowdownTempC}°C  •  Shutdown {deep.ShutdownTempC}°C");

        HwCpuName.Text = sys.CpuName;
        HwCpuPanel.Children.Clear();
        AddRow(HwCpuPanel, "Socket / Cores", $"{sys.CpuSocket}  •  {sys.PhysicalCores}C / {sys.LogicalThreads}T");
        AddRow(HwCpuPanel, "Live Clock / Base", t.CpuClockMhz > 0 ? $"{t.CpuClockMhz / 1000.0:F2} GHz  (Base {sys.CpuBaseMhz / 1000.0:F2} GHz)" : $"{sys.CpuBaseMhz / 1000.0:F2} GHz", Color.FromRgb(52, 211, 153));
        AddRow(HwCpuPanel, "CPU Load / Package Temp", t.CpuTempAvailable ? $"{t.CpuLoadPercent}%  •  {t.CpuTempC:F0}°C" : $"{t.CpuLoadPercent}%");
        AddRow(HwCpuPanel, "Cache", sys.CacheSummary);

        HwBoardPanel.Children.Clear();
        AddRow(HwBoardPanel, "Motherboard", $"{sys.BoardManufacturer} {sys.BoardProduct}".Trim());
        AddRow(HwBoardPanel, "BIOS", $"{sys.BiosVersion}  ({sys.BiosDate})");
        AddRow(HwBoardPanel, "Fan / AIO Sensors", _app.PcFans.ControllerLabel);

        HwRamSummary.Text = sys.TotalRamGb > 0 && sys.RamSpeedMts > 0
            ? $"{sys.TotalRamGb} GB {sys.RamType} · {sys.RamSpeedMts} MT/s"
            : $"{t.RamTotalGb:F0} GB RAM";
        HwRamPanel.Children.Clear();
        AddRow(HwRamPanel, "Live Memory Usage", $"{t.RamUsedGb:F1} / {t.RamTotalGb:F0} GB  ({(t.RamTotalGb > 0 ? Math.Round(t.RamUsedGb * 100.0 / t.RamTotalGb) : 0)}%)", Color.FromRgb(167, 139, 250));
        foreach (var d in sys.Dimms)
        {
            string info = $"{d.SizeGb} GB {d.MemoryType}" + (d.SpeedMts > 0 ? $" @ {d.SpeedMts} MT/s" : "");
            string brand = string.Join(" ", new[] { d.Manufacturer, d.PartNumber }.Where(x => !string.IsNullOrWhiteSpace(x)));
            AddRow(HwRamPanel, d.Slot, string.IsNullOrEmpty(brand) ? info : $"{info} · {brand}");
        }
    }

    private void BtnCopyHardwareSpecs_Click(object sender, RoutedEventArgs e)
    {
        var t = _app.LatestTelemetry;
        var deep = _app.Nvml.PollDeepGpuTelemetry(t);
        var sys = _app.HardwareSpecs.GetSpecs();
        var sb = new System.Text.StringBuilder();
        string idTag = deep.PciIds != "—" ? $" | {deep.BoardPartner} ({deep.PciIds})" : "";
        sb.AppendLine($"GPU: {deep.GpuName} ({deep.Architecture}){idTag} | VBIOS {deep.VbiosVersion} | Driver {deep.DriverVersion} | {deep.PcieCurrent}");
        sb.AppendLine($"CPU: {sys.CpuName} ({sys.PhysicalCores}C/{sys.LogicalThreads}T, {sys.CpuSocket})");
        sb.AppendLine($"Board: {sys.BoardManufacturer} {sys.BoardProduct} | BIOS {sys.BiosVersion} ({sys.BiosDate})");
        sb.AppendLine($"RAM: {sys.TotalRamGb} GB {sys.RamType} @ {sys.RamSpeedMts} MT/s ({sys.Dimms.Count} DIMMs)");
        try
        {
            Clipboard.SetText(sb.ToString().Trim());
            ShowToast("Copied full PC hardware specs to clipboard!");
        }
        catch { ShowToast("Could not access clipboard.", isError: true); }
    }

    // ==================== WINDOW CONTROLS ====================
    private void BtnAdminElevate_Click(object sender, RoutedEventArgs e) => _app.RestartAsAdministrator();
    private async void BtnUpdateAvailable_Click(object sender, RoutedEventArgs e)
    {
        await RunInAppUpdateAsync(_latestUpdate, confirmBeforeInstall: true);
    }

    private void BtnTopSettings_Click(object sender, RoutedEventArgs e)
    {
        if (TabSettings.Visibility == Visibility.Visible)
            SelectTab("overview");
        else
            SelectTab("settings");
    }

    private async void BtnCheckUpdatesNow_Click(object sender, RoutedEventArgs e)
    {
        if (_isUpdating) return;
        BtnCheckUpdatesNow.IsEnabled = false;
        BtnCheckUpdatesNow.Content = "Checking...";
        var upd = await UpdateCheckService.CheckOnceAsync();
        BtnCheckUpdatesNow.IsEnabled = true;
        BtnCheckUpdatesNow.Content = "Check for Updates";
        if (upd.HasUpdate)
        {
            _latestUpdate = upd;
            BtnUpdateAvailable.Content = $"Update {upd.LatestTag}";
            BtnUpdateAvailable.Visibility = Visibility.Visible;
            if (ConfirmInstallUpdate(upd))
            {
                await RunInAppUpdateAsync(upd, confirmBeforeInstall: false);
            }
            else
            {
                ShowToast($"Update {upd.LatestTag} ready — click 'Update {upd.LatestTag}' in the top bar anytime.");
            }
        }
        else if (!string.IsNullOrWhiteSpace(upd.ErrorMessage))
        {
            ShowToast(upd.ErrorMessage, isError: true);
        }
        else
        {
            ShowToast($"You're on the latest version (v{UpdateCheckService.CurrentVersion}).");
        }
    }

    private bool ConfirmInstallUpdate(UpdateInfo upd)
    {
        bool confirmed = false;
        var dlg = new Window
        {
            Owner = this,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };

        var card = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(13, 19, 34)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(34, 211, 238)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(20),
        };
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = $"Install Electron {upd.LatestTag}?",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(248, 250, 252)),
        });
        stack.Children.Add(new TextBlock
        {
            Text = $"A newer version ({upd.LatestTag}) is available. You're currently on v{UpdateCheckService.CurrentVersion}.\n\nElectron will download the update, install it in place, and restart automatically. All profiles, fan curves, and settings stay saved.",
            FontSize = 12.5,
            Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 18),
        });

        var btnRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var cancelBtn = new Button
        {
            Content = "Not Now",
            Style = (Style)FindResource("GhostButton"),
            Padding = new Thickness(14, 7, 14, 7),
            Margin = new Thickness(0, 0, 8, 0),
            IsCancel = true,
        };
        cancelBtn.Click += (_, _) => { confirmed = false; dlg.Close(); };

        var installBtn = new Button
        {
            Content = $"Update to {upd.LatestTag}",
            Style = (Style)FindResource("PrimaryButton"),
            Padding = new Thickness(14, 7, 14, 7),
            IsDefault = true,
        };
        installBtn.Click += (_, _) => { confirmed = true; dlg.Close(); };

        btnRow.Children.Add(cancelBtn);
        btnRow.Children.Add(installBtn);
        stack.Children.Add(btnRow);
        card.Child = stack;
        dlg.Content = card;
        dlg.ShowDialog();
        return confirmed;
    }

    private async Task RunInAppUpdateAsync(UpdateInfo? prechecked, bool confirmBeforeInstall = true)
    {
        if (_isUpdating) return;
        _isUpdating = true;
        BtnUpdateAvailable.IsEnabled = false;
        BtnCheckUpdatesNow.IsEnabled = false;

        try
        {
            var upd = prechecked;
            if (upd == null || !upd.HasUpdate)
            {
                BtnUpdateAvailable.Content = "Checking...";
                BtnCheckUpdatesNow.Content = "Checking...";
                upd = await UpdateCheckService.CheckOnceAsync();
            }

            if (!upd.HasUpdate)
            {
                ShowToast(!string.IsNullOrWhiteSpace(upd.ErrorMessage)
                    ? upd.ErrorMessage
                    : $"You're on the latest version (v{UpdateCheckService.CurrentVersion}).",
                    isError: !string.IsNullOrWhiteSpace(upd.ErrorMessage));
                return;
            }

            _latestUpdate = upd;
            if (confirmBeforeInstall && !ConfirmInstallUpdate(upd))
                return;

            ShowToast($"Downloading Electron {upd.LatestTag}...");

            var res = await UpdateCheckService.DownloadAndApplyUpdateAsync(upd, status =>
            {
                _ = Dispatcher.BeginInvoke(() =>
                {
                    BtnUpdateAvailable.Content = status;
                    BtnCheckUpdatesNow.Content = status;
                });
            });

            if (res.Ok)
            {
                BtnUpdateAvailable.Content = "Restarting...";
                BtnCheckUpdatesNow.Content = "Restarting...";
                ShowToast(res.Message);
                await Task.Delay(350);
                _app.ExitApplication();
                return;
            }

            ShowToast(res.Message, isError: true);
        }
        finally
        {
            _isUpdating = false;
            BtnUpdateAvailable.IsEnabled = true;
            BtnCheckUpdatesNow.IsEnabled = true;
            BtnCheckUpdatesNow.Content = "Check for Updates";
            if (_latestUpdate is { HasUpdate: true } latest)
                BtnUpdateAvailable.Content = $"Update {latest.LatestTag}";
        }
    }

    private void BtnOpenDataFolder_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start("explorer.exe", _app.Store.DataDirectory); } catch { }
    }

    private void BtnExportBackup_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export Electron Backup",
            Filter = "Electron Backup (*.json)|*.json",
            FileName = $"electron-backup-{DateTime.Now:yyyy-MM-dd}.json",
        };
        if (dlg.ShowDialog() != true) return;
        var res = _app.Store.ExportBackup(dlg.FileName, _app.LatestTelemetry.GpuName);
        ShowToast(res.Message, !res.Ok);
    }

    private void BtnImportBackup_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Import Electron Backup",
            Filter = "Electron Backup (*.json)|*.json|All Files (*.*)|*.*",
        };
        if (dlg.ShowDialog() != true) return;
        var res = _app.Store.ImportBackup(dlg.FileName, _app.LatestTelemetry.GpuName);
        if (res.Ok)
        {
            _initializing = true;
            _app.Nvml.FanCurve.HysteresisC = _app.Store.Settings.FanCurve.HysteresisC;
            _app.Nvml.FanCurve.RampDelaySeconds = _app.Store.Settings.FanCurve.RampDelaySeconds;
            _app.PcFans.Config.HysteresisC = _app.Store.Settings.PcFans.HysteresisC;
            _app.PcFans.Config.RampDelaySeconds = _app.Store.Settings.PcFans.RampDelaySeconds;
            LoadSettingsIntoUi();
            _initializing = false;
            _app.ApplyOverlayConfig();
            PopulateSmartUndervoltCards();
            RenderGamesList();
            RefreshWatchdogStatusLabel();
        }
        ShowToast(res.Message, !res.Ok);
    }

    private void BtnOpenGithub_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo { FileName = "https://github.com/zach850/Electron", UseShellExecute = true }); } catch { }
    }
    private void BtnMinimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void BtnMaximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void BtnCloseToTray_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        _app.TrimWorkingSetForTray();
    }

    // ==================== TUNING & FAN + CUSTOM PROFILES ====================
    private void SliderVfOffset_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingTuningInputs) return;
        UpdateTuningBoxFromSlider(SliderVfOffset);
    }

    private void SliderMemOffset_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingTuningInputs) return;
        UpdateTuningBoxFromSlider(SliderMemOffset);
    }

    private void SliderPower_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingTuningInputs) return;
        UpdateTuningBoxFromSlider(SliderPower);
    }

    private void SliderClock_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingTuningInputs) return;
        UpdateTuningBoxFromSlider(SliderClock);
    }

    private void UpdateTuningBoxFromSlider(Slider? slider)
    {
        if (slider == null) return;
        int v = (int)Math.Round(slider.Value);
        if (slider == SliderVfOffset && TxtVfOffsetValue != null)
        {
            TxtVfOffsetValue.Text = $"{(v >= 0 ? "+" : "")}{v}";
            if (SubTabProfiles?.Visibility == Visibility.Visible && !_draggingVfCurve)
                RenderVfCurveGraph(_app.LatestTelemetry);
        }
        else if (slider == SliderMemOffset && TxtMemOffsetValue != null)
        {
            TxtMemOffsetValue.Text = $"{(v >= 0 ? "+" : "")}{v}";
        }
        else if (slider == SliderPower && TxtPowerValue != null)
        {
            TxtPowerValue.Text = $"{v}";
        }
        else if (slider == SliderClock && TxtClockValue != null)
        {
            TxtClockValue.Text = v <= 0 ? "Stock" : $"{v}";
            if (LblClockUnit != null) LblClockUnit.Text = v <= 0 ? "" : "MHz";
            if (SubTabProfiles?.Visibility == Visibility.Visible && !_draggingVfCurve)
                RenderVfCurveGraph(_app.LatestTelemetry);
        }
    }

    private Slider? GetSliderForTuningBox(TextBox box)
    {
        if (box == TxtVfOffsetValue) return SliderVfOffset;
        if (box == TxtClockValue) return SliderClock;
        if (box == TxtPowerValue) return SliderPower;
        if (box == TxtMemOffsetValue) return SliderMemOffset;
        return null;
    }

    private void CommitTuningTextBox(TextBox? box)
    {
        if (box == null) return;
        var slider = GetSliderForTuningBox(box);
        if (slider == null) return;

        string raw = (box.Text ?? "").Trim();
        raw = raw.Replace("MHz", "", StringComparison.OrdinalIgnoreCase)
                 .Replace("W", "", StringComparison.OrdinalIgnoreCase)
                 .Trim();

        int target;
        if (box == TxtClockValue &&
            (string.IsNullOrEmpty(raw) || raw.Equals("stock", StringComparison.OrdinalIgnoreCase)))
        {
            target = 0;
        }
        else if (int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int parsed))
        {
            target = (int)Math.Clamp(parsed, Math.Round(slider.Minimum), Math.Round(slider.Maximum));
        }
        else
        {
            UpdateTuningBoxFromSlider(slider);
            return;
        }

        _syncingTuningInputs = true;
        try
        {
            slider.Value = target;
            UpdateTuningBoxFromSlider(slider);
        }
        finally
        {
            _syncingTuningInputs = false;
        }
    }

    private void CommitAllTuningTextBoxes()
    {
        CommitTuningTextBox(TxtVfOffsetValue);
        CommitTuningTextBox(TxtClockValue);
        CommitTuningTextBox(TxtPowerValue);
        CommitTuningTextBox(TxtMemOffsetValue);
    }

    private void TuningValueBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox box) CommitTuningTextBox(box);
    }

    private void TuningValueBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox box) box.SelectAll();
    }

    private void TuningValueBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is TextBox box && !box.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            box.Focus();
            box.SelectAll();
        }
    }

    private void TuningValueBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box) return;
        var slider = GetSliderForTuningBox(box);
        if (slider == null) return;

        if (e.Key == Key.Enter)
        {
            CommitTuningTextBox(box);
            box.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            UpdateTuningBoxFromSlider(slider);
            box.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Up || e.Key == Key.Down)
        {
            CommitTuningTextBox(box);
            int step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)
                ? Math.Max(1, (int)Math.Round(slider.LargeChange))
                : 1;
            int delta = e.Key == Key.Up ? step : -step;
            int next = (int)Math.Clamp(Math.Round(slider.Value) + delta, Math.Round(slider.Minimum), Math.Round(slider.Maximum));
            _syncingTuningInputs = true;
            try
            {
                slider.Value = next;
                UpdateTuningBoxFromSlider(slider);
                box.SelectAll();
            }
            finally
            {
                _syncingTuningInputs = false;
            }
            e.Handled = true;
        }
    }

    private void SetCustomProfileScope(string? scopeGame)
    {
        _selectedCustomProfileScope = string.IsNullOrWhiteSpace(scopeGame) ? null : scopeGame.Trim();
        if (BtnCustomProfileScope != null)
        {
            BtnCustomProfileScope.Content = _selectedCustomProfileScope == null
                ? "All Games ▾"
                : $"Only: {_selectedCustomProfileScope} ▾";
            BtnCustomProfileScope.BorderBrush = new SolidColorBrush(_selectedCustomProfileScope == null
                ? Color.FromRgb(35, 48, 71)
                : Color.FromRgb(245, 158, 11));
        }
    }

    private void BtnCustomProfileScope_Click(object sender, RoutedEventArgs e)
    {
        if (ProfileScopeOptionsPanel == null || PopupProfileScope == null) return;
        ProfileScopeOptionsPanel.Children.Clear();

        void AddOption(string label, string? value)
        {
            bool selected = string.Equals(_selectedCustomProfileScope ?? "", value ?? "", StringComparison.OrdinalIgnoreCase);
            var b = new Button
            {
                Content = label,
                Style = (Style)FindResource("GhostButton"),
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(10, 5, 10, 5),
                FontSize = 11.5,
                Margin = new Thickness(0, 1, 0, 1),
                BorderBrush = new SolidColorBrush(selected ? Color.FromRgb(34, 211, 238) : Colors.Transparent),
                Background = new SolidColorBrush(selected ? Color.FromRgb(16, 39, 58) : Colors.Transparent),
                Foreground = new SolidColorBrush(selected ? Color.FromRgb(248, 250, 252) : Color.FromRgb(203, 213, 225)),
            };
            b.Click += (_, _) =>
            {
                SetCustomProfileScope(value);
                PopupProfileScope.IsOpen = false;
            };
            ProfileScopeOptionsPanel.Children.Add(b);
        }

        AddOption("All Games (Global)", null);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_app.ActiveGame != null && seen.Add(CustomGpuProfile.NormalizeGameToken(_app.ActiveGame.Name)))
            AddOption($"Only: {_app.ActiveGame.Name} (Active)", _app.ActiveGame.Name);

        foreach (var g in _app.DiscoveredGames.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (seen.Add(CustomGpuProfile.NormalizeGameToken(g.Name)))
                AddOption($"Only: {g.Name}", g.Name);
        }

        foreach (var exe in _app.Store.Settings.Focus.CustomExes)
        {
            string disp = CustomGpuProfile.NormalizeGameToken(exe);
            if (!string.IsNullOrWhiteSpace(disp) && seen.Add(disp))
                AddOption($"Only: {disp}", disp);
        }

        PopupProfileScope.IsOpen = true;
    }

    private void BtnSaveCustomProfile_Click(object sender, RoutedEventArgs e)
    {
        CommitAllTuningTextBoxes();
        string name = (TxtCustomProfileName.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            ShowToast("Enter a name for your custom profile first (e.g. 'BF6 Cool').", isError: true);
            TxtCustomProfileName.Focus();
            return;
        }
        if (name.Length > 24) name = name[..24].Trim();

        var list = _app.Store.Settings.CustomProfiles;
        var existing = list.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            existing.CoreVfOffsetMhz = (int)Math.Round(SliderVfOffset.Value);
            existing.MaxClockMhz = (int)Math.Round(SliderClock.Value);
            existing.PowerLimitW = (int)Math.Round(SliderPower.Value);
            existing.MemVfOffsetMhz = (int)Math.Round(SliderMemOffset.Value);
            existing.ScopedGame = _selectedCustomProfileScope;
        }
        else
        {
            existing = new CustomGpuProfile
            {
                Id = "custom-" + Guid.NewGuid().ToString("N")[..8],
                Name = name,
                CoreVfOffsetMhz = (int)Math.Round(SliderVfOffset.Value),
                MaxClockMhz = (int)Math.Round(SliderClock.Value),
                PowerLimitW = (int)Math.Round(SliderPower.Value),
                MemVfOffsetMhz = (int)Math.Round(SliderMemOffset.Value),
                ScopedGame = _selectedCustomProfileScope,
            };
            list.Add(existing);
        }

        _app.Store.Save();
        TxtCustomProfileName.Text = "";
        string? savedScope = existing.ScopedGame;
        SetCustomProfileScope(null);
        RenderSavedCustomProfiles();
        _lastOptimizerSig = "";

        if (!string.IsNullOrWhiteSpace(savedScope))
        {
            AssignProfileToGameByTitle(savedScope, existing.Id, existing.Name);
            UpdateNowPlayingOptimizerUi();
            ShowToast($"Saved '{existing.Name}' for {savedScope} only — auto-applies on launch!");
        }
        else
        {
            RenderGamesList();
            ApplyOverviewProfile(existing.Id);
            ShowToast($"Saved '{existing.Name}' — now pinned on your Overview Undervolting card!");
        }
    }

    private void DeleteCustomProfile(string profileId)
    {
        var list = _app.Store.Settings.CustomProfiles;
        var item = list.FirstOrDefault(c => c.Id.Equals(profileId, StringComparison.OrdinalIgnoreCase));
        if (item == null) return;
        list.Remove(item);
        _app.Store.Save();
        if (_app.OptimizationGoal.Equals(profileId, StringComparison.OrdinalIgnoreCase))
            _app.OptimizationGoal = "stock";
        _lastOptimizerSig = "";
        RenderSavedCustomProfiles();
        RenderGamesList();
        UpdateNowPlayingOptimizerUi();
        ShowToast($"Removed custom profile '{item.Name}'.");
    }

    private void RenderSavedCustomProfiles()
    {
        if (SavedCustomProfilesPanel == null) return;
        SavedCustomProfilesPanel.Children.Clear();
        var list = _app.Store.Settings.CustomProfiles;
        if (list.Count == 0) return;

        foreach (var cp in list.ToList())
        {
            var pill = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(15, 23, 42)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(120, 68, 15)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(10, 5, 8, 5),
                Margin = new Thickness(0, 0, 6, 6),
                Cursor = Cursors.Hand,
                ToolTip = $"Click to load '{cp.Name}' into sliders ({cp.CoreVfOffsetMhz:+#;-#;0} MHz · {(cp.MaxClockMhz > 0 ? cp.MaxClockMhz + " MHz" : "Uncapped")} · {cp.PowerLimitW}W)",
            };
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            string scopeTag = cp.IsGameScoped ? $" · {cp.ScopedGame} only" : "";
            var lbl = new TextBlock
            {
                Text = $"{cp.Name} ({cp.CoreVfOffsetMhz:+#;-#;0} / {(cp.MaxClockMhz > 0 ? cp.MaxClockMhz + "MHz" : "Max")}{scopeTag})",
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36)),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0),
            };
            pill.MouseLeftButtonUp += (_, _) =>
            {
                TxtCustomProfileName.Text = cp.Name;
                SetCustomProfileScope(cp.ScopedGame);
                SliderVfOffset.Value = Math.Clamp(cp.CoreVfOffsetMhz, SliderVfOffset.Minimum, SliderVfOffset.Maximum);
                SliderClock.Value = Math.Clamp(cp.MaxClockMhz, SliderClock.Minimum, SliderClock.Maximum);
                SliderPower.Value = Math.Clamp(cp.PowerLimitW > 0 ? cp.PowerLimitW : _app.Nvml.PowerDefaultW, SliderPower.Minimum, SliderPower.Maximum);
                SliderMemOffset.Value = Math.Clamp(cp.MemVfOffsetMhz, SliderMemOffset.Minimum, SliderMemOffset.Maximum);
                ShowToast($"Loaded '{cp.Name}' into sliders — edit & save or apply.");
            };
            var del = new Button
            {
                Content = "✕",
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Foreground = new SolidColorBrush(Color.FromRgb(251, 113, 133)),
                Cursor = Cursors.Hand,
                FontSize = 11,
            };
            string idCopy = cp.Id;
            del.Click += (_, ev) =>
            {
                ev.Handled = true;
                DeleteCustomProfile(idCopy);
            };
            sp.Children.Add(lbl);
            sp.Children.Add(del);
            pill.Child = sp;
            SavedCustomProfilesPanel.Children.Add(pill);
        }
    }

    private void SyncStartupProfileFromCurrent(bool armWatchdog)
    {
        var sp = _app.Store.Settings.StartupProfile;
        var t = _app.LatestTelemetry;
        string goalId = _app.OptimizationGoal;
        var custom = _app.Store.Settings.CustomProfiles.FirstOrDefault(c => c.Id.Equals(goalId, StringComparison.OrdinalIgnoreCase));

        if (custom != null)
        {
            sp.CoreVfOffsetMhz = custom.CoreVfOffsetMhz;
            sp.MaxClockMhz = custom.MaxClockMhz;
            sp.PowerLimitW = custom.PowerLimitW > 0 ? custom.PowerLimitW : t.PowerLimitW;
            sp.MemVfOffsetMhz = custom.MemVfOffsetMhz;
            sp.SavedLabel = custom.Name;
        }
        else if (string.Equals(NvmlService.NormalizeProfileId(goalId), "stock", StringComparison.OrdinalIgnoreCase))
        {
            sp.CoreVfOffsetMhz = 0;
            sp.MaxClockMhz = 0;
            sp.PowerLimitW = t.PowerDefaultW > 0 ? t.PowerDefaultW : t.PowerLimitW;
            sp.MemVfOffsetMhz = 0;
            sp.SavedLabel = "Factory Stock";
        }
        else
        {
            sp.CoreVfOffsetMhz = t.CoreVfOffsetMhz != 0 ? t.CoreVfOffsetMhz : (int)Math.Round(SliderVfOffset.Value);
            sp.MaxClockMhz = (int)Math.Round(SliderClock.Value);
            sp.PowerLimitW = t.PowerLimitW > 0 ? t.PowerLimitW : (int)Math.Round(SliderPower.Value);
            sp.MemVfOffsetMhz = t.MemVfOffsetMhz != 0 ? t.MemVfOffsetMhz : (int)Math.Round(SliderMemOffset.Value);
            sp.SavedLabel = _app.GetProfileDisplayName(goalId);
        }

        _app.Store.Save();
        if (armWatchdog)
            _app.Watchdog.ArmWatchdogAndApply(sp.SavedLabel);
        RefreshWatchdogStatusLabel();
    }

    private void RefreshWatchdogStatusLabel()
    {
        var sp = _app.Store.Settings.StartupProfile;
        var g = _app.Store.Settings.AdaptiveGuard;
        string learned = g.LearnedSafeMaxVfOffsetMhz > 0 ? $" • Global Safe Max: +{g.LearnedSafeMaxVfOffsetMhz} MHz" : "";
        string perGame = g.PerGameSafeMaxVfOffsetMhz.Count > 0
            ? " • Per-Game Ceilings: " + string.Join(", ", g.PerGameSafeMaxVfOffsetMhz.Select(kv => $"{kv.Key} +{kv.Value} MHz"))
            : "";
        TxtWatchdogStatus.Text = !string.IsNullOrEmpty(g.LastAdjustmentNote)
            ? $"{g.LastAdjustmentNote}{perGame}"
            : $"Startup profile: {sp.SavedLabel}{learned}{perGame}";
    }

    private void RefreshSilentCrashBanner()
    {
        if (SilentCrashBanner == null) return;
        var p = _app.CrashGuard.PendingSilentCrashPrompt;
        if (p == null)
        {
            SilentCrashBanner.Visibility = Visibility.Collapsed;
            return;
        }
        SilentCrashBanner.Visibility = Visibility.Visible;
        TxtSilentCrashTitle.Text = $"{p.GameName} closed unexpectedly on {p.ProfileLabel}";
        string memPart = p.OldMemOffset > p.SuggestedMemOffset ? $" & VRAM +{p.OldMemOffset}→+{p.SuggestedMemOffset} MHz" : "";
        TxtSilentCrashDetail.Text = $"{p.Reason}. Step back Core V/F +{p.OldCoreVf}→+{p.SuggestedCoreVf} MHz{memPart} for {p.GameName}?";
        BtnSilentCrashStepBack.Content = $"Step Back (+{p.SuggestedCoreVf} MHz)";
    }

    private void BtnSilentCrashStepBack_Click(object sender, RoutedEventArgs e)
    {
        var res = _app.CrashGuard.ApplyManualGameStepBack();
        RefreshSilentCrashBanner();
        PopulateSmartUndervoltCards();
        RenderGamesList();
        RenderProfileDiffCard(force: true);
        RefreshWatchdogStatusLabel();
        ShowToast(res.Message, !res.Ok);
    }

    private void BtnSilentCrashDismiss_Click(object sender, RoutedEventArgs e)
    {
        _app.CrashGuard.DismissSilentCrashPrompt();
        RefreshSilentCrashBanner();
    }

    private void ChkAdaptiveGuard_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        _app.Store.Settings.AdaptiveGuard.Enabled = ChkAdaptiveGuard.IsChecked == true;
        _app.Store.Save();
        RefreshWatchdogStatusLabel();
        ShowToast(_app.Store.Settings.AdaptiveGuard.Enabled
            ? "Self-Healing Crash Guard ON — automatically steps down -15 MHz if a GPU driver reset occurs."
            : "Self-Healing Crash Guard paused.");
    }

    private void StartupOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        var sp = _app.Store.Settings.StartupProfile;

        if (ReferenceEquals(sender, ChkLaunchWithWindows) || ReferenceEquals(sender, ChkStartMinimized))
        {
            bool wantWin = ChkLaunchWithWindows.IsChecked == true;
            bool startMin = ChkStartMinimized.IsChecked == true;
            ChkStartMinimized.IsEnabled = wantWin;
            var winRes = _app.Watchdog.SetWindowsStartup(wantWin, startMin);
            sp.LaunchWithWindows = wantWin;
            sp.StartMinimized = startMin;
            _app.Store.Save();
            ShowToast(winRes.Message, !winRes.Ok);
            return;
        }

        sp.ApplyOnStartup = ChkApplyStartupProfile.IsChecked == true;
        if (sp.ApplyOnStartup)
        {
            SyncStartupProfileFromCurrent(armWatchdog: true);
            ShowToast($"Will restore '{sp.SavedLabel}' on boot (30s Crash Watchdog armed).");
        }
        else
        {
            _app.Store.Save();
            RefreshWatchdogStatusLabel();
            ShowToast("Boot profile restore OFF — Windows will start on Factory Stock.");
        }
    }

    private void BtnApplyCustomTuning_Click(object sender, RoutedEventArgs e)
    {
        CommitAllTuningTextBoxes();
        var res = _app.Nvml.ApplyUndervolt(
            (int)Math.Round(SliderVfOffset.Value),
            (int)Math.Round(SliderClock.Value),
            (int)Math.Round(SliderPower.Value),
            (int)Math.Round(SliderMemOffset.Value));
        ShowToast(res.Message, !res.Ok);
    }

    private void BtnResetStock_Click(object sender, RoutedEventArgs e) => ApplyOverviewProfile("stock");

    private void FanSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_initializing) return;
        _app.Nvml.FanCurve.FanLowPct = (int)SliderFanLow.Value;
        _app.Nvml.FanCurve.FanMidPct = (int)SliderFanMid.Value;
        _app.Nvml.FanCurve.FanHighPct = (int)SliderFanHigh.Value;
        _app.Store.Settings.FanCurve.FanLowPct = _app.Nvml.FanCurve.FanLowPct;
        _app.Store.Settings.FanCurve.FanMidPct = _app.Nvml.FanCurve.FanMidPct;
        _app.Store.Settings.FanCurve.FanHighPct = _app.Nvml.FanCurve.FanHighPct;

        // Dragging any GPU fan slider immediately activates the custom curve (no extra toggle needed!)
        if (!_app.Nvml.FanCurve.Enabled)
        {
            var res = _app.Nvml.SetFanCurveEnabled(true);
            if (!res.Ok) ShowToast(res.Message, isError: true);
        }

        _app.Store.Save();
        UpdateFanLabels();
        HighlightGpuFanPreset();
        RenderGpuFanCurveGraph(_app.LatestTelemetry);
    }

    private void BtnGpuFanPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string preset) return;
        if (preset == "auto")
        {
            var res = _app.Nvml.SetFanCurveEnabled(false);
            HighlightGpuFanPreset();
            RenderGpuFanCurveGraph(_app.LatestTelemetry);
            ShowToast(res.Message, !res.Ok);
            return;
        }

        var (lo, mid, hi, label) = preset switch
        {
            "silent" => (30, 50, 75, "Silent"),
            "cool" => (45, 75, 100, "Cool"),
            _ => (35, 60, 85, "Balanced"),
        };

        bool prev = _initializing;
        _initializing = true;
        SliderFanLow.Value = lo;
        SliderFanMid.Value = mid;
        SliderFanHigh.Value = hi;
        _initializing = prev;

        _app.Nvml.FanCurve.FanLowPct = lo;
        _app.Nvml.FanCurve.FanMidPct = mid;
        _app.Nvml.FanCurve.FanHighPct = hi;
        _app.Store.Settings.FanCurve.FanLowPct = lo;
        _app.Store.Settings.FanCurve.FanMidPct = mid;
        _app.Store.Settings.FanCurve.FanHighPct = hi;

        var en = _app.Nvml.SetFanCurveEnabled(true);
        _app.Store.Save();
        UpdateFanLabels();
        HighlightGpuFanPreset();
        RenderGpuFanCurveGraph(_app.LatestTelemetry);
        ShowToast(en.Ok ? $"GPU Fan → {label} ({lo}% / {mid}% / {hi}%)." : en.Message, !en.Ok);
    }

    private void HighlightGpuFanPreset()
    {
        var fc = _app.Nvml.FanCurve;
        string active = !fc.Enabled
            ? "auto"
            : (fc.FanLowPct, fc.FanMidPct, fc.FanHighPct) switch
            {
                (30, 50, 75) => "silent",
                (35, 60, 85) => "balanced",
                (45, 75, 100) => "cool",
                _ => "custom",
            };

        foreach (var b in new[] { BtnGpuPresetAuto, BtnGpuPresetSilent, BtnGpuPresetBalanced, BtnGpuPresetCool })
        {
            if (b == null) continue;
            bool match = string.Equals(b.Tag as string, active, StringComparison.OrdinalIgnoreCase);
            b.BorderBrush = new SolidColorBrush(match ? Color.FromRgb(34, 211, 238) : Color.FromRgb(35, 48, 71));
            b.Background = new SolidColorBrush(match ? Color.FromRgb(16, 39, 58) : Color.FromRgb(18, 26, 43));
            b.Foreground = new SolidColorBrush(match ? Color.FromRgb(248, 250, 252) : Color.FromRgb(148, 163, 184));
        }
    }

    private void RenderGpuFanCurveGraph(TelemetrySnapshot t)
    {
        if (GpuFanCurveCanvas == null || GpuFanCurveLine == null) return;
        var fc = _app.Nvml.FanCurve;
        double w = GpuFanCurveCanvas.ActualWidth > 10 ? GpuFanCurveCanvas.ActualWidth : 370;
        double h = GpuFanCurveCanvas.ActualHeight > 10 ? GpuFanCurveCanvas.ActualHeight : 76;

        double ToX(double tempC) => Math.Clamp((tempC - 30.0) / 60.0, 0, 1) * w;
        double ToY(double pct) => h - (Math.Clamp(pct, 0, 100) / 100.0 * (h - 8)) - 4;

        var pts = new PointCollection
        {
            new Point(ToX(30), ToY(fc.FanLowPct)),
            new Point(ToX(fc.TempLowC), ToY(fc.FanLowPct)),
            new Point(ToX(fc.TempMidC), ToY(fc.FanMidPct)),
            new Point(ToX(fc.TempHighC), ToY(fc.FanHighPct)),
            new Point(ToX(90), ToY(fc.FanHighPct)),
        };
        GpuFanCurveLine.Points = pts;

        if (t.TempC > 0)
        {
            int dotPct = fc.Enabled ? _app.Nvml.EvaluateFanCurve(t.TempC) : t.FanPercent;
            GpuFanLiveDot.Visibility = Visibility.Visible;
            Canvas.SetLeft(GpuFanLiveDot, ToX(t.TempC) - 4.5);
            Canvas.SetTop(GpuFanLiveDot, ToY(dotPct) - 4.5);
        }
        else
        {
            GpuFanLiveDot.Visibility = Visibility.Collapsed;
        }
    }

    private void RenderPcFanCurveGraph(TelemetrySnapshot t)
    {
        if (PcFanCurveCanvas == null || PcFanCurveLine == null) return;
        var pc = _app.PcFans.Config;
        double w = PcFanCurveCanvas.ActualWidth > 10 ? PcFanCurveCanvas.ActualWidth : 370;
        double h = PcFanCurveCanvas.ActualHeight > 10 ? PcFanCurveCanvas.ActualHeight : 76;

        double ToX(double tempC) => Math.Clamp((tempC - 30.0) / 60.0, 0, 1) * w;
        double ToY(double pct) => h - (Math.Clamp(pct, 0, 100) / 100.0 * (h - 8)) - 4;

        bool isFixed = false;
        int fixedPct = 75;
        int lo = pc.FanLowPct, md = pc.FanMidPct, hi = pc.FanHighPct;
        string src = pc.TempSource;

        if (!string.IsNullOrEmpty(_selectedPcFanId) && pc.ChannelOverrides.TryGetValue(_selectedPcFanId, out var ov))
        {
            if (ov.Mode == "fixed")
            {
                isFixed = true;
                fixedPct = ov.FixedPct;
            }
            else if (ov.Mode == "custom-curve")
            {
                lo = ov.FanLowPct;
                md = ov.FanMidPct;
                hi = ov.FanHighPct;
                src = ov.TempSource;
            }
        }

        if (isFixed)
        {
            PcFanCurveLine.Points = new PointCollection
            {
                new Point(0, ToY(fixedPct)),
                new Point(w, ToY(fixedPct)),
            };
        }
        else
        {
            PcFanCurveLine.Points = new PointCollection
            {
                new Point(ToX(30), ToY(lo)),
                new Point(ToX(pc.TempLowC), ToY(lo)),
                new Point(ToX(pc.TempMidC), ToY(md)),
                new Point(ToX(pc.TempHighC), ToY(hi)),
                new Point(ToX(90), ToY(hi)),
            };
        }

        int cpuInt = t.CpuTempAvailable ? (int)Math.Round(t.CpuTempC) : t.TempC;
        int effTemp = src switch
        {
            "gpu" => t.TempC,
            "cpu" => cpuInt,
            _ => Math.Max(t.TempC, cpuInt),
        };
        if (effTemp > 0)
        {
            double dotPct = isFixed
                ? fixedPct
                : (effTemp <= pc.TempLowC ? lo
                    : effTemp >= pc.TempHighC ? hi
                    : effTemp <= pc.TempMidC
                        ? lo + (effTemp - pc.TempLowC) / (double)Math.Max(1, pc.TempMidC - pc.TempLowC) * (md - lo)
                        : md + (effTemp - pc.TempMidC) / (double)Math.Max(1, pc.TempHighC - pc.TempMidC) * (hi - md));
            PcFanLiveDot.Visibility = Visibility.Visible;
            Canvas.SetLeft(PcFanLiveDot, ToX(effTemp) - 4.5);
            Canvas.SetTop(PcFanLiveDot, ToY(dotPct) - 4.5);
        }
        else
        {
            PcFanLiveDot.Visibility = Visibility.Collapsed;
        }
    }

    private void BtnPcFanPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string preset) return;
        if (preset == "auto")
        {
            var res = _app.PcFans.SetEnabled(false);
            SyncPcFanConfigToStore();
            HighlightPcFanPreset();
            _lastPcFanSig = "";
            RenderPcFanCurveGraph(_app.LatestTelemetry);
            RefreshPcFansUi();
            ShowToast(res.Message, !res.Ok);
            return;
        }

        var (lo, mid, hi, label) = preset switch
        {
            "silent" => (25, 45, 75, "Silent"),
            "cool" => (45, 75, 100, "Cool"),
            _ => (35, 60, 90, "Balanced"),
        };

        bool prev = _initializing;
        _initializing = true;
        SliderPcFanLow.Value = lo;
        SliderPcFanMid.Value = mid;
        SliderPcFanHigh.Value = hi;
        _initializing = prev;

        var pc = _app.PcFans.Config;
        if (!string.IsNullOrEmpty(_selectedPcFanId))
        {
            var ov = _app.PcFans.GetOrCreateOverride(_selectedPcFanId);
            ov.Mode = "custom-curve";
            ov.FanLowPct = lo;
            ov.FanMidPct = mid;
            ov.FanHighPct = hi;
            HighlightPcFanModeButton("custom-curve");
            if (!pc.EnabledChannels.Contains(_selectedPcFanId))
                _app.PcFans.ToggleChannel(_selectedPcFanId, true);
            _app.PcFans.InvalidateChannelWriteCache(_selectedPcFanId);
        }
        else
        {
            pc.FanLowPct = lo;
            pc.FanMidPct = mid;
            pc.FanHighPct = hi;
            _app.PcFans.InvalidateChannelWriteCache();
        }

        var en = pc.Enabled ? (Ok: true, Message: "") : _app.PcFans.SetEnabled(true);
        SyncPcFanConfigToStore();
        UpdatePcFanLabels();
        HighlightPcFanPreset();
        if (en.Ok)
        {
            var t = _app.LatestTelemetry;
            _app.PcFans.Tick(t.TempC, t.CpuTempC, t.CpuTempAvailable, uiVisible: true, forceApply: true);
        }
        _lastPcFanSig = "";
        RenderPcFanCurveGraph(_app.LatestTelemetry);
        RefreshPcFansUi();
        ShowToast(en.Ok ? $"PC Fans → {label} ({lo}% / {mid}% / {hi}%)." : en.Message, !en.Ok);
    }

    private void HighlightPcFanPreset()
    {
        var pc = _app.PcFans.Config;
        int lo = pc.FanLowPct, md = pc.FanMidPct, hi = pc.FanHighPct;
        if (!string.IsNullOrEmpty(_selectedPcFanId) &&
            pc.ChannelOverrides.TryGetValue(_selectedPcFanId, out var ov) &&
            ov.Mode == "custom-curve")
        {
            lo = ov.FanLowPct;
            md = ov.FanMidPct;
            hi = ov.FanHighPct;
        }

        string active = !pc.Enabled
            ? "auto"
            : (lo, md, hi) switch
            {
                (25, 45, 75) => "silent",
                (35, 60, 90) => "balanced",
                (45, 75, 100) => "cool",
                _ => "custom",
            };

        foreach (var b in new[] { BtnPcPresetAuto, BtnPcPresetSilent, BtnPcPresetBalanced, BtnPcPresetCool })
        {
            if (b == null) continue;
            bool match = string.Equals(b.Tag as string, active, StringComparison.OrdinalIgnoreCase);
            b.BorderBrush = new SolidColorBrush(match ? Color.FromRgb(52, 211, 153) : Color.FromRgb(35, 48, 71));
            b.Background = new SolidColorBrush(match ? Color.FromRgb(11, 38, 34) : Color.FromRgb(18, 26, 43));
            b.Foreground = new SolidColorBrush(match ? Color.FromRgb(248, 250, 252) : Color.FromRgb(148, 163, 184));
        }
    }

    private void GpuFanSmoothing_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (SliderGpuHyst == null || SliderGpuRamp == null) return;
        if (LblGpuHyst != null) LblGpuHyst.Text = $"Hysteresis: {(int)SliderGpuHyst.Value}°C";
        if (LblGpuRamp != null) LblGpuRamp.Text = $"Ramp Delay: {(int)SliderGpuRamp.Value}s";
        if (_initializing) return;
        _app.Nvml.FanCurve.HysteresisC = (int)SliderGpuHyst.Value;
        _app.Nvml.FanCurve.RampDelaySeconds = (int)SliderGpuRamp.Value;
        _app.Store.Settings.FanCurve.HysteresisC = _app.Nvml.FanCurve.HysteresisC;
        _app.Store.Settings.FanCurve.RampDelaySeconds = _app.Nvml.FanCurve.RampDelaySeconds;
        _app.Store.Save();
    }

    private void PcFanSmoothing_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (SliderPcHyst == null || SliderPcRamp == null) return;
        if (LblPcHyst != null) LblPcHyst.Text = $"Hysteresis: {(int)SliderPcHyst.Value}°C";
        if (LblPcRamp != null) LblPcRamp.Text = $"Ramp Delay: {(int)SliderPcRamp.Value}s";
        if (_initializing) return;
        _app.PcFans.Config.HysteresisC = (int)SliderPcHyst.Value;
        _app.PcFans.Config.RampDelaySeconds = (int)SliderPcRamp.Value;
        SyncPcFanConfigToStore();
    }

    private void UpdateFanLabels()
    {
        var fc = _app.Nvml.FanCurve;
        if (LblFanLow != null) LblFanLow.Text = $"Low ({fc.TempLowC}°C → {fc.FanLowPct}%)";
        if (LblFanMid != null) LblFanMid.Text = $"Gaming ({fc.TempMidC}°C → {fc.FanMidPct}%)";
        if (LblFanHigh != null) LblFanHigh.Text = $"Heavy ({fc.TempHighC}°C → {fc.FanHighPct}%)";
        if (LblGpuHyst != null) LblGpuHyst.Text = $"Hysteresis: {fc.HysteresisC}°C";
        if (LblGpuRamp != null) LblGpuRamp.Text = $"Ramp Delay: {fc.RampDelaySeconds}s";
    }

    // ==================== PC & CASE FANS (MOTHERBOARD SUPER I/O) ====================
    private string _lastPcFanSig = "";
    private string? _selectedPcFanId;

    private void SelectPcFanTarget(string? channelId)
    {
        _selectedPcFanId = channelId;
        var pc = _app.PcFans;

        bool prevInit = _initializing;
        _initializing = true;
        try
        {
            if (string.IsNullOrEmpty(channelId))
            {
                PcFanEditHeaderBox.Visibility = Visibility.Collapsed;
                PcFanFixedPanel.Visibility = Visibility.Collapsed;
                PcFanCurveSlidersPanel.Visibility = Visibility.Visible;

                SliderPcFanLow.Value = Math.Clamp(pc.Config.FanLowPct, SliderPcFanLow.Minimum, SliderPcFanLow.Maximum);
                SliderPcFanMid.Value = Math.Clamp(pc.Config.FanMidPct, SliderPcFanMid.Minimum, SliderPcFanMid.Maximum);
                SliderPcFanHigh.Value = Math.Clamp(pc.Config.FanHighPct, SliderPcFanHigh.Minimum, SliderPcFanHigh.Maximum);
                HighlightPcFanSourceButton(pc.Config.TempSource);
                HighlightPcFanPreset();
                UpdatePcFanLabels();
            }
            else
            {
                var ch = pc.GetChannelsSnapshot(includeInactiveZeroRpm: true).FirstOrDefault(c => c.Id == channelId);
                var ov = pc.GetOrCreateOverride(channelId);
                string dispName = ch?.Name ?? "PC Fan";

                PcFanEditHeaderBox.Visibility = Visibility.Visible;
                TxtPcFanEditTarget.Text = $"Editing: {dispName}";
                TxtPcFanEditTarget.Foreground = new SolidColorBrush(Color.FromRgb(34, 211, 238));
                TxtPcFanRename.Text = ov.CustomName ?? ch?.DefaultName ?? dispName;

                HighlightPcFanModeButton(ov.Mode);
                if (ov.Mode == "fixed")
                {
                    PcFanFixedPanel.Visibility = Visibility.Visible;
                    PcFanCurveSlidersPanel.Visibility = Visibility.Collapsed;
                    SliderPcFanFixed.Value = Math.Clamp(ov.FixedPct, SliderPcFanFixed.Minimum, SliderPcFanFixed.Maximum);
                    LblPcFanFixed.Text = $"{SliderPcFanFixed.Value:F0}%";
                }
                else
                {
                    PcFanFixedPanel.Visibility = Visibility.Collapsed;
                    PcFanCurveSlidersPanel.Visibility = Visibility.Visible;
                    int lo = ov.Mode == "custom-curve" ? ov.FanLowPct : pc.Config.FanLowPct;
                    int md = ov.Mode == "custom-curve" ? ov.FanMidPct : pc.Config.FanMidPct;
                    int hi = ov.Mode == "custom-curve" ? ov.FanHighPct : pc.Config.FanHighPct;
                    string src = ov.Mode == "custom-curve" ? ov.TempSource : pc.Config.TempSource;
                    SliderPcFanLow.Value = Math.Clamp(lo, SliderPcFanLow.Minimum, SliderPcFanLow.Maximum);
                    SliderPcFanMid.Value = Math.Clamp(md, SliderPcFanMid.Minimum, SliderPcFanMid.Maximum);
                    SliderPcFanHigh.Value = Math.Clamp(hi, SliderPcFanHigh.Minimum, SliderPcFanHigh.Maximum);
                    HighlightPcFanSourceButton(src);
                    HighlightPcFanPreset();
                    UpdatePcFanLabels();
                }
            }
        }
        finally
        {
            _initializing = prevInit;
        }

        _lastPcFanSig = "";
        RenderPcFanCurveGraph(_app.LatestTelemetry);
        RefreshPcFansUi();
    }

    private void BtnPcFanBackShared_Click(object sender, RoutedEventArgs e) => SelectPcFanTarget(null);

    private void BtnPcFanSaveName_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_selectedPcFanId)) return;
        _app.PcFans.SetChannelCustomName(_selectedPcFanId, TxtPcFanRename.Text);
        SyncPcFanConfigToStore();
        SelectPcFanTarget(_selectedPcFanId);
        ShowToast($"Renamed fan header to '{(string.IsNullOrWhiteSpace(TxtPcFanRename.Text) ? "Default" : TxtPcFanRename.Text.Trim())}'.");
    }

    private void BtnPcFanMode_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_selectedPcFanId) || sender is not Button b || b.Tag is not string mode) return;
        var ov = _app.PcFans.GetOrCreateOverride(_selectedPcFanId);
        ov.Mode = mode;
        // Ensure this fan is actively checked and PC fan control is active when user assigns an individual mode
        if (!_app.PcFans.Config.EnabledChannels.Contains(_selectedPcFanId))
            _app.PcFans.ToggleChannel(_selectedPcFanId, true);
        if (!_app.PcFans.Config.Enabled)
            _app.PcFans.SetEnabled(true);
        _app.PcFans.InvalidateChannelWriteCache(_selectedPcFanId);
        SyncPcFanConfigToStore();
        SelectPcFanTarget(_selectedPcFanId);
        var t = _app.LatestTelemetry;
        _app.PcFans.Tick(t.TempC, t.CpuTempC, t.CpuTempAvailable, uiVisible: true, forceApply: true);
        ShowToast(mode == "fixed"
            ? $"Set to Fixed {ov.FixedPct}% (active now)."
            : (mode == "custom-curve" ? "Independent curve active for this fan." : "Following Shared Curve."));
    }

    private void HighlightPcFanModeButton(string mode)
    {
        foreach (var b in new[] { BtnPcModeShared, BtnPcModeCurve, BtnPcModeFixed })
        {
            if (b == null) continue;
            bool match = string.Equals(b.Tag as string, mode, StringComparison.OrdinalIgnoreCase);
            b.BorderBrush = new SolidColorBrush(match ? Color.FromRgb(34, 211, 238) : Color.FromRgb(35, 48, 71));
            b.Background = new SolidColorBrush(match ? Color.FromRgb(16, 39, 58) : Color.FromRgb(18, 26, 43));
        }
    }

    private void PcFanFixedSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (LblPcFanFixed != null) LblPcFanFixed.Text = $"{e.NewValue:F0}%";
        if (_initializing || string.IsNullOrEmpty(_selectedPcFanId)) return;
        var ov = _app.PcFans.GetOrCreateOverride(_selectedPcFanId);
        ov.Mode = "fixed";
        ov.FixedPct = (int)e.NewValue;
        if (!_app.PcFans.Config.EnabledChannels.Contains(_selectedPcFanId))
            _app.PcFans.ToggleChannel(_selectedPcFanId, true);
        if (!_app.PcFans.Config.Enabled)
            _app.PcFans.SetEnabled(true);
        _app.PcFans.InvalidateChannelWriteCache(_selectedPcFanId);
        SyncPcFanConfigToStore();
        HighlightPcFanPreset();
        var t = _app.LatestTelemetry;
        _app.PcFans.Tick(t.TempC, t.CpuTempC, t.CpuTempAvailable, uiVisible: true, forceApply: true);
        _lastPcFanSig = "";
        RenderPcFanCurveGraph(_app.LatestTelemetry);
        RefreshPcFansUi();
    }

    private void BtnPcFanSource_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string src)
        {
            if (!string.IsNullOrEmpty(_selectedPcFanId))
            {
                var ov = _app.PcFans.GetOrCreateOverride(_selectedPcFanId);
                ov.Mode = "custom-curve";
                ov.TempSource = src;
                HighlightPcFanModeButton("custom-curve");
                _app.PcFans.InvalidateChannelWriteCache(_selectedPcFanId);
            }
            else
            {
                _app.PcFans.Config.TempSource = src;
                _app.PcFans.InvalidateChannelWriteCache();
            }
            SyncPcFanConfigToStore();
            HighlightPcFanSourceButton(src);
            var t = _app.LatestTelemetry;
            _app.PcFans.Tick(t.TempC, t.CpuTempC, t.CpuTempAvailable, uiVisible: true, forceApply: true);
            _lastPcFanSig = "";
            RefreshPcFansUi();
        }
    }

    private void HighlightPcFanSourceButton(string src)
    {
        foreach (var b in new[] { BtnPcSrcMax, BtnPcSrcGpu, BtnPcSrcCpu })
        {
            if (b == null) continue;
            bool match = string.Equals(b.Tag as string, src, StringComparison.OrdinalIgnoreCase);
            b.BorderBrush = new SolidColorBrush(match ? Color.FromRgb(52, 211, 153) : Color.FromRgb(35, 48, 71));
            b.Background = new SolidColorBrush(match ? Color.FromRgb(11, 38, 34) : Color.FromRgb(18, 26, 43));
        }
    }

    private void PcFanSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_initializing) return;
        var pc = _app.PcFans.Config;
        if (!string.IsNullOrEmpty(_selectedPcFanId))
        {
            var ov = _app.PcFans.GetOrCreateOverride(_selectedPcFanId);
            // Adjusting sliders while an individual fan is selected automatically switches it to its own independent curve!
            if (ov.Mode != "custom-curve")
            {
                ov.Mode = "custom-curve";
                HighlightPcFanModeButton("custom-curve");
            }
            ov.FanLowPct = (int)SliderPcFanLow.Value;
            ov.FanMidPct = (int)SliderPcFanMid.Value;
            ov.FanHighPct = (int)SliderPcFanHigh.Value;
            _app.PcFans.InvalidateChannelWriteCache(_selectedPcFanId);
        }
        else
        {
            pc.FanLowPct = (int)SliderPcFanLow.Value;
            pc.FanMidPct = (int)SliderPcFanMid.Value;
            pc.FanHighPct = (int)SliderPcFanHigh.Value;
            _app.PcFans.InvalidateChannelWriteCache();
        }
        if (!pc.Enabled)
            _app.PcFans.SetEnabled(true);
        SyncPcFanConfigToStore();
        UpdatePcFanLabels();
        HighlightPcFanPreset();
        RenderPcFanCurveGraph(_app.LatestTelemetry);
        if (pc.Enabled)
        {
            var t = _app.LatestTelemetry;
            _app.PcFans.Tick(t.TempC, t.CpuTempC, t.CpuTempAvailable, uiVisible: true, forceApply: true);
        }
        _lastPcFanSig = "";
        RefreshPcFansUi();
    }

    private void UpdatePcFanLabels()
    {
        var pc = _app.PcFans.Config;
        int lo = (int)(SliderPcFanLow?.Value ?? pc.FanLowPct);
        int md = (int)(SliderPcFanMid?.Value ?? pc.FanMidPct);
        int hi = (int)(SliderPcFanHigh?.Value ?? pc.FanHighPct);
        if (LblPcFanLow != null) LblPcFanLow.Text = $"Low ({pc.TempLowC}°C → {lo}%)";
        if (LblPcFanMid != null) LblPcFanMid.Text = $"Gaming ({pc.TempMidC}°C → {md}%)";
        if (LblPcFanHigh != null) LblPcFanHigh.Text = $"Heavy ({pc.TempHighC}°C → {hi}%)";
        if (LblPcHyst != null) LblPcHyst.Text = $"Hysteresis: {pc.HysteresisC}°C";
        if (LblPcRamp != null) LblPcRamp.Text = $"Ramp Delay: {pc.RampDelaySeconds}s";
    }

    private void SyncPcFanConfigToStore()
    {
        var src = _app.PcFans.Config;
        var dst = _app.Store.Settings.PcFans;
        dst.Enabled = src.Enabled;
        dst.TempSource = src.TempSource;
        dst.TempLowC = src.TempLowC;
        dst.FanLowPct = src.FanLowPct;
        dst.TempMidC = src.TempMidC;
        dst.FanMidPct = src.FanMidPct;
        dst.TempHighC = src.TempHighC;
        dst.FanHighPct = src.FanHighPct;
        dst.HysteresisC = src.HysteresisC;
        dst.RampDelaySeconds = src.RampDelaySeconds;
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
        _app.Store.Save();
    }

    private void RefreshPcFansUi()
    {
        if (PcFanChannelsPanel == null || TxtPcFanLive == null) return;
        var pc = _app.PcFans;
        string srcName = pc.Config.TempSource switch
        {
            "gpu" => "GPU",
            "cpu" => "CPU",
            _ => "Max",
        };
        TxtPcFanLive.Text = pc.IsSupported
            ? (pc.Config.Enabled
                ? $"{pc.ControllerLabel} • Active (Shared → {pc.LastTargetPct}% @ {srcName} {pc.LastEffectiveTempC}°C)"
                : $"{pc.ControllerLabel} • Auto BIOS")
            : pc.ControllerLabel;

        var channels = pc.GetChannelsSnapshot();
        string sig = $"{pc.Config.Enabled}|{_selectedPcFanId}|{string.Join(";", channels.Select(c => $"{c.Id}:{c.Name}:{c.Mode}:{c.FixedPct}:{c.Rpm}:{c.ControlPercent}:{c.IsControlled}"))}";
        if (sig == _lastPcFanSig) return;
        _lastPcFanSig = sig;

        PcFanChannelsPanel.Children.Clear();
        if (channels.Count == 0)
        {
            PcFanChannelsPanel.Children.Add(new TextBlock
            {
                Text = _app.Nvml.CpuSensors.IsPawnIoInstalled
                    ? "No connected PWM motherboard fans detected."
                    : "Install optional PawnIO (System Health tab) to unlock motherboard PC & case fan control.",
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)),
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        for (int i = 0; i < channels.Count; i++)
        {
            var ch = channels[i];
            bool isEnabledHeader = pc.Config.EnabledChannels.Contains(ch.Id);
            bool activelyDriven = pc.Config.Enabled && isEnabledHeader;
            bool isSelected = string.Equals(_selectedPcFanId, ch.Id, StringComparison.OrdinalIgnoreCase);

            var row = new Border
            {
                Background = new SolidColorBrush(isSelected
                    ? Color.FromRgb(15, 31, 49)
                    : (activelyDriven ? Color.FromRgb(11, 34, 29) : Color.FromRgb(10, 15, 26))),
                BorderBrush = new SolidColorBrush(isSelected
                    ? Color.FromRgb(34, 211, 238)
                    : (activelyDriven ? Color.FromRgb(21, 94, 75) : Color.FromRgb(28, 38, 57))),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(11, 8, 9, 8),
                Margin = new Thickness(i % 2 == 0 ? 0 : 4, 0, i % 2 == 0 ? 4 : 0, 8),
                Cursor = Cursors.Hand,
                ToolTip = "Click card to customize or rename this fan individually",
            };
            string rowId = ch.Id;
            row.MouseLeftButtonUp += (_, _) => SelectPcFanTarget(isSelected ? null : rowId);

            var dp = new DockPanel();

            var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            var idBtn = new Button
            {
                Content = "Identify",
                Style = (Style)FindResource("GhostButton"),
                Padding = new Thickness(8, 3, 8, 3),
                FontSize = 10,
                Margin = new Thickness(0, 0, 5, 0),
                ToolTip = "Spin ONLY this fan to 100% for 4 seconds so you can see/hear which physical fan it is",
            };
            string idTarget = ch.Id;
            string idName = ch.Name;
            idBtn.Click += async (_, ev) =>
            {
                ev.Handled = true;
                idBtn.IsEnabled = false;
                idBtn.Content = "100%...";
                ShowToast($"Spinning '{idName}' up for 4 seconds — look/listen to identify it!");
                var res = await _app.PcFans.IdentifyChannelAsync(idTarget, 4000);
                idBtn.Content = "Identify";
                idBtn.IsEnabled = true;
                ShowToast(res.Message, !res.Ok);
            };
            rightBtns.Children.Add(idBtn);

            string modeLabel = !isEnabledHeader
                ? "BIOS Auto"
                : ch.Mode switch
                {
                    "fixed" => $"Fixed {ch.FixedPct}%",
                    "custom-curve" => activelyDriven ? "Own Curve" : "Own (Ready)",
                    _ => activelyDriven ? "Shared ON" : "Shared",
                };

            var modeBtn = new Button
            {
                Content = modeLabel,
                Style = (Style)FindResource("GhostButton"),
                Padding = new Thickness(8, 3, 8, 3),
                FontSize = 10,
                BorderBrush = new SolidColorBrush(isEnabledHeader ? Color.FromRgb(52, 211, 153) : Color.FromRgb(35, 48, 71)),
                Foreground = new SolidColorBrush(isEnabledHeader ? Color.FromRgb(110, 231, 183) : Color.FromRgb(148, 163, 184)),
            };
            string idCopy = ch.Id;
            modeBtn.Click += (_, ev) =>
            {
                ev.Handled = true;
                bool next = !pc.Config.EnabledChannels.Contains(idCopy);
                pc.ToggleChannel(idCopy, next);
                if (next && !pc.Config.Enabled)
                    pc.SetEnabled(true);
                SyncPcFanConfigToStore();
                HighlightPcFanPreset();
                if (pc.Config.Enabled)
                {
                    var t = _app.LatestTelemetry;
                    pc.Tick(t.TempC, t.CpuTempC, t.CpuTempAvailable, uiVisible: true, forceApply: true);
                }
                _lastPcFanSig = "";
                RefreshPcFansUi();
            };
            rightBtns.Children.Add(modeBtn);
            DockPanel.SetDock(rightBtns, Dock.Right);
            dp.Children.Add(rightBtns);

            var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var nameRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            nameRow.Children.Add(new TextBlock
            {
                Text = ch.Name,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(isSelected ? Color.FromRgb(34, 211, 238) : Color.FromRgb(241, 245, 249)),
                VerticalAlignment = VerticalAlignment.Center,
            });
            if (ch.PossiblePump)
            {
                nameRow.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(42, 28, 10)),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(120, 68, 15)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(5, 1, 5, 1),
                    Margin = new Thickness(6, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock { Text = "PUMP?", FontSize = 9, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(245, 158, 11)) },
                });
            }
            left.Children.Add(nameRow);
            string stats = ch.Rpm > 0 ? $"{ch.Rpm:N0} RPM  •  {ch.ControlPercent}%" : $"{ch.ControlPercent}%";
            left.Children.Add(new TextBlock
            {
                Text = stats,
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                Margin = new Thickness(0, 2, 0, 0),
            });
            dp.Children.Add(left);

            row.Child = dp;
            PcFanChannelsPanel.Children.Add(row);
        }
    }

    // ==================== OVERLAY & HOTKEYS ====================
    private void BtnTestCornerHud_Click(object sender, RoutedEventArgs e) => _app.ToggleCornerHud();
    private void BtnTestFullOverlay_Click(object sender, RoutedEventArgs e) => _app.ToggleFullOverlay(fromUiButton: true);

    private void BeginHotkeyRecording(string target, string label)
    {
        // Clicking the same button while recording cancels cleanly
        if (_recordingHotkeyTarget == target)
        {
            CancelHotkeyRecordingIfActive();
            return;
        }
        _recordingHotkeyTarget = target;
        // Temporarily unregister global hotkeys so pressing F9 / Alt+E isn't intercepted by Windows!
        _app.Hotkeys.UnregisterAll();
        Focus();
        RefreshOverlayUi();
        ShowToast($"Press any F-key, Insert/Home/Numpad, or Alt/Ctrl/Shift + key for {label} (ESC to cancel).");
    }

    private void CancelHotkeyRecordingIfActive()
    {
        if (_recordingHotkeyTarget == null) return;
        _recordingHotkeyTarget = null;
        _app.RegisterConfiguredHotkeys();
        RefreshOverlayUi();
    }

    private void BtnRecordHudKey_Click(object sender, RoutedEventArgs e) => BeginHotkeyRecording("hud", "Corner Mini HUD");

    private void BtnRecordPanelKey_Click(object sender, RoutedEventArgs e) => BeginHotkeyRecording("panel", "Full Data Panel");

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_recordingHotkeyTarget == null) return;
        e.Handled = true;

        var rawKey = e.Key == Key.System ? e.SystemKey : e.Key;
        if (rawKey == Key.Escape)
        {
            CancelHotkeyRecordingIfActive();
            ShowToast("Hotkey change cancelled.");
            return;
        }

        string? combo = HotkeyManager.FormatKeyEvent(e, out bool needsModifier);
        if (combo == null)
        {
            if (needsModifier)
                ShowToast("Hold Alt, Ctrl, or Shift with letters/numbers (e.g. Alt+G), or press F1–F24 / Insert / Home / Numpad.", isError: true);
            return;
        }

        string target = _recordingHotkeyTarget;
        if (target == "hud")
            _app.Store.Settings.Overlay.HudHotkey = combo;
        else
            _app.Store.Settings.Overlay.PanelHotkey = combo;

        _recordingHotkeyTarget = null;
        _app.ApplyOverlayConfig();
        ShowToast($"Saved shortcut: {combo} ({_app.HotkeyStatusMessage})", isError: _app.HotkeyStatusMessage.Contains("conflict", StringComparison.OrdinalIgnoreCase));
    }

    private void SetHotkeyPreset(string hud, string panel)
    {
        _app.Store.Settings.Overlay.HudHotkey = hud;
        _app.Store.Settings.Overlay.PanelHotkey = panel;
        _app.ApplyOverlayConfig();
        ShowToast($"Hotkeys set to {hud} and {panel}");
    }

    private void BtnPresetEasy_Click(object sender, RoutedEventArgs e) => SetHotkeyPreset("F9", "Alt+E");
    private void BtnPresetF9F10_Click(object sender, RoutedEventArgs e) => SetHotkeyPreset("F9", "F10");
    private void BtnPresetNvidia_Click(object sender, RoutedEventArgs e) => SetHotkeyPreset("Alt+R", "Alt+Z");

    private void BtnPos_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string pos)
        {
            _app.Store.Settings.Overlay.Position = pos;
            HighlightPositionButton(pos);
            _app.ApplyOverlayConfig();
        }
    }

    private void HighlightPositionButton(string pos)
    {
        foreach (var b in new[] { BtnPosTL, BtnPosTR, BtnPosBL, BtnPosBR })
        {
            bool match = (b.Tag as string) == pos;
            b.BorderBrush = new SolidColorBrush(match ? Color.FromRgb(34, 211, 238) : Color.FromRgb(35, 48, 71));
            b.Background = new SolidColorBrush(match ? Color.FromRgb(16, 39, 58) : Color.FromRgb(18, 26, 43));
        }
    }

    private void BtnHudLayout_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string layout) return;
        var ov = _app.Store.Settings.Overlay;
        ov.HudLayout = layout;
        ov.DetailedLayout = layout == "card";
        RefreshModularHudPills();
        _app.ApplyOverlayConfig();
    }

    private void BtnHudScale_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string scale) return;
        _app.Store.Settings.Overlay.HudFontScale = scale;
        RefreshModularHudPills();
        _app.ApplyOverlayConfig();
    }

    private void BtnHudMetric_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string metric) return;
        var ov = _app.Store.Settings.Overlay;
        switch (metric)
        {
            case "fps": ov.ShowFps = !ov.ShowFps; break;
            case "lows": ov.ShowLows = !ov.ShowLows; break;
            case "graph": ov.ShowSparkline = !ov.ShowSparkline; break;
            case "gpu": ov.ShowGpu = !ov.ShowGpu; break;
            case "power": ov.ShowPower = !ov.ShowPower; break;
            case "cpu": ov.ShowCpu = !ov.ShowCpu; break;
            case "vram": ov.ShowVram = !ov.ShowVram; break;
            case "profile": ov.ShowProfile = !ov.ShowProfile; break;
        }
        RefreshModularHudPills();
        _app.ApplyOverlayConfig();
    }

    private void RefreshModularHudPills()
    {
        var ov = _app.Store.Settings.Overlay;
        string lay = ov.ResolvedLayout;
        string sc = (ov.HudFontScale ?? "md").Trim().ToLowerInvariant();

        static void StylePill(Button? btn, bool on, Color accent)
        {
            if (btn == null) return;
            btn.BorderBrush = new SolidColorBrush(on ? accent : Color.FromRgb(35, 48, 71));
            btn.Background = new SolidColorBrush(on ? Color.FromArgb(40, accent.R, accent.G, accent.B) : Color.FromRgb(18, 26, 43));
            btn.Foreground = new SolidColorBrush(on ? Color.FromRgb(248, 250, 252) : Color.FromRgb(148, 163, 184));
        }

        var cyan = Color.FromRgb(34, 211, 238);
        var green = Color.FromRgb(52, 211, 153);
        StylePill(BtnHudBar, lay == "bar", cyan);
        StylePill(BtnHudStack, lay == "stack", cyan);
        StylePill(BtnHudCard, lay == "card", cyan);
        StylePill(BtnHudSizeSm, sc == "sm", cyan);
        StylePill(BtnHudSizeMd, sc == "md", cyan);
        StylePill(BtnHudSizeLg, sc == "lg", cyan);

        StylePill(BtnMetricFps, ov.ShowFps, green);
        StylePill(BtnMetricLows, ov.ShowLows, green);
        StylePill(BtnMetricGraph, ov.ShowSparkline, green);
        StylePill(BtnMetricGpu, ov.ShowGpu, green);
        StylePill(BtnMetricPower, ov.ShowPower, green);
        StylePill(BtnMetricCpu, ov.ShowCpu, green);
        StylePill(BtnMetricVram, ov.ShowVram, green);
        StylePill(BtnMetricProfile, ov.ShowProfile, green);
    }

    private static string FormatHudOpacityLabel(double pct) =>
        pct >= 99 ? "100% · Hardware MPO"
        : pct <= 1 ? "0% · Transparent (Text Only)"
        : $"{pct:F0}% · Translucent";

    private void SliderHudOpacity_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (LblHudOpacity != null)
            LblHudOpacity.Text = FormatHudOpacityLabel(e.NewValue);
        if (_initializing) return;
        _app.Store.Settings.Overlay.Opacity = Math.Clamp(e.NewValue / 100.0, 0.0, 1.0);
        _app.ApplyOverlayConfig();
    }

    // ==================== GAMES (UNIFIED PROFILES, UPSCALERS & SESSIONS) ====================
    public void OnGamesLoaded()
    {
        _lastGamesScanUtc = DateTime.UtcNow;
        if (TabGames.Visibility == Visibility.Visible)
        {
            RenderGamesList();
            RenderSessionHistory();
        }
        RefreshFocusLiveStatus();
    }

    private void RescanGamesQuiet()
    {
        _lastGamesScanUtc = DateTime.UtcNow;
        Task.Run(() =>
        {
            var games = _app.GameScanner.ScanAllGames();
            Dispatcher.BeginInvoke(() =>
            {
                _app.DiscoveredGames.Clear();
                _app.DiscoveredGames.AddRange(games);
                _app.FocusMode.RebuildWatchList(games);
                RenderGamesList();
                RefreshFocusLiveStatus();
            });
        });
    }

    private void TxtGameSearch_TextChanged(object sender, TextChangedEventArgs e) => RenderGamesList();

    private void RenderGamesList()
    {
        if (GamesListPanel == null) return;
        var all = _app.DiscoveredGames;
        var customExes = _app.Store.Settings.Focus.CustomExes;
        int customCount = _app.Store.Settings.PerGameProfiles.Values.Count(v =>
            !string.IsNullOrWhiteSpace(v) &&
            (!v.StartsWith("custom-", StringComparison.OrdinalIgnoreCase) ||
             _app.Store.Settings.CustomProfiles.Any(c => c.Id.Equals(v, StringComparison.OrdinalIgnoreCase))));
        TxtGamesCount.Text = customCount > 0
            ? $"{all.Count + customExes.Count} Games • {customCount} Customized"
            : $"{all.Count + customExes.Count} Games";

        string q = (TxtGameSearch?.Text ?? "").Trim();
        var filteredGames = string.IsNullOrEmpty(q)
            ? all
            : all.Where(g => g.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                             g.Launcher.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                             (g.ExeName?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)).ToList();

        var seenExes = new HashSet<string>(all.Where(g => !string.IsNullOrWhiteSpace(g.ExeName)).Select(g => g.ExeName!), StringComparer.OrdinalIgnoreCase);
        var filteredCustom = customExes
            .Where(exe => !string.IsNullOrWhiteSpace(exe) && !seenExes.Contains(exe) &&
                          (string.IsNullOrEmpty(q) || exe.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        GamesListPanel.Children.Clear();
        if (filteredGames.Count == 0 && filteredCustom.Count == 0)
        {
            GamesListPanel.Children.Add(new TextBlock
            {
                Text = all.Count == 0 ? "Scanning drives..." : "No games match your search.",
                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                Margin = new Thickness(4, 8, 0, 4),
            });
            return;
        }

        // Unified per-game tuning options (every game defaults cleanly to Stock!)
        const string fallbackId = "stock";
        var baseChoices = new List<(string Id, string Label, Color Accent)>
        {
            ("stock", "Stock", Color.FromRgb(226, 232, 240)),
            ("quiet-uv", "Quiet", Color.FromRgb(56, 189, 248)),
            ("balanced-uv", "Balanced", Color.FromRgb(52, 211, 153)),
            ("max-power", "Max Power", Color.FromRgb(167, 139, 250)),
        };

        WrapPanel BuildProfilePills(string exeKey, string gameName, out bool hasOverride)
        {
            var existingKv = _app.Store.Settings.PerGameProfiles.FirstOrDefault(kv =>
                kv.Key.Equals(exeKey, StringComparison.OrdinalIgnoreCase));
            string rawCur = existingKv.Value ?? "";
            bool isCustomCur = _app.Store.Settings.CustomProfiles.Any(c => c.Id.Equals(rawCur, StringComparison.OrdinalIgnoreCase));
            bool isOrphanCustom = rawCur.StartsWith("custom-", StringComparison.OrdinalIgnoreCase) && !isCustomCur;
            hasOverride = !string.IsNullOrWhiteSpace(rawCur) && !isOrphanCustom;
            string curId = !hasOverride ? fallbackId : (isCustomCur ? rawCur : NvmlService.NormalizeProfileId(rawCur));

            var rowChoices = new List<(string Id, string Label, Color Accent)>(baseChoices);
            foreach (var cp in _app.Store.Settings.CustomProfiles)
            {
                // Show global custom profiles everywhere, and game-scoped custom profiles ONLY on their matching game!
                if (cp.MatchesGame(gameName, exeKey) || cp.Id.Equals(curId, StringComparison.OrdinalIgnoreCase))
                    rowChoices.Add((cp.Id, cp.Name, Color.FromRgb(245, 158, 11)));
            }

            var pills = new WrapPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
            foreach (var ch in rowChoices)
            {
                bool active = ch.Id.Equals(curId, StringComparison.OrdinalIgnoreCase);
                var btn = new Button
                {
                    Content = ch.Label,
                    Style = (Style)FindResource("GhostButton"),
                    Padding = new Thickness(8, 3, 8, 3),
                    FontSize = 10.5,
                    Margin = new Thickness(4, 2, 0, 2),
                    BorderBrush = new SolidColorBrush(active ? ch.Accent : Color.FromRgb(35, 48, 71)),
                    Background = new SolidColorBrush(active ? Color.FromArgb(40, ch.Accent.R, ch.Accent.G, ch.Accent.B) : Color.FromRgb(18, 26, 43)),
                    Foreground = new SolidColorBrush(active ? Color.FromRgb(248, 250, 252) : Color.FromRgb(148, 163, 184)),
                };
                string pickId = ch.Id;
                string pickLbl = ch.Label;
                btn.Click += (_, _) =>
                {
                    var oldKeys = _app.Store.Settings.PerGameProfiles.Keys
                        .Where(k => k.Equals(exeKey, StringComparison.OrdinalIgnoreCase)).ToList();
                    foreach (var k in oldKeys) _app.Store.Settings.PerGameProfiles.Remove(k);

                    if (!pickId.Equals(fallbackId, StringComparison.OrdinalIgnoreCase))
                        _app.Store.Settings.PerGameProfiles[exeKey] = pickId;

                    _app.Store.Save();
                    RenderGamesList();
                    ShowToast($"{gameName} → {pickLbl} (auto-applies on launch).");
                };
                pills.Children.Add(btn);
            }

            // Compact Per-Game Extras button (Fans + FPS Cap drawer — stays 1 clean pill when collapsed!)
            var curEx = _app.Store.Settings.PerGameExtras.TryGetValue(exeKey, out var exObj) && exObj != null
                ? exObj
                : new PerGameExtraSettings();
            var exParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(curEx.FanPreset)) exParts.Add(char.ToUpper(curEx.FanPreset[0]) + curEx.FanPreset[1..]);
            if (curEx.FpsCap > 0) exParts.Add($"{curEx.FpsCap} FPS");
            if (LosslessScalingService.IsActiveMode(curEx.LsfgMode))
                exParts.Add(curEx.LsfgMode!.Equals("adaptive", StringComparison.OrdinalIgnoreCase) ? "LSFG Adapt" : $"LSFG {curEx.LsfgMode.ToUpperInvariant()}");
            bool isExpanded = string.Equals(_expandedGameExtrasKey, exeKey, StringComparison.OrdinalIgnoreCase);
            var exBtn = new Button
            {
                Content = exParts.Count > 0 ? string.Join(" · ", exParts) : "⚙",
                Style = (Style)FindResource("GhostButton"),
                Padding = new Thickness(7, 3, 7, 3),
                FontSize = 10.5,
                Margin = new Thickness(6, 2, 0, 2),
                BorderBrush = new SolidColorBrush(isExpanded || exParts.Count > 0 ? Color.FromRgb(34, 211, 238) : Color.FromRgb(35, 48, 71)),
                Background = new SolidColorBrush(isExpanded || exParts.Count > 0 ? Color.FromArgb(30, 34, 211, 238) : Color.FromRgb(18, 26, 43)),
                Foreground = new SolidColorBrush(exParts.Count > 0 ? Color.FromRgb(34, 211, 238) : Color.FromRgb(148, 163, 184)),
                ToolTip = "Per-game Fan Preset, Driver FPS Cap & Lossless Scaling AutoScale",
            };
            string capKey = exeKey;
            exBtn.Click += (_, _) =>
            {
                _expandedGameExtrasKey = string.Equals(_expandedGameExtrasKey, capKey, StringComparison.OrdinalIgnoreCase) ? null : capKey;
                RenderGamesList();
            };
            pills.Children.Add(exBtn);
            return pills;
        }

        Border? BuildExtrasDrawer(string exeKey, string gameName, string? installDir = null)
        {
            if (!string.Equals(_expandedGameExtrasKey, exeKey, StringComparison.OrdinalIgnoreCase))
                return null;

            var cur = _app.Store.Settings.PerGameExtras.TryGetValue(exeKey, out var ex) && ex != null
                ? ex
                : new PerGameExtraSettings();
            int monHz = NvidiaDrsService.GetMonitorMaxHz();
            int vrrCap = Math.Max(57, monHz - 3);
            bool canCap = _app.NvidiaDrs.IsAvailable || (_app.Nvml.GpuVendor == "amd" && _app.Nvml.IsDirectNvmlReady);
            bool lsfgInstalled = _app.LosslessScaling.GetStatus().Installed;

            string ResolveGameExeTarget() =>
                LosslessScalingService.DiscoverPrimaryGameExe(installDir, exeKey);

            async void SaveExtras(string fan, int cap, string lsfg, bool syncLsfgXml = false)
            {
                var next = new PerGameExtraSettings { FanPreset = fan, FpsCap = cap, LsfgMode = lsfg };
                if (!next.HasAnyOverride) _app.Store.Settings.PerGameExtras.Remove(exeKey);
                else _app.Store.Settings.PerGameExtras[exeKey] = next;
                _app.Store.Save();

                bool appliedLive = _app.FocusMode.ApplyLiveExtrasIfActive(exeKey, next.HasAnyOverride ? next : null);
                if (appliedLive)
                {
                    RefreshFocusLiveStatus();
                    RefreshNvidiaDrsUi();
                }

                RenderGamesList();
                string toast = appliedLive
                    ? $"{gameName} extras applied live (reverts on exit)."
                    : $"{gameName} extras saved (auto-applies on launch, reverts on exit).";
                if (syncLsfgXml && lsfgInstalled)
                {
                    bool turningOff = !LosslessScalingService.IsActiveMode(lsfg);
                    bool safeReload = !_app.FocusMode.IsSessionActive || (turningOff && appliedLive);
                    string targetExe = ResolveGameExeTarget();
                    var lsRes = await Task.Run(() =>
                    {
                        var r = _app.LosslessScaling.SyncPerGameProfile(
                            gameName,
                            targetExe,
                            lsfg,
                            monitorHz: monHz,
                            reloadIfRunning: safeReload);
                        if (r.Ok && !turningOff && appliedLive && !LosslessScalingService.IsProcessRunning())
                            _app.LosslessScaling.EnsureRunningMinimized();
                        return r;
                    });
                    toast = LosslessScalingService.IsActiveMode(lsfg)
                        ? $"{lsRes.Message} (use Borderless Windowed in-game)"
                        : lsRes.Message;
                    if (lsRes.Ok && !turningOff && !safeReload && LosslessScalingService.IsProcessRunning())
                        toast += " — open Advanced → Reload Tray to apply mid-game";
                    RefreshWinLsfgUi();
                }

                ShowToast(toast);
            }

            var stack = new StackPanel();
            var bar = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            bar.Children.Add(new TextBlock { Text = "Fans:", FontSize = 11, Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
            foreach (var fp in new (string Id, string Lbl)[] { ("", "Keep"), ("auto", "Auto"), ("silent", "Silent"), ("balanced", "Balanced"), ("cool", "Cool") })
            {
                bool on = string.Equals(cur.FanPreset ?? "", fp.Id, StringComparison.OrdinalIgnoreCase);
                var b = new Button
                {
                    Content = fp.Lbl,
                    Style = (Style)FindResource("GhostButton"),
                    Padding = new Thickness(7, 2, 7, 2),
                    FontSize = 10.5,
                    Margin = new Thickness(0, 0, 4, 2),
                    BorderBrush = new SolidColorBrush(on ? Color.FromRgb(52, 211, 153) : Color.FromRgb(35, 48, 71)),
                    Foreground = new SolidColorBrush(on ? Color.FromRgb(248, 250, 252) : Color.FromRgb(148, 163, 184)),
                };
                string fId = fp.Id;
                b.Click += (_, _) => SaveExtras(fId, cur.FpsCap, cur.LsfgMode ?? "");
                bar.Children.Add(b);
            }

            if (canCap)
            {
                bar.Children.Add(new TextBlock { Text = "FPS Cap:", FontSize = 11, Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 6, 0) });
                var capOpts = new List<(int Val, string Lbl)> { (0, "Off"), (45, "45"), (60, "60"), (120, "120"), (144, "144") };
                if (!capOpts.Any(o => o.Val == vrrCap)) capOpts.Add((vrrCap, $"VRR ({vrrCap})"));
                foreach (var co in capOpts)
                {
                    bool on = cur.FpsCap == co.Val;
                    var b = new Button
                    {
                        Content = co.Lbl,
                        Style = (Style)FindResource("GhostButton"),
                        Padding = new Thickness(7, 2, 7, 2),
                        FontSize = 10.5,
                        Margin = new Thickness(0, 0, 4, 2),
                        BorderBrush = new SolidColorBrush(on ? Color.FromRgb(34, 211, 238) : Color.FromRgb(35, 48, 71)),
                        Foreground = new SolidColorBrush(on ? Color.FromRgb(248, 250, 252) : Color.FromRgb(148, 163, 184)),
                    };
                    int cVal = co.Val;
                    b.Click += (_, _) => SaveExtras(cur.FanPreset ?? "", cVal, cur.LsfgMode ?? "");
                    bar.Children.Add(b);
                }
            }
            stack.Children.Add(bar);

            if (lsfgInstalled)
            {
                var lsBar = new WrapPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) };
                lsBar.Children.Add(new TextBlock { Text = "LSFG:", FontSize = 11, Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
                bool isOff = !LosslessScalingService.IsActiveMode(cur.LsfgMode);
                foreach (var lm in new (string Id, string Lbl)[] { ("", "Off"), ("2x", "2×"), ("3x", "3×") })
                {
                    bool on = lm.Id == "" ? isOff : string.Equals(cur.LsfgMode ?? "", lm.Id, StringComparison.OrdinalIgnoreCase);
                    var b = new Button
                    {
                        Content = lm.Lbl,
                        Style = (Style)FindResource("GhostButton"),
                        Padding = new Thickness(9, 2, 9, 2),
                        FontSize = 10.5,
                        Margin = new Thickness(0, 0, 4, 2),
                        BorderBrush = new SolidColorBrush(on ? (lm.Id == "" ? Color.FromRgb(148, 163, 184) : Color.FromRgb(52, 211, 153)) : Color.FromRgb(35, 48, 71)),
                        Foreground = new SolidColorBrush(on ? Color.FromRgb(248, 250, 252) : Color.FromRgb(148, 163, 184)),
                    };
                    string mId = lm.Id;
                    b.Click += (_, _) => SaveExtras(cur.FanPreset ?? "", cur.FpsCap, mId, syncLsfgXml: true);
                    lsBar.Children.Add(b);
                }
                stack.Children.Add(lsBar);
            }

            return new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(13, 21, 36)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(28, 44, 68)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 6, 10, 4),
                Margin = new Thickness(0, 8, 0, 0),
                Child = stack,
            };
        }

        // Resolve currently running game (works across Steam, Battle.net, EA, Epic, Xbox & custom EXEs!)
        var activeTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddActiveToken(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            string n = CustomGpuProfile.NormalizeGameToken(raw);
            if (!string.IsNullOrWhiteSpace(n)) activeTokens.Add(n);
        }
        AddActiveToken(_app.ActiveGame?.Name);
        AddActiveToken(_app.ActiveGame?.ExeName);
        AddActiveToken(_app.FocusMode.ActiveGameName);
        AddActiveToken(_app.LatestTelemetry.ActivePresentProcess);

        bool IsCurrentlyPlaying(string name, string? exe)
        {
            if (activeTokens.Count == 0) return false;
            if (!string.IsNullOrWhiteSpace(name) && activeTokens.Contains(CustomGpuProfile.NormalizeGameToken(name)))
                return true;
            if (!string.IsNullOrWhiteSpace(exe) && activeTokens.Contains(CustomGpuProfile.NormalizeGameToken(exe)))
                return true;
            return false;
        }

        foreach (var game in filteredGames)
        {
            string exeKey = !string.IsNullOrWhiteSpace(game.ExeName) ? game.ExeName : game.Name;
            bool isPlaying = IsCurrentlyPlaying(game.Name, game.ExeName);
            var profilePills = BuildProfilePills(exeKey, game.Name, out bool hasOverride);

            var card = new Border
            {
                Background = new SolidColorBrush(isPlaying
                    ? Color.FromRgb(11, 28, 34)
                    : (hasOverride ? Color.FromRgb(13, 25, 40) : Color.FromRgb(10, 15, 26))),
                BorderBrush = new SolidColorBrush(isPlaying
                    ? Color.FromRgb(34, 128, 102)
                    : (hasOverride ? Color.FromRgb(27, 65, 92) : Color.FromRgb(28, 38, 57))),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Margin = new Thickness(0, 0, 0, 8),
                Padding = new Thickness(14, 10, 12, 10),
            };
            var root = new StackPanel();

            var topRow = new DockPanel();
            DockPanel.SetDock(profilePills, Dock.Right);
            topRow.Children.Add(profilePills);

            var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
            var nameLine = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            nameLine.Children.Add(new TextBlock
            {
                Text = game.Name,
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 8, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            if (isPlaying)
                nameLine.Children.Add(MakePill("● PLAYING", Color.FromRgb(52, 211, 153), Color.FromRgb(14, 46, 39)));
            nameLine.Children.Add(MakePill(game.Launcher.ToUpperInvariant(), Color.FromRgb(148, 163, 184), Color.FromRgb(23, 33, 52)));
            if (!game.ModSafe)
                nameLine.Children.Add(MakePill("Anti-Cheat", Color.FromRgb(251, 113, 133), Color.FromRgb(54, 15, 25)));
            titleStack.Children.Add(nameLine);
            topRow.Children.Add(titleStack);
            root.Children.Add(topRow);

            var extrasDrawer = BuildExtrasDrawer(exeKey, game.Name, game.InstallDir);
            if (extrasDrawer != null) root.Children.Add(extrasDrawer);

            // Only show an upscaler row when the game is Mod-Safe, matches the active GPU vendor,
            // AND actually has an upgrade or backup available!
            // Never clutter Anti-Cheat games with unclickable Read-Only DLL walls.
            if (game.ModSafe)
            {
                string gpuVendor = _app.Nvml.GpuVendor;
                bool isNvidiaRtx = gpuVendor == "nvidia" &&
                    _app.Nvml.GpuName.Contains("RTX", StringComparison.OrdinalIgnoreCase);

                foreach (var up in game.Upscalers)
                {
                    if (!ShouldShowUpscalerForGpu(up, game, gpuVendor, isNvidiaRtx)) continue;
                    bool hasNewer = _app.UpscalerVault.HasNewerVersion(up, out var newerVault) && newerVault != null;
                    if (!hasNewer && !up.HasBackup) continue;

                    var upRow = new Border
                    {
                        Background = new SolidColorBrush(Color.FromRgb(13, 21, 36)),
                        BorderBrush = new SolidColorBrush(Color.FromRgb(28, 38, 57)),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(8),
                        Padding = new Thickness(11, 6, 10, 6),
                        Margin = new Thickness(0, 8, 0, 0),
                    };
                    var dp = new DockPanel();
                    var info = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                    info.Children.Add(new TextBlock { Text = up.Label, FontSize = 11.5, FontWeight = FontWeights.Medium, Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225)), Margin = new Thickness(0, 0, 8, 0) });
                    info.Children.Add(MakePill($"v{up.Version}", Color.FromRgb(245, 158, 11), Color.FromRgb(15, 23, 42)));
                    DockPanel.SetDock(info, Dock.Left);
                    dp.Children.Add(info);

                    var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
                    if (hasNewer && newerVault != null)
                    {
                        var upgradeBtn = new Button
                        {
                            Content = $"Upgrade → v{newerVault.Version}",
                            Style = (Style)FindResource("PrimaryButton"),
                            Padding = new Thickness(10, 4, 10, 4),
                            FontSize = 11,
                            Margin = new Thickness(0, 0, 6, 0),
                            ToolTip = $"Verified signed by {newerVault.SignerName} — auto-backs up original DLL first",
                        };
                        var capturedVault = newerVault;
                        upgradeBtn.Click += (_, _) =>
                        {
                            var res = _app.GameScanner.SwapUpscalerDll(game, up, capturedVault.VaultPath);
                            ShowToast(res.Message, !res.Ok);
                            if (res.Ok) RescanGamesQuiet();
                        };
                        actions.Children.Add(upgradeBtn);
                    }
                    if (up.HasBackup)
                    {
                        var restoreBtn = new Button
                        {
                            Content = "Restore",
                            Style = (Style)FindResource("GhostButton"),
                            Padding = new Thickness(10, 4, 10, 4),
                            FontSize = 11,
                        };
                        restoreBtn.Click += (_, _) =>
                        {
                            var res = _app.GameScanner.RestoreUpscalerBackup(up);
                            ShowToast(res.Message, !res.Ok);
                            if (res.Ok) RescanGamesQuiet();
                        };
                        actions.Children.Add(restoreBtn);
                    }

                    DockPanel.SetDock(actions, Dock.Right);
                    dp.Children.Add(actions);
                    upRow.Child = dp;
                    root.Children.Add(upRow);
                }
            }

            card.Child = root;
            if (isPlaying)
                GamesListPanel.Children.Insert(0, card);
            else
                GamesListPanel.Children.Add(card);
        }

        // Also show added Custom EXEs (e.g. Overwatch.exe) right in the same unified list!
        foreach (var exe in filteredCustom)
        {
            string displayName = exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe[..^4] : exe;
            bool isPlaying = IsCurrentlyPlaying(displayName, exe);
            var profilePills = BuildProfilePills(exe, displayName, out bool hasOverride);

            var card = new Border
            {
                Background = new SolidColorBrush(isPlaying
                    ? Color.FromRgb(11, 28, 34)
                    : (hasOverride ? Color.FromRgb(13, 25, 40) : Color.FromRgb(10, 15, 26))),
                BorderBrush = new SolidColorBrush(isPlaying
                    ? Color.FromRgb(34, 128, 102)
                    : (hasOverride ? Color.FromRgb(27, 65, 92) : Color.FromRgb(28, 38, 57))),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Margin = new Thickness(0, 0, 0, 8),
                Padding = new Thickness(14, 10, 12, 10),
            };
            var root = new StackPanel();
            var dp = new DockPanel();
            DockPanel.SetDock(profilePills, Dock.Right);
            dp.Children.Add(profilePills);

            var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
            left.Children.Add(new TextBlock { Text = displayName, FontSize = 13.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 8, 0) });
            if (isPlaying)
                left.Children.Add(MakePill("● PLAYING", Color.FromRgb(52, 211, 153), Color.FromRgb(14, 46, 39)));
            left.Children.Add(MakePill("CUSTOM", Color.FromRgb(34, 211, 238), Color.FromRgb(16, 39, 58)));
            dp.Children.Add(left);
            root.Children.Add(dp);

            var customExtrasDrawer = BuildExtrasDrawer(exe, displayName);
            if (customExtrasDrawer != null) root.Children.Add(customExtrasDrawer);

            card.Child = root;
            if (isPlaying)
                GamesListPanel.Children.Insert(0, card);
            else
                GamesListPanel.Children.Add(card);
        }
    }

    private static bool ShouldShowUpscalerForGpu(
        UpscalerDllInfo up,
        DiscoveredGame game,
        string gpuVendor,
        bool isNvidiaRtx)
    {
        // Always show any DLL that already has a backup so the user can restore it.
        if (up.HasBackup) return true;

        bool isDlss = up.Kind is "dlss" or "dlssg" or "dlssd";
        bool isFsr = up.Kind == "fsr";
        bool isXess = up.Kind == "xess";

        return gpuVendor switch
        {
            // On NVIDIA RTX GPUs, stick to DLSS and skip AMD FSR / Intel XeSS clutter.
            // On older non-RTX NVIDIA (GTX), hide unsupported DLSS and allow FSR / XeSS.
            "nvidia" => isNvidiaRtx ? isDlss : !isDlss,

            // On AMD Radeon GPUs, never show NVIDIA-only DLSS; prefer FSR (show XeSS only if no FSR).
            "amd" => !isDlss && (isFsr || (isXess && !game.Upscalers.Any(u => u.Kind == "fsr"))),

            // On Intel Arc GPUs, never show NVIDIA-only DLSS; prefer XeSS (show FSR only if no XeSS).
            "intel" => !isDlss && (isXess || (isFsr && !game.Upscalers.Any(u => u.Kind == "xess"))),

            _ => true,
        };
    }

    private static string FormatProfileShort(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "Keep Active";
        return NvmlService.GetProfileDisplayName(id);
    }

    private static Border MakePill(string text, Color fg, Color bg) => new()
    {
        Background = new SolidColorBrush(bg),
        BorderBrush = new SolidColorBrush(Color.FromArgb(90, fg.R, fg.G, fg.B)),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(8, 2, 8, 2),
        Margin = new Thickness(0, 0, 6, 0),
        Child = new TextBlock { Text = text, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(fg) },
    };

    // ==================== SYSTEM HEALTH ====================
    private HealthAuditReport? _lastHealthReport;

    private void BtnCopyHealthReport_Click(object sender, RoutedEventArgs e)
    {
        var specs = _app.HardwareSpecs.GetSpecs();
        var gpuId = _app.Nvml.GetGpuPciIdentity();
        var report = _lastHealthReport ?? _app.HealthAudit.RunAudit(
            specs, _app.LatestTelemetry.PcieLink, _app.LatestTelemetry, _app.Nvml.GetBar1TotalMb(), _app.Nvml.GetVbiosVersion(), gpuId);
        string text = HealthAuditService.FormatPlainTextReport(report, specs);
        try
        {
            Clipboard.SetText(text);
            ShowToast("Copied full System Health snapshot to clipboard.");
        }
        catch { ShowToast("Could not access clipboard.", isError: true); }
    }

    private void BtnRevertAll_Click(object sender, RoutedEventArgs e)
    {
        var res = _app.HealthAudit.RevertAllToSnapshot();
        ShowToast(res.Message, !res.Ok);
        RefreshHealthAudit();
    }

    private int _healthAuditRunning;

    private void RefreshHealthAudit() => RefreshHealthAuditAsync();

    private void RefreshHealthAuditAsync()
    {
        if (System.Threading.Interlocked.CompareExchange(ref _healthAuditRunning, 1, 0) != 0)
            return;

        var liveSnap = _app.LatestTelemetry;
        Task.Run(() =>
        {
            try
            {
                var specs = _app.HardwareSpecs.GetSpecs();
                var gpuId = _app.Nvml.GetGpuPciIdentity();
                int bar1Mb = _app.Nvml.GetBar1TotalMb();
                string? vbios = _app.Nvml.GetVbiosVersion();
                var report = _app.HealthAudit.RunAudit(
                    specs,
                    liveSnap.PcieLink,
                    liveSnap,
                    bar1Mb,
                    vbios,
                    gpuId);
                Dispatcher.BeginInvoke(() => RenderHealthReport(report));
            }
            catch { }
            finally
            {
                System.Threading.Interlocked.Exchange(ref _healthAuditRunning, 0);
            }
        });
    }

    private void RenderHealthReport(HealthAuditReport report)
    {
        _lastHealthReport = report;

        TxtHealthScore.Text = $"{report.Score}";
        TxtHealthScore.Foreground = report.Score >= 85
            ? new SolidColorBrush(Color.FromRgb(52, 211, 153))
            : report.Score >= 65
                ? new SolidColorBrush(Color.FromRgb(245, 158, 11))
                : new SolidColorBrush(Color.FromRgb(251, 113, 133));

        int issueCount = report.Items.Count(i => i.Status != "optimal");
        TxtHealthSub.Text = issueCount == 0
            ? "All hardware, storage, stability & gaming checks look healthy."
            : $"{issueCount} check{(issueCount == 1 ? "" : "s")} flagged below — hardware, storage & 14-day stability verified.";
        TxtSnapshotBadge.Text = report.HasSnapshot ? $"Backup saved {report.SnapshotDate}" : "Auto-backup enabled";
        BtnRevertAll.Visibility = report.HasSnapshot ? Visibility.Visible : Visibility.Collapsed;
        BtnRevertAll.IsEnabled = report.HasSnapshot;

        // 4-Pillar Snapshot Bar (Hardware · Storage · Stability (14d) · Gaming OS)
        HealthPillarsPanel.Children.Clear();
        for (int idx = 0; idx < report.Pillars.Count; idx++)
        {
            var pillar = report.Pillars[idx];
            Color dotColor = pillar.Status switch
            {
                "action" => Color.FromRgb(251, 113, 133),
                "warn" => Color.FromRgb(245, 158, 11),
                _ => Color.FromRgb(52, 211, 153),
            };
            Color borderColor = pillar.Status switch
            {
                "action" => Color.FromRgb(95, 31, 46),
                "warn" => Color.FromRgb(90, 62, 18),
                _ => Color.FromRgb(30, 41, 59),
            };
            Color bgColor = pillar.Status switch
            {
                "action" => Color.FromRgb(28, 15, 22),
                "warn" => Color.FromRgb(27, 22, 14),
                _ => Color.FromRgb(15, 22, 34),
            };

            var stack = new StackPanel();
            var topRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 5) };
            topRow.Children.Add(new System.Windows.Shapes.Ellipse
            {
                Width = 7,
                Height = 7,
                Fill = new SolidColorBrush(dotColor),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0),
            });
            topRow.Children.Add(new TextBlock
            {
                Text = pillar.Name,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
            });
            stack.Children.Add(topRow);

            stack.Children.Add(new TextBlock
            {
                Text = pillar.Value,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = pillar.Status == "optimal"
                    ? new SolidColorBrush(Color.FromRgb(248, 250, 252))
                    : new SolidColorBrush(dotColor),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            stack.Children.Add(new TextBlock
            {
                Text = pillar.Subtext,
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)),
                Margin = new Thickness(0, 2, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            var pCard = new Border
            {
                Background = new SolidColorBrush(bgColor),
                BorderBrush = new SolidColorBrush(borderColor),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(13, 11, 13, 11),
                Margin = new Thickness(idx > 0 ? 10 : 0, 0, 0, 0),
                ToolTip = $"{pillar.Name}: {pillar.Value} — {pillar.Subtext}",
                Child = stack,
            };
            HealthPillarsPanel.Children.Add(pCard);
        }

        HealthItemsPanel.Children.Clear();
        // Surface ONLY actionable/warning checks as full cards; collapse passing checks into 1 compact expandable row
        var flaggedItems = report.Items
            .Where(i => i.Status != "optimal")
            .OrderBy(i => i.Status == "action" ? 0 : 1)
            .ToList();
        var passedItems = report.Items
            .Where(i => i.Status == "optimal")
            .ToList();

        if (flaggedItems.Count == 0)
        {
            var allGood = new Border
            {
                Style = (Style)FindResource("CardBorder"),
                BorderBrush = new SolidColorBrush(Color.FromRgb(21, 94, 75)),
                Background = new SolidColorBrush(Color.FromRgb(11, 34, 29)),
                Margin = new Thickness(0, 0, 0, 12),
                Padding = new Thickness(16, 13, 16, 13),
                Child = new TextBlock
                {
                    Text = $"✓ All {passedItems.Count} verified hardware, stability & gaming checks passed — zero bottlenecks detected.",
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153)),
                    TextWrapping = TextWrapping.Wrap,
                },
            };
            HealthItemsPanel.Children.Add(allGood);
        }

        foreach (var item in flaggedItems)
        {
            Color statusColor = item.Status switch
            {
                "action" => Color.FromRgb(251, 113, 133),
                "warn" => Color.FromRgb(245, 158, 11),
                _ => Color.FromRgb(52, 211, 153),
            };
            string statusLabel = item.Status switch
            {
                "action" => "Fix Recommended",
                "warn" => "Can Improve",
                _ => "Optimal",
            };

            var card = new Border
            {
                Style = (Style)FindResource("CardBorder"),
                Margin = new Thickness(0, 0, 0, 12),
                Padding = new Thickness(18, 15, 18, 15),
            };
            var dp = new DockPanel();

            if (item.CanAutoFix)
            {
                var right = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
                var btn = new Button
                {
                    Content = "Fix",
                    Style = (Style)FindResource("PrimaryButton"),
                    Padding = new Thickness(14, 7, 14, 7),
                };
                string itemId = item.Id;
                btn.Click += (_, _) =>
                {
                    var res = _app.HealthAudit.ApplyFix(itemId);
                    ShowToast(res.Message, !res.Ok);
                    RefreshHealthAudit();
                };
                right.Children.Add(btn);
                DockPanel.SetDock(right, Dock.Right);
                dp.Children.Add(right);
            }
            else if (item.Id == "refresh-rate" && item.Status != "optimal")
            {
                var right = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
                var btn = new Button
                {
                    Content = "Display Settings",
                    Style = (Style)FindResource("PrimaryButton"),
                    Padding = new Thickness(13, 7, 13, 7),
                };
                btn.Click += (_, _) =>
                {
                    try { Process.Start(new ProcessStartInfo { FileName = "ms-settings:display-advanced", UseShellExecute = true }); } catch { }
                };
                right.Children.Add(btn);
                DockPanel.SetDock(right, Dock.Right);
                dp.Children.Add(right);
            }
            else if (!string.IsNullOrWhiteSpace(item.ActionUrl) || !string.IsNullOrWhiteSpace(item.CopyText))
            {
                var right = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
                string? url = item.ActionUrl;
                string? copy = item.CopyText;
                var btn = new Button
                {
                    Content = !string.IsNullOrWhiteSpace(item.ActionLabel) ? item.ActionLabel : "Copy GPU IDs",
                    Style = (Style)FindResource("PrimaryButton"),
                    Padding = new Thickness(13, 7, 13, 7),
                };
                btn.Click += (_, _) =>
                {
                    bool copied = false;
                    if (!string.IsNullOrWhiteSpace(copy))
                    {
                        try { Clipboard.SetText(copy); copied = true; } catch { }
                    }
                    if (!string.IsNullOrWhiteSpace(url))
                    {
                        try { Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true }); } catch { }
                        ShowToast(copied ? "Opened TechPowerUp VBIOS lookup & copied GPU IDs to clipboard." : "Opened TechPowerUp VBIOS lookup.");
                    }
                    else if (copied)
                    {
                        ShowToast("Copied GPU IDs to clipboard.");
                    }
                };
                right.Children.Add(btn);
                DockPanel.SetDock(right, Dock.Right);
                dp.Children.Add(right);
            }

            var left = new StackPanel { Margin = new Thickness(0, 0, 18, 0) };
            var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 5) };
            head.Children.Add(new TextBlock { Text = item.Title, FontSize = 14.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 10, 0) });
            head.Children.Add(MakePill(statusLabel, statusColor, Color.FromRgb(15, 23, 42)));
            left.Children.Add(head);

            left.Children.Add(new TextBlock
            {
                Text = $"{item.CurrentValue}   →   {item.RecommendedValue}",
                FontSize = 12.5,
                Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                Margin = new Thickness(0, 0, 0, 3),
            });
            left.Children.Add(new TextBlock
            {
                Text = item.Impact,
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                TextWrapping = TextWrapping.Wrap,
            });
            if (!item.CanAutoFix && !string.IsNullOrWhiteSpace(item.TransparencyNote))
            {
                left.Children.Add(new TextBlock
                {
                    Text = $"How to fix: {item.TransparencyNote}",
                    FontSize = 11.5,
                    FontWeight = FontWeights.Medium,
                    Foreground = BrCyan,
                    Margin = new Thickness(0, 5, 0, 0),
                    TextWrapping = TextWrapping.Wrap,
                });
            }
            dp.Children.Add(left);

            card.Child = dp;
            HealthItemsPanel.Children.Add(card);
        }

        if (passedItems.Count > 0)
        {
            var passedContainer = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 10, 0, 0) };
            foreach (var pItem in passedItems)
            {
                var row = new Border
                {
                    BorderBrush = new SolidColorBrush(Color.FromRgb(24, 34, 52)),
                    BorderThickness = new Thickness(0, 1, 0, 0),
                    Padding = new Thickness(2, 8, 2, 8),
                    ToolTip = pItem.Impact,
                };
                var rdp = new DockPanel();
                var valTxt = new TextBlock
                {
                    Text = pItem.CurrentValue,
                    FontSize = 11.5,
                    Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(12, 0, 0, 0),
                };
                DockPanel.SetDock(valTxt, Dock.Right);
                rdp.Children.Add(valTxt);

                var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                titleRow.Children.Add(new TextBlock
                {
                    Text = "✓",
                    FontSize = 12,
                    FontWeight = FontWeights.Bold,
                    Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153)),
                    Margin = new Thickness(0, 0, 8, 0),
                });
                titleRow.Children.Add(new TextBlock
                {
                    Text = pItem.Title,
                    FontSize = 12.5,
                    Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                });
                rdp.Children.Add(titleRow);
                row.Child = rdp;
                passedContainer.Children.Add(row);
            }

            var toggleBtn = new Button
            {
                Content = $"✓ {passedItems.Count} Passed Checks  ▾",
                Style = (Style)FindResource("GhostButton"),
                Padding = new Thickness(10, 4, 10, 4),
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153)),
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            toggleBtn.Click += (_, _) =>
            {
                bool show = passedContainer.Visibility != Visibility.Visible;
                passedContainer.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                toggleBtn.Content = show
                    ? $"✓ {passedItems.Count} Passed Checks  ▴"
                    : $"✓ {passedItems.Count} Passed Checks  ▾";
            };

            var passedCard = new Border
            {
                Style = (Style)FindResource("CardBorder"),
                Padding = new Thickness(16, 12, 16, 12),
                Child = new StackPanel { Children = { toggleBtn, passedContainer } },
            };
            HealthItemsPanel.Children.Add(passedCard);
        }
    }

    // ==================== CUSTOM GAME EXES ====================
    private void BtnAddCustomExe_Click(object sender, RoutedEventArgs e)
    {
        string exe = (TxtCustomExe.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(exe)) return;
        if (!exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) exe += ".exe";

        var list = _app.Store.Settings.Focus.CustomExes;
        if (!list.Contains(exe, StringComparer.OrdinalIgnoreCase))
        {
            list.Add(exe);
            _app.Store.Save();
            _app.FocusMode.RebuildWatchList(_app.DiscoveredGames);
            RenderCustomExes();
            RenderGamesList();
            ShowToast($"Added {exe}.");
        }
        TxtCustomExe.Text = "";
    }

    private void RenderCustomExes()
    {
        CustomExesPanel.Children.Clear();
        foreach (var exe in _app.Store.Settings.Focus.CustomExes.ToList())
        {
            var pill = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(15, 23, 42)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(51, 65, 85)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(10, 5, 8, 5),
                Margin = new Thickness(0, 0, 6, 6),
            };
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(new TextBlock { Text = exe, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
            var del = new Button
            {
                Content = "✕",
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Foreground = new SolidColorBrush(Color.FromRgb(251, 113, 133)),
                Cursor = Cursors.Hand,
                FontSize = 11,
            };
            del.Click += (_, _) =>
            {
                _app.Store.Settings.Focus.CustomExes.Remove(exe);
                _app.Store.Save();
                _app.FocusMode.RebuildWatchList(_app.DiscoveredGames);
                RenderCustomExes();
                RenderGamesList();
            };
            sp.Children.Add(del);
            pill.Child = sp;
            CustomExesPanel.Children.Add(pill);
        }
        CustomExesPanel.Visibility = CustomExesPanel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshFocusLiveStatus()
    {
        string? activeGame = !string.IsNullOrWhiteSpace(_app.ActiveGame?.Name)
            ? _app.ActiveGame!.Name
            : _app.FocusMode.ActiveGameName;
        bool inGame = !string.IsNullOrWhiteSpace(activeGame);

        if (_app.FocusMode.IsSessionActive || inGame)
        {
            TxtFocusLiveTitle.Text = $"Profile Active — {activeGame}";
            TxtFocusLiveTitle.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
            TxtFocusLiveSub.Text = _app.FocusMode.LastActions.Count > 0
                ? string.Join("  •  ", _app.FocusMode.LastActions)
                : "Game detected — profile active.";
            FocusStatusCard.BorderBrush = new SolidColorBrush(Color.FromRgb(52, 211, 153));
        }
        else
        {
            int count = _app.DiscoveredGames.Count(g => g.ExeName != null) + _app.Store.Settings.Focus.CustomExes.Count;
            TxtFocusLiveTitle.Text = _app.Store.Settings.Focus.Enabled
                ? $"Standby — Watching {count} games"
                : "Auto-Switch is Off";
            TxtFocusLiveTitle.Foreground = new SolidColorBrush(Color.FromRgb(248, 250, 252));
            TxtFocusLiveSub.Text = _app.FocusMode.LastActions.Count > 0
                ? $"Last revert: {string.Join(" • ", _app.FocusMode.LastActions)}"
                : (_app.Store.Settings.Focus.Enabled
                    ? "Auto-switches GPU profile & logs match stats when you launch a game."
                    : "Turn on Auto-Switch to apply per-game GPU tuning & log match stats automatically.");
            FocusStatusCard.BorderBrush = new SolidColorBrush(Color.FromRgb(28, 38, 57));
        }
    }
}
