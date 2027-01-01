using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using ElectronLinux.Models;

namespace ElectronLinux.Windows;

/// <summary>
/// Ultra-lightweight native Linux Desktop Floating Mini-HUD (borderless, transparent, always-on-top, draggable).
/// Fed directly from MainWindow's existing 1-second telemetry poll (0% extra sensor reads).
/// </summary>
public sealed class LinuxMiniHudWindow : Window
{
    private readonly Border _shell;
    private readonly StackPanel _compactRow;
    private readonly StackPanel _expandedCol;

    // Compact 1-line elements
    private readonly TextBlock _cPower;
    private readonly TextBlock _cSep1;
    private readonly TextBlock _cGpu;
    private readonly TextBlock _cSep2;
    private readonly TextBlock _cCpu;
    private readonly TextBlock _cBat;
    private readonly TextBlock _cFans;

    // Expanded multi-row elements
    private readonly TextBlock _eHeader;
    private readonly TextBlock _eGpuRow;
    private readonly TextBlock _eCpuRow;
    private readonly TextBlock _eBatRow;
    private readonly TextBlock _eFanRow;

    private string _corner = "top-right";
    private string _layout = "bar"; // "bar" | "stack" | "card"
    private double _fontSize = 11.5;
    private bool _showGpu = true;
    private bool _showPower = true;
    private bool _showCpu = true;
    private bool _showVram = true;
    private bool _showProfile;
    private bool _showBattery = true;
    private bool _showFans = true;
    private string _activeProfileLabel = "Stock";
    private bool _lsfgActive;
    private int _lsfgMultiplier = 1;
    private bool _userDragged;

    public LinuxMiniHudWindow()
    {
        Title = "Electron Mini-HUD";
        SystemDecorations = SystemDecorations.None;
        Topmost = true;
        ShowInTaskbar = false;
        CanResize = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        Background = Brushes.Transparent;
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };

        _cPower = MakeVal("0.0W", "#22D3EE", true);
        _cSep1 = MakeSep();
        _cGpu = MakeVal("GPU 0°C", "#34D399", false);
        _cSep2 = MakeSep();
        _cCpu = MakeVal("CPU 0°C", "#E2E8F0", false);
        _cBat = MakeVal("", "#34D399", false);
        _cFans = MakeVal("", "#C4B5FD", false);

