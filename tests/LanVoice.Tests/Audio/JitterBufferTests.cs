using LanVoice.Core.Audio;

namespace LanVoice.Tests.Audio;

public class JitterBufferTests
{
    [Fact]
    public void PushAndPop_PrebuffersThenReordersOutOfOrderFrames()
    {
        var jb = new JitterBuffer(prebufferFrames: 2, maxFrames: 8);

        jb.Push(10, new byte[] { 10 });
        Assert.Equal(JitterPopStatus.Buffering, jb.PopNext().Status);

        jb.Push(12, new byte[] { 12 });
        // Now count is 2 -> prebuffer reached, expects seq 10 first
        var first = jb.PopNext();
        Assert.Equal(JitterPopStatus.Frame, first.Status);
        Assert.Equal(new byte[] { 10 }, first.Payload);

        // Seq 11 missing, but 12 is already present -> MissingWithFec
        var second = jb.PopNext();
        Assert.Equal(JitterPopStatus.MissingWithFec, second.Status);
        Assert.Equal(new byte[] { 12 }, second.NextPayloadForFec);

        // Now seq 12 pops cleanly
        var third = jb.PopNext();
        Assert.Equal(JitterPopStatus.Frame, third.Status);
        Assert.Equal(new byte[] { 12 }, third.Payload);
    }

    [Fact]
    public void Push_CapsBufferAtMaxFramesByDroppingOldest()
    {
        var jb = new JitterBuffer(prebufferFrames: 2, maxFrames: 8);
        for (uint seq = 1; seq <= 12; seq++)
            jb.Push(seq, new byte[] { (byte)seq });

        Assert.True(jb.BufferedCount <= 8);
        var pop = jb.PopNext();
        Assert.Equal(JitterPopStatus.Frame, pop.Status);
        Assert.True(pop.Payload![0] >= 5);
    }
}
