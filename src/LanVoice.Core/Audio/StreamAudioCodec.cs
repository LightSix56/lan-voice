using Concentus;
using Concentus.Enums;

namespace LanVoice.Core.Audio;

/// <summary>Opus for screen-share audio: 48 kHz stereo, 20 ms frames, music-oriented settings.</summary>
public sealed class StreamAudioEncoder : IDisposable
{
    public const int SampleRate = 48000;
    public const int Channels = 2;
    public const int FrameSamplesPerChannel = SampleRate / 50; // 20 ms = 960
    public const int FrameFloats = FrameSamplesPerChannel * Channels; // interleaved L/R
    public const int MaxPacketBytes = 1500;

    private readonly IOpusEncoder _encoder;
    private readonly byte[] _buffer = new byte[MaxPacketBytes];

    public StreamAudioEncoder(int bitrate = 128_000)
    {
        _encoder = OpusCodecFactory.CreateEncoder(SampleRate, Channels, OpusApplication.OPUS_APPLICATION_AUDIO);
        _encoder.Bitrate = bitrate;
        _encoder.UseVBR = true;
        _encoder.Complexity = 6;
        _encoder.SignalType = OpusSignal.OPUS_SIGNAL_MUSIC;
    }

    /// <summary>Encodes one 20 ms interleaved stereo frame (<see cref="FrameFloats"/> samples).</summary>
    public byte[] Encode(ReadOnlySpan<float> interleavedStereo)
    {
        if (interleavedStereo.Length != FrameFloats)
            throw new ArgumentException($"Expected {FrameFloats} interleaved samples.", nameof(interleavedStereo));

        int len = _encoder.Encode(interleavedStereo, FrameSamplesPerChannel, _buffer, _buffer.Length);
        return _buffer.AsSpan(0, len).ToArray();
    }

    public void Dispose() => _encoder.Dispose();
}

public sealed class StreamAudioDecoder : IDisposable
{
    private readonly IOpusDecoder _decoder = OpusCodecFactory.CreateDecoder(StreamAudioEncoder.SampleRate, StreamAudioEncoder.Channels);

    /// <summary>Decodes one packet into <paramref name="interleavedStereo"/>; returns samples written (all channels).</summary>
    public int Decode(ReadOnlySpan<byte> packet, Span<float> interleavedStereo)
    {
        if (interleavedStereo.Length < StreamAudioEncoder.FrameFloats)
            throw new ArgumentException("Output buffer too small.", nameof(interleavedStereo));

        int perChannel = _decoder.Decode(packet, interleavedStereo, StreamAudioEncoder.FrameSamplesPerChannel, false);
        return perChannel * StreamAudioEncoder.Channels;
    }

    public void Dispose() => _decoder.Dispose();
}