        _compactRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                MakeVal("⚡", "#22D3EE", true),
                _cPower,
                _cSep1,
                _cGpu,
                _cSep2,
                _cCpu,
                _cBat,
                _cFans,
            }
        };

        _eHeader = MakeVal("⚡ Electron Live", "#22D3EE", true);
        _eGpuRow = MakeVal("GPU: --", "#E2E8F0", false);
        _eCpuRow = MakeVal("CPU: --", "#E2E8F0", false);
        _eBatRow = MakeVal("BAT: --", "#34D399", false);
        _eFanRow = MakeVal("FANS: --", "#C4B5FD", false);

        _expandedCol = new StackPanel
        {
            Spacing = 4,
            IsVisible = false,
            Children = { _eHeader, _eGpuRow, _eCpuRow, _eBatRow, _eFanRow }
        };

        var root = new StackPanel { Children = { _compactRow, _expandedCol } };
        _shell = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(217, 9, 14, 24)),
            BorderBrush = new SolidColorBrush(Color.Parse("#1F3B57")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 7),
            Child = root,
            Cursor = new Cursor(StandardCursorType.SizeAll),
        };

        Content = _shell;

        PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                _userDragged = true;
                BeginMoveDrag(e);
            }
        };

        Opened += (_, _) => PositionToCorner();
        SizeChanged += (_, _) => { if (!_userDragged) PositionToCorner(); };
    }

    public void SetActiveProfileLabel(string label)
    {
        _activeProfileLabel = string.IsNullOrWhiteSpace(label) ? "Stock" : label.Trim();
    }

    public void SetLsfgState(bool active, int multiplier)
    {
        _lsfgActive = active && multiplier >= 2;
        _lsfgMultiplier = Math.Clamp(multiplier, 1, 4);
    }

    public static string FormatLsfgBadge(bool active, int multiplier, int gpuLoadPercent, double vramPct = 0)
    {
        if (!active || multiplier < 2) return "";
        return (gpuLoadPercent >= 96 || vramPct >= 92) ? $"⚠ LSFG {multiplier}×" : $"LSFG {multiplier}×";
    }

    public void ApplyStyle(MangoHudSettings cfg)
    {
        bool cornerChanged = !_corner.Equals(cfg.Position, StringComparison.OrdinalIgnoreCase);
        _corner = cfg.Position;
        _layout = cfg.ResolvedLayout;
        _showGpu = cfg.ShowGpu;
        _showPower = cfg.ShowPower;
        _showCpu = cfg.ShowCpu;
        _showVram = cfg.ShowVram;
        _showProfile = cfg.ShowProfile;
        _showBattery = cfg.ShowBattery;
        _showFans = cfg.ShowFans;
        _fontSize = (cfg.HudFontScale ?? "md").Trim().ToLowerInvariant() switch
        {
            "sm" => 10.2,
            "lg" => 13.5,
            _ => 11.5,
        };
        foreach (var tb in new[] { _cPower, _cGpu, _cCpu, _cBat, _cFans, _eHeader, _eGpuRow, _eCpuRow, _eBatRow, _eFanRow })
            tb.FontSize = _fontSize;

        byte alpha = (byte)Math.Clamp(Math.Round(cfg.OpacityPct * 255.0 / 100.0), 0, 248);
        byte borderAlpha = (byte)Math.Clamp(Math.Round(cfg.OpacityPct * 210.0 / 100.0), 0, 210);
        _shell.Background = new SolidColorBrush(Color.FromArgb(alpha, 9, 14, 24));
        _shell.BorderBrush = new SolidColorBrush(Color.FromArgb(borderAlpha, 31, 59, 87));
        bool barMode = _layout == "bar";
        _compactRow.IsVisible = barMode;
        _expandedCol.IsVisible = !barMode;

        if (cornerChanged)
        {
            _userDragged = false;
            PositionToCorner();
        }
    }

    public void UpdateTelemetry(LinuxTelemetrySnapshot gpu, HandheldTelemetrySnapshot hh)
    {
        double w = hh.IsHandheld && !hh.OnAcPower && hh.BatteryDrawW > 0 ? hh.BatteryDrawW : (hh.IsHandheld ? hh.ApuPowerW : gpu.PowerDrawW);
        int lim = hh.IsHandheld ? hh.SplW : gpu.PowerLimitW;

        string cpuColor = gpu.CpuTempC >= 85 ? "#FB7185" : gpu.CpuTempC >= 78 ? "#F59E0B" : "#E2E8F0";
        double vramPct = gpu.VramTotalMb > 0 ? (gpu.VramUsedMb * 100.0 / gpu.VramTotalMb) : 0;
        bool lsfgStarved = _lsfgActive && (gpu.GpuLoadPercent >= 96 || vramPct >= 92);
        string gpuColor = gpu.TempC >= 82 ? "#FB7185" : (gpu.TempC >= 74 || lsfgStarved) ? "#F59E0B" : "#34D399";
        string lsfgBadge = FormatLsfgBadge(_lsfgActive, _lsfgMultiplier, gpu.GpuLoadPercent, vramPct);

        _cPower.IsVisible = _showPower;
        _cPower.Text = lim > 0 ? $"{w:F1}W / {lim}W" : $"{w:F1}W";
        bool showGpuCompact = _showGpu || _showVram;
        _cGpu.IsVisible = showGpuCompact;
        _cGpu.Text = _showGpu && _showVram
            ? $"GPU {gpu.GpuLoadPercent}% {gpu.TempC}°C ({gpu.VramUsedMb / 1024.0:F1}G)"
            : (_showGpu
                ? $"GPU {gpu.GpuLoadPercent}% {gpu.TempC}°C"
                : $"VRAM {gpu.VramUsedMb / 1024.0:F1}G");
        _cGpu.Foreground = Brush(gpuColor);
        _cCpu.IsVisible = _showCpu;
        _cCpu.Text = gpu.CpuTempAvailable ? $"CPU {gpu.CpuLoadPercent}% {gpu.CpuTempC:F0}°C" : $"CPU {gpu.CpuLoadPercent}%";
        _cCpu.Foreground = Brush(cpuColor);
        _cSep1.IsVisible = _showPower && (showGpuCompact || _showCpu);
        _cSep2.IsVisible = showGpuCompact && _showCpu;

        bool showBat = _showBattery && hh.HasBattery;
        _cBat.IsVisible = showBat;
        if (showBat)
        {
            string rt = hh.EstimatedMinutesRemaining > 0
                ? $" ({hh.EstimatedMinutesRemaining / 60}h{hh.EstimatedMinutesRemaining % 60:D2}m)"
                : "";
            _cBat.Text = $"• BAT {hh.BatteryPct}%{rt}";
            _cBat.Foreground = Brush(hh.BatteryPct <= 20 ? "#FB7185" : "#34D399");
        }

        bool showFan = _showFans && (hh.SupportsHardwareFanCurve || gpu.FanPercent > 0);
        _cFans.IsVisible = showFan || _showProfile || !string.IsNullOrEmpty(lsfgBadge);
        if (showFan || _showProfile || !string.IsNullOrEmpty(lsfgBadge))
        {
            string fStr = showFan ? (hh.SupportsHardwareFanCurve ? $"• {hh.Fan1Rpm}/{hh.Fan2Rpm} RPM" : $"• Fan {gpu.FanPercent}%") : "";
            string pStr = _showProfile ? $" • {_activeProfileLabel}" : "";
            string lStr = !string.IsNullOrEmpty(lsfgBadge) ? $" • {lsfgBadge}" : "";
            _cFans.Text = (fStr + pStr + lStr).Trim();
            _cFans.Foreground = Brush(lsfgStarved ? "#F59E0B" : (!string.IsNullOrEmpty(lsfgBadge) ? "#22D3EE" : "#C4B5FD"));
        }

        if (_layout != "bar")
        {
            bool isStack = _layout == "stack";
            string modeTag = _showProfile ? _activeProfileLabel : (hh.IsHandheld ? (hh.OnAcPower ? "AC" : "BAT") : gpu.GpuVendor);
            string lsfgSuffix = !string.IsNullOrEmpty(lsfgBadge) ? $" · {lsfgBadge}" : "";
            _eHeader.IsVisible = _showPower || _showProfile || !string.IsNullOrEmpty(lsfgBadge);
            _eHeader.Text = isStack
                ? $"{(_showPower ? $"PWR {w:F0}W" : "Electron")}{(_showProfile ? $" · {_activeProfileLabel}" : "")}{lsfgSuffix}"
                : $"⚡ Electron  •  {w:F1}W{(lim > 0 ? $" / {lim}W" : "")}  •  {modeTag}{lsfgSuffix}";

            _eGpuRow.IsVisible = _showGpu || _showVram;
            if (_showGpu)
            {
                _eGpuRow.Text = isStack
                    ? $"GPU {gpu.GpuLoadPercent}% · {gpu.TempC}°C{(_showVram ? $" · {gpu.VramUsedMb / 1024.0:F1}G" : "")}"
                    : $"GPU  {gpu.GpuLoadPercent}%  •  {gpu.CoreClockMhz} MHz  •  {gpu.TempC}°C{(_showVram ? $"  •  VRAM {gpu.VramUsedMb / 1024.0:F1}G" : "")}";
            }
            else if (_showVram)
            {
                _eGpuRow.Text = $"VRAM  {gpu.VramUsedMb / 1024.0:F1} / {gpu.VramTotalMb / 1024.0:F0} GB";
            }
            _eGpuRow.Foreground = Brush(gpuColor);

            _eCpuRow.IsVisible = _showCpu;
            _eCpuRow.Text = gpu.CpuTempAvailable
                ? (isStack ? $"CPU {gpu.CpuLoadPercent}% · {gpu.CpuTempC:F0}°C" : $"CPU  {gpu.CpuLoadPercent}%  •  {gpu.CpuClockMhz} MHz  •  {gpu.CpuTempC:F0}°C  •  RAM {gpu.RamUsedGb:F1}G")
                : $"CPU  {gpu.CpuLoadPercent}%  •  RAM {gpu.RamUsedGb:F1}G";
            _eCpuRow.Foreground = Brush(cpuColor);
            _eBatRow.IsVisible = showBat;
            if (showBat)
            {
                string rt = hh.EstimatedMinutesRemaining > 0
                    ? $"{hh.EstimatedMinutesRemaining / 60}h {hh.EstimatedMinutesRemaining % 60:D2}m {(hh.OnAcPower ? "proj." : "left")}"
                    : hh.BatteryStatus;
                _eBatRow.Text = $"BAT  {hh.BatteryPct}%  •  {rt}  •  Care {hh.ChargeLimitPct}%";
            }
            _eFanRow.IsVisible = showFan;
            if (showFan)
            {
                _eFanRow.Text = hh.SupportsHardwareFanCurve
                    ? $"FANS  CPU {hh.Fan1Rpm} RPM  •  GPU {hh.Fan2Rpm} RPM  ({(hh.HardwareFanCurveEnabled ? "8-pt EC" : "Auto")})"
                    : $"FAN  {gpu.FanPercent}%";
            }
        }

        // Do not re-call PositionToCorner() every 1s tick — under Wayland/XWayland or WM Super+Drag
        // that snaps the window back and fights the compositor. Corner/size handlers reposition when needed.
    }

    public void PositionToCorner()
    {
        try
        {
            var screen = Screens.Primary ?? Screens.All.FirstOrDefault();
            if (screen == null) return;
            var wa = screen.WorkingArea;
            double scale = Math.Max(1.0, screen.Scaling);
            int wPx = Math.Max(220, (int)Math.Round((Bounds.Width > 20 ? Bounds.Width : 380) * scale));
            int hPx = Math.Max(34, (int)Math.Round((Bounds.Height > 16 ? Bounds.Height : (_layout != "bar" ? 115 : 36)) * scale));
            int pad = (int)Math.Round(16 * scale);

            int x = _corner.Contains("left", StringComparison.OrdinalIgnoreCase) ? wa.X + pad : wa.Right - wPx - pad;
            int y = _corner.Contains("bottom", StringComparison.OrdinalIgnoreCase) ? wa.Bottom - hPx - pad : wa.Y + pad;
            Position = new PixelPoint(x, y);
        }
        catch { }
    }

    private static TextBlock MakeVal(string text, string hex, bool bold) => new()
    {
        Text = text,
        FontSize = 11.5,
        FontWeight = bold ? FontWeight.SemiBold : FontWeight.Medium,
        Foreground = Brush(hex),
        VerticalAlignment = VerticalAlignment.Center,
    };

    private static TextBlock MakeSep() => new()
    {
        Text = "•",
        FontSize = 11,
        Foreground = Brush("#475569"),
        VerticalAlignment = VerticalAlignment.Center,
    };

    private static SolidColorBrush Brush(string hex) => new(Color.Parse(hex));
}
