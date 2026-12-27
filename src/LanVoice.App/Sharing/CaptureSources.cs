using System.Runtime.InteropServices;
using System.Text;
using static LanVoice.App.Sharing.NativeMethods;

namespace LanVoice.App.Sharing;

/// <summary>What can be shared: a whole monitor or a single application window.</summary>
public sealed record CaptureTarget(string DisplayName, MonitorItem? Monitor, IntPtr Window, string Key)
{
    public bool IsWindow => Window != IntPtr.Zero;

    public ICaptureSource CreateSource() =>
        Monitor != null ? new MonitorCaptureSource(Monitor) : new WindowCaptureSource(Window);

    public override string ToString() => DisplayName;
}

/// <summary>A frame grabber; <see cref="Pixels"/> holds BGRA top-down data after a successful <see cref="Capture"/>.</summary>
public interface ICaptureSource : IDisposable
{
    int Width { get; }
    int Height { get; }
    int Stride { get; }
    byte[] Pixels { get; }
    int PixelBytes { get; }

    /// <summary>Returns false when nothing can be captured right now (minimized window, lock screen).</summary>
    bool Capture();

    /// <summary>False once the source is gone for good (window closed).</summary>
    bool IsAlive { get; }
}

public static class CaptureCatalog
{
    public static List<CaptureTarget> Enumerate()
    {
        var list = ScreenCatalog.EnumerateMonitors()
            .Select(m => new CaptureTarget("🖥 " + m.DisplayName, m, IntPtr.Zero, $"monitor:{m.Left},{m.Top},{m.Width},{m.Height}"))
            .ToList();
        list.AddRange(EnumerateWindows());
        return list;
    }

    private static IEnumerable<CaptureTarget> EnumerateWindows()
    {
        var result = new List<CaptureTarget>();
        int ownPid = Environment.ProcessId;

        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd))
                return true;
            if (GetWindow(hwnd, GW_OWNER) != IntPtr.Zero)
                return true;
            long ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            if ((ex & WS_EX_TOOLWINDOW) != 0)
                return true;
            if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            int len = GetWindowTextLength(hwnd);
            if (len == 0)
                return true;
            var sb = new StringBuilder(len + 1);
            GetWindowText(hwnd, sb, sb.Capacity);
            string title = sb.ToString().Trim();
            if (title.Length == 0 || title == "Program Manager")
                return true;

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == ownPid)
                return true;

            if (!GetWindowRect(hwnd, out var r) || r.Width < 120 || r.Height < 80)
                return true;

            string shortTitle = title.Length > 48 ? title[..47] + "…" : title;
            result.Add(new CaptureTarget("🗔 " + shortTitle, null, hwnd, $"window:{hwnd}"));
            return true;
        }, IntPtr.Zero);

        return result;
    }

    public static bool IsMinimized(IntPtr hwnd) => IsIconic(hwnd);

    public static uint? GetWindowProcessId(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return null;
        GetWindowThreadProcessId(hwnd, out uint pid);
        return pid != 0 ? pid : null;
    }

    // ---- interop used only here ----
    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    private const int GW_OWNER = 4;
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOOLWINDOW = 0x00000080;
    private const int DWMWA_CLOAKED = 14;

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] internal static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] internal static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] internal static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("dwmapi.dll")] internal static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);
    [DllImport("dwmapi.dll")] internal static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out RECT value, int size);
}

internal sealed class MonitorCaptureSource : ICaptureSource
{
    private readonly ScreenCapturer _capturer;

    public MonitorCaptureSource(MonitorItem monitor)
    {
        _capturer = new ScreenCapturer(monitor);
        Pixels = new byte[_capturer.BufferSize];
    }

    public int Width => _capturer.Width;
    public int Height => _capturer.Height;
    public int Stride => _capturer.Stride;
    public byte[] Pixels { get; }
    public int PixelBytes => _capturer.BufferSize;
    public bool IsAlive => true;

