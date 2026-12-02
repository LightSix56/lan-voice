using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LanVoice.App.Controls;
using LanVoice.App.Sharing;
using Xunit.Abstractions;

namespace LanVoice.App.Tests;

public class MediaUiTests
{
    private readonly ITestOutputHelper _output;

    public MediaUiTests(ITestOutputHelper output) => _output = output;

    private static string MakeAnimatedGif(string path, int frames)
    {
        var encoder = new GifBitmapEncoder();
        for (int i = 0; i < frames; i++)
        {
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb((byte)(i * 60), 80, 200)), null, new Rect(0, 0, 64, 64));
            var rtb = new RenderTargetBitmap(64, 64, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            encoder.Frames.Add(BitmapFrame.Create(rtb));
        }
        using var fs = File.Create(path);
        encoder.Save(fs);
        return path;
    }

    [Fact]
    public void AnimatedGif_CyclesThroughFrames()
    {
        MainWindowEndToEndTests.RunSta(async () =>
        {
            string gif = MakeAnimatedGif(Path.Combine(Path.GetTempPath(), $"lv-anim-{Guid.NewGuid():N}.gif"), 4);
            try
            {
                var image = new Image();
                var host = new Window { Content = image, Width = 100, Height = 100, Left = -4000, ShowActivated = false };
                host.Show();
                AnimatedImage.SetPath(image, gif);

                var seen = new HashSet<ImageSource>();
                for (int i = 0; i < 30 && seen.Count < 3; i++)
                {
                    if (image.Source != null)
                        seen.Add(image.Source);
                    await Task.Delay(50);
                }
                _output.WriteLine($"distinct frames shown: {seen.Count}");
                Assert.True(seen.Count >= 3, "GIF did not animate");

                AnimatedImage.SetPath(image, null);
                Assert.Null(image.Source);
                host.Close();
            }
            finally
            {
                try { File.Delete(gif); } catch { }
            }
        }, TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void CaptureCatalog_ListsMonitorsAndWindows_AndWindowCaptureWorks()
    {
        var targets = CaptureCatalog.Enumerate();
        Assert.Contains(targets, t => t.Monitor != null);
        _output.WriteLine(string.Join("\n", targets.Select(t => t.DisplayName)));

        var window = targets.FirstOrDefault(t => t.IsWindow && !CaptureCatalog.IsMinimized(t.Window));
        if (window == null)
        {
            _output.WriteLine("no non-minimized foreign window to capture; skipping window capture check");
            return;
        }

        using var source = window.CreateSource();
        bool ok = false;
        for (int i = 0; i < 5 && !ok; i++)
            ok = source.Capture();
        Assert.True(ok, $"could not capture {window.DisplayName}");
        Assert.True(source.Width > 50 && source.Height > 50);
        Assert.Equal(source.Width * 4 * source.Height, source.PixelBytes);
        _output.WriteLine($"captured {window.DisplayName}: {source.Width}x{source.Height}");
    }
}
