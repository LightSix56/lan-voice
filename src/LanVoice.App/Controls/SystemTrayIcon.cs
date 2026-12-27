using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace LanVoice.App.Controls;

/// <summary>
/// Native Win32 system tray icon (Shell_NotifyIconW) with WPF context menu and zero extra dependencies.
/// </summary>
public sealed class SystemTrayIcon : IDisposable
{
    private const int WM_APP = 0x8000;
    private const int WM_TRAY = WM_APP + 101;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_DELETE = 0x00000002;

    private readonly HwndSource _hwndSource;
    private readonly Action _onOpen;
    private readonly Action _onToggleMute;
    private readonly Action _onToggleDeafen;
    private readonly Action _onToggleDnd;
    private readonly Action _onExit;
    private readonly Func<(bool Muted, bool Deafened, bool Dnd)> _getState;
    private IntPtr _hIcon;
    private bool _added;
    private bool _disposed;

    public SystemTrayIcon(
        string tooltip,
        Action onOpen,
        Action onToggleMute,
        Action onToggleDeafen,
        Action onToggleDnd,
        Action onExit,
        Func<(bool Muted, bool Deafened, bool Dnd)> getState)
    {
        _onOpen = onOpen;
        _onToggleMute = onToggleMute;
        _onToggleDeafen = onToggleDeafen;
        _onToggleDnd = onToggleDnd;
        _onExit = onExit;
        _getState = getState;

        var parameters = new HwndSourceParameters("LanVoiceTrayMessageWindow")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };
        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);

        _hIcon = LoadAppIcon();
        var data = new NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hwndSource.Handle,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_TIP | (_hIcon != IntPtr.Zero ? NIF_ICON : 0u),
            uCallbackMessage = WM_TRAY,
            hIcon = _hIcon,
            szTip = tooltip.Length > 127 ? tooltip[..127] : tooltip
        };
        _added = Shell_NotifyIcon(NIM_ADD, ref data);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_TRAY)
        {
            int mouseMsg = lParam.ToInt32() & 0xFFFF;
            if (mouseMsg == WM_LBUTTONDBLCLK)
            {
                _onOpen();
                handled = true;
            }
            else if (mouseMsg == WM_RBUTTONUP)
            {
                ShowContextMenu();
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    private void ShowContextMenu()
    {
        var (muted, deafened, dnd) = _getState();
        var menu = new ContextMenu();

        var openItem = new MenuItem { Header = "🎧 Открыть LanVoice", FontWeight = FontWeights.SemiBold };
        openItem.Click += (_, _) => _onOpen();
        menu.Items.Add(openItem);

        menu.Items.Add(new Separator());

        var muteItem = new MenuItem { Header = muted ? "🎙 Включить микрофон" : "🔇 Выключить микрофон" };
        muteItem.Click += (_, _) => _onToggleMute();
        menu.Items.Add(muteItem);

        var deafenItem = new MenuItem { Header = deafened ? "🎧 Включить звук" : "🔕 Выключить звук" };
        deafenItem.Click += (_, _) => _onToggleDeafen();
        menu.Items.Add(deafenItem);

        var dndItem = new MenuItem { Header = dnd ? "🌙 Выключить «Не беспокоить»" : "🌙 Не беспокоить" };
        dndItem.Click += (_, _) => _onToggleDnd();
        menu.Items.Add(dndItem);

        menu.Items.Add(new Separator());

        var exitItem = new MenuItem { Header = "✕ Выход" };
        exitItem.Click += (_, _) => _onExit();
        menu.Items.Add(exitItem);

        SetForegroundWindow(_hwndSource.Handle);
        menu.IsOpen = true;
    }

    private static IntPtr LoadAppIcon()
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exe))
            {
                IntPtr h = ExtractIcon(IntPtr.Zero, exe, 0);
                if (h != IntPtr.Zero && h != new IntPtr(1))
                    return h;
            }
        }
        catch { }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_added)
        {
            var data = new NOTIFYICONDATA
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
                hWnd = _hwndSource.Handle,
                uID = 1
            };
            Shell_NotifyIcon(NIM_DELETE, ref data);
            _added = false;
        }
        if (_hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
        }
        _hwndSource.RemoveHook(WndProc);
        _hwndSource.Dispose();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ExtractIcon(IntPtr hInst, string lpszExeFileName, int nIconIndex);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
