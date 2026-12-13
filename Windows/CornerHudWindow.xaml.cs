using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using ElectronNative.Models;

namespace ElectronNative.Windows;

/// <summary>
/// True Hardware-MPO (Multi-Plane Overlay) Corner HUD:
/// - Does NOT use WPF AllowsTransparency="True" (no per-pixel UpdateLayeredWindow software alpha blitting!).
/// - Uses Win11 native DWM rounded corners + WM_NCHITTEST click-through so Windows 11 can composite it
///   as a hardware MPO plane while keeping DX12 Independent Flip / DirectFlip active (0 FPS loss!).
/// - At 100% opacity, removes WS_EX_LAYERED completely for pure opaque MPO scanout; below 100%, uses
///   lightweight hardware constant-alpha SetLayeredWindowAttributes (LWA_ALPHA).
/// </summary>
public partial class CornerHudWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const uint LWA_ALPHA = 0x00000002;
    private const int WM_NCHITTEST = 0x0084;
    private static readonly IntPtr HTTRANSPARENT = new(-1);

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint GW_HWNDPREV = 3;

    // Pre-allocated frozen brushes -> 0 heap allocations per telemetry tick!
    private static readonly SolidColorBrush BrushFpsGreen = CreateFrozen(110, 231, 183);
    private static readonly SolidColorBrush BrushTempNormal = CreateFrozen(203, 213, 225);
    private static readonly SolidColorBrush BrushTempWarm = CreateFrozen(251, 191, 36);
    private static readonly SolidColorBrush BrushTempHot = CreateFrozen(251, 113, 133);
    private static readonly SolidColorBrush BrushCpuNormal = CreateFrozen(252, 211, 77);

    private static SolidColorBrush CreateFrozen(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private readonly App _app;
    private IntPtr _hwnd = IntPtr.Zero;
    private string _position = "top-right";
    private double _targetOpacity = 1.0;

    public CornerHudWindow(App app)
    {
        _app = app;
        InitializeComponent();
        SizeChanged += (_, _) => RepositionToCorner();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;

        // Native click-through without requiring WS_EX_LAYERED!
        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);

        ApplyWin11MpoDwmAttributes();
        ApplyNativeOpacityAndStyles(_targetOpacity);
        EnsureTopMostNoActivate();
    }

    private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_NCHITTEST)
        {
            handled = true;
            return HTTRANSPARENT;
        }
        return IntPtr.Zero;
    }

    private void ApplyWin11MpoDwmAttributes()
    {
        if (_hwnd == IntPtr.Zero) return;
        try
        {
            int dark = 1;
            DwmSetWindowAttribute(_hwnd, 20, ref dark, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE
            int roundSmall = 3;
            DwmSetWindowAttribute(_hwnd, 33, ref roundSmall, sizeof(int)); // DWMWA_WINDOW_CORNER_PREFERENCE = DWMWCP_ROUNDSMALL
            int borderBgr = 0x003B2A1E; // subtle #1E2A3B hairline border
            DwmSetWindowAttribute(_hwnd, 34, ref borderBgr, sizeof(int)); // DWMWA_BORDER_COLOR
            int noTransitions = 1;
            DwmSetWindowAttribute(_hwnd, 3, ref noTransitions, sizeof(int)); // DWMWA_TRANSITIONS_FORCEDISABLED
        }
        catch { }
    }

    private void ApplyNativeOpacityAndStyles(double opacity)
    {
        if (_hwnd == IntPtr.Zero) return;
        double clamped = Math.Clamp(opacity, 0.45, 1.0);
        int exStyle = GetWindowLong(_hwnd, GWL_EXSTYLE);
        int baseFlags = WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;

        if (clamped >= 0.99)
        {
            // Pure opaque non-layered window -> 100% eligible for Windows 11 Hardware MPO plane!
            int desired = (exStyle | baseFlags) & ~WS_EX_LAYERED;
            if (desired != exStyle)
            {
                SetWindowLong(_hwnd, GWL_EXSTYLE, desired);
                SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_FRAMECHANGED);
            }
        }
        else
        {
            // Hardware constant-alpha plane (LWA_ALPHA) — still vastly faster than WPF AllowsTransparency per-pixel alpha!
            int desired = exStyle | baseFlags | WS_EX_LAYERED;
            if (desired != exStyle)
                SetWindowLong(_hwnd, GWL_EXSTYLE, desired);
            byte alpha = (byte)Math.Clamp((int)Math.Round(clamped * 255.0), 115, 254);
            SetLayeredWindowAttributes(_hwnd, 0, alpha, LWA_ALPHA);
        }
    }

    /// <summary>
    /// Only re-asserts HWND_TOPMOST if another window actually pushed above the HUD!
    /// Avoids forcing DWM desktop re-composition every second (preserves DX12 DirectFlip FPS).
    /// </summary>
    public void EnsureTopMostNoActivate()
    {
        if (_hwnd == IntPtr.Zero || !IsVisible) return;
        IntPtr prev = GetWindow(_hwnd, GW_HWNDPREV);
        if (prev != IntPtr.Zero)
        {
            SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
    }

    public void ApplyConfig(OverlayConfig cfg)
    {
        _position = cfg.Position;
        _targetOpacity = Math.Clamp(cfg.Opacity, 0.45, 1.0);
        ApplyNativeOpacityAndStyles(_targetOpacity);
        MinimalBar.Visibility = cfg.DetailedLayout ? Visibility.Collapsed : Visibility.Visible;
        DetailedCard.Visibility = cfg.DetailedLayout ? Visibility.Visible : Visibility.Collapsed;
        SparkCanvas.Visibility = (cfg.DetailedLayout && cfg.ShowSparkline) ? Visibility.Visible : Visibility.Collapsed;
        RepositionToCorner();
    }

    private void RepositionToCorner()
    {
        var work = SystemParameters.WorkArea;
        const double margin = 12;
        double w = ActualWidth > 0 ? ActualWidth : 210;
        double h = ActualHeight > 0 ? ActualHeight : 28;

        Left = _position.EndsWith("right", StringComparison.OrdinalIgnoreCase)
            ? work.Right - w - margin
            : work.Left + margin;

        Top = _position.StartsWith("bottom", StringComparison.OrdinalIgnoreCase)
            ? work.Bottom - h - margin
            : work.Top + margin;
    }

    private static void SetTextIfChanged(System.Windows.Controls.TextBlock tb, string value)
    {
        if (!string.Equals(tb.Text, value, StringComparison.Ordinal))
            tb.Text = value;
    }

    public void UpdateTelemetry(TelemetrySnapshot t, IReadOnlyList<TelemetrySnapshot> history)
    {
        EnsureTopMostNoActivate();

        var tempBrush = t.TempC >= 82
            ? BrushTempHot
            : t.TempC >= 75
                ? BrushTempWarm
                : BrushTempNormal;

        // Ultra-subtle single-line strip (shows live FPS only when a real 3D game is rendering — cleanly hidden on desktop!)
        if (t.FpsCurrent > 0)
        {
            if (MinFps.Visibility != Visibility.Visible) MinFps.Visibility = Visibility.Visible;
            SetTextIfChanged(MinFps, $"{t.FpsCurrent:F0} FPS");
            if (!ReferenceEquals(MinFps.Foreground, BrushFpsGreen)) MinFps.Foreground = BrushFpsGreen;
        }
        else
        {
            if (MinFps.Visibility != Visibility.Collapsed) MinFps.Visibility = Visibility.Collapsed;
        }

        SetTextIfChanged(MinGpu, $"GPU {t.GpuLoadPercent}%");
        SetTextIfChanged(MinTemp, $"{t.TempC}°C");
        if (!ReferenceEquals(MinTemp.Foreground, tempBrush)) MinTemp.Foreground = tempBrush;

        if (t.CpuTempAvailable)
        {
            if (MinCpuSep.Visibility != Visibility.Visible) MinCpuSep.Visibility = Visibility.Visible;
            if (MinCpuTemp.Visibility != Visibility.Visible) MinCpuTemp.Visibility = Visibility.Visible;
            SetTextIfChanged(MinCpuTemp, $"CPU {t.CpuTempC:F0}°C");
            var cpuBrush = t.CpuTempC >= 85 ? BrushTempHot : BrushCpuNormal;
            if (!ReferenceEquals(MinCpuTemp.Foreground, cpuBrush)) MinCpuTemp.Foreground = cpuBrush;
        }
        else
        {
            if (MinCpuSep.Visibility != Visibility.Collapsed) MinCpuSep.Visibility = Visibility.Collapsed;
            if (MinCpuTemp.Visibility != Visibility.Collapsed) MinCpuTemp.Visibility = Visibility.Collapsed;
        }
        SetTextIfChanged(MinPower, $"{t.PowerDrawW:F0}W");
        SetTextIfChanged(MinVram, $"{t.VramUsedMb / 1024.0:F1}G");

        // Detailed optional card
        if (DetailedCard.Visibility != Visibility.Visible) return;

        SetTextIfChanged(TxtGpuLoad, $"GPU {t.GpuLoadPercent}%");
        SetTextIfChanged(TxtTemp, $"{t.TempC}°C");
        if (!ReferenceEquals(TxtTemp.Foreground, tempBrush)) TxtTemp.Foreground = tempBrush;
        SetTextIfChanged(TxtPower, $"{t.PowerDrawW:F0}W");

        SetTextIfChanged(TxtClocks, t.VoltageMv > 0
            ? $"{t.CoreClockMhz} MHz · {t.VoltageMv:F0}mV"
            : $"{t.CoreClockMhz} MHz");
        SetTextIfChanged(TxtVram, $"VRAM {t.VramUsedMb / 1024.0:F1}/{t.VramTotalMb / 1024.0:F0}G");
        string cpuPart = t.CpuTempAvailable ? $"CPU {t.CpuLoadPercent}% {t.CpuTempC:F0}°C" : $"CPU {t.CpuLoadPercent}%";
        SetTextIfChanged(TxtCpu, t.HotspotTempC > 0
            ? $"HS {t.HotspotTempC:F0}°C · {cpuPart}"
            : $"{cpuPart} · FAN {t.FanPercent}%");
        SetTextIfChanged(TxtRam, $"RAM {t.RamUsedGb:F1}G");

        if (t.FpsCurrent > 0)
        {
            if (FpsStrip.Visibility != Visibility.Visible) FpsStrip.Visibility = Visibility.Visible;
            SetTextIfChanged(TxtFps, $"{t.FpsCurrent:F0}");
            SetTextIfChanged(TxtOnePct, $"1% {t.FpsOnePercentLow:F0}");
            SetTextIfChanged(TxtFrametime, $"{t.FrametimeMs:F1} ms");
        }
        else
        {
            if (FpsStrip.Visibility != Visibility.Collapsed) FpsStrip.Visibility = Visibility.Collapsed;
        }

        if (SparkCanvas.Visibility == Visibility.Visible && history.Count >= 2)
        {
            var pts = new PointCollection(history.Count);
            double w = SparkCanvas.Width;
            double h = SparkCanvas.Height;
            for (int i = 0; i < history.Count; i++)
            {
                double x = (double)i / (history.Count - 1) * w;
                double y = h - (Math.Clamp(history[i].GpuLoadPercent, 0, 100) / 100.0 * (h - 2)) - 1;
                pts.Add(new Point(x, y));
            }
            SparkLine.Points = pts;
        }
    }
}
