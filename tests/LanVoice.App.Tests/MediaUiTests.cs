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

    [Fact]
    public void FixZeroAlphaClipboardBitmap_RepairsTransparentDibToOpaque()
    {
        // Simulate WPF Clipboard.GetImage() CF_DIB bug: non-zero RGB with all alpha bytes = 0.
        byte[] pixels = new byte[4 * 4 * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i + 0] = 50;  // B
            pixels[i + 1] = 120; // G
            pixels[i + 2] = 220; // R
            pixels[i + 3] = 0;   // Buggy zero alpha
        }
        var broken = BitmapSource.Create(4, 4, 96, 96, PixelFormats.Bgra32, null, pixels, 16);
        broken.Freeze();

        var repaired = LanVoice.App.ViewModels.ChatViewModel.FixZeroAlphaClipboardBitmap(broken);
        Assert.Equal(PixelFormats.Bgr32, repaired.Format);

        byte[] outPixels = new byte[4 * 4 * 4];
        repaired.CopyPixels(outPixels, 16, 0);
        Assert.Equal(220, outPixels[2]);
        Assert.Equal(255, outPixels[3]);
    }

    [Fact]
    public void NeuralNoiseSuppressor_LoadsRnNoiseAndAttenuatesNonSpeechNoise()
    {
        using var suppressor = new LanVoice.App.Audio.NeuralNoiseSuppressor();
        Assert.True(suppressor.IsNeuralActive, "RNNoise native library did not load.");

        var rng = new Random(42);
        float[] frame = new float[LanVoice.Core.Audio.AudioConstants.FrameSamples];
        double inputRmsSum = 0;
        double outputRmsSum = 0;
        float maxVad = 0;

        // Feed 60 frames (1.2 s) of steady white noise so RNNoise's GRU state converges, then measure attenuation.
        for (int f = 0; f < 60; f++)
        {
            double inSq = 0;
            for (int i = 0; i < frame.Length; i++)
            {
                frame[i] = (float)((rng.NextDouble() * 2.0 - 1.0) * 0.15);
                inSq += frame[i] * frame[i];
            }
            suppressor.Process(frame);
            if (suppressor.LastSpeechProbability > maxVad) maxVad = suppressor.LastSpeechProbability;
            double outSq = 0;
            for (int i = 0; i < frame.Length; i++)
            {
                Assert.False(float.IsNaN(frame[i]) || float.IsInfinity(frame[i]));
                outSq += frame[i] * frame[i];
            }
            if (f >= 45)
            {
                inputRmsSum += Math.Sqrt(inSq / frame.Length);
                outputRmsSum += Math.Sqrt(outSq / frame.Length);
            }
        }

        Assert.True(outputRmsSum < inputRmsSum * 0.25,
            $"Expected RNNoise to attenuate non-speech noise strongly (in={inputRmsSum:F4}, out={outputRmsSum:F4}, lastVad={suppressor.LastSpeechProbability:F3}, maxVad={maxVad:F3})");
    }

    [Fact]
    public void GifSearchService_ParsesUniqueGiphyUrls()
    {
        string sampleHtml = """
            "url":"https://media1.giphy.com/media/v1.abc/HIQV7Oi1zkNubjMQNJ/giphy.gif"
            "dup":"https://media1.giphy.com/media/v1.abc/HIQV7Oi1zkNubjMQNJ/giphy.gif"
            "url2":"https://media3.giphy.com/media/5yLX3Z4fdTFGXsjtaJ/giphy.gif"
            """;

        var items = LanVoice.App.Stickers.GifSearchService.ParseGiphyHtml(sampleHtml);
        Assert.Equal(2, items.Count);
        Assert.Equal("HIQV7Oi1zkNubjMQNJ", items[0].Id);
        Assert.EndsWith("/200w.gif", items[0].PreviewUrl);
        Assert.EndsWith("/giphy.gif", items[0].FullUrl);
        Assert.Equal("5yLX3Z4fdTFGXsjtaJ", items[1].Id);
    }

    [Fact]
    public void DesktopShortcut_CreatesOnceInTempDirectory_AndSkipsNonLanVoiceExe()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"lv-lnk-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string fakeExe = Path.Combine(tempDir, "LanVoice.exe");
            File.WriteAllBytes(fakeExe, [0x4D, 0x5A]);

            Assert.True(DesktopShortcut.EnsureCreated(tempDir, fakeExe));
            Assert.True(File.Exists(Path.Combine(tempDir, "LanVoice.lnk")));

            // Second call must skip because shortcut already exists
            Assert.False(DesktopShortcut.EnsureCreated(tempDir, fakeExe));

            // Non-LanVoice executable (like testhost.exe) must never create a shortcut
            string otherExe = Path.Combine(tempDir, "testhost.exe");
            File.WriteAllBytes(otherExe, [0x4D, 0x5A]);
            Assert.False(DesktopShortcut.EnsureCreated(tempDir, otherExe));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void InlineStream_OpensInMainWindow_TogglesMuteAndFocus_WithoutPopupWindow()
    {
        MainWindowEndToEndTests.RunSta(async () =>
        {
            MainWindowEndToEndTests.EnsureApp();
            using var enc = new H264VideoEncoder(320, 180, fps: 30, bitrateBps: 1_000_000);
            byte[] bgra = new byte[320 * 4 * 180];
            Array.Fill(bgra, (byte)180);
            var packets = enc.EncodeBgra(bgra, 320, 180, 320 * 4, forceKeyframe: true);
            Assert.NotEmpty(packets);

            await using var server = new LanVoice.Core.Session.RoomServer(System.Net.IPAddress.Loopback, port: 0);
            await server.StartAsync();
            await using var streamer = new LanVoice.Core.Session.VoiceClient();
            await streamer.ConnectLocalAsync(server, "Streamer");

            var window = new MainWindow { WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, ShowActivated = false };
            window.Show();
            var vm = (LanVoice.App.ViewModels.MainViewModel)window.DataContext;
            vm.SoundsEnabled = false;
            await vm.Client.ConnectRemoteAsync(System.Net.IPAddress.Loopback, System.Net.IPAddress.Loopback, server.BoundPort, "Viewer");

            await using var share = await streamer.StartScreenShareAsync(CancellationToken.None);
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && vm.LiveStreams.Count == 0)
                await Task.Delay(25);

            // Stream must NOT auto-open when friend starts streaming
            Assert.Empty(vm.ActiveInlineStreams);
            Assert.Empty(vm.StreamWindows);

            var streamerItem = vm.Participants.Single(p => p.Nickname == "Streamer");
            vm.WatchInlineStream(streamerItem);

            // Opens inline in the same window (no separate StreamHubWindow!)
            Assert.Empty(vm.StreamWindows);
            Assert.Single(vm.ActiveInlineStreams);
            var tile = vm.ActiveInlineStreams[0];

            foreach (var pkt in packets)
                share.TrySendH264(pkt.IsKeyframe, pkt.Data);

            deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && tile.FrameSource == null)
                await Task.Delay(25);
            Assert.NotNull(tile.FrameSource);

            // Mute/unmute inside small tile
            Assert.False(tile.IsMuted);
            tile.ToggleMute();
            Assert.True(tile.IsMuted);
            tile.ToggleMute();
            Assert.False(tile.IsMuted);

            // Click expands to full stage (hides tiles), second click collapses back
            Assert.False(vm.IsStreamFocused);
            vm.ToggleFocusStream(tile);
            Assert.True(vm.IsStreamFocused);
            Assert.Same(tile, vm.FocusedStream);
            vm.ToggleFocusStream(tile);
            Assert.False(vm.IsStreamFocused);
            Assert.Null(vm.FocusedStream);

            vm.CloseInlineStream(tile);
            Assert.Empty(vm.ActiveInlineStreams);

            await vm.Client.DisconnectAsync();
            window.Close();
        }, TimeSpan.FromSeconds(25));
    }
}
