using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using static LanVoice.App.Sharing.NativeMethods;

namespace LanVoice.App.Sharing;

/// <summary>
/// GPU-only monitor capture via DXGI Desktop Duplication (<see cref="IDXGIOutputDuplication"/>).
/// Keeps the captured frame in a GPU <see cref="ID3D11Texture2D"/> and overlays the Windows cursor via GDI DC
/// without copying the full desktop framebuffer to CPU memory.
/// </summary>
internal sealed class DxgiScreenCapturer : IDisposable
{
    private const int DXGI_ERROR_WAIT_TIMEOUT = unchecked((int)0x887A0027);
    private const int DXGI_ERROR_ACCESS_LOST = unchecked((int)0x887A0026);

    private readonly MonitorItem _monitor;
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGIOutputDuplication? _duplication;
    private ID3D11Texture2D? _desktopCopy;
    private ID3D11Texture2D? _renderTexture;
    private bool _hasDesktopFrame;
    private int _lastCursorX = int.MinValue;
    private int _lastCursorY = int.MinValue;
    private IntPtr _lastHCursor;
    private bool _lastCursorVisible;
    private bool _disposed;

    public DxgiScreenCapturer(MonitorItem monitor)
    {
        _monitor = monitor;
        Initialize();
    }

    public int Width => _monitor.Width;
    public int Height => _monitor.Height;
    public ID3D11Device Device => _device ?? throw new ObjectDisposedException(nameof(DxgiScreenCapturer));
    public ID3D11Texture2D? Texture => _renderTexture;
    public bool HasFrame => _hasDesktopFrame;

    private void Initialize()
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
        {
            using (adapter)
            {
                for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
                {
                    using (output)
                    {
                        var desc = output.Description;
                        var r = desc.DesktopCoordinates;
                        if (r.Left == _monitor.Left && r.Top == _monitor.Top &&
                            (r.Right - r.Left) == _monitor.Width && (r.Bottom - r.Top) == _monitor.Height)
                        {
                            FeatureLevel[] levels = [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0];
                            D3D11.D3D11CreateDevice(
                                adapter,
                                DriverType.Unknown,
                                DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                                levels,
                                out var dev,
                                out _,
                                out var ctx).CheckError();

                            _device = dev!;
                            _context = ctx!;
                            using (var mt = _device.QueryInterfaceOrNull<ID3D11Multithread>())
                                mt?.SetMultithreadProtected(true);

                            try
                            {
                                using var output1 = output.QueryInterface<IDXGIOutput1>();
                                _duplication = output1.DuplicateOutput(_device);

                                var texDesc = new Texture2DDescription
                                {
                                    Width = (uint)_monitor.Width,
                                    Height = (uint)_monitor.Height,
                                    MipLevels = 1,
                                    ArraySize = 1,
                                    Format = Format.B8G8R8A8_UNorm,
                                    SampleDescription = new SampleDescription(1, 0),
                                    Usage = ResourceUsage.Default,
                                    BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource
                                };
                                _desktopCopy = _device.CreateTexture2D(texDesc);

                                texDesc.MiscFlags = ResourceOptionFlags.GdiCompatible;
                                _renderTexture = _device.CreateTexture2D(texDesc);
                                return;
                            }
                            catch
                            {
                                _duplication?.Dispose();
                                _duplication = null;
                                _renderTexture?.Dispose();
                                _renderTexture = null;
                                _desktopCopy?.Dispose();
                                _desktopCopy = null;
                                _context?.Dispose();
                                _context = null;
                                _device?.Dispose();
                                _device = null;
                                throw;
                            }
                        }
                    }
                }
            }
        }