    public bool Capture() => _capturer.CaptureInto(Pixels);

    public void Dispose() => _capturer.Dispose();
}

/// <summary>
/// Captures one window via PrintWindow(PW_RENDERFULLCONTENT), which also works for GPU-rendered apps
/// (browsers, Electron, most windowed games). Invisible Win10/11 resize borders are cropped.
/// </summary>
internal sealed class WindowCaptureSource : ICaptureSource
{
    private const uint PW_RENDERFULLCONTENT = 2;
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);

    private readonly IntPtr _hwnd;
    private IntPtr _memDc;
    private IntPtr _dib;
    private IntPtr _oldBitmap;
    private IntPtr _bits;
    private int _dibWidth;
    private int _dibHeight;

    public WindowCaptureSource(IntPtr hwnd)
    {
        _hwnd = hwnd;
        Pixels = [];
    }

    public int Width { get; private set; }
    public int Height { get; private set; }
    public int Stride => Width * 4;
    public byte[] Pixels { get; private set; }
    public int PixelBytes => Stride * Height;
    public bool IsAlive => CaptureCatalog.IsWindow(_hwnd);

    public bool Capture()
    {
        if (!CaptureCatalog.IsWindow(_hwnd) || CaptureCatalog.IsIconic(_hwnd))
            return false;
        if (!CaptureCatalog.GetWindowRect(_hwnd, out var win) || win.Width <= 0 || win.Height <= 0)
            return false;

        // Visible frame inside the window rect (drops the transparent resize borders).
        var visible = win;
        if (CaptureCatalog.DwmGetWindowAttribute(_hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT ext, Marshal.SizeOf<RECT>()) == 0 &&
            ext.Width > 0 && ext.Height > 0)
            visible = ext;

        EnsureDib(win.Width, win.Height);
        if (!PrintWindow(_hwnd, _memDc, PW_RENDERFULLCONTENT))
            return false;
        GdiFlush();

        int cropLeft = Math.Clamp(visible.Left - win.Left, 0, win.Width - 1);
        int cropTop = Math.Clamp(visible.Top - win.Top, 0, win.Height - 1);
        int width = Math.Clamp(visible.Width, 1, win.Width - cropLeft) & ~1;
        int height = Math.Clamp(visible.Height, 1, win.Height - cropTop) & ~1;
        if (width < 2 || height < 2)
            return false;

        Width = width;
        Height = height;
        int needed = width * 4 * height;
        if (Pixels.Length != needed)
            Pixels = new byte[needed];

        int srcStride = _dibWidth * 4;
        for (int y = 0; y < height; y++)
        {
            IntPtr row = _bits + (cropTop + y) * srcStride + cropLeft * 4;
            Marshal.Copy(row, Pixels, y * width * 4, width * 4);
        }
        return true;
    }

    private void EnsureDib(int width, int height)
    {
        if (_dib != IntPtr.Zero && width == _dibWidth && height == _dibHeight)
            return;

        ReleaseDib();
        IntPtr screenDc = GetDC(IntPtr.Zero);
        try
        {
            _memDc = CreateCompatibleDC(screenDc);
            var header = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height,
                biPlanes = 1,
                biBitCount = 32
            };
            _dib = CreateDIBSection(screenDc, ref header, 0, out _bits, IntPtr.Zero, 0);
            if (_dib == IntPtr.Zero)
                throw new InvalidOperationException("Не удалось создать буфер захвата окна.");
            _oldBitmap = SelectObject(_memDc, _dib);
            _dibWidth = width;
            _dibHeight = height;
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private void ReleaseDib()
    {
        if (_memDc != IntPtr.Zero)
        {
            SelectObject(_memDc, _oldBitmap);
            DeleteDC(_memDc);
            _memDc = IntPtr.Zero;
        }
        if (_dib != IntPtr.Zero)
        {
            DeleteObject(_dib);
            _dib = IntPtr.Zero;
        }
    }

    public void Dispose() => ReleaseDib();
}
