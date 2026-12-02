using System.Diagnostics;
using LanVoice.Core.Session;

namespace LanVoice.App.Sharing;

/// <summary>Captures a monitor or window at a fixed rate and pushes JPEG pictures into a screen-share session.</summary>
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
            using var source = _target.CreateSource();
            byte[] latest = [];
            int latestWidth = 0, latestHeight = 0, latestStride = 0;
            bool dirty = false;
            var interval = TimeSpan.FromMilliseconds(1000.0 / Math.Max(1, _preset.Fps));
            var sw = new Stopwatch();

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
                    // A static screen costs nothing: only changed pictures are encoded and sent.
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
                    byte[] jpeg = FrameEncoder.EncodeJpeg(latest, latestWidth, latestHeight, latestStride, _preset.MaxHeight, _preset.JpegQuality);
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
