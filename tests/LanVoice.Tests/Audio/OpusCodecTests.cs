using LanVoice.Core.Audio;

namespace LanVoice.Tests.Audio;

public class OpusCodecTests
{
    [Fact]
    public void EncodeAndDecode_Preserves440HzSineEnergyAndSupportsConcealment()
    {
        using var codec = new OpusCodec();
        float[] input = new float[AudioConstants.FrameSamples];
        for (int i = 0; i < input.Length; i++)
            input[i] = 0.5f * MathF.Sin(2f * MathF.PI * 440f * i / AudioConstants.SampleRate);

        byte[] encoded = new byte[AudioConstants.MaxOpusPayloadBytes];
        float[] decoded = new float[AudioConstants.FrameSamples];

        // Warm up encoder lookahead over a few frames
        int encodedBytes = 0;
        for (int f = 0; f < 4; f++)
        {
            encodedBytes = codec.Encode(input, encoded);
            Assert.InRange(encodedBytes, 2, AudioConstants.MaxOpusPayloadBytes);
            int samples = codec.Decode(encoded.AsSpan(0, encodedBytes), decoded);
            Assert.Equal(AudioConstants.FrameSamples, samples);
        }

        double rms = Math.Sqrt(decoded.Average(s => (double)s * s));
        Assert.True(rms > 0.1, $"Expected audible RMS after Opus roundtrip, got {rms}");

        float[] concealed = new float[AudioConstants.FrameSamples];
        int plcSamples = codec.DecodeConcealment(concealed);
        Assert.Equal(AudioConstants.FrameSamples, plcSamples);
    }
}
