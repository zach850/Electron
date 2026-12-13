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
                default:
                    if (p.Length == 1 && char.IsDigit(p[0]))
                    {
                        key = Key.D0 + (p[0] - '0');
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

    public static string? FormatKeyEvent(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftAlt or Key.RightAlt or Key.LeftCtrl or Key.RightCtrl
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin
            or Key.Escape or Key.None)
            return null;

        var mods = Keyboard.Modifiers;
        var parts = new List<string>();
        if (mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");

        // Allow bare F-keys (F1..F12), otherwise require at least one modifier
        bool isFKey = key >= Key.F1 && key <= Key.F12;
        if (parts.Count == 0 && !isFKey) return null;

        string keyStr = key.ToString();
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
