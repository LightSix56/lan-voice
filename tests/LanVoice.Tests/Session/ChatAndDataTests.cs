using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using LanVoice.Core.Protocol;
using LanVoice.Core.Session;

namespace LanVoice.Tests.Session;

public sealed class ChatAndDataTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "LanVoiceTests", Guid.NewGuid().ToString("N"));
    private RoomServer _server = null!;
    private VoiceClient _host = null!;
    private readonly List<VoiceClient> _clients = [];

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);
        _server = new RoomServer(IPAddress.Loopback, port: 0, storageDirectory: Path.Combine(_tempDir, "store"));
        await _server.StartAsync();
        _host = new VoiceClient();
        await _host.ConnectLocalAsync(_server, "Хост");
    }

    public async Task DisposeAsync()
    {
        foreach (var c in _clients)
            await c.DisposeAsync();
        await _host.DisposeAsync();
        await _server.DisposeAsync();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private async Task<VoiceClient> JoinAsync(string nick)
    {
        var c = new VoiceClient();
        _clients.Add(c);
        await c.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, _server.BoundPort, nick);
        return c;
    }

    private static ConcurrentQueue<ChatMessageInfo> Collect(VoiceClient c)
    {
        var q = new ConcurrentQueue<ChatMessageInfo>();
        c.ChatMessageReceived += m => q.Enqueue(m);
        return q;
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Condition not met in time.");
            await Task.Delay(20);
        }
    }

    private string MakeFile(string name, int size)
    {
        var data = new byte[size];
        new Random(size).NextBytes(data);
        string path = Path.Combine(_tempDir, name);
        File.WriteAllBytes(path, data);
        return path;
    }

    [Fact]
    public async Task ChatMessages_ReachEveryone_WithSameIdAndOrder()
    {
        var hostInbox = Collect(_host);
        var a = await JoinAsync("Аня");
        var b = await JoinAsync("Боря");
        var aInbox = Collect(a);
        var bInbox = Collect(b);

        await a.SendChatAsync("привет 👋");
        await WaitUntil(() => hostInbox.Count == 1 && aInbox.Count == 1 && bInbox.Count == 1);
        await _host.SendChatAsync("  от хоста  ");
        await WaitUntil(() => hostInbox.Count == 2 && aInbox.Count == 2 && bInbox.Count == 2);

        foreach (var inbox in new[] { hostInbox, aInbox, bInbox })
        {
            var list = inbox.ToList();
            Assert.Equal("привет 👋", list[0].Text);
            Assert.Equal("Аня", list[0].Nickname);
            Assert.Equal(a.LocalPeerId, list[0].FromPeerId);
            Assert.Equal("от хоста", list[1].Text);
            Assert.Equal((ushort)1, list[1].FromPeerId);
            Assert.True(list[1].MessageId > list[0].MessageId);
        }
    }

    [Fact]
    public async Task NewParticipant_ReceivesChatHistory_AndEmptyMessagesAreIgnored()
    {
        await _host.SendChatAsync("первое");
        await _host.SendChatAsync("   ");
        await _host.SendChatAsync(new string('я', RoomServer.MaxChatTextLength + 500));

        var late = new VoiceClient();
        _clients.Add(late);
        var inbox = Collect(late);
        await late.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, _server.BoundPort, "Опоздавший");

        await WaitUntil(() => inbox.Count >= 2);
        await Task.Delay(100);
        var list = inbox.ToList();
        Assert.Equal(2, list.Count);
        Assert.Equal("первое", list[0].Text);
        Assert.Equal(RoomServer.MaxChatTextLength, list[1].Text.Length);
    }

    [Fact]
    public async Task RemoteUpload_IsAnnouncedAndDownloadableByEveryone()
    {
        var a = await JoinAsync("Аня");
        var b = await JoinAsync("Боря");
        var hostInbox = Collect(_host);
        var bInbox = Collect(b);

        string src = MakeFile("отчёт.bin", 3 * 1024 * 1024 + 17);
        double lastProgress = 0;
        await a.UploadFileAsync(src, "держи файл", new Progress<double>(p => lastProgress = p), CancellationToken.None);

        await WaitUntil(() => hostInbox.Count == 1 && bInbox.Count == 1);
        var msg = bInbox.Single();
        Assert.Equal("держи файл", msg.Text);
        Assert.NotNull(msg.Attachment);
        Assert.Equal("отчёт.bin", msg.Attachment!.FileName);
        Assert.Equal(new FileInfo(src).Length, msg.Attachment.FileSize);
        Assert.False(msg.Attachment.IsImage);

        string bDst = Path.Combine(_tempDir, "b", "got.bin");
        await b.DownloadFileAsync(msg.Attachment.FileId, bDst, null, CancellationToken.None);
        Assert.Equal(File.ReadAllBytes(src), File.ReadAllBytes(bDst));

        string hostDst = Path.Combine(_tempDir, "h", "got.bin");
        await _host.DownloadFileAsync(msg.Attachment.FileId, hostDst, null, CancellationToken.None);
        Assert.Equal(File.ReadAllBytes(src), File.ReadAllBytes(hostDst));
        Assert.False(File.Exists(hostDst + ".part"));
    }

    [Fact]
    public async Task HostUpload_ImageIsFlagged_AndRemoteCanDownload()
    {
        var a = await JoinAsync("Аня");
        var aInbox = Collect(a);

        string src = MakeFile("cat.PNG", 50_000);
        await _host.UploadFileAsync(src, null, null, CancellationToken.None);

        await WaitUntil(() => aInbox.Count == 1);
        var att = aInbox.Single().Attachment!;
        Assert.True(att.IsImage);
        Assert.Equal("", aInbox.Single().Text);

        string dst = Path.Combine(_tempDir, "a", "cat.png");
        await a.DownloadFileAsync(att.FileId, dst, null, CancellationToken.None);
        Assert.Equal(File.ReadAllBytes(src), File.ReadAllBytes(dst));
    }

    [Fact]
    public async Task EmptyFile_CanBeSentAndReceived()
    {
        var a = await JoinAsync("Аня");
        var inbox = Collect(_host);
        string src = MakeFile("empty.txt", 0);
        await a.UploadFileAsync(src, null, null, CancellationToken.None);
        await WaitUntil(() => inbox.Count == 1);

        string dst = Path.Combine(_tempDir, "e", "empty.txt");
        await a.DownloadFileAsync(inbox.Single().Attachment!.FileId, dst, null, CancellationToken.None);
        Assert.Empty(File.ReadAllBytes(dst));
    }

    [Fact]
    public async Task Download_OfUnknownFile_IsRejected()
    {
        var a = await JoinAsync("Аня");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            a.DownloadFileAsync("nope", Path.Combine(_tempDir, "x.bin"), null, CancellationToken.None));
        Assert.Contains("недоступен", ex.Message);
    }

    [Fact]
    public async Task DataConnection_WithWrongToken_IsRejected()
    {
        var a = await JoinAsync("Аня");
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, _server.BoundPort);
        await using var stream = await SecureTransport.HandshakeClientAsync(tcp.GetStream(), _server.Password, default);
        await ControlFraming.WriteAsync(stream, ControlMessage.CreateDataHello(DataPurpose.Upload, a.LocalPeerId, 12345, fileName: "x", fileSize: 1), default);
        var reply = await ControlFraming.ReadAsync(stream, default);
        Assert.Equal(ControlMessageType.DataRejected, reply!.Type);
    }

    [Fact]
    public async Task OldProtocolVersion_IsRejectedWithUpdateHint()
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, _server.BoundPort);
        await using var stream = await SecureTransport.HandshakeClientAsync(tcp.GetStream(), _server.Password, default);
        await ControlFraming.WriteAsync(stream, new ControlMessage(ControlMessageType.JoinRequest, ProtocolVersion: 1, Nickname: "old"), default);
        var reply = await ControlFraming.ReadAsync(stream, default);
        Assert.Equal(ControlMessageType.JoinRejected, reply!.Type);
        Assert.Contains("Обновите", reply.Reason);
    }

    [Fact]
    public async Task RemoteScreenShare_IsVisibleToHostAndRemoteViewers_AndEnds()
    {
        var streamer = await JoinAsync("Стример");
        var viewer = await JoinAsync("Зритель");

        await using var share = await streamer.StartScreenShareAsync(CancellationToken.None);
        await WaitUntil(() =>
            _host.GetParticipants().Single(p => p.PeerId == streamer.LocalPeerId).IsStreaming &&
            viewer.GetParticipants().Single(p => p.PeerId == streamer.LocalPeerId).IsStreaming &&
            streamer.GetParticipants().Single(p => p.PeerId == streamer.LocalPeerId).IsStreaming);

        var remoteFrames = new ConcurrentQueue<byte[]>();
        var hostFrames = new ConcurrentQueue<byte[]>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var remoteWatch = viewer.WatchStreamAsync(streamer.LocalPeerId, f => remoteFrames.Enqueue(f), null, cts.Token);
        var hostWatch = _host.WatchStreamAsync(streamer.LocalPeerId, f => hostFrames.Enqueue(f), null, cts.Token);
        await Task.Delay(200);

        for (byte i = 1; i <= 5; i++)
        {
            await WaitUntil(() => share.TrySendVideo([i, i, i]));
            await Task.Delay(60);
        }

        await WaitUntil(() => remoteFrames.Any(f => f[0] == 5) && hostFrames.Any(f => f[0] == 5));

        await share.DisposeAsync();
        await remoteWatch.WaitAsync(TimeSpan.FromSeconds(5));
        await hostWatch.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntil(() => !_host.GetParticipants().Single(p => p.PeerId == streamer.LocalPeerId).IsStreaming);
    }

    [Fact]
    public async Task HostScreenShare_ReachesRemoteViewer_AndLateViewerGetsLastFrame()
    {
        var viewer = await JoinAsync("Зритель");
        await using var share = await _host.StartScreenShareAsync(CancellationToken.None);
        await WaitUntil(() => viewer.GetParticipants().Single(p => p.PeerId == 1).IsStreaming);

        Assert.True(share.TrySendVideo([42, 1]));

        var frames = new ConcurrentQueue<byte[]>();
        using var cts = new CancellationTokenSource();
        var watch = viewer.WatchStreamAsync(1, f => frames.Enqueue(f), null, cts.Token);
        await WaitUntil(() => frames.Any(f => f[0] == 42));

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watch);
    }

    [Fact]
    public async Task StreamerDisconnect_EndsViewers()
    {
        var streamer = await JoinAsync("Стример");
        var share = await streamer.StartScreenShareAsync(CancellationToken.None);
        await WaitUntil(() => _host.GetParticipants().Any(p => p.PeerId == streamer.LocalPeerId && p.IsStreaming));

        var watch = _host.WatchStreamAsync(streamer.LocalPeerId, _ => { }, null, CancellationToken.None);
        await Task.Delay(100);
        await streamer.DisconnectAsync();

        await watch.WaitAsync(TimeSpan.FromSeconds(5));
        await share.Completion.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task SecondShareBySamePeer_IsRejected()
    {
        await using var first = await _host.StartScreenShareAsync(CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.StartScreenShareAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("..\\..\\evil.exe", "evil.exe")]
    [InlineData("a/b/c.txt", "c.txt")]
    [InlineData("con?:*.txt", "con.txt")]
    [InlineData("", "file")]
    [InlineData(null, "file")]
    [InlineData("...", "file")]
    public void SanitizeFileName_StripsPathsAndInvalidChars(string? input, string expected)
    {
        Assert.Equal(expected, RoomServer.SanitizeFileName(input));
    }

    [Fact]
    public void SanitizeFileName_KeepsExtensionWhenTruncating()
    {
        string result = RoomServer.SanitizeFileName(new string('a', 300) + ".jpeg");
        Assert.Equal(120, result.Length);
        Assert.EndsWith(".jpeg", result);
    }
}
