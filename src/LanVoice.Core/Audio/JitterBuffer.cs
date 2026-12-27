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
    byte[]? NextPayloadForFec,
    byte[]? DriftTrimmedPayload = null);

public sealed class JitterBuffer
{
    private sealed class SerialUIntComparer : IComparer<uint>
    {
        public static readonly SerialUIntComparer Instance = new();
        public int Compare(uint x, uint y) => x == y ? 0 : (unchecked((int)(x - y)) < 0 ? -1 : 1);
    }

    private static bool SeqBefore(uint a, uint b) => a != b && unchecked((int)(a - b)) < 0;
    private static bool SeqAfter(uint a, uint b) => a != b && unchecked((int)(a - b)) > 0;
    private static uint SeqDistance(uint newer, uint older) => unchecked(newer - older);

    private const int DefaultMaxTargetFrames = 6;

    private readonly int _prebufferFrames;
    private readonly int _maxFrames;
    private readonly int _resetMissingFrames;
    private readonly bool _adaptive;
    private readonly SortedDictionary<uint, byte[]> _frames = new(SerialUIntComparer.Instance);
    private readonly object _sync = new();

    private bool _started;
    private uint _nextSeq;
    private int _consecutiveMissing;
    private int _targetFrames;
    private int _excessPops;
    private int _stablePops;

    public JitterBuffer()
        : this(prebufferFrames: 3, maxFrames: 16, resetMissingFrames: 15, adaptive: true)
    {
    }

    public JitterBuffer(int prebufferFrames, int maxFrames)
        : this(prebufferFrames, maxFrames, resetMissingFrames: 5, adaptive: false)
    {
    }

    public JitterBuffer(int prebufferFrames, int maxFrames, int resetMissingFrames, bool adaptive)
    {
        _prebufferFrames = Math.Max(1, prebufferFrames);
        _maxFrames = Math.Max(_prebufferFrames + 1, maxFrames);
        _resetMissingFrames = Math.Max(1, resetMissingFrames);
        _adaptive = adaptive;
        _targetFrames = _prebufferFrames;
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
            if (_started && SeqBefore(sequence, _nextSeq))
            {
                if (_adaptive && SeqDistance(_nextSeq, sequence) <= 12)
                {
                    _targetFrames = Math.Min(Math.Min(DefaultMaxTargetFrames, _maxFrames - 2), _targetFrames + 1);
                    _stablePops = 0;
                }
                return; // Too late
            }

            _frames[sequence] = payload.ToArray();

            while (_frames.Count > _maxFrames)
            {
                uint oldest = _frames.Keys.First();
                _frames.Remove(oldest);
                if (_started && !SeqBefore(oldest, _nextSeq))
                    _nextSeq = unchecked(oldest + 1);
            }
        }
    }

    public JitterFramePop PopNext()
    {
        lock (_sync)
        {
            if (_started && _frames.Count > 0)
            {
                uint oldest = _frames.Keys.First();
                if (SeqAfter(oldest, _nextSeq) && SeqDistance(oldest, _nextSeq) > (uint)_maxFrames)
                {
                    // New talkspurt jumped ahead after a pause: resynchronize instead of emitting PLC frames.
                    _started = false;
                    _excessPops = 0;
                    _consecutiveMissing = 0;
                }
            }

            if (!_started)
            {
                int startTarget = _adaptive ? _targetFrames : _prebufferFrames;
                if (_frames.Count < startTarget)
                {
                    if (!_adaptive || _frames.Count < _prebufferFrames ||
                        (SeqDistance(_frames.Keys.Last(), _frames.Keys.First()) + 1) < (uint)startTarget)
                        return new JitterFramePop(JitterPopStatus.Buffering, null, null);
                }

                _nextSeq = _frames.Keys.First();
                _started = true;
                _consecutiveMissing = 0;
                _excessPops = 0;
            }

            if (_frames.Remove(_nextSeq, out byte[]? payload))
            {
                _nextSeq = unchecked(_nextSeq + 1);
                _consecutiveMissing = 0;
                byte[]? driftTrimmed = null;

                if (_adaptive)
                {
                    if (_frames.Count > _targetFrames + 3)
                    {
                        _excessPops++;
                        if (_excessPops >= 50)
                        {
                            // Compensate for slight sender/receiver clock drift while returning the skipped
                            // Opus packet so the decoder can advance its state and crossfade click-free.
                            if (_frames.Remove(_nextSeq, out driftTrimmed))
                                _nextSeq = unchecked(_nextSeq + 1);
                            _excessPops = 0;
                        }
                    }
                    else
                    {
                        _excessPops = 0;
                    }

                    _stablePops++;
                    if (_stablePops >= 250)
                    {
                        _targetFrames = Math.Max(_prebufferFrames, _targetFrames - 1);
                        _stablePops = 0;
                    }
                }

                return new JitterFramePop(JitterPopStatus.Frame, payload, null, driftTrimmed);
            }

            // Check if talkspurt ended and a much newer frame arrived
            if (_frames.Count == 0)
            {
                _consecutiveMissing++;
                if (_consecutiveMissing >= _resetMissingFrames)
                {
                    _started = false;
                    _excessPops = 0;
                    return new JitterFramePop(JitterPopStatus.Buffering, null, null);
                }
                return new JitterFramePop(JitterPopStatus.Missing, null, null);
            }

            if (_adaptive)
            {
                _targetFrames = Math.Min(Math.Min(DefaultMaxTargetFrames, _maxFrames - 2), _targetFrames + 1);
                _stablePops = 0;
                _excessPops = 0;
            }

            uint seqToCheck = _nextSeq;
            _nextSeq = unchecked(_nextSeq + 1);
            _consecutiveMissing++;

            if (_frames.TryGetValue(unchecked(seqToCheck + 1), out byte[]? nextPayload))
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
            _targetFrames = _prebufferFrames;
            _excessPops = 0;
            _stablePops = 0;
        }
    }
}
