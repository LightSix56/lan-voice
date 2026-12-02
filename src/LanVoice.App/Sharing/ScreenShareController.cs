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
        const int maxRecoverAttempts = 5;
        const int recoverDelayMs = 200;

        DxgiScreenCapturer? dxgi = null;
        H264VideoEncoder? encoder = null;

        try
        {
            if (!TryOpenDxgiSession(monitor, out dxgi, out encoder))
                return false; // Fall back to GDI / software source

            var interval = TimeSpan.FromMilliseconds(1000.0 / Math.Max(1, _preset.Fps));
            var sw = new Stopwatch();
            int keyframeInterval = Math.Max(15, _preset.Fps * 2);
            int framesSinceKey = keyframeInterval;
            bool dirty = false;

            while (!_stop && _session.IsActive)
            {
                sw.Restart();

                if (dxgi == null || encoder == null)
                    return _stop || !_session.IsActive;

                if (dxgi.TryCapture(out bool accessLost))
                {
                    dirty = true;
                }
                else if (accessLost)
                {
                    // Always dispose encoder (IMFDXGIDeviceManager + D3D11VideoConverter) before dxgi.Device.
                    encoder.Dispose();
                    encoder = null;
                    dxgi.Dispose();
                    dxgi = null;

                    bool recovered = false;
                    for (int attempt = 0; attempt < maxRecoverAttempts && !_stop && _session.IsActive; attempt++)
                    {
                        Thread.Sleep(recoverDelayMs);
                        if (_stop || !_session.IsActive)
                            break;

                        if (TryOpenDxgiSession(monitor, out dxgi, out encoder))
                        {
                            framesSinceKey = keyframeInterval;
                            dirty = false;
                            recovered = true;
                            break;
                        }
                    }

                    if (!recovered)
                        return _stop || !_session.IsActive;

                    continue;
                }

                if (dirty && dxgi.Texture != null && _session.IsReadyForVideo)
                {
                    bool forceKey = framesSinceKey >= keyframeInterval;
                    var packets = encoder.EncodeTexture(dxgi.Texture, dxgi.Width, dxgi.Height, forceKey);
                    foreach (var pkt in packets)
                    {
                        _session.TrySendH264(pkt.IsKeyframe, pkt.Data);
                        framesSinceKey = pkt.IsKeyframe ? 0 : framesSinceKey + 1;
                    }
                    dirty = false;
                }

                var remaining = interval - sw.Elapsed;
                if (remaining > TimeSpan.Zero)
                    Thread.Sleep(remaining);
            }

            return true;
        }
        finally
        {
            encoder?.Dispose();
            dxgi?.Dispose();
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
        var interval = TimeSpan.FromMilliseconds(1000.0 / Math.Max(1, _preset.Fps));
        var sw = new Stopwatch();

        H264VideoEncoder? encoder = null;
        int encSrcW = 0, encSrcH = 0;
        bool h264Supported = true;
        int keyframeInterval = Math.Max(15, _preset.Fps * 2);
        int framesSinceKey = keyframeInterval;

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

                if (source.Capture())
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

                if (dirty && _session.IsReadyForVideo)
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
                            }

                            bool forceKey = framesSinceKey >= keyframeInterval;
                            var packets = encoder.EncodeBgra(latest, latestWidth, latestHeight, latestStride, forceKey);
                            foreach (var pkt in packets)
                            {
                                _session.TrySendH264(pkt.IsKeyframe, pkt.Data);
                                framesSinceKey = pkt.IsKeyframe ? 0 : framesSinceKey + 1;
                            }
                            dirty = false;
                        }
                        catch
                        {
                            encoder?.Dispose();
                            encoder = null;
                            h264Supported = false;
                        }
                    }

                    if (!h264Supported)
                    {
                        byte[] jpeg = FrameEncoder.EncodeJpeg(latest, latestWidth, latestHeight, latestStride, _preset.MaxHeight, _preset.JpegQuality);
                        if (_session.TrySendVideo(jpeg))
                            dirty = false;
                    }
                }

                var remaining = interval - sw.Elapsed;
                if (remaining > TimeSpan.Zero)
                    Thread.Sleep(remaining);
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
        await _session.DisposeAsync().ConfigureAwait(false);
        if (_thread.IsAlive && Thread.CurrentThread != _thread)
            await Task.Run(() => _thread.Join(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
    }
}
