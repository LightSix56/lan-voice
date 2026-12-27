using System.Diagnostics;
using LanVoice.Core.Session;

namespace LanVoice.App.Sharing;

/// <summary>
/// Captures a monitor (DXGI GPU Desktop Duplication with GDI fallback) or window and encodes H.264 on GPU
/// (Media Foundation Hardware MFT, with software H.264 / JPEG fallback).
/// </summary>
public sealed class ScreenShareController : IAsyncDisposable
{
    private readonly IScreenShareSession _session;
    private readonly CaptureTarget _target;
    private readonly SharePreset _preset;
    private readonly Action<string> _onError;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _stopSignal = new(false);
    private volatile bool _stop;

    public ScreenShareController(IScreenShareSession session, CaptureTarget target, SharePreset preset, Action<string> onError)
    {
        _session = session;
        _target = target;
        _preset = preset;
        _onError = onError;
        _thread = new Thread(CaptureLoop)
        {
            IsBackground = true,
            Name = "LanVoice screen capture",
            Priority = ThreadPriority.AboveNormal
        };
    }

    public IScreenShareSession Session => _session;
    public CaptureTarget Target => _target;

    public void Start() => _thread.Start();

    private void CaptureLoop()
    {
        try
        {
            if (_target.Monitor != null)
            {
                if (RunDxgiMonitorLoop(_target.Monitor))
                    return;
            }

            RunSoftwareCaptureLoop();
        }
        catch (Exception ex)
        {
            _onError($"Трансляция остановлена: {ex.Message}");
        }
    }

    private bool RunDxgiMonitorLoop(MonitorItem monitor)
    {
        const int maxRecoverAttempts = 8;
        const int maxTotalRecoveryCycles = 3;
        const long firstKeyframeTimeoutMs = 2500;

        DxgiScreenCapturer? dxgi = null;
        H264VideoEncoder? encoder = null;
        MonitorItem currentMonitor = monitor;

        try
        {
            if (!TryOpenDxgiSession(currentMonitor, out dxgi, out encoder))
                return false; // Fall back to GDI / software source

            var baseInterval = TimeSpan.FromMilliseconds(1000.0 / Math.Max(1, _preset.Fps));
            double adaptiveScale = 1.0;
            var sw = new Stopwatch();
            int keyframeInterval = Math.Max(15, _preset.Fps * 2);
            int framesSinceKey = keyframeInterval;
            bool hasSentKeyframe = false;
            bool dirty = false;
            int consecutiveEncodeFailures = 0;
            int totalRecoveryCycles = 0;
            long firstKeyDeadline = Environment.TickCount64 + firstKeyframeTimeoutMs;

            while (!_stop && _session.IsActive)
            {
                sw.Restart();

                if (dxgi == null || encoder == null)
                    return _stop || !_session.IsActive;

                bool needRecover = false;
                if (dxgi.TryCapture(out bool accessLost))
                {
                    dirty = true;
                }
                else if (accessLost)
                {
                    needRecover = true;
                }

                if (!needRecover && dxgi.HasFrame && (dirty || !hasSentKeyframe) && dxgi.Texture != null && _session.IsReadyForVideo)
                {
                    try
                    {
                        bool forceKey = framesSinceKey >= keyframeInterval || !hasSentKeyframe;
                        var packets = encoder.EncodeTexture(dxgi.Texture, dxgi.Width, dxgi.Height, forceKey);
                        foreach (var pkt in packets)
                        {
                            _session.TrySendH264(pkt.IsKeyframe, pkt.Data);
                            if (pkt.IsKeyframe)
                            {
                                hasSentKeyframe = true;
                                framesSinceKey = 0;
                            }
                            else
                            {
                                framesSinceKey++;
                            }
                        }

                        // Keep feeding while the async hardware MFT is warming up so static desktops emit an initial keyframe.
                        if (hasSentKeyframe)
                        {
                            dirty = false;
                            consecutiveEncodeFailures = 0;
                            totalRecoveryCycles = 0;
                        }
                    }
                    catch
                    {
                        if (++consecutiveEncodeFailures >= 3)
                            return false; // Fall back to software/GDI capture loop
                        needRecover = true;
                    }
                }

                // Never spin forever without frames if DXGI Desktop Duplication or hardware D3D11 MFT stalls on startup.
                if (!hasSentKeyframe && Environment.TickCount64 >= firstKeyDeadline)
                    return false;

                if (needRecover)
                {
                    if (++totalRecoveryCycles > maxTotalRecoveryCycles)
                        return false; // Fall back to software/GDI capture loop

                    // Always dispose encoder (IMFDXGIDeviceManager + D3D11VideoConverter) before dxgi.Device.
                    encoder.Dispose();
                    encoder = null;
                    dxgi.Dispose();
                    dxgi = null;

                    bool recovered = false;
                    for (int attempt = 0; attempt < maxRecoverAttempts && !_stop && _session.IsActive; attempt++)
                    {
                        int delayMs = attempt < 4 ? 150 : 350;
                        if (_stopSignal.Wait(delayMs))
                            break;
                        if (_stop || !_session.IsActive)
                            break;

                        currentMonitor = ResolveMonitorForRecovery(currentMonitor);
                        if (TryOpenDxgiSession(currentMonitor, out dxgi, out encoder))
                        {
                            framesSinceKey = keyframeInterval;
                            hasSentKeyframe = false;
                            dirty = false;
                            recovered = true;
                            break;
                        }
                    }

                    if (!recovered)
                        return _stop || !_session.IsActive;

                    continue;
                }

                if (!needRecover && dxgi.HasFrame && (dirty || !hasSentKeyframe) && dxgi.Texture != null && !_session.IsReadyForVideo)
                    adaptiveScale = Math.Min(2.0, adaptiveScale + 0.12);
                else if (adaptiveScale > 1.0)
                    adaptiveScale = Math.Max(1.0, adaptiveScale - 0.03);

                var interval = TimeSpan.FromMilliseconds(baseInterval.TotalMilliseconds * adaptiveScale);
                var remaining = interval - sw.Elapsed;
                if (remaining > TimeSpan.Zero)
                    _stopSignal.Wait(remaining);
            }

            return true;
        }
        finally
        {
            encoder?.Dispose();
            dxgi?.Dispose();
        }
    }

