using LanVoice.Core.Audio;

namespace LanVoice.Tests.Audio;

public class VoiceActivityDetectorTests
{
    [Fact]
    public void ProcessFrame_TriggersAboveThresholdAndHoldsForHangoverFrames()
    {
        var vad = new VoiceActivityDetector(thresholdPercent: 20, hangoverFrames: 13);
        float[] loud = Enumerable.Repeat(0.25f, AudioConstants.FrameSamples).ToArray();
        float[] silence = new float[AudioConstants.FrameSamples];

        Assert.True(vad.ProcessFrame(loud));
        Assert.True(vad.LastLevelPercent > 20f);

        // Must remain active for 13 silent hangover frames
        for (int i = 0; i < 13; i++)
            Assert.True(vad.ProcessFrame(silence), $"Expected hangover frame {i + 1} to stay active");

        // 14th silent frame turns inactive
        Assert.False(vad.ProcessFrame(silence));
    }

    [Fact]
    public void ProcessFrame_ThresholdZeroAlwaysActiveAndHundredNeverOnNormalSpeech()
    {
        var vadZero = new VoiceActivityDetector(thresholdPercent: 0, hangoverFrames: 13);
        Assert.True(vadZero.ProcessFrame(new float[AudioConstants.FrameSamples]));

        var vadMax = new VoiceActivityDetector(thresholdPercent: 100, hangoverFrames: 13);
        float[] speech = Enumerable.Repeat(0.3f, AudioConstants.FrameSamples).ToArray();
        Assert.False(vadMax.ProcessFrame(speech));
    }

    [Fact]
    public void Reset_ClearsHangoverLastLevelAndIsActiveTransitionsAccurately()
    {
        var vad = new VoiceActivityDetector(thresholdPercent: 20, hangoverFrames: 2);
        float[] loud = Enumerable.Repeat(0.25f, AudioConstants.FrameSamples).ToArray();
        float[] silence = new float[AudioConstants.FrameSamples];

        Assert.False(vad.IsActive);
        Assert.Equal(0f, vad.LastLevelPercent);

        Assert.True(vad.ProcessFrame(loud));
        Assert.True(vad.IsActive);
        Assert.True(vad.LastLevelPercent > 20f);

        // Hangover frame 1 keeps IsActive true
        Assert.True(vad.ProcessFrame(silence));
        Assert.True(vad.IsActive);

        // Reset clears hangover and LastLevelPercent immediately
        vad.Reset();
        Assert.False(vad.IsActive);
        Assert.Equal(0f, vad.LastLevelPercent);
        Assert.False(vad.ProcessFrame(silence));
        Assert.False(vad.IsActive);

        // Full hangover expiration transitions IsActive back to false
        Assert.True(vad.ProcessFrame(loud));
        Assert.True(vad.IsActive);
        Assert.True(vad.ProcessFrame(silence));
        Assert.True(vad.IsActive);
        Assert.True(vad.ProcessFrame(silence));
        Assert.True(vad.IsActive);
        Assert.False(vad.ProcessFrame(silence));
        Assert.False(vad.IsActive);
    }
}
