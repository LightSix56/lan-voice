using LanVoice.Core.Audio;

namespace LanVoice.Tests.Audio;

public class AudioMixerTests
{
    [Fact]
    public void MixInto_ScalesPerPeerVolumeAndSoftLimitsPeaks()
    {
        float[] a = Enumerable.Repeat(0.6f, AudioConstants.FrameSamples).ToArray();
        float[] b = Enumerable.Repeat(0.6f, AudioConstants.FrameSamples).ToArray();
        float[] output = new float[AudioConstants.FrameSamples];

        AudioMixer.MixInto(output,
        [
            new MixerInput(a, 1.0f),
            new MixerInput(b, 2.0f) // 0.6 + 1.2 = 1.8 -> soft limited < 1.0
        ]);

        Assert.InRange(output[0], 0.8f, 0.99999f);
    }

    [Fact]
    public void MixInto_AllowsUpTo1000PercentGainAndSoftLimits()
    {
        float[] quiet = Enumerable.Repeat(0.2f, AudioConstants.FrameSamples).ToArray();
        float[] output = new float[AudioConstants.FrameSamples];

        // 0.2 * 10.0 = 2.0 -> soft limited above 0.8 (if clamped at 2.0f, 0.2 * 2.0 = 0.4)
        AudioMixer.MixInto(output, [new MixerInput(quiet, 10.0f)]);
        Assert.InRange(output[0], 0.85f, 1.0f);
        Assert.True(output[0] < 1.0f);

        // Above 10.0f must still clamp at 10.0f (0.05 * 10 = 0.5, not 0.05 * 20 = 1.0)
        float[] veryQuiet = Enumerable.Repeat(0.05f, AudioConstants.FrameSamples).ToArray();
        AudioMixer.MixInto(output, [new MixerInput(veryQuiet, 20.0f)]);
        Assert.Equal(0.5f, output[0], precision: 4);
    }

    [Fact]
    public void SoftLimit_LeavesNormalSpeechLinearBelow08()
    {
        Assert.Equal(0.5f, AudioMixer.SoftLimit(0.5f), precision: 5);
        Assert.Equal(-0.75f, AudioMixer.SoftLimit(-0.75f), precision: 5);
        Assert.True(AudioMixer.SoftLimit(3.0f) < 1.0f);
        Assert.True(AudioMixer.SoftLimit(-3.0f) > -1.0f);
    }
}
