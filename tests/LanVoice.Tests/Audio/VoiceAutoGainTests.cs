using LanVoice.Core.Audio;

namespace LanVoice.Tests.Audio;

public class VoiceAutoGainTests
{
    private static float[] SineFrame(float amplitude)
    {
        float[] frame = new float[AudioConstants.FrameSamples];
        for (int i = 0; i < frame.Length; i++)
            frame[i] = amplitude * MathF.Sin(2f * MathF.PI * 440f * i / AudioConstants.SampleRate);
        return frame;
    }

    private static float ComputeRms(ReadOnlySpan<float> samples)
    {
        double sum = 0;
        for (int i = 0; i < samples.Length; i++)
            sum += (double)samples[i] * samples[i];
        return MathF.Sqrt((float)(sum / samples.Length));
    }

    [Fact]
    public void QuietSpeech_IsBoostedTowardTargetLoudness()
    {
        var agc = new VoiceAutoGain();
        float finalRms = 0f;

        // Simulate a very quiet microphone (~0.015 amplitude, ~ -39 dBFS RMS) over 40 frames (800 ms)
        for (int f = 0; f < 40; f++)
        {
            var frame = SineFrame(0.015f);
            agc.ProcessInPlace(frame, targetPercent: 100);
            finalRms = ComputeRms(frame);
        }

        // Default target RMS is 0.20; quiet speech should be pulled well above 0.14 without clipping.
        Assert.InRange(finalRms, 0.14f, 0.24f);
        Assert.True(agc.CurrentGain > 10f);
    }

    [Fact]
    public void LoudSpeech_IsAttenuatedAndNeverClipsPastCeiling()
    {
        var agc = new VoiceAutoGain();
        float maxPeak = 0f;
        float finalRms = 0f;

        for (int f = 0; f < 25; f++)
        {
            var frame = SineFrame(0.95f);
            agc.ProcessInPlace(frame, targetPercent: 100);
            finalRms = ComputeRms(frame);
            foreach (float s in frame)
                maxPeak = MathF.Max(maxPeak, MathF.Abs(s));
        }

        Assert.True(maxPeak <= 0.96f, $"Peak exceeded safe ceiling: {maxPeak}");
        Assert.InRange(finalRms, 0.16f, 0.26f);
    }

    [Fact]
    public void SilenceBelowFloor_DoesNotPumpGain()
    {
        var agc = new VoiceAutoGain();
        for (int f = 0; f < 30; f++)
        {
            var noise = SineFrame(0.0005f);
            agc.ProcessInPlace(noise, targetPercent: 150);
        }

        Assert.Equal(1.0f, agc.CurrentGain, precision: 3);
    }

    [Fact]
    public void HigherTargetPercent_ProducesLouderOutput()
    {
        var agc100 = new VoiceAutoGain();
        var agc200 = new VoiceAutoGain();
        float rms100 = 0f, rms200 = 0f;

        for (int f = 0; f < 40; f++)
        {
            var f1 = SineFrame(0.03f);
            var f2 = SineFrame(0.03f);
            agc100.ProcessInPlace(f1, targetPercent: 100);
            agc200.ProcessInPlace(f2, targetPercent: 200);
            rms100 = ComputeRms(f1);
            rms200 = ComputeRms(f2);
        }

        Assert.True(rms200 > rms100 * 1.6f, $"Expected 200% target ({rms200:F3}) to be significantly louder than 100% ({rms100:F3})");
    }
}
