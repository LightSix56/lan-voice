using LanVoice.App.Sharing;

namespace LanVoice.App.Tests;

public class H264CodecTests
{
    [Fact]
    public void ScreenCatalog_DefaultPresetIs720p30_AndIncludes1080p30()
    {
        Assert.NotEmpty(ScreenCatalog.Presets);
        Assert.Equal(720, ScreenCatalog.Presets[0].MaxHeight);
        Assert.Equal(30, ScreenCatalog.Presets[0].Fps);
        Assert.Contains(ScreenCatalog.Presets, p => p.MaxHeight == 1080 && p.Fps >= 30);
    }

    [Theory]
    [InlineData(1280, 720, 3_500_000)]
    [InlineData(1920, 1080, 6_000_000)]
    public void H264Codec_RoundTripsBgraFramesAtTargetResolution(int width, int height, int bitrate)
    {
        using var encoder = new H264VideoEncoder(width, height, fps: 30, bitrateBps: bitrate);
        using var decoder = new H264VideoDecoder();

        byte[] bgra = new byte[width * 4 * height];
        // Paint left half bright red (BGRA: 20, 20, 230, 255) and right half bright blue (BGRA: 230, 30, 20, 255)
        for (int y = 0; y < height; y++)
        {
            int row = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int idx = row + x * 4;
                bool left = x < width / 2;
                bgra[idx + 0] = left ? (byte)20 : (byte)230;
                bgra[idx + 1] = left ? (byte)20 : (byte)30;
                bgra[idx + 2] = left ? (byte)230 : (byte)20;
                bgra[idx + 3] = 255;
            }
        }

        byte[]? decodedBgra = null;
        int decW = 0, decH = 0;

        // Hardware/software MFTs may buffer 1-3 frames on startup before emitting the first sample.
        bool gotKeyframe = false;
        for (int f = 0; f < 10 && decodedBgra == null; f++)
        {
            // Slight shift in frame index so encoder doesn't treat everything as identical if needed
            bgra[0] = (byte)(20 + f);
            var packets = encoder.EncodeBgra(bgra, width, height, width * 4, forceKeyframe: f == 0);
            foreach (var pkt in packets)
            {
                if (pkt.IsKeyframe)
                    gotKeyframe = true;
                if (decoder.Decode(pkt.Data, out var outBgra, out int w, out int h))
                {
                    decodedBgra = outBgra;
                    decW = w;
                    decH = h;
                }
            }
        }

        Assert.True(gotKeyframe, "Encoder never produced a keyframe");
        Assert.NotNull(decodedBgra);
        Assert.Equal(width, decW);
        Assert.Equal(height, decH);

