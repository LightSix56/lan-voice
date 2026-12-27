using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using LanVoice.App.Sharing;

namespace LanVoice.App.Views;

/// <summary>
/// Transparent, click-through, topmost overlay positioned directly over the monitor or window
/// currently being shared. Excluded from screen capture (WDA_EXCLUDEFROMCAPTURE) so viewers do
/// not see echoed lines, while the streamer sees friends' fading pointer drawings right over
/// their own game or desktop.
/// </summary>
public partial class StreamAnnotationOverlayWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOOWNERZORDER = 0x0200;
    private const int SW_HIDE = 0;
    private const int SW_SHOWNOACTIVATE = 4;

    private readonly CaptureTarget _target;
    private readonly DispatcherTimer _trackTimer;
    private IntPtr _hwnd;
    private bool _hasStrokes;
    private bool _isShownNative;
    private bool _closed;

    public StreamAnnotationOverlayWindow(CaptureTarget target)
    {
        InitializeComponent();
        _target = target;

        SourceInitialized += (_, _) => ConfigureNativeWindow();
        AnnotationCanvas.HasActiveStrokesChanged += OnActiveStrokesChanged;

        _trackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _trackTimer.Tick += (_, _) => SyncBounds();

        // Start off-screen & hidden until the first annotation arrives
        Left = -32000;
        Top = -32000;
        Width = 1;
        Height = 1;
    }

    public void AddStroke(float[] normalizedPoints, string colorHex, string? authorNickname)
    {
        if (_closed)
            return;

        if (_hwnd == IntPtr.Zero)
        {
            Show();
            _isShownNative = true;
        }

        SyncBounds();
        AnnotationCanvas.AddRemoteStroke(normalizedPoints, colorHex, authorNickname);
    }

    private void ConfigureNativeWindow()
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        if (_hwnd == IntPtr.Zero)
            return;

        int exStyle = GetWindowLong(_hwnd, GWL_EXSTYLE);
        SetWindowLong(_hwnd, GWL_EXSTYLE, exStyle | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);

        // Prevent DXGI / GDI screen capture from capturing our own pointer overlay back into the stream.
        try { SetWindowDisplayAffinity(_hwnd, WDA_EXCLUDEFROMCAPTURE); }
        catch { /* older Windows build */ }

        SyncBounds();
    }

    private void OnActiveStrokesChanged(bool active)
    {
        _hasStrokes = active;
        if (_closed || _hwnd == IntPtr.Zero)
            return;

        if (active)
        {
            if (SyncBounds())
            {
                if (!_isShownNative)
                {
                    ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
                    _isShownNative = true;
                }
                if (_target.IsWindow)
                    _trackTimer.Start();
            }
        }
        else
        {
            _trackTimer.Stop();
            if (_isShownNative)
            {
                ShowWindow(_hwnd, SW_HIDE);
                _isShownNative = false;
            }
        }
    }

    private bool SyncBounds()
    {
        if (_closed || _hwnd == IntPtr.Zero)
            return false;

        int left, top, width, height;
        if (_target.Monitor is { } mon)
        {
            left = mon.Left;
            top = mon.Top;
            width = mon.Width;
            height = mon.Height;
        }
        else if (_target.IsWindow)
        {
            if (!CaptureCatalog.IsWindow(_target.Window) || CaptureCatalog.IsIconic(_target.Window))
            {
                if (_isShownNative)
                {
                    ShowWindow(_hwnd, SW_HIDE);
                    _isShownNative = false;
                }
                return false;
            }

            if (CaptureCatalog.DwmGetWindowAttribute(_target.Window, DWMWA_EXTENDED_FRAME_BOUNDS, out NativeMethods.RECT ext, Marshal.SizeOf<NativeMethods.RECT>()) == 0 &&
                ext.Width > 0 && ext.Height > 0)
            {
                left = ext.Left;
                top = ext.Top;
                width = ext.Width;
                height = ext.Height;
            }
            else if (CaptureCatalog.GetWindowRect(_target.Window, out var win) && win.Width > 0 && win.Height > 0)
            {
                left = win.Left;
                top = win.Top;
                width = win.Width;
                height = win.Height;
            }
            else
            {
                return false;
            }
        }
        else
        {
            return false;
        }

        if (width < 2 || height < 2)
            return false;

        SetWindowPos(_hwnd, HWND_TOPMOST, left, top, width, height, SWP_NOACTIVATE | SWP_NOOWNERZORDER);
        if (_hasStrokes && !_isShownNative)
        {
            ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
            _isShownNative = true;
        }
        return true;
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _trackTimer.Stop();
        AnnotationCanvas.Clear();
        base.OnClosed(e);
    }

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint dwAffinity);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr hwndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hwnd, int nCmdShow);
}
