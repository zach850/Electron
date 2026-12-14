using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace ElectronNative.Services;

/// <summary>
/// Native Win32 global hotkey registration (RegisterHotKey / WM_HOTKEY).
/// Works across fullscreen/borderless games with zero hooks and zero DLL injection.
/// </summary>
public sealed class HotkeyManager : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_WIN = 0x0008;
    private const uint MOD_NOREPEAT = 0x4000;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private HwndSource? _source;
    private IntPtr _hwnd = IntPtr.Zero;
    private readonly Dictionary<int, Action> _callbacks = new();

    public void Attach(IntPtr hwnd)
    {
        if (_hwnd != IntPtr.Zero) return;
        _hwnd = hwnd;
        _source = HwndSource.FromHwnd(hwnd);
        _source?.AddHook(WndProc);
    }

    public bool Register(int id, string shortcut, Action callback)
    {
        if (_hwnd == IntPtr.Zero) return false;
        Unregister(id);

        if (!TryParseShortcut(shortcut, out uint mods, out uint vk))
            return false;

        if (RegisterHotKey(_hwnd, id, mods | MOD_NOREPEAT, vk))
        {
            _callbacks[id] = callback;
            return true;
        }
        return false;
    }

    public void Unregister(int id)
    {
        if (_hwnd != IntPtr.Zero && _callbacks.ContainsKey(id))
        {
            UnregisterHotKey(_hwnd, id);
            _callbacks.Remove(id);
        }
    }

    public void UnregisterAll()
    {
        if (_hwnd == IntPtr.Zero) return;
        foreach (var id in new List<int>(_callbacks.Keys))
        {
            UnregisterHotKey(_hwnd, id);
        }
        _callbacks.Clear();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (_callbacks.TryGetValue(id, out var cb))
            {
                cb.Invoke();
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    public static bool TryParseShortcut(string shortcut, out uint modifiers, out uint virtualKey)
    {
        modifiers = 0;
        virtualKey = 0;
        if (string.IsNullOrWhiteSpace(shortcut)) return false;

        var parts = shortcut.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Key key = Key.None;

        foreach (var p in parts)
        {
            switch (p.ToLowerInvariant())
            {
                case "alt": modifiers |= MOD_ALT; break;
                case "ctrl":
                case "control": modifiers |= MOD_CONTROL; break;
                case "shift": modifiers |= MOD_SHIFT; break;
                case "win":
                case "super": modifiers |= MOD_WIN; break;
                case "~":
                case "`":
                case "tilde": key = Key.Oem3; break;
                case "ins": key = Key.Insert; break;
                case "del": key = Key.Delete; break;
                case "pgup": key = Key.PageUp; break;
                case "pgdn": key = Key.PageDown; break;
                case "num*": key = Key.Multiply; break;
                case "num+": key = Key.Add; break;
                case "num-": key = Key.Subtract; break;
                case "num/": key = Key.Divide; break;
                case "num.": key = Key.Decimal; break;
                default:
                    if (p.Length == 1 && char.IsDigit(p[0]))
                    {
                        key = Key.D0 + (p[0] - '0');
                    }
                    else if (p.Length == 4 && p.StartsWith("num", StringComparison.OrdinalIgnoreCase) && char.IsDigit(p[3]))
                    {
                        key = Key.NumPad0 + (p[3] - '0');
                    }
                    else if (Enum.TryParse<Key>(p, ignoreCase: true, out var parsed))
                    {
                        key = parsed;
                    }
                    break;
            }
        }

        if (key == Key.None) return false;
        virtualKey = (uint)KeyInterop.VirtualKeyFromKey(key);
        return virtualKey != 0;
    }

    public static bool IsModifierKey(Key key) => key is
        Key.LeftAlt or Key.RightAlt or Key.LeftCtrl or Key.RightCtrl
        or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.None;

    public static bool IsStandaloneAllowedKey(Key key) =>
        (key >= Key.F1 && key <= Key.F24) ||
        (key >= Key.NumPad0 && key <= Key.NumPad9) ||
        key is Key.Insert or Key.Home or Key.End or Key.PageUp or Key.PageDown
            or Key.Pause or Key.Scroll or Key.Oem3
            or Key.Multiply or Key.Add or Key.Subtract or Key.Divide or Key.Decimal;

    public static string? FormatKeyEvent(KeyEventArgs e, out bool needsModifier)
    {
        needsModifier = false;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (IsModifierKey(key) || key == Key.Escape)
            return null;

        var mods = Keyboard.Modifiers;
        var parts = new List<string>();
        if (mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");

        // Allow standalone F1..F24, Insert, Home, End, PgUp/PgDn, Pause, ~, and Numpad keys;
        // regular typing letters/numbers require a modifier so they don't break typing/gaming!
        if (parts.Count == 0 && !IsStandaloneAllowedKey(key))
        {
            needsModifier = true;
            return null;
        }

        string keyStr = key switch
        {
            Key.Oem3 => "~",
            Key.PageUp => "PgUp",
            Key.PageDown => "PgDn",
            Key.Multiply => "Num*",
            Key.Add => "Num+",
            Key.Subtract => "Num-",
            Key.Divide => "Num/",
            Key.Decimal => "Num.",
            >= Key.NumPad0 and <= Key.NumPad9 => $"Num{(int)(key - Key.NumPad0)}",
            _ => key.ToString(),
        };
        if (keyStr.Length == 2 && keyStr[0] == 'D' && char.IsDigit(keyStr[1]))
            keyStr = keyStr[1].ToString();

        parts.Add(keyStr);
        return string.Join("+", parts);
    }

    public void Dispose()
    {
        UnregisterAll();
        _source?.RemoveHook(WndProc);
        _source = null;
        _hwnd = IntPtr.Zero;
    }
}