        // Verify color fidelity on left (red) vs right (blue)
        int leftSample = (height / 2) * (width * 4) + (width / 4) * 4;
        int rightSample = (height / 2) * (width * 4) + (3 * width / 4) * 4;
        Assert.True(decodedBgra![leftSample + 2] > decodedBgra[leftSample + 0] + 100,
            $"Left pixel should be red-dominant, got BGR=({decodedBgra[leftSample]},{decodedBgra[leftSample + 1]},{decodedBgra[leftSample + 2]})");
        Assert.True(decodedBgra[rightSample + 0] > decodedBgra[rightSample + 2] + 100,
            $"Right pixel should be blue-dominant, got BGR=({decodedBgra[rightSample]},{decodedBgra[rightSample + 1]},{decodedBgra[rightSample + 2]})");
    }

    [Fact]
    public async Task ScreenShareController_StreamsWindowTargetAsH264()
    {
        List<(bool IsKeyframe, byte[] Data)> frames = [];
        int decodedW = 0, decodedH = 0;
        byte[]? decodedBgra = null;

        MainWindowEndToEndTests.RunSta(async () =>
        {
            MainWindowEndToEndTests.EnsureApp();
            var win = new System.Windows.Window
            {
                Width = 640,
                Height = 360,
                WindowStyle = System.Windows.WindowStyle.None,
                Content = new System.Windows.Controls.Border
                {
                    Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(20, 220, 40))
                },
                Left = -4000,
                Top = 0,
                ShowActivated = false,
                Title = "H264ShareTest"
            };
            win.Show();
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Render);
            await Task.Delay(100);
            IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(win).Handle;

            var target = new CaptureTarget("TestWin", null, hwnd, $"window:{hwnd}");
            var session = new FakeShareSession();
            string? err = null;
            await using var controller = new ScreenShareController(session, target, ScreenCatalog.Presets[0], msg => err = msg);
            controller.Start();

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && session.H264Frames.Count == 0 && err == null)
                await Task.Delay(25);
            await Task.Delay(150);

            Assert.Null(err);
            lock (session.H264Frames)
                frames = session.H264Frames.ToList();

            win.Close();
        }, TimeSpan.FromSeconds(15));

        Assert.True(frames.Count > 0, "Expected ScreenShareController to emit H.264 frames");
        Assert.True(frames[0].IsKeyframe, "First emitted H.264 frame must be a keyframe");

        using var decoder = new H264VideoDecoder();
        foreach (var f in frames)
        {
            if (decoder.Decode(f.Data, out var bgra, out decodedW, out decodedH))
                decodedBgra = bgra;
        }
        Assert.NotNull(decodedBgra);
        Assert.InRange(decodedW, 600, 640);
        Assert.InRange(decodedH, 320, 360);
        Assert.Equal(decodedW * 4 * decodedH, decodedBgra!.Length);
    }

    [Fact]
    public void StreamHubWindow_DecodesAndDisplaysH264Stream()
    {
        MainWindowEndToEndTests.RunSta(async () =>
        {
            MainWindowEndToEndTests.EnsureApp();
            using var enc = new H264VideoEncoder(640, 360, fps: 30, bitrateBps: 2_000_000);
            byte[] bgra = new byte[640 * 4 * 360];
            for (int i = 0; i < bgra.Length; i += 4)
            {
                bgra[i + 0] = 240; // B
                bgra[i + 1] = 40;  // G
                bgra[i + 2] = 20;  // R
                bgra[i + 3] = 255;
            }
            var packets = enc.EncodeBgra(bgra, 640, 360, 640 * 4, forceKeyframe: true);
            Assert.NotEmpty(packets);

            await using var server = new LanVoice.Core.Session.RoomServer(System.Net.IPAddress.Loopback, port: 0);
            await server.StartAsync();
            await using var streamer = new LanVoice.Core.Session.VoiceClient();
            await streamer.ConnectLocalAsync(server, "Streamer");

            var window = new MainWindow { WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, Left = -4000, ShowActivated = false };
            window.Show();
            var vm = (LanVoice.App.ViewModels.MainViewModel)window.DataContext;
            vm.SoundsEnabled = false;
            await vm.Client.ConnectRemoteAsync(System.Net.IPAddress.Loopback, System.Net.IPAddress.Loopback, server.BoundPort, "Viewer");

            await using var share = await streamer.StartScreenShareAsync(CancellationToken.None);
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && vm.LiveStreams.Count == 0)
                await Task.Delay(25);

            var streamerItem = vm.Participants.Single(p => p.Nickname == "Streamer");
            vm.WatchStream(streamerItem);
            var hub = vm.StreamWindows.Single();
            hub.Left = -4000;

            foreach (var pkt in packets)
                share.TrySendH264(pkt.IsKeyframe, pkt.Data);

            var picture = (System.Windows.Controls.Image)hub.FindName("Picture");
            deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && picture.Source == null)
                await Task.Delay(25);

            Assert.NotNull(picture.Source);
            Assert.Equal(640, (int)((System.Windows.Media.Imaging.BitmapSource)picture.Source).PixelWidth);
            Assert.Equal(360, (int)((System.Windows.Media.Imaging.BitmapSource)picture.Source).PixelHeight);

            hub.Close();
            await vm.Client.DisconnectAsync();
            window.Close();
        }, TimeSpan.FromSeconds(25));
    }

    [Fact]
    public void Nv12ToBgra_UsesBt709ForHd_AndBt601ForSd()
    {
        // BT.709 limited-range pure green (R=0, G=255, B=0): Y=173, U=42, V=26
        // With BT.709: R == 0..2, G >= 253, B <= 3. With BT.601: R jumps to ~20!
        static (byte B, byte G, byte R) ConvertSinglePixelAtHeight(int height, byte yVal, byte uVal, byte vVal)
        {
            const int width = 2;
            byte[] nv12 = new byte[width * height * 3 / 2];
            Array.Fill(nv12, yVal, 0, width * height);
            for (int i = width * height; i < nv12.Length; i += 2)
            {
                nv12[i] = uVal;
                nv12[i + 1] = vVal;
            }
            byte[] bgra = new byte[width * height * 4];
            H264VideoDecoder.Nv12ToBgra(nv12, width, height, width, height, bgra);
            return (bgra[0], bgra[1], bgra[2]);
        }

        var hd = ConvertSinglePixelAtHeight(720, yVal: 173, uVal: 42, vVal: 26);
        Assert.InRange(hd.R, 0, 2);
        Assert.InRange(hd.G, 253, 255);
        Assert.InRange(hd.B, 0, 3);

        // BT.601 limited-range pure red (R=255, G=0, B=0): Y=81, U=90, V=240
        // With BT.601 (height < 720): R >= 250, G <= 3, B <= 3.
        var sd = ConvertSinglePixelAtHeight(480, yVal: 81, uVal: 90, vVal: 240);
        Assert.InRange(sd.R, 250, 255);
        Assert.InRange(sd.G, 0, 3);
        Assert.InRange(sd.B, 0, 3);
    }

    private sealed class FakeShareSession : LanVoice.Core.Session.IScreenShareSession
    {
        private readonly TaskCompletionSource _done = new();
        public List<(bool IsKeyframe, byte[] Data)> H264Frames { get; } = new();
        public List<byte[]> JpegFrames { get; } = new();
        public bool IsActive { get; private set; } = true;
        public bool IsReadyForVideo => true;
        public Task Completion => _done.Task;

        public bool TrySendVideo(byte[] jpeg)
        {
            lock (JpegFrames) JpegFrames.Add(jpeg);
            return true;
        }

        public bool TrySendH264(bool isKeyframe, ReadOnlySpan<byte> annexBAu)
        {
            lock (H264Frames) H264Frames.Add((isKeyframe, annexBAu.ToArray()));
            return true;
        }

        public bool TrySendAudio(byte[] opusPacket) => true;

        public ValueTask DisposeAsync()
        {
            IsActive = false;
            _done.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}
