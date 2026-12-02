using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace LanVoice.Core.Protocol;

/// <summary>
/// Outgoing screen-share frames for one TCP writer: audio packets are queued in order (bounded),
/// video keeps only the newest picture. Audio always goes first, so a large JPEG never starves sound
/// and a slow link drops stale pictures instead of building latency.
/// </summary>
public sealed class MediaQueue
{
    private readonly ConcurrentQueue<byte[]> _audio = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly int _maxAudioPackets;
    private byte[]? _video;
    private int _audioCount;
    private volatile bool _completed;

    public MediaQueue(int maxAudioPackets = 50) => _maxAudioPackets = Math.Max(1, maxAudioPackets);

    public bool HasPendingVideo => Volatile.Read(ref _video) != null;
    public bool IsCompleted => _completed;
    public int DroppedAudioPackets { get; private set; }

    /// <summary>Accepts a wrapped media frame (see <see cref="MediaFrame"/>). Returns false for unknown kinds.</summary>
    public bool Push(byte[] frame)
    {
        if (_completed || !MediaFrame.TryGetKind(frame, out var kind))
            return false;

        if (kind == MediaFrameKind.Audio)
        {
            _audio.Enqueue(frame);
            if (Interlocked.Increment(ref _audioCount) > _maxAudioPackets && _audio.TryDequeue(out _))
            {
                Interlocked.Decrement(ref _audioCount);
                DroppedAudioPackets++;
            }
        }
        else
        {
            Volatile.Write(ref _video, frame);
        }

        _signal.Release();
        return true;
    }

    public void Complete()
    {
        _completed = true;
        _signal.Release();
    }

    public async IAsyncEnumerable<byte[]> ReadAllAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        while (true)
        {
            await _signal.WaitAsync(ct).ConfigureAwait(false);

            while (_audio.TryDequeue(out var audio))
            {
                Interlocked.Decrement(ref _audioCount);
                yield return audio;
            }

            if (Interlocked.Exchange(ref _video, null) is { } video)
                yield return video;

            if (_completed && _audio.IsEmpty && Volatile.Read(ref _video) == null)
                yield break;
        }
    }
}
