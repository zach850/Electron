using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ElectronLinux.Models;
using ElectronLinux.Services;
using ElectronLinux.Windows;

namespace ElectronLinux;

public partial class MainWindow : Window
{
    private readonly App _app;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _toastTimer;
    private readonly List<LinuxTelemetrySnapshot> _history = new(65);
    private LinuxTelemetrySnapshot _latest = new();
    private HandheldTelemetrySnapshot _latestHh = new();
    private LinuxMiniHudWindow? _miniHud;
    private bool _hhSyncingUi;
    private bool _hhSlidersInitialized;

    private bool _initializing = true;
    private bool _slidersInitialized;
    private bool _syncingCustomInputs;
    private string _chartMode = "gpu";
    private string? _selectedPcFanId;
    private string _lastPcFanSig = "";
    private string _lastOverviewFansSig = "";

    private List<LinuxGameInfo> _games = new();
    private List<LinuxUeConfigInfo> _ueConfigs = new();
    private LinuxUpdateInfo? _latestUpdate;
    private bool _isUpdating;
    private string? _selectedDiffGame;
    private string? _selectedAdvisorGoal;
    private DateTime _lastDiffRenderUtc = DateTime.MinValue;
    private string? _selectedCustomProfileScope;
    private string? _expandedGameExtrasKey;
    private string _lastActiveGameKey = "";
    private bool _draggingVfCurve;
    private bool _vfCurveExpanded;
    private int _perGameTick;
    private int _perGamePolling;
    private DateTime _lastGamesScanUtc = DateTime.UtcNow;

    public MainWindow() : this((App)Application.Current!) { }

    public MainWindow(App app)
    {
        _app = app;
        InitializeComponent();

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };
        _toastTimer.Tick += (_, _) =>
        {
            ToastBanner.IsVisible = false;
            _toastTimer.Stop();
        };

