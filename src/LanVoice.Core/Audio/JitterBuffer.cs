namespace LanVoice.Core.Audio;

public enum JitterPopStatus
{
    Buffering,
    Frame,
    MissingWithFec,
    Missing
}

public readonly record struct JitterFramePop(
    JitterPopStatus Status,
    byte[]? Payload,
    byte[]? NextPayloadForFec);

public sealed class JitterBuffer
{
    private readonly int _prebufferFrames;
    private readonly int _maxFrames;
    private readonly SortedDictionary<uint, byte[]> _frames = new();
    private readonly object _sync = new();

    private bool _started;
    private uint _nextSeq;
    private int _consecutiveMissing;

    public JitterBuffer(int prebufferFrames = 2, int maxFrames = 8)
    {
        _prebufferFrames = Math.Max(1, prebufferFrames);
        _maxFrames = Math.Max(_prebufferFrames + 1, maxFrames);
    }

    public int BufferedCount
    {
        get { lock (_sync) return _frames.Count; }
    }

    public void Push(uint sequence, ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty)
            return;

        lock (_sync)
        {
            if (_started && sequence < _nextSeq)
                return; // Too late

            _frames[sequence] = payload.ToArray();

            while (_frames.Count > _maxFrames)
            {
                uint oldest = _frames.Keys.First();
                _frames.Remove(oldest);
                if (_started && oldest >= _nextSeq)
                    _nextSeq = oldest + 1;
            }
        }
    }

    public JitterFramePop PopNext()
    {
        lock (_sync)
        {
            if (!_started)
            {
                if (_frames.Count < _prebufferFrames)
                    return new JitterFramePop(JitterPopStatus.Buffering, null, null);

                _nextSeq = _frames.Keys.First();
                _started = true;
                _consecutiveMissing = 0;
            }

            if (_frames.Remove(_nextSeq, out byte[]? payload))
            {
                _nextSeq++;
                _consecutiveMissing = 0;
                return new JitterFramePop(JitterPopStatus.Frame, payload, null);
            }

            // Check if talkspurt ended and a much newer frame arrived
            if (_frames.Count == 0)
            {
                _consecutiveMissing++;
                if (_consecutiveMissing >= 5)
                {
                    _started = false;
                    return new JitterFramePop(JitterPopStatus.Buffering, null, null);
                }
                return new JitterFramePop(JitterPopStatus.Missing, null, null);
            }

            uint seqToCheck = _nextSeq;
            _nextSeq++;
            _consecutiveMissing++;

            if (_frames.TryGetValue(seqToCheck + 1, out byte[]? nextPayload))
                return new JitterFramePop(JitterPopStatus.MissingWithFec, null, nextPayload);

            return new JitterFramePop(JitterPopStatus.Missing, null, null);
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _frames.Clear();
            _started = false;
            _nextSeq = 0;
            _consecutiveMissing = 0;
        }
    }
}
