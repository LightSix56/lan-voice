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
using LanVoice.App.Views;
using LanVoice.Core.Session;
using Xunit.Abstractions;

// Tests share process-wide state (LANVOICE_SETTINGS_PATH, the WPF Application): run them one by one.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace LanVoice.App.Tests;

/// <summary>
/// Drives the real MainWindow + MainViewModel against guest clients over loopback.
/// Renders windows to PNG via RenderTargetBitmap (works without a visible/awake display).
/// </summary>
public class MainWindowEndToEndTests
{
    private readonly ITestOutputHelper _output;

    public MainWindowEndToEndTests(ITestOutputHelper output) => _output = output;

    private static readonly string OutDir = Path.Combine(Path.GetTempPath(), "LanVoiceUiTests");

    internal static void RunSta(Func<Task> body, TimeSpan timeout)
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

    internal static string SavePng(Visual visual, double width, double height, string name)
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

    internal static int FreePort(IPAddress? address = null)
    {
        var ip = address ?? IPAddress.Loopback;
        int start = 30000 + Random.Shared.Next(0, 10000);
        for (int i = 0; i < 200; i++)
        {
            int candidate = 30000 + ((start - 30000 + i) % 18000);
            TcpListener? tcp = null;
            UdpClient? udp = null;
            try
            {
                tcp = new TcpListener(ip, candidate);
                tcp.Start();
                udp = new UdpClient(new IPEndPoint(ip, candidate));
                return candidate;
            }
            catch (SocketException) { }
            finally
            {
                try { udp?.Dispose(); } catch { }
                try { tcp?.Stop(); } catch { }
            }
        }
        throw new InvalidOperationException("No free TCP+UDP port available.");
    }

    internal static void EnsureApp()
    {
        if (Application.Current == null)
        {
            var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.InitializeComponent();
        }
    }

