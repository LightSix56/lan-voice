using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Input;

namespace LanVoice.App.Input;

/// <summary>
/// Global push-to-talk key tracking (works while a game has focus), via low-level keyboard and mouse hooks.
/// Only the state of the single configured key is observed; nothing is recorded or blocked.
/// Must be created on a thread with a message loop (the WPF UI thread).
/// </summary>
public sealed class PushToTalkHook : IDisposable
{
    public const int VkXButton1 = 0x05;
    public const int VkXButton2 = 0x06;
    public const int VkMButton = 0x04;

    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const int WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101, WM_SYSKEYDOWN = 0x0104, WM_SYSKEYUP = 0x0105;
    private const int WM_MBUTTONDOWN = 0x0207, WM_MBUTTONUP = 0x0208, WM_XBUTTONDOWN = 0x020B, WM_XBUTTONUP = 0x020C;

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public IntPtr extra; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT { public int x, y; public uint mouseData, flags, time; public IntPtr extra; }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint threadId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);

    private readonly HookProc _keyboardProc;
    private readonly HookProc _mouseProc;
    private IntPtr _keyboardHook;
    private IntPtr _mouseHook;
    private bool _pressed;

    public PushToTalkHook()
    {
        _keyboardProc = KeyboardProc;
        _mouseProc = MouseProc;
        using var module = Process.GetCurrentProcess().MainModule;
        IntPtr hMod = GetModuleHandle(module?.ModuleName);
        _keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, hMod, 0);
        _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, hMod, 0);
        if (_keyboardHook == IntPtr.Zero && _mouseHook == IntPtr.Zero)
            throw new InvalidOperationException("Не удалось установить перехват клавиши push-to-talk.");
    }

    /// <summary>Virtual-key code of the push-to-talk key (keyboard VK or <see cref="VkXButton1"/>/<see cref="VkXButton2"/>/<see cref="VkMButton"/>).</summary>
    public int KeyCode { get; set; } = 0x56; // V

    /// <summary>When set, the next pressed key is reported here instead of being treated as push-to-talk.</summary>
    public Action<int>? CaptureNextKey { get; set; }

    public event Action<bool>? PressedChanged;

    private IntPtr KeyboardProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var data = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            int msg = wParam.ToInt32();
            bool down = msg is WM_KEYDOWN or WM_SYSKEYDOWN;
            bool up = msg is WM_KEYUP or WM_SYSKEYUP;
            HandleKey((int)data.vkCode, down, up);
        }
        return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    private IntPtr MouseProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = wParam.ToInt32();
            if (msg is WM_XBUTTONDOWN or WM_XBUTTONUP)
            {
                var data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                int vk = (data.mouseData >> 16) == 1 ? VkXButton1 : VkXButton2;
                HandleKey(vk, msg == WM_XBUTTONDOWN, msg == WM_XBUTTONUP);
            }
            else if (msg is WM_MBUTTONDOWN or WM_MBUTTONUP)
            {
                HandleKey(VkMButton, msg == WM_MBUTTONDOWN, msg == WM_MBUTTONUP);
            }
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private void HandleKey(int vk, bool down, bool up)
    {
        if (down && CaptureNextKey is { } capture)
        {
            CaptureNextKey = null;
            capture(vk);
            return;
        }

        if (vk != KeyCode)
            return;

        if (down && !_pressed)
        {
            _pressed = true;
            PressedChanged?.Invoke(true);
        }
        else if (up && _pressed)
        {
            _pressed = false;
            PressedChanged?.Invoke(false);
        }
    }

    public static string KeyName(int vk) => vk switch
    {
        VkXButton1 => "Мышь 4",
        VkXButton2 => "Мышь 5",
        VkMButton => "Колесо мыши",
        _ => KeyInterop.KeyFromVirtualKey(vk) switch
        {
            Key.None => $"Код {vk}",
            Key.Space => "Пробел",
            Key.LeftCtrl => "Левый Ctrl",
            Key.RightCtrl => "Правый Ctrl",
            Key.LeftAlt => "Левый Alt",
            Key.RightAlt => "Правый Alt",
            Key.LeftShift => "Левый Shift",
            Key.RightShift => "Правый Shift",
            Key.Oem3 => "Ё / `",
            Key.CapsLock => "Caps Lock",
            var k => k.ToString()
        }
    };

    public void Dispose()
    {
        if (_keyboardHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }
        if (_mouseHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }
        if (_pressed)
        {
            _pressed = false;
            PressedChanged?.Invoke(false);
        }
    }
}