    private static MonitorItem ResolveMonitorForRecovery(MonitorItem previous)
    {
        try
        {
            var monitors = ScreenCatalog.EnumerateMonitors();
            if (monitors.Count == 0)
                return previous;

            var exact = monitors.FirstOrDefault(m =>
                m.Left == previous.Left && m.Top == previous.Top &&
                m.Width == previous.Width && m.Height == previous.Height);
            if (exact != null)
                return exact;

            var sameOrigin = monitors.FirstOrDefault(m => m.Left == previous.Left && m.Top == previous.Top);
            if (sameOrigin != null)
                return sameOrigin;

            if (previous.IsPrimary)
            {
                var primary = monitors.FirstOrDefault(m => m.IsPrimary);
                if (primary != null)
                    return primary;
            }

            return monitors[0];
        }
        catch
        {
            return previous;
        }
    }

    private bool TryOpenDxgiSession(MonitorItem monitor, out DxgiScreenCapturer? dxgi, out H264VideoEncoder? encoder)
    {
        dxgi = null;
        encoder = null;
        try
        {
            dxgi = new DxgiScreenCapturer(monitor);
            var (outW, outH) = ComputeTargetSize(dxgi.Width, dxgi.Height, _preset.MaxHeight);
            encoder = new H264VideoEncoder(outW, outH, _preset.Fps, _preset.BitrateBps, dxgi.Device);
            return true;
        }
        catch
        {
            encoder?.Dispose();
            encoder = null;
            dxgi?.Dispose();
            dxgi = null;
            return false;
        }
    }