    [Fact]
    public void MainWindow_DiscordStyleChatStickersAndMultipleStreams_WorkEndToEnd()
    {
        string work = Path.Combine(OutDir, "work-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        Environment.SetEnvironmentVariable("LANVOICE_SETTINGS_PATH", Path.Combine(work, "settings.json"));
        Environment.SetEnvironmentVariable("LANVOICE_DISABLE_AUTO_UPDATE", "1");

        RunSta(async () =>
        {
            EnsureApp();
            var window = new MainWindow
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -4000,
                Top = 0,
                ShowActivated = false
            };
            window.Show();
            var vm = (MainViewModel)window.DataContext;
            vm.SoundsEnabled = false; // keep the test silent

            // ---- host creates a room on loopback ----
            vm.SelectedInterface = vm.Interfaces.First(i => IPAddress.IsLoopback(i.Address));
            vm.Nickname = "Хост-Даня";
            int port = FreePort();
            vm.PortInput = port.ToString();
            await vm.CreateRoomAsync();
            Assert.True(vm.IsInRoom, vm.StatusMessage);

            // ---- two guests join (using host's room password) ----
            await using var petya = new VoiceClient();
            await petya.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, port, "Петя", vm.HostPasswordInput);
            await using var anya = new VoiceClient();
            await anya.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, port, "Аня", vm.HostPasswordInput);
            await WaitUntil(() => vm.Participants.Count == 3, "host sees both guests");
            Assert.All(vm.Participants, p => Assert.False(string.IsNullOrEmpty(p.Initials)));

            // ---- chat: text, mention, reply, reaction, edit, typing ----
            vm.Chat.DraftText = "Привет! Кто играет вечером? **Жду** всех в `22:00` https://example.com";
            await vm.Chat.SendDraftAsync();
            await WaitUntil(() => vm.Chat.Messages.Count == 1, "host message");
            var hostMsg = vm.Chat.Messages[0];

            await petya.SendChatAsync("@Хост-Даня я в деле", replyToId: hostMsg.MessageId);
            await WaitUntil(() => vm.Chat.Messages.Count == 2, "reply arrives");
            var reply = vm.Chat.Messages[1];
            Assert.True(reply.HasReply);
            Assert.Equal("Хост-Даня", reply.ReplyAuthor);
            Assert.True(reply.IsMention);

            await anya.ToggleReactionAsync(hostMsg.MessageId, "🔥");
            await petya.ToggleReactionAsync(hostMsg.MessageId, "🔥");
            await vm.Chat.ToggleReactionAsync(hostMsg, "👍");
            await WaitUntil(() => hostMsg.Reactions.Count == 2 && hostMsg.Reactions.Any(r => r.Emoji == "🔥" && r.Count == 2), "reactions");
            Assert.True(hostMsg.Reactions.Single(r => r.Emoji == "👍").IsMine);

            vm.Chat.BeginEdit(hostMsg);
            Assert.True(vm.Chat.HasComposerBanner);
            vm.Chat.DraftText = "Привет! Кто играет вечером? **Жду** всех в `22:30` https://example.com";
            await vm.Chat.SendDraftAsync();
            await WaitUntil(() => hostMsg.IsEdited, "edit applied");
            Assert.Contains("22:30", hostMsg.Text);

            await anya.NotifyTypingAsync();
            await WaitUntil(() => vm.Chat.TypingText.Contains("Аня"), "typing indicator");

            await anya.SendChatAsync("||спойлер|| и ~~зачёркнуто~~, а это _курсив_");
            await WaitUntil(() => vm.Chat.Messages.Count == 3 && !vm.Chat.HasTyping, "typing cleared by message");

            // ---- files and stickers ----
            string png = MakePng(Path.Combine(work, "скриншот.png"), Color.FromRgb(37, 99, 235), 800, 450);
            await petya.UploadFileAsync(png, "Смотри картинку", null, CancellationToken.None);
            vm.Stickers.EnsureBuiltInPack();
            await vm.Chat.SendStickerAsync(vm.Stickers.BuiltIn.First(s => s.Name == "GG"));
            string doc = Path.Combine(work, "Отчёт по практике.docx");
            File.WriteAllBytes(doc, new byte[1_234_567]);
            await anya.UploadFileAsync(doc, null, null, CancellationToken.None);

            await WaitUntil(() => vm.Chat.Messages.Count == 6, "6 messages");
            var image = vm.Chat.Messages.Single(m => m.FileName == "скриншот.png");
            var sticker = vm.Chat.Messages.Single(m => m.IsSticker);
            await WaitUntil(() => image.HasImagePreview && sticker.HasStickerPreview, "image and sticker previews");
            Assert.True(vm.Chat.Messages.Single(m => m.FileName.EndsWith(".docx")).ShowFileCard);

            // Saving someone's picture as my sticker.
            vm.Chat.SaveAsSticker(image);
            Assert.Single(vm.Stickers.Mine);

            // ---- two guests stream at the same time; the hub switches between them ----
            await using var petyaShare = await petya.StartScreenShareAsync(CancellationToken.None);
            await using var anyaShare = await anya.StartScreenShareAsync(CancellationToken.None);
            await WaitUntil(() => vm.LiveStreams.Count == 2, "two live streams");
            petyaShare.TrySendVideo(MakeJpeg(Color.FromRgb(124, 58, 237), "Экран Пети"));
            anyaShare.TrySendVideo(MakeJpeg(Color.FromRgb(16, 185, 129), "Экран Ани"));

            var petyaItem = vm.Participants.Single(p => p.Nickname == "Петя");
            var anyaItem = vm.Participants.Single(p => p.Nickname == "Аня");
            vm.WatchStream(petyaItem);
            var hub = vm.StreamWindows.Single();
            hub.Left = -4000;
            await WaitUntil(() => hub.CurrentPeerId == petyaItem.PeerId, "hub on Petya");
            await WaitUntil(() => petyaItem.StreamViewers == 1, "viewer count for Petya");
            await Task.Delay(500);
            hub.UpdateLayout();
            _output.WriteLine("hub (Petya): " + SavePng(hub, hub.ActualWidth, hub.ActualHeight, "hub-petya"));

            vm.WatchStream(anyaItem); // same hub switches
            Assert.Single(vm.StreamWindows);
            await WaitUntil(() => hub.CurrentPeerId == anyaItem.PeerId, "hub on Anya");
            await WaitUntil(() => anyaItem.StreamViewers == 1 && petyaItem.StreamViewers == 0, "viewer moved to Anya");
            await Task.Delay(500);
            hub.UpdateLayout();
            _output.WriteLine("hub (Anya): " + SavePng(hub, hub.ActualWidth, hub.ActualHeight, "hub-anya"));

            // Anya stops: the hub moves on to Petya automatically.
            await anyaShare.DisposeAsync();
            await WaitUntil(() => hub.CurrentPeerId == petyaItem.PeerId, "auto-switch after stream end", 8000);

            // ---- host shares the real desktop (monitor) ----
            vm.RefreshCaptureTargets();
            vm.SelectedCaptureTarget = vm.CaptureTargets.First(t => t.Monitor != null);
            vm.ShareAudio = false;
            await vm.ToggleShareAsync();
            Assert.True(vm.IsSharing, vm.StatusMessage);
            byte[]? hostFrame = null;
            using (var watchCts = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
            {
                try
                {
                    await petya.WatchStreamAsync(
                        1,
                        f => { hostFrame = f; watchCts.Cancel(); },
                        null,
                        (_, f) => { hostFrame = f; watchCts.Cancel(); },
                        watchCts.Token);
                }
                catch (OperationCanceledException) { }
            }
            Assert.NotNull(hostFrame);
            await vm.ToggleShareAsync();

            window.UpdateLayout();
            _output.WriteLine("main: " + SavePng(window, window.ActualWidth, window.ActualHeight, "main-in-room"));

            // ---- leave ----
            await vm.LeaveRoomAsync();
            Assert.False(vm.IsInRoom);
            Assert.Empty(vm.StreamWindows);
            window.Close();
        }, TimeSpan.FromSeconds(120));
    }
}
