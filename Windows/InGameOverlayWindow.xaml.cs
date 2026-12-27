using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using ElectronNative.Models;
using ElectronNative.Services;

namespace ElectronNative.Windows;

public partial class InGameOverlayWindow : Window
{
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_SHOWWINDOW = 0x0040;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    private readonly App _app;
    private readonly List<double> _recentFrametimes = new(128);
    public DateTime LastAutoHiddenUtc { get; private set; } = DateTime.MinValue;

    public InGameOverlayWindow(App app)
    {
        _app = app;
        InitializeComponent();

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Hide();
                _app.NotifyOverlayStateChanged();
                e.Handled = true;
            }
        };

        Deactivated += (_, _) =>
        {
            if (IsVisible)
            {
                LastAutoHiddenUtc = DateTime.UtcNow;
                Hide();
                _app.NotifyOverlayStateChanged();
            }
        };
    }

    public void ShowCentered()
    {
        var work = SystemParameters.WorkArea;
        Left = work.Left + (work.Width - Width) / 2;
        Top = work.Top + (work.Height - Height) / 2;
        Show();
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
        Activate();
        // Re-render graphs once WPF layout completes so ActualWidth/Height are exact on frame 1
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            if (IsVisible) UpdateTelemetry(_app.LatestTelemetry, _app.TelemetryHistory);
        });
    }

    public void UpdateTelemetry(TelemetrySnapshot t, IReadOnlyList<TelemetrySnapshot> history)
    {
        TxtGpuTitle.Text = _app.ActiveGame != null
            ? $"{_app.ActiveGame.Name}  •  {t.GpuName.Replace("NVIDIA GeForce ", "", StringComparison.OrdinalIgnoreCase)}"
            : t.GpuName;
        TxtSelfRam.Text = $" • Electron {t.SelfRamMb:F0} MB";
        BtnToggleHud.Content = _app.CornerHud.IsVisible ? "Hide Corner HUD" : "Show Corner HUD";

        ValGpuLoad.Text = $"{t.GpuLoadPercent}%";
        SubClock.Text = $"{t.CoreClockMhz} MHz • {t.PState}";
        ValTemp.Text = $"{t.TempC}°C";
        ValTemp.Foreground = t.TempC >= 82
            ? new SolidColorBrush(Color.FromRgb(251, 113, 133))
            : t.TempC >= 74
                ? new SolidColorBrush(Color.FromRgb(245, 158, 11))
                : new SolidColorBrush(Color.FromRgb(52, 211, 153));
        SubFan.Text = t.HotspotTempC > 0
            ? $"Hotspot {t.HotspotTempC:F0}°C • Fan {t.FanPercent}%"
            : $"Fan {t.FanPercent}% • {(_app.Nvml.FanCurve.Enabled ? "Custom Curve" : "Auto")}";
        ValPower.Text = $"{t.PowerDrawW:F0} W";
        SubPowerLim.Text = t.VoltageMv > 0
            ? $"{t.VoltageMv:F0} mV • Limit {t.PowerLimitW} W"
            : $"Limit {t.PowerLimitW} W (Max {t.PowerMaxW}W)";
        ValVram.Text = $"{t.VramUsedMb / 1024.0:F1} GB";
        SubVram.Text = $"of {t.VramTotalMb / 1024.0:F0} GB ({(t.VramTotalMb > 0 ? Math.Round(t.VramUsedMb * 100.0 / t.VramTotalMb) : 0)}%)";
        ValCpu.Text = t.CpuTempAvailable ? $"{t.CpuLoadPercent}% • {t.CpuTempC:F0}°C" : $"{t.CpuLoadPercent}%";
        ValCpu.Foreground = t.CpuTempAvailable && t.CpuTempC >= 85
            ? new SolidColorBrush(Color.FromRgb(251, 113, 133))
            : t.CpuTempAvailable && t.CpuTempC >= 78
                ? new SolidColorBrush(Color.FromRgb(245, 158, 11))
                : new SolidColorBrush(Color.FromRgb(226, 232, 240));
        SubRam.Text = $"RAM {t.RamUsedGb:F1} / {t.RamTotalGb:F0} GB";

        if (t.FpsCurrent > 0)
        {
            ValFps.Text = t.IsLsfgActive && t.FpsBaseCurrent > 0
                ? $"{t.FpsBaseCurrent:F0} → {t.FpsCurrent:F0} FPS"
                : $"{t.FpsCurrent:F0} FPS";
            string modeSuffix = !string.IsNullOrEmpty(t.PresentMode) ? $" • {t.PresentMode}" : "";
            string low01 = t.FpsZeroPointOnePercentLow > 0 ? $" • 0.1%: {t.FpsZeroPointOnePercentLow:F0}" : "";
            SubFps.Text = t.GpuBusyMs > 0.1
                ? $"1%: {t.FpsOnePercentLow:F0}{low01} • GPU {t.GpuBusyMs:F1}ms{modeSuffix}"
                : $"1%: {t.FpsOnePercentLow:F0}{low01} • {t.FrametimeMs:F1} ms{modeSuffix}";
        }
        else
        {
            ValFps.Text = "—";
            SubFps.Text = _app.FpsMonitor.IsBlockedByAntiCheat
                ? "Anti-cheat locked ETW — restart game w/ Electron open"
                : (_app.FpsMonitor.IsRunning ? "Waiting for 3D game..." : "Native ETW FPS paused (Overlay tab)");
        }

        // Live Game Optimizer / Bottleneck Doctor banner
        var plan = _app.GameOptimizer.BuildPlan(_app.ActiveGame, t, _app.OptimizationGoal);
        var topTip = plan.Tips.FirstOrDefault();
        TxtDiagTitle.Text = _app.ActiveGame != null
            ? $"{plan.BottleneckBadge} — {plan.LiveDiagnosis}"
            : NvmlService.Diagnose(t).First().Title;
        TxtDiagDetail.Text = topTip != null
            ? $"Tip ({plan.GoalLabel}): {topTip.Setting} → {topTip.Recommendation}"
            : NvmlService.Diagnose(t).First().Detail;

        string sev = _app.ActiveGame != null ? plan.BottleneckSeverity : NvmlService.Diagnose(t).First().Severity;
        if (sev == "critical")
        {
            TxtDiagBadge.Text = "● CRITICAL";
            TxtDiagBadge.Foreground = new SolidColorBrush(Color.FromRgb(251, 113, 133));
            BannerBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(90, 251, 113, 133));
        }
        else if (sev == "warn")
        {
            TxtDiagBadge.Text = "● ADVISORY";
            TxtDiagBadge.Foreground = new SolidColorBrush(Color.FromRgb(245, 158, 11));
            BannerBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(90, 245, 158, 11));
        }
        else
        {
            TxtDiagBadge.Text = $"● {plan.BottleneckBadge}";
            TxtDiagBadge.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
            BannerBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(80, 52, 211, 153));
        }

        LblGraphGpu.Text = $"{t.GpuLoadPercent}%";
        LblGraphTemp.Text = $"{t.TempC}°C";
        RenderGraph(GpuGraphCanvas, GpuGraphLine, history.Select(x => (double)x.GpuLoadPercent).ToList(), 0, 100);
        RenderGraph(TempGraphCanvas, TempGraphLine, history.Select(x => (double)x.TempC).ToList(), 25, 95);
        RenderFrametimeGraph(t);
        RenderOverlayProfileDiff();
        SyncOverlayProfileButtons();
    }

    private void RenderOverlayProfileDiff()
    {
        // Always scope the in-game Alt+E live diff strictly to the currently running game
        // (never display a previous game's diff while playing a different title!).
        string? liveGame = _app.ActiveGame?.Name;
        if (string.IsNullOrWhiteSpace(liveGame) && !string.IsNullOrWhiteSpace(_app.LatestTelemetry.ActivePresentProcess))
        {
            string proc = _app.LatestTelemetry.ActivePresentProcess;
            liveGame = proc.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? proc[..^4] : proc;
        }

        var (game, rows) = !string.IsNullOrWhiteSpace(liveGame)
            ? _app.ProfileDiff.GetComparison(gameName: liveGame)
            : _app.ProfileDiff.GetComparison();
        if (rows.Count < 2)
        {
            if (OvProfileDiffStrip.Visibility != Visibility.Collapsed)
                OvProfileDiffStrip.Visibility = Visibility.Collapsed;
            return;
        }

        OvProfileDiffStrip.Visibility = Visibility.Visible;
        TxtOvDiffTitle.Text = $"LIVE A/B DIFF — {game.ToUpperInvariant()}";
        OvProfileDiffRows.Children.Clear();

        foreach (var r in rows)
        {
            var dp = new System.Windows.Controls.DockPanel { Margin = new Thickness(0, 1, 0, 1) };
            var deltaTb = new System.Windows.Controls.TextBlock
            {
                Text = r.DeltaSummary,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Right,
                Foreground = new SolidColorBrush(r.IsBaseline
                    ? Color.FromRgb(148, 163, 184)
                    : (r.WattsDelta <= -10 || r.FpsDeltaPct >= 1.0 ? Color.FromRgb(52, 211, 153) : Color.FromRgb(34, 211, 238))),
            };
            System.Windows.Controls.DockPanel.SetDock(deltaTb, System.Windows.Controls.Dock.Right);
            dp.Children.Add(deltaTb);

            string lowStr = r.AvgZeroPointOnePct > 0
                ? $"1% {r.AvgOnePct:F0} · 0.1% {r.AvgZeroPointOnePct:F0}"
                : $"1% {r.AvgOnePct:F0}";
            dp.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = $"{r.ProfileLabel} ({r.SampleSeconds}s)   {r.AvgFps:F0} FPS ({lowStr})  •  {r.AvgWatts:F0}W  •  {r.AvgTempC:F0}°C",
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            OvProfileDiffRows.Children.Add(dp);
        }
    }

    private void RenderFrametimeGraph(TelemetrySnapshot t)
    {
        _app.FpsMonitor.CopyRecentFrametimes(_app.ActiveGame?.ExeName ?? t.ActivePresentProcess, _recentFrametimes, 120);
        if (_recentFrametimes.Count < 3)
        {
            LblGraphFt.Text = "Waiting for game...";
            FtGraphLine.Points = new PointCollection();
            return;
        }

        double maxObserved = _recentFrametimes.Max();
        double scaleMax = maxObserved <= 18.0 ? 25.0 : Math.Min(60.0, Math.Ceiling(maxObserved * 1.15));
        double h = FtGraphCanvas.ActualHeight > 10 ? FtGraphCanvas.ActualHeight : 72;
        double w = FtGraphCanvas.ActualWidth > 10 ? FtGraphCanvas.ActualWidth : 310;
        double ref16Y = h - (Math.Clamp(16.67 / scaleMax, 0, 1) * (h - 6)) - 3;
        FtRef16Line.X2 = w;
        FtRef16Line.Y1 = ref16Y;
        FtRef16Line.Y2 = ref16Y;

        LblGraphFt.Text = $"{t.FrametimeMs:F1} ms (peak {maxObserved:F1} ms)";
        RenderGraph(FtGraphCanvas, FtGraphLine, _recentFrametimes, 0, scaleMax);
    }

    private void SyncOverlayProfileButtons()
    {
        string g = NvmlService.NormalizeProfileId(_app.OptimizationGoal);
        BtnOvStock.BorderBrush = new SolidColorBrush(g == "stock" ? Color.FromRgb(226, 232, 240) : Color.FromRgb(35, 48, 71));
        BtnOvQuiet.BorderBrush = new SolidColorBrush(g == "quiet-uv" ? Color.FromRgb(56, 189, 248) : Color.FromRgb(35, 48, 71));
        BtnOvBalanced.BorderBrush = new SolidColorBrush(g == "balanced-uv" ? Color.FromRgb(52, 211, 153) : Color.FromRgb(35, 48, 71));
        BtnOvMax.BorderBrush = new SolidColorBrush(g == "max-power" ? Color.FromRgb(167, 139, 250) : Color.FromRgb(35, 48, 71));

        BtnOvStock.Content = "Stock";
        BtnOvQuiet.Content = "Quiet";
        BtnOvBalanced.Content = "Balanced";
        BtnOvMax.Content = "Max Power";
    }

    private static void RenderGraph(System.Windows.Controls.Canvas canvas, System.Windows.Shapes.Polyline line,
        IReadOnlyList<double> values, double minVal, double maxVal)
    {
        if (values.Count < 2) return;
        double w = canvas.ActualWidth > 10 ? canvas.ActualWidth : 310;
        double h = canvas.ActualHeight > 10 ? canvas.ActualHeight : 88;
        var pts = new PointCollection(values.Count);
        for (int i = 0; i < values.Count; i++)
        {
            double x = (double)i / (values.Count - 1) * w;
            double norm = Math.Clamp((values[i] - minVal) / Math.Max(1, maxVal - minVal), 0, 1);
            double y = h - norm * (h - 6) - 3;
            pts.Add(new Point(x, y));
        }
        line.Points = pts;
    }

    private void ApplyOverlayProfile(string profileId)
    {
        var res = _app.ApplyUnifiedProfile(profileId);
        SyncOverlayProfileButtons();
        TxtQuickStatus.Text = res.Message;
        TxtQuickStatus.Foreground = res.Ok
            ? new SolidColorBrush(Color.FromRgb(52, 211, 153))
            : new SolidColorBrush(Color.FromRgb(245, 158, 11));
    }

    private void BtnStock_Click(object sender, RoutedEventArgs e) => ApplyOverlayProfile("stock");
    private void BtnQuiet_Click(object sender, RoutedEventArgs e) => ApplyOverlayProfile("quiet-uv");
    private void BtnBalanced_Click(object sender, RoutedEventArgs e) => ApplyOverlayProfile("balanced-uv");
    private void BtnMax_Click(object sender, RoutedEventArgs e) => ApplyOverlayProfile("max-power");
    private void BtnToggleHud_Click(object sender, RoutedEventArgs e) => _app.ToggleCornerHud();
    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        _app.NotifyOverlayStateChanged();
    }
}