    private void RunSoftwareCaptureLoop()
    {
        using var source = _target.CreateSource();
        byte[] latest = [];
        int latestWidth = 0, latestHeight = 0, latestStride = 0;
        bool dirty = false;
        var baseInterval = TimeSpan.FromMilliseconds(1000.0 / Math.Max(1, _preset.Fps));
        double adaptiveScale = 1.0;
        var sw = new Stopwatch();

        const long h264FirstKeyframeTimeoutMs = 2500;
        H264VideoEncoder? encoder = null;
        int encSrcW = 0, encSrcH = 0;
        bool h264Supported = true;
        int h264Failures = 0;
        int keyframeInterval = Math.Max(15, _preset.Fps * 2);
        int framesSinceKey = keyframeInterval;
        bool hasSentKeyframe = false;
        long h264FirstKeyDeadline = 0;

        try
        {
            while (!_stop && _session.IsActive)
            {
                sw.Restart();

                if (!source.IsAlive)
                {
                    _onError("Трансляция остановлена: окно закрыто.");
                    return;
                }

                bool captured = false;
                try
                {
                    captured = source.Capture();
                }
                catch
                {
                    // Transient GDI/PrintWindow failure (UAC, resize, display switch): skip frame and retry.
                }

                if (captured && source.Width > 0 && source.Height > 0 && source.PixelBytes > 0)
                {
                    int bytes = source.PixelBytes;
                    var pixels = source.Pixels.AsSpan(0, bytes);
                    // A static screen costs nothing: only changed frames are encoded and sent.
                    if (source.Width != latestWidth || source.Height != latestHeight || !pixels.SequenceEqual(latest))
                    {
                        if (latest.Length != bytes)
                            latest = new byte[bytes];
                        pixels.CopyTo(latest);
                        latestWidth = source.Width;
                        latestHeight = source.Height;
                        latestStride = source.Stride;
                        dirty = true;
                    }
                }

                if ((dirty || (h264Supported && !hasSentKeyframe && latestWidth > 0 && latestHeight > 0)) &&
                    latestWidth > 0 && latestHeight > 0 && _session.IsReadyForVideo)
                {
                    if (h264Supported)
                    {
                        try
                        {
                            if (encoder == null || encSrcW != latestWidth || encSrcH != latestHeight)
                            {
                                encoder?.Dispose();
                                var (outW, outH) = ComputeTargetSize(latestWidth, latestHeight, _preset.MaxHeight);
                                encoder = new H264VideoEncoder(outW, outH, _preset.Fps, _preset.BitrateBps);
                                encSrcW = latestWidth;
                                encSrcH = latestHeight;
                                framesSinceKey = keyframeInterval;
                                hasSentKeyframe = false;
                                h264FirstKeyDeadline = Environment.TickCount64 + h264FirstKeyframeTimeoutMs;
                            }

                            bool forceKey = framesSinceKey >= keyframeInterval || !hasSentKeyframe;
                            var packets = encoder.EncodeBgra(latest, latestWidth, latestHeight, latestStride, forceKey);
                            foreach (var pkt in packets)
                            {
                                _session.TrySendH264(pkt.IsKeyframe, pkt.Data);
                                if (pkt.IsKeyframe)
                                {
                                    hasSentKeyframe = true;
                                    framesSinceKey = 0;
                                }
                                else
                                {
                                    framesSinceKey++;
                                }
                            }
                            h264Failures = 0;
                            if (hasSentKeyframe)
                            {
                                dirty = false;
                            }
                            else if (Environment.TickCount64 >= h264FirstKeyDeadline)
                            {
                                encoder.Dispose();
                                encoder = null;
                                h264Supported = false;
                            }
                        }
                        catch
                        {
                            encoder?.Dispose();
                            encoder = null;
                            hasSentKeyframe = false;
                            if (++h264Failures >= 3 || (h264FirstKeyDeadline > 0 && Environment.TickCount64 >= h264FirstKeyDeadline))
                                h264Supported = false;
                        }
                    }

                    if (!h264Supported)
                    {
                        try
                        {
                            byte[] jpeg = FrameEncoder.EncodeJpeg(latest, latestWidth, latestHeight, latestStride, _preset.MaxHeight, _preset.JpegQuality);
                            if (_session.TrySendVideo(jpeg))
                                dirty = false;
                        }
                        catch
                        {
                            // Skip transient JPEG encoding error and retry next tick.
                        }
                    }
                }

                if (dirty && latestWidth > 0 && latestHeight > 0 && !_session.IsReadyForVideo)
                    adaptiveScale = Math.Min(2.0, adaptiveScale + 0.12);
                else if (adaptiveScale > 1.0)
                    adaptiveScale = Math.Max(1.0, adaptiveScale - 0.03);

                var swInterval = TimeSpan.FromMilliseconds(baseInterval.TotalMilliseconds * adaptiveScale);
                var remaining = swInterval - sw.Elapsed;
                if (remaining > TimeSpan.Zero)
                    _stopSignal.Wait(remaining);
            }
        }
        finally
        {
            encoder?.Dispose();
        }
    }

    internal static (int Width, int Height) ComputeTargetSize(int srcWidth, int srcHeight, int maxHeight)
    {
        if (srcHeight > maxHeight && maxHeight >= 16)
        {
            int outH = maxHeight & ~1;
            int outW = ((int)Math.Round(srcWidth * ((double)outH / srcHeight))) & ~1;
            return (Math.Max(16, outW), Math.Max(16, outH));
        }

        return (Math.Max(16, srcWidth & ~1), Math.Max(16, srcHeight & ~1));
    }

    public async ValueTask DisposeAsync()
    {
        _stop = true;
        _stopSignal.Set();
        await _session.DisposeAsync().ConfigureAwait(false);
        if (_thread.IsAlive && Thread.CurrentThread != _thread)
            await Task.Run(() => _thread.Join(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
        _stopSignal.Dispose();
    }
}