        Closing += (_, _) =>
        {
            try { _miniHud?.Close(); _miniHud = null; } catch { }
            _app.CleanupHardware();
        };
        Opened += (_, _) =>
        {
            FitToWorkingArea();
            LinuxEnvironment.SignalElevatedReady();
        };
        _app.PerGameProfiles.ProfileAutoApplied += profId => Dispatcher.UIThread.Post(() =>
        {
            RenderProfilesGrid();
            SyncCustomSlidersToProfile(profId);
            RefreshGamesFocusBanner();
        });
        _app.PerGameProfiles.SessionsChanged += () => Dispatcher.UIThread.Post(RenderLinuxRecentMatches);
        _app.PerGameProfiles.SilentCrashPromptChanged += prompt => Dispatcher.UIThread.Post(() =>
        {
            RefreshSilentCrashBanner();
            if (prompt != null)
                ShowToast($"⚠ {prompt.GameName} exited on {prompt.ProfileLabel} — open Games tab to step back.");
        });
        _app.Calibrator.StateChanged += () => Dispatcher.UIThread.Post(RefreshLinuxCalibratorUi);
        _app.Calibrator.CalibrationCompleted += res => Dispatcher.UIThread.Post(() =>
        {
            RefreshLinuxCalibratorUi();
            RenderProfileDiffCard(force: true);
            RenderLinuxVfCurveGraph(_latest);
            ShowToast($"Silicon calibrated: {res.Summary}");
        });
        _app.AutoAb.StateChanged += () => Dispatcher.UIThread.Post(RefreshGamesFocusBanner);
        _app.AutoAb.TestCompleted += msg => Dispatcher.UIThread.Post(() =>
        {
            RefreshGamesFocusBanner();
            RenderGamesList();
            RenderProfileDiffCard(force: true);
            ShowToast(msg);
        });
        _app.ProfileDiff.DiffUpdated += () =>
        {
            if ((DateTime.UtcNow - _lastDiffRenderUtc).TotalSeconds < 3.0) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (IsVisible && WindowState != WindowState.Minimized && TabGames.IsVisible)
                    RenderProfileDiffCard(force: false);
            });
        };

        RefreshPrivilegeUi();
        TopHandheldBadge.IsVisible = _app.Handheld.IsHandheld;
        SideBackendLabel.Text = _app.Handheld.IsHandheld
            ? $"{_app.Handheld.Backend} + EC"
            : (_app.Gpu.Vendor == "NVIDIA"
                ? "NVML + hwmon"
                : (_app.Gpu.Vendor == "AMD" ? "DRM sysfs + hwmon" : "sysfs + hwmon"));

        _app.Handheld.ProfileAutoSwitched += msg => Dispatcher.UIThread.Post(() => ShowToast(msg));

        LoadSettingsIntoUi();
        SelectTuningSubTab("fans");
        SelectTab(_app.Handheld.IsHandheld ? "handheld" : "overview");
        HighlightChartMode();
        _initializing = false;

        PollTick();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => PollTick();
        _timer.Start();

        Task.Run(() =>
        {
            var (games, ues) = _app.GameScanner.ScanAll();
            var health = _app.HealthAudit.RunAudit();
            Dispatcher.UIThread.Post(() =>
            {
                _games = games;
                _ueConfigs = ues;
                _app.PerGameProfiles.UpdateGames(games);
                RenderUeConfigs();
                RenderGamesList();
                RenderHealthReport(health);
            });
        });

        _ = Task.Run(async () =>
        {
            await Task.Delay(4000);
            var upd = await LinuxUpdateCheckService.CheckOnceAsync();
            if (upd.HasUpdate)
            {
                _latestUpdate = upd;
                Dispatcher.UIThread.Post(() =>
                {
                    BtnUpdateAvailable.Content = $"Update {upd.LatestTag}";
                    BtnUpdateAvailable.IsVisible = true;
                });
            }
        });
    }

    private async void BtnUpdateAvailable_Click(object? sender, RoutedEventArgs e)
    {
        if (_isUpdating) return;
        _isUpdating = true;
        BtnUpdateAvailable.IsEnabled = false;
        try
        {
            var upd = _latestUpdate;
            if (upd == null || !upd.HasUpdate)
            {
                BtnUpdateAvailable.Content = "Checking...";
                upd = await LinuxUpdateCheckService.CheckOnceAsync();
            }
            if (!upd.HasUpdate)
            {
                ShowToast($"You're on the latest version (v{LinuxUpdateCheckService.CurrentVersion}).");
                return;
            }

            _latestUpdate = upd;
            if (!await ConfirmInstallUpdateAsync(upd))
                return;

            ShowToast($"Downloading Electron {upd.LatestTag}...");
            var res = await LinuxUpdateCheckService.DownloadAndApplyUpdateAsync(upd, status =>
            {
                Dispatcher.UIThread.Post(() => BtnUpdateAvailable.Content = status);
            });

            if (res.Ok)
            {
                BtnUpdateAvailable.Content = "Restarting...";
                ShowToast(res.Message);
                await Task.Delay(350);
                Close();
                return;
            }

            ShowToast(res.Message, isError: true);
        }
        finally
        {
            _isUpdating = false;
            BtnUpdateAvailable.IsEnabled = true;
            if (_latestUpdate is { HasUpdate: true } latest)
                BtnUpdateAvailable.Content = $"Update {latest.LatestTag}";
        }
    }

    private async Task<bool> ConfirmInstallUpdateAsync(LinuxUpdateInfo upd)
    {
        bool confirmed = false;
        var dlg = new Window
        {
            Width = 420,
            SizeToContent = SizeToContent.Height,
            SystemDecorations = SystemDecorations.None,
            Background = Brushes.Transparent,
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent },
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };

        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(new TextBlock
        {
            Text = $"Install Electron {upd.LatestTag}?",
            FontSize = 16,
            FontWeight = FontWeight.SemiBold,
            Foreground = BrushHex("#F8FAFC"),
        });
        stack.Children.Add(new TextBlock
        {
            Text = $"A newer version ({upd.LatestTag}) is available. You're currently on v{LinuxUpdateCheckService.CurrentVersion}.\n\nElectron will download Electron-Linux-x64.tar.gz, swap the binary in place, and restart automatically with all profiles and settings preserved.",
            FontSize = 12.5,
            Foreground = BrushHex("#94A3B8"),
            TextWrapping = TextWrapping.Wrap,
        });

        var btnRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 6, 0, 0),
        };
        var cancelBtn = new Button { Content = "Not Now", Padding = new Thickness(14, 7) };
        cancelBtn.Classes.Add("ghost");
        cancelBtn.Click += (_, _) => { confirmed = false; dlg.Close(); };

        var installBtn = new Button { Content = $"Update to {upd.LatestTag}", Padding = new Thickness(14, 7) };
        installBtn.Classes.Add("primary");
        installBtn.Click += (_, _) => { confirmed = true; dlg.Close(); };

        btnRow.Children.Add(cancelBtn);
        btnRow.Children.Add(installBtn);
        stack.Children.Add(btnRow);

        dlg.Content = new Border
        {
            Background = BrushHex("#0D1322"),
            BorderBrush = BrushHex("#22D3EE"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(20),
            Child = stack,
        };

        await dlg.ShowDialog(this);
        return confirmed;
    }

    // ==================== HELPERS ====================
    private static SolidColorBrush BrushHex(string hex) => new(Color.Parse(hex));

    private void ShowToast(string msg, bool isError = false)
    {
        TxtToast.Text = msg;
        ToastBanner.BorderBrush = BrushHex(isError ? "#FB7185" : "#22D3EE");
        ToastBanner.IsVisible = true;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void LoadSettingsIntoUi()
    {
        var fc = _app.Gpu.FanCurve;
        SliderGpuLow.Value = Math.Clamp(fc.FanLowPct, SliderGpuLow.Minimum, SliderGpuLow.Maximum);
        SliderGpuMid.Value = Math.Clamp(fc.FanMidPct, SliderGpuMid.Minimum, SliderGpuMid.Maximum);
        SliderGpuHigh.Value = Math.Clamp(fc.FanHighPct, SliderGpuHigh.Minimum, SliderGpuHigh.Maximum);
        SliderGpuHyst.Value = Math.Clamp(fc.HysteresisC, 0, 6);
        SliderGpuRamp.Value = Math.Clamp(fc.RampDelaySeconds, 0, 8);
        UpdateGpuFanLabels();
        HighlightGpuFanPreset();
        var pcInit = _app.PcFans.Config;
        SliderPcHyst.Value = Math.Clamp(pcInit.HysteresisC, 0, 6);
        SliderPcRamp.Value = Math.Clamp(pcInit.RampDelaySeconds, 0, 8);
        UpdatePcFanLabels();
        RefreshSilentCrashBanner();

        var pc = _app.PcFans.Config;
        SliderPcLow.Value = Math.Clamp(pc.FanLowPct, SliderPcLow.Minimum, SliderPcLow.Maximum);
        SliderPcMid.Value = Math.Clamp(pc.FanMidPct, SliderPcMid.Minimum, SliderPcMid.Maximum);
        SliderPcHigh.Value = Math.Clamp(pc.FanHighPct, SliderPcHigh.Minimum, SliderPcHigh.Maximum);
        UpdatePcFanLabels();
        HighlightPcFanSourceButton(pc.TempSource);
        HighlightPcFanPreset();

        var mh = _app.Store.Settings.MangoHud;
        RefreshModularLinuxHudPills();
        SliderMangoOpacity.Value = Math.Clamp(mh.OpacityPct, 0, 100);
        LblMangoOpacity.Text = $"{mh.OpacityPct}%";
        HighlightMangoPos(mh.Position);
        HighlightMangoKey(mh.ToggleKey);
        RefreshMangoHudUi();

        RenderProfilesGrid();
        RenderSavedCustomProfiles();
        RefreshPcFansUi();
        InitHandheldUi();
    }

    // ==================== LIVE TELEMETRY TICK ====================
    private void PollTick()
    {
        var t = _app.Gpu.Poll();
        _latest = t;
        _history.Add(t);
        if (_history.Count > 60) _history.RemoveAt(0);

        if (_app.Handheld.IsHandheld || TabHandheld.IsVisible || _miniHud != null)
        {
            _latestHh = _app.Handheld.Poll();
            _app.Handheld.TickAutoTdp(t.GpuLoadPercent, _latestHh.ApuPowerW);
            _app.Handheld.RecordEfficiencyTick(_latestHh, t.CpuTempC, t.TempC);
            if (TabHandheld.IsVisible)
                RefreshHandheldTab(_latestHh, t);
        }

        if (_miniHud != null)
            _miniHud.UpdateTelemetry(t, _latestHh);

        _app.PcFans.Tick(t.TempC, t.CpuTempC, t.CpuTempAvailable);
        _app.Calibrator.Tick(t);
        _app.AutoAb.Tick(t, _app.PerGameProfiles.ActiveGameName);
        _app.PerGameProfiles.RecordSessionSample(t);
        if (TabTuning.IsVisible && SubTabProfiles.IsVisible)
        {
            RefreshLinuxCalibratorUi();
            RenderLinuxVfCurveGraph(t);
        }
        // Passive SOTA A/B profile diff recording (zero extra syscalls; menus <35% GPU load filtered inside service)
        string? diffGameName = _app.PerGameProfiles.ActiveGameName;
        if (string.IsNullOrWhiteSpace(diffGameName) && t.GpuLoadPercent >= 45)
            diffGameName = "Active 3D Session";
        if (!string.IsNullOrWhiteSpace(diffGameName))
        {
            string activeProfId = _app.Store.Settings.ActiveProfileId;
            string activeProfLabel = ResolveLinuxProfileLabel(activeProfId);
            _app.ProfileDiff.RecordSample(diffGameName, activeProfId, activeProfLabel, t);
        }

        // Poll /proc off the Avalonia UI thread (non-reentrant) so UI stays 60fps silky smooth
        if ((++_perGameTick % 2) == 0 && System.Threading.Interlocked.CompareExchange(ref _perGamePolling, 1, 0) == 0)
        {
            Task.Run(() =>
            {
                try { _app.PerGameProfiles.PollTick(); }
                finally { System.Threading.Interlocked.Exchange(ref _perGamePolling, 0); }
            });
        }

        if (TabHardware.IsVisible)
            RefreshHardwareTab(t);
        if (TabGames.IsVisible)
        {
            RefreshGamesFocusBanner();
            string curActive = _app.PerGameProfiles.ActiveGameName ?? "";
            if (!string.Equals(curActive, _lastActiveGameKey, StringComparison.OrdinalIgnoreCase))
            {
                _lastActiveGameKey = curActive;
                RenderGamesList();
                RenderProfileDiffCard(force: true);
            }
        }

        string shortGpu = t.GpuName.Replace("NVIDIA GeForce ", "", StringComparison.OrdinalIgnoreCase);
        TopGpuPill.Text = $"{shortGpu} • {t.TempC}°C";
        SideFooterMeta.Text = string.IsNullOrEmpty(t.DriverVersion)
            ? $"v{LinuxUpdateCheckService.CurrentVersion} • {t.SelfRamMb:F0} MB"
            : $"v{LinuxUpdateCheckService.CurrentVersion} • {t.DriverVersion} • {t.SelfRamMb:F0} MB";

        if (!_slidersInitialized && t.PowerMaxW > 0)
        {
            _slidersInitialized = true;
            SliderPowerLimit.Minimum = Math.Max(50, t.PowerMinW);
            SliderPowerLimit.Maximum = Math.Max(t.PowerDefaultW, t.PowerMaxW);
            SliderPowerLimit.Value = Math.Clamp(t.PowerLimitW > 0 ? t.PowerLimitW : t.PowerDefaultW, SliderPowerLimit.Minimum, SliderPowerLimit.Maximum);
            SliderClockCap.Maximum = Math.Max(2400, t.CoreClockMaxMhz + 200);
            if (LblVfUnit != null) LblVfUnit.Text = _app.Gpu.Vendor == "AMD" ? "mV" : "MHz";
            SyncCustomSlidersToProfile(_app.Store.Settings.ActiveProfileId);
            UpdateAllCustomTuningBoxes();
        }

        if (TabOverview.IsVisible)
        {
            GpuHeaderName.Text = t.GpuName;
            GpuHeaderSub.Text = $"{t.CpuName}" +
                (string.IsNullOrEmpty(t.DriverVersion) ? "" : $"  •  {t.DriverVersion}") +
                (string.IsNullOrEmpty(t.PcieLink) ? "" : $"  •  {t.PcieLink}");

            KpiGpuLoad.Text = $"{t.GpuLoadPercent}%";
            KpiGpuClock.Text = $"{t.CoreClockMhz} MHz • {t.PState}" + (t.CoreVfOffsetMhz != 0 ? $" ({t.CoreVfOffsetMhz:+#;-#;0})" : "");
            KpiTemp.Text = $"{t.TempC}°C";
            KpiTemp.Foreground = BrushHex(t.TempC >= 82 ? "#FB7185" : t.TempC >= 74 ? "#F59E0B" : "#34D399");
            KpiFan.Text = t.HotspotTempC > 0 ? $"Hotspot {t.HotspotTempC:F0}°C • Fan {t.FanPercent}%" : $"Fan {t.FanPercent}% • {(_app.Gpu.FanCurve.Enabled ? "Custom" : "Auto")}";
            KpiPower.Text = $"{t.PowerDrawW:F0} W";
            KpiPowerLim.Text = t.VoltageMv > 0 ? $"{t.VoltageMv:F0} mV • Limit {t.PowerLimitW} W" : $"Limit {t.PowerLimitW} W";
            KpiVram.Text = $"{t.VramUsedMb / 1024.0:F1} GB";
            string cpuT = t.CpuTempAvailable ? $" • {t.CpuTempC:F0}°C" : "";
            KpiCpuRam.Text = $"of {t.VramTotalMb / 1024.0:F0} GB • CPU {t.CpuLoadPercent}%{cpuT}";

            UpdateMainChart(t);
            UpdateOverviewFansStrip(t);
        }

        if (TabTuning.IsVisible)
        {
            string capStr = _app.Gpu.ActiveClockCapMhz > 0 ? $"Cap {_app.Gpu.ActiveClockCapMhz} MHz" : "Uncapped";
            TxtLiveVfReadout.Text = $"V/F {t.CoreVfOffsetMhz:+#;-#;0} MHz • {capStr} • {t.PowerLimitW}W";
            TxtGpuFanLive.Text = $"{shortGpu} • {(_app.Gpu.FanCurve.Enabled ? "Custom Curve" : "Auto BIOS")} • {t.FanPercent}% • {t.TempC}°C";
            RenderGpuFanCurveGraph(t);
            RenderPcFanCurveGraph(t);
            RefreshPcFansUi();
        }
    }

    // ==================== NAVIGATION ====================
    private void SelectTab(string tab)
    {
        TabOverview.IsVisible = tab == "overview";
        TabHandheld.IsVisible = tab == "handheld";
        TabTuning.IsVisible = tab == "tuning";
        TabOverlay.IsVisible = tab == "overlay";
        TabGames.IsVisible = tab == "games";
        TabHealth.IsVisible = tab == "health";
        TabHardware.IsVisible = tab == "hardware";

        SetNavHighlight(NavOverview, tab == "overview");
        SetNavHighlight(NavHandheld, tab == "handheld");
        SetNavHighlight(NavTuning, tab == "tuning");
        SetNavHighlight(NavOverlay, tab == "overlay");
        SetNavHighlight(NavGames, tab == "games");
        SetNavHighlight(NavHealth, tab == "health");
        SetNavHighlight(NavHardware, tab == "hardware");

        if (tab == "handheld")
        {
            _latestHh = _app.Handheld.Poll();
            RefreshHandheldTab(_latestHh, _latest);
        }

        if (tab == "tuning")
        {
            RenderGpuFanCurveGraph(_latest);
            RenderPcFanCurveGraph(_latest);
            RefreshPcFansUi();
        }
        if (tab == "games")
        {
            RenderProfileDiffCard(force: true);
            RenderGamesList();
            RefreshGamesFocusBanner();
            if ((DateTime.UtcNow - _lastGamesScanUtc).TotalMinutes >= 2.0)
                RescanGamesQuiet();
        }
        if (tab == "hardware")
            RefreshHardwareTab(_latest);
        if (tab == "health")
            RenderHealthReport(_app.HealthAudit.RunAudit());
    }

    private static void SetNavHighlight(Button btn, bool active)
    {
        btn.Background = active ? BrushHex("#102134") : Brushes.Transparent;
        btn.BorderBrush = active ? BrushHex("#22D3EE") : Brushes.Transparent;
        btn.Foreground = BrushHex(active ? "#F8FAFC" : "#94A3B8");
    }

    private void NavOverview_Click(object? s, RoutedEventArgs e) => SelectTab("overview");
    private void NavHandheld_Click(object? s, RoutedEventArgs e) => SelectTab("handheld");
    private void NavTuning_Click(object? s, RoutedEventArgs e) => SelectTab("tuning");
    private void NavOverlay_Click(object? s, RoutedEventArgs e) => SelectTab("overlay");
    private void NavGames_Click(object? s, RoutedEventArgs e) => SelectTab("games");
    private void NavHealth_Click(object? s, RoutedEventArgs e) => SelectTab("health");
    private void NavHardware_Click(object? s, RoutedEventArgs e) => SelectTab("hardware");

    private void RefreshHardwareTab(LinuxTelemetrySnapshot t)
    {
        var specs = _app.HardwareSpecs.GetSpecs();
        HwGpuName.Text = t.GpuName;
        HwGpuSub.Text = $"{t.GpuVendor} • Driver {(string.IsNullOrEmpty(t.DriverVersion) ? "Kernel" : t.DriverVersion)}";

        HwGpuPanel.Children.Clear();
        void AddRow(StackPanel panel, string k, string v, string colorHex = "#E2E8F0")
        {
            var dp = new DockPanel();
            var val = new TextBlock { Text = v, FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = BrushHex(colorHex), HorizontalAlignment = HorizontalAlignment.Right };
            DockPanel.SetDock(val, Dock.Right);
            dp.Children.Add(val);
            dp.Children.Add(new TextBlock { Text = k, FontSize = 12, Foreground = BrushHex("#94A3B8") });
            panel.Children.Add(dp);
        }

        AddRow(HwGpuPanel, "Core Clock", $"{t.CoreClockMhz} MHz (Max {t.CoreClockMaxMhz})", "#22D3EE");
        AddRow(HwGpuPanel, "Memory Clock", $"{t.MemClockMhz} MHz");
        AddRow(HwGpuPanel, "GPU Load", $"{t.GpuLoadPercent}%", "#22D3EE");
        AddRow(HwGpuPanel, "Core Temp", $"{t.TempC}°C", t.TempC >= 80 ? "#FB7185" : "#34D399");
        if (t.HotspotTempC > 0) AddRow(HwGpuPanel, "Hotspot Temp", $"{t.HotspotTempC:F0}°C", t.HotspotTempC >= 92 ? "#FB7185" : "#F59E0B");
        AddRow(HwGpuPanel, "Board Power", $"{t.PowerDrawW:F1} W / {t.PowerLimitW} W");
        if (t.VoltageMv > 0) AddRow(HwGpuPanel, "Core Voltage", $"{t.VoltageMv:F0} mV");
        AddRow(HwGpuPanel, "VRAM Usage", $"{t.VramUsedMb / 1024.0:F1} / {t.VramTotalMb / 1024.0:F0} GB", "#A78BFA");
        AddRow(HwGpuPanel, "Fan Speed", $"{t.FanPercent}%");
        if (!string.IsNullOrEmpty(t.PcieLink)) AddRow(HwGpuPanel, "PCIe Link", t.PcieLink);
        AddRow(HwGpuPanel, "Performance State", t.PState);

        HwCpuName.Text = specs.CpuModel;
        HwCpuPanel.Children.Clear();
        AddRow(HwCpuPanel, "Cores / Threads", $"{specs.PhysicalCores}C / {specs.LogicalThreads}T", "#34D399");
        AddRow(HwCpuPanel, "Live Load / Clock", $"{t.CpuLoadPercent}% • {(t.CpuClockMhz > 0 ? $"{t.CpuClockMhz} MHz" : "Active")}");
        if (t.CpuTempAvailable) AddRow(HwCpuPanel, "Package Temp", $"{t.CpuTempC:F0}°C", t.CpuTempC >= 85 ? "#FB7185" : "#FCD34D");
        AddRow(HwCpuPanel, "L2 / L3 Cache", specs.CpuCache);

        HwSystemPanel.Children.Clear();
        AddRow(HwSystemPanel, "Motherboard", $"{specs.BoardVendor} {specs.BoardModel}".Trim());
        AddRow(HwSystemPanel, "BIOS", $"{specs.BiosVersion} ({specs.BiosDate})");
        AddRow(HwSystemPanel, "OS Distro", specs.OsDistro);
        AddRow(HwSystemPanel, "Kernel", specs.KernelVersion);
        AddRow(HwSystemPanel, "System Memory", $"{t.RamUsedGb:F1} / {(specs.RamTotalGb > 0 ? specs.RamTotalGb : t.RamTotalGb):F1} GB");
        var fans = _app.PcFans.GetChannelsSnapshot();
        if (fans.Count > 0)
            AddRow(HwSystemPanel, "Fan Controllers", string.Join(", ", fans.Select(f => f.ControllerName).Distinct()));
    }

    private async void BtnCopyLinuxSpecs_Click(object? s, RoutedEventArgs e)
    {
        var fans = _app.PcFans.GetChannelsSnapshot();
        string fanStr = string.Join(", ", fans.Select(f => f.ControllerName).Distinct());
        string text = _app.HardwareSpecs.FormatSpecsForClipboard(_latest, fanStr);
        if (Clipboard != null)
            await Clipboard.SetTextAsync(text);
        ShowToast("Copied full Linux hardware summary to clipboard.");
    }

    private void RefreshGamesFocusBanner()
    {
        if (_app.AutoAb.IsRunning)
        {
            TxtGamesFocusTitle.Text = _app.AutoAb.StatusText;
            TxtGamesFocusTitle.Foreground = BrushHex("#22D3EE");
            TxtGamesFocusSub.Text = "Hands-free Welch + Kneedle A/B test running...";
            if (BtnAutoAb != null) { BtnAutoAb.Content = "Cancel A/B"; BtnAutoAb.IsVisible = true; }
            return;
        }
        if (BtnAutoAb != null)
        {
            BtnAutoAb.Content = "Auto-A/B";
            BtnAutoAb.IsVisible = _app.PerGameProfiles.IsSessionActive && _app.Gpu.IsTuningSupported;
        }
        if (_app.PerGameProfiles.IsSessionActive)
        {
            TxtGamesFocusTitle.Text = $"Profile Active — {_app.PerGameProfiles.ActiveGameName}";
            TxtGamesFocusTitle.Foreground = BrushHex("#34D399");
            TxtGamesFocusSub.Text = $"Applied '{_app.PerGameProfiles.ActiveProfileId}' (auto-reverts on exit)";
        }
        else
        {
            int customCnt = _app.Store.Settings.PerGameProfiles.Count;
            TxtGamesFocusTitle.Text = $"Standby — Watching {_games.Count} games";
            TxtGamesFocusTitle.Foreground = BrushHex("#E2E8F0");
            TxtGamesFocusSub.Text = customCnt > 0
                ? $"{customCnt} game(s) customized • all others default to Stock"
                : "All games default to Stock unless customized below.";
        }
    }

    private void BtnRerunAb_Click(object? s, RoutedEventArgs e)
    {
        if (_app.AutoAb.IsRunning)
        {
            _app.AutoAb.Cancel();
            ShowToast("Auto-A/B test cancelled.");
            RefreshGamesFocusBanner();
            return;
        }
        string? liveGame = _app.PerGameProfiles.ActiveGameName;
        var res = _app.AutoAb.Start(liveGame ?? "", _selectedAdvisorGoal, forceRetest: true);
        ShowToast(res.Message);
        RefreshGamesFocusBanner();
    }

    private void RefreshSilentCrashBanner()
    {
        var p = _app.PerGameProfiles.PendingSilentCrashPrompt;
        if (p == null)
        {
            SilentCrashBanner.IsVisible = false;
            return;
        }
        SilentCrashBanner.IsVisible = true;
        bool isAmd = _app.Gpu.Vendor.Equals("AMD", StringComparison.OrdinalIgnoreCase);
        string unit = isAmd ? "mV" : "MHz";
        TxtSilentCrashTitle.Text = $"{p.GameName} closed unexpectedly on {p.ProfileLabel}";
        TxtSilentCrashDetail.Text = $"{p.Reason}. Step back {p.OldCoreVf:+#;-#;0}→{p.SuggestedCoreVf:+#;-#;0} {unit} for {p.GameName}?";
        BtnSilentCrashStepBack.Content = $"Step Back ({p.SuggestedCoreVf:+#;-#;0} {unit})";
    }

    private void BtnSilentCrashStepBack_Click(object? s, RoutedEventArgs e)
    {
        var res = _app.PerGameProfiles.ApplyManualGameStepBack();
        RefreshSilentCrashBanner();
        RenderProfilesGrid();
        RenderGamesList();
        RenderProfileDiffCard(force: true);
        ShowToast(res.Message);
    }

    private void BtnSilentCrashDismiss_Click(object? s, RoutedEventArgs e)
    {
        _app.PerGameProfiles.DismissSilentCrashPrompt();
        RefreshSilentCrashBanner();
    }

    private async void BtnExportBackup_Click(object? s, RoutedEventArgs e)
    {
        try
        {
            var sp = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (sp == null) return;
            var file = await sp.SaveFilePickerAsync(new Avalonia.Platform.Storage.FilePickerSaveOptions
            {
                Title = "Export Electron Backup",
                SuggestedFileName = $"electron-linux-backup-{DateTime.Now:yyyy-MM-dd}.json",
                DefaultExtension = "json",
            });
            if (file == null) return;
            var res = _app.Store.ExportBackup(file.Path.LocalPath, _latest.GpuName);
            ShowToast(res.Message);
        }
        catch (Exception ex) { ShowToast($"Export failed: {ex.Message}"); }
    }

    private async void BtnImportBackup_Click(object? s, RoutedEventArgs e)
    {
        try
        {
            var sp = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (sp == null) return;
            var files = await sp.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
            {
                Title = "Import Electron Backup",
                AllowMultiple = false,
            });
            if (files.Count == 0) return;
            var res = _app.Store.ImportBackup(files[0].Path.LocalPath, _latest.GpuName);
            if (res.Ok)
            {
                _initializing = true;
                _app.Gpu.FanCurve.HysteresisC = _app.Store.Settings.GpuFanCurve.HysteresisC;
                _app.Gpu.FanCurve.RampDelaySeconds = _app.Store.Settings.GpuFanCurve.RampDelaySeconds;
                _app.PcFans.Config.HysteresisC = _app.Store.Settings.PcFans.HysteresisC;
                _app.PcFans.Config.RampDelaySeconds = _app.Store.Settings.PcFans.RampDelaySeconds;
                LoadSettingsIntoUi();
                _initializing = false;
                RenderProfilesGrid();
                RenderGamesList();
                SyncMiniHudStyle();
            }
            ShowToast(res.Message);
        }
        catch (Exception ex) { ShowToast($"Import failed: {ex.Message}"); }
    }

    private void BtnAutoAb_Click(object? s, RoutedEventArgs e)
    {
        if (_app.AutoAb.IsRunning)
        {
            _app.AutoAb.Cancel();
            ShowToast("Auto-A/B test cancelled.");
            RefreshGamesFocusBanner();
            return;
        }
        var res = _app.AutoAb.Start(_app.PerGameProfiles.ActiveGameName ?? "", _selectedAdvisorGoal);
        ShowToast(res.Message, !res.Ok);
        RefreshGamesFocusBanner();
    }

    private void OverviewFansCard_Pressed(object? s, PointerPressedEventArgs e)
    {
        SelectTuningSubTab("fans");
        SelectTab("tuning");
    }

    private void FitToWorkingArea()
    {
        try
        {
            var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
            if (screen == null) return;
            double scale = Math.Max(1.0, screen.Scaling);
            double availW = screen.WorkingArea.Width / scale;
            double availH = screen.WorkingArea.Height / scale;
            if (availW > 600 && Width > availW - 24)
                Width = Math.Max(MinWidth, availW - 24);
            if (availH > 420 && Height > availH - 36)
                Height = Math.Max(MinHeight, availH - 36);
        }
        catch { }
    }

    private void RefreshPrivilegeUi()
    {
        bool isRoot = LinuxEnvironment.IsRoot();
        bool daemonReady = !isRoot && LinuxDaemonClient.IsAvailable(forceCheck: true);
        BtnUnlockRoot.IsVisible = !isRoot && !daemonReady;
        SidePrivilegeLabel.Text = isRoot
            ? "Root Tuning Active"
            : (daemonReady ? "Daemon Tuning Active" : "Read-Only (Click Enable)");
        SidePrivilegeLabel.Foreground = BrushHex((isRoot || daemonReady) ? "#34D399" : "#94A3B8");
    }

    private async void BtnUnlockRoot_Click(object? s, RoutedEventArgs e)
    {
        BtnUnlockRoot.IsEnabled = false;
        BtnUnlockRoot.Content = "Enabling daemon...";
        ShowToast("Enter your password once to install the background tuning daemon (zero password prompts on future launches).");
        var res = await Task.Run(LinuxDaemonClient.InstallAndStartDaemon);
        BtnUnlockRoot.IsEnabled = true;
        BtnUnlockRoot.Content = "Enable Tuning";
        RefreshPrivilegeUi();
        ShowToast(res.Message, !res.Ok);
    }

    // ==================== OVERVIEW CHART & PROFILES ====================
    private void UpdateMainChart(LinuxTelemetrySnapshot t)
    {
        if (_chartMode == "gpu")
        {
            TxtChartTitle.Text = "Live GPU Utilization";
            TxtChartCurrent.Text = $"{t.GpuLoadPercent}%";
            TxtChartCurrent.Foreground = BrushHex("#22D3EE");
            MainChartLine.Stroke = BrushHex("#22D3EE");
            RenderPolyline(MainChartCanvas, MainChartLine, _history.Select(x => (double)x.GpuLoadPercent).ToList(), 0, 100);
        }
        else if (_chartMode == "cpu-temp")
        {
            TxtChartTitle.Text = "Live CPU Package Temperature";
            TxtChartCurrent.Text = t.CpuTempAvailable ? $"{t.CpuTempC:F0}°C" : "N/A";
            TxtChartCurrent.Foreground = BrushHex("#F59E0B");
            MainChartLine.Stroke = BrushHex("#F59E0B");
            RenderPolyline(MainChartCanvas, MainChartLine, _history.Select(x => x.CpuTempC).ToList(), 25, 100);
        }
        else
        {
            TxtChartTitle.Text = "Live GPU Temperature";
            TxtChartCurrent.Text = $"{t.TempC}°C";
            TxtChartCurrent.Foreground = BrushHex("#34D399");
            MainChartLine.Stroke = BrushHex("#34D399");
            RenderPolyline(MainChartCanvas, MainChartLine, _history.Select(x => (double)x.TempC).ToList(), 25, 95);
        }
    }

    private static void RenderPolyline(Canvas canvas, Polyline line, IReadOnlyList<double> values, double minVal, double maxVal)
    {
        if (values.Count < 2) return;
        double w = canvas.Bounds.Width > 10 ? canvas.Bounds.Width : 780;
        double h = canvas.Bounds.Height > 10 ? canvas.Bounds.Height : 120;
        var pts = new Points();
        for (int i = 0; i < values.Count; i++)
        {
            double x = (double)i / (values.Count - 1) * w;
            double norm = Math.Clamp((values[i] - minVal) / Math.Max(1, maxVal - minVal), 0, 1);
            double y = h - norm * (h - 8) - 4;
            pts.Add(new Point(x, y));
        }
        line.Points = pts;
    }

    private void BtnChartGpu_Click(object? s, RoutedEventArgs e) { _chartMode = "gpu"; HighlightChartMode(); UpdateMainChart(_latest); }
    private void BtnChartTemp_Click(object? s, RoutedEventArgs e) { _chartMode = "temp"; HighlightChartMode(); UpdateMainChart(_latest); }
    private void BtnChartCpuTemp_Click(object? s, RoutedEventArgs e) { _chartMode = "cpu-temp"; HighlightChartMode(); UpdateMainChart(_latest); }

    private void HighlightChartMode()
    {
        BtnChartGpu.BorderBrush = BrushHex(_chartMode == "gpu" ? "#22D3EE" : "#233047");
        BtnChartTemp.BorderBrush = BrushHex(_chartMode == "temp" ? "#34D399" : "#233047");
        BtnChartCpuTemp.BorderBrush = BrushHex(_chartMode == "cpu-temp" ? "#F59E0B" : "#233047");
    }

    private void UpdateOverviewFansStrip(LinuxTelemetrySnapshot t)
    {
        var pcCh = _app.PcFans.GetChannelsSnapshot();
        string sig = $"{t.FanPercent}|{_app.Gpu.FanCurve.Enabled}|{string.Join(";", pcCh.Select(c => $"{c.Name}:{c.Rpm}:{c.ControlPercent}:{c.IsControlled}"))}";
        if (sig == _lastOverviewFansSig) return;
        _lastOverviewFansSig = sig;

        OverviewFansPanel.Children.Clear();
        void AddChip(string name, string val, string accentHex, bool customOn)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(new TextBlock { Text = name, FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = BrushHex(accentHex) });
            sp.Children.Add(new TextBlock { Text = val, FontSize = 11, Foreground = BrushHex("#E2E8F0") });
            OverviewFansPanel.Children.Add(new Border
            {
                Background = BrushHex(customOn ? "#0C212C" : "#0A0F1A"),
                BorderBrush = BrushHex(customOn ? accentHex : "#1C2639"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(9, 4),
                Margin = new Thickness(0, 2, 6, 2),
                Child = sp,
            });
        }

        AddChip("GPU", $"{t.FanPercent}%", "#22D3EE", _app.Gpu.FanCurve.Enabled);
        foreach (var ch in pcCh)
            AddChip(ch.Name, ch.Rpm > 0 ? $"{ch.Rpm:N0} RPM" : $"{ch.ControlPercent}%", ch.PossiblePump ? "#F59E0B" : "#34D399", ch.IsControlled);
    }

    private void RenderProfilesGrid()
    {
        ProfilesGrid.Children.Clear();
        string activeId = _app.Gpu.ActiveProfileId;
        var builtIns = _app.Gpu.GetBuiltInPresets();

        void AddCard(string id, string title, string sub, string accentHex, bool isCustom)
        {
            bool selected = id.Equals(activeId, StringComparison.OrdinalIgnoreCase);
            var sp = new StackPanel { Spacing = 4 };
            var top = new DockPanel();
            if (isCustom)
            {
                var del = new Button
                {
                    Content = "✕",
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    Foreground = BrushHex("#94A3B8"),
                    Padding = new Thickness(4, 0),
                    FontSize = 10,
                    Cursor = new Cursor(StandardCursorType.Hand),
                };
                del.Click += (_, ev) =>
                {
                    ev.Handled = true;
                    DeleteCustomProfile(id);
                };
                DockPanel.SetDock(del, Dock.Right);
                top.Children.Add(del);
            }
            top.Children.Add(new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = BrushHex(accentHex) });
            sp.Children.Add(top);
            sp.Children.Add(new TextBlock { Text = sub, FontSize = 11, Foreground = BrushHex("#94A3B8"), TextTrimming = TextTrimming.CharacterEllipsis });

            var box = new Border
            {
                Width = 205,
                Background = BrushHex(selected ? "#0F2234" : "#0A0F1A"),
                BorderBrush = BrushHex(selected ? accentHex : "#1C2639"),
                BorderThickness = new Thickness(selected ? 1.4 : 1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(12, 10),
                Margin = new Thickness(0, 0, 8, 8),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = sp,
            };
            box.PointerPressed += (_, _) =>
            {
                var res = _app.Gpu.ApplyProfile(id, _app.Store.Settings.CustomProfiles);
                if (res.Ok)
                {
                    _app.Store.Settings.ActiveProfileId = id;
                    _app.Store.Save();
                    _app.ProfileDiff.NotifyProfileSwitched(id);
                    TxtActiveProfileSummary.Text = title;
                    HighlightGpuFanPreset();
                    SyncCustomSlidersToProfile(id);
                    RenderProfilesGrid();
                }
                ShowToast(res.Message, !res.Ok);
            };
            ProfilesGrid.Children.Add(box);
        }

        foreach (var p in builtIns)
            AddCard(p.Id, p.Name, p.Tagline, p.AccentHex, false);

        foreach (var cp in _app.Store.Settings.CustomProfiles)
        {
            bool visibleOnOverview = !cp.IsGameScoped ||
                cp.Id.Equals(_app.Store.Settings.ActiveProfileId, StringComparison.OrdinalIgnoreCase) ||
                (_app.PerGameProfiles.IsSessionActive && cp.MatchesGame(_app.PerGameProfiles.ActiveGameName));
            if (!visibleOnOverview) continue;
            string capStr = cp.MaxClockMhz > 0 ? $"{cp.MaxClockMhz} MHz" : "Uncapped";
            AddCard(cp.Id, cp.Name, $"{cp.CoreVfOffsetMhz:+#;-#;0} • {capStr} • {cp.PowerLimitW}W", "#FBBF24", true);
        }
    }

    // ==================== TUNING & FAN ====================
    private void SelectTuningSubTab(string sub)
    {
        bool fans = sub != "profiles";
        SubTabFans.IsVisible = fans;
        SubTabProfiles.IsVisible = !fans;
        BtnSubFans.BorderBrush = BrushHex(fans ? "#34D399" : "#233047");
        BtnSubFans.Background = BrushHex(fans ? "#0B2622" : "#121A2B");
        BtnSubProfiles.BorderBrush = BrushHex(!fans ? "#22D3EE" : "#233047");
        BtnSubProfiles.Background = BrushHex(!fans ? "#10273A" : "#121A2B");
    }

    private void BtnSubFans_Click(object? s, RoutedEventArgs e) => SelectTuningSubTab("fans");
    private void BtnSubProfiles_Click(object? s, RoutedEventArgs e) => SelectTuningSubTab("profiles");

    private void BtnResetStock_Click(object? s, RoutedEventArgs e)
    {
        var res = _app.Gpu.ResetToStock();
        HighlightGpuFanPreset();
        RenderProfilesGrid();
        ShowToast(res.Message, !res.Ok);
    }

    private void GpuFanSlider_Changed(object? s, RangeBaseValueChangedEventArgs e)
    {
        if (_initializing) return;
        _app.Gpu.FanCurve.FanLowPct = (int)SliderGpuLow.Value;
        _app.Gpu.FanCurve.FanMidPct = (int)SliderGpuMid.Value;
        _app.Gpu.FanCurve.FanHighPct = (int)SliderGpuHigh.Value;
        _app.Store.Settings.GpuFanCurve.FanLowPct = _app.Gpu.FanCurve.FanLowPct;
        _app.Store.Settings.GpuFanCurve.FanMidPct = _app.Gpu.FanCurve.FanMidPct;
        _app.Store.Settings.GpuFanCurve.FanHighPct = _app.Gpu.FanCurve.FanHighPct;

        if (!_app.Gpu.FanCurve.Enabled)
        {
            var en = _app.Gpu.SetFanCurveEnabled(true);
            if (!en.Ok) ShowToast(en.Message, isError: true);
        }
        _app.Store.Save();
        UpdateGpuFanLabels();
        HighlightGpuFanPreset();
        RenderGpuFanCurveGraph(_latest);
    }

    private void BtnGpuFanPreset_Click(object? s, RoutedEventArgs e)
    {
        if (s is not Button b || b.Tag is not string preset) return;
        if (preset == "auto")
        {
            var r = _app.Gpu.SetFanCurveEnabled(false);
            HighlightGpuFanPreset();
            RenderGpuFanCurveGraph(_latest);
            ShowToast(r.Message, !r.Ok);
            return;
        }
        var (lo, mid, hi, label) = preset switch
        {
            "silent" => (30, 50, 75, "Silent"),
            "cool" => (45, 75, 100, "Cool"),
            _ => (35, 60, 85, "Balanced"),
        };
        _initializing = true;
        SliderGpuLow.Value = lo;
        SliderGpuMid.Value = mid;
        SliderGpuHigh.Value = hi;
        _initializing = false;

        _app.Gpu.FanCurve.FanLowPct = lo;
        _app.Gpu.FanCurve.FanMidPct = mid;
        _app.Gpu.FanCurve.FanHighPct = hi;
        _app.Store.Settings.GpuFanCurve.FanLowPct = lo;
        _app.Store.Settings.GpuFanCurve.FanMidPct = mid;
        _app.Store.Settings.GpuFanCurve.FanHighPct = hi;
        var en = _app.Gpu.SetFanCurveEnabled(true);
        _app.Store.Save();
        UpdateGpuFanLabels();
        HighlightGpuFanPreset();
        RenderGpuFanCurveGraph(_latest);
        ShowToast(en.Ok ? $"GPU Fan → {label} ({lo}% / {mid}% / {hi}%)." : en.Message, !en.Ok);
    }

    private void GpuFanSmoothing_Changed(object? s, RangeBaseValueChangedEventArgs e)
    {
        LblGpuHyst.Text = $"Hysteresis: {(int)SliderGpuHyst.Value}°C";
        LblGpuRamp.Text = $"Ramp Delay: {(int)SliderGpuRamp.Value}s";
        if (_initializing) return;
        _app.Gpu.FanCurve.HysteresisC = (int)SliderGpuHyst.Value;
        _app.Gpu.FanCurve.RampDelaySeconds = (int)SliderGpuRamp.Value;
        _app.Store.Settings.GpuFanCurve.HysteresisC = _app.Gpu.FanCurve.HysteresisC;
        _app.Store.Settings.GpuFanCurve.RampDelaySeconds = _app.Gpu.FanCurve.RampDelaySeconds;
        _app.Store.Save();
    }

    private void PcFanSmoothing_Changed(object? s, RangeBaseValueChangedEventArgs e)
    {
        LblPcHyst.Text = $"Hysteresis: {(int)SliderPcHyst.Value}°C";
        LblPcRamp.Text = $"Ramp Delay: {(int)SliderPcRamp.Value}s";
        if (_initializing) return;
        _app.PcFans.Config.HysteresisC = (int)SliderPcHyst.Value;
        _app.PcFans.Config.RampDelaySeconds = (int)SliderPcRamp.Value;
        _app.Store.Settings.PcFans.HysteresisC = _app.PcFans.Config.HysteresisC;
        _app.Store.Settings.PcFans.RampDelaySeconds = _app.PcFans.Config.RampDelaySeconds;
        _app.Store.Save();
    }

    private void UpdateGpuFanLabels()
    {
        var fc = _app.Gpu.FanCurve;
        LblGpuLow.Text = $"Low ({fc.TempLowC}°C → {fc.FanLowPct}%)";
        LblGpuMid.Text = $"Gaming ({fc.TempMidC}°C → {fc.FanMidPct}%)";
        LblGpuHigh.Text = $"Heavy ({fc.TempHighC}°C → {fc.FanHighPct}%)";
        LblGpuHyst.Text = $"Hysteresis: {fc.HysteresisC}°C";
        LblGpuRamp.Text = $"Ramp Delay: {fc.RampDelaySeconds}s";
    }

    private void HighlightGpuFanPreset()
    {
        var fc = _app.Gpu.FanCurve;
        string active = !fc.Enabled ? "auto" : (fc.FanLowPct, fc.FanMidPct, fc.FanHighPct) switch
        {
            (30, 50, 75) => "silent",
            (35, 60, 85) => "balanced",
            (45, 75, 100) => "cool",
            _ => "custom",
        };
        foreach (var b in new[] { BtnGpuPresetAuto, BtnGpuPresetSilent, BtnGpuPresetBalanced, BtnGpuPresetCool })
        {
            bool m = string.Equals(b.Tag as string, active, StringComparison.OrdinalIgnoreCase);
            b.BorderBrush = BrushHex(m ? "#22D3EE" : "#233047");
            b.Background = BrushHex(m ? "#10273A" : "#121A2B");
            b.Foreground = BrushHex(m ? "#F8FAFC" : "#94A3B8");
        }
    }

    private void RenderGpuFanCurveGraph(LinuxTelemetrySnapshot t)
    {
        var fc = _app.Gpu.FanCurve;
        double w = GpuFanCurveCanvas.Bounds.Width > 10 ? GpuFanCurveCanvas.Bounds.Width : 360;
        double h = GpuFanCurveCanvas.Bounds.Height > 10 ? GpuFanCurveCanvas.Bounds.Height : 74;
        double ToX(double tc) => Math.Clamp((tc - 30.0) / 60.0, 0, 1) * w;
        double ToY(double p) => h - (Math.Clamp(p, 0, 100) / 100.0 * (h - 8)) - 4;

        GpuFanCurveLine.Points = new Points
        {
            new(ToX(30), ToY(fc.FanLowPct)),
            new(ToX(fc.TempLowC), ToY(fc.FanLowPct)),
            new(ToX(fc.TempMidC), ToY(fc.FanMidPct)),
            new(ToX(fc.TempHighC), ToY(fc.FanHighPct)),
            new(ToX(90), ToY(fc.FanHighPct)),
        };

        if (t.TempC > 0)
        {
            int pct = fc.Enabled ? _app.Gpu.EvaluateFanCurve(t.TempC) : t.FanPercent;
            GpuFanLiveDot.IsVisible = true;
            Canvas.SetLeft(GpuFanLiveDot, ToX(t.TempC) - 4.5);
            Canvas.SetTop(GpuFanLiveDot, ToY(pct) - 4.5);
        }
        else GpuFanLiveDot.IsVisible = false;
    }

    // ==================== PC / CASE FANS (HWMON) ====================
    private void SelectPcFanTarget(string? id)
    {
        _selectedPcFanId = id;
        var pc = _app.PcFans;
        _initializing = true;
        if (string.IsNullOrEmpty(id))
        {
            PcFanEditHeaderBox.IsVisible = false;
            PcFanFixedPanel.IsVisible = false;
            PcFanCurveSlidersPanel.IsVisible = true;
            SliderPcLow.Value = Math.Clamp(pc.Config.FanLowPct, SliderPcLow.Minimum, SliderPcLow.Maximum);
            SliderPcMid.Value = Math.Clamp(pc.Config.FanMidPct, SliderPcMid.Minimum, SliderPcMid.Maximum);
            SliderPcHigh.Value = Math.Clamp(pc.Config.FanHighPct, SliderPcHigh.Minimum, SliderPcHigh.Maximum);
            HighlightPcFanSourceButton(pc.Config.TempSource);
        }
        else
        {
            var ch = pc.GetChannelsSnapshot().FirstOrDefault(c => c.Id == id);
            var ov = pc.GetOrCreateOverride(id);
            PcFanEditHeaderBox.IsVisible = true;
            TxtPcFanEditTarget.Text = $"Editing: {ch?.Name ?? "PC Fan"}";
            TxtPcFanRename.Text = ov.CustomName ?? ch?.DefaultName ?? "PC Fan";
            HighlightPcFanModeButton(ov.Mode);
            if (ov.Mode == "fixed")
            {
                PcFanFixedPanel.IsVisible = true;
                PcFanCurveSlidersPanel.IsVisible = false;
                SliderPcFanFixed.Value = Math.Clamp(ov.FixedPct, 20, 100);
                LblPcFanFixed.Text = $"{SliderPcFanFixed.Value:F0}%";
            }
            else
            {
                PcFanFixedPanel.IsVisible = false;
                PcFanCurveSlidersPanel.IsVisible = true;
                int lo = ov.Mode == "custom-curve" ? ov.FanLowPct : pc.Config.FanLowPct;
                int md = ov.Mode == "custom-curve" ? ov.FanMidPct : pc.Config.FanMidPct;
                int hi = ov.Mode == "custom-curve" ? ov.FanHighPct : pc.Config.FanHighPct;
                SliderPcLow.Value = Math.Clamp(lo, SliderPcLow.Minimum, SliderPcLow.Maximum);
                SliderPcMid.Value = Math.Clamp(md, SliderPcMid.Minimum, SliderPcMid.Maximum);
                SliderPcHigh.Value = Math.Clamp(hi, SliderPcHigh.Minimum, SliderPcHigh.Maximum);
                HighlightPcFanSourceButton(ov.Mode == "custom-curve" ? ov.TempSource : pc.Config.TempSource);
            }
        }
        _initializing = false;
        UpdatePcFanLabels();
        HighlightPcFanPreset();
        _lastPcFanSig = "";
        RenderPcFanCurveGraph(_latest);
        RefreshPcFansUi();
    }

    private void BtnPcFanBackShared_Click(object? s, RoutedEventArgs e) => SelectPcFanTarget(null);

    private void BtnPcFanSaveName_Click(object? s, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_selectedPcFanId)) return;
        _app.PcFans.SetChannelCustomName(_selectedPcFanId, TxtPcFanRename.Text);
        SyncPcFansToStore();
        SelectPcFanTarget(_selectedPcFanId);
        ShowToast("Saved custom fan name.");
    }

    private void BtnPcFanMode_Click(object? s, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_selectedPcFanId) || s is not Button b || b.Tag is not string mode) return;
        var ov = _app.PcFans.GetOrCreateOverride(_selectedPcFanId);
        ov.Mode = mode;
        _app.PcFans.ToggleChannel(_selectedPcFanId, true);
        if (!_app.PcFans.Config.Enabled)
        {
            var en = _app.PcFans.SetEnabled(true);
            if (!en.Ok) ShowToast(en.Message, isError: true);
        }
        _app.PcFans.InvalidateWriteCache(_selectedPcFanId);
        SyncPcFansToStore();
        SelectPcFanTarget(_selectedPcFanId);
        _app.PcFans.Tick(_latest.TempC, _latest.CpuTempC, _latest.CpuTempAvailable, forceApply: true);
    }

    private void HighlightPcFanModeButton(string mode)
    {
        foreach (var b in new[] { BtnPcModeShared, BtnPcModeCurve, BtnPcModeFixed })
        {
            bool m = string.Equals(b.Tag as string, mode, StringComparison.OrdinalIgnoreCase);
            b.BorderBrush = BrushHex(m ? "#22D3EE" : "#233047");
            b.Background = BrushHex(m ? "#10273A" : "#121A2B");
        }
    }

    private void PcFanFixedSlider_Changed(object? s, RangeBaseValueChangedEventArgs e)
    {
        LblPcFanFixed.Text = $"{e.NewValue:F0}%";
        if (_initializing || string.IsNullOrEmpty(_selectedPcFanId)) return;
        var ov = _app.PcFans.GetOrCreateOverride(_selectedPcFanId);
        ov.Mode = "fixed";
        ov.FixedPct = (int)e.NewValue;
        _app.PcFans.ToggleChannel(_selectedPcFanId, true);
        if (!_app.PcFans.Config.Enabled)
        {
            var en = _app.PcFans.SetEnabled(true);
            if (!en.Ok) ShowToast(en.Message, isError: true);
        }
        _app.PcFans.InvalidateWriteCache(_selectedPcFanId);
        SyncPcFansToStore();
        _app.PcFans.Tick(_latest.TempC, _latest.CpuTempC, _latest.CpuTempAvailable, forceApply: true);
        RenderPcFanCurveGraph(_latest);
    }

    private void BtnPcFanSource_Click(object? s, RoutedEventArgs e)
    {
        if (s is not Button b || b.Tag is not string src) return;
        if (!string.IsNullOrEmpty(_selectedPcFanId))
        {
            var ov = _app.PcFans.GetOrCreateOverride(_selectedPcFanId);
            ov.Mode = "custom-curve";
            ov.TempSource = src;
            HighlightPcFanModeButton("custom-curve");
            _app.PcFans.InvalidateWriteCache(_selectedPcFanId);
        }
        else
        {
            _app.PcFans.Config.TempSource = src;
            _app.PcFans.InvalidateWriteCache();
        }
        SyncPcFansToStore();
        HighlightPcFanSourceButton(src);
        _app.PcFans.Tick(_latest.TempC, _latest.CpuTempC, _latest.CpuTempAvailable, forceApply: true);
    }

    private void HighlightPcFanSourceButton(string src)
    {
        foreach (var b in new[] { BtnPcSrcMax, BtnPcSrcGpu, BtnPcSrcCpu })
        {
            bool m = string.Equals(b.Tag as string, src, StringComparison.OrdinalIgnoreCase);
            b.BorderBrush = BrushHex(m ? "#34D399" : "#233047");
            b.Background = BrushHex(m ? "#0B2622" : "#121A2B");
        }
    }

    private void PcFanSlider_Changed(object? s, RangeBaseValueChangedEventArgs e)
    {
        if (_initializing) return;
        var pc = _app.PcFans.Config;
        if (!string.IsNullOrEmpty(_selectedPcFanId))
        {
            var ov = _app.PcFans.GetOrCreateOverride(_selectedPcFanId);
            ov.Mode = "custom-curve";
            ov.FanLowPct = (int)SliderPcLow.Value;
            ov.FanMidPct = (int)SliderPcMid.Value;
            ov.FanHighPct = (int)SliderPcHigh.Value;
            HighlightPcFanModeButton("custom-curve");
            _app.PcFans.InvalidateWriteCache(_selectedPcFanId);
        }
        else
        {
            pc.FanLowPct = (int)SliderPcLow.Value;
            pc.FanMidPct = (int)SliderPcMid.Value;
            pc.FanHighPct = (int)SliderPcHigh.Value;
            _app.PcFans.InvalidateWriteCache();
        }
        if (!pc.Enabled)
        {
            var en = _app.PcFans.SetEnabled(true);
            if (!en.Ok) ShowToast(en.Message, isError: true);
        }
        SyncPcFansToStore();
        UpdatePcFanLabels();
        HighlightPcFanPreset();
        RenderPcFanCurveGraph(_latest);
        _app.PcFans.Tick(_latest.TempC, _latest.CpuTempC, _latest.CpuTempAvailable, forceApply: true);
    }

    private void BtnPcFanPreset_Click(object? s, RoutedEventArgs e)
    {
        if (s is not Button b || b.Tag is not string preset) return;
        if (preset == "auto")
        {
            var r = _app.PcFans.SetEnabled(false);
            SyncPcFansToStore();
            HighlightPcFanPreset();
            _lastPcFanSig = "";
            RefreshPcFansUi();
            ShowToast(r.Message, !r.Ok);
            return;
        }
        var (lo, mid, hi, label) = preset switch
        {
            "silent" => (25, 45, 75, "Silent"),
            "cool" => (45, 75, 100, "Cool"),
            _ => (35, 60, 90, "Balanced"),
        };
        _initializing = true;
        SliderPcLow.Value = lo;
        SliderPcMid.Value = mid;
        SliderPcHigh.Value = hi;
        _initializing = false;

        var pc = _app.PcFans.Config;
        if (!string.IsNullOrEmpty(_selectedPcFanId))
        {
            var ov = _app.PcFans.GetOrCreateOverride(_selectedPcFanId);
            ov.Mode = "custom-curve";
            ov.FanLowPct = lo; ov.FanMidPct = mid; ov.FanHighPct = hi;
            _app.PcFans.ToggleChannel(_selectedPcFanId, true);
            _app.PcFans.InvalidateWriteCache(_selectedPcFanId);
        }
        else
        {
            pc.FanLowPct = lo; pc.FanMidPct = mid; pc.FanHighPct = hi;
            _app.PcFans.InvalidateWriteCache();
        }
        var en = pc.Enabled ? (Ok: true, Message: "") : _app.PcFans.SetEnabled(true);
        SyncPcFansToStore();
        UpdatePcFanLabels();
        HighlightPcFanPreset();
        if (en.Ok) _app.PcFans.Tick(_latest.TempC, _latest.CpuTempC, _latest.CpuTempAvailable, forceApply: true);
        _lastPcFanSig = "";
        RenderPcFanCurveGraph(_latest);
        RefreshPcFansUi();
        ShowToast(en.Ok ? $"PC Fans → {label} ({lo}% / {mid}% / {hi}%)." : en.Message, !en.Ok);
    }

    private void UpdatePcFanLabels()
    {
        var pc = _app.PcFans.Config;
        LblPcLow.Text = $"Low ({pc.TempLowC}°C → {(int)SliderPcLow.Value}%)";
        LblPcMid.Text = $"Gaming ({pc.TempMidC}°C → {(int)SliderPcMid.Value}%)";
        LblPcHigh.Text = $"Heavy ({pc.TempHighC}°C → {(int)SliderPcHigh.Value}%)";
        LblPcHyst.Text = $"Hysteresis: {pc.HysteresisC}°C";
        LblPcRamp.Text = $"Ramp Delay: {pc.RampDelaySeconds}s";
    }

    private void HighlightPcFanPreset()
    {
        var pc = _app.PcFans.Config;
        int lo = pc.FanLowPct, md = pc.FanMidPct, hi = pc.FanHighPct;
        if (!string.IsNullOrEmpty(_selectedPcFanId) && pc.ChannelOverrides.TryGetValue(_selectedPcFanId, out var ov) && ov.Mode == "custom-curve")
        {
            lo = ov.FanLowPct; md = ov.FanMidPct; hi = ov.FanHighPct;
        }
        string active = !pc.Enabled ? "auto" : (lo, md, hi) switch
        {
            (25, 45, 75) => "silent",
            (35, 60, 90) => "balanced",
            (45, 75, 100) => "cool",
            _ => "custom",
        };
        foreach (var b in new[] { BtnPcPresetAuto, BtnPcPresetSilent, BtnPcPresetBalanced, BtnPcPresetCool })
        {
            bool m = string.Equals(b.Tag as string, active, StringComparison.OrdinalIgnoreCase);
            b.BorderBrush = BrushHex(m ? "#34D399" : "#233047");
            b.Background = BrushHex(m ? "#0B2622" : "#121A2B");
            b.Foreground = BrushHex(m ? "#F8FAFC" : "#94A3B8");
        }
    }

    private void RenderPcFanCurveGraph(LinuxTelemetrySnapshot t)
    {
        var pc = _app.PcFans.Config;
        double w = PcFanCurveCanvas.Bounds.Width > 10 ? PcFanCurveCanvas.Bounds.Width : 360;
        double h = PcFanCurveCanvas.Bounds.Height > 10 ? PcFanCurveCanvas.Bounds.Height : 74;
        double ToX(double tc) => Math.Clamp((tc - 30.0) / 60.0, 0, 1) * w;
        double ToY(double p) => h - (Math.Clamp(p, 0, 100) / 100.0 * (h - 8)) - 4;

        bool isFixed = false;
        int fixedPct = 75, lo = pc.FanLowPct, md = pc.FanMidPct, hi = pc.FanHighPct;
        if (!string.IsNullOrEmpty(_selectedPcFanId) && pc.ChannelOverrides.TryGetValue(_selectedPcFanId, out var ov))
        {
            if (ov.Mode == "fixed") { isFixed = true; fixedPct = ov.FixedPct; }
            else if (ov.Mode == "custom-curve") { lo = ov.FanLowPct; md = ov.FanMidPct; hi = ov.FanHighPct; }
        }

        PcFanCurveLine.Points = isFixed
            ? new Points { new(0, ToY(fixedPct)), new(w, ToY(fixedPct)) }
            : new Points
            {
                new(ToX(30), ToY(lo)),
                new(ToX(pc.TempLowC), ToY(lo)),
                new(ToX(pc.TempMidC), ToY(md)),
                new(ToX(pc.TempHighC), ToY(hi)),
                new(ToX(90), ToY(hi)),
            };

        int effTemp = Math.Max(t.TempC, t.CpuTempAvailable ? (int)Math.Round(t.CpuTempC) : t.TempC);
        if (effTemp > 0)
        {
            double dotPct = isFixed
                ? fixedPct
                : (effTemp <= pc.TempLowC ? lo
                    : effTemp >= pc.TempHighC ? hi
                    : effTemp <= pc.TempMidC
                        ? lo + (effTemp - pc.TempLowC) / (double)Math.Max(1, pc.TempMidC - pc.TempLowC) * (md - lo)
                        : md + (effTemp - pc.TempMidC) / (double)Math.Max(1, pc.TempHighC - pc.TempMidC) * (hi - md));
            PcFanLiveDot.IsVisible = true;
            Canvas.SetLeft(PcFanLiveDot, ToX(effTemp) - 4.5);
            Canvas.SetTop(PcFanLiveDot, ToY(dotPct) - 4.5);
        }
        else PcFanLiveDot.IsVisible = false;
    }

    private void SyncPcFansToStore()
    {
        var s = _app.PcFans.Config;
        var d = _app.Store.Settings.PcFans;
        d.Enabled = s.Enabled;
        d.TempSource = s.TempSource;
        d.FanLowPct = s.FanLowPct;
        d.FanMidPct = s.FanMidPct;
        d.FanHighPct = s.FanHighPct;
        d.EnabledChannels = new List<string>(s.EnabledChannels);
        d.ChannelOverrides = new Dictionary<string, PcFanChannelOverride>(s.ChannelOverrides, StringComparer.OrdinalIgnoreCase);
        _app.Store.Save();
    }

    private void RefreshPcFansUi()
    {
        var pc = _app.PcFans;
        TxtPcFanLive.Text = pc.IsSupported
            ? (pc.Config.Enabled ? $"{pc.ControllerLabel} • Active (Shared → {pc.LastTargetPct}%)" : $"{pc.ControllerLabel} • Auto BIOS")
            : pc.ControllerLabel;

        var channels = pc.GetChannelsSnapshot();
        string sig = $"{pc.Config.Enabled}|{_selectedPcFanId}|{string.Join(";", channels.Select(c => $"{c.Id}:{c.Name}:{c.Mode}:{c.Rpm}:{c.ControlPercent}:{c.IsControlled}"))}";
        if (sig == _lastPcFanSig) return;
        _lastPcFanSig = sig;

        PcFanChannelsPanel.Children.Clear();
        if (channels.Count == 0)
        {
            PcFanChannelsPanel.Children.Add(new TextBlock
            {
                Text = "No controllable motherboard PWM fans found in /sys/class/hwmon. Tip: run 'sudo sensors-detect' or load nct6775/it87.",
                FontSize = 11.5,
                Foreground = BrushHex("#64748B"),
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        for (int i = 0; i < channels.Count; i++)
        {
            var ch = channels[i];
            bool enabledHeader = pc.Config.EnabledChannels.Contains(ch.Id);
            bool active = pc.Config.Enabled && enabledHeader;
            bool selected = string.Equals(_selectedPcFanId, ch.Id, StringComparison.OrdinalIgnoreCase);

            var dp = new DockPanel();
            var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };

            var idBtn = new Button { Content = "Identify", Padding = new Thickness(8, 3), FontSize = 10 };
            idBtn.Classes.Add("ghost");
            string cid = ch.Id, cname = ch.Name;
            idBtn.Click += async (_, ev) =>
            {
                ev.Handled = true;
                idBtn.IsEnabled = false;
                idBtn.Content = "100%...";
                ShowToast($"Spinning '{cname}' to 100% for 4s...");
                var r = await _app.PcFans.IdentifyChannelAsync(cid, 4000);
                idBtn.Content = "Identify";
                idBtn.IsEnabled = true;
                ShowToast(r.Message, !r.Ok);
            };
            rightBtns.Children.Add(idBtn);

            string mLabel = !enabledHeader ? "BIOS Auto" : ch.Mode switch
            {
                "fixed" => $"Fixed {ch.FixedPct}%",
                "custom-curve" => "Own Curve",
                _ => active ? "Shared ON" : "Shared",
            };
            var modeBtn = new Button
            {
                Content = mLabel,
                Padding = new Thickness(8, 3),
                FontSize = 10,
                BorderBrush = BrushHex(enabledHeader ? "#34D399" : "#233047"),
                Foreground = BrushHex(enabledHeader ? "#6EE7B7" : "#94A3B8"),
            };
            modeBtn.Classes.Add("ghost");
            modeBtn.Click += (_, ev) =>
            {
                ev.Handled = true;
                bool next = !pc.Config.EnabledChannels.Contains(cid);
                pc.ToggleChannel(cid, next);
                if (next && !pc.Config.Enabled) pc.SetEnabled(true);
                SyncPcFansToStore();
                HighlightPcFanPreset();
                pc.Tick(_latest.TempC, _latest.CpuTempC, _latest.CpuTempAvailable, forceApply: true);
                _lastPcFanSig = "";
                RefreshPcFansUi();
            };
            rightBtns.Children.Add(modeBtn);
            DockPanel.SetDock(rightBtns, Dock.Right);
            dp.Children.Add(rightBtns);

            var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(new TextBlock
            {
                Text = ch.PossiblePump ? $"{ch.Name} [PUMP?]" : ch.Name,
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                Foreground = BrushHex(selected ? "#22D3EE" : "#F1F5F9"),
            });
            left.Children.Add(new TextBlock
            {
                Text = ch.Rpm > 0 ? $"{ch.Rpm:N0} RPM  •  {ch.ControlPercent}%" : $"{ch.ControlPercent}%",
                FontSize = 11,
                Foreground = BrushHex("#94A3B8"),
            });
            dp.Children.Add(left);

            var row = new Border
            {
                Background = BrushHex(selected ? "#0F1F31" : active ? "#0B221D" : "#0A0F1A"),
                BorderBrush = BrushHex(selected ? "#22D3EE" : active ? "#155E4B" : "#1C2639"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 8),
                Margin = new Thickness(i % 2 == 0 ? 0 : 4, 0, i % 2 == 0 ? 4 : 0, 8),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = dp,
            };
            row.PointerPressed += (_, _) => SelectPcFanTarget(selected ? null : cid);
            PcFanChannelsPanel.Children.Add(row);
        }
    }

    // ==================== CUSTOM PROFILES ====================
    private string ResolveLinuxProfileLabel(string profileId)
    {
        var cp = _app.Store.Settings.CustomProfiles.FirstOrDefault(c => c.Id.Equals(profileId, StringComparison.OrdinalIgnoreCase));
        if (cp != null) return cp.Name;
        return profileId.ToLowerInvariant() switch
        {
            "quiet-uv" => "Quiet",
            "balanced-uv" => "Balanced",
            "max-power" => "Max Power",
            _ => "Stock",
        };
    }

    private void SyncCustomSlidersToProfile(string profileId)
    {
        if (SliderVfOffset == null || SliderClockCap == null || SliderPowerLimit == null) return;
        _syncingCustomInputs = true;
        try
        {
            var cp = _app.Store.Settings.CustomProfiles.FirstOrDefault(c => c.Id.Equals(profileId, StringComparison.OrdinalIgnoreCase));
            if (cp != null)
            {
                SliderVfOffset.Value = Math.Clamp(cp.CoreVfOffsetMhz, SliderVfOffset.Minimum, SliderVfOffset.Maximum);
                SliderClockCap.Value = Math.Clamp(cp.MaxClockMhz, SliderClockCap.Minimum, SliderClockCap.Maximum);
                int w = cp.PowerLimitW > 0 ? cp.PowerLimitW : _app.Gpu.PowerDefaultW;
                SliderPowerLimit.Value = Math.Clamp(w, SliderPowerLimit.Minimum, SliderPowerLimit.Maximum);
            }
            else
            {
                var preset = _app.Gpu.GetBuiltInPresets().FirstOrDefault(p => p.Id.Equals(profileId, StringComparison.OrdinalIgnoreCase));
                if (preset != null)
                {
                    int w = preset.PowerLimitPct > 100
                        ? _app.Gpu.PowerMaxW
                        : (int)Math.Round(_app.Gpu.PowerDefaultW * (preset.PowerLimitPct / 100.0));
                    SliderVfOffset.Value = Math.Clamp(preset.CoreVfOffsetMhz, SliderVfOffset.Minimum, SliderVfOffset.Maximum);
                    SliderClockCap.Value = Math.Clamp(preset.MaxClockMhz, SliderClockCap.Minimum, SliderClockCap.Maximum);
                    SliderPowerLimit.Value = Math.Clamp(w, SliderPowerLimit.Minimum, SliderPowerLimit.Maximum);
                }
            }
            UpdateAllCustomTuningBoxes();
        }
        finally
        {
            _syncingCustomInputs = false;
        }
    }

    private void UpdateAllCustomTuningBoxes()
    {
        if (TxtVfOffsetValue != null)
        {
            int vf = (int)Math.Round(SliderVfOffset.Value);
            TxtVfOffsetValue.Text = $"{(vf >= 0 ? "+" : "")}{vf}";
        }
        if (LblVfUnit != null)
            LblVfUnit.Text = _app.Gpu.Vendor == "AMD" ? "mV" : "MHz";

        if (TxtClockValue != null)
        {
            int clk = (int)Math.Round(SliderClockCap.Value);
            TxtClockValue.Text = clk <= 0 ? "Uncapped" : $"{clk}";
            if (LblClockUnit != null) LblClockUnit.Text = clk <= 0 ? "" : "MHz";
        }
        if (TxtPowerValue != null)
        {
            int pow = (int)Math.Round(SliderPowerLimit.Value);
            TxtPowerValue.Text = $"{pow}";
        }
    }

    private void CustomSlider_Changed(object? s, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingCustomInputs) return;
        UpdateAllCustomTuningBoxes();
    }

    private Slider? GetSliderForLinuxTuningBox(TextBox box)
    {
        if (box == TxtVfOffsetValue) return SliderVfOffset;
        if (box == TxtClockValue) return SliderClockCap;
        if (box == TxtPowerValue) return SliderPowerLimit;
        return null;
    }

    private void CommitLinuxTuningBox(TextBox? box)
    {
        if (box == null) return;
        var slider = GetSliderForLinuxTuningBox(box);
        if (slider == null) return;

        string raw = (box.Text ?? "").Trim()
            .Replace("MHz", "", StringComparison.OrdinalIgnoreCase)
            .Replace("mV", "", StringComparison.OrdinalIgnoreCase)
            .Replace("W", "", StringComparison.OrdinalIgnoreCase)
            .Trim();

        int target;
        if (box == TxtClockValue &&
            (string.IsNullOrEmpty(raw) ||
             raw.Equals("uncapped", StringComparison.OrdinalIgnoreCase) ||
             raw.Equals("stock", StringComparison.OrdinalIgnoreCase)))
        {
            target = 0;
        }
        else if (int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int parsed))
        {
            target = (int)Math.Clamp(parsed, Math.Round(slider.Minimum), Math.Round(slider.Maximum));
        }
        else
        {
            UpdateAllCustomTuningBoxes();
            return;
        }

        _syncingCustomInputs = true;
        try
        {
            slider.Value = target;
            UpdateAllCustomTuningBoxes();
        }
        finally
        {
            _syncingCustomInputs = false;
        }
    }

    private void CommitAllCustomTuningBoxes()
    {
        CommitLinuxTuningBox(TxtVfOffsetValue);
        CommitLinuxTuningBox(TxtClockValue);
        CommitLinuxTuningBox(TxtPowerValue);
    }

    private void CustomTuningBox_GotFocus(object? sender, GotFocusEventArgs e)
    {
        if (sender is TextBox box) box.SelectAll();
    }

    private void CustomTuningBox_LostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox box) CommitLinuxTuningBox(box);
    }

    private void CustomTuningBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not TextBox box) return;
        var slider = GetSliderForLinuxTuningBox(box);
        if (slider == null) return;

        if (e.Key == Key.Enter)
        {
            CommitLinuxTuningBox(box);
            box.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            UpdateAllCustomTuningBoxes();
            box.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Up || e.Key == Key.Down)
        {
            CommitLinuxTuningBox(box);
            int step = e.KeyModifiers.HasFlag(KeyModifiers.Shift)
                ? Math.Max(1, (int)Math.Round(slider.LargeChange))
                : 1;
            int delta = e.Key == Key.Up ? step : -step;
            int next = (int)Math.Clamp(Math.Round(slider.Value) + delta, Math.Round(slider.Minimum), Math.Round(slider.Maximum));
            _syncingCustomInputs = true;
            try
            {
                slider.Value = next;
                UpdateAllCustomTuningBoxes();
                box.SelectAll();
            }
            finally
            {
                _syncingCustomInputs = false;
            }
            e.Handled = true;
        }
    }

    private void SetLinuxCustomProfileScope(string? scopeGame)
    {
        _selectedCustomProfileScope = string.IsNullOrWhiteSpace(scopeGame) ? null : scopeGame.Trim();
        if (BtnCustomProfileScope != null)
        {
            BtnCustomProfileScope.Content = _selectedCustomProfileScope == null
                ? "All Games ▾"
                : $"Only: {_selectedCustomProfileScope} ▾";
            BtnCustomProfileScope.BorderBrush = BrushHex(_selectedCustomProfileScope == null ? "#233047" : "#F59E0B");
        }
    }

    private void BtnCustomProfileScope_Click(object? s, RoutedEventArgs e)
    {
        if (BtnCustomProfileScope == null) return;
        var flyout = new MenuFlyout();
        void AddOpt(string label, string? val)
        {
            var mi = new MenuItem { Header = label };
            mi.Click += (_, _) => SetLinuxCustomProfileScope(val);
            flyout.Items.Add(mi);
        }
        AddOpt("All Games (Global)", null);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_app.PerGameProfiles.IsSessionActive && !string.IsNullOrWhiteSpace(_app.PerGameProfiles.ActiveGameName) &&
            seen.Add(CustomGpuProfile.NormalizeGameToken(_app.PerGameProfiles.ActiveGameName)))
            AddOpt($"Only: {_app.PerGameProfiles.ActiveGameName} (Active)", _app.PerGameProfiles.ActiveGameName);
        foreach (var g in _games.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (seen.Add(CustomGpuProfile.NormalizeGameToken(g.Name)))
                AddOpt($"Only: {g.Name}", g.Name);
        }
        flyout.ShowAt(BtnCustomProfileScope);
    }

    private void BtnSaveCustomProfile_Click(object? s, RoutedEventArgs e)
    {
        CommitAllCustomTuningBoxes();
        string name = (TxtCustomProfileName.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            ShowToast("Enter a name for your custom profile first.", isError: true);
            return;
        }
        var list = _app.Store.Settings.CustomProfiles;
        var ex = list.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (ex != null)
        {
            ex.CoreVfOffsetMhz = (int)Math.Round(SliderVfOffset.Value);
            ex.MaxClockMhz = (int)Math.Round(SliderClockCap.Value);
            ex.PowerLimitW = (int)Math.Round(SliderPowerLimit.Value);
            ex.ScopedGame = _selectedCustomProfileScope;
        }
        else
        {
            ex = new CustomGpuProfile
            {
                Id = "custom-" + Guid.NewGuid().ToString("N")[..8],
                Name = name,
                CoreVfOffsetMhz = (int)Math.Round(SliderVfOffset.Value),
                MaxClockMhz = (int)Math.Round(SliderClockCap.Value),
                PowerLimitW = (int)Math.Round(SliderPowerLimit.Value),
                ScopedGame = _selectedCustomProfileScope,
            };
            list.Add(ex);
        }
        _app.Store.Save();
        TxtCustomProfileName.Text = "";
        string? savedScope = ex.ScopedGame;
        SetLinuxCustomProfileScope(null);
        RenderSavedCustomProfiles();

        if (!string.IsNullOrWhiteSpace(savedScope))
        {
            var matched = _games.FirstOrDefault(g => ex.MatchesGame(g.Name));
            if (matched != null)
                _app.PerGameProfiles.SetAssignedProfileId(matched, ex.Id);

            bool activeMatch = _app.PerGameProfiles.IsSessionActive && ex.MatchesGame(_app.PerGameProfiles.ActiveGameName);
            if (activeMatch)
            {
                var res = _app.Gpu.ApplyProfile(ex.Id, list);
                if (res.Ok)
                {
                    _app.Store.Settings.ActiveProfileId = ex.Id;
                    _app.Store.Save();
                    _app.ProfileDiff.NotifyProfileSwitched(ex.Id);
                }
            }
            RenderProfilesGrid();
            RenderGamesList();
            ShowToast($"Saved '{ex.Name}' for {savedScope} only — auto-applies on launch!");
        }
        else
        {
            var res = _app.Gpu.ApplyProfile(ex.Id, list);
            if (res.Ok)
            {
                _app.Store.Settings.ActiveProfileId = ex.Id;
                _app.Store.Save();
                _app.ProfileDiff.NotifyProfileSwitched(ex.Id);
            }
            RenderProfilesGrid();
            RenderGamesList();
            ShowToast(res.Ok ? $"Saved & applied '{ex.Name}'!" : $"Saved '{ex.Name}' ({res.Message})", !res.Ok);
        }
    }

    private void BtnApplyCustomProfile_Click(object? s, RoutedEventArgs e)
    {
        CommitAllCustomTuningBoxes();
        var res = _app.Gpu.ApplyCustomTuning((int)Math.Round(SliderVfOffset.Value), (int)Math.Round(SliderClockCap.Value), (int)Math.Round(SliderPowerLimit.Value), 0);
        ShowToast(res.Message, !res.Ok);
    }

    private void DeleteCustomProfile(string id)
    {
        _app.Store.Settings.CustomProfiles.RemoveAll(c => c.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        _app.Store.Save();
        RenderSavedCustomProfiles();
        RenderProfilesGrid();
        RenderGamesList();
        ShowToast("Removed custom profile.");
    }

    private void RenderSavedCustomProfiles()
    {
        SavedCustomProfilesPanel.Children.Clear();
        foreach (var cp in _app.Store.Settings.CustomProfiles.ToList())
        {
            string scopeTag = cp.IsGameScoped ? $" · {cp.ScopedGame} only" : "";
            var pill = new Button
            {
                Content = $"{cp.Name} ({cp.CoreVfOffsetMhz:+#;-#;0} / {cp.PowerLimitW}W{scopeTag})",
                Margin = new Thickness(0, 0, 6, 6),
                BorderBrush = BrushHex("#78440F"),
                Foreground = BrushHex("#FBBF24"),
            };
            pill.Classes.Add("ghost");
            pill.Click += (_, _) =>
            {
                TxtCustomProfileName.Text = cp.Name;
                SetLinuxCustomProfileScope(cp.ScopedGame);
                SliderVfOffset.Value = Math.Clamp(cp.CoreVfOffsetMhz, SliderVfOffset.Minimum, SliderVfOffset.Maximum);
                SliderClockCap.Value = Math.Clamp(cp.MaxClockMhz, SliderClockCap.Minimum, SliderClockCap.Maximum);
                SliderPowerLimit.Value = Math.Clamp(cp.PowerLimitW, SliderPowerLimit.Minimum, SliderPowerLimit.Maximum);
                UpdateAllCustomTuningBoxes();
            };
            SavedCustomProfilesPanel.Children.Add(pill);
        }
    }

    // ==================== MANGOHUD ====================
    private void RefreshMangoHudUi()
    {
        _app.MangoHud.RefreshStatus();
        TxtMangoStatus.Text = _app.MangoHud.StatusSummary;
        TxtMangoStatus.Foreground = BrushHex(_app.MangoHud.IsInstalled ? "#34D399" : "#F59E0B");
        TxtSteamLaunchOpt.Text = $"Steam Launch Option: {_app.MangoHud.GetRecommendedLaunchOption()}";
        BtnRestoreMangoHud.IsVisible = _app.MangoHud.HasBackup;
    }

    private void BtnMangoPos_Click(object? s, RoutedEventArgs e)
    {
        if (s is not Button b || b.Tag is not string pos) return;
        _app.Store.Settings.MangoHud.Position = pos;
        _app.Store.Save();
        HighlightMangoPos(pos);
        SyncMiniHudStyle();
    }

    private void HighlightMangoPos(string pos)
    {
        foreach (var b in new[] { BtnPosTL, BtnPosTR, BtnPosBL, BtnPosBR })
        {
            bool m = string.Equals(b.Tag as string, pos, StringComparison.OrdinalIgnoreCase);
            b.BorderBrush = BrushHex(m ? "#22D3EE" : "#233047");
            b.Background = BrushHex(m ? "#10273A" : "#121A2B");
        }
    }

    private void BtnMangoKey_Click(object? s, RoutedEventArgs e)
    {
        if (s is not Button b || b.Tag is not string key) return;
        _app.Store.Settings.MangoHud.ToggleKey = key;
        _app.Store.Save();
        HighlightMangoKey(key);
    }

    private void HighlightMangoKey(string key)
    {
        foreach (var b in new[] { BtnMangoKeyF9, BtnMangoKeyF12 })
        {
            bool m = string.Equals(b.Tag as string, key, StringComparison.OrdinalIgnoreCase);
            b.BorderBrush = BrushHex(m ? "#22D3EE" : "#233047");
            b.Background = BrushHex(m ? "#10273A" : "#121A2B");
        }
    }

    private void BtnToggleMiniHud_Click(object? s, RoutedEventArgs e)
    {
        if (_miniHud != null)
        {
            try { _miniHud.Close(); } catch { }
            _miniHud = null;
            BtnToggleMiniHud.Content = "Show Mini-HUD";
            HighlightButtonPill(BtnToggleMiniHud, false, "#22D3EE");
            ShowToast("Floating Mini-HUD hidden.");
            return;
        }

        _miniHud = new LinuxMiniHudWindow();
        _miniHud.Closed += (_, _) =>
        {
            _miniHud = null;
            BtnToggleMiniHud.Content = "Show Mini-HUD";
            HighlightButtonPill(BtnToggleMiniHud, false, "#22D3EE");
        };
        _miniHud.ApplyStyle(_app.Store.Settings.MangoHud);
        _miniHud.UpdateTelemetry(_latest, _latestHh);
        _miniHud.Show();
        BtnToggleMiniHud.Content = "Hide Mini-HUD";
        HighlightButtonPill(BtnToggleMiniHud, true, "#22D3EE");
        ShowToast("Electron Floating Mini-HUD active — drag anywhere or snap via Corner Position.");
    }

    private void SyncMiniHudStyle()
    {
        if (_miniHud == null) return;
        _miniHud.SetActiveProfileLabel(ResolveLinuxProfileLabel(_app.Store.Settings.ActiveProfileId));
        _miniHud.ApplyStyle(_app.Store.Settings.MangoHud);
        _miniHud.UpdateTelemetry(_latest, _latestHh);
    }

    private void BtnMangoStyle_Click(object? s, RoutedEventArgs e)
    {
        if (s is not Button b || b.Tag is not string mode) return;
        var mh = _app.Store.Settings.MangoHud;
        mh.HudLayout = mode;
        mh.ExpandedCard = mode.Equals("card", StringComparison.OrdinalIgnoreCase);
        RefreshModularLinuxHudPills();
        _app.Store.Save();
        SyncMiniHudStyle();
    }

    private void BtnHudScale_Click(object? s, RoutedEventArgs e)
    {
        if (s is not Button b || b.Tag is not string sc) return;
        _app.Store.Settings.MangoHud.HudFontScale = sc;
        RefreshModularLinuxHudPills();
        _app.Store.Save();
        SyncMiniHudStyle();
    }

    private void BtnHudMetric_Click(object? s, RoutedEventArgs e)
    {
        if (s is not Button b || b.Tag is not string m) return;
        var mh = _app.Store.Settings.MangoHud;
        switch (m)
        {
            case "gpu": mh.ShowGpu = !mh.ShowGpu; break;
            case "power": mh.ShowPower = !mh.ShowPower; break;
            case "cpu": mh.ShowCpu = !mh.ShowCpu; break;
            case "vram": mh.ShowVram = !mh.ShowVram; break;
            case "profile": mh.ShowProfile = !mh.ShowProfile; break;
            case "graph": mh.ShowFrameGraph = !mh.ShowFrameGraph; break;
            case "bat": mh.ShowBattery = !mh.ShowBattery; break;
            case "fans": mh.ShowFans = !mh.ShowFans; break;
        }
        RefreshModularLinuxHudPills();
        _app.Store.Save();
        SyncMiniHudStyle();
    }

    private void RefreshModularLinuxHudPills()
    {
        var mh = _app.Store.Settings.MangoHud;
        string lay = mh.ResolvedLayout;
        string sc = (mh.HudFontScale ?? "md").Trim().ToLowerInvariant();
        HighlightButtonPill(BtnStyleBar, lay == "bar", "#22D3EE");
        HighlightButtonPill(BtnStyleStack, lay == "stack", "#22D3EE");
        HighlightButtonPill(BtnStyleCard, lay == "card", "#22D3EE");
        HighlightButtonPill(BtnHudSizeSm, sc == "sm", "#22D3EE");
        HighlightButtonPill(BtnHudSizeMd, sc == "md", "#22D3EE");
        HighlightButtonPill(BtnHudSizeLg, sc == "lg", "#22D3EE");
        HighlightButtonPill(BtnLMetricGpu, mh.ShowGpu, "#34D399");
        HighlightButtonPill(BtnLMetricPower, mh.ShowPower, "#34D399");
        HighlightButtonPill(BtnLMetricCpu, mh.ShowCpu, "#34D399");
        HighlightButtonPill(BtnLMetricVram, mh.ShowVram, "#34D399");
        HighlightButtonPill(BtnLMetricProfile, mh.ShowProfile, "#34D399");
        HighlightButtonPill(BtnLMetricGraph, mh.ShowFrameGraph, "#34D399");
        HighlightButtonPill(BtnLMetricBat, mh.ShowBattery, "#34D399");
        HighlightButtonPill(BtnLMetricFans, mh.ShowFans, "#34D399");
    }

    private void SliderMangoOpacity_Changed(object? s, RangeBaseValueChangedEventArgs e)
    {
        LblMangoOpacity.Text = $"{e.NewValue:F0}%";
        if (_initializing) return;
        _app.Store.Settings.MangoHud.OpacityPct = (int)e.NewValue;
        _app.Store.Save();
        SyncMiniHudStyle();
    }

    private void BtnApplyMangoHud_Click(object? s, RoutedEventArgs e)
    {
        _app.Store.Save();
        SyncMiniHudStyle();
        var res = _app.MangoHud.ApplyConfig(_app.Store.Settings.MangoHud);
        RefreshMangoHudUi();
        ShowToast(res.Message, !res.Ok);
    }

    private void BtnRestoreMangoHud_Click(object? s, RoutedEventArgs e)
    {
        var res = _app.MangoHud.RestoreBackup();
        RefreshMangoHudUi();
        ShowToast(res.Message, !res.Ok);
    }

    private async void BtnCopyLaunchOpt_Click(object? s, RoutedEventArgs e)
    {
        string opt = _app.MangoHud.GetRecommendedLaunchOption();
        if (Clipboard != null)
            await Clipboard.SetTextAsync(opt);
        ShowToast($"Copied '{opt}' — paste into Steam Game Properties → Launch Options.");
    }

    // ==================== GAMES & UE PROTON CONFIGS ====================
    private void RescanGamesQuiet()
    {
        _lastGamesScanUtc = DateTime.UtcNow;
        Task.Run(() =>
        {
            var (games, ues) = _app.GameScanner.ScanAll();
            Dispatcher.UIThread.Post(() =>
            {
                _games = games;
                _ueConfigs = ues;
                _app.PerGameProfiles.UpdateGames(games);
                RenderUeConfigs();
                RenderGamesList();
                RefreshGamesFocusBanner();
            });
        });
    }

    private void TxtGameSearch_TextChanged(object? s, TextChangedEventArgs e) => RenderGamesList();

    private void RenderUeConfigs()
    {
        UeConfigsCard.IsVisible = _ueConfigs.Count > 0;
        TxtUeCount.Text = $"{_ueConfigs.Count} UE configs";
        UeConfigsPanel.Children.Clear();

        foreach (var cfg in _ueConfigs.Take(8))
        {
            var dp = new DockPanel();
            var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
            Button MakeBtn(string lbl, string goal)
            {
                var b = new Button { Content = lbl, Padding = new Thickness(9, 4), FontSize = 11 };
                b.Classes.Add("ghost");
                b.Click += (_, _) =>
                {
                    var r = _app.GameScanner.ApplyUePreset(cfg, goal);
                    ShowToast(r.Message, !r.Ok);
                };
                return b;
            }
            btns.Children.Add(MakeBtn("Max FPS", "max-fps"));
            btns.Children.Add(MakeBtn("Balanced", "balanced"));
            btns.Children.Add(MakeBtn("Best Graphics", "best-graphics"));
            if (cfg.HasBackup)
            {
                var rb = new Button { Content = "Restore", Padding = new Thickness(9, 4), FontSize = 11 };
                rb.Classes.Add("primary");
                rb.Click += (_, _) =>
                {
                    var r = _app.GameScanner.RestoreUeBackup(cfg);
                    ShowToast(r.Message, !r.Ok);
                };
                btns.Children.Add(rb);
            }
            DockPanel.SetDock(btns, Dock.Right);
            dp.Children.Add(btns);
            dp.Children.Add(new TextBlock { Text = cfg.DisplayName, FontSize = 13, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            UeConfigsPanel.Children.Add(new Border
            {
                Background = BrushHex("#0A0F1A"),
                BorderBrush = BrushHex("#1C2639"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(12, 8),
                Child = dp,
            });
        }
    }

    private void BtnClearProfileDiff_Click(object? s, RoutedEventArgs e)
    {
        string? target = _selectedDiffGame;
        if (string.IsNullOrWhiteSpace(target))
            target = _app.ProfileDiff.GetComparison().GameName;
        _app.ProfileDiff.Clear(string.IsNullOrWhiteSpace(target) ? null : target);
        _selectedDiffGame = null;
        _selectedAdvisorGoal = null;
        RenderProfileDiffCard(force: true);
        ShowToast(string.IsNullOrWhiteSpace(target) ? "Cleared profile comparisons." : $"Cleared profile comparison for {target}.");
    }

    private void RenderProfileDiffCard(bool force = false)
    {
        if (ProfileDiffCard == null || ProfileDiffRowsPanel == null) return;
        if (!force && (DateTime.UtcNow - _lastDiffRenderUtc).TotalSeconds < 2.5) return;
        _lastDiffRenderUtc = DateTime.UtcNow;

        // Only show the Smart Profile Advisor while actively playing a game!
        string? liveGame = _app.PerGameProfiles.ActiveGameName;
        if (string.IsNullOrWhiteSpace(liveGame) && _latest.GpuLoadPercent >= 45)
            liveGame = "Active 3D Session";
        if (string.IsNullOrWhiteSpace(liveGame))
        {
            ProfileDiffCard.IsVisible = false;
            return;
        }

        var trackedGames = _app.ProfileDiff.GetTrackedGameNames(minSecondsPerProfile: 3, minProfiles: 1);
        string normLive = CustomGpuProfile.NormalizeGameToken(liveGame);
        string? trackedMatch = trackedGames.FirstOrDefault(g =>
            CustomGpuProfile.NormalizeGameToken(g).Equals(normLive, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(trackedMatch))
        {
            ProfileDiffCard.IsVisible = false;
            return;
        }

        if (!string.Equals(_selectedDiffGame, trackedMatch, StringComparison.OrdinalIgnoreCase))
        {
            _selectedDiffGame = trackedMatch;
            _selectedAdvisorGoal = null;
        }

        var (game, rows) = _app.ProfileDiff.GetComparison(minSecondsPerProfile: 3, gameName: trackedMatch, minProfiles: 1);
        if (rows.Count == 0)
        {
            ProfileDiffCard.IsVisible = false;
            return;
        }

        var rec = _app.ProfileDiff.EvaluateRecommendation(
            _app.Gpu.Vendor,
            _app.Gpu.GetBuiltInPresets(),
            _app.Gpu.PowerDefaultW,
            _app.Gpu.PowerMaxW,
            _app.Gpu.MaxClockMhz,
            _app.Gpu.IsTuningSupported,
            _app.Store.Settings.CustomProfiles,
            game,
            advisorGoal: _selectedAdvisorGoal);

        ProfileDiffCard.IsVisible = true;
        BtnRerunAb.IsVisible = !string.IsNullOrWhiteSpace(_app.PerGameProfiles.ActiveGameName) && !_app.AutoAb.IsRunning;
        TxtProfileDiffTitle.Text = rows.Count >= 2
            ? $"In-Game Profile Diff & Advisor — {game}"
            : $"Smart Profile Advisor — {game}";
        ProfileDiffRowsPanel.Children.Clear();

        foreach (var r in rows)
        {
            bool isWinner = rows.Count >= 2 && rec is { IsReady: true } && r.ProfileId.Equals(rec.WinnerProfileId, StringComparison.OrdinalIgnoreCase);
            var dp = new DockPanel();
            string deltaHex = r.IsBaseline ? "#94A3B8" : (r.WattsDelta <= -10 || r.FpsDeltaPct >= 1.0 ? "#34D399" : "#22D3EE");
            var right = new TextBlock
            {
                Text = r.DeltaSummary,
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                Foreground = BrushHex(deltaHex),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0),
            };
            DockPanel.SetDock(right, Dock.Right);
            dp.Children.Add(right);

            var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            string secLabel = r.HighLoadSeconds >= 20 ? $"{r.HighLoadSeconds}s load" : $"{r.SampleSeconds}s";
            head.Children.Add(new TextBlock { Text = $"{r.ProfileLabel}   ({secLabel})", FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = BrushHex("#F8FAFC") });
            if (isWinner)
            {
                bool optimal = rec is { ParetoOptimalAchieved: true };
                var pill = MakePill(optimal ? "OPTIMAL" : "BEST", "#34D399", "#0E2E27");
                ToolTip.SetTip(pill, optimal
                    ? "Top custom tune — best speed-to-power efficiency with zero throttling."
                    : "Best overall profile for your selected goal.");
                head.Children.Add(pill);
            }
            else if (r.IsParetoOptimal && rows.Count >= 3)
            {
                var pill = MakePill("EFFICIENT", "#38BDF8", "#0E2638");
                ToolTip.SetTip(pill, "Best speed-per-watt trade-off — no other tested profile beat it on both clocks and power.");
                head.Children.Add(pill);
            }
            int provenMins = _app.PerGameProfiles.GetProvenMinutes(game, r.ProfileId);
            if (provenMins >= LinuxPerGameProfileService.ProvenThresholdMinutes)
            {
                var pPill = MakePill($"✓ PROVEN {provenMins}m", "#34D399", "#0B2620");
                ToolTip.SetTip(pPill, $"Survived {provenMins} minutes of crash-free active gameplay in {game}.");
                head.Children.Add(pPill);
            }
            left.Children.Add(head);

            string fpsPart = r.AvgFps > 0 ? $"{r.AvgFps:F1} FPS  •  " : "";
            string voltPart = r.AvgVoltageMv > 0 ? $" • {r.AvgVoltageMv} mV" : "";
            string loadPart = r.AvgGpuLoadPct > 0 ? $" • {r.AvgGpuLoadPct}% GPU" : "";
            left.Children.Add(new TextBlock
            {
                Text = $"{fpsPart}{r.AvgWatts:F0}W  •  {r.AvgTempC:F1}°C  •  {r.AvgClockMhz} MHz{voltPart}{loadPart}",
                FontSize = 11.5,
                Foreground = BrushHex("#94A3B8"),
            });
            dp.Children.Add(left);

            ProfileDiffRowsPanel.Children.Add(new Border
            {
                Background = BrushHex(isWinner ? "#0B1C22" : (r.IsBaseline ? "#0A0F1A" : "#0D1928")),
                BorderBrush = BrushHex(isWinner ? "#228066" : (r.IsBaseline ? "#1C2639" : "#1B415C")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(14, 9),
                Child = dp,
            });
        }

        if (rec != null)
        {
            var recStack = new StackPanel { Spacing = 4 };
            if (!rec.IsReady)
            {
                recStack.Children.Add(new TextBlock { Text = rec.StatusNote, FontSize = 11.5, Foreground = BrushHex("#94A3B8"), TextWrapping = TextWrapping.Wrap });
            }
            else
            {
                var headDock = new DockPanel { LastChildFill = true };
                var goalStrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
                var goalModes = new (string Id, string Label, string Hex)[]
                {
                    ("whisper", "Whisper", "#38BDF8"),
                    ("balanced", "Balanced", "#34D399"),
                    ("competitive", "Competitive", "#A78BFA"),
                };
                foreach (var gm in goalModes)
                {
                    bool activeGoal = rec.ActiveGoal.Equals(gm.Id, StringComparison.OrdinalIgnoreCase);
                    var gBtn = new Button
                    {
                        Content = gm.Label,
                        Padding = new Thickness(8, 2),
                        FontSize = 10.5,
                        BorderBrush = BrushHex(activeGoal ? gm.Hex : "#233047"),
                        Background = BrushHex(activeGoal ? "#15263B" : "#101828"),
                        Foreground = BrushHex(activeGoal ? "#F8FAFC" : "#94A3B8"),
                    };
                    gBtn.Classes.Add("ghost");
                    string capGoal = gm.Id;
                    gBtn.Click += (_, _) => { _selectedAdvisorGoal = capGoal; RenderProfileDiffCard(force: true); };
                    goalStrip.Children.Add(gBtn);
                }
                DockPanel.SetDock(goalStrip, Dock.Right);
                headDock.Children.Add(goalStrip);

                var headRow = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
                headRow.Children.Add(new TextBlock { Text = rec.Headline, FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = BrushHex("#F8FAFC"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });

                var badgePill = MakePill(rec.ConfidenceBadge, rec.ParetoOptimalAchieved ? "#34D399" : "#22D3EE", rec.ParetoOptimalAchieved ? "#0E2E27" : "#0E2A38");
                var tipParts = new List<string>();
                if (rec.MeasuredKnee != null)
                {
                    var k = rec.MeasuredKnee;
                    string kLbl = k.VoltageBacked ? $"~{k.KneeVoltageMv} mV ({k.KneeWatts:F0}W)" : $"~{k.KneeWatts:F0}W";
                    tipParts.Add($"Empirical V/F Knee ({k.PopulatedBins} bins): {kLbl} — {k.PreKneeWattsPer15Mhz:F1}W → {k.PostKneeWattsPer15Mhz:F1}W per +15 MHz");
                }
                if (!string.IsNullOrEmpty(rec.StatisticalNote))
                    tipParts.Add(rec.StatisticalNote);
                if (tipParts.Count > 0)
                    ToolTip.SetTip(badgePill, string.Join("\n", tipParts));
                headRow.Children.Add(badgePill);

                var matchedGame = _games.FirstOrDefault(g => g.Name.Equals(game, StringComparison.OrdinalIgnoreCase));
                if (matchedGame != null)
                {
                    var assignBtn = new Button { Content = $"Use {rec.WinnerProfileLabel}", Padding = new Thickness(9, 2), FontSize = 10.5, Margin = new Thickness(6, 0, 0, 0) };
                    assignBtn.Classes.Add("primary");
                    ToolTip.SetTip(assignBtn, $"Assign {rec.WinnerProfileLabel} to {game}");
                    string winId = rec.WinnerProfileId;
                    string winLbl = rec.WinnerProfileLabel;
                    assignBtn.Click += (_, _) =>
                    {
                        _app.PerGameProfiles.SetAssignedProfileId(matchedGame, winId);
                        RenderGamesList();
                        RefreshGamesFocusBanner();
                        ShowToast($"{matchedGame.Name} → {winLbl} (auto-applies on launch).");
                    };
                    headRow.Children.Add(assignBtn);
                }

                headDock.Children.Add(headRow);
                recStack.Children.Add(headDock);

                recStack.Children.Add(new TextBlock { Text = rec.HardwareProof, FontSize = 11.5, Foreground = BrushHex("#BAC8DA"), TextWrapping = TextWrapping.Wrap });

                if (!string.IsNullOrEmpty(rec.StutterRootCause))
                    recStack.Children.Add(new TextBlock { Text = $"⚡ {rec.StutterRootCause}", FontSize = 11, Foreground = BrushHex("#FBBF24"), TextWrapping = TextWrapping.Wrap });

                if (!string.IsNullOrEmpty(rec.InputLatencyNote))
                    recStack.Children.Add(new TextBlock { Text = $"🎯 {rec.InputLatencyNote}", FontSize = 11, Foreground = BrushHex("#38BDF8"), TextWrapping = TextWrapping.Wrap });

                if (rec.CustomProposals.Count > 0)
                {
                    var propGrid = new Grid { Margin = new Thickness(0, 4, 0, 0) };
                    int cols = rec.CustomProposals.Count == 1 ? 1 : 2;
                    for (int c = 0; c < cols; c++)
                        propGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));

                    for (int i = 0; i < rec.CustomProposals.Count; i++)
                    {
                        var capP = rec.CustomProposals[i];
                        string hex = capP.Tier is "Aggressive" or "Comp Push" ? "#A78BFA" : (capP.Tier is "Ultra Cool" or "Whisper UV" ? "#38BDF8" : "#34D399");

                        var cardStack = new StackPanel { Spacing = 3 };
                        var topLine = new DockPanel { LastChildFill = true };
                        var createBtn = new Button
                        {
                            Content = "Create",
                            Padding = new Thickness(10, 2),
                            FontSize = 10.5,
                            BorderBrush = BrushHex(hex),
                            Foreground = BrushHex(hex),
                        };
                        createBtn.Classes.Add("ghost");
                        ToolTip.SetTip(createBtn, $"Create '{capP.Name}' for {game} only");
                        createBtn.Click += (_, _) => CreateAndTryLinuxCustomProfile(game, capP);
                        DockPanel.SetDock(createBtn, Dock.Right);
                        topLine.Children.Add(createBtn);
                        topLine.Children.Add(new TextBlock
                        {
                            Text = capP.Name,
                            FontSize = 12,
                            FontWeight = FontWeight.SemiBold,
                            Foreground = BrushHex(hex),
                            VerticalAlignment = VerticalAlignment.Center,
                            TextTrimming = TextTrimming.CharacterEllipsis,
                            Margin = new Thickness(0, 0, 8, 0),
                        });
                        cardStack.Children.Add(topLine);
                        cardStack.Children.Add(new TextBlock
                        {
                            Text = capP.SummaryBadge,
                            FontSize = 11,
                            FontWeight = FontWeight.Medium,
                            Foreground = BrushHex("#E2E8F0"),
                            TextTrimming = TextTrimming.CharacterEllipsis,
                        });
                        if (!string.IsNullOrWhiteSpace(capP.PhysicsForecast))
                        {
                            cardStack.Children.Add(new TextBlock
                            {
                                Text = capP.PhysicsForecast,
                                FontSize = 10.8,
                                Foreground = BrushHex("#22D3EE"),
                                TextTrimming = TextTrimming.CharacterEllipsis,
                            });
                        }

                        var tile = new Border
                        {
                            Background = BrushHex("#0D1826"),
                            BorderBrush = BrushHex(hex),
                            BorderThickness = new Thickness(1),
                            CornerRadius = new CornerRadius(8),
                            Padding = new Thickness(11, 8),
                            Margin = new Thickness(i > 0 ? 8 : 0, 0, 0, 0),
                            Child = cardStack,
                        };
                        ToolTip.SetTip(tile, capP.Reason);
                        Grid.SetColumn(tile, i % cols);
                        propGrid.Children.Add(tile);
                    }
                    recStack.Children.Add(propGrid);
                }
            }

            ProfileDiffRowsPanel.Children.Add(new Border
            {
                Background = BrushHex(rec.IsReady ? "#0A1822" : "#0C121E"),
                BorderBrush = BrushHex(rec.IsReady ? "#1B5E66" : "#1E293B"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14, 11),
                Margin = new Thickness(0, 4, 0, 0),
                Child = recStack,
            });
        }
    }

    private void CreateAndTryLinuxCustomProfile(string gameName, LinuxProfileDiffService.ProposedCustomProfile proposal)
    {
        var list = _app.Store.Settings.CustomProfiles;
        var ex = list.FirstOrDefault(p => p.Name.Equals(proposal.Name, StringComparison.OrdinalIgnoreCase));
        if (ex != null)
        {
            ex.CoreVfOffsetMhz = proposal.CoreVfOffsetMhz;
            ex.MaxClockMhz = proposal.MaxClockMhz;
            ex.PowerLimitW = proposal.PowerLimitW;
            ex.MemVfOffsetMhz = proposal.MemVfOffsetMhz;
            ex.ScopedGame = gameName;
        }
        else
        {
            ex = new CustomGpuProfile
            {
                Id = "custom-" + Guid.NewGuid().ToString("N")[..8],
                Name = proposal.Name,
                CoreVfOffsetMhz = proposal.CoreVfOffsetMhz,
                MaxClockMhz = proposal.MaxClockMhz,
                PowerLimitW = proposal.PowerLimitW,
                MemVfOffsetMhz = proposal.MemVfOffsetMhz,
                ScopedGame = gameName,
            };
            list.Add(ex);
        }

        _app.Store.Save();
        RenderSavedCustomProfiles();

        var matched = _games.FirstOrDefault(g => ex.MatchesGame(g.Name));
        if (matched != null)
            _app.PerGameProfiles.SetAssignedProfileId(matched, ex.Id);

        bool activeMatch = _app.PerGameProfiles.IsSessionActive && ex.MatchesGame(_app.PerGameProfiles.ActiveGameName);
        if (activeMatch)
        {
            var res = _app.Gpu.ApplyProfile(ex.Id, list);
            if (res.Ok)
            {
                _app.Store.Settings.ActiveProfileId = ex.Id;
                _app.Store.Save();
                _app.ProfileDiff.NotifyProfileSwitched(ex.Id);
                SyncCustomSlidersToProfile(ex.Id);
            }
        }
        RenderProfilesGrid();
        RenderGamesList();
        RenderProfileDiffCard(force: true);
        ShowToast($"Created '{ex.Name}' for {gameName} only ({proposal.SummaryBadge}) — auto-applies on launch!");
    }

    private void RenderGamesList()
    {
        TxtGamesSummary.Text = $"{_games.Count} Games  •  {_games.Sum(g => g.Upscalers.Count)} Upscalers  •  {_games.Count(g => !g.ModSafe)} Protected";
        string q = (TxtGameSearch.Text ?? "").Trim();
        var filtered = string.IsNullOrEmpty(q)
            ? _games
            : _games.Where(g => g.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

        GamesListPanel.Children.Clear();
        if (filtered.Count == 0)
        {
            GamesListPanel.Children.Add(new TextBlock { Text = "No games found matching your filter.", Foreground = BrushHex("#64748B"), FontSize = 12.5 });
            return;
        }

        string? activePlaying = _app.PerGameProfiles.ActiveGameName;
        string normPlaying = !string.IsNullOrWhiteSpace(activePlaying) ? CustomGpuProfile.NormalizeGameToken(activePlaying) : "";

        foreach (var g in filtered)
        {
            bool isPlaying = !string.IsNullOrWhiteSpace(normPlaying) &&
                             CustomGpuProfile.NormalizeGameToken(g.Name).Equals(normPlaying, StringComparison.OrdinalIgnoreCase);
            var dp = new DockPanel();
            string curProf = _app.PerGameProfiles.GetAssignedProfileId(g);
            var choices = new List<(string Id, string Label, string Hex)>
            {
                ("stock", "Stock", "#E2E8F0"),
                ("quiet-uv", "Quiet", "#38BDF8"),
                ("balanced-uv", "Balanced", "#34D399"),
                ("max-power", "Max Power", "#A78BFA"),
            };
            foreach (var cp in _app.Store.Settings.CustomProfiles)
            {
                if (cp.MatchesGame(g.Name) || cp.Id.Equals(curProf, StringComparison.OrdinalIgnoreCase))
                    choices.Add((cp.Id, cp.Name, "#F59E0B"));
            }

            var pills = new WrapPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
            foreach (var ch in choices)
            {
                bool active = curProf.Equals(ch.Id, StringComparison.OrdinalIgnoreCase);
                var btn = new Button
                {
                    Content = ch.Label,
                    Padding = new Thickness(8, 3),
                    FontSize = 10.5,
                    Margin = new Thickness(4, 2, 0, 2),
                    BorderBrush = BrushHex(active ? ch.Hex : "#233047"),
                    Background = BrushHex(active ? "#15263B" : "#121A2B"),
                    Foreground = BrushHex(active ? "#F8FAFC" : "#94A3B8"),
                };
                btn.Classes.Add("ghost");
                var capturedGame = g;
                string pickId = ch.Id;
                string pickLbl = ch.Label;
                btn.Click += (_, _) =>
                {
                    _app.PerGameProfiles.SetAssignedProfileId(capturedGame, pickId);
                    RenderGamesList();
                    RefreshGamesFocusBanner();
                    ShowToast($"{capturedGame.Name} → {pickLbl} (auto-applies on launch).");
                };
                pills.Children.Add(btn);
            }

            // Compact Per-Game Fans preset toggle button
            string gKey = LinuxPerGameProfileService.GetGameKey(g);
            var ex = _app.PerGameProfiles.GetExtras(g);
            bool exOpen = string.Equals(_expandedGameExtrasKey, gKey, StringComparison.OrdinalIgnoreCase);
            string exLbl = !string.IsNullOrWhiteSpace(ex.FanPreset)
                ? char.ToUpper(ex.FanPreset[0]) + ex.FanPreset[1..]
                : "⚙";
            var exBtn = new Button
            {
                Content = exLbl,
                Padding = new Thickness(7, 3),
                FontSize = 10.5,
                Margin = new Thickness(6, 2, 0, 2),
                BorderBrush = BrushHex(exOpen || ex.HasAnyOverride ? "#22D3EE" : "#233047"),
                Background = BrushHex(exOpen || ex.HasAnyOverride ? "#10273A" : "#121A2B"),
                Foreground = BrushHex(ex.HasAnyOverride ? "#22D3EE" : "#94A3B8"),
            };
            exBtn.Classes.Add("ghost");
            ToolTip.SetTip(exBtn, "Per-game GPU Fan Preset (auto-reverts on exit)");
            exBtn.Click += (_, _) =>
            {
                _expandedGameExtrasKey = string.Equals(_expandedGameExtrasKey, gKey, StringComparison.OrdinalIgnoreCase) ? null : gKey;
                RenderGamesList();
            };
            pills.Children.Add(exBtn);

            DockPanel.SetDock(pills, Dock.Right);
            dp.Children.Add(pills);

            var left = new StackPanel { Spacing = 3, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            head.Children.Add(new TextBlock { Text = g.Name, FontSize = 13.5, FontWeight = FontWeight.SemiBold, Foreground = BrushHex("#F8FAFC") });
            if (isPlaying)
                head.Children.Add(MakePill("● PLAYING", "#34D399", "#0E2E27"));
            head.Children.Add(MakePill(g.Launcher.ToUpperInvariant(), "#94A3B8", "#172134"));
            if (!g.ModSafe)
                head.Children.Add(MakePill("Anti-Cheat", "#FB7185", "#360F19"));
            left.Children.Add(head);
            dp.Children.Add(left);

            var cardRoot = new StackPanel { Spacing = 8 };
            cardRoot.Children.Add(dp);

            if (exOpen)
            {
                var bar = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
                bar.Children.Add(new TextBlock { Text = "Fans:", FontSize = 11, Foreground = BrushHex("#94A3B8"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
                var capGame = g;
                foreach (var fp in new (string Id, string Lbl)[] { ("", "Keep"), ("auto", "Auto"), ("silent", "Silent"), ("balanced", "Balanced"), ("cool", "Cool") })
                {
                    bool on = string.Equals(ex.FanPreset ?? "", fp.Id, StringComparison.OrdinalIgnoreCase);
                    var fb = new Button
                    {
                        Content = fp.Lbl,
                        Padding = new Thickness(7, 2),
                        FontSize = 10.5,
                        Margin = new Thickness(0, 0, 4, 2),
                        BorderBrush = BrushHex(on ? "#34D399" : "#233047"),
                        Foreground = BrushHex(on ? "#F8FAFC" : "#94A3B8"),
                    };
                    fb.Classes.Add("ghost");
                    string fId = fp.Id;
                    fb.Click += (_, _) =>
                    {
                        _app.PerGameProfiles.SetExtras(capGame, new LinuxPerGameExtraSettings { FanPreset = fId, FpsCap = ex.FpsCap });
                        RenderGamesList();
                        ShowToast($"{capGame.Name} fan preset saved (auto-applies on launch, reverts on exit).");
                    };
                    bar.Children.Add(fb);
                }
                cardRoot.Children.Add(new Border
                {
                    Background = BrushHex("#0D1524"),
                    BorderBrush = BrushHex("#1C2C44"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(10, 6),
                    Child = bar,
                });
            }

            var card = new Border { Child = cardRoot, Padding = new Thickness(14, 10) };
            card.Classes.Add("card");
            if (isPlaying)
            {
                card.Background = BrushHex("#0B1C22");
                card.BorderBrush = BrushHex("#228066");
                GamesListPanel.Children.Insert(0, card);
            }
            else
            {
                if (!curProf.Equals("stock", StringComparison.OrdinalIgnoreCase) || ex.HasAnyOverride)
                    card.BorderBrush = BrushHex("#1B415C");
                GamesListPanel.Children.Add(card);
            }
        }
        RenderLinuxRecentMatches();
    }

    private void RenderLinuxRecentMatches()
    {
        if (RecentMatchesCard == null || RecentMatchesPanel == null) return;
        var list = _app.Store.Settings.RecentSessions;
        RecentMatchesCard.IsVisible = list.Count > 0;
        RecentMatchesPanel.Children.Clear();

        for (int idx = 0; idx < Math.Min(6, list.Count); idx++)
        {
            var s = list[idx];
            var prev = list.Skip(idx + 1).FirstOrDefault(p => p.GameName.Equals(s.GameName, StringComparison.OrdinalIgnoreCase));
            var dp = new DockPanel();

            var right = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
            if (prev != null && s.AvgPowerW > 0)
            {
                double wD = Math.Round(s.AvgPowerW - prev.AvgPowerW, 0);
                int cD = s.AvgClockMhz - prev.AvgClockMhz;
                var bits = new List<string>();
                if (Math.Abs(cD) >= 15) bits.Add($"{cD:+0;-0} MHz");
                if (Math.Abs(wD) >= 3) bits.Add($"{wD:+0;-0}W");
                if (bits.Count > 0)
                    right.Children.Add(MakePill($"vs last: {string.Join(" · ", bits)}", wD <= 5 && cD >= 0 ? "#34D399" : "#FB7185", "#0E2E27"));
            }
            right.Children.Add(new TextBlock { Text = $"{s.DurationSeconds / 60}m {s.DurationSeconds % 60}s • {s.StartedAt:MMM d, h:mm tt}", FontSize = 11, Foreground = BrushHex("#64748B"), HorizontalAlignment = HorizontalAlignment.Right });
            DockPanel.SetDock(right, Dock.Right);
            dp.Children.Add(right);

            if (s.FpsSparkline != null && s.FpsSparkline.Count >= 3)
            {
                const double sw = 110, sh = 26;
                var cv = new Canvas { Width = sw, Height = sh };
                int minV = Math.Max(0, s.FpsSparkline.Min() - 5);
                int maxV = Math.Max(minV + 10, s.FpsSparkline.Max() + 5);
                var pts = new Points();
                for (int i = 0; i < s.FpsSparkline.Count; i++)
                {
                    double x = (i / (double)(s.FpsSparkline.Count - 1)) * sw;
                    double y = sh - ((s.FpsSparkline[i] - minV) / (double)(maxV - minV)) * (sh - 6) - 3;
                    pts.Add(new Point(x, y));
                }
                cv.Children.Add(new Avalonia.Controls.Shapes.Polyline { Points = pts, Stroke = BrushHex("#22D3EE"), StrokeThickness = 1.6 });
                var swrap = new Border { Background = BrushHex("#090D16"), BorderBrush = BrushHex("#182234"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(5, 3), VerticalAlignment = VerticalAlignment.Center, Child = cv };
                DockPanel.SetDock(swrap, Dock.Right);
                dp.Children.Add(swrap);
            }

            var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            head.Children.Add(new TextBlock { Text = s.GameName, FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = BrushHex("#F8FAFC") });
            head.Children.Add(MakePill(ResolveLinuxProfileLabel(s.GpuProfile), "#38BDF8", "#0E2638"));
            left.Children.Add(head);
            string fpsP = s.AvgFps > 0 ? $"{s.AvgFps:F0} FPS · " : "";
            left.Children.Add(new TextBlock { Text = $"{fpsP}{s.AvgClockMhz} MHz · {s.AvgPowerW:F0}W · Max {s.MaxTempC}°C · {s.StutterSummary}", FontSize = 11, Foreground = BrushHex("#94A3B8") });
            dp.Children.Add(left);

            RecentMatchesPanel.Children.Add(new Border
            {
                Background = BrushHex("#0A0F1A"),
                BorderBrush = BrushHex("#1C2639"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(13, 8),
                Child = dp,
            });
        }
    }

    // ==================== LINUX SILICON CALIBRATOR & INTERACTIVE V/F CURVE ====================
    private void RefreshLinuxCalibratorUi()
    {
        if (TxtCalibratorStatus == null || BtnAutoCalibrate == null) return;
        var cal = _app.Calibrator;
        var saved = _app.Store.Settings.SiliconCalibration;
        if (cal.IsRunning)
        {
            TxtSiliconGrade.Text = "ACTIVE";
            TxtSiliconGrade.Foreground = BrushHex("#FBBF24");
            BadgeSiliconGrade.BorderBrush = BrushHex("#FBBF24");
            TxtCalibratorStatus.Text = cal.StatusText;
            BtnAutoCalibrate.Content = "Stop & Save";
            BtnCalibrateCancel.IsVisible = true;
            BtnCalibrateFromData.IsVisible = false;
            return;
        }
        BtnCalibrateCancel.IsVisible = false;
        if (saved != null && saved.IsCalibrated)
        {
            string hex = saved.SiliconGrade switch { "Platinum" => "#A78BFA", "Gold" => "#34D399", "Silver" => "#38BDF8", _ => "#94A3B8" };
            TxtSiliconGrade.Text = saved.SiliconGrade.ToUpperInvariant();
            TxtSiliconGrade.Foreground = BrushHex(hex);
            BadgeSiliconGrade.BorderBrush = BrushHex(hex);
            TxtCalibratorStatus.Text = saved.Summary;
            BtnAutoCalibrate.Content = "Re-Calibrate";
            BtnCalibrateFromData.IsVisible = false;
        }
        else
        {
            TxtSiliconGrade.Text = "SILICON";
            TxtSiliconGrade.Foreground = BrushHex("#22D3EE");
            BadgeSiliconGrade.BorderBrush = BrushHex("#22D3EE");
            TxtCalibratorStatus.Text = "Auto-Calibrate maps your GPU's exact safe V/F ceiling during gameplay.";
            BtnAutoCalibrate.Content = "Auto-Calibrate";
            BtnCalibrateFromData.IsVisible = _app.ProfileDiff.FindEmpiricalVfKnee() != null;
        }
    }

    private void BtnAutoCalibrate_Click(object? s, RoutedEventArgs e)
    {
        if (_app.Calibrator.IsRunning)
        {
            var r = _app.Calibrator.StopAndSaveEarly();
            ShowToast(r != null ? $"Saved calibration: {r.Summary}" : "Calibration stopped.");
            RefreshLinuxCalibratorUi();
            return;
        }
        var res = _app.Calibrator.Start();
        ShowToast(res.Message, !res.Ok);
        RefreshLinuxCalibratorUi();
    }

    private void BtnCalibrateCancel_Click(object? s, RoutedEventArgs e)
    {
        _app.Calibrator.Cancel(restoreStock: true);
        ShowToast("Calibration cancelled — restored Stock.");
        RefreshLinuxCalibratorUi();
    }

    private void BtnCalibrateFromData_Click(object? s, RoutedEventArgs e)
    {
        var r = _app.Calibrator.TryCalibrateFromExistingTelemetry();
        if (r != null) { RefreshLinuxCalibratorUi(); RenderLinuxVfCurveGraph(_latest); ShowToast($"Calibrated: {r.Summary}"); }
        else ShowToast("Play one match first or click Auto-Calibrate.", isError: true);
    }

    private void VfCurveCanvas_PointerPressed(object? s, Avalonia.Input.PointerPressedEventArgs e)
    {
        _draggingVfCurve = true;
        ApplyLinuxVfCurveDrag(e.GetPosition(VfCurveCanvas));
    }

    private void VfCurveCanvas_PointerMoved(object? s, Avalonia.Input.PointerEventArgs e)
    {
        if (!_draggingVfCurve) return;
        ApplyLinuxVfCurveDrag(e.GetPosition(VfCurveCanvas));
    }

    private void VfCurveCanvas_PointerReleased(object? s, Avalonia.Input.PointerReleasedEventArgs e)
    {
        if (!_draggingVfCurve) return;
        _draggingVfCurve = false;
        ApplyLinuxVfCurveDrag(e.GetPosition(VfCurveCanvas));
        ShowToast($"Curve target set: {(int)SliderVfOffset.Value:+#;-#;0} · {(int)SliderClockCap.Value} MHz Cap.");
    }

    private static double LinuxStockCurveClockAtMv(double mv, int stockPeak)
    {
        double dist = Math.Clamp((1085.0 - mv) / 335.0, 0, 1.1);
        return stockPeak - (Math.Pow(dist, 1.32) * 620.0);
    }

    private void BtnExpandVfCurve_Click(object? s, RoutedEventArgs e)
    {
        _vfCurveExpanded = !_vfCurveExpanded;
        if (VfCurveBox != null) VfCurveBox.Height = _vfCurveExpanded ? 280 : 156;
        if (BtnExpandVfCurve != null) BtnExpandVfCurve.Content = _vfCurveExpanded ? "Compact" : "Expand";
        Dispatcher.UIThread.Post(() => RenderLinuxVfCurveGraph(_latest), DispatcherPriority.Background);
    }

    private void BtnSnapToKnee_Click(object? s, RoutedEventArgs e)
    {
        var knee = _app.ProfileDiff.FindEmpiricalVfKnee();
        if (knee == null) return;
        bool isAmd = _app.Gpu.Vendor.Equals("AMD", StringComparison.OrdinalIgnoreCase);
        int vf = isAmd ? -50 : 105;
        int cap = (int)Math.Clamp(Math.Round((knee.KneeBaseClockMhz + (isAmd ? 30 : vf)) / 15.0) * 15, 1500, SliderClockCap.Maximum);
        _syncingCustomInputs = true;
        try
        {
            SliderVfOffset.Value = Math.Clamp(vf, SliderVfOffset.Minimum, SliderVfOffset.Maximum);
            SliderClockCap.Value = cap;
            UpdateAllCustomTuningBoxes();
        }
        finally { _syncingCustomInputs = false; }
        RenderLinuxVfCurveGraph(_latest);
        ShowToast($"Snapped to efficiency sweet spot: {vf:+#;-#;0} · {cap} MHz Cap.");
    }

    private void ApplyLinuxVfCurveDrag(Point pos)
    {
        double w = VfCurveCanvas.Bounds.Width > 20 ? VfCurveCanvas.Bounds.Width : 800;
        double h = VfCurveCanvas.Bounds.Height > 20 ? VfCurveCanvas.Bounds.Height : 140;
        int stockPeak = _latest.CoreClockMaxMhz > 0 ? _latest.CoreClockMaxMhz : 2100;
        double minV = 750, maxV = 1100;
        double minF = Math.Max(1200, stockPeak - 720);
        double maxF = stockPeak + 140;

        int targetMv = (int)Math.Clamp(Math.Round(minV + Math.Clamp(pos.X / w, 0, 1) * (maxV - minV)), 780, 1085);
        int rawClock = (int)(Math.Round((minF + Math.Clamp((h - 14 - pos.Y) / (h - 26), 0, 1) * (maxF - minF)) / 15.0) * 15);
        int targetClock = (int)Math.Clamp(rawClock, 1500, Math.Min(SliderClockCap.Maximum, stockPeak));

        bool isAmd = _app.Gpu.Vendor.Equals("AMD", StringComparison.OrdinalIgnoreCase);
        int targetVf;
        if (isAmd)
        {
            targetVf = (int)Math.Clamp(Math.Round((targetMv - 1020) / 5.0) * 5, Math.Max(-95, SliderVfOffset.Minimum), 0);
        }
        else
        {
            double stockAtMv = LinuxStockCurveClockAtMv(targetMv, stockPeak);
            targetVf = (int)Math.Clamp(Math.Round((targetClock - stockAtMv) / 15.0) * 15, 0, Math.Min(195, SliderVfOffset.Maximum));
        }

        _syncingCustomInputs = true;
        try
        {
            SliderClockCap.Value = targetClock;
            SliderVfOffset.Value = targetVf;
            UpdateAllCustomTuningBoxes();
        }
        finally { _syncingCustomInputs = false; }

        RenderLinuxVfCurveGraph(_latest);
    }

    private void RenderLinuxVfCurveGraph(LinuxTelemetrySnapshot t)
    {
        if (VfCurveCanvas == null) return;
        double w = VfCurveCanvas.Bounds.Width > 20 ? VfCurveCanvas.Bounds.Width : 800;
        double h = VfCurveCanvas.Bounds.Height > 20 ? VfCurveCanvas.Bounds.Height : 140;
        int stockPeak = t.CoreClockMaxMhz > 0 ? t.CoreClockMaxMhz : 2100;
        double minV = 750, maxV = 1100;
        double minF = Math.Max(1200, stockPeak - 720);
        double maxF = stockPeak + 140;

        double ToX(double mv) => Math.Clamp((mv - minV) / (maxV - minV), 0, 1) * w;
        double ToY(double mhz) => h - 14 - Math.Clamp((mhz - minF) / (maxF - minF), 0, 1) * (h - 26);

        if (TxtVfMaxMhz != null) TxtVfMaxMhz.Text = $"{maxF:F0} MHz";
        if (TxtVfMinMhz != null) TxtVfMinMhz.Text = $"{minF:F0} MHz";
        if (TxtVfCurvePoint != null && t.CoreClockMhz > 0)
            TxtVfCurvePoint.Text = t.VoltageMv > 0 ? $"• {t.VoltageMv:F0} mV @ {t.CoreClockMhz} MHz" : $"• {t.CoreClockMhz} MHz";

        int cap = (int)Math.Round(SliderClockCap.Value);
        int vf = (int)Math.Round(SliderVfOffset.Value);
        bool isAmd = _app.Gpu.Vendor.Equals("AMD", StringComparison.OrdinalIgnoreCase);
        double effectiveShift = isAmd ? Math.Abs(Math.Min(0, vf)) * 1.5 : vf;

        var stockPts = new Points();
        var tunedPts = new Points();
        double elbowMv = 1085;
        bool foundElbow = false;
        for (int mv = (int)minV; mv <= (int)maxV; mv += 10)
        {
            double sClk = LinuxStockCurveClockAtMv(mv, stockPeak);
            double tClk = sClk + effectiveShift;
            if (cap > 0 && tClk >= cap)
            {
                if (!foundElbow) { elbowMv = mv; foundElbow = true; }
                tClk = cap;
            }
            stockPts.Add(new Point(ToX(mv), ToY(sClk)));
            tunedPts.Add(new Point(ToX(mv), ToY(tClk)));
        }
        VfStockLine.Points = stockPts;
        VfActiveLine.Points = tunedPts;

        if (cap > 0)
        {
            VfTargetDot.IsVisible = true;
            Canvas.SetLeft(VfTargetDot, ToX(elbowMv) - 6.5);
            Canvas.SetTop(VfTargetDot, ToY(cap) - 6.5);
            TxtVfDragHint.Text = $"Flat-Top Undervolt: {cap} MHz @ ~{elbowMv:F0} mV ({vf:+#;-#;0})  •  Drag to adjust";
        }
        else
        {
            VfTargetDot.IsVisible = true;
            Canvas.SetLeft(VfTargetDot, ToX(950) - 6.5);
            Canvas.SetTop(VfTargetDot, ToY(LinuxStockCurveClockAtMv(950, stockPeak) + effectiveShift) - 6.5);
            TxtVfDragHint.Text = vf == 0
                ? "Factory Stock Curve  •  Drag anywhere to set flat undervolt cap & offset"
                : $"Uncapped {vf:+#;-#;0} Shift  •  Drag to add a flat voltage/clock cap";
        }

        var knee = _app.ProfileDiff.FindEmpiricalVfKnee();
        if (knee != null && knee.VoltageBacked && knee.KneeVoltageMv >= 750 && knee.KneeBaseClockMhz >= minF)
        {
            double kx = ToX(knee.KneeVoltageMv);
            double ky = ToY(knee.KneeBaseClockMhz + Math.Max(0, effectiveShift));
            VfKneeMarker.IsVisible = true;
            Canvas.SetLeft(VfKneeMarker, kx - 5);
            Canvas.SetTop(VfKneeMarker, ky - 5);
            TxtVfKneeLabel.Text = $"Sweet Spot {knee.KneeVoltageMv}mV";
            TxtVfKneeLabel.IsVisible = true;
            Canvas.SetLeft(TxtVfKneeLabel, Math.Clamp(kx - 48, 4, w - 104));
            Canvas.SetTop(TxtVfKneeLabel, Math.Clamp(ky - 18, 16, h - 28));
            if (BtnSnapToKnee != null) BtnSnapToKnee.IsVisible = true;
        }
        else
        {
            VfKneeMarker.IsVisible = false;
            TxtVfKneeLabel.IsVisible = false;
            if (BtnSnapToKnee != null) BtnSnapToKnee.IsVisible = false;
        }

        if (t.VoltageMv >= minV && t.CoreClockMhz >= minF)
        {
            VfLiveDot.IsVisible = true;
            Canvas.SetLeft(VfLiveDot, ToX(t.VoltageMv) - 4.5);
            Canvas.SetTop(VfLiveDot, ToY(t.CoreClockMhz) - 4.5);
        }
        else
        {
            VfLiveDot.IsVisible = false;
        }
    }

    // ==================== SYSTEM HEALTH ====================
    private LinuxHealthReport? _lastHealthReport;

    private async void BtnCopyHealthReport_Click(object? s, RoutedEventArgs e)
    {
        var specs = _app.HardwareSpecs.GetSpecs();
        var report = _lastHealthReport ?? _app.HealthAudit.RunAudit();
        string text = LinuxHealthAuditService.FormatPlainTextReport(report, specs);
        if (Clipboard != null)
            await Clipboard.SetTextAsync(text);
        ShowToast("Copied full Linux System Health snapshot to clipboard.");
    }

    private void RenderHealthReport(LinuxHealthReport report)
    {
        _lastHealthReport = report;
        TxtHealthScore.Text = $"{report.Score}";
        TxtHealthScore.Foreground = BrushHex(report.Score >= 85 ? "#34D399" : report.Score >= 65 ? "#F59E0B" : "#FB7185");
        int issueCount = report.Items.Count(i => i.Status != "optimal");
        TxtHealthSub.Text = issueCount == 0
            ? "All hardware, storage, kernel stability & gaming checks look healthy."
            : $"{issueCount} check{(issueCount == 1 ? "" : "s")} flagged below — hardware, storage & 14-day kernel log verified.";

        // 4-Pillar Snapshot Bar (Hardware · Storage · Stability (14d) · Gaming OS)
        HealthPillarsPanel.Children.Clear();
        for (int idx = 0; idx < report.Pillars.Count; idx++)
        {
            var pillar = report.Pillars[idx];
            string dotHex = pillar.Status switch { "action" => "#FB7185", "warn" => "#F59E0B", _ => "#34D399" };
            string borderHex = pillar.Status switch { "action" => "#5F1F2E", "warn" => "#5A3E12", _ => "#1E293B" };
            string bgHex = pillar.Status switch { "action" => "#1C0F16", "warn" => "#1B160E", _ => "#0F1622" };

            var topRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            topRow.Children.Add(new Border
            {
                Width = 7,
                Height = 7,
                CornerRadius = new CornerRadius(4),
                Background = BrushHex(dotHex),
                VerticalAlignment = VerticalAlignment.Center,
            });
            topRow.Children.Add(new TextBlock
            {
                Text = pillar.Name,
                FontSize = 11.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = BrushHex("#94A3B8"),
            });

            var stack = new StackPanel { Spacing = 3 };
            stack.Children.Add(topRow);
            stack.Children.Add(new TextBlock
            {
                Text = pillar.Value,
                FontSize = 14,
                FontWeight = FontWeight.SemiBold,
                Foreground = BrushHex(pillar.Status == "optimal" ? "#F8FAFC" : dotHex),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            stack.Children.Add(new TextBlock
            {
                Text = pillar.Subtext,
                FontSize = 11,
                Foreground = BrushHex("#64748B"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            var pCard = new Border
            {
                Background = BrushHex(bgHex),
                BorderBrush = BrushHex(borderHex),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(13, 11),
                Margin = new Thickness(idx > 0 ? 10 : 0, 0, 0, 0),
                Child = stack,
            };
            ToolTip.SetTip(pCard, $"{pillar.Name}: {pillar.Value} — {pillar.Subtext}");
            HealthPillarsPanel.Children.Add(pCard);
        }

        HealthItemsPanel.Children.Clear();
        var orderedItems = report.Items
            .OrderBy(i => i.Status == "action" ? 0 : i.Status == "warn" ? 1 : 2)
            .ToList();
        foreach (var item in orderedItems)
        {
            string colorHex = item.Status switch { "action" => "#FB7185", "warn" => "#F59E0B", _ => "#34D399" };
            string label = item.Status switch { "action" => "Fix Recommended", "warn" => "Can Improve", _ => "Optimal" };

            var dp = new DockPanel();
            if (item.CanAutoFix)
            {
                var fixBtn = new Button { Content = item.Id == "shader-cache" ? "Clean Cache" : "Fix", Padding = new Thickness(14, 7), VerticalAlignment = VerticalAlignment.Center };
                fixBtn.Classes.Add("primary");
                string itemId = item.Id;
                fixBtn.Click += (_, _) =>
                {
                    var r = _app.HealthAudit.ApplyFix(itemId);
                    ShowToast(r.Message, !r.Ok);
                    RenderHealthReport(_app.HealthAudit.RunAudit());
                };
                DockPanel.SetDock(fixBtn, Dock.Right);
                dp.Children.Add(fixBtn);
            }

            var left = new StackPanel { Spacing = 4, Margin = new Thickness(0, 0, 14, 0) };
            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            head.Children.Add(new TextBlock { Text = item.Title, FontSize = 14, FontWeight = FontWeight.SemiBold, Foreground = BrushHex("#F8FAFC") });
            head.Children.Add(MakePill(label, colorHex, "#0F172A"));
            left.Children.Add(head);
            left.Children.Add(new TextBlock { Text = $"{item.CurrentValue}   →   {item.RecommendedValue}", FontSize = 12, Foreground = BrushHex("#E2E8F0") });
            left.Children.Add(new TextBlock { Text = item.Impact, FontSize = 11.5, Foreground = BrushHex("#94A3B8"), TextWrapping = TextWrapping.Wrap });
            dp.Children.Add(left);

            var card = new Border { Child = dp };
            card.Classes.Add("card");
            HealthItemsPanel.Children.Add(card);
        }
    }

    private static Border MakePill(string text, string fgHex, string bgHex) => new()
    {
        Background = BrushHex(bgHex),
        BorderBrush = BrushHex(fgHex),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(7, 2),
        Child = new TextBlock { Text = text, FontSize = 10.5, FontWeight = FontWeight.SemiBold, Foreground = BrushHex(fgHex) },
    };

    // ==================== HANDHELD CONTROL CENTER ====================

    private void InitHandheldUi()
    {
        _hhSyncingUi = true;
        try
        {
            var hh = _app.Handheld;
            SliderHhSpl.Minimum = hh.SplMinW;
            SliderHhSpl.Maximum = hh.SplMaxW;
            SliderHhSppt.Minimum = hh.SpptMinW;
            SliderHhSppt.Maximum = hh.SpptMaxW;
            SliderHhFppt.Minimum = hh.FpptMinW;
            SliderHhFppt.Maximum = hh.FpptMaxW;
            SliderHhGpuClock.Minimum = hh.GpuClockMinRangeMhz;
            SliderHhGpuClock.Maximum = hh.GpuClockMaxRangeMhz;
            ChkHhAcAuto.IsChecked = hh.Settings.AcAutoSwitch;
            RenderHandheldPresets();
        }
        finally { _hhSyncingUi = false; }
    }

    private void RenderHandheldPresets()
    {
        HhPresetsGrid.Children.Clear();
        var activeProfile = _latestHh.OnAcPower ? _app.Handheld.Settings.AcProfile : _app.Handheld.Settings.BatteryProfile;
        foreach (var p in _app.Handheld.GetPresets())
        {
            bool active = activeProfile.PresetId.Equals(p.Id, StringComparison.OrdinalIgnoreCase);
            var sp = new StackPanel { Spacing = 2 };
            sp.Children.Add(new TextBlock { Text = p.Name, FontSize = 13.5, FontWeight = FontWeight.SemiBold, Foreground = BrushHex(active ? p.AccentHex : "#F8FAFC") });
            sp.Children.Add(new TextBlock { Text = p.Tagline, FontSize = 11, Foreground = BrushHex("#94A3B8") });
            var btn = new Button
            {
                Content = sp,
                Padding = new Thickness(14, 9),
                Margin = new Thickness(0, 0, 8, 8),
                Background = BrushHex(active ? "#12243A" : "#0F1625"),
                BorderBrush = BrushHex(active ? p.AccentHex : "#1C2639"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
            };
            string pid = p.Id;
            btn.Click += (_, _) =>
            {
                var r = _app.Handheld.ApplyPreset(pid);
                ShowToast(r.Message, !r.Ok);
                _latestHh = _app.Handheld.Poll();
                _hhSlidersInitialized = false;
                RenderHandheldPresets();
                RefreshHandheldTab(_latestHh, _latest);
            };
            HhPresetsGrid.Children.Add(btn);
        }
        TabHandheld.InvalidateMeasure();
    }

    private void RefreshHandheldTab(HandheldTelemetrySnapshot h, LinuxTelemetrySnapshot gpu)
    {
        TxtHhDeviceTitle.Text = string.IsNullOrWhiteSpace(h.DeviceName) ? "Handheld Control Center" : h.DeviceName;
        TxtHhBackendPill.Text = h.IsHandheld
            ? $"{h.Backend} • {(h.SupportsHardwareFanCurve ? "8-Pt EC Fans" : "BIOS Fans")}"
            : "Desktop / Non-Handheld";

        HhKpiBattery.Text = h.HasBattery ? $"{h.BatteryPct}%" : "No Bat";
        HhKpiBattery.Foreground = BrushHex(h.BatteryPct <= 20 ? "#FB7185" : h.BatteryPct <= 40 ? "#F59E0B" : "#34D399");
        string rtStr = h.EstimatedMinutesRemaining > 0
            ? $"{h.EstimatedMinutesRemaining / 60}h {h.EstimatedMinutesRemaining % 60:D2}m {(h.OnAcPower ? "proj." : "left")}"
            : h.BatteryStatus;
        HhKpiRuntime.Text = h.HasBattery ? $"{rtStr} • Health {h.BatteryHealthPct:F0}%" : "Plugged in desktop";

        double dispW = (!h.OnAcPower && h.BatteryDrawW > 0) ? h.BatteryDrawW : h.ApuPowerW;
        HhKpiPower.Text = $"{dispW:F1} W";
        HhKpiTdp.Text = $"APU {h.ApuPowerW:F1}W • SPL {h.SplW}W / SPPT {h.SpptW}W";

        HhKpiFans.Text = $"{h.Fan1Rpm} / {h.Fan2Rpm}";
        HhKpiFansSub.Text = $"RPM • {(h.HardwareFanCurveEnabled ? $"EC Curve ({_app.Handheld.Settings.FanCurve.Preset})" : "Factory Auto")}";

        HhKpiSource.Text = h.OnAcPower ? "AC Power" : "On Battery";
        HhKpiSource.Foreground = BrushHex(h.OnAcPower ? "#22D3EE" : "#34D399");
        HhKpiEpp.Text = $"Limit {h.ChargeLimitPct}% • EPP {(string.IsNullOrEmpty(h.CpuEpp) ? "auto" : h.CpuEpp)}";

        _hhSyncingUi = true;
        try
        {
            if (!_hhSlidersInitialized && h.SupportsTdpControl)
            {
                _hhSlidersInitialized = true;
                SliderHhSpl.Value = Math.Clamp(h.SplW, SliderHhSpl.Minimum, SliderHhSpl.Maximum);
                SliderHhSppt.Value = Math.Clamp(h.SpptW, SliderHhSppt.Minimum, SliderHhSppt.Maximum);
                SliderHhFppt.Value = Math.Clamp(h.FpptW, SliderHhFppt.Minimum, SliderHhFppt.Maximum);
                LblHhSpl.Text = $"{SliderHhSpl.Value:F0} W";
                LblHhSppt.Text = $"{SliderHhSppt.Value:F0} W";
                LblHhFppt.Text = $"{SliderHhFppt.Value:F0} W";
            }

            ChkHhCpuBoost.IsChecked = h.CpuBoostEnabled;
            ChkHhSmt.IsChecked = h.SmtEnabled;
            ChkHhSmt.IsVisible = h.SmtSupported;
            ChkHhMcuSave.IsChecked = h.McuPowersave;
            ChkHhMcuSave.IsVisible = h.SupportsMcuPowersave;
            ChkHhBootSound.IsChecked = h.BootSound;
            ChkHhBootSound.IsVisible = h.SupportsBootSound;
            ChkHhTdpGuard.IsChecked = _app.Handheld.Settings.TdpGuard;
            ChkHhAutoTdp.IsChecked = _app.Handheld.Settings.AutoTdp.Enabled;
            string daemonNote = h.DetectedPowerDaemons.Count > 0 ? $" • Daemons: {string.Join(", ", h.DetectedPowerDaemons)}" : "";
            TxtHhAutoTdpStatus.Text = h.TdpConflictDetected
                ? $"⚠ {h.TdpConflictDetail}"
                : $"AutoTDP ({_app.Handheld.Settings.AutoTdp.TargetFps} FPS, {_app.Handheld.Settings.AutoTdp.MinW}–{_app.Handheld.Settings.AutoTdp.MaxW}W): {h.AutoTdpStatus}{daemonNote}";
            LblHhGpuClock.Text = h.GpuClockMode == "manual" && h.GpuClockLockedMaxMhz > 0
                ? $"Pinned {h.GpuClockLockedMaxMhz} MHz"
                : $"Auto (Slider {SliderHhGpuClock.Value:F0} MHz)";

            HighlightButtonPill(BtnEppPower, h.CpuEpp == "power", "#34D399");
            HighlightButtonPill(BtnEppBalPower, h.CpuEpp == "balance_power", "#34D399");
            HighlightButtonPill(BtnEppBalPerf, h.CpuEpp == "balance_performance", "#34D399");
            HighlightButtonPill(BtnEppPerf, h.CpuEpp == "performance", "#34D399");

            HighlightButtonPill(BtnHhCare60, h.ChargeLimitPct <= 65, "#22D3EE");
            HighlightButtonPill(BtnHhCare80, h.ChargeLimitPct > 65 && h.ChargeLimitPct <= 85, "#22D3EE");
            HighlightButtonPill(BtnHhCare90, h.ChargeLimitPct > 85 && h.ChargeLimitPct <= 95, "#22D3EE");
            HighlightButtonPill(BtnHhCare100, h.ChargeLimitPct > 95, "#22D3EE");

            string activeFanPreset = h.HardwareFanCurveEnabled ? _app.Handheld.Settings.FanCurve.Preset : "auto";
            HighlightButtonPill(BtnHhFanAuto, activeFanPreset == "auto", "#C4B5FD");
            HighlightButtonPill(BtnHhFanWhisper, activeFanPreset == "whisper", "#C4B5FD");
            HighlightButtonPill(BtnHhFanBalanced, activeFanPreset == "balanced", "#C4B5FD");
            HighlightButtonPill(BtnHhFanCool, activeFanPreset == "cool", "#C4B5FD");
            HighlightButtonPill(BtnHhFanMax, activeFanPreset == "max", "#C4B5FD");
            TxtHhFanCurveStatus.Text = h.SupportsHardwareFanCurve
                ? $"{h.Fan1Label} {h.Fan1Rpm} RPM • {h.Fan2Label} {h.Fan2Rpm} RPM • {(h.HardwareFanCurveEnabled ? $"EC {activeFanPreset}" : "Factory EC Auto")}"
                : "asus_custom_fan_curve not exposed on this device";
        }
        finally { _hhSyncingUi = false; }

        RenderHandheldFanCurveGraph(h, gpu);
        RefreshHandheldEfficiencyUi();
    }

    private void RenderHandheldFanCurveGraph(HandheldTelemetrySnapshot h, LinuxTelemetrySnapshot gpu)
    {
        double w = HhFanCurveCanvas.Bounds.Width;
        double ht = HhFanCurveCanvas.Bounds.Height;
        if (w < 20 || ht < 20) return;

        var pts = h.ActiveFan1Curve.Count >= 2 ? h.ActiveFan1Curve : _app.Handheld.Settings.FanCurve.Fan1Points;
        if (pts.Count < 2) return;

        var poly = new Points();
        foreach (var p in pts)
        {
            double x = Math.Clamp((p.TempC - 30.0) / 65.0, 0, 1) * w;
            double y = (1.0 - Math.Clamp(p.Pct / 100.0, 0, 1)) * ht;
            poly.Add(new Point(x, y));
        }
        HhFanCurveLine.Points = poly;

        int temp = (int)Math.Round(Math.Max(gpu.TempC, gpu.CpuTempC));
        if (temp >= 25)
        {
            double dx = Math.Clamp((temp - 30.0) / 65.0, 0, 1) * w;
            var near = pts.OrderBy(p => Math.Abs(p.TempC - temp)).First();
            double dy = (1.0 - Math.Clamp(near.Pct / 100.0, 0, 1)) * ht;
            Canvas.SetLeft(HhFanLiveDot, Math.Clamp(dx - 4.5, 0, w - 9));
            Canvas.SetTop(HhFanLiveDot, Math.Clamp(dy - 4.5, 0, ht - 9));
            HhFanLiveDot.IsVisible = true;
        }
    }

    private void RefreshHandheldEfficiencyUi()
    {
        var a = _app.Handheld.SlotA;
        var b = _app.Handheld.SlotB;
        string? rec = _app.Handheld.ActiveRecordingSlot;
        BtnHhCapStop.IsVisible = rec != null;
        TxtHhSlotA.Text = a == null || a.Samples == 0
            ? "Slot A: Not recorded"
            : $"Slot A ({a.Label}{(rec == "A" ? " • REC" : "")}): {a.AvgSystemW:F1}W total ({a.AvgApuW:F1}W APU) • {a.AvgCpuTempC:F0}°C • ~{a.EstBatteryMinutes / 60}h {a.EstBatteryMinutes % 60:D2}m ({a.Samples}s)";
        TxtHhSlotB.Text = b == null || b.Samples == 0
            ? "Slot B: Not recorded"
            : $"Slot B ({b.Label}{(rec == "B" ? " • REC" : "")}): {b.AvgSystemW:F1}W total ({b.AvgApuW:F1}W APU) • {b.AvgCpuTempC:F0}°C • ~{b.EstBatteryMinutes / 60}h {b.EstBatteryMinutes % 60:D2}m ({b.Samples}s)";
        TxtHhDiffSummary.Text = _app.Handheld.GetEfficiencyDiffSummary();
    }

    private static void HighlightButtonPill(Button btn, bool active, string accentHex)
    {
        btn.BorderBrush = BrushHex(active ? accentHex : "#1E2B42");
        btn.Background = BrushHex(active ? "#12243A" : "#0F1625");
        btn.Foreground = BrushHex(active ? accentHex : "#CBD5E1");
    }

    private void HhTdpSlider_Changed(object? s, RangeBaseValueChangedEventArgs e)
    {
        if (_hhSyncingUi) return;
        _hhSyncingUi = true;
        try
        {
            int spl = (int)Math.Round(SliderHhSpl.Value);
            int sppt = Math.Max(spl, (int)Math.Round(SliderHhSppt.Value));
            int fppt = Math.Max(sppt, (int)Math.Round(SliderHhFppt.Value));
            if (SliderHhSppt.Value < sppt) SliderHhSppt.Value = Math.Clamp(sppt, SliderHhSppt.Minimum, SliderHhSppt.Maximum);
            if (SliderHhFppt.Value < fppt) SliderHhFppt.Value = Math.Clamp(fppt, SliderHhFppt.Minimum, SliderHhFppt.Maximum);
            LblHhSpl.Text = $"{spl} W";
            LblHhSppt.Text = $"{(int)Math.Round(SliderHhSppt.Value)} W";
            LblHhFppt.Text = $"{(int)Math.Round(SliderHhFppt.Value)} W";
        }
        finally { _hhSyncingUi = false; }
    }

    private void BtnHhApplyTdp_Click(object? s, RoutedEventArgs e)
    {
        int spl = (int)Math.Round(SliderHhSpl.Value);
        int sppt = Math.Max(spl, (int)Math.Round(SliderHhSppt.Value));
        int fppt = Math.Max(sppt, (int)Math.Round(SliderHhFppt.Value));
        var r = _app.Handheld.SetTdp(spl, sppt, fppt);
        ShowToast(r.Message, !r.Ok);
        _latestHh = _app.Handheld.Poll();
        RefreshHandheldTab(_latestHh, _latest);
    }

    private void ChkHhAcAuto_Changed(object? s, RoutedEventArgs e)
    {
        if (_hhSyncingUi) return;
        _app.Handheld.Settings.AcAutoSwitch = ChkHhAcAuto.IsChecked == true;
        _app.Handheld.SaveSettings();
        ShowToast(_app.Handheld.Settings.AcAutoSwitch ? "AC/Battery auto-switching enabled." : "AC/Battery auto-switching disabled.");
    }

    private void ChkHhCpuBoost_Changed(object? s, RoutedEventArgs e)
    {
        if (_hhSyncingUi) return;
        var r = _app.Handheld.SetCpuBoost(ChkHhCpuBoost.IsChecked == true);
        ShowToast(r.Message, !r.Ok);
    }

    private void ChkHhSmt_Changed(object? s, RoutedEventArgs e)
    {
        if (_hhSyncingUi) return;
        var r = _app.Handheld.SetCpuSmt(ChkHhSmt.IsChecked == true);
        ShowToast(r.Message, !r.Ok);
    }

    private void BtnHhEpp_Click(object? s, RoutedEventArgs e)
    {
        if (s is Button b && b.Tag is string epp)
        {
            var r = _app.Handheld.SetCpuEpp(epp);
            ShowToast(r.Message, !r.Ok);
            _latestHh = _app.Handheld.Poll();
            RefreshHandheldTab(_latestHh, _latest);
        }
    }

    private void HhGpuClockSlider_Changed(object? s, RangeBaseValueChangedEventArgs e)
    {
        if (_hhSyncingUi) return;
        LblHhGpuClock.Text = $"Target {SliderHhGpuClock.Value:F0} MHz";
    }

    private void BtnHhPinGpuClock_Click(object? s, RoutedEventArgs e)
    {
        int clk = (int)Math.Round(SliderHhGpuClock.Value);
        var r = _app.Handheld.SetGpuClockRange(clk, clk);
        ShowToast(r.Message, !r.Ok);
        _latestHh = _app.Handheld.Poll();
        RefreshHandheldTab(_latestHh, _latest);
    }

    private void BtnHhAutoGpuClock_Click(object? s, RoutedEventArgs e)
    {
        var r = _app.Handheld.SetGpuClockRange(0, 0);
        ShowToast(r.Message, !r.Ok);
        _latestHh = _app.Handheld.Poll();
        RefreshHandheldTab(_latestHh, _latest);
    }

    private void BtnHhFanPreset_Click(object? s, RoutedEventArgs e)
    {
        if (s is Button b && b.Tag is string preset)
        {
            var r = _app.Handheld.ApplyHardwareFanPreset(preset);
            ShowToast(r.Message, !r.Ok);
            _latestHh = _app.Handheld.Poll();
            RefreshHandheldTab(_latestHh, _latest);
        }
    }

    private void BtnHhChargeLimit_Click(object? s, RoutedEventArgs e)
    {
        if (s is Button b && b.Tag is string tag && int.TryParse(tag, out int lim))
        {
            var r = _app.Handheld.SetChargeLimit(lim);
            ShowToast(r.Message, !r.Ok);
            _latestHh = _app.Handheld.Poll();
            RefreshHandheldTab(_latestHh, _latest);
        }
    }

    private void ChkHhMcuSave_Changed(object? s, RoutedEventArgs e)
    {
        if (_hhSyncingUi) return;
        var r = _app.Handheld.SetMcuPowersave(ChkHhMcuSave.IsChecked == true);
        ShowToast(r.Message, !r.Ok);
    }

    private void ChkHhBootSound_Changed(object? s, RoutedEventArgs e)
    {
        if (_hhSyncingUi) return;
        var r = _app.Handheld.SetBootSound(ChkHhBootSound.IsChecked == true);
        ShowToast(r.Message, !r.Ok);
    }

    private void ChkHhTdpGuard_Changed(object? s, RoutedEventArgs e)
    {
        if (_hhSyncingUi) return;
        _app.Handheld.Settings.TdpGuard = ChkHhTdpGuard.IsChecked == true;
        _app.Handheld.SaveSettings();
        ShowToast(_app.Handheld.Settings.TdpGuard ? "TDP Guard ON — blocking PowerStation/Steam TDP overwrites." : "TDP Guard OFF (warn-only).");
    }

    private void ChkHhAutoTdp_Changed(object? s, RoutedEventArgs e)
    {
        if (_hhSyncingUi) return;
        _app.Handheld.Settings.AutoTdp.Enabled = ChkHhAutoTdp.IsChecked == true;
        _app.Handheld.SaveSettings();
        ShowToast(_app.Handheld.Settings.AutoTdp.Enabled ? $"AutoTDP ON ({_app.Handheld.Settings.AutoTdp.TargetFps} FPS, {_app.Handheld.Settings.AutoTdp.MinW}–{_app.Handheld.Settings.AutoTdp.MaxW}W)." : "AutoTDP OFF.");
    }

    private void BtnHhFactoryAuto_Click(object? s, RoutedEventArgs e)
    {
        var r1 = _app.Handheld.RestoreHardwareFanAuto();
        var r2 = _app.Handheld.SetGpuClockRange(0, 0);
        var r3 = _app.Handheld.ApplyPreset("balanced");
        ShowToast(r3.Ok ? "Restored Balanced TDP, Dynamic GPU Clocks & Factory EC Auto Fans." : r3.Message, !r3.Ok);
        _latestHh = _app.Handheld.Poll();
        _hhSlidersInitialized = false;
        RefreshHandheldTab(_latestHh, _latest);
    }

    private void BtnHhCapA_Click(object? s, RoutedEventArgs e)
    {
        _app.Handheld.StartEfficiencyRecording("A", $"{_latestHh.SplW}W", _latestHh.SplW);
        ShowToast($"Recording Slot A ({_latestHh.SplW}W) — play or idle for a few seconds, then capture Slot B.");
        RefreshHandheldEfficiencyUi();
    }

    private void BtnHhCapB_Click(object? s, RoutedEventArgs e)
    {
        _app.Handheld.StartEfficiencyRecording("B", $"{_latestHh.SplW}W", _latestHh.SplW);
        ShowToast($"Recording Slot B ({_latestHh.SplW}W) — comparing live against Slot A.");
        RefreshHandheldEfficiencyUi();
    }

    private void BtnHhCapStop_Click(object? s, RoutedEventArgs e)
    {
        _app.Handheld.StopEfficiencyRecording();
        ShowToast("Stopped efficiency capture.");
        RefreshHandheldEfficiencyUi();
    }
}
