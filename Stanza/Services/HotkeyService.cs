// language: C#, file: Services/HotkeyService.cs, runtime: .NET 9, target: Windows 10/11 x64
// Global raise-player hotkey (plasmoid.raisePlayerShortcut). RegisterHotKey on a
// window HWND; shortcut strings accept Ctrl/Control, Alt, Shift, Win/Meta
// plus letters, digits, F1–F24, numpad, arrows, space, tab, return/enter.
using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace Stanza.Services;

public enum HotkeyResult
{
    Ok,
    Invalid,
    InUse
}

public class HotkeyService : IDisposable
{
    public const int WM_HOTKEY = 0x0312;
    private const int HOTKEY_ID = 0x53C4;

    private IntPtr _hwnd = IntPtr.Zero;
    private HwndSource _source;
    private int _registered;

    public event Action Activated;

    public void Attach(Window mainWindow)
    {
        var helper = new WindowInteropHelper(mainWindow);
        _hwnd = helper.EnsureHandle();
        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HOTKEY_ID)
        {
            Activated?.Invoke();
            handled = true;
        }
        return IntPtr.Zero;
    }

    public HotkeyResult Register(string shortcut)
    {
        Unregister();
        if (string.IsNullOrWhiteSpace(shortcut)) return HotkeyResult.Ok;
        if (_hwnd == IntPtr.Zero) return HotkeyResult.Invalid;
        if (!TryParse(shortcut, out uint mods, out uint vk)) return HotkeyResult.Invalid;

        if (RegisterHotKey(_hwnd, HOTKEY_ID, mods | MOD_NOREPEAT, vk))
        {
            _registered = 1;
            return HotkeyResult.Ok;
        }

        int err = Marshal.GetLastWin32Error();
        return err == 1409 ? HotkeyResult.InUse : HotkeyResult.Invalid;
    }

    public void Unregister()
    {
        if (_registered != 0)
        {
            UnregisterHotKey(_hwnd, HOTKEY_ID);
            _registered = 0;
        }
    }

    // constants
    private const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_WIN = 0x8, MOD_NOREPEAT = 0x4000;

    public static bool TryParse(string shortcut, out uint mods, out uint vk)
    {
        mods = 0; vk = 0;
        if (string.IsNullOrWhiteSpace(shortcut)) return false;

        foreach (var raw in shortcut.Split('+'))
        {
            var tok = raw.Trim();
            if (tok.Length == 0) continue;
            switch (tok.ToLowerInvariant())
            {
                case "ctrl" or "control": mods |= MOD_CONTROL; break;
                case "alt": mods |= MOD_ALT; break;
                case "shift": mods |= MOD_SHIFT; break;
                case "win" or "meta" or "super": mods |= MOD_WIN; break;
                default:
                    if (vk != 0) return false;

                    if (tok.Length == 1 && char.IsAsciiLetterOrDigit(tok[0]))
                    {
                        vk = (uint)char.ToUpperInvariant(tok[0]);
                    }
                    else if (Enum.TryParse<Key>(tok, true, out var key))
                    {
                        var candidate = (uint)KeyInterop.VirtualKeyFromKey(key);
                        if (candidate != 0)
                            vk = candidate;
                        else
                            return false;
                    }
                    else
                    {
                        return false;
                    }
                    break;
            }
        }
        return vk != 0 && mods != 0;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    public void Dispose()
    {
        Unregister();
        if (_source != null)
        {
            _source.RemoveHook(WndProc);
            _source = null;
        }
    }
}
