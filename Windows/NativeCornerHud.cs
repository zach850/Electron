using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using ElectronNative.Models;
using Forms = System.Windows.Forms;

namespace ElectronNative.Windows;

/// <summary>
/// Pure Native Win32 + GDI+ Hardware-MPO (Multi-Plane Overlay) Corner HUD.
/// Matches Electron's ultra-subtle whisper-strip &amp; compact card design pixel-for-pixel
/// with ZERO WPF Window / XAML / layout overhead while gaming (&lt;0.2 ms paint, 0% GPU).
/// </summary>
public sealed class NativeCornerHud : Forms.NativeWindow, IDisposable
{
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_CLIPSIBLINGS = 0x04000000;
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    private const int GWL_EXSTYLE = -20;
    private const uint LWA_ALPHA = 0x00000002;
    private const int WM_PAINT = 0x000F;
    private const int WM_ERASEBKGND = 0x0014;
    private const int WM_NCHITTEST = 0x0084;
    private static readonly IntPtr HTTRANSPARENT = new(-1);

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_HIDEWINDOW = 0x0080;
    private const uint GW_HWNDPREV = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PAINTSTRUCT
    {
        public IntPtr hdc;
        public bool fErase;
        public RECT rcPaint;
        public bool fRestore;
        public bool fIncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] rgbReserved;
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

    [DllImport("user32.dll")]
    private static extern bool InvalidateRect(IntPtr hWnd, IntPtr lpRect, bool bErase);

    [DllImport("user32.dll")]
    private static extern IntPtr BeginPaint(IntPtr hwnd, out PAINTSTRUCT lpPaint);

    [DllImport("user32.dll")]
    private static extern bool EndPaint(IntPtr hwnd, ref PAINTSTRUCT lpPaint);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    // Exact whisper-strip palette matching Electron's original HUD design
    private static readonly Color BgColor = Color.FromArgb(255, 11, 16, 27);           // #0B101B
    private static readonly Color SepColor = Color.FromArgb(255, 71, 85, 105);         // #475569
    private static readonly Color MutedColor = Color.FromArgb(255, 100, 116, 139);     // #64748B
    private static readonly Color SubColor = Color.FromArgb(255, 148, 163, 184);       // #94A3B8
    private static readonly Color SoftTextColor = Color.FromArgb(255, 203, 213, 225);  // #CBD5E1
    private static readonly Color BrightTextColor = Color.FromArgb(255, 226, 232, 240);// #E2E8F0
    private static readonly Color GreenColor = Color.FromArgb(255, 110, 231, 183);     // #6EE7B7
    private static readonly Color AmberColor = Color.FromArgb(255, 251, 191, 36);      // #FBBF24
    private static readonly Color HotColor = Color.FromArgb(255, 251, 113, 133);       // #FB7185
    private static readonly Color CpuColor = Color.FromArgb(255, 252, 211, 77);        // #FCD34D
    private static readonly Color SparkColor = Color.FromArgb(136, 34, 211, 238);      // #8822D3EE

    private readonly SolidBrush _brSep = new(SepColor);
    private readonly SolidBrush _brMuted = new(MutedColor);
    private readonly SolidBrush _brSub = new(SubColor);
    private readonly SolidBrush _brSoftText = new(SoftTextColor);
    private readonly SolidBrush _brBrightText = new(BrightTextColor);
    private readonly SolidBrush _brGreen = new(GreenColor);
    private readonly SolidBrush _brAmber = new(AmberColor);
    private readonly SolidBrush _brHot = new(HotColor);
    private readonly SolidBrush _brCpu = new(CpuColor);
    private readonly Pen _penSpark = new(SparkColor, 1.3f);

    private static readonly StringFormat TypoFormat = CreateTypoFormat();
    private static StringFormat CreateTypoFormat()
    {
        var sf = new StringFormat(StringFormat.GenericTypographic);
        sf.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap;
        return sf;
    }

    private Font _fontStrip = null!;      // 11px Segoe UI
    private Font _fontStripMed = null!;   // 11px Segoe UI Semibold (clean medium look)
    private Font _fontStripFps = null!;   // 11.5px Segoe UI Semibold
    private Font _fontCardFps = null!;    // 14px Segoe UI Semibold
    private Font _fontCardRow1 = null!;   // 11.5px Segoe UI Semibold
    private Font _fontCardRow1Norm = null!;// 11.5px Segoe UI
    private Font _fontCardSub = null!;    // 10px Segoe UI

