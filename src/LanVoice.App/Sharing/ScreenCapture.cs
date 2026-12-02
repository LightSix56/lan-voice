using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using static LanVoice.App.Sharing.NativeMethods;

namespace LanVoice.App.Sharing;

public sealed record MonitorItem(string DisplayName, int Left, int Top, int Width, int Height, bool IsPrimary);

public sealed record SharePreset(string DisplayName, int MaxHeight, int Fps, int JpegQuality, string Hint, int BitrateBps = 3_500_000);

public static class ScreenCatalog
{
    public static readonly IReadOnlyList<SharePreset> Presets =
    [
        new("720p · 30 к/с", 720, 30, 65, "Рекомендуется: плавный GPU H.264 (~3.5 Мбит/с)", 3_500_000),
        new("1080p · 30 к/с", 1080, 30, 75, "Чёткое видео и текст, GPU H.264 (~6 Мбит/с)", 6_000_000),
        new("480p · 30 к/с", 480, 30, 55, "Для слабой сети (~1.8 Мбит/с)", 1_800_000),
        new("Оригинал · 15 к/с", 2160, 15, 80, "Код и документы в исходном разрешении (~8 Мбит/с)", 8_000_000)
    ];

    public static List<MonitorItem> EnumerateMonitors()
    {
        var list = new List<(RECT Rect, bool Primary)>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref RECT rect, IntPtr _) =>
        {
            var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            bool ok = GetMonitorInfo(hMon, ref info);
            bool primary = ok && (info.dwFlags & MONITORINFOF_PRIMARY) != 0;
            list.Add((ok ? info.rcMonitor : rect, primary));
            return true;
        }, IntPtr.Zero);

        return list
            .OrderByDescending(m => m.Primary)
            .ThenBy(m => m.Rect.Left)
            .Select((m, i) => new MonitorItem(
                $"Экран {i + 1}{(m.Primary ? "★" : "")} · {m.Rect.Width}×{m.Rect.Height}",
                m.Rect.Left, m.Rect.Top, m.Rect.Width, m.Rect.Height, m.Primary))
            .ToList();
    }
}

/// <summary>GDI screen grabber for one monitor rectangle (BGRA, top-down), including the mouse cursor.</summary>
public sealed class ScreenCapturer : IDisposable
{
    private readonly MonitorItem _monitor;
    private readonly IntPtr _memDc;
    private readonly IntPtr _dib;
    private readonly IntPtr _oldBitmap;
    private readonly IntPtr _bits;
    private bool _disposed;

    public ScreenCapturer(MonitorItem monitor)
    {
        _monitor = monitor;
        Width = monitor.Width;
        Height = monitor.Height;
        Stride = Width * 4;

        IntPtr screenDc = GetDC(IntPtr.Zero);
        try
        {
            _memDc = CreateCompatibleDC(screenDc);
            var header = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = Width,
                biHeight = -Height, // top-down
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            };
            _dib = CreateDIBSection(screenDc, ref header, 0, out _bits, IntPtr.Zero, 0);
            if (_dib == IntPtr.Zero || _bits == IntPtr.Zero)
                throw new InvalidOperationException("Не удалось создать буфер захвата экрана.");
            _oldBitmap = SelectObject(_memDc, _dib);
        }
        catch
        {
            if (_dib != IntPtr.Zero)
            {
                DeleteObject(_dib);
                _dib = IntPtr.Zero;
            }
            if (_memDc != IntPtr.Zero)
            {
                DeleteDC(_memDc);
                _memDc = IntPtr.Zero;
            }
            throw;
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public int BufferSize => Stride * Height;

    /// <summary>Copies the current screen into <paramref name="destination"/>. Returns false if the desktop is not capturable (lock screen, UAC).</summary>
    public bool CaptureInto(byte[] destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        IntPtr screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
            return false;
        try
        {
            if (!BitBlt(_memDc, 0, 0, Width, Height, screenDc, _monitor.Left, _monitor.Top, SRCCOPY))
                return false;
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, screenDc);
        }

        DrawCursor();
        GdiFlush();
        Marshal.Copy(_bits, destination, 0, BufferSize);
        return true;
    }

    private void DrawCursor()
    {
        var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref ci) || (ci.flags & CURSOR_SHOWING) == 0 || ci.hCursor == IntPtr.Zero)
            return;

        int x = ci.ptScreenPos.X - _monitor.Left;
        int y = ci.ptScreenPos.Y - _monitor.Top;
        if (x < -64 || y < -64 || x > Width || y > Height)
            return;

        if (GetIconInfo(ci.hCursor, out var ii))
        {
            x -= ii.xHotspot;
            y -= ii.yHotspot;
            if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
            if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
        }

        DrawIconEx(_memDc, x, y, ci.hCursor, 0, 0, 0, IntPtr.Zero, DI_NORMAL);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        SelectObject(_memDc, _oldBitmap);
        DeleteObject(_dib);
        DeleteDC(_memDc);
    }
}

public static class FrameEncoder
{
    public static byte[] EncodeJpeg(byte[] bgra, int width, int height, int stride, int maxHeight, int quality)
    {
        BitmapSource source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, bgra, stride);

        if (height > maxHeight)
        {
            double scale = (double)maxHeight / height;
            var scaled = new TransformedBitmap(source, new ScaleTransform(scale, scale));
            source = scaled;
        }

        var encoder = new JpegBitmapEncoder { QualityLevel = Math.Clamp(quality, 10, 95) };
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var ms = new MemoryStream(256 * 1024);
        encoder.Save(ms);
        return ms.ToArray();
    }
}
