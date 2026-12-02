using System.Diagnostics;
using LanVoice.Core.Session;

namespace LanVoice.App.Sharing;

/// <summary>Captures a monitor at a fixed rate and pushes JPEG frames into a screen-share session.</summary>
public sealed class ScreenShareController : IAsyncDisposable
{
    private readonly IScreenShareSession _session;
    private readonly MonitorItem _monitor;
    private readonly SharePreset _preset;
    private readonly Action<string> _onError;
    private readonly Thread _thread;
    private volatile bool _stop;

    public ScreenShareController(IScreenShareSession session, MonitorItem monitor, SharePreset preset, Action<string> onError)
    {
        _session = session;
        _monitor = monitor;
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

    public void Start() => _thread.Start();

    private void CaptureLoop()
    {
        try
        {
            using var capturer = new ScreenCapturer(_monitor);
            byte[] current = new byte[capturer.BufferSize];
            byte[] latest = new byte[capturer.BufferSize];
            bool hasLatest = false;
            bool dirty = false;
            var interval = TimeSpan.FromMilliseconds(1000.0 / Math.Max(1, _preset.Fps));
            var sw = new Stopwatch();

            while (!_stop && _session.IsActive)
            {
                sw.Restart();

                if (capturer.CaptureInto(current))
                {
                    // A static screen costs nothing: only changed frames are encoded and sent.
                    if (!hasLatest || !current.AsSpan().SequenceEqual(latest))
                    {
                        (current, latest) = (latest, current);
                        hasLatest = true;
                        dirty = true;
                    }
                }

                if (dirty && _session.IsReadyForVideo)
                {
                    byte[] jpeg = FrameEncoder.EncodeJpeg(latest, capturer.Width, capturer.Height, capturer.Stride, _preset.MaxHeight, _preset.JpegQuality);
                    if (_session.TrySendVideo(jpeg))
                        dirty = false;
                }

                var remaining = interval - sw.Elapsed;
                if (remaining > TimeSpan.Zero)
                    Thread.Sleep(remaining);
            }
        }
        catch (Exception ex)
        {
            _onError($"Трансляция остановлена: {ex.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop = true;
        await _session.DisposeAsync().ConfigureAwait(false);
        if (_thread.IsAlive && Thread.CurrentThread != _thread)
            await Task.Run(() => _thread.Join(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
    }
}
