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
    public void SoftLimit_LeavesNormalSpeechLinearBelow08()
    {
        Assert.Equal(0.5f, AudioMixer.SoftLimit(0.5f), precision: 5);
        Assert.Equal(-0.75f, AudioMixer.SoftLimit(-0.75f), precision: 5);
        Assert.True(AudioMixer.SoftLimit(3.0f) < 1.0f);
        Assert.True(AudioMixer.SoftLimit(-3.0f) > -1.0f);
    }
}