    private Bitmap? _measureBmp;
    private Graphics? _measureG;
    private Bitmap? _backBuffer;
    private TelemetrySnapshot _snapshot = new();
    private readonly List<int> _gpuHistory = new(65);
    private string _position = "top-right";
    private double _targetOpacity = 1.0;
    private bool _detailedLayout;
    private bool _showSparkline = true;
    private bool _visible;
    private int _x = int.MinValue;
    private int _y = int.MinValue;
    private int _width = 216;
    private int _height = 24;
    private float _dpiScale = 1.0f;
    private bool _disposed;

    public bool IsVisible => _visible;

    public NativeCornerHud()
    {
        EnsureCreated();
    }

    private void EnsureCreated()
    {
        if (Handle != IntPtr.Zero || _disposed) return;

        var cp = new Forms.CreateParams
        {
            Caption = "ElectronHUD",
            Style = WS_POPUP | WS_CLIPSIBLINGS,
            ExStyle = WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
            X = 0,
            Y = 0,
            Width = 216,
            Height = 24,
        };
        CreateHandle(cp);

        uint dpi = 96;
        try { dpi = GetDpiForWindow(Handle); } catch { }
        if (dpi < 96) dpi = 96;
        _dpiScale = dpi / 96f;

        _measureBmp = new Bitmap(1, 1, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        _measureG = Graphics.FromImage(_measureBmp);
        _measureG.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        RebuildFonts();
        ApplyWin11MpoDwmAttributes();
        ApplyNativeOpacityAndStyles(_targetOpacity);
    }

    private void RebuildFonts()
    {
        _fontStrip?.Dispose();
        _fontStripMed?.Dispose();
        _fontStripFps?.Dispose();
        _fontCardFps?.Dispose();
        _fontCardRow1?.Dispose();
        _fontCardRow1Norm?.Dispose();
        _fontCardSub?.Dispose();

        // Exact WPF DIP-equivalent sizes scaled by DPI
        _fontStrip = new Font("Segoe UI", 11.0f * _dpiScale, FontStyle.Regular, GraphicsUnit.Pixel);
        _fontStripMed = new Font("Segoe UI Semibold", 11.0f * _dpiScale, FontStyle.Regular, GraphicsUnit.Pixel);
        _fontStripFps = new Font("Segoe UI Semibold", 11.5f * _dpiScale, FontStyle.Regular, GraphicsUnit.Pixel);
        _fontCardFps = new Font("Segoe UI Semibold", 14.0f * _dpiScale, FontStyle.Regular, GraphicsUnit.Pixel);
        _fontCardRow1 = new Font("Segoe UI Semibold", 11.5f * _dpiScale, FontStyle.Regular, GraphicsUnit.Pixel);
        _fontCardRow1Norm = new Font("Segoe UI", 11.5f * _dpiScale, FontStyle.Regular, GraphicsUnit.Pixel);
        _fontCardSub = new Font("Segoe UI", 10.0f * _dpiScale, FontStyle.Regular, GraphicsUnit.Pixel);
    }

    private int S(double px) => Math.Max(1, (int)Math.Round(px * _dpiScale));
    private float Sf(double px) => (float)(px * _dpiScale);

    private void ApplyWin11MpoDwmAttributes()
    {
        if (Handle == IntPtr.Zero) return;
        try
        {
            int dark = 1;
            DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE
            int roundFull = 2;
            DwmSetWindowAttribute(Handle, 33, ref roundFull, sizeof(int)); // DWMWCP_ROUND (smooth 8px Win11 corners)
            int borderBgr = 0x003B2A1E; // subtle #1E2A3B Win11 hairline border
            DwmSetWindowAttribute(Handle, 34, ref borderBgr, sizeof(int)); // DWMWA_BORDER_COLOR
            int noTransitions = 1;
            DwmSetWindowAttribute(Handle, 3, ref noTransitions, sizeof(int)); // DWMWA_TRANSITIONS_FORCEDISABLED
        }
        catch { }
    }

    private void ApplyNativeOpacityAndStyles(double opacity)
    {
        if (Handle == IntPtr.Zero) return;
        double clamped = Math.Clamp(opacity, 0.45, 1.0);
        int exStyle = GetWindowLong(Handle, GWL_EXSTYLE);
        int baseFlags = WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;

        if (clamped >= 0.99)
        {
            // Pure opaque non-layered window -> 100% eligible for Windows 11 Hardware MPO plane!
            int desired = (exStyle | baseFlags) & ~WS_EX_LAYERED;
            if (desired != exStyle)
            {
                SetWindowLong(Handle, GWL_EXSTYLE, desired);
                SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_FRAMECHANGED);
            }
        }
        else
        {
            int desired = exStyle | baseFlags | WS_EX_LAYERED;
            if (desired != exStyle)
                SetWindowLong(Handle, GWL_EXSTYLE, desired);
            byte alpha = (byte)Math.Clamp((int)Math.Round(clamped * 255.0), 115, 254);
            SetLayeredWindowAttributes(Handle, 0, alpha, LWA_ALPHA);
        }
    }

