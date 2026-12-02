using Concentus;
using Concentus.Enums;

namespace LanVoice.Core.Audio;

public sealed class OpusCodec : IDisposable
{
    private readonly IOpusEncoder _encoder;
    private readonly IOpusDecoder _decoder;

    public OpusCodec(
        int sampleRate = AudioConstants.SampleRate,
        int channels = AudioConstants.Channels,
        int bitrate = AudioConstants.OpusBitrate)
    {
        _encoder = OpusCodecFactory.CreateEncoder(sampleRate, channels, OpusApplication.OPUS_APPLICATION_VOIP);
        _encoder.Bitrate = bitrate;
        _encoder.UseVBR = true;
        _encoder.UseInbandFEC = true;
        _encoder.PacketLossPercent = 10;
        _encoder.SignalType = OpusSignal.OPUS_SIGNAL_VOICE;
        _encoder.Complexity = 5;

        _decoder = OpusCodecFactory.CreateDecoder(sampleRate, channels);
    }

    public int Encode(ReadOnlySpan<float> pcmSamples, Span<byte> outputBuffer)
    {
        return _encoder.Encode(pcmSamples, AudioConstants.FrameSamples, outputBuffer, outputBuffer.Length);
    }

    public int Decode(ReadOnlySpan<byte> opusPayload, Span<float> pcmOutput, bool decodeFec = false)
    {
        return _decoder.Decode(opusPayload, pcmOutput, AudioConstants.FrameSamples, decodeFec);
    }

    public int DecodeConcealment(Span<float> pcmOutput)
    {
        return _decoder.Decode(ReadOnlySpan<byte>.Empty, pcmOutput, AudioConstants.FrameSamples, false);
    }

    public void Dispose()
    {
        _encoder.Dispose();
        _decoder.Dispose();
    }
}
