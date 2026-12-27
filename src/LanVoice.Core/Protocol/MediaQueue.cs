using System.Runtime.CompilerServices;

namespace LanVoice.Core.Protocol;

/// <summary>
/// Outgoing screen-share frames for one TCP writer: audio packets are queued in order (bounded),
/// JPEG keeps only the newest picture, and H.264 preserves decode order with congestion recovery at keyframes.
/// Audio always goes first, so video never starves sound.
/// </summary>
public sealed class MediaQueue : IDisposable
{
    private const int MaxH264Frames = 64;

    private readonly Queue<byte[]> _audio = new();
    private readonly Queue<byte[]> _h264 = new();
    private readonly object _sync = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly int _maxAudioPackets;
    private byte[]? _video;
    private int _droppedAudioPackets;
    private int _signaled;
    private bool _awaitingH264Keyframe;
    private bool _completed;
    private int _disposed;

    public MediaQueue(int maxAudioPackets = 50) => _maxAudioPackets = Math.Max(1, maxAudioPackets);

    public bool HasPendingVideo
    {
        get
        {
            lock (_sync)
                return _video != null || _h264.Count > 0;
        }
    }

    public bool IsCompleted
    {
        get
        {
            lock (_sync)
                return _completed;
        }
    }

    public int DroppedAudioPackets => Volatile.Read(ref _droppedAudioPackets);

    /// <summary>Accepts a wrapped media frame (see <see cref="MediaFrame"/>). Returns false for unknown kinds.</summary>
    public bool Push(byte[] frame)
    {
        if (!MediaFrame.TryGetKind(frame, out var kind))
            return false;

        lock (_sync)
        {
            if (_completed)
                return false;

            if (kind == MediaFrameKind.Audio)
            {
                _audio.Enqueue(frame);
                if (_audio.Count > _maxAudioPackets)
                {
                    _audio.Dequeue();
                    Interlocked.Increment(ref _droppedAudioPackets);
                }
            }
            else if (kind == MediaFrameKind.VideoH264)
            {
                bool isKey = MediaFrame.IsH264Keyframe(frame);
                if (isKey)
                {
                    if (_awaitingH264Keyframe || _h264.Count >= MaxH264Frames)
                        _h264.Clear();
                    _awaitingH264Keyframe = false;
                    _h264.Enqueue(frame);
                }
                else
                {
                    if (_awaitingH264Keyframe)
                        return true;
                    if (_h264.Count >= MaxH264Frames)
                    {
                        _h264.Clear();
                        _awaitingH264Keyframe = true;
                        return true;
                    }
                    _h264.Enqueue(frame);
                }
            }
            else
            {
                _video = frame;
            }
        }

        Signal();
        return true;
    }

    public void Complete()
    {
        lock (_sync)
        {
            if (_completed)
                return;
            _completed = true;
        }
        Signal();
    }

    private void Signal()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        if (Interlocked.Exchange(ref _signaled, 1) == 0)
        {
            try { _signal.Release(); }
            catch (ObjectDisposedException) { }
        }
    }

    public void Dispose()
    {
        Complete();
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try { _signal.Dispose(); }
            catch { }
        }
    }

    public async IAsyncEnumerable<byte[]> ReadAllAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        while (true)
        {
            await _signal.WaitAsync(ct).ConfigureAwait(false);
            Interlocked.Exchange(ref _signaled, 0);

            while (true)
            {
                byte[]? next = null;
                bool done = false;

                lock (_sync)
                {
                    if (_audio.Count > 0)
                        next = _audio.Dequeue();
                    else if (_h264.Count > 0)
                        next = _h264.Dequeue();
                    else if (_video != null)
                    {
                        next = _video;
                        _video = null;
                    }
                    else if (_completed)
                    {
                        done = true;
                    }
                }

                if (next != null)
                    yield return next;
                else if (done)
                    yield break;
                else
                    break;
            }
        }
    }
}
