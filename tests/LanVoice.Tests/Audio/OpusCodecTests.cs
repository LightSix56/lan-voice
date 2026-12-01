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

    [Fact]
    public void Decode_WithDecodeFecTrue_RecoversAudibleAudioForLostPreviousFrame()
    {
        using var codec = new OpusCodec();
        float[] input = new float[AudioConstants.FrameSamples];
        byte[] encoded = new byte[AudioConstants.MaxOpusPayloadBytes];
        float[] decoded = new float[AudioConstants.FrameSamples];

        int sampleIndex = 0;
        int lastEncodedBytes = 0;
        for (int f = 0; f < 10; f++)
        {
            for (int i = 0; i < input.Length; i++, sampleIndex++)
                input[i] = 0.5f * MathF.Sin(2f * MathF.PI * 440f * sampleIndex / AudioConstants.SampleRate);

            lastEncodedBytes = codec.Encode(input, encoded);
            // Simulate losing frame 8 and decoding frame 9 with FEC instead
            if (f < 8)
                codec.Decode(encoded.AsSpan(0, lastEncodedBytes), decoded);
        }

        float[] fecDecoded = new float[AudioConstants.FrameSamples];
        int fecSamples = codec.Decode(encoded.AsSpan(0, lastEncodedBytes), fecDecoded, decodeFec: true);
        Assert.Equal(AudioConstants.FrameSamples, fecSamples);

        double fecRms = Math.Sqrt(fecDecoded.Average(s => (double)s * s));
        Assert.True(fecRms > 0.05, $"Expected audible RMS from FEC recovery, got {fecRms}");
    }
}
