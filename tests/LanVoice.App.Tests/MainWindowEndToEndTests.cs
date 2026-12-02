using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LanVoice.App;
using LanVoice.App.ViewModels;
using LanVoice.Core.Session;
using Xunit.Abstractions;

namespace LanVoice.App.Tests;

/// <summary>
/// Drives the real MainWindow + MainViewModel against a second (guest) client over loopback.
/// Renders windows to PNG via RenderTargetBitmap (works without a visible/awake display).
/// </summary>
public class MainWindowEndToEndTests
{
    private readonly ITestOutputHelper _output;

    public MainWindowEndToEndTests(ITestOutputHelper output) => _output = output;

    private static readonly string OutDir = Path.Combine(Path.GetTempPath(), "LanVoiceUiTests");

    private static void RunSta(Func<Task> body, TimeSpan timeout)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            var frame = new DispatcherFrame();
            dispatcher.BeginInvoke(async () =>
            {
                try { await body().WaitAsync(timeout); }
                catch (Exception ex) { error = ex; }
                finally { frame.Continue = false; }
            });
            Dispatcher.PushFrame(frame);
            dispatcher.InvokeShutdown();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error != null)
            ExceptionDispatchInfo.Capture(error).Throw();
    }

    private static async Task WaitUntil(Func<bool> condition, string what, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Timed out waiting for: {what}");
            await Task.Delay(50);
        }
    }

    private static string SavePng(Visual visual, double width, double height, string name)
    {
        var rtb = new RenderTargetBitmap((int)Math.Ceiling(width), (int)Math.Ceiling(height), 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        Directory.CreateDirectory(OutDir);
        string path = Path.Combine(OutDir, name + ".png");
        using var fs = File.Create(path);
        encoder.Save(fs);
        return path;
    }

    private static byte[] MakeJpeg(Color color, string label, int w = 640, int h = 360)
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(color), null, new Rect(0, 0, w, h));
            dc.DrawText(new FormattedText(label, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI"), 40, Brushes.White, 1.0), new Point(30, 30));
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var enc = new JpegBitmapEncoder { QualityLevel = 80 };
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    private static string MakePng(string path, Color color, int w, int h)
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(color), null, new Rect(0, 0, w, h));
            dc.DrawEllipse(Brushes.Gold, null, new Point(w / 2.0, h / 2.0), h / 3.0, h / 3.0);
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        enc.Save(fs);
        return path;
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    [Fact]
    public void MainWindow_ChatFilesImagesAndScreenSharing_WorkEndToEnd()
    {
        string work = Path.Combine(OutDir, "work-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        Environment.SetEnvironmentVariable("LANVOICE_SETTINGS_PATH", Path.Combine(work, "settings.json"));

        RunSta(async () =>
        {
            if (Application.Current == null)
            {
                var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.InitializeComponent();
            }

            var window = new MainWindow
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -4000,
                Top = 0,
                ShowActivated = false
            };
            window.Show();
            var vm = (MainViewModel)window.DataContext;

            // ---- host creates a room on loopback ----
            vm.SelectedInterface = vm.Interfaces.First(i => IPAddress.IsLoopback(i.Address));
            vm.Nickname = "Хост-Даня";
            int port = FreePort();
            vm.PortInput = port.ToString();
            await vm.CreateRoomAsync();
            Assert.True(vm.IsInRoom, vm.StatusMessage);
            Assert.True(vm.Chat.CanChat);

            // ---- guest joins ----
            await using var guest = new VoiceClient();
            var guestChat = new List<LanVoice.Core.Protocol.ChatMessageInfo>();
            guest.ChatMessageReceived += m => { lock (guestChat) guestChat.Add(m); };
            await guest.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, port, "Гость-Петя");
            await WaitUntil(() => vm.Participants.Count == 2, "host sees guest");

            // ---- text chat both ways ----
            vm.Chat.DraftText = "Привет! Это хост, слышно нормально?";
            await vm.Chat.SendDraftAsync();
            Assert.Equal("", vm.Chat.DraftText);
            await guest.SendChatAsync("Да, всё отлично 👍 Сейчас кину файлы.");
            await WaitUntil(() => vm.Chat.Messages.Count == 2, "two chat messages on host");
            await WaitUntil(() => { lock (guestChat) return guestChat.Count == 2; }, "two chat messages on guest");

            // ---- guest sends an image and a document ----
            string png = MakePng(Path.Combine(work, "скриншот.png"), Color.FromRgb(37, 99, 235), 800, 450);
            string doc = Path.Combine(work, "Отчёт по практике.docx");
            File.WriteAllBytes(doc, new byte[1_234_567]);
            await guest.UploadFileAsync(png, "Смотри картинку", null, CancellationToken.None);
            await guest.UploadFileAsync(doc, null, null, CancellationToken.None);

            // ---- host sends a file through the chat view model (same path as 📎 / drag&drop / Ctrl+V) ----
            string hostFile = Path.Combine(work, "настройки.zip");
            File.WriteAllBytes(hostFile, new byte[42_000]);
            await vm.Chat.SendFilesAsync([hostFile]);
            Assert.Empty(vm.Chat.Uploads);

            await WaitUntil(() => vm.Chat.Messages.Count == 5, "5 messages on host");
            var imageItem = vm.Chat.Messages.Single(m => m.FileName == "скриншот.png");
            await WaitUntil(() => imageItem.HasImagePreview, "image preview decoded");
            Assert.Equal("Смотри картинку", imageItem.Text);
            var docItem = vm.Chat.Messages.Single(m => m.FileName == "Отчёт по практике.docx");
            Assert.True(docItem.ShowFileCard);
            Assert.Equal("1,2 МБ", docItem.SizeText.Replace('.', ','));
            await WaitUntil(() => { lock (guestChat) return guestChat.Any(m => m.Attachment?.FileName == "настройки.zip"); }, "guest got host file");

            // ---- guest shares a screen, host sees LIVE badge and watches ----
            var guestShare = await guest.StartScreenShareAsync(CancellationToken.None);
            var guestItem = vm.Participants.Single(p => !p.IsLocal);
            await WaitUntil(() => guestItem.CanWatch, "host sees guest streaming");
            Assert.True(guestShare.TrySendVideo(MakeJpeg(Color.FromRgb(124, 58, 237), "Экран гостя 1")));

            vm.WatchStream(guestItem);
            var viewer = Application.Current!.Windows.OfType<LanVoice.App.Views.StreamViewerWindow>().Single();
            viewer.Left = -4000;
            await Task.Delay(800);
            await WaitUntil(() => guestShare.TrySendVideo(MakeJpeg(Color.FromRgb(16, 185, 129), "Экран гостя 2")), "second frame accepted");
            await Task.Delay(800);
            viewer.UpdateLayout();
            _output.WriteLine("viewer: " + SavePng(viewer, viewer.ActualWidth, viewer.ActualHeight, "viewer"));

            // ---- host shares the real desktop, guest receives JPEG frames ----
            await vm.ToggleShareAsync();
            Assert.True(vm.IsSharing, vm.StatusMessage);
            byte[]? hostFrame = null;
            using (var watchCts = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
            {
                try
                {
                    await guest.WatchStreamAsync(1, f => { hostFrame = f; watchCts.Cancel(); }, null, watchCts.Token);
                }
                catch (OperationCanceledException) { }
            }
            Assert.NotNull(hostFrame);
            var decoded = BitmapDecoder.Create(new MemoryStream(hostFrame!), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            _output.WriteLine($"host desktop frame: {decoded.PixelWidth}x{decoded.PixelHeight}, {hostFrame!.Length} bytes");
            Assert.True(decoded.PixelHeight is > 0 and <= 1080);
            File.WriteAllBytes(Path.Combine(OutDir, "host-desktop-frame.jpg"), hostFrame);

            window.UpdateLayout();
            _output.WriteLine("main: " + SavePng(window, window.ActualWidth, window.ActualHeight, "main-in-room"));

            await vm.ToggleShareAsync();
            Assert.False(vm.IsSharing);

            // ---- guest leaves, host leaves ----
            await guestShare.DisposeAsync();
            await guest.DisconnectAsync();
            await WaitUntil(() => vm.Participants.Count == 1, "guest removed");
            await vm.LeaveRoomAsync();
            Assert.False(vm.IsInRoom);
            Assert.False(vm.Chat.CanChat);
            Assert.Equal(5, vm.Chat.Messages.Count); // history stays readable until the next room

            window.Close();
        }, TimeSpan.FromSeconds(90));
    }
}
