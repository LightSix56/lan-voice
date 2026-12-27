using System.Windows;
using LanVoice.App.Controls;

namespace LanVoice.App.Tests;

public sealed class StreamAnnotationCanvasTests
{
    [Fact]
    public void ComputeOpacity_HoldsThenFadesSmoothlyToZeroAtTwoSeconds()
    {
        Assert.Equal(1.0, StreamAnnotationCanvas.ComputeOpacity(0));
        Assert.Equal(1.0, StreamAnnotationCanvas.ComputeOpacity(300));
        Assert.Equal(1.0, StreamAnnotationCanvas.ComputeOpacity(StreamAnnotationCanvas.DefaultHoldMs));

        double mid = StreamAnnotationCanvas.ComputeOpacity(1200);
        Assert.InRange(mid, 0.1, 0.9);

        double late = StreamAnnotationCanvas.ComputeOpacity(1800);
        Assert.True(late > 0 && late < mid);

        Assert.Equal(0.0, StreamAnnotationCanvas.ComputeOpacity(2000));
        Assert.Equal(0.0, StreamAnnotationCanvas.ComputeOpacity(2500));
    }

    [Fact]
    public void ComputeUniformVideoRect_HandlesLetterboxingAndPillarboxing()
    {
        // 16:9 video in 800x600 (4:3) container -> letterboxed vertically
        var letterbox = StreamAnnotationCanvas.ComputeUniformVideoRect(800, 600, 1920, 1080);
        Assert.Equal(800, letterbox.Width, 3);
        Assert.Equal(450, letterbox.Height, 3);
        Assert.Equal(0, letterbox.X, 3);
        Assert.Equal(75, letterbox.Y, 3);

        // 4:3 video in 1600x600 (ultrawide) container -> pillarboxed horizontally
        var pillarbox = StreamAnnotationCanvas.ComputeUniformVideoRect(1600, 600, 800, 600);
        Assert.Equal(800, pillarbox.Width, 3);
        Assert.Equal(600, pillarbox.Height, 3);
        Assert.Equal(400, pillarbox.X, 3);
        Assert.Equal(0, pillarbox.Y, 3);
    }

    [Fact]
    public void AddRemoteStroke_ActivatesCanvasAndClearsCleanly()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var canvas = new StreamAnnotationCanvas { Width = 640, Height = 360 };
                bool? lastActive = null;
                canvas.HasActiveStrokesChanged += a => lastActive = a;

                canvas.AddRemoteStroke([0.1f, 0.2f, 0.5f, 0.6f], "#38BDF8", "Друг");
                Assert.True(lastActive);

                canvas.Clear();
                Assert.False(lastActive);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.Null(failure);
    }
}