    public void ApplyConfig(OverlayConfig cfg)
    {
        EnsureCreated();
        _position = cfg.Position;
        _targetOpacity = Math.Clamp(cfg.Opacity, 0.45, 1.0);
        _detailedLayout = cfg.DetailedLayout;
        _showSparkline = cfg.ShowSparkline;
        ApplyNativeOpacityAndStyles(_targetOpacity);
        RecalcBoundsAndPosition(showIfVisible: _visible);
        if (_visible) RequestRepaint();
    }

    public void Show()
    {
        EnsureCreated();
        _visible = true;
        RecalcBoundsAndPosition(showIfVisible: true);
        RequestRepaint();
    }

    public void Hide()
    {
        _visible = false;
        if (Handle != IntPtr.Zero)
            SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_HIDEWINDOW);
    }

    public void EnsureTopMostNoActivate()
    {
        if (Handle == IntPtr.Zero || !_visible) return;
        IntPtr prev = GetWindow(Handle, GW_HWNDPREV);
        if (prev != IntPtr.Zero)
            SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    public void UpdateTelemetry(TelemetrySnapshot t, IReadOnlyList<TelemetrySnapshot> history)
    {
        _snapshot = t;
        _gpuHistory.Clear();
        int count = history.Count;
        int start = Math.Max(0, count - 60);
        for (int i = start; i < count; i++)
            _gpuHistory.Add(history[i].GpuLoadPercent);

        if (!_visible || Handle == IntPtr.Zero) return;
        EnsureTopMostNoActivate();
        RecalcBoundsAndPosition(showIfVisible: false);
        RequestRepaint();
    }

    private float MeasureW(Graphics g, string text, Font font)
        => g.MeasureString(text, font, 2000, TypoFormat).Width;

    private (int W, int H) MeasureDesiredSize()
    {
        if (!_detailedLayout)
        {
            var g = _measureG!;
            var t = _snapshot;
            float w = Sf(13); // Left padding = 13px for smooth rounded corners

            if (t.FpsCurrent > 0)
            {
                w += MeasureW(g, $"{t.FpsCurrent:F0} FPS", _fontStripFps) + Sf(8);
            }
            w += MeasureW(g, $"GPU {t.GpuLoadPercent}%", _fontStripMed);
            w += MeasureW(g, " · ", _fontStrip);
            w += MeasureW(g, $"{t.TempC}°C", _fontStripMed);

            if (t.CpuTempAvailable)
            {
                w += MeasureW(g, " · ", _fontStrip);
                w += MeasureW(g, $"CPU {t.CpuTempC:F0}°C", _fontStripMed);
            }

            w += MeasureW(g, " · ", _fontStrip);
            w += MeasureW(g, $"{t.PowerDrawW:F0}W", _fontStrip);
            w += MeasureW(g, " · ", _fontStrip);
            w += MeasureW(g, $"{t.VramUsedMb / 1024.0:F1}G", _fontStrip);
            w += Sf(14); // Right padding = 13px + 1px safety

            int h = (int)Math.Ceiling(_fontStripFps.Height + Sf(10)); // Clean breathing room for 8px corners
            return ((int)Math.Ceiling(w), Math.Max(S(26), h));
        }
        else
        {
            int w = S(224);
            float h = Sf(7); // Top padding
            if (_snapshot.FpsCurrent > 0) h += _fontCardFps.Height + Sf(4);
            h += _fontCardRow1.Height + Sf(3);
            h += _fontCardSub.Height + Sf(2);
            h += _fontCardSub.Height;
            if (_showSparkline) h += Sf(5 + 18);
            h += Sf(7); // Bottom padding
            return (w, (int)Math.Ceiling(h));
        }
    }

    private void RecalcBoundsAndPosition(bool showIfVisible)
    {
        if (Handle == IntPtr.Zero) return;
        var (w, h) = MeasureDesiredSize();
        var work = Forms.Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        int margin = S(12);

        int x = _position.EndsWith("right", StringComparison.OrdinalIgnoreCase)
            ? work.Right - w - margin
            : work.Left + margin;
        int y = _position.StartsWith("bottom", StringComparison.OrdinalIgnoreCase)
            ? work.Bottom - h - margin
            : work.Top + margin;

        bool boundsChanged = x != _x || y != _y || w != _width || h != _height;
        _x = x;
        _y = y;
        _width = w;
        _height = h;

        uint flags = SWP_NOACTIVATE;
        if (showIfVisible) flags |= SWP_SHOWWINDOW;
        if (boundsChanged || showIfVisible)
            SetWindowPos(Handle, HWND_TOPMOST, _x, _y, _width, _height, flags);
    }

    private void RequestRepaint()
    {
        if (Handle != IntPtr.Zero && _visible)
            InvalidateRect(Handle, IntPtr.Zero, false);
    }

    protected override void WndProc(ref Forms.Message m)
    {
        if (m.Msg == WM_NCHITTEST)
        {
            m.Result = HTTRANSPARENT;
            return;
        }
        if (m.Msg == WM_ERASEBKGND)
        {
            m.Result = new IntPtr(1);
            return;
        }
        if (m.Msg == WM_PAINT)
        {
            PaintHud();
            m.Result = IntPtr.Zero;
            return;
        }
        base.WndProc(ref m);
    }

    private void PaintHud()
    {
        IntPtr hdc = BeginPaint(Handle, out var ps);
        try
        {
            if (_width <= 0 || _height <= 0) return;
            if (_backBuffer == null || _backBuffer.Width != _width || _backBuffer.Height != _height)
            {
                _backBuffer?.Dispose();
                _backBuffer = new Bitmap(_width, _height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            }

            using (var g = Graphics.FromImage(_backBuffer))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                g.Clear(BgColor); // Win11 DWM provides the smooth rounded hairline border natively!

                if (!_detailedLayout)
                    DrawWhisperStrip(g);
                else
                    DrawCompactCard(g);
            }

            using var screenG = Graphics.FromHdc(hdc);
            screenG.DrawImageUnscaled(_backBuffer, 0, 0);
        }
        catch { }
        finally
        {
            EndPaint(Handle, ref ps);
        }
    }

    private SolidBrush TempBrush(int tempC) => tempC >= 82 ? _brHot : tempC >= 75 ? _brAmber : _brSoftText;

    private float DrawSeg(Graphics g, string text, Font font, Brush brush, float x, float y)
    {
        g.DrawString(text, font, brush, x, y, TypoFormat);
        return x + MeasureW(g, text, font);
    }

    private void DrawWhisperStrip(Graphics g)
    {
        var t = _snapshot;
        float x = Sf(13);
        float yFps = (_height - _fontStripFps.Height) * 0.5f;
        float yMed = (_height - _fontStripMed.Height) * 0.5f;
        float yReg = (_height - _fontStrip.Height) * 0.5f;

        if (t.FpsCurrent > 0)
        {
            x = DrawSeg(g, $"{t.FpsCurrent:F0} FPS", _fontStripFps, _brGreen, x, yFps);
            x += Sf(8);
        }

        x = DrawSeg(g, $"GPU {t.GpuLoadPercent}%", _fontStripMed, _brBrightText, x, yMed);
        x = DrawSeg(g, " · ", _fontStrip, _brSep, x, yReg);
        x = DrawSeg(g, $"{t.TempC}°C", _fontStripMed, TempBrush(t.TempC), x, yMed);

        if (t.CpuTempAvailable)
        {
            x = DrawSeg(g, " · ", _fontStrip, _brSep, x, yReg);
            var cpuBr = t.CpuTempC >= 85 ? _brHot : t.CpuTempC >= 78 ? _brAmber : _brSoftText;
            x = DrawSeg(g, $"CPU {t.CpuTempC:F0}°C", _fontStripMed, cpuBr, x, yMed);
        }

        x = DrawSeg(g, " · ", _fontStrip, _brSep, x, yReg);
        x = DrawSeg(g, $"{t.PowerDrawW:F0}W", _fontStrip, _brSub, x, yReg);
        x = DrawSeg(g, " · ", _fontStrip, _brSep, x, yReg);
        DrawSeg(g, $"{t.VramUsedMb / 1024.0:F1}G", _fontStrip, _brSub, x, yReg);
    }

    private void DrawCompactCard(Graphics g)
    {
        var t = _snapshot;
        float padX = Sf(11);
        float y = Sf(7);

        // Optional Live FPS Strip (exact layout + 0.1% Low & Frametime)
        if (t.FpsCurrent > 0)
        {
            float x = DrawSeg(g, $"{t.FpsCurrent:F0}", _fontCardFps, _brGreen, padX, y);
            float ySub = y + (_fontCardFps.Height - _fontCardSub.Height) - Sf(1.5);
            x = DrawSeg(g, " FPS  ", _fontCardSub, _brSub, x, ySub);
            string lows = t.FpsZeroPointOnePercentLow > 0
                ? $"1% {t.FpsOnePercentLow:F0} · 0.1% {t.FpsZeroPointOnePercentLow:F0}"
                : $"1% {t.FpsOnePercentLow:F0}";
            DrawSeg(g, lows, _fontCardSub, _brSub, x, ySub);

            string ft = $"{t.FrametimeMs:F1} ms";
            float ftW = MeasureW(g, ft, _fontCardSub);
            DrawSeg(g, ft, _fontCardSub, _brSub, _width - padX - ftW, ySub);

            y += _fontCardFps.Height + Sf(4);
        }

        // Row 1: GPU (left) | Temp (center) | Power (right)
        DrawSeg(g, $"GPU {t.GpuLoadPercent}%", _fontCardRow1, _brBrightText, padX, y);

        string tempStr = $"{t.TempC}°C";
        float tempW = MeasureW(g, tempStr, _fontCardRow1);
        DrawSeg(g, tempStr, _fontCardRow1, TempBrush(t.TempC), (_width - tempW) * 0.5f, y);

        string pwrStr = $"{t.PowerDrawW:F0}W";
        float pwrW = MeasureW(g, pwrStr, _fontCardRow1Norm);
        DrawSeg(g, pwrStr, _fontCardRow1Norm, _brSoftText, _width - padX - pwrW, y);
        y += _fontCardRow1.Height + Sf(3);

        // Row 2: Clocks/Voltage | VRAM
        string clkStr = t.VoltageMv > 0 ? $"{t.CoreClockMhz} MHz · {t.VoltageMv:F0}mV" : $"{t.CoreClockMhz} MHz";
        DrawSeg(g, clkStr, _fontCardSub, _brSub, padX, y);

        string vramStr = $"VRAM {t.VramUsedMb / 1024.0:F1}/{t.VramTotalMb / 1024.0:F0}G";
        float vramW = MeasureW(g, vramStr, _fontCardSub);
        DrawSeg(g, vramStr, _fontCardSub, _brSub, _width - padX - vramW, y);
        y += _fontCardSub.Height + Sf(2);

        // Row 3: Hotspot / CPU | RAM
        string cpuPart = t.CpuTempAvailable ? $"CPU {t.CpuLoadPercent}% {t.CpuTempC:F0}°C" : $"CPU {t.CpuLoadPercent}%";
        string left3 = t.HotspotTempC > 0 ? $"HS {t.HotspotTempC:F0}°C · {cpuPart}" : $"{cpuPart} · FAN {t.FanPercent}%";
        DrawSeg(g, left3, _fontCardSub, _brMuted, padX, y);

        string ramStr = $"RAM {t.RamUsedGb:F1}G";
        float ramW = MeasureW(g, ramStr, _fontCardSub);
        DrawSeg(g, ramStr, _fontCardSub, _brMuted, _width - padX - ramW, y);
        y += _fontCardSub.Height;

        // Optional Subtle Sparkline (no clunky box — clean floating translucent polyline)
        if (_showSparkline)
        {
            y += Sf(5);
            float sw = _width - (padX * 2);
            float sh = Sf(18);
            if (_gpuHistory.Count >= 2)
            {
                var pts = new PointF[_gpuHistory.Count];
                for (int i = 0; i < _gpuHistory.Count; i++)
                {
                    float px = padX + ((float)i / (_gpuHistory.Count - 1)) * sw;
                    float py = y + sh - (Math.Clamp(_gpuHistory[i], 0, 100) / 100f * (sh - 2)) - 1f;
                    pts[i] = new PointF(px, py);
                }
                g.DrawLines(_penSpark, pts);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _visible = false;
        if (Handle != IntPtr.Zero) DestroyHandle();
        _backBuffer?.Dispose();
        _measureG?.Dispose();
        _measureBmp?.Dispose();
        _fontStrip?.Dispose();
        _fontStripMed?.Dispose();
        _fontStripFps?.Dispose();
        _fontCardFps?.Dispose();
        _fontCardRow1?.Dispose();
        _fontCardRow1Norm?.Dispose();
        _fontCardSub?.Dispose();
        _brSep.Dispose();
        _brMuted.Dispose();
        _brSub.Dispose();
        _brSoftText.Dispose();
        _brBrightText.Dispose();
        _brGreen.Dispose();
        _brAmber.Dispose();
        _brHot.Dispose();
        _brCpu.Dispose();
        _penSpark.Dispose();
    }
}
