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

    [Fact]
    public void PopNext_ReturnsMissingWhenGapHasNoFecAndResetsToBufferingAfterFiveMissingFrames()
    {
        var jb = new JitterBuffer(prebufferFrames: 2, maxFrames: 8);
        jb.Push(1, new byte[] { 1 });
        jb.Push(4, new byte[] { 4 });

        Assert.Equal(JitterPopStatus.Frame, jb.PopNext().Status);   // seq 1, _nextSeq -> 2
        Assert.Equal(JitterPopStatus.Missing, jb.PopNext().Status); // seq 2 missing, seq 3 not present -> Missing
        Assert.Equal(JitterPopStatus.MissingWithFec, jb.PopNext().Status); // seq 3 missing, seq 4 present -> MissingWithFec
        Assert.Equal(JitterPopStatus.Frame, jb.PopNext().Status);   // seq 4, buffer now empty

        // Five consecutive missing pops on empty buffer resets _started -> false (Buffering on 5th)
        for (int i = 0; i < 4; i++)
            Assert.Equal(JitterPopStatus.Missing, jb.PopNext().Status);

        Assert.Equal(JitterPopStatus.Buffering, jb.PopNext().Status);

        // Must prebuffer 2 frames again before playing
        jb.Push(20, new byte[] { 20 });
        Assert.Equal(JitterPopStatus.Buffering, jb.PopNext().Status);
        jb.Push(21, new byte[] { 21 });
        var resumed = jb.PopNext();
        Assert.Equal(JitterPopStatus.Frame, resumed.Status);
        Assert.Equal(new byte[] { 20 }, resumed.Payload);
    }

    [Fact]
    public void Push_DropsLatePacketsAndResetClearsState()
    {
        var jb = new JitterBuffer(prebufferFrames: 2, maxFrames: 8);
        jb.Push(10, new byte[] { 10 });
        jb.Push(11, new byte[] { 11 });

        Assert.Equal(JitterPopStatus.Frame, jb.PopNext().Status); // pops 10, _nextSeq = 11

        // Late packet (seq 9 < _nextSeq 11) must be ignored
        jb.Push(9, new byte[] { 9 });
        Assert.Equal(1, jb.BufferedCount);

        jb.Reset();
        Assert.Equal(0, jb.BufferedCount);
        Assert.Equal(JitterPopStatus.Buffering, jb.PopNext().Status);
    }

    [Fact]
    public void DefaultBuffer_ToleratesBriefNetworkPauseWithoutRebuffering()
    {
        var jb = new JitterBuffer();
        jb.Push(1, new byte[] { 1 });
        jb.Push(2, new byte[] { 2 });
        jb.Push(3, new byte[] { 3 });

        Assert.Equal(JitterPopStatus.Frame, jb.PopNext().Status);
        Assert.Equal(JitterPopStatus.Frame, jb.PopNext().Status);
        Assert.Equal(JitterPopStatus.Frame, jb.PopNext().Status);

        // A 200 ms network pause (10 missing ticks) must NOT force re-buffering
        for (int i = 0; i < 10; i++)
            Assert.Equal(JitterPopStatus.Missing, jb.PopNext().Status);

        // Next frame arrives and plays immediately without waiting for prebuffer again
        jb.Push(4, new byte[] { 4 });
        var resumed = jb.PopNext();
        Assert.Equal(JitterPopStatus.Frame, resumed.Status);
        Assert.Equal(new byte[] { 4 }, resumed.Payload);
    }

    [Fact]
    public void DefaultBuffer_Supports16FramesAndTrimsClockDrift()
    {
        var jb = new JitterBuffer();
        for (uint seq = 1; seq <= 14; seq++)
            jb.Push(seq, new byte[] { (byte)seq });

        Assert.Equal(14, jb.BufferedCount);

        // Sustained excess buffer (> target + 3) over 60 pops gently trims 1 frame to keep latency bounded
        int framesPopped = 0;
        for (int i = 0; i < 65; i++)
        {
            jb.Push((uint)(15 + i), new byte[] { (byte)(15 + i) });
            if (jb.PopNext().Status == JitterPopStatus.Frame)
                framesPopped++;
        }

        Assert.True(jb.BufferedCount < 14, $"Expected drift trim to reduce excess queue depth, actual={jb.BufferedCount}");
        Assert.Equal(65, framesPopped);
    }

    [Fact]
    public void DefaultBuffer_ResyncsImmediatelyWhenNewTalkspurtArrivesWithLargeSequenceGap()
    {
        var jb = new JitterBuffer();
        jb.Push(1, new byte[] { 1 });
        jb.Push(2, new byte[] { 2 });
        jb.Push(3, new byte[] { 3 });

        Assert.Equal(JitterPopStatus.Frame, jb.PopNext().Status);
        Assert.Equal(JitterPopStatus.Frame, jb.PopNext().Status);
        Assert.Equal(JitterPopStatus.Frame, jb.PopNext().Status);

        // New talkspurt starts far ahead (seq 100..102) without waiting 15 missing frames
        jb.Push(100, new byte[] { 100 });
        jb.Push(101, new byte[] { 101 });
        jb.Push(102, new byte[] { 102 });

        var pop = jb.PopNext();
        Assert.Equal(JitterPopStatus.Frame, pop.Status);
        Assert.Equal(new byte[] { 100 }, pop.Payload);
    }
}