        throw new InvalidOperationException("Монитор не найден среди DXGI выходов.");
    }

    /// <summary>
    /// Acquires the latest GPU desktop texture if the screen or cursor changed.
    /// Returns false when nothing changed since the previous frame (or if desktop is temporarily unavailable).
    /// </summary>
    public bool TryCapture(out bool accessLost)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        accessLost = false;
        if (_duplication == null || _context == null || _desktopCopy == null || _renderTexture == null)
        {
            accessLost = true;
            return false;
        }

        bool desktopUpdated = false;
        OutduplFrameInfo frameInfo = default;
        IDXGIResource? resource = null;

        try
        {
            uint waitMs = _hasDesktopFrame ? 0u : 50u;
            var hr = _duplication.AcquireNextFrame(waitMs, out frameInfo, out resource);
            if (hr.Code == DXGI_ERROR_WAIT_TIMEOUT)
            {
                // Desktop pixels unchanged; if first frame hasn't arrived yet, seed once via GDI so static desktops show immediately.
                if (!_hasDesktopFrame && SeedInitialFrameFromGdi())
                {
                    _hasDesktopFrame = true;
                    desktopUpdated = true;
                }
            }
            else if (hr.Code == DXGI_ERROR_ACCESS_LOST)
            {
                accessLost = true;
                return false;
            }
            else if (hr.Failure)
            {
                accessLost = true;
                return false;
            }
            else if (resource != null)
            {
                try
                {
                    if (frameInfo.LastPresentTime != 0 || !_hasDesktopFrame)
                    {
                        using var frameTex = resource.QueryInterface<ID3D11Texture2D>();
                        _context.CopyResource(_desktopCopy, frameTex);
                        _hasDesktopFrame = true;
                        desktopUpdated = true;
                    }
                }
                finally
                {
                    resource.Dispose();
                    _duplication.ReleaseFrame();
                }
            }
        }
        catch (SharpGenException)
        {
            accessLost = true;
            return false;
        }

        if (!_hasDesktopFrame)
            return false;

        bool cursorMoved = TryQueryCursor(out bool cursorVisible, out IntPtr hCursor, out int cx, out int cy);
        if (!desktopUpdated && !cursorMoved)
            return false;

        try
        {
            _context.CopyResource(_renderTexture, _desktopCopy);
            if (cursorVisible && hCursor != IntPtr.Zero)
            {
                using var surf = _renderTexture.QueryInterface<IDXGISurface1>();
                IntPtr hdc = surf.GetDC(false);
                try
                {
                    DrawIconEx(hdc, cx, cy, hCursor, 0, 0, 0, IntPtr.Zero, DI_NORMAL);
                }
                finally
                {
                    surf.ReleaseDC(null);
                }
            }
        }
        catch (SharpGenException)
        {
            accessLost = true;
            return false;
        }

        return true;
    }

    private bool SeedInitialFrameFromGdi()
    {
        if (_desktopCopy == null || _context == null || _device == null)
            return false;

        try
        {
            using var gdi = new ScreenCapturer(_monitor);
            byte[] buf = new byte[gdi.BufferSize];
            if (!gdi.CaptureInto(buf))
                return false;

            GCHandle pin = GCHandle.Alloc(buf, GCHandleType.Pinned);
            try
            {
                _context.UpdateSubresource(_desktopCopy, 0u, null, pin.AddrOfPinnedObject(), (uint)gdi.Stride, 0u);
            }
            finally
            {
                pin.Free();
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private bool TryQueryCursor(out bool visible, out IntPtr hCursor, out int x, out int y)
    {
        visible = false;
        hCursor = IntPtr.Zero;
        x = 0;
        y = 0;

        var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (GetCursorInfo(ref ci) && (ci.flags & CURSOR_SHOWING) != 0 && ci.hCursor != IntPtr.Zero)
        {
            int px = ci.ptScreenPos.X - _monitor.Left;
            int py = ci.ptScreenPos.Y - _monitor.Top;
            if (px >= -64 && py >= -64 && px <= _monitor.Width && py <= _monitor.Height)
            {
                if (GetIconInfo(ci.hCursor, out var ii))
                {
                    px -= ii.xHotspot;
                    py -= ii.yHotspot;
                    if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
                    if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
                }
                visible = true;
                hCursor = ci.hCursor;
                x = px;
                y = py;
            }
        }

        bool changed = visible != _lastCursorVisible ||
                       (visible && (x != _lastCursorX || y != _lastCursorY || hCursor != _lastHCursor));
        _lastCursorVisible = visible;
        _lastCursorX = x;
        _lastCursorY = y;
        _lastHCursor = hCursor;
        return changed;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _duplication?.Dispose();
        _renderTexture?.Dispose();
        _desktopCopy?.Dispose();
        _context?.Dispose();
        _device?.Dispose();
    }
}
