using System;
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
    private readonly TextBlock _cGpu;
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
    private bool _expanded;
    private bool _showBattery = true;
    private bool _showFans = true;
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
        _cGpu = MakeVal("GPU 0°C", "#34D399", false);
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
                MakeSep(),
                _cGpu,
                MakeSep(),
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

    public void ApplyStyle(MangoHudSettings cfg)
    {
        bool cornerChanged = !_corner.Equals(cfg.Position, StringComparison.OrdinalIgnoreCase);
        _corner = cfg.Position;
        _expanded = cfg.ExpandedCard;
        _showBattery = cfg.ShowBattery;
        _showFans = cfg.ShowFans;

        byte alpha = (byte)Math.Clamp(Math.Round(cfg.OpacityPct * 255.0 / 100.0), 64, 248);
        _shell.Background = new SolidColorBrush(Color.FromArgb(alpha, 9, 14, 24));
        _compactRow.IsVisible = !_expanded;
        _expandedCol.IsVisible = _expanded;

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

        // Calm neutral CPU color rule (amber >=78C, red >=85C)
        string cpuColor = gpu.CpuTempC >= 85 ? "#FB7185" : gpu.CpuTempC >= 78 ? "#F59E0B" : "#E2E8F0";
        string gpuColor = gpu.TempC >= 82 ? "#FB7185" : gpu.TempC >= 74 ? "#F59E0B" : "#34D399";

        _cPower.Text = lim > 0 ? $"{w:F1}W / {lim}W" : $"{w:F1}W";
        _cGpu.Text = $"GPU {gpu.GpuLoadPercent}% {gpu.TempC}°C";
        _cGpu.Foreground = Brush(gpuColor);
        _cCpu.Text = gpu.CpuTempAvailable ? $"CPU {gpu.CpuLoadPercent}% {gpu.CpuTempC:F0}°C" : $"CPU {gpu.CpuLoadPercent}%";
        _cCpu.Foreground = Brush(cpuColor);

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
        _cFans.IsVisible = showFan;
        if (showFan)
        {
            _cFans.Text = hh.SupportsHardwareFanCurve
                ? $"• {hh.Fan1Rpm}/{hh.Fan2Rpm} RPM"
                : $"• Fan {gpu.FanPercent}%";
        }

        if (_expanded)
        {
            string modeTag = hh.IsHandheld
                ? (hh.OnAcPower ? "AC" : "BAT") + (hh.AutoTdpStatus != "Off" ? $" • AutoTDP" : "")
                : gpu.GpuVendor;
            _eHeader.Text = $"⚡ Electron  •  {w:F1}W{(lim > 0 ? $" / {lim}W" : "")}  •  {modeTag}";
            _eGpuRow.Text = $"GPU  {gpu.GpuLoadPercent}%  •  {gpu.CoreClockMhz} MHz  •  {gpu.TempC}°C  •  VRAM {gpu.VramUsedMb / 1024.0:F1}G";
            _eGpuRow.Foreground = Brush(gpuColor);
            _eCpuRow.Text = gpu.CpuTempAvailable
                ? $"CPU  {gpu.CpuLoadPercent}%  •  {gpu.CpuClockMhz} MHz  •  {gpu.CpuTempC:F0}°C  •  RAM {gpu.RamUsedGb:F1}G"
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

        if (!_userDragged)
            PositionToCorner();
    }

    public void PositionToCorner()
    {
        try
        {
            var screen = Screens.Primary;
            if (screen == null) return;
            var wa = screen.WorkingArea;
            double scale = Math.Max(1.0, screen.Scaling);
            int wPx = Math.Max(220, (int)Math.Round((Bounds.Width > 20 ? Bounds.Width : 380) * scale));
            int hPx = Math.Max(34, (int)Math.Round((Bounds.Height > 16 ? Bounds.Height : (_expanded ? 115 : 36)) * scale));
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
